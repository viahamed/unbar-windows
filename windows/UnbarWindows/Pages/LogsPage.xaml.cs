using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace UnbarWindows.Pages
{
    // Logs sub-page (preview renderLogs): the app log in a read-only
    // mono area, fed live by AppState.LogLine and by the contents of
    // unbar.log (AppDataPaths.LogFile) when the page is shown. Copy
    // copies the view; Clear clears the file and the view. The log
    // never records destinations, the proxy password, or the server
    // link — that is enforced where lines are written (AppState /
    // ConnectionService), not here.
    public partial class LogsPage : UserControl, IPageRefreshable
    {
        // (Android 1.0.7) The log keeps the latest 1000 lines; the
        // title shows how many it holds out of 1000.
        public const int MaxLines = 1000;

        // Raised (UI thread) whenever the number of lines changes.
        public event EventHandler LinesChanged;
        public int LineCount { get { return _lines.Count; } }

        private AppState _state;
        private readonly List<string> _lines = new List<string>();
        private bool _fileLoaded;

        public LogsPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            if (_state != null) _state.LogLine += OnLogLine;
        }

        private void OnLogLine(object sender, string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            Dispatcher.Invoke(() => AppendLine(line));
        }

        public void Refresh()
        {
            if (_state == null) return;
            IntroText.Text = Strings.Get("logs_intro");
            OffNoteText.Text = Strings.Get("logs_off_note");
            CopyButton.Content = Strings.Get("copy");
            ExportButton.Content = Strings.Get("log_export");
            ClearButton.Content = Strings.Get("clear");
            A11y.Label(CopyButton, Strings.Get("a11y_log_copy"));
            A11y.Label(ExportButton, Strings.Get("a11y_log_export"));
            A11y.Label(ClearButton, Strings.Get("a11y_log_clear"));
            OffNoteText.Visibility = _state.Settings != null && _state.Settings.LogsEnabledEffective
                ? Visibility.Collapsed : Visibility.Visible;
            if (!string.IsNullOrEmpty(_state.LastLogWriteError))
                StatusText.Text = Strings.F("log_write_fail", "e", _state.LastLogWriteError);
            if (!_fileLoaded)
            {
                _fileLoaded = true;
                // If live lines already arrived, this page was
                // constructed before them and captured everything;
                // loading the file too would duplicate them.
                if (_lines.Count == 0) LoadFileLines();
            }
            Render();
        }

        private void LoadFileLines()
        {
            try
            {
                string path = AppDataPaths.LogFile;
                if (!File.Exists(path)) return;
                string[] all = File.ReadAllLines(path);
                int start = Math.Max(0, all.Length - MaxLines);
                for (int i = start; i < all.Length; i++) AppendLine(all[i], render: false);
            }
            catch (Exception)
            {
                // A missing or unreadable log file is not an error: the
                // live lines still show.
            }
        }

        private void AppendLine(string line, bool render = true)
        {
            _lines.Add(line);
            while (_lines.Count > MaxLines) _lines.RemoveAt(0);
            if (render) Render();
        }

        private void Render()
        {
            LogBox.Text = string.Join(Environment.NewLine, _lines.ToArray());
            LogBox.ScrollToEnd();
            EventHandler changed = LinesChanged;
            if (changed != null) changed(this, EventArgs.Empty);
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(LogBox.Text))
            {
                StatusText.Text = Strings.Get("copy_nothing");
                return;
            }
            try
            {
                Clipboard.SetText(LogBox.Text);
                StatusText.Text = string.Empty;
                Toast.ShowKey("toast_copied");
            }
            catch (Exception ex)
            {
                StatusText.Text = Strings.F("copy_fail", "e", ex.Message);
            }
        }

        private void ExportButton_Click(object sender, RoutedEventArgs e)
        {
            // Export always produces a file, even when unbar.log
            // does not exist yet (logging off, write failure, fresh
            // profile): the header records the version, the logging
            // state, the expected log path and any write error, so
            // support can tell why there are no lines instead of
            // the button refusing with "nothing to copy".
            var dialog = new SaveFileDialog
            {
                Title = Strings.Get("log_export"),
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                FileName = "unbar-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                // Export the whole kept log (rotated backup + current
                // file) when it exists; the view only holds 1000 lines.
                string path = AppDataPaths.LogFile;
                string body = LogBox.Text;
                if (File.Exists(path))
                {
                    body = (File.Exists(path + ".1")
                        ? File.ReadAllText(path + ".1") : string.Empty) +
                        File.ReadAllText(path);
                }
                var header = new System.Text.StringBuilder();
                header.AppendLine("Unbar for Windows " + UpdateChecker.CurrentVersion +
                    " diagnostic log export");
                header.AppendLine("Exported: " +
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                header.AppendLine("Diagnostic logging: " +
                    (_state.Settings != null && _state.Settings.LogsEnabledEffective
                        ? "on" : "off"));
                header.AppendLine("Log file: " + path +
                    (File.Exists(path) ? string.Empty : " (does not exist)"));
                if (!string.IsNullOrEmpty(_state.LastLogWriteError))
                    header.AppendLine("Last log write error: " + _state.LastLogWriteError);
                header.AppendLine("----");
                string text = header.ToString() +
                    (string.IsNullOrEmpty(body)
                        ? "(no log lines recorded)" + Environment.NewLine
                        : body);
                File.WriteAllText(dialog.FileName, text, System.Text.Encoding.UTF8);
                StatusText.Text = string.Empty;
                Toast.Show(Strings.Get("log_exported"));
            }
            catch (Exception ex)
            {
                StatusText.Text = Strings.F("log_export_fail", "e", ex.Message);
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            // Destructive: confirm first, with No as the default so
            // Enter keeps the log; YesNoCancel (not YesNo) so Esc
            // also cancels instead of doing nothing.
            MessageBoxResult confirm = MessageBox.Show(
                Strings.Get("log_clear_b"), Strings.Get("log_clear_t"),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            try
            {
                string path = AppDataPaths.LogFile;
                if (File.Exists(path)) File.WriteAllText(path, string.Empty);
                if (File.Exists(path + ".1")) File.Delete(path + ".1");
            }
            catch (Exception ex)
            {
                StatusText.Text = Strings.F("log_clear_fail", "e", ex.Message);
                Render();
                return;
            }
            _lines.Clear();
            if (_state != null) _state.ResetLogCounter();
            StatusText.Text = string.Empty;
            Toast.Show(Strings.Get("log_cleared"));
            Render();
        }
    }
}
