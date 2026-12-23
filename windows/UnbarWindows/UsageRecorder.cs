using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;

namespace UnbarWindows
{
    // Data usage, Android 1.0.8 parity (TunnelManager.recordUsageDelta,
    // "usage review 2026-12-23"): session, today and this month count
    // every DNS byte the network carried — the core's raw counters
    // (queries, answers, empty polls, resends, headers) — so they
    // match what the data plan pays. The live speed stays payload
    // (wire counters). A core without raw counters falls back to the
    // wire payload counters.
    //
    // Deltas are taken from the 1 s status poll; a counter that goes
    // backwards (a new connection) restarts from its new value.
    // Days are local calendar days (yyyy-MM-dd), months yyyy-MM, kept
    // in usage.json (at most 400 days). Writes are batched (every 30 s
    // and on disconnect / app exit), never once per poll.
    public sealed class UsageRecorder
    {
        private const int MaxDays = 400;
        private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);

        private readonly object _lock = new object();
        private readonly Dictionary<string, UsageDay> _days = new Dictionary<string, UsageDay>(StringComparer.Ordinal);
        private ulong _lastUp;
        private ulong _lastDown;
        private bool _haveBaseline;
        private bool _dirty;
        private DateTime _lastFlushUtc = DateTime.UtcNow;

        public long SessionUp { get; private set; }
        public long SessionDown { get; private set; }
        public long SessionTotal { get { return SessionUp + SessionDown; } }

        public UsageRecorder(ConnectionService connection)
        {
            foreach (UsageDay d in UsageStore.Load())
            {
                if (d != null && !string.IsNullOrEmpty(d.Date)) _days[d.Date] = d;
            }
            if (connection == null) return;
            connection.StatusUpdated += (sender, status) => OnStatus(status);
            connection.ConnectionChanged += (sender, connected) =>
            {
                lock (_lock)
                {
                    _haveBaseline = false;
                    if (connected) { SessionUp = 0; SessionDown = 0; }
                }
                if (!connected) Flush();
            };
        }

        private void OnStatus(ControlApiClient.StatusInfo status)
        {
            if (status == null || !status.Connected) return;
            bool raw = status.RawUp > 0 || status.RawDown > 0;
            ulong up = raw ? status.RawUp : status.WireUp;
            ulong down = raw ? status.RawDown : status.WireDown;
            bool flush = false;
            lock (_lock)
            {
                long dUp, dDown;
                if (!_haveBaseline)
                {
                    // First sample of a connection: everything the
                    // counters hold belongs to it.
                    dUp = (long)up;
                    dDown = (long)down;
                    _haveBaseline = true;
                }
                else
                {
                    dUp = up >= _lastUp ? (long)(up - _lastUp) : (long)up;
                    dDown = down >= _lastDown ? (long)(down - _lastDown) : (long)down;
                }
                _lastUp = up;
                _lastDown = down;
                if (dUp <= 0 && dDown <= 0) return;
                SessionUp += dUp;
                SessionDown += dDown;
                string key = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                UsageDay day;
                if (!_days.TryGetValue(key, out day))
                {
                    day = new UsageDay { Date = key };
                    _days[key] = day;
                }
                day.Up += dUp;
                day.Down += dDown;
                _dirty = true;
                flush = DateTime.UtcNow - _lastFlushUtc >= FlushInterval;
            }
            if (flush) Flush();
        }

        public long TodayTotal
        {
            get
            {
                string key = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                lock (_lock)
                {
                    UsageDay day;
                    return _days.TryGetValue(key, out day) ? day.Up + day.Down : 0;
                }
            }
        }

        public long MonthTotal
        {
            get
            {
                string prefix = DateTime.Now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) + "-";
                long total = 0;
                lock (_lock)
                {
                    foreach (UsageDay day in _days.Values)
                        if (day.Date.StartsWith(prefix, StringComparison.Ordinal)) total += day.Up + day.Down;
                }
                return total;
            }
        }

        public void Flush()
        {
            List<UsageDay> snapshot;
            lock (_lock)
            {
                if (!_dirty) return;
                _dirty = false;
                _lastFlushUtc = DateTime.UtcNow;
                var keys = new List<string>(_days.Keys);
                keys.Sort(StringComparer.Ordinal);
                while (keys.Count > MaxDays)
                {
                    _days.Remove(keys[0]);
                    keys.RemoveAt(0);
                }
                snapshot = new List<UsageDay>();
                foreach (string k in keys)
                {
                    UsageDay d = _days[k];
                    snapshot.Add(new UsageDay { Date = d.Date, Up = d.Up, Down = d.Down });
                }
            }
            try { UsageStore.Save(snapshot); }
            catch (Exception)
            {
                // A failed write keeps the numbers in memory; the
                // next flush tries again.
                lock (_lock) { _dirty = true; }
            }
        }

        // Settings → Connection history "Clear" does not touch usage;
        // this is only for a full reset.
        public void Clear()
        {
            lock (_lock)
            {
                _days.Clear();
                _dirty = true;
            }
            Flush();
        }
    }

    [DataContract]
    public sealed class UsageDay
    {
        [DataMember(Name = "date")] public string Date { get; set; }
        [DataMember(Name = "up")] public long Up { get; set; }
        [DataMember(Name = "down")] public long Down { get; set; }
    }

    internal static class UsageStore
    {
        [DataContract]
        private sealed class UsageFile
        {
            [DataMember(Name = "days")] public List<UsageDay> Days { get; set; }
        }

        private static string FilePath { get { return Path.Combine(AppDataPaths.Dir, "usage.json"); } }

        public static List<UsageDay> Load()
        {
            UsageFile data = JsonStore.Load<UsageFile>(FilePath);
            return data.Days ?? new List<UsageDay>();
        }

        public static void Save(List<UsageDay> days)
        {
            JsonStore.Save(FilePath, new UsageFile { Days = days ?? new List<UsageDay>() });
        }
    }
}
