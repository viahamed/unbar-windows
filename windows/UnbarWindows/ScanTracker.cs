using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace UnbarWindows
{
    // The one manual resolver scan of the app (Android
    // TunnelManager launchFullScan / resolverScanStatus), shared by Home
    // and Settings, so a scan started on one page shows on the other
    // and its result is saved once.
    //
    // - The scan's pool key (ResolverLists.PoolKey) is pinned when the
    // scan starts: the results land in the list that was scanned,
    // not in whatever list is shown when the scan finishes.
    // - Only the best 24 of the scan's own Soar-verified resolvers
    // (/v1/scan "verified") become the pool, best first; a scan
    // that verified nothing saves nothing. Verified (stage 2) may
    // be far larger than Saved (stage 3).
    // - Stop asks the core to stop; the poll then sees the scan end and
    // keeps what it found so far, exactly like a finished scan.
    // - The finished scan of each tab kind is kept in
    // AppSettings.LastScans (across restarts), so each Settings tab
    // shows its own scan only.
    // - There is no Pause.
    //
    // Everything here runs on the UI thread; Changed is raised there.
    public sealed class ScanTracker
    {
        private readonly AppState _state;
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _timer;
        private bool _polling;
        private bool _sawRunning;
        private bool _stopRequested;
        private bool _stopResent;
        private int _coreStartsAtStart;
        private int _idleTicks;
        private int _failures;

        public ScanTracker(AppState state, Dispatcher dispatcher)
        {
            _state = state;
            _dispatcher = dispatcher;
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += async (sender, e) => await PollOnceAsync();
            Live = new ControlApiClient.ScanInfo();
        }

        // Raised on the UI thread whenever the running scan, its
        // counts or a finished scan changed.
        public event EventHandler Changed;

        // A manual scan is starting (request on its way to the core).
        public bool Starting { get; private set; }

        // A manual scan runs; OwnerKey is the pool it is for.
        public bool Running { get; private set; }
        public string OwnerKey { get; private set; }
        public bool StopRequested { get { return _stopRequested; } }

        // The last /v1/scan read of the running scan.
        public ControlApiClient.ScanInfo Live { get; private set; }

        // Scan over for the running scan ("udp" | "udptcp").
        public string RunningScanOver { get; private set; }

        // One status line for the pool it belongs to (finished, stopped
        // or failed), shown only on that list's tab.
        public string StatusText { get; private set; }
        public string StatusKey { get; private set; }

        public bool Busy { get { return Starting || Running; } }

        public bool IsRunningFor(string poolKey)
        {
            return Running && poolKey != null && string.Equals(OwnerKey, poolKey, StringComparison.Ordinal);
        }

        // The finished scan of this pool, or null (never scanned, or the
        // tab's last scan was for another list / network).
        public CompletedScan CompletedFor(string poolKey)
        {
            if (string.IsNullOrEmpty(poolKey)) return null;
            AppSettings s = _state.Settings;
            if (s == null || s.LastScans == null) return null;
            CompletedScan scan;
            if (!s.LastScans.TryGetValue(ResolverLists.KindOf(poolKey), out scan) || scan == null) return null;
            return string.Equals(scan.OwnerKey, poolKey, StringComparison.Ordinal) ? scan : null;
        }

        public string StatusFor(string poolKey)
        {
            return poolKey != null && string.Equals(StatusKey, poolKey, StringComparison.Ordinal)
                ? StatusText : null;
        }

        // Starts a manual scan of the current list for the selected
        // server. False when nothing started (the reason was already
        // shown by ConnectionService or is in StatusText).
        public async Task<bool> StartAsync(StoredServer server)
        {
            if (Busy) return false;
            AppSettings s = _state.Settings;
            string key = ResolverLists.PoolKey(s);
            Starting = true;
            StatusText = null;
            StatusKey = null;
            Raise();
            bool ok = false;
            try
            {
                ok = server != null && _state.Connection != null &&
                     await _state.Connection.ScanStartAsync(server, s);
            }
            catch (Exception ex)
            {
                _state.OnLog("ERROR: scan start failed: " + ex.Message);
            }
            finally
            {
                Starting = false;
            }
            if (!ok)
            {
                StatusText = Strings.Get("scan_start_fail");
                StatusKey = key;
                Raise();
                return false;
            }
            // Custom / Import: scanning a list first deletes the saved
            // results of the mode's other lists (Android
            // dropOtherListsOfMode).
            ResolverLists.DropOtherListsOfMode(s, key);
            // The core this scan runs on (ScanStartAsync may have just
            // started it): a different core at the end means the scan
            // was lost with the old one.
            _coreStartsAtStart = _state.Connection.CoreStarts;
            Running = true;
            OwnerKey = key;
            RunningScanOver = s.ScanOver;
            Live = new ControlApiClient.ScanInfo { Running = true, Stage = 1 };
            _sawRunning = false;
            _stopRequested = false;
            _stopResent = false;
            _idleTicks = 0;
            _failures = 0;
            _state.SaveSettings();
            _timer.Start();
            Raise();
            return true;
        }

        // Stop keeps what the scan found so far: the poll sees the
        // scan end and saves its verified resolvers.
        public async Task<bool> StopAsync()
        {
            if (!Running) return false;
            bool ok = _state.Connection != null && await _state.Connection.ScanStopAsync();
            if (!ok)
            {
                Toast.ShowErrorKey("scan_ctrl_fail");
                return false;
            }
            _stopRequested = true;
            Raise();
            return true;
        }

        private async Task PollOnceAsync()
        {
            if (_polling || !Running) return;
            _polling = true;
            try
            {
                ControlApiClient.ScanInfo scan;
                try
                {
                    scan = await _state.Connection.GetScanAsync();
                }
                catch (Exception)
                {
                    // Core gone mid-scan: after a few failures say so
                    // instead of showing "scanning" forever.
                    if (++_failures >= 3) Fail();
                    return;
                }
                _failures = 0;
                if (scan == null || !Running) return;
                if (scan.Running)
                {
                    _sawRunning = true;
                    Live = scan;
                    if (_stopRequested && !_stopResent)
                    {
                        // Still running after Stop: the Stop may have
                        // landed before the core's scan was up. Send it
                        // once more, like Android's second stopScan()
                        // after testResolvers (the core also remembers
                        // an early Stop now).
                        _stopResent = true;
                        try { await _state.Connection.ScanStopAsync(); }
                        catch (Exception) { }
                    }
                    Raise();
                    return;
                }
                // The core may not report the scan as running on the
                // very first reads; give it a few seconds unless the
                // user already stopped it.
                if (!_sawRunning && !_stopRequested && ++_idleTicks < 4) return;
                Finish(scan);
            }
            finally
            {
                _polling = false;
            }
        }

        private void Finish(ControlApiClient.ScanInfo scan)
        {
            _timer.Stop();
            AppSettings s = _state.Settings;
            string key = OwnerKey;
            bool stopped = _stopRequested && !scan.Done;
            Running = false;
            OwnerKey = null;
            Live = scan;
            CultureInfo inv = CultureInfo.InvariantCulture;

            if (!_sawRunning && scan.Tested <= 0 && scan.RespondingResolvers <= 0 && scan.ScanVerifiedCount <= 0)
            {
                // Stopped (or refused) before the core ran it: nothing
                // to record.
                StatusText = Strings.Get(stopped ? "scan_stopped" : "scan_start_fail");
                StatusKey = key;
                Raise();
                return;
            }

            // The core was restarted under the scan (it died and came
            // back between polls), or answered with no scan at all
            // (nothing scanned, no list size, not done): the scan did
            // not complete, so the tab keeps its previous finished scan
            // and pool instead of a 0-tested record.
            bool coreChanged = _state.Connection != null &&
                _state.Connection.CoreStarts != _coreStartsAtStart;
            bool noScanAnswer = !scan.Done && scan.Total <= 0 && scan.Tested <= 0 &&
                scan.RespondingResolvers <= 0 && scan.ScanVerifiedCount <= 0 &&
                (scan.Verified == null || scan.Verified.Count == 0);
            if (coreChanged || noScanAnswer)
            {
                _state.OnLog("Resolver scan interrupted (" +
                    (coreChanged ? "the core restarted" : "the core reported no scan") +
                    "); the previous result is kept.");
                StatusText = Strings.Get("scan_interrupted");
                StatusKey = key;
                Raise();
                return;
            }

            List<ScanResolver> rows = Ranked(scan.Verified);
            if (key != null && rows.Count > 0)
            {
                // With each row's ping, loss and transport, so the
                // session pool saver can rank and age them like
                // Android's pool rows.
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var entries = new List<PoolEntry>();
                foreach (ScanResolver r in rows)
                    entries.Add(new PoolEntry
                    {
                        Addr = r.Addr,
                        RttMs = r.RttMs > 0 ? r.RttMs : -1,
                        Loss = r.Loss > 0 ? r.Loss : (double?)null,
                        Transport = r.Transport ?? string.Empty,
                        CheckedAtMs = nowMs
                    });
                ResolverLists.SavePoolEntries(s, key, entries);
            }
            if (key != null)
            {
                if (s.LastScans == null) s.LastScans = new Dictionary<string, CompletedScan>();
                s.LastScans[ResolverLists.KindOf(key)] = new CompletedScan
                {
                    OwnerKey = key,
                    Tested = scan.Tested,
                    Total = scan.Total,
                    Responding = scan.RespondingResolvers,
                    Verified = scan.ScanVerifiedCount,
                    // The box shows what the pool holds: this scan's
                    // rows, or (nothing verified) the pool as it was.
                    Rows = rows.Count > 0 ? rows : PoolRows(s, key)
                };
            }
            _state.SaveSettings();
            _state.OnLog("Resolver scan " + (stopped ? "stopped" : "finished") + ": " +
                scan.Tested.ToString(inv) + " tested, " +
                scan.RespondingResolvers.ToString(inv) + " responding, " +
                scan.ScanVerifiedCount.ToString(inv) + " verified, " +
                rows.Count.ToString(inv) + " saved.");
            StatusText = stopped
                ? Strings.Get("scan_stopped")
                : Strings.F("scan_finished",
                    "r", Strings.FaNum(scan.RespondingResolvers.ToString(inv)),
                    "v", Strings.FaNum(scan.ScanVerifiedCount.ToString(inv)));
            StatusKey = key;
            Toast.ShowKey(stopped ? "toast_scan_stopped" : "toast_scan_done");
            Raise();
        }

        private void Fail()
        {
            _timer.Stop();
            StatusKey = OwnerKey;
            StatusText = Strings.Get("scan_start_fail");
            Running = false;
            OwnerKey = null;
            Raise();
        }

        // Best first by Android's quality score, RTT / (1 - loss).
        private static List<ScanResolver> Ranked(List<ScanResolver> verified)
        {
            var rows = new List<ScanResolver>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (verified != null)
                foreach (ScanResolver r in verified)
                    if (r != null && !string.IsNullOrWhiteSpace(r.Addr) && seen.Add(r.Addr.Trim()))
                        rows.Add(new ScanResolver { Addr = r.Addr.Trim(), RttMs = r.RttMs, Loss = r.Loss, Transport = r.Transport ?? string.Empty });
            rows.Sort((a, b) => Score(a).CompareTo(Score(b)));
            if (rows.Count > ResolverLists.SeedCount)
                rows.RemoveRange(ResolverLists.SeedCount,
                    rows.Count - ResolverLists.SeedCount);
            return rows;
        }

        private static double Score(ScanResolver r)
        {
            double loss = Math.Max(0.0, Math.Min(0.95, r.Loss));
            return Math.Max(0, r.RttMs) / (1.0 - loss);
        }

        private static List<ScanResolver> PoolRows(AppSettings s, string key)
        {
            var rows = new List<ScanResolver>();
            string csv;
            if (s.SavedPools == null || !s.SavedPools.TryGetValue(key, out csv) || string.IsNullOrWhiteSpace(csv))
                return rows;
            foreach (string part in csv.Split(','))
            {
                string a = part.Trim();
                if (a.Length > 0) rows.Add(new ScanResolver { Addr = a, RttMs = -1, Transport = string.Empty });
                if (rows.Count >= ResolverLists.SeedCount) break;
            }
            return rows;
        }

        // Custom / Import Clear: the mode's saved pools and its finished
        // scan go (the list itself is cleared by the caller).
        public void ForgetMode(string kind)
        {
            ResolverLists.ClearModePools(_state.Settings, kind);
            if (StatusKey != null && ResolverLists.KindOf(StatusKey) == kind)
            {
                StatusKey = null;
                StatusText = null;
            }
            Raise();
        }

        // A pool was written outside a scan (the connected session's
        // saver): Home and Settings repaint their scan card and box.
        public void NotifyPoolChanged()
        {
            Raise();
        }

        private void Raise()
        {
            EventHandler handler = Changed;
            if (handler == null) return;
            if (_dispatcher == null || _dispatcher.CheckAccess())
            {
                try { handler(this, EventArgs.Empty); } catch (Exception) { }
            }
            else
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    try { handler(this, EventArgs.Empty); } catch (Exception) { }
                }));
            }
        }
    }
}
