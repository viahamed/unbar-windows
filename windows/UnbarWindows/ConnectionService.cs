using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace UnbarWindows
{
    // Owns the unbar-core sidecar lifecycle, the control API, connect /
    // disconnect, status polling, and the system-proxy set/restore. This is
    // the logic extracted from the WPF test build (MainWindow.xaml.cs),
    // unchanged in behaviour, so the pages and the shell share one source
    // of truth instead of each driving the core themselves.
    //
    // Threading: the poll timer ticks on the UI dispatcher; API calls run
    // on thread-pool threads (ConfigureAwait(false)) and marshal back to
    // the dispatcher only to raise events. Events are raised on the UI
    // thread so pages can update controls directly.
    public sealed class ConnectionService : IDisposable
    {
        private const int PollIntervalMs = 1000;
        private const int MaxConsecutivePollFailures = 3;

        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _pollTimer;
        private readonly DisplayStatusTracker _statusTracker = new DisplayStatusTracker();

        private CoreProcess _core;
        private ControlApiClient _api;
        private bool _connecting;
        private bool _disconnecting;
        private bool _connected;
        private bool _coreDead;
        private bool _exiting;
        private bool _polling;
        private int _pollFailures;
        private StoredServer _currentServer;

        // Home quality score, 0-100, or -1 when there is no live
        // verified path (see ComputeQualityScore). -1 also means the
        // bar shows "—", like the other cards.
        // Instant down/up speed (bytes/s), computed centrally on
        // every status poll from the delta of the core's cumulative
        // wire counters over the real elapsed time — the same wire
        // basis Android's dashboard speeds use. The core's up/down
        // fields are cumulative volume, NOT rates: showing them
        // with a "/s" unit was the "volume instead of speed" bug.
        // Home cards and the tray tooltip both read these, so they
        // can never disagree. 0 until the second sample.
        private ulong _lastWireDown;
        private ulong _lastWireUp;
        private DateTime _lastRateSampleAt;
        private bool _hasRateSample;
        public double DownRate { get; private set; }
        public double UpRate { get; private set; }

        private void ResetRates()
        {
            _hasRateSample = false;
            DownRate = 0;
            UpRate = 0;
        }

        private int _qualityScore = -1;
        private double? _smoothedQualityScore;
        public int QualityScore { get { return _qualityScore; } }

        public event EventHandler<ControlApiClient.StatusInfo> StatusUpdated;
        // Raised the moment the display status changes outside the
        // 1 s poll (connect start/failure, manual disconnect, core
        // death), so the Home tag and tray icon update immediately
        // instead of waiting for a poll that may never come — after
        // a manual disconnect the poll timer is stopped, so without
        // this the tag stayed on "Proxy ready". Separate from
        // ConnectionChanged: that event also drives session history
        // recording and must only fire on real connect/disconnect.
        public event EventHandler<DisplayStatus> DisplayStatusChanged;
        public event EventHandler<string> LogLine;
        public event EventHandler<string> CoreDied;
        public event EventHandler<bool> ConnectionChanged;
        // Raised (on any thread) after a resolver scan started, from
        // Home or Settings, so the other page notices it.
        public event EventHandler ScanStarted;

        public bool IsConnected { get { return _connected; } }
        public bool IsConnecting { get { return _connecting; } }
        public bool IsCoreRunning { get { return _core != null && _core.IsRunning; } }
        public bool SystemProxyOn { get; private set; }
        public DisplayStatus CurrentDisplay { get { return _statusTracker.Current; } }
        public StoredServer CurrentServer { get { return _currentServer; } }
        // Last /v1/status seen (poll or one-off fetch); Settings
        // reads the core's effective Auto values from it.
        public ControlApiClient.StatusInfo LastStatus { get; private set; }

        // One-off status fetch for pages that need core-measured
        // values while disconnected (Settings Auto DNS/MTU lines),
        // where the 1 s poll does not run.
        public async Task<ControlApiClient.StatusInfo> FetchStatusOnceAsync()
        {
            if (!await EnsureCoreAsync().ConfigureAwait(false) || _api == null) return LastStatus;
            try
            {
                ControlApiClient.StatusInfo status = await _api.GetStatusAsync().ConfigureAwait(false);
                _dispatcher.Invoke(() => { LastStatus = status; RaiseStatus(status); });
                return status;
            }
            catch (Exception)
            {
                return LastStatus;
            }
        }
        public string CoreVersion { get; private set; }

        public ConnectionService(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
            _pollTimer.Tick += async (sender, e) => { await PollOnceAsync().ConfigureAwait(false); };
        }

        public void Dispose()
        {
            _pollTimer.Stop();
            if (_api != null) _api.Dispose();
            if (_core != null) _core.Dispose();
        }

        private void Log(string message)
        {
            if (LogLine != null) LogLine(this, message);
        }

        // Log every display-state transition once (connecting,
        // authenticating, proxy ready, not answering, blocked,
        // disconnected) so a debug log shows the whole story
        // without a line per 1 s poll.
        private DisplayStatus _lastLoggedDisplay = DisplayStatus.Disconnected;
        private void LogDisplayTransition()
        {
            DisplayStatus current = _statusTracker.Current;
            if (current == _lastLoggedDisplay) return;
            Log("Connection state: " + _lastLoggedDisplay + " -> " + current + ".");
            _lastLoggedDisplay = current;
        }

        private void RaiseStatus(ControlApiClient.StatusInfo status)
        {
            if (StatusUpdated != null) StatusUpdated(this, status);
        }

        private void RaiseConnectionChanged()
        {
            if (ConnectionChanged != null) ConnectionChanged(this, _connected);
        }

        // Marshals to the UI thread like the other events; safe to
        // call from the thread pool (connect/disconnect continuations)
        // and from the UI thread (core-death path).
        private void RaiseDisplayStatusChanged()
        {
            EventHandler<DisplayStatus> handler = DisplayStatusChanged;
            if (handler == null) return;
            DisplayStatus current = _statusTracker.Current;
            _dispatcher.Invoke(() => handler(this, current));
        }

        // ---- Core lifecycle ----

        public string FindCoreExe()
        {
            return CoreProcess.FindCoreExe();
        }

        public async Task<bool> EnsureCoreAsync()
        {
            if (_core != null && _core.IsRunning && _api != null) return true;
            _coreDead = false;
            _core = new CoreProcess();
            _core.LogLine += (sender, line) => _dispatcher.Invoke(() => Log(line));
            _core.Exited += (sender, e) => _dispatcher.Invoke(() => OnCoreExited());
            try
            {
                string coreExe = CoreProcess.FindCoreExe();
                if (coreExe == null)
                {
                    Log("ERROR: unbar-core.exe not found next to UnbarWindows.exe. " +
                        "Copy the amd64, x86 or ARM64 unbar-core exe next to this exe and restart.");
                    return false;
                }
                int port = await _core.StartAsync(coreExe, 1080, 8080).ConfigureAwait(false);
                _api = new ControlApiClient("127.0.0.1", port, _core.Token);
                ControlApiClient.VersionInfo version = await _api.GetVersionAsync().ConfigureAwait(false);
                CoreVersion = "core: " + version.Core + " (Soar " + version.Soar + ", " + version.Toolchain + ")";
                Log("Core started: control API on 127.0.0.1:" + port + ", core " + version.Core + ", Soar " + version.Soar + ".");
                return true;
            }
            catch (Exception ex)
            {
                Log("ERROR: could not start the core: " + ex.Message);
                return false;
            }
        }

        // ---- Connect / Disconnect ----

        public async Task<bool> ConnectAsync(StoredServer server, AppSettings settings)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (_connected || _connecting) return false;
            // Auth off means the proxies run without a username and
            // password: send empty credentials (the stored ones are
            // kept in DPAPI for re-enabling) and the explicit
            // auth:false flag. Auth on still needs the stored
            // credentials, exactly as before.
            bool authOn = settings.ProxyAuthEnabled;
            string proxyUser = authOn ? settings.ProxyUser : string.Empty;
            string proxyPass = authOn ? settings.ProxyPassword : string.Empty;
            if (authOn && (string.IsNullOrWhiteSpace(proxyUser) || string.IsNullOrWhiteSpace(proxyPass)))
            {
                Log("ERROR: the proxy username and password must not be empty (Settings → Local proxy).");
                return false;
            }
            // The resolver plan first: a mode that cannot run (Network
            // mode with no network DNS, an empty Custom list) fails
            // here with a clear message, before anything starts.
            ControlApiClient.ConnectRequest request;
            try
            {
                request = server.ToConnectRequest(settings, proxyUser, proxyPass);
            }
            catch (InvalidOperationException ex)
            {
                Log("ERROR: connect refused: " + ex.Message);
                Toast.Show(ex.Message);
                return false;
            }
            if (!await EnsureCoreAsync().ConfigureAwait(false)) return false;

            _connecting = true;
            _statusTracker.Update(CoreConnectionState.Connecting, 0, false, false);
            LogDisplayTransition();
            RaiseDisplayStatusChanged();
            // Never log the zone/pubkey/config: country + mode only.
            Log("Connecting (country: " + (string.IsNullOrEmpty(server.Country) ? "?" : server.Country) +
                ", LAN: " + (settings.Lan ? "on" : "off") +
                ", proxy auth: " + (authOn ? "on" : "off") +
                ", SOCKS port: " + settings.SocksPort +
                ", HTTP port: " + settings.HttpPort +
                ", TCP mode: " + settings.TcpMode +
                ", DNS answer size: " + settings.DnsSize +
                ", MTU: " + settings.Mtu +
                ", resolvers: " + ResolverLists.Mode(settings) +
                ", geo bypass: " + (settings.BypassEnabled ? "on" : "off") + ")...");
            try
            {
                await _api.ConnectAsync(request).ConfigureAwait(false);
                _connected = true;
                _connecting = false;
                _currentServer = server;
                _pollFailures = 0;
                _dispatcher.Invoke(() =>
                {
                    ResetRates();
                    _pollTimer.Start();
                    Log("Connected (tunnel establishing in the background).");
                    RaiseConnectionChanged();
                });
                // First status right away instead of after the first
                // 1 s tick, so Authenticating / Proxy ready show
                // promptly. PollOnceAsync has its own re-entrancy
                // guard and failure counting.
                _ = PollOnceAsync();
                return true;
            }
            catch (Exception ex)
            {
                _connecting = false;
                _statusTracker.Update(CoreConnectionState.Disconnected, 0, false, false);
                LogDisplayTransition();
                RaiseDisplayStatusChanged();
                Log("ERROR: connect failed: " + ex.Message);
                _dispatcher.Invoke(() => RaiseConnectionChanged());
                return false;
            }
        }

        // Routing / bandwidth / logging changes on the live
        // connection, without a reconnect (Android applies them live
        // too). No-op while disconnected: the next connect carries
        // the same values.
        public async Task ApplyLiveSettingsAsync(AppSettings settings)
        {
            if (settings == null || !_connected || _api == null) return;
            try
            {
                await _api.LiveSettingsAsync(new ControlApiClient.LiveSettingsRequest
                {
                    GeoBypass = settings.BypassEnabled,
                    BypassDomains = settings.BypassList ?? string.Empty,
                    UploadLimitBps = Math.Max(0, (long)settings.BwUp) * 1024L,
                    DownloadLimitBps = Math.Max(0, (long)settings.BwDown) * 1024L,
                    DiagnosticLogs = settings.LogsEnabled
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Live settings not applied (they apply on the next connect): " + ex.Message);
            }
        }

        // The core's failover policy (Auto switch). Null when the core
        // is not reachable: the caller then does nothing.
        public async Task<ControlApiClient.FailoverResult> FailoverAsync(string action, long serverId, bool? networkUp = null, string candidatesJson = null)
        {
            if (_api == null) return null;
            try
            {
                return await _api.FailoverAsync(action, serverId, networkUp, candidatesJson).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public async Task DisconnectAsync()
        {
            if (!_connected && !_connecting) return;
            _disconnecting = true;
            _statusTracker.Update(CoreConnectionState.Disconnecting, 0, false, false);
            // Manual disconnect reads Disconnected at once — before
            // the core call returns — and no new poll starts during
            // teardown. (A poll already in flight is dropped by the
            // guard in ApplyStatus, so it cannot resurrect
            // "Proxy ready" after the tag has flipped.)
            _dispatcher.Invoke(() => _pollTimer.Stop());
            RaiseDisplayStatusChanged();
            try
            {
                if (_api != null) await _api.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Disconnect error (ignored): " + ex.Message);
            }
            _disconnecting = false;
            _connected = false;
            _currentServer = null;
            _statusTracker.Update(CoreConnectionState.Disconnected, 0, false, false);
            LogDisplayTransition();
            RaiseDisplayStatusChanged();
            _dispatcher.Invoke(() =>
            {
                _pollTimer.Stop();
                ResetRates();
                _qualityScore = -1;
                _smoothedQualityScore = null;
                Log("Disconnected.");
                RaiseConnectionChanged();
            });
        }

        public async Task ShutdownAsync()
        {
            if (_exiting) return;
            _exiting = true;
            Log("Core stopping (app exit).");
            _pollTimer.Stop();
            if (_api != null)
            {
                try { await _api.ShutdownAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (_core != null) _core.Dispose();
        }

        // ---- Status polling (1 s while visible; the shell backs off when
        // the window is hidden / in the tray). ----

        public void StartPolling()
        {
            if (_connected && !_pollTimer.IsEnabled) _pollTimer.Start();
        }

        public void StopPolling()
        {
            _pollTimer.Stop();
        }

        // Visible: 1 s cadence. Hidden in the tray: keep polling at
        // 5 s while connected (instead of stopping entirely) so the
        // tray icon and display status still follow state changes;
        // disconnected there is nothing to poll. With "Show speed
        // in the taskbar" on, hidden polling stays at 1 s so the
        // hover tooltip rates stay current exactly when watched.
        public void SetPollingCadence(bool visible, bool speedTray = false)
        {
            _pollTimer.Interval = TimeSpan.FromMilliseconds(
                visible || speedTray ? PollIntervalMs : 5000);
            if (_connected && !_pollTimer.IsEnabled) _pollTimer.Start();
            // Resume instantly when the window comes back from the
            // tray: fresh cards now, not up to a tick later.
            if (visible && _connected) _ = PollOnceAsync();
        }

        private async Task PollOnceAsync()
        {
            if (_api == null) return;
            if (_polling) return; // Re-entrancy guard: a slow core must not let polls pile up.
            _polling = true;
            DateTime pollStartedAt = DateTime.UtcNow;
            try
            {
                // Status and stats in parallel: fetching them one
                // after another delayed every card by the second
                // call. A stats failure keeps the previous quality
                // score — it is not a poll failure, and the bar must
                // not flicker to "—" on one slow stats call.
                Task<ControlApiClient.StatusInfo> statusTask = _api.GetStatusAsync();
                Task<System.Collections.Generic.List<ControlApiClient.StatsPath>> statsTask =
                    _api.GetStatsPathsAsync();
                ControlApiClient.StatusInfo status;
                try
                {
                    status = await statusTask.ConfigureAwait(false);
                    _pollFailures = 0;
                }
                catch (Exception)
                {
                    _pollFailures++;
                    if (_pollFailures >= MaxConsecutivePollFailures)
                    {
                        _pollTimer.Stop();
                        _dispatcher.Invoke(() => OnCoreDead("status polling failed " + MaxConsecutivePollFailures + " times in a row"));
                    }
                    return;
                }
                DateTime sampleAt = DateTime.UtcNow;
                int? rawQualityScore = null;
                if (status.Connected)
                {
                    try
                    {
                        var paths = await statsTask.ConfigureAwait(false);
                        rawQualityScore = ComputeQualityScore(paths,
                            status.ServerSilentMs < 0 ? 0 : status.ServerSilentMs);
                    }
                    catch (Exception)
                    {
                        rawQualityScore = null;
                    }
                }
                _dispatcher.Invoke(() => ApplyStatus(status, rawQualityScore, sampleAt));
            }
            finally
            {
                _polling = false;
                // A tick that arrived while this poll was running was
                // dropped by the guard; if a full interval has
                // already elapsed, poll again at once instead of
                // waiting another interval (cards would otherwise
                // update every 2 s whenever a poll runs long).
                if (_connected && _pollTimer.IsEnabled &&
                    (DateTime.UtcNow - pollStartedAt).TotalMilliseconds >= PollIntervalMs)
                    _ = PollOnceAsync();
            }
        }

        // Android TunnelManager.computeQualityScore (1.0.8
        // recalibration), mirrored exactly: live paths are verified
        // && !suspended; -1 when there are none; a server silent for
        // 10 s or more scores 10 (one bar) whatever the paths say;
        // redundancy counts only paths that are not unvetted
        // discovery candidates (at least the live ones); mean loss
        // over the live paths; the median RTT (upper median, index
        // size/2); rttPenalty = min(40, max(0, (median-300)/20)) —
        // a DNS tunnel's ~300 ms is normal, not a penalty;
        // redundancyPenalty = (1 - live/counted) * 20; score = 100 -
        // meanLoss*60 - rttPenalty - redundancyPenalty, clamped
        // 0..100, rounded half away from zero (Kotlin roundToInt).
        // The inputs come from /v1/stats ("pathStats": Soar PathStat
        // entries with verified / suspended / candidate / rtt in
        // nanoseconds / loss 0..1).
        public static int ComputeQualityScore(System.Collections.Generic.List<ControlApiClient.StatsPath> paths, long serverSilentMs = 0)
        {
            if (paths == null) return -1;
            var liveRttMs = new System.Collections.Generic.List<long>();
            double lossSum = 0;
            int liveCount = 0;
            int counted = 0;
            foreach (var p in paths)
            {
                if (p == null) continue;
                if (!p.Candidate || p.Verified) counted++;
                if (!p.Verified || p.Suspended) continue;
                liveCount++;
                lossSum += p.Loss;
                liveRttMs.Add(p.RttNs / 1000000L);
            }
            if (liveCount == 0) return -1;
            if (serverSilentMs >= 10000) return 10;
            if (counted < liveCount) counted = liveCount;
            double meanLoss = lossSum / liveCount;
            liveRttMs.Sort();
            long medianRtt = liveRttMs[liveCount / 2];
            double rttPenalty = Math.Min(40.0, Math.Max(0.0, (medianRtt - 300L) / 20.0));
            double redundancyPenalty = (1.0 - (double)liveCount / counted) * 20.0;
            double score = 100.0 - meanLoss * 60.0 - rttPenalty - redundancyPenalty;
            if (score < 0) score = 0;
            if (score > 100) score = 100;
            return (int)Math.Round(score, MidpointRounding.AwayFromZero);
        }

        private void ApplyStatus(ControlApiClient.StatusInfo status, int? rawQualityScore, DateTime sampleAt)
        {
            // A poll that was in flight across a manual disconnect
            // (or core death) carries the pre-teardown "connected"
            // snapshot; applying it would flip the tracker back to
            // Proxy ready with no further poll to correct it. Drop
            // it. An unexpected drop while still _connected is not
            // affected: it arrives as status.Connected == false and
            // is applied below as Disconnected.
            if (_disconnecting || !_connected) return;
            // Smoothing, like Android (EMA alpha 0.3; reset when the
            // raw score is -1, i.e. no live verified path).
            if (rawQualityScore.HasValue)
            {
                if (rawQualityScore.Value < 0)
                {
                    _smoothedQualityScore = null;
                    _qualityScore = -1;
                }
                else
                {
                    double s = _smoothedQualityScore.HasValue
                        ? _smoothedQualityScore.Value * 0.7 + rawQualityScore.Value * 0.3
                        : rawQualityScore.Value;
                    _smoothedQualityScore = s;
                    _qualityScore = (int)Math.Round(s, MidpointRounding.AwayFromZero);
                }
            }
            if (!status.Connected)
            {
                _qualityScore = -1;
                _smoothedQualityScore = null;
            }
            CoreConnectionState state;
            if (!status.Connected) state = CoreConnectionState.Disconnected;
            else if (_connecting) state = CoreConnectionState.Connecting;
            else if (_disconnecting) state = CoreConnectionState.Disconnecting;
            else if (status.State == "connecting") state = CoreConnectionState.Connecting;
            else if (status.State == "connected") state = CoreConnectionState.Connected;
            else state = CoreConnectionState.Disconnected;

            long silentMs = status.ServerSilentMs < 0 ? 0 : status.ServerSilentMs;
            _statusTracker.Update(state, silentMs, status.ServerEverAuth, killSwitchHolding: false, isStatsTick: true);
            LogDisplayTransition();
            // Instant speed from the wire-counter delta over the
            // real time since the previous sample (1 s visible,
            // 5 s hidden without the speed tooltip, longer after a
            // slow poll — the division keeps it a true per-second
            // rate in every case). Counter reset (reconnect) or a
            // stale baseline restarts sampling at 0.
            if (status.Connected && _hasRateSample &&
                status.WireDown >= _lastWireDown && status.WireUp >= _lastWireUp)
            {
                double seconds = (sampleAt - _lastRateSampleAt).TotalSeconds;
                if (seconds >= 0.2 && seconds <= 30)
                {
                    DownRate = (status.WireDown - _lastWireDown) / seconds;
                    UpRate = (status.WireUp - _lastWireUp) / seconds;
                }
                else { DownRate = 0; UpRate = 0; }
            }
            else { DownRate = 0; UpRate = 0; }
            _lastWireDown = status.WireDown;
            _lastWireUp = status.WireUp;
            _lastRateSampleAt = sampleAt;
            _hasRateSample = status.Connected;
            LastStatus = status;
            RaiseStatus(status);
        }

        // ---- Core death ----

        private void OnCoreExited()
        {
            if (_exiting) return;
            if (_core != null && !_core.IsRunning && _connected)
            {
                _pollTimer.Stop();
                OnCoreDead("the core process exited");
            }
        }

        private void OnCoreDead(string reason)
        {
            if (_coreDead) return;
            _coreDead = true;
            _connected = false;
            _connecting = false;
            _currentServer = null;
            // The tracker must not keep the last healthy state: the
            // Home tag reads CurrentDisplay and no poll will run
            // again to correct it.
            _statusTracker.Update(CoreConnectionState.Disconnected, 0, false, false);
            LogDisplayTransition();
            RaiseDisplayStatusChanged();
            ResetRates();
            _qualityScore = -1;
            _smoothedQualityScore = null;
            Log("ERROR: the core died (" + reason + "). Restoring the system proxy and showing a clear error — not silently staying disconnected.");
            if (SystemProxyOn)
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                SystemProxyOn = false;
                Log("System proxy restore: " + summary);
            }
            RaiseConnectionChanged();
            if (CoreDied != null) CoreDied(this, reason);
        }

        // Android-parity server test via the core probe tunnel.
        // Returns latency ms, or -1 when unreachable.
        public async Task<long> TestServerAsync(StoredServer server, AppSettings settings)
        {
            if (server == null) return -1;
            if (!await EnsureCoreAsync().ConfigureAwait(false)) return -1;
            try
            {
                ControlApiClient.TestServerResult result =
                    await _api.TestServerAsync(server.ToScanStartRequest(settings)).ConfigureAwait(false);
                return result != null && result.Ok ? result.LatencyMs : -1;
            }
            catch (Exception ex)
            {
                Log("ERROR: server test failed: " + ex.Message);
                return -1;
            }
        }

        // ---- Resolver scan ----

        public async Task<ControlApiClient.ScanInfo> GetScanAsync()
        {
            if (_api == null) return new ControlApiClient.ScanInfo();
            return await _api.GetScanAsync().ConfigureAwait(false);
        }

        // Starts a resolver scan. Like Android it works while
        // disconnected: the core sidecar is started if needed and
        // the selected server's config is sent, so the scan vets
        // resolvers against that server without a tunnel. While
        // connected the core scans on the live tunnel as before.
        public async Task<bool> ScanStartAsync(StoredServer server, AppSettings settings)
        {
            if (server == null) return false;
            // A mode with nothing to scan (Network mode with no network
            // DNS, an empty Custom / Import list) says so instead of
            // falling back to the bundled list.
            string planError;
            ControlApiClient.ScanStartRequest scanRequest = server.ToScanStartRequest(settings, out planError);
            if (planError != null)
            {
                Log("ERROR: scan not started: " + planError);
                Toast.Show(planError);
                return false;
            }
            if (!await EnsureCoreAsync().ConfigureAwait(false)) return false;
            try
            {
                await _api.ScanStartAsync(scanRequest).ConfigureAwait(false);
                Log("Resolver scan started (mode: " + settings.ScanOver +
                    ", " + (_connected ? "on the live tunnel" : "standalone") + ").");
                EventHandler started = ScanStarted;
                if (started != null) started(this, EventArgs.Empty);
                return true;
            }
            catch (Exception ex)
            {
                Log("ERROR: could not start the scan: " + ex.Message);
                return false;
            }
        }

        public async Task ScanStopAsync()
        {
            if (_api == null) return;
            try { await _api.ScanStopAsync().ConfigureAwait(false); Log("Resolver scan stopped by the user."); }
            catch (Exception ex) { Log("Scan stop error (ignored): " + ex.Message); }
        }

        public async Task ScanPauseAsync()
        {
            if (_api == null) return;
            try { await _api.ScanPauseAsync().ConfigureAwait(false); Log("Resolver scan paused."); }
            catch (Exception ex) { Log("Scan pause error (ignored): " + ex.Message); }
        }

        public async Task ScanResumeAsync()
        {
            if (_api == null) return;
            try { await _api.ScanResumeAsync().ConfigureAwait(false); Log("Resolver scan resumed."); }
            catch (Exception ex) { Log("Scan resume error (ignored): " + ex.Message); }
        }

        // ---- Network test + geo files (1.0.5 core endpoints) ----

        public async Task<EndpointStartResult> NetTestStartAsync(string systemResolvers, string resolvers, string zone, string pubkey)
        {
            var result = new EndpointStartResult();
            if (_api == null) return result;
            try
            {
                await _api.NetTestStartAsync(new ControlApiClient.NetTestStartRequest
                {
                    SystemResolvers = systemResolvers ?? string.Empty,
                    Resolvers = resolvers ?? string.Empty,
                    Zone = zone,
                    Pubkey = pubkey
                }).ConfigureAwait(false);
                result.Started = true;
                return result;
            }
            catch (ControlApiClient.ApiException ex)
            {
                if (ex.StatusCode == 404) result.NoEndpoint = true;
                else if (ex.StatusCode == 409) result.AlreadyRunning = true;
                else { result.Error = ex.Message; Log("ERROR: could not start the network test: " + ex.Message); }
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Log("ERROR: could not start the network test: " + ex.Message);
                return result;
            }
        }

        public async Task<ControlApiClient.NetTestResult> GetNetTestAsync()
        {
            if (_api == null) return null;
            return await _api.GetNetTestAsync().ConfigureAwait(false);
        }

        public async Task NetTestStopAsync()
        {
            if (_api == null) return;
            try { await _api.NetTestStopAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log("Network test stop error (ignored): " + ex.Message); }
        }

        public async Task<EndpointStartResult> GeoRefreshAsync()
        {
            var result = new EndpointStartResult();
            if (_api == null) return result;
            try
            {
                await _api.GeoRefreshAsync().ConfigureAwait(false);
                result.Started = true;
                return result;
            }
            catch (ControlApiClient.ApiException ex)
            {
                if (ex.StatusCode == 404) result.NoEndpoint = true;
                else if (ex.StatusCode == 409) result.AlreadyRunning = true;
                else { result.Error = ex.Message; Log("ERROR: could not start the geo update: " + ex.Message); }
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                Log("ERROR: could not start the geo update: " + ex.Message);
                return result;
            }
        }

        public async Task<ControlApiClient.GeoFilesInfo> GetGeoAsync()
        {
            if (_api == null) return null;
            return await _api.GetGeoAsync().ConfigureAwait(false);
        }

        // Outcome of a NetTestStartAsync / GeoRefreshAsync call: the
        // caller needs more than true/false — 404 means the core has
        // no such endpoint (old core: fall back), 409 means one is
        // already running (just poll for it).
        public sealed class EndpointStartResult
        {
            public bool Started { get; set; }
            public bool NoEndpoint { get; set; }
            public bool AlreadyRunning { get; set; }
            public string Error { get; set; }
        }

        // ---- System proxy (WinINet; honest label: only apps that use the
        // system proxy are covered — SOCKS is never set in WinINet). ----

        public bool SetSystemProxy(bool enable, int httpPort = 8080)
        {
            if (enable == SystemProxyOn) return true;
            if (enable)
            {
                var applied = new SystemProxy.ProxySetting
                {
                    Enabled = true,
                    ProxyServer = SystemProxy.ProxyServerForPort(httpPort),
                    Bypass = SystemProxy.ProxyBypass
                };
                try
                {
                    bool rasFailed;
                    var previous = SystemProxy.GetCurrent(null);
                    ProxyRestoreStore.SaveBeforeApply(previous, applied);
                    var results = SystemProxy.SetForAllConnections(applied, out rasFailed);
                    int okCount = 0;
                    foreach (var r in results) if (r.Value) okCount++;
                    // Read back the LAN entry and verify WinINet stored
                    // exactly what was applied; a mismatch (the old
                    // ANSI/Unicode bug stored address "h", port 80)
                    // must surface as failure, not silent success.
                    var readBack = SystemProxy.GetCurrent(null);
                    if (!readBack.Enabled || !string.Equals(readBack.ProxyServer, applied.ProxyServer, StringComparison.Ordinal))
                    {
                        Log("ERROR: system proxy read-back mismatch (stored: " + readBack + ").");
                        ProxyRestoreStore.RestoreIfNeeded();
                        return false;
                    }
                    SystemProxyOn = true;
                    Log("System proxy set on " + okCount + "/" + results.Count + " connection(s)" +
                        (rasFailed ? " (RAS enumeration failed; LAN only)" : "") + ".");
                    return true;
                }
                catch (Exception ex)
                {
                    Log("ERROR: could not set the system proxy: " + ex.Message);
                    return false;
                }
            }
            else
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                SystemProxyOn = false;
                Log("System proxy restore: " + summary);
                return true;
            }
        }
    }
}
