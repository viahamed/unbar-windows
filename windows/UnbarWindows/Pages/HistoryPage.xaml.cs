using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Connection history sub-page (preview renderHistory): a list of
    // past connections (date/time, server name, duration, up/down),
    // persisted to history.json (AppDataPaths.HistoryFile). This page
    // only RENDERS the list (Refresh), re-renders when a new entry is
    // recorded, and clears it. Recording itself lives in
    // HistoryRecorder, owned by AppState, so sessions are recorded
    // from app start even if Settings (and this page) is never opened.
    // Clear empties the list and the file.
    public partial class HistoryPage : UserControl, IPageRefreshable
    {
        public HistoryPage()
        {
            InitializeComponent();
            HistoryRecorder recorder = AppState.Current != null ? AppState.Current.History : null;
            if (recorder != null) recorder.EntryRecorded += OnEntryRecorded;
        }

        private void OnEntryRecorded(object sender, EventArgs e)
        {
            Dispatcher.Invoke(Refresh);
        }

        public void Refresh()
        {
            IntroText.Text = Strings.Get("hist_sub");
            EmptyText.Text = Strings.Get("hist_empty");
            ClearButton.Content = Strings.Get("hist_clear");
            A11y.Label(ClearButton, Strings.Get("hist_clear"));
            Render(HistoryStore.Load());
        }

        private void Render(List<HistoryEntry> entries)
        {
            HistoryPanel.Children.Clear();
            EmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.IsEnabled = entries.Count > 0;
            // Newest first.
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                HistoryEntry entry = entries[i];
                var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel();
                left.Children.Add(new TextBlock
                {
                    Text = entry.ServerName,
                    FontSize = TypeScale.BodyLarge,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left
                });
                DateTime when = new DateTime(entry.Ticks, DateTimeKind.Utc).ToLocalTime();
                left.Children.Add(new TextBlock
                {
                    Text = when.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) + " · " + FormatDuration(TimeSpan.FromSeconds(entry.DurationSeconds)),
                    FontSize = TypeScale.Small,
                    Foreground = (Brush)FindResource("MutedBrush"),
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left
                });
                Grid.SetColumn(left, 0);
                row.Children.Add(left);
                var volume = new TextBlock
                {
                    Text = "↓ " + FormatBytes(entry.DownBytes) + "  ↑ " + FormatBytes(entry.UpBytes),
                    FontSize = TypeScale.Body,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    FlowDirection = FlowDirection.LeftToRight,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(volume, 1);
                row.Children.Add(volume);
                HistoryPanel.Children.Add(row);
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            // Destructive: confirm first, with No as the default so
            // Enter keeps the history; YesNoCancel (not YesNo) so
            // Esc also cancels instead of doing nothing.
            MessageBoxResult confirm = MessageBox.Show(
                Strings.Get("hist_clear_b"), Strings.Get("hist_clear_t"),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            try
            {
                HistoryStore.Save(new List<HistoryEntry>());
            }
            catch (Exception ex)
            {
                Toast.Show(Strings.F("save_fail", "e", ex.Message));
                return;
            }
            Render(new List<HistoryEntry>());
            Toast.Show(Strings.Get("hist_cleared"));
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span < TimeSpan.Zero) return "—";
            return string.Format(CultureInfo.InvariantCulture,
                "{0:D2}:{1:D2}:{2:D2}", (int)span.TotalHours, span.Minutes, span.Seconds);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "—";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1073741824.0).ToString("F1", CultureInfo.InvariantCulture) + " GB";
        }
    }
}
