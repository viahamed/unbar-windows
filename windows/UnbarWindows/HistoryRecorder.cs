using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace UnbarWindows
{
    // Connection-history recorder (1.0.5 gap 2). It used to live in
    // HistoryPage, which is only constructed when Settings is first
    // opened — so a session that ended before Settings was ever opened
    // was never recorded. The recorder is now owned by AppState and
    // subscribes in AppState.Initialize, so recording starts at app
    // start and covers every session. HistoryPage only renders the
    // list, refreshes it, and clears it; it never records.
    //
    // Session logic, unchanged from the page: on connect, remember the
    // start time and the server name (the connected server, else the
    // selected one); on disconnect, append one entry with the start
    // time, server name, duration, and the wire up/down totals of the
    // last /v1/status poll. The file format is unchanged
    // (history.json: {"entries":[{ticks,serverName,durationSeconds,
    // upBytes,downBytes,serverZone}]}) — serverZone is optional, so
    // old files without it still load (zone shown only when known).
    public sealed class HistoryRecorder
    {
        private readonly ConnectionService _connection;
        private DateTime? _sessionStart;
        private string _sessionServer;
        private string _sessionZone;
        private long _lastWireUp;
        private long _lastWireDown;

        // Raised (on the UI thread) after an entry was recorded, so an
        // open History page can re-render without polling.
        public event EventHandler EntryRecorded;

        public HistoryRecorder(ConnectionService connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _connection.ConnectionChanged += OnConnectionChanged;
            _connection.StatusUpdated += OnStatusUpdated;
        }

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            if (status == null) return;
            // Session totals count every DNS byte (raw counters),
            // like Android usage; an older core without raw
            // counters falls back to the wire payload totals.
            bool raw = status.RawUp > 0 || status.RawDown > 0;
            _lastWireUp = (long)(raw ? status.RawUp : status.WireUp);
            _lastWireDown = (long)(raw ? status.RawDown : status.WireDown);
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            if (connected)
            {
                _sessionStart = DateTime.UtcNow;
                StoredServer server = _connection.CurrentServer;
                if (server == null && AppState.Current != null) server = AppState.Current.SelectedServer;
                _sessionServer = server != null ? server.Name : "Unknown server";
                _sessionZone = server != null ? server.Zone : null;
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
                ServerZone = _sessionZone,
                DurationSeconds = (long)duration.TotalSeconds,
                UpBytes = _lastWireUp,
                DownBytes = _lastWireDown
            };
            _sessionStart = null;
            _sessionServer = null;
            _sessionZone = null;
            List<HistoryEntry> entries = HistoryStore.Load();
            entries.Add(entry);
            // Bounded: keep the newest 500 sessions.
            while (entries.Count > 500) entries.RemoveAt(0);
            HistoryStore.Save(entries);
            if (EntryRecorded != null) EntryRecorded(this, EventArgs.Empty);
        }
    }

    [DataContract]
    public sealed class HistoryEntry
    {
        // UTC ticks of the connection start.
        [DataMember(Name = "ticks")] public long Ticks { get; set; }
        [DataMember(Name = "serverName")] public string ServerName { get; set; }
        // Optional: absent in entries recorded before this field.
        [DataMember(Name = "serverZone", EmitDefaultValue = false)] public string ServerZone { get; set; }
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
