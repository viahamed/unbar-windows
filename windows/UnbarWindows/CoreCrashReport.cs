using System;
using System.IO;
using System.Text;
using System.Windows;

namespace UnbarWindows
{
    // (Android 1.0.7 CrashReporter) The Go core writes a fatal error to
    // %APPDATA%\Unbar\core-crash.log (unbar-core SetCrashFile); a report
    // from an earlier run is kept as core-crash-pending.log when the core
    // starts again. On the next app start the report is shown once, with
    // a way to copy it, and then moved to core-crash-last.log. Nothing is
    // ever sent automatically.
    public static class CoreCrashReport
    {
        private const int MaxChars = 64 * 1024;

        private static string CrashPath { get { return Path.Combine(AppDataPaths.Dir, "core-crash.log"); } }
        private static string PendingPath { get { return Path.Combine(AppDataPaths.Dir, "core-crash-pending.log"); } }
        private static string LastPath { get { return Path.Combine(AppDataPaths.Dir, "core-crash-last.log"); } }

        // Reads and sets aside the report of an earlier run. Call before
        // the core starts. Null when there is none.
        public static string Take()
        {
            var text = new StringBuilder();
            try
            {
                foreach (string path in new[] { PendingPath, CrashPath })
                {
                    if (!File.Exists(path) || new FileInfo(path).Length == 0) continue;
                    if (text.Length > 0) text.AppendLine().AppendLine("----");
                    text.Append(File.ReadAllText(path, Encoding.UTF8));
                }
                if (text.Length == 0) return null;
                string report = text.ToString();
                if (report.Length > MaxChars) report = report.Substring(report.Length - MaxChars);
                File.WriteAllText(LastPath, report, Encoding.UTF8);
                if (File.Exists(PendingPath)) File.Delete(PendingPath);
                if (File.Exists(CrashPath)) File.Delete(CrashPath);
                return report;
            }
            catch (Exception)
            {
                // An unreadable report is never worth a second error.
                return null;
            }
        }

        // Shows the report once: copy it, or close.
        public static void Show(Window owner, string report)
        {
            if (string.IsNullOrWhiteSpace(report)) return;
            AppState.Current.OnLog("WARN: the Unbar core closed unexpectedly last time; its crash report was saved to " + LastPath + ".");
            MessageBoxResult answer = owner != null
                ? MessageBox.Show(owner, Strings.Get("crash_report_body"), Strings.Get("crash_report_title"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning)
                : MessageBox.Show(Strings.Get("crash_report_body"), Strings.Get("crash_report_title"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
                ClipboardSafe.TryCopy(report);
        }
    }
}
