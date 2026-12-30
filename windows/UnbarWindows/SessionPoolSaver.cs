using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnbarWindows
{
    // Saves the connected session's Soar-verified resolvers into the
    // pool of the list it connected with, like Android's stats
    // loop (TunnelManager.syncVerifiedResolvers -> writeVerifiedPool ->
    // ResolverHealthStore.mergeVerified). Before this, a pool was only
    // saved by a manual scan, so after connecting without one the saved
    // box stayed empty while the session ran on verified resolvers.
    //
    // - The pool is pinned at connect (ConnectionService.SessionPoolKey,
    // Android pinSessionPool): a later tab or list change never sends
    // this session's resolvers into another list's pool.
    // - On each /v1/status poll: the verified list minus the session's
    // network DNS (networkResolvers: never stored in a pool). Skipped
    // when empty, or when neither the verified set (addr -> ping,
    // loss) nor the core's probe list changed since the last sync.
    // - Written at most once every 30 s (POOL_WRITE_MIN_INTERVAL_MS): a
    // change inside the window is parked (newest wins) and written
    // when the window ends, or at disconnect / app exit.
    // - A Custom / Import pin is not written when the user's chosen
    // list (or tab) is no longer that list (Android: "the list changed
    // since this scan or session started"). Built-in and Network pools
    // belong to no list and are always written. Network mode keeps its
    // per-network pool (network#<key>); network DNS never reaches the
    // Built-in pool, which a Network session is never pinned to.
    // - Merge (mergeVerified): the stored pool is kept; resolvers the
    // core's 30 s probe loop evicted (handed at connect, missing from
    // its current probeResolvers; nothing when that list is empty)
    // leave; each live verified resolver is added or refreshed with
    // its ping, now as its check time, its transport (a blank one
    // keeps the stored) and its loss (an unmeasured one keeps the
    // stored). Rows with a 0 ping and rows not verified for 7 days
    // go. Best first by RTT / (1 - loss), capped at the best 96 (1.1.0 pool cap)
    // like a manual scan. Rows saved
    // before measurements were kept (unknown ping) stay, after the
    // measured ones, in their saved order.
    //
    // Everything here runs on the UI thread (ConnectionService raises
    // ConnectionChanged / StatusUpdated there).
    public sealed class SessionPoolSaver
    {
        // Android POOL_WRITE_MIN_INTERVAL_MS.
        private static readonly TimeSpan WriteMinInterval = TimeSpan.FromSeconds(30);
        // Android ResolverHealthStore.STALE_AFTER_MS.
        private const long StaleAfterMs = 7L * 24L * 60L * 60L * 1000L;

        private sealed class PendingWrite
        {
            public string Key;
            public List<PoolEntry> Verified;
            public HashSet<string> Evicted;
        }

        private readonly AppState _state;
        private string _pinnedKey;
        private HashSet<string> _handedProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string> _lastSnapshot;
        private HashSet<string> _lastProbe;
        private PendingWrite _pending;
        // Like Android's lastPoolWriteMs: not reset per session.
        private DateTime _lastWriteUtc = DateTime.MinValue;
        private bool _loggedListChanged;

        public SessionPoolSaver(AppState state)
        {
            _state = state;
        }

        // A session connected: pin its pool and the probe list it
        // handed to the core.
        public void Begin(string poolKey, string handedProbeCsv)
        {
            Flush();
            _pinnedKey = string.IsNullOrEmpty(poolKey) ? null : poolKey;
            _handedProbe = SplitSet(handedProbeCsv);
            _lastSnapshot = null;
            _lastProbe = null;
            _loggedListChanged = false;
        }

        // The session ended (disconnect, core death, mode or server
        // switch): write what is parked, then forget the pin.
        public void End()
        {
            Flush();
            _pinnedKey = null;
            _handedProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _lastSnapshot = null;
            _lastProbe = null;
        }

        // One /v1/status poll of the live session.
        public void OnStatus(ControlApiClient.StatusInfo status)
        {
            if (_pinnedKey == null || status == null || !status.Connected) return;
            try
            {
                Sync(status);
                FlushIfDue();
            }
            catch (Exception ex)
            {
                _state.OnLog("WARN: could not save the session's resolvers: " + ex.Message);
            }
        }

        // Writes a parked change now (disconnect, app exit).
        public void Flush()
        {
            PendingWrite pending = _pending;
            _pending = null;
            if (pending == null) return;
            _lastWriteUtc = DateTime.UtcNow;
            Write(pending);
        }

        private void Sync(ControlApiClient.StatusInfo status)
        {
            var sessionOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (status.NetworkResolvers != null)
                foreach (string a in status.NetworkResolvers)
                    if (!string.IsNullOrWhiteSpace(a)) sessionOnly.Add(a.Trim());

            var verified = new List<PoolEntry>();
            var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (status.VerifiedResolvers != null)
                foreach (ControlApiClient.VerifiedResolver v in status.VerifiedResolvers)
                {
                    if (v == null || string.IsNullOrWhiteSpace(v.Addr)) continue;
                    string addr = v.Addr.Trim();
                    if (sessionOnly.Contains(addr) || snapshot.ContainsKey(addr)) continue;
                    int rtt = v.RttMs > int.MaxValue ? int.MaxValue : (int)v.RttMs;
                    verified.Add(new PoolEntry
                    {
                        Addr = addr,
                        RttMs = rtt,
                        Loss = v.Loss,
                        Transport = v.Transport ?? string.Empty
                    });
                    snapshot[addr] = rtt.ToString(CultureInfo.InvariantCulture) + "|" +
                        (v.Loss.HasValue ? v.Loss.Value.ToString("R", CultureInfo.InvariantCulture) : "-");
                }
            var probe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (status.ProbeResolvers != null)
                foreach (string a in status.ProbeResolvers)
                    if (!string.IsNullOrWhiteSpace(a)) probe.Add(a.Trim());

            if (verified.Count == 0) return;
            if (SameSnapshot(snapshot, _lastSnapshot) && _lastProbe != null && probe.SetEquals(_lastProbe)) return;
            _lastSnapshot = snapshot;
            _lastProbe = probe;

            // Evicted by the core's 30 s loop: handed at connect, no
            // longer in its probe list. An empty probe list (older core,
            // or no list handed) evicts nothing.
            var evicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (probe.Count > 0)
                foreach (string a in _handedProbe)
                    if (!probe.Contains(a)) evicted.Add(a);

            var write = new PendingWrite { Key = _pinnedKey, Verified = verified, Evicted = evicted };
            DateTime now = DateTime.UtcNow;
            if (_lastWriteUtc != DateTime.MinValue && now - _lastWriteUtc < WriteMinInterval)
            {
                _pending = write;
                return;
            }
            _pending = null;
            _lastWriteUtc = now;
            Write(write);
        }

        private void FlushIfDue()
        {
            if (_pending == null) return;
            if (DateTime.UtcNow - _lastWriteUtc < WriteMinInterval) return;
            Flush();
        }

        private void Write(PendingWrite w)
        {
            AppSettings s = _state.Settings;
            if (s == null || string.IsNullOrEmpty(w.Key)) return;
            string kind = ResolverLists.KindOf(w.Key);
            bool listPin = kind == "custom" || kind == "import";
            if (listPin && !string.Equals(ResolverLists.PoolKey(s), w.Key, StringComparison.Ordinal))
            {
                if (!_loggedListChanged)
                {
                    _loggedListChanged = true;
                    _state.OnLog("Resolver pool not saved: the list changed since this session started.");
                }
                return;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<PoolEntry> merged = Merge(ResolverLists.PoolEntries(s, w.Key), w.Verified, w.Evicted, nowMs);
            // Android mergeVerified drops the mode's other lists
            // (dropOtherLists) when it writes a Custom / Import pool.
            if (listPin) ResolverLists.DropOtherListsOfMode(s, w.Key);
            ResolverLists.SavePoolEntries(s, w.Key, merged);
            UpdateCompletedScanRows(s, w.Key, merged);
            _state.SaveSettingsQuiet();
            if (_state.Scans != null) _state.Scans.NotifyPoolChanged();
        }

        // Android ResolverHealthStore.mergeVerified (mergeInto).
        internal static List<PoolEntry> Merge(List<PoolEntry> stored, List<PoolEntry> verified,
            ICollection<string> evicted, long nowMs)
        {
            var order = new List<string>();
            var byAddr = new Dictionary<string, PoolEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (PoolEntry e in stored)
            {
                if (e == null || string.IsNullOrEmpty(e.Addr) || byAddr.ContainsKey(e.Addr)) continue;
                byAddr[e.Addr] = e;
                order.Add(e.Addr);
            }
            foreach (string a in evicted)
                if (byAddr.Remove(a)) order.RemoveAll(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
            foreach (PoolEntry v in verified)
            {
                PoolEntry old;
                byAddr.TryGetValue(v.Addr, out old);
                string transport = !string.IsNullOrEmpty(v.Transport)
                    ? v.Transport
                    : (old == null ? string.Empty : old.Transport ?? string.Empty);
                double? loss = v.Loss.HasValue ? v.Loss : (old == null ? null : old.Loss);
                if (old == null) order.Add(v.Addr);
                byAddr[v.Addr] = new PoolEntry
                {
                    Addr = v.Addr,
                    RttMs = v.RttMs,
                    Loss = loss,
                    Transport = transport,
                    CheckedAtMs = nowMs
                };
            }
            var measured = new List<KeyValuePair<int, PoolEntry>>();
            var unknown = new List<PoolEntry>();
            foreach (string a in order)
            {
                PoolEntry e;
                if (!byAddr.TryGetValue(a, out e)) continue;
                bool legacy = e.RttMs < 0 && e.CheckedAtMs <= 0;
                if (legacy)
                {
                    // Saved before measurements were kept: no ping and
                    // no age to judge, so it stays, after the measured.
                    unknown.Add(e);
                    continue;
                }
                if (e.RttMs < 0 && e.CheckedAtMs > 0 && nowMs - e.CheckedAtMs < StaleAfterMs)
                {
                    // A scan row whose ping the core did not report.
                    unknown.Add(e);
                    continue;
                }
                if (e.RttMs <= 0) continue;
                if (e.CheckedAtMs <= 0 || nowMs - e.CheckedAtMs >= StaleAfterMs) continue;
                measured.Add(new KeyValuePair<int, PoolEntry>(measured.Count, e));
            }
            // Stable: equal scores keep their stored order.
            measured.Sort((x, y) =>
            {
                int c = Score(x.Value).CompareTo(Score(y.Value));
                return c != 0 ? c : x.Key.CompareTo(y.Key);
            });
            var result = new List<PoolEntry>(measured.Count + unknown.Count);
            foreach (KeyValuePair<int, PoolEntry> kv in measured) result.Add(kv.Value);
            result.AddRange(unknown);
            if (result.Count > ResolverLists.PoolCap)
                result.RemoveRange(ResolverLists.PoolCap,
                    result.Count - ResolverLists.PoolCap);
            return result;
        }

        // Android qualityScoreMs: RTT / (1 - loss), loss clamped 0..0.95.
        private static double Score(PoolEntry e)
        {
            double loss = e.Loss.HasValue ? Math.Max(0.0, Math.Min(0.95, e.Loss.Value)) : 0.0;
            return e.RttMs / (1.0 - loss);
        }

        // The saved box shows the finished scan's rows for its pool:
        // keep them equal to what the pool now holds.
        private static void UpdateCompletedScanRows(AppSettings s, string key, List<PoolEntry> merged)
        {
            if (s.LastScans == null) return;
            CompletedScan scan;
            if (!s.LastScans.TryGetValue(ResolverLists.KindOf(key), out scan) || scan == null) return;
            if (!string.Equals(scan.OwnerKey, key, StringComparison.Ordinal)) return;
            var rows = new List<ScanResolver>();
            foreach (PoolEntry e in merged)
                rows.Add(new ScanResolver
                {
                    Addr = e.Addr,
                    RttMs = e.RttMs,
                    Loss = e.Loss.HasValue ? e.Loss.Value : 0.0,
                    Transport = e.Transport ?? string.Empty
                });
            scan.Rows = rows;
        }

        private static bool SameSnapshot(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            foreach (KeyValuePair<string, string> kv in a)
            {
                string other;
                if (!b.TryGetValue(kv.Key, out other) || !string.Equals(other, kv.Value, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static HashSet<string> SplitSet(string csv)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(csv)) return set;
            foreach (string part in csv.Split(','))
            {
                string a = part.Trim();
                if (a.Length > 0) set.Add(a);
            }
            return set;
        }
    }
}
