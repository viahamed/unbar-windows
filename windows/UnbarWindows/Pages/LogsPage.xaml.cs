using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Documents;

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
        // The log keeps the latest 1000 lines; the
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
        private bool _showDetails;

        public LogsPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            // Batches, raised on the UI thread at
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
            foreach (string line in added)
            {
                if (!IsDisplayed(line)) continue;
                AppendLine(line);
                _shownLines++;
            }
            LogBox.ScrollToEnd();
            RaiseLinesChanged();
        }

        public void Refresh()
        {
            if (_state == null) return;
            IntroText.Text = Strings.Get("logs_intro");
            OffNoteText.Text = Strings.Get("logs_off_note");
            DetailsSwitch.Content = Strings.Get("logs_show_details");
            EmptyText.Text = Strings.Get("logs_empty");
            CopyButton.Content = Strings.Get("copy");
            ExportButton.Content = Strings.Get("log_export");
            ClearButton.Content = Strings.Get("clear");
            A11y.Label(CopyButton, Strings.Get("a11y_log_copy"));
            A11y.Label(ExportButton, Strings.Get("a11y_log_export"));
            A11y.Label(ClearButton, Strings.Get("a11y_log_clear"));
            OffNoteText.Visibility = _state.Settings != null && _state.Settings.LogsEnabledEffective
                ? Visibility.Collapsed : Visibility.Visible;
            if (!string.IsNullOrEmpty(_state.LastLogWriteError))
                InlineError.Show(StatusText, Strings.F("log_write_fail", "e", _state.LastLogWriteError));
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

        private bool IsDisplayed(string line)
        {
            if (_showDetails || line == null) return true;
            // Android hides the periodic path/stream tags by
            // default. Windows lines carry no tag field, so match
            // the tag words in the text (conservative: whole
            // tokens only).
            foreach (string token in line.Split(
                new[] { ' ', '\t', ':', '[', ']', '(', ')', ',', '|' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                if (token == "SoarPath" || token == "Streams" ||
                    token == "Stats" || token == "SoarStream")
                    return false;
            }
            return true;
        }

        private Paragraph LogParagraph()
        {
            var doc = LogBox.Document;
            if (doc.Blocks.FirstBlock is Paragraph paragraph) return paragraph;
            paragraph = new Paragraph { Margin = new Thickness(0) };
            doc.Blocks.Clear();
            doc.Blocks.Add(paragraph);
            return paragraph;
        }

        private void AppendLine(string line)
        {
            Paragraph paragraph = LogParagraph();
            if (paragraph.Inlines.Count > 0)
                paragraph.Inlines.Add(new LineBreak());
            var run = new Run(line);
            // ERROR/WARN in accent (Android level colour); the
            // resource reference follows custom colours.
            if (line.IndexOf("ERROR", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("WARN", StringComparison.Ordinal) >= 0)
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            paragraph.Inlines.Add(run);
        }

        private void DetailsSwitch_Changed(object sender, RoutedEventArgs e)
        {
            _showDetails = DetailsSwitch.IsChecked == true;
            Render();
        }

        private void Render()
        {
            _renderPending = false;
            LogBox.Document.Blocks.Clear();
            _shownLines = 0;
            foreach (string line in _lines)
            {
                if (!IsDisplayed(line)) continue;
                AppendLine(line);
                _shownLines++;
            }
            EmptyText.Visibility = _lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LogBox.Visibility = _lines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
                InlineError.Show(StatusText, Strings.Get("copy_nothing"));
                return;
            }
            try
            {
                Clipboard.SetText(LogScrub.ScrubForExport(viewText));
                InlineError.Clear(StatusText);
                Toast.ShowKey("toast_copied");
            }
            catch (Exception ex)
            {
                InlineError.Show(StatusText, Strings.F("copy_fail", "e", ex.Message));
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
            SaveFileDialog dialog;
            if (UnbarWindows.Dialogs.DialogWindow.ShowFileSafe(
                    () => new SaveFileDialog
                    {
                        Title = Strings.Get("log_export"),
                        Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                        FileName = "unbar-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"
                    }, out dialog) != true) return;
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
                    header.AppendLine("Last log write error: " + LogScrub.ScrubForExport(_state.LastLogWriteError));
                header.AppendLine("----");
                // Scrubbed like Android's log Share/Copy: links,
                // credentials and keys never leave in an export.
                body = LogScrub.ScrubForExport(body);
                string text = header.ToString() +
                    (string.IsNullOrEmpty(body)
                        ? "(no log lines recorded)" + Environment.NewLine
                        : body);
                File.WriteAllText(dialog.FileName, text, System.Text.Encoding.UTF8);
                InlineError.Clear(StatusText);
                Toast.Show(Strings.Get("log_exported"));
            }
            catch (Exception ex)
            {
                InlineError.Show(StatusText, Strings.F("log_export_fail", "e", ex.Message));
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            UnbarWindows.Dialogs.ConfirmDialog confirm;
            if (UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                    () => new UnbarWindows.Dialogs.ConfirmDialog(
                        Strings.Get("log_clear_t"), Strings.Get("log_clear_b"),
                        Strings.Get("clear")) { Owner = Window.GetWindow(this) },
                    out confirm) != true) return;
            try
            {
                string path = AppDataPaths.LogFile;
                if (File.Exists(path)) File.WriteAllText(path, string.Empty);
                if (File.Exists(path + ".1")) File.Delete(path + ".1");
            }
            catch (Exception ex)
            {
                InlineError.Show(StatusText, Strings.F("log_clear_fail", "e", ex.Message));
                Render();
                return;
            }
            _lines.Clear();
            if (_state != null) _state.ResetLogCounter();
            InlineError.Clear(StatusText);
            Toast.Show(Strings.Get("log_cleared"));
            Render();
        }
    }
}
