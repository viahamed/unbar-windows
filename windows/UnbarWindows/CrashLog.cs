using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace UnbarWindows
{
    // Global crash handler + log. Beta 1 shipped without one, so the
    // startup theme crash killed the process with no window and no
    // trace outside Event Viewer. Installed first thing in
    // App.OnStartup: every unhandled exception is appended to
    // %APPDATA%\Unbar\crash.log and shown to the user with the log
    // path. Fatal UI-thread / AppDomain errors log + inform + shut
    // down (never swallow-and-continue in an unknown state);
    // unobserved background-task faults log + inform only.
    public static class CrashLog
    {
        private static bool _installed;
        private static int _reporting;

        public static string LogPath
        {
            get
            {
                return Path.Combine(AppDataPaths.Dir, "crash.log");
            }
        }

        public static void Install()
        {
            if (_installed) return;
            _installed = true;

            Application app = Application.Current;
            if (app != null)
                app.DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }

        private static void OnDispatcherUnhandledException(
            object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Report("DispatcherUnhandledException", e.Exception);
            // We have logged and informed; do not continue running in
            // whatever state the exception left behind.
            e.Handled = true;
            try { Application.Current.Shutdown(); }
            catch (Exception) { /* already going down */ }
        }

        private static void OnAppDomainUnhandledException(
            object sender, UnhandledExceptionEventArgs e)
        {
            Report("AppDomain.UnhandledException", e.ExceptionObject as Exception);
            // The runtime terminates the process after this handler
            // when IsTerminating is true; nothing else to do.
        }

        private static void OnUnobservedTaskException(
            object sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteLog("UnobservedTaskException", e.Exception);
            try
            {
                Exception inner = e.Exception != null ? e.Exception.GetBaseException() : null;
                AppState.Current.OnLog("ERROR: unhandled background exception: " +
                    (inner != null ? inner.GetType().Name + ": " + inner.Message : "unknown") +
                    " Details in crash.log.");
            }
            catch (Exception) { /* app log may not be ready yet */ }
            e.SetObserved();
            Application app = Application.Current;
            if (app != null)
            {
                app.Dispatcher.BeginInvoke(new Action(() =>
                    ShowMessage(e.Exception, false)));
            }
        }

        private static void Report(string source, Exception ex)
        {
            WriteLog(source, ex);
            try
            {
                AppState.Current.OnLog("ERROR: unhandled exception (" + source + "): " +
                    (ex != null ? ex.GetType().Name + ": " + ex.Message : "unknown") +
                    " Details in crash.log.");
                // The process may end right after: write it now.
                AppState.Current.FlushLog();
            }
            catch (Exception) { /* app log may not be ready yet */ }
            ShowMessage(ex, true);
        }

        private static void WriteLog(string source, Exception ex)
        {
            try
            {
                string dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // Bounded like unbar.log: rotate at 1 MB, one backup.
                try
                {
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1024 * 1024)
                    {
                        string backup = LogPath + ".1";
                        if (File.Exists(backup)) File.Delete(backup);
                        File.Move(LogPath, backup);
                    }
                }
                catch (Exception) { /* rotation must never crash */ }
                var sb = new StringBuilder();
                sb.AppendLine("==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                              " " + source + " ====");
                sb.AppendLine("Unbar for Windows " + UpdateChecker.CurrentVersion +
                              " on " + Environment.OSVersion.VersionString +
                              (Environment.Is64BitProcess ? " (64-bit)" : " (32-bit)"));
                sb.AppendLine(ex != null ? ex.ToString() : "(no exception object)");
                sb.AppendLine();
                File.AppendAllText(LogPath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception)
            {
                // Crash logging must never crash.
            }
        }

        private static void ShowMessage(Exception ex, bool fatal)
        {
            // One dialog at a time; a crash loop must not stack boxes.
            if (Interlocked.Exchange(ref _reporting, 1) == 1) return;
            try
            {
                string detail = ex != null
                    ? ex.GetType().Name + ": " + ex.Message
                    : "Unknown error";
                MessageBox.Show(
                    (fatal
                        ? "Unbar hit an unexpected error and has to close.\n\n"
                        : "Unbar hit an unexpected background error.\n\n") +
                    detail + "\n\n" +
                    "Details were written to:\n" + LogPath,
                    "Unbar", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception)
            {
                // No UI available (already terminating): the log has it.
            }
            finally
            {
                Interlocked.Exchange(ref _reporting, 0);
            }
        }
    }
}
