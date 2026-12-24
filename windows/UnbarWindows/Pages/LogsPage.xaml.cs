using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace UnbarWindows.Pages
{
    // Logs sub-page (preview renderLogs): the app log in a read-only
    // mono area, fed live by AppState.LogLines (batched) and by the contents of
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
        // Lines currently in LogBox. Appends go to the box directly;
        // it is rebuilt from _lines only when it holds TrimSlack
        // lines more than the cap (or when shown after changes made
        // while hidden), so a busy log costs one small append per
        // batch instead of re-laying out 1000 lines per line.
        private const int TrimSlack = 200;
        private int _shownLines;
        private bool _renderPending;

        public LogsPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            // (1.0.8-beta3) Batches, raised on the UI thread at
            // Background priority at most every 250 ms.
            if (_state != null) _state.LogLines += OnLogLines;
            IsVisibleChanged += (sender, args) =>
            {
                if (IsVisible && _renderPending) Render();
            };
        }

        private void OnLogLines(object sender, IList<string> lines)
        {
            if (lines == null || lines.Count == 0) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() => OnLogLines(sender, lines)));
                return;
            }
            var added = new List<string>(lines.Count);
            foreach (string line in lines)
                if (!string.IsNullOrEmpty(line)) added.Add(line);
            if (added.Count == 0) return;
            _lines.AddRange(added);
            int over = _lines.Count - MaxLines;
            if (over > 0) _lines.RemoveRange(0, over);
            if (!IsVisible || _renderPending)
            {
                _renderPending = true;
                RaiseLinesChanged();
                return;
            }
            if (_shownLines + added.Count > MaxLines + TrimSlack)
            {
                Render();
                return;
            }
            string text = string.Join(Environment.NewLine, added.ToArray());
            LogBox.AppendText(_shownLines > 0 ? Environment.NewLine + text : text);
            _shownLines += added.Count;
            LogBox.ScrollToEnd();
            RaiseLinesChanged();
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
                for (int i = start; i < all.Length; i++) _lines.Add(all[i]);
            }
            catch (Exception)
            {
                // A missing or unreadable log file is not an error: the
                // live lines still show.
            }
        }

        private void Render()
        {
            _renderPending = false;
            LogBox.Text = string.Join(Environment.NewLine, _lines.ToArray());
            _shownLines = _lines.Count;
            LogBox.ScrollToEnd();
            RaiseLinesChanged();
        }

        private void RaiseLinesChanged()
        {
            EventHandler changed = LinesChanged;
            if (changed != null) changed(this, EventArgs.Empty);
        }

        // What the view holds (the last MaxLines lines; the box may
        // briefly carry a few more before its next trim).
        private string ViewText()
        {
            return string.Join(Environment.NewLine, _lines.ToArray());
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            string viewText = ViewText();
            if (string.IsNullOrEmpty(viewText))
            {
                StatusText.Text = Strings.Get("copy_nothing");
                return;
            }
            try
            {
                Clipboard.SetText(viewText);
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
                string body = ViewText();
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
