using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Pages
{
    // Connection history sub-page (preview renderHistory): a list of
    // past connections (date/time, server name, duration, up/down),
    // persisted to history.json (AppDataPaths.HistoryFile). An entry is
    // recorded whenever a disconnect happens, from the
    // ConnectionChanged event + the wire totals of the last /v1/status
    // poll. Clear empties the list and the file.
    //
    // Scope note: recording starts when this page is first constructed
    // (the Settings page builds its sub-pages on first open), so a
    // session that ends before Settings was ever opened is not
    // recorded. Moving the recorder into AppState/the shell would
    // close that gap, but those files are outside this page's scope.
    public partial class HistoryPage : UserControl, IPageRefreshable
    {
        private ConnectionService _connection;
        private DateTime? _sessionStart;
        private string _sessionServer;
        private long _lastWireUp;
        private long _lastWireDown;

        public HistoryPage()
        {
            InitializeComponent();
            _connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (_connection != null)
            {
                _connection.ConnectionChanged += OnConnectionChanged;
                _connection.StatusUpdated += OnStatusUpdated;
            }
        }

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            if (status == null) return;
            // WireUp/WireDown are session totals; Up/Down are rates.
            _lastWireUp = (long)status.WireUp;
            _lastWireDown = (long)status.WireDown;
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            if (connected)
            {
                _sessionStart = DateTime.UtcNow;
                StoredServer server = _connection != null ? _connection.CurrentServer : null;
                if (server == null && AppState.Current != null) server = AppState.Current.SelectedServer;
                _sessionServer = server != null ? server.Name : "Unknown server";
                _lastWireUp = 0;
                _lastWireDown = 0;
                return;
            }
            if (!_sessionStart.HasValue) return;
            TimeSpan duration = DateTime.UtcNow - _sessionStart.Value;
            var entry = new HistoryEntry
            {
                Ticks = _sessionStart.Value.Ticks,
                ServerName = _sessionServer ?? "Unknown server",
                DurationSeconds = (long)duration.TotalSeconds,
                UpBytes = _lastWireUp,
                DownBytes = _lastWireDown
            };
            _sessionStart = null;
            _sessionServer = null;
            List<HistoryEntry> entries = HistoryStore.Load();
            entries.Add(entry);
            HistoryStore.Save(entries);
            Dispatcher.Invoke(() => Render(entries));
        }

        public void Refresh()
        {
            Render(HistoryStore.Load());
        }

        private void Render(List<HistoryEntry> entries)
        {
            HistoryPanel.Children.Clear();
            EmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource("TextBrush")
                });
                DateTime when = new DateTime(entry.Ticks, DateTimeKind.Utc).ToLocalTime();
                left.Children.Add(new TextBlock
                {
                    Text = when.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) + " · " + FormatDuration(TimeSpan.FromSeconds(entry.DurationSeconds)),
                    FontSize = 12,
                    Foreground = (Brush)FindResource("MutedBrush")
                });
                Grid.SetColumn(left, 0);
                row.Children.Add(left);
                var volume = new TextBlock
                {
                    Text = "↓ " + FormatBytes(entry.DownBytes) + "  ↑ " + FormatBytes(entry.UpBytes),
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(volume, 1);
                row.Children.Add(volume);
                HistoryPanel.Children.Add(row);
            }
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            HistoryStore.Save(new List<HistoryEntry>());
            Render(new List<HistoryEntry>());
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

    [DataContract]
    public sealed class HistoryEntry
    {
        // UTC ticks of the connection start.
        [DataMember(Name = "ticks")] public long Ticks { get; set; }
        [DataMember(Name = "serverName")] public string ServerName { get; set; }
        [DataMember(Name = "durationSeconds")] public long DurationSeconds { get; set; }
        [DataMember(Name = "upBytes")] public long UpBytes { get; set; }
        [DataMember(Name = "downBytes")] public long DownBytes { get; set; }
    }

    internal static class HistoryStore
    {
        [DataContract]
        private sealed class HistoryFileData
        {
            [DataMember(Name = "entries")] public List<HistoryEntry> Entries { get; set; }
        }

        public static List<HistoryEntry> Load()
        {
            HistoryFileData data = JsonStore.Load<HistoryFileData>(AppDataPaths.HistoryFile);
            return data.Entries ?? new List<HistoryEntry>();
        }

        public static void Save(List<HistoryEntry> entries)
        {
            JsonStore.Save(AppDataPaths.HistoryFile, new HistoryFileData { Entries = entries ?? new List<HistoryEntry>() });
        }
    }
}
