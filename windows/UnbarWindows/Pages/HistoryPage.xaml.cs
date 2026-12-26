using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Connection history sub-page (Android HistoryScreen): month
    // usage card first, then past connections (name + date, zone,
    // duration + total bytes),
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
            MonthLabel.Text = Strings.Get("usage_month");
            long month = AppState.Current != null && AppState.Current.Usage != null
                ? AppState.Current.Usage.MonthTotal : 0;
            MonthValue.Text = FormatBytes(month);
            EmptyText.Text = Strings.Get("hist_empty");
            ClearButton.Content = Strings.Get("hist_clear");
            A11y.Label(ClearButton, Strings.Get("hist_clear"));
            Render(HistoryStore.Load());
        }

        private void Render(List<HistoryEntry> entries)
        {
            HistoryPanel.Children.Clear();
            EmptyPanel.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.IsEnabled = entries.Count > 0;
            // Newest first.
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                HistoryEntry entry = entries[i];
                var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel();
                DateTime when = new DateTime(entry.Ticks, DateTimeKind.Utc).ToLocalTime();
                var nameText = new TextBlock
                {
                    Text = entry.ServerName + " · " +
                        when.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture),
                    FontSize = TypeScale.BodyLarge,
                    FontWeight = FontWeights.Bold,
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                left.Children.Add(nameText);
                if (!string.IsNullOrWhiteSpace(entry.ServerZone))
                {
                    var zoneText = new TextBlock
                    {
                        Text = entry.ServerZone,
                        FontSize = TypeScale.Small,
                        FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                        FlowDirection = FlowDirection.LeftToRight,
                        TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    zoneText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    left.Children.Add(zoneText);
                }
                var detailText = new TextBlock
                {
                    Text = FormatDuration(TimeSpan.FromSeconds(entry.DurationSeconds)) +
                        " · " + FormatBytes(entry.DownBytes + entry.UpBytes),
                    FontSize = TypeScale.Small,
                    FlowDirection = FlowDirection.LeftToRight,
                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left
                };
                detailText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                left.Children.Add(detailText);
                Grid.SetColumn(left, 0);
                row.Children.Add(left);
                HistoryPanel.Children.Add(row);
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            // Destructive: the app's own confirm dialog, Cancel
            // as the safe Enter/Esc default.
            UnbarWindows.Dialogs.ConfirmDialog confirm;
            if (UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                    () => new UnbarWindows.Dialogs.ConfirmDialog(
                        Strings.Get("hist_clear_t"), Strings.Get("hist_clear_b"),
                        Strings.Get("hist_clear")) { Owner = Window.GetWindow(this) },
                    out confirm) != true) return;
            try
            {
                HistoryStore.Save(new List<HistoryEntry>());
            }
            catch (Exception ex)
            {
                Toast.ShowError(Strings.F("save_fail", "e", ex.Message));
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
            if (bytes < 1024) return Strings.FaNum(bytes.ToString(CultureInfo.InvariantCulture)) + " B";
            if (bytes < 1024 * 1024) return Strings.FaNum((bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)) + " KB";
            if (bytes < 1024L * 1024 * 1024) return Strings.FaNum((bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)) + " MB";
            return Strings.FaNum((bytes / 1073741824.0).ToString("F1", CultureInfo.InvariantCulture)) + " GB";
        }
    }
}
