using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace UnbarWindows
{
    // Owns the unbar-core sidecar lifecycle, the control API, connect /
    // disconnect, status polling, the system-proxy set/restore, and
    // (1.0.6) the VPN service orchestration: prepare (WFP kill/DNS
    // hold) -> core connect in VPN mode -> service start with the
    // returned internal SOCKS port, with fail-closed rollback and
    // mode switching that never runs Proxy and VPN together. The
    // pages and the shell share this one source of truth instead of
    // each driving the core or the service themselves.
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
        private readonly VpnServiceClient _vpn = new VpnServiceClient();
        private bool _connecting;
        private bool _disconnecting;
        private bool _switching;
        private bool _connected;
        private bool _coreDead;
        private bool _exiting;
        private bool _polling;
        private int _pollFailures;
        private int _servicePollFailures;
        private bool _handlingServiceFailure;
        private StoredServer _currentServer;

        // Mode / VPN state. _activeMode is the mode of the live
        // (or in-flight) connection; while disconnected it keeps
        // the last selected mode so the display and the proxy-only
        // UI follow the selector. _vpnVerified is true only after
        // a service status poll confirmed state=running with the
        // expected kill-switch / LAN-direct values — Protected is
        // never shown without it. _killSwitchHolding means the
        // WFP hold is installed with no verified tunnel up:
        // traffic is blocked and the UI offers release/retry; it
        // is never released silently.
        private ConnectionMode _activeMode = ConnectionMode.Proxy;
        private bool _vpnVerified;
        private bool _killSwitchHolding;
        private string _vpnServiceState = "idle";
        private bool? _vpnServiceAvailable;
        private string _coreArch = "amd64";
        private bool _activeKillSwitch = true;
        private bool _activeLanDirect = true;
        private bool _systemProxyPreference;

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
        // Raised on whatever thread produced the line (the core's
        // stderr reader, a poll continuation, the UI thread).
        public event EventHandler<string> LogLine;
        public event EventHandler<string> CoreDied;
        public event EventHandler<bool> ConnectionChanged;
        // Raised (on any thread) after a resolver scan started, from
        // Home or Settings, so the other page notices it.
        public event EventHandler ScanStarted;
        // Raised (UI thread) whenever mode / VPN-service / hold
        // state changes, so the sidebar selector, the hold panel
        // and the proxy-only UI repaint at once.
        public event EventHandler VpnStateChanged;
        // A Strings key the shell should toast (service failure,
        // hold after core death): failures that happen outside a
        // connect call the user is already watching.
        public event EventHandler<string> UserMessageKey;
        // The system-proxy preference was captured from the
        // physical setting (entering VPN mode); the shell
        // persists it so it survives a restart.
        public event EventHandler<bool> SystemProxyPreferenceChanged;

        public bool IsConnected { get { return _connected; } }
        public bool IsConnecting { get { return _connecting || _switching; } }
        public bool IsSwitching { get { return _switching; } }
        public bool IsBusy { get { return _connecting || _disconnecting || _switching; } }
        public ConnectionMode ActiveMode { get { return _activeMode; } }
        public bool KillSwitchHolding { get { return _killSwitchHolding; } }
        public bool VpnVerified { get { return _vpnVerified; } }
        public string VpnServiceState { get { return _vpnServiceState; } }
        public bool? VpnServiceAvailable { get { return _vpnServiceAvailable; } }
        // Strings key for the last connect/switch failure, or
        // null. Callers toast it; the detail stays in the log
        // (without credentials, zone, key or bypass entries).
        public string LastErrorKey { get; private set; }
        public bool SystemProxyPreference
        {
            get { return _systemProxyPreference; }
            set { _systemProxyPreference = value; }
        }
        public bool IsCoreRunning { get { return _core != null && _core.IsRunning; } }
        public bool SystemProxyOn { get; private set; }
        public DisplayStatus CurrentDisplay { get { return _statusTracker.Current; } }
        public StoredServer CurrentServer { get { return _currentServer; } }
        // (Android pinSessionPool) The pool the live session saves its
        // verified resolvers into, pinned when its connect request was
        // built (ResolverLists.PoolKey; null = none, e.g. Network mode
        // without a network), and the probe list handed to the core at
        // that connect. Set before ConnectionChanged(true) is raised.
        public string SessionPoolKey { get; private set; }
        public string SessionProbeResolvers { get; private set; }
        // Last /v1/status seen (poll or one-off fetch); Settings
        // reads the core's effective Auto values from it.
        public ControlApiClient.StatusInfo LastStatus { get; private set; }

        // One-off status fetch for pages that need core-measured
        // values while disconnected (Settings Auto DNS/MTU lines),
        // where the 1 s poll does not run.
        public async Task<ControlApiClient.StatusInfo> FetchStatusOnceAsync()
        {
            try
            {
                if (!await EnsureCoreAsync().ConfigureAwait(false) || _api == null) return LastStatus;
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
            RaiseOnUi(() => _pollTimer.Stop());
            if (_api != null) _api.Dispose();
            if (_core != null) _core.Dispose();
        }

        // Every event is raised on the UI thread through here, and
        // a throwing subscriber can never poison the background
        // operation that raised it (a connect must not roll back
        // because a page repaint threw, and the 1 s poll must not
        // crash the app). Log lines are not marshalled at all: see
        // Log (they are frequent and nothing depends on them).
        private void RaiseOnUi(Action raise)
        {
            if (_dispatcher.CheckAccess())
            {
                try { raise(); } catch (Exception) { }
            }
            else
            {
                try { _dispatcher.Invoke(() => { try { raise(); } catch (Exception) { } }); }
                catch (Exception) { /* dispatcher shutting down */ }
            }
        }

        private void Log(string message)
        {
            EventHandler<string> handler = LogLine;
            if (handler == null) return;
            // (1.0.8-beta3) Raised on the caller's thread: the only
            // subscriber (AppState.OnLog) is thread-safe and only
            // queues the line. Posting every line to the UI thread
            // (one dispatcher item per core stderr line, at Normal
            // priority, above input and rendering) is what froze the
            // window under the core's diagnostic trace.
            try { handler(this, message); } catch (Exception) { }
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
            EventHandler<ControlApiClient.StatusInfo> handler = StatusUpdated;
            if (handler != null) RaiseOnUi(() => handler(this, status));
        }

        private void RaiseConnectionChanged()
        {
            EventHandler<bool> handler = ConnectionChanged;
            bool connected = _connected;
            if (handler != null) RaiseOnUi(() => handler(this, connected));
        }

        // Abandoned tasks (timeout races, early poll returns) must
        // have their fault observed, or it surfaces later as an
        // unobserved-exception dialog at GC time.
        internal static void ObserveFault(Task task)
        {
            if (task == null) return;
            task.ContinueWith(t => { var ignored = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted);
        }

        // Marshals to the UI thread like the other events; safe to
        // call from the thread pool (connect/disconnect continuations)
        // and from the UI thread (core-death path).
        private void RaiseDisplayStatusChanged()
        {
            EventHandler<DisplayStatus> handler = DisplayStatusChanged;
            if (handler == null) return;
            DisplayStatus current = _statusTracker.Current;
            RaiseOnUi(() => handler(this, current));
        }

        private void RaiseVpnStateChanged()
        {
            EventHandler handler = VpnStateChanged;
            if (handler == null) return;
            RaiseOnUi(() => handler(this, EventArgs.Empty));
        }

        private void RaiseUserMessage(string key)
        {
            EventHandler<string> handler = UserMessageKey;
            if (handler == null || string.IsNullOrEmpty(key)) return;
            RaiseOnUi(() => handler(this, key));
        }

        // One place that feeds the tracker, so every transition
        // carries the mode, the verified-service flag and the
        // kill-switch hold. Without this a stray call could show
        // Protected for an unverified VPN or Proxy ready while
        // the hold is blocking traffic.
        private void UpdateDisplay(
            CoreConnectionState state, long silentMs, bool everAuth,
            bool isStatsTick = false)
        {
            _statusTracker.Update(state, silentMs, everAuth,
                _killSwitchHolding, isStatsTick, _activeMode, _vpnVerified);
            LogDisplayTransition();
        }

        private static string RandomHex(int byteCount)
        {
            byte[] bytes = new byte[byteCount];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            var sb = new System.Text.StringBuilder(byteCount * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        // ---- Core lifecycle ----

        public string FindCoreExe()
        {
            return CoreProcess.FindCoreExe();
        }

        // How many times a core process was started: a scan that saw
        // this change under it ran on a core that is gone.
        private int _coreStarts;
        public int CoreStarts { get { return Volatile.Read(ref _coreStarts); } }

        public async Task<bool> EnsureCoreAsync()
        {
            if (_core != null && _core.IsRunning && _api != null) return true;
            _coreDead = false;
            _core = new CoreProcess();
            _core.LogLine += (sender, line) => Log(line);
            _core.Exited += (sender, e) => RaiseOnUi(() => OnCoreExited());
            try
            {
                string coreExe = CoreProcess.FindCoreExe();
                if (coreExe == null)
                {
                    Log("ERROR: unbar-core.exe not found next to UnbarWindows.exe. " +
                        "Copy the amd64, x86 or ARM64 unbar-core exe next to this exe and restart.");
                    return false;
                }
                _coreArch = CoreProcess.ArchForExe(coreExe);
                int port = await _core.StartAsync(coreExe, 1080, 8080).ConfigureAwait(false);
                Interlocked.Increment(ref _coreStarts);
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

        // ---- Connect / Disconnect / mode switch ----
        //
        // One serialized state machine: _connecting / _disconnecting /
        // _switching guard every entry point (Home, tray, sidebar
        // selector), so rapid clicks can never interleave a prepare
        // with a release. Proxy and VPN are never active together:
        // a switch fully stops the current mode before starting the
        // other on the same server, and a failed switch stays
        // disconnected — with the kill-switch hold kept (blocked,
        // explicit release/retry in the UI) whenever the kill
        // switch is on. The hold is released silently in exactly
        // two cases: an intentional disconnect, and a Proxy
        // connection that has just succeeded after a VPN->Proxy
        // switch.

        public async Task<bool> ConnectAsync(StoredServer server, AppSettings settings)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (_connected || IsBusy) return false;
            return await ConnectInternalAsync(
                server, settings, settings.EffectiveConnectionMode)
                .ConfigureAwait(false);
        }

        // Sidebar selector entry point. The caller has already
        // persisted the new mode. Disconnected: the choice is
        // saved at once, the system proxy is turned off when
        // entering VPN (preference kept), and VPN availability is
        // probed so a per-user/portable install gets the honest
        // message immediately instead of at Connect time.
        // Connected: stop the current mode, start the other on
        // the same server; failure stays disconnected/blocked.
        public async Task<bool> SwitchModeAsync(
            StoredServer server, AppSettings settings, ConnectionMode target)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (IsBusy) return false;
            LastErrorKey = null;
            if (!_connected)
            {
                _activeMode = target;
                if (target == ConnectionMode.Vpn)
                {
                    CaptureSystemProxyPreference();
                    if (SystemProxyOn) SetSystemProxy(false);
                    bool available = await RefreshVpnServiceStateAsync()
                        .ConfigureAwait(false);
                    RaiseVpnStateChanged();
                    if (!available)
                    {
                        LastErrorKey = "vpn_unavailable";
                        return false;
                    }
                    return true;
                }
                RaiseVpnStateChanged();
                return true;
            }
            if (target == _activeMode) return true;
            StoredServer current = _currentServer ?? server;
            if (current == null) return false;

            _switching = true;
            RaiseVpnStateChanged();
            try
            {
                // VPN -> Proxy keeps the WFP hold until the proxy
                // connection succeeds (ConnectInternal releases it
                // then, and only then). Proxy -> VPN has no hold
                // to keep: prepare installs it before the core
                // connects.
                bool holdAfterStop = _activeMode == ConnectionMode.Vpn &&
                    settings.KillSwitchEnabled;
                await DisconnectInternalAsync(holdAfterStop).ConfigureAwait(false);
                return await ConnectInternalAsync(current, settings, target)
                    .ConfigureAwait(false);
            }
            finally
            {
                _switching = false;
                RaiseVpnStateChanged();
                RaiseDisplayStatusChanged();
            }
        }

// Auto-switch entry point: move the live session to another
        // server (or reconnect the same one) without changing the
        // mode. Same serialized switch as a mode change: the
        // current mode stops fully first, a VPN session with the
        // kill switch on keeps the WFP hold across the move, and a
        // failure stays disconnected/blocked — never silently
        // released, never both modes at once. The user's selected
        // server is not touched here; CurrentServer is the session
        // server and is the only thing that changes.
        public async Task<bool> SwitchServerAsync(
            StoredServer server, AppSettings settings)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (!_connected || IsBusy) return false;
            LastErrorKey = null;
            _switching = true;
            RaiseVpnStateChanged();
            try
            {
                bool holdAfterStop = _activeMode == ConnectionMode.Vpn &&
                    settings.KillSwitchEnabled;
                ConnectionMode mode = _activeMode;
                await DisconnectInternalAsync(holdAfterStop).ConfigureAwait(false);
                return await ConnectInternalAsync(server, settings, mode)
                    .ConfigureAwait(false);
            }
            finally
            {
                _switching = false;
                RaiseVpnStateChanged();
                RaiseDisplayStatusChanged();
            }
        }

        // Drives the core's Auto-switch policy (/v1/failover).
        // Returns null when the core is unavailable: the caller
        // treats that as "no verdict" and never switches blind.
        public async Task<ControlApiClient.FailoverResult> FailoverAsync(
            ControlApiClient.FailoverRequest request)
        {
            if (request == null) return null;
            try
            {
                if (!await EnsureCoreAsync().ConfigureAwait(false) || _api == null)
                    return null;
                return await _api.FailoverAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("WARN: failover policy call failed: " + ex.Message);
                return null;
            }
        }

        private void CaptureSystemProxyPreference()
        {
            if (!SystemProxyOn || _systemProxyPreference) return;
            _systemProxyPreference = true;
            EventHandler<bool> handler = SystemProxyPreferenceChanged;
            if (handler != null) RaiseOnUi(() => handler(this, true));
        }

        private async Task<bool> ConnectInternalAsync(
            StoredServer server, AppSettings settings, ConnectionMode mode)
        {
            LastErrorKey = null;
            bool vpn = mode == ConnectionMode.Vpn;

            // Validate routing first: an invalid bypass list or
            // bandwidth cap must fail here, with a clear message,
            // not as an opaque core error. Entries are never
            // echoed or logged.
            string bypassNormalized;
            int bypassCount;
            string bypassError;
            if (!RoutingSettingsValidator.TryNormalizeBypassList(
                    settings.BypassList, out bypassNormalized,
                    out bypassCount, out bypassError))
            {
                LastErrorKey = "bypass_invalid";
                Log("ERROR: the custom bypass list is not valid; connect refused.");
                return false;
            }
            if (!RoutingSettingsValidator.IsValidBandwidth(settings.BwDown) ||
                !RoutingSettingsValidator.IsValidBandwidth(settings.BwUp))
            {
                LastErrorKey = "bw_invalid";
                Log("ERROR: a bandwidth cap is out of range; connect refused.");
                return false;
            }

            // Proxy credentials are only needed in Proxy mode. Auth
            // off sends empty credentials (stored ones kept in
            // DPAPI) with the explicit auth:false flag.
            bool authOn = settings.ProxyAuthEnabled;
            string proxyUser = !vpn && authOn ? settings.ProxyUser : string.Empty;
            string proxyPass = !vpn && authOn ? settings.ProxyPassword : string.Empty;
            if (!vpn && authOn &&
                (string.IsNullOrWhiteSpace(proxyUser) ||
                 string.IsNullOrWhiteSpace(proxyPass)))
            {
                LastErrorKey = "cred_empty";
                Log("ERROR: the proxy username and password must not be empty (Settings → Local proxy).");
                return false;
            }
            // The resolver plan first: a mode that cannot run (Network
            // mode with no network DNS, an empty Custom list) fails
            // here with a clear message, before anything starts
            // (before the VPN service is touched, in VPN mode too).
            ControlApiClient.ConnectRequest proxyRequest;
            string sessionPoolKey;
            string sessionProbe;
            try
            {
                proxyRequest = server.ToConnectRequest(settings, proxyUser, proxyPass, mode);
                sessionPoolKey = ResolverLists.PoolKey(settings);
                sessionProbe = proxyRequest.ProbeResolvers ?? string.Empty;
            }
            catch (InvalidOperationException ex)
            {
                LastErrorKey = "connect_failed";
                Log("ERROR: connect refused: " + ex.Message);
                Toast.Show(ex.Message);
                return false;
            }
            if (!await EnsureCoreAsync().ConfigureAwait(false))
            {
                LastErrorKey = "connect_failed";
                return false;
            }

            _connecting = true;
            _activeMode = mode;
            _activeKillSwitch = settings.KillSwitchEnabled;
            _activeLanDirect = settings.LanDirectEnabled;
            _vpnVerified = false;
            _servicePollFailures = 0;
            UpdateDisplay(CoreConnectionState.Connecting, 0, false);
            RaiseDisplayStatusChanged();
            RaiseVpnStateChanged();
            // Never log the zone/pubkey/config, credentials or
            // bypass entries: country, mode and counts only.
            Log("Connecting (mode: " + ConnectionModes.ToWire(mode) +
                ", country: " + (string.IsNullOrEmpty(server.Country) ? "?" : server.Country) +
                (vpn
                    ? ", kill switch: " + (_activeKillSwitch ? "on" : "off") +
                      ", LAN direct: " + (_activeLanDirect ? "on" : "off")
                    : ", LAN: " + (settings.Lan ? "on" : "off") +
                      ", proxy auth: " + (authOn ? "on" : "off") +
                      ", SOCKS port: " + settings.SocksPort +
                      ", HTTP port: " + settings.HttpPort) +
                ", geo bypass: " + (settings.BypassEnabled ? "on" : "off") +
                ", bypass entries: " + bypassCount +
                ", bandwidth caps KB/s: " + settings.BwDown + "/" + settings.BwUp +
                ", TCP mode: " + settings.TcpMode +
                ", DNS answer size: " + settings.DnsSize +
                ", MTU: " + settings.Mtu +
                ", resolvers: " + ResolverLists.Mode(settings) + ")...");

            bool coreConnected = false;
            bool prepareAttempted = false;
            try
            {
                if (!vpn)
                {
                    ControlApiClient.ConnectResult result = await _api.ConnectAsync(
                        proxyRequest).ConfigureAwait(false);
                    if (result != null && !string.IsNullOrEmpty(result.Mode) &&
                        !string.Equals(result.Mode, "proxy", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            "core connected in an unexpected mode");
                    coreConnected = true;
                }
                else
                {
                    // Entering VPN: the system proxy goes off first
                    // (preference kept for the return to Proxy).
                    CaptureSystemProxyPreference();
                    if (SystemProxyOn) SetSystemProxy(false);

                    int mtu = await ResolveMtuAsync(settings).ConfigureAwait(false);
                    prepareAttempted = true;
                    VpnServiceClient.Response prepared = await _vpn.PrepareAsync(
                        _activeKillSwitch, _activeLanDirect, _coreArch, mtu)
                        .ConfigureAwait(false);
                    _vpnServiceAvailable = true;
                    _vpnServiceState = prepared.State ?? "prepared";
                    if (prepared.PhysicalInterfaceIndex <= 0 ||
                        !(prepared.IsState("prepared") || prepared.IsState("held")) ||
                        prepared.KillSwitchActive != _activeKillSwitch ||
                        prepared.LanDirect != _activeLanDirect)
                    {
                        throw new VpnServiceClient.ServiceException(
                            "VPN service prepare did not verify (state " +
                            _vpnServiceState + ").");
                    }
                    // The hold is installed from here on; until the
                    // service is verified running, the display must
                    // not claim Protected.
                    _killSwitchHolding = _activeKillSwitch;
                    // (1.0.8-beta2) From here the best route may go to
                    // Wintun: "this network" is the physical interface
                    // the service pinned (Network-mode lists, pools and
                    // per-network settings).
                    NetworkIdentity.PinVpnSession(prepared.PhysicalInterfaceIndex, 0);

                    // Fresh per-session internal SOCKS credentials:
                    // crypto RNG hex, never stored, never logged.
                    string vpnUser = RandomHex(16);
                    string vpnPass = RandomHex(32);
                    ControlApiClient.ConnectRequest vpnRequest = server.ToConnectRequest(
                        settings, string.Empty, string.Empty,
                        mode, vpnUser, vpnPass, prepared.PhysicalInterfaceIndex);
                    // The session's pool and probe list follow the
                    // request actually sent (built on the pinned
                    // physical network).
                    sessionPoolKey = ResolverLists.PoolKey(settings);
                    sessionProbe = vpnRequest.ProbeResolvers ?? string.Empty;
                    ControlApiClient.ConnectResult result = await _api.ConnectAsync(
                        vpnRequest).ConfigureAwait(false);
                    coreConnected = true;
                    if (result == null || !result.Ok ||
                        !string.Equals(result.Mode, "vpn", StringComparison.OrdinalIgnoreCase) ||
                        result.VpnSocksPort < 1 || result.VpnSocksPort > 65535)
                    {
                        throw new InvalidOperationException(
                            "core did not return an internal SOCKS port for VPN mode");
                    }

                    VpnServiceClient.Response started = await _vpn.StartAsync(
                        _activeKillSwitch, _activeLanDirect, _coreArch,
                        result.VpnSocksPort, vpnUser, vpnPass, mtu)
                        .ConfigureAwait(false);
                    _vpnServiceState = started.State ?? "running";
                    if (!started.IsState("running") ||
                        started.AdapterInterfaceIndex <= 0 ||
                        started.PhysicalInterfaceIndex <= 0 ||
                        started.KillSwitchActive != _activeKillSwitch ||
                        started.LanDirect != _activeLanDirect)
                    {
                        throw new VpnServiceClient.ServiceException(
                            "VPN service start did not verify (state " +
                            _vpnServiceState + ").");
                    }
                    _vpnVerified = true;
                    _killSwitchHolding = false;
                    NetworkIdentity.PinVpnSession(started.PhysicalInterfaceIndex, started.AdapterInterfaceIndex);
                    Log("VPN service running (adapter verified, kill switch " +
                        (_activeKillSwitch ? "active" : "off") + ").");
                }

                SessionPoolKey = sessionPoolKey;
                SessionProbeResolvers = sessionProbe;
                _connected = true;
                _connecting = false;
                _currentServer = server;
                _pollFailures = 0;

                if (!vpn)
                {
                    // Restore the system-proxy preference now that
                    // the local proxy is answering.
                    if (settings.SystemProxy || _systemProxyPreference)
                    {
                        _systemProxyPreference = true;
                        if (!SetSystemProxy(true, settings.HttpPort))
                            Log("WARN: could not restore the system proxy; " +
                                "the local proxy itself is connected.");
                    }
                    // A kept kill-switch hold (VPN->Proxy switch or
                    // retry from the blocked state) is released
                    // only now, after the proxy connection
                    // succeeded. If the release fails the proxy
                    // stays connected but blocked, with the
                    // explicit release/retry path in the UI.
                    if (_killSwitchHolding)
                    {
                        bool released = await ReleaseHoldCoreAsync()
                            .ConfigureAwait(false);
                        if (!released)
                            LastErrorKey = "vpn_release_failed";
                    }
                }

                _dispatcher.Invoke(() =>
                {
                    ResetRates();
                    _pollTimer.Start();
                    Log("Connected (tunnel establishing in the background).");
                    RaiseConnectionChanged();
                });
                RaiseVpnStateChanged();
                RaiseDisplayStatusChanged();
                // First status right away instead of after the
                // first 1 s tick, so Authenticating / Proxy ready /
                // Protected show promptly.
                _ = PollOnceAsync();
                return true;
            }
            catch (Exception ex)
            {
                _connecting = false;
                _connected = false;
                _currentServer = null;
                NetworkIdentity.ClearVpnSession();
                _vpnVerified = false;
                bool unavailable = ex is VpnServiceClient.UnavailableException;
                if (unavailable) _vpnServiceAvailable = false;
                LastErrorKey = unavailable ? "vpn_unavailable"
                    : vpn ? "vpn_service_failed"
                    : "connect_failed";
                Log("ERROR: connect failed: " + ex.Message);

                // Roll back fail-closed. Core first (its tunnel
                // must not outlive a failed VPN start), then the
                // service: with the kill switch on, stop with
                // hold=true so traffic stays blocked with an
                // explicit release/retry path; with it off, stop
                // and release so the user is not trapped.
                if (coreConnected && _api != null)
                {
                    try { await _api.DisconnectAsync().ConfigureAwait(false); }
                    catch (Exception) { }
                }
                if (vpn && prepareAttempted && !unavailable)
                {
                    await RollbackVpnServiceAsync().ConfigureAwait(false);
                }
                else if (vpn && unavailable)
                {
                    // Prepare never reached a service, so no hold
                    // was installed by this attempt. A hold from
                    // an earlier failure stays as it was.
                    _vpnServiceState = "idle";
                }

                UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
                RaiseDisplayStatusChanged();
                RaiseVpnStateChanged();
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
            // The same validated list a connect sends (VPN and Proxy
            // alike); an invalid list leaves the live one unchanged
            // (the Geo page shows the error inline).
            string bypassNormalized;
            int bypassCount;
            string bypassError;
            bool bypassValid = RoutingSettingsValidator.TryNormalizeBypassList(
                settings.BypassList, out bypassNormalized, out bypassCount, out bypassError);
            if (!bypassValid)
                Log("WARN: the custom bypass list is not valid; the live list is unchanged.");
            try
            {
                await _api.LiveSettingsAsync(new ControlApiClient.LiveSettingsRequest
                {
                    GeoBypass = settings.BypassEnabled,
                    BypassDomains = bypassValid ? bypassNormalized : null,
                    UploadLimitBps = Math.Max(0, (long)settings.BwUp) * 1024L,
                    DownloadLimitBps = Math.Max(0, (long)settings.BwDown) * 1024L,
                    DiagnosticLogs = settings.LogsEnabled == true
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Live settings not applied (they apply on the next connect): " + ex.Message);
            }
        }

        // After a failed VPN connect: leave the service held when
        // the kill switch is on (blocked, explicit release/retry),
        // fully released when it is off. State is verified with a
        // status call whenever a step's outcome is uncertain.
        private async Task RollbackVpnServiceAsync()
        {
            try
            {
                VpnServiceClient.Response stopped = await _vpn.StopAsync(
                    _activeKillSwitch, _coreArch).ConfigureAwait(false);
                _vpnServiceState = stopped.State ?? _vpnServiceState;
                if (_activeKillSwitch)
                {
                    _killSwitchHolding =
                        stopped.IsState("held") || stopped.IsState("prepared");
                    if (!_killSwitchHolding)
                    {
                        // Stop reported idle despite hold=true: the
                        // hold is gone. That is the service's
                        // verified answer, not a silent release by
                        // the UI, but it must be loud in the log.
                        Log("WARN: VPN service stop did not keep the kill-switch hold.");
                    }
                    return;
                }
                await ReleaseHoldCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("ERROR: VPN service rollback failed: " + ex.Message);
                // Uncertain state: ask the service. Anything other
                // than idle counts as holding while the kill
                // switch is on, so the UI keeps the blocked state
                // and the release/retry path.
                try
                {
                    VpnServiceClient.Response status = await _vpn.StatusAsync(_coreArch)
                        .ConfigureAwait(false);
                    _vpnServiceAvailable = true;
                    _vpnServiceState = status.State ?? _vpnServiceState;
                    if (_activeKillSwitch)
                        _killSwitchHolding = !status.IsState("idle");
                    else if (!status.IsState("idle"))
                        await ReleaseHoldCoreAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    if (_activeKillSwitch) _killSwitchHolding = true;
                }
            }
        }

        // Release the hold without the busy guards (callers own
        // the state machine). True when the service verified
        // idle afterwards. Never called silently except after a
        // successful Proxy connect or an intentional disconnect.
        private async Task<bool> ReleaseHoldCoreAsync()
        {
            try
            {
                VpnServiceClient.Response status = await _vpn.StatusAsync(_coreArch)
                    .ConfigureAwait(false);
                _vpnServiceAvailable = true;
                _vpnServiceState = status.State ?? _vpnServiceState;
                if (status.IsState("running"))
                {
                    VpnServiceClient.Response stopped = await _vpn.StopAsync(
                        false, _coreArch).ConfigureAwait(false);
                    _vpnServiceState = stopped.State ?? _vpnServiceState;
                }
                if (!_vpnServiceState.Equals("idle", StringComparison.OrdinalIgnoreCase))
                {
                    VpnServiceClient.Response released = await _vpn.ReleaseAsync(_coreArch)
                        .ConfigureAwait(false);
                    _vpnServiceState = released.State ?? _vpnServiceState;
                }
                bool idle = string.Equals(_vpnServiceState, "idle",
                    StringComparison.OrdinalIgnoreCase);
                if (idle) _killSwitchHolding = false;
                return idle;
            }
            catch (VpnServiceClient.UnavailableException)
            {
                _vpnServiceAvailable = false;
                return false;
            }
            catch (Exception ex)
            {
                Log("ERROR: releasing the kill-switch hold failed: " + ex.Message);
                return false;
            }
        }

        // Explicit user action from the hold panel: release the
        // kill-switch hold while disconnected (or while a Proxy
        // connection is up but blocked by a failed release).
        // Refused while VPN is connected — that would drop the
        // kill switch under a live tunnel.
        public async Task<bool> ReleaseHoldAsync()
        {
            if (IsBusy) return false;
            if (_connected && _activeMode == ConnectionMode.Vpn) return false;
            LastErrorKey = null;
            bool released = await ReleaseHoldCoreAsync().ConfigureAwait(false);
            if (!released) LastErrorKey = "vpn_release_failed";
            if (_connected && LastStatus != null)
            {
                UpdateDisplay(CoreConnectionState.Connected,
                    LastStatus.ServerSilentMs < 0 ? 0 : LastStatus.ServerSilentMs,
                    LastStatus.ServerEverAuth);
            }
            else
            {
                UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
            }
            RaiseDisplayStatusChanged();
            RaiseVpnStateChanged();
            if (released) _ = PollOnceAsync();
            return released;
        }

        // Probe the service (startup, disconnected mode switch):
        // discovers a hold left by a previous run/crash so the UI
        // shows the blocked state with release/retry instead of
        // pretending the network is free. Returns availability.
        public async Task<bool> RefreshVpnServiceStateAsync()
        {
            if (string.IsNullOrEmpty(_coreArch) || _coreArch == "amd64")
            {
                string exe = CoreProcess.FindCoreExe();
                if (exe != null) _coreArch = CoreProcess.ArchForExe(exe);
            }
            try
            {
                VpnServiceClient.Response status = await _vpn.StatusAsync(_coreArch)
                    .ConfigureAwait(false);
                _vpnServiceAvailable = true;
                _vpnServiceState = status.State ?? "idle";
                if (!_connected && !IsBusy)
                {
                    // prepared/held/running with no live tunnel in
                    // this process: traffic is held or routed to a
                    // dead bridge. Blocked until release/retry.
                    _killSwitchHolding = !status.IsState("idle");
                    UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
                    RaiseDisplayStatusChanged();
                }
                RaiseVpnStateChanged();
                return true;
            }
            catch (VpnServiceClient.UnavailableException)
            {
                _vpnServiceAvailable = false;
                RaiseVpnStateChanged();
                return false;
            }
            catch (Exception ex)
            {
                Log("ERROR: VPN service status failed: " + ex.Message);
                RaiseVpnStateChanged();
                return false;
            }
        }

        private async Task<int> ResolveMtuAsync(AppSettings settings)
        {
            int manual;
            if (int.TryParse(settings.Mtu, out manual) && manual > 0)
                return Math.Max(1280, Math.Min(1500, manual));
            // Auto: the core's measured effective MTU (interface
            // MTU minus tunnel overhead, clamped by the core).
            try
            {
                ControlApiClient.StatusInfo status = await _api.GetStatusAsync()
                    .ConfigureAwait(false);
                if (status != null && status.EffectiveMtu > 0)
                    return Math.Max(1280, Math.Min(1500, status.EffectiveMtu));
            }
            catch (Exception) { }
            return 1400;
        }

        public async Task DisconnectAsync()
        {
            if (!_connected && !_connecting) return;
            if (IsBusy && !_connected) return;
            // Intentional disconnect: the hold is released as part
            // of it (the user asked for their network back).
            await DisconnectInternalAsync(holdAfter: false).ConfigureAwait(false);
        }

        private async Task DisconnectInternalAsync(bool holdAfter)
        {
            _disconnecting = true;
            // Manual disconnect reads Disconnected at once — before
            // the core call returns — and no new poll starts during
            // teardown. (A poll already in flight is dropped by the
            // guard in ApplyStatus, so it cannot resurrect
            // "Proxy ready" / "Protected" after the tag flipped.)
            _dispatcher.Invoke(() => _pollTimer.Stop());
            UpdateDisplay(CoreConnectionState.Disconnecting, 0, false);
            RaiseDisplayStatusChanged();
            bool wasVpn = _activeMode == ConnectionMode.Vpn;
            try
            {
                // Core first: while the service still routes into
                // the bridge, stopping the core fails closed
                // instead of opening a direct-traffic window.
                if (_api != null) await _api.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Disconnect error (ignored): " + ex.Message);
            }
            if (wasVpn)
            {
                try
                {
                    VpnServiceClient.Response stopped = await _vpn.StopAsync(
                        holdAfter, _coreArch).ConfigureAwait(false);
                    _vpnServiceAvailable = true;
                    _vpnServiceState = stopped.State ?? _vpnServiceState;
                    if (holdAfter)
                    {
                        _killSwitchHolding =
                            stopped.IsState("held") || stopped.IsState("prepared");
                        if (!_killSwitchHolding)
                            Log("WARN: VPN service stop did not keep the kill-switch hold.");
                    }
                    else
                    {
                        bool released = await ReleaseHoldCoreAsync()
                            .ConfigureAwait(false);
                        if (!released)
                        {
                            _killSwitchHolding = true;
                            LastErrorKey = "vpn_release_failed";
                            RaiseUserMessage("vpn_release_failed");
                        }
                    }
                }
                catch (VpnServiceClient.UnavailableException)
                {
                    _vpnServiceAvailable = false;
                    if (holdAfter) _killSwitchHolding = true;
                    Log("ERROR: VPN service unavailable during disconnect.");
                }
                catch (Exception ex)
                {
                    Log("ERROR: VPN service stop failed: " + ex.Message);
                    _killSwitchHolding = true;
                    LastErrorKey = "vpn_release_failed";
                    RaiseUserMessage("vpn_release_failed");
                }
            }
            else if (SystemProxyOn)
            {
                // Physical system proxy off on disconnect; the
                // preference is kept and restored on the next
                // Proxy connect.
                SetSystemProxy(false);
            }
            _disconnecting = false;
            _connected = false;
            _connecting = false;
            _currentServer = null;
            NetworkIdentity.ClearVpnSession();
            _vpnVerified = false;
            UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
            RaiseDisplayStatusChanged();
            RaiseVpnStateChanged();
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
            // Intentional exit releases the VPN hold (best effort;
            // if the service cannot be reached, the next launch
            // discovers the hold via RefreshVpnServiceStateAsync
            // and shows the release/retry path).
            try
            {
                if (_connected || _connecting)
                    await DisconnectInternalAsync(holdAfter: false)
                        .ConfigureAwait(false);
                else if (_killSwitchHolding)
                    await ReleaseHoldCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("ERROR: VPN cleanup on exit failed: " + ex.Message);
            }
            if (SystemProxyOn) SetSystemProxy(false);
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
                    ObserveFault(statsTask);
                    _pollFailures++;
                    if (_pollFailures >= MaxConsecutivePollFailures)
                    {
                        RaiseOnUi(() => _pollTimer.Stop());
                        _ = OnCoreDeadAsync("status polling failed " + MaxConsecutivePollFailures + " times in a row");
                    }
                    return;
                }
                // VPN mode: Protected requires the service
                // verified running on every poll, with the
                // kill-switch / LAN-direct values the session
                // started with. A service that reports anything
                // else (idle/prepared/held, wrong flags) is a
                // failure at once; a status call that merely
                // fails marks the VPN unverified (never Protected)
                // and only tears down after repeated failures, so
                // one slow pipe answer cannot kill a healthy
                // tunnel — but it also cannot keep claiming
                // Protected while unverified.
                if (_connected && _activeMode == ConnectionMode.Vpn &&
                    !_disconnecting && !_switching)
                {
                    bool serviceOk = await VerifyVpnServiceAsync()
                        .ConfigureAwait(false);
                    if (!serviceOk) { ObserveFault(statsTask); return; }
                    if (!status.Connected)
                    {
                        // The core tunnel dropped under a running
                        // VPN service: tear down fail-closed
                        // instead of routing into a dead bridge
                        // while claiming a live session.
                        ObserveFault(statsTask);
                        await HandleVpnServiceFailureAsync(
                            "core tunnel dropped").ConfigureAwait(false);
                        return;
                    }
                }
                DateTime sampleAt = DateTime.UtcNow;
                int? rawQualityScore = null;
                if (!status.Connected) ObserveFault(statsTask);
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
            catch (Exception ex)
            {
                // The poll runs every second from a timer lambda
                // (async void): an escaping exception here used to
                // close the whole app. Log and keep polling.
                Log("Status poll error (ignored): " + ex.Message);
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

            // The core's mode echo must agree with the mode this
            // session started in; a mismatch means the tunnel is
            // not what the UI claims, so VPN verification drops.
            if (_activeMode == ConnectionMode.Vpn && status.Connected &&
                !string.IsNullOrEmpty(status.Mode) &&
                !string.Equals(status.Mode, "vpn", StringComparison.OrdinalIgnoreCase))
            {
                _vpnVerified = false;
            }
            long silentMs = status.ServerSilentMs < 0 ? 0 : status.ServerSilentMs;
            UpdateDisplay(state, silentMs, status.ServerEverAuth, isStatsTick: true);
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

        // ---- VPN service verification / failure ----

        // One service status check during a VPN session. True
        // when the session may continue (verified running, or a
        // transient status failure below the teardown threshold
        // with verification dropped). False when the failure
        // handler has torn the session down fail-closed.
        private async Task<bool> VerifyVpnServiceAsync()
        {
            try
            {
                VpnServiceClient.Response status = await _vpn.StatusAsync(_coreArch)
                    .ConfigureAwait(false);
                _vpnServiceAvailable = true;
                _vpnServiceState = status.State ?? _vpnServiceState;
                bool verified = status.IsState("running") &&
                    status.AdapterInterfaceIndex > 0 &&
                    status.PhysicalInterfaceIndex > 0 &&
                    status.KillSwitchActive == _activeKillSwitch &&
                    status.LanDirect == _activeLanDirect;
                if (verified)
                {
                    _servicePollFailures = 0;
                    NetworkIdentity.PinVpnSession(status.PhysicalInterfaceIndex, status.AdapterInterfaceIndex);
                    if (!_vpnVerified)
                    {
                        _vpnVerified = true;
                        RaiseVpnStateChanged();
                    }
                    return true;
                }
                _vpnVerified = false;
                await HandleVpnServiceFailureAsync(
                    "service state is " + _vpnServiceState +
                    " with killSwitchActive=" + status.KillSwitchActive +
                    ", lanDirect=" + status.LanDirect)
                    .ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                _vpnVerified = false;
                _servicePollFailures++;
                Log("WARN: VPN service status check failed (" +
                    _servicePollFailures + "/" + MaxConsecutivePollFailures +
                    "): " + ex.Message);
                RaiseVpnStateChanged();
                if (_servicePollFailures >= MaxConsecutivePollFailures)
                {
                    await HandleVpnServiceFailureAsync(
                        "service status unreachable").ConfigureAwait(false);
                    return false;
                }
                return true;
            }
        }

        // The service stopped or stopped matching the session
        // while the core tunnel is up: tear the core down (never
        // leave a tunnel claiming protection the service no
        // longer provides), then re-install the hold when the
        // kill switch is on so traffic stays blocked with the
        // explicit release/retry path. With the kill switch off,
        // clean up fully so the user is not trapped.
        private async Task HandleVpnServiceFailureAsync(string reason)
        {
            if (_handlingServiceFailure || !_connected) return;
            _handlingServiceFailure = true;
            try
            {
                _vpnVerified = false;
                LastErrorKey = "vpn_service_failed";
                Log("ERROR: VPN service failure (" + reason +
                    "). Disconnecting the core fail-closed.");
                _dispatcher.Invoke(() => _pollTimer.Stop());
                try
                {
                    if (_api != null)
                        await _api.DisconnectAsync().ConfigureAwait(false);
                }
                catch (Exception) { }
                _connected = false;
                _connecting = false;
                _currentServer = null;
                NetworkIdentity.ClearVpnSession();
                if (_activeKillSwitch)
                {
                    try
                    {
                        VpnServiceClient.Response prepared = await _vpn.PrepareAsync(
                            true, _activeLanDirect, _coreArch, 1400)
                            .ConfigureAwait(false);
                        _vpnServiceAvailable = true;
                        _vpnServiceState = prepared.State ?? _vpnServiceState;
                        _killSwitchHolding =
                            prepared.IsState("prepared") || prepared.IsState("held");
                    }
                    catch (Exception ex)
                    {
                        Log("ERROR: could not re-install the kill-switch hold: " +
                            ex.Message);
                        // Unknown service state with the kill
                        // switch on counts as holding: blocked UI
                        // with release/retry, never a silent
                        // assumption that traffic is free.
                        _killSwitchHolding = true;
                    }
                }
                else
                {
                    await ReleaseHoldCoreAsync().ConfigureAwait(false);
                }
                ResetRates();
                _qualityScore = -1;
                _smoothedQualityScore = null;
                UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
                RaiseDisplayStatusChanged();
                RaiseVpnStateChanged();
                _dispatcher.Invoke(() => RaiseConnectionChanged());
                RaiseUserMessage(_killSwitchHolding
                    ? "vpn_blocked_retry" : "vpn_service_failed");
            }
            finally
            {
                _handlingServiceFailure = false;
            }
        }

        // ---- Core death ----

        private void OnCoreExited()
        {
            if (_exiting) return;
            if (_core != null && !_core.IsRunning && (_connected || _connecting))
            {
                _pollTimer.Stop();
                _ = OnCoreDeadAsync("the core process exited");
            }
        }

        private async Task OnCoreDeadAsync(string reason)
        {
            if (_coreDead) return;
            _coreDead = true;
            try
            {
                await OnCoreDeadCoreAsync(reason).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("ERROR: core-death cleanup failed: " + ex.Message);
            }
        }

        private async Task OnCoreDeadCoreAsync(string reason)
        {
            bool wasVpn = _activeMode == ConnectionMode.Vpn &&
                (_connected || _connecting || _switching);
            _connected = false;
            _connecting = false;
            _currentServer = null;
            NetworkIdentity.ClearVpnSession();
            _vpnVerified = false;
            Log("ERROR: the core died (" + reason + ").");
            if (wasVpn)
            {
                // Stop the service routing into the dead bridge.
                // Kill switch on: keep the WFP hold (blocked,
                // explicit release/retry). Off: release fully.
                try
                {
                    VpnServiceClient.Response stopped = await _vpn.StopAsync(
                        _activeKillSwitch, _coreArch).ConfigureAwait(false);
                    _vpnServiceAvailable = true;
                    _vpnServiceState = stopped.State ?? _vpnServiceState;
                    if (_activeKillSwitch)
                    {
                        _killSwitchHolding =
                            stopped.IsState("held") || stopped.IsState("prepared");
                    }
                    else
                    {
                        await ReleaseHoldCoreAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Log("ERROR: VPN service stop after core death failed: " +
                        ex.Message);
                    if (_activeKillSwitch) _killSwitchHolding = true;
                }
                if (_killSwitchHolding) LastErrorKey = "vpn_blocked_retry";
            }
            if (SystemProxyOn)
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                SystemProxyOn = false;
                Log("System proxy restore: " + summary);
            }
            // The tracker must not keep the last healthy state: the
            // Home tag reads CurrentDisplay and no poll will run
            // again to correct it.
            UpdateDisplay(CoreConnectionState.Disconnected, 0, false);
            RaiseDisplayStatusChanged();
            RaiseVpnStateChanged();
            ResetRates();
            _qualityScore = -1;
            _smoothedQualityScore = null;
            _dispatcher.Invoke(() =>
            {
                RaiseConnectionChanged();
                if (CoreDied != null) CoreDied(this, reason);
            });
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
        // connected the core scans on the live tunnel, after applying
        // the requested list to it (Android setProbeResolvers), so the
        // scan always covers the list its results are saved under.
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

        // Returns false when the core rejected/never got the
        // request, so the UI never shows a stopped/paused scan
        // that is still running.
        public async Task<bool> ScanStopAsync()
        {
            if (_api == null) return false;
            try { await _api.ScanStopAsync().ConfigureAwait(false); Log("Resolver scan stopped by the user."); return true; }
            catch (Exception ex) { Log("Scan stop error: " + ex.Message); return false; }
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

        public async Task<bool> NetTestStopAsync()
        {
            if (_api == null) return false;
            try { await _api.NetTestStopAsync().ConfigureAwait(false); return true; }
            catch (Exception ex) { Log("Network test stop error: " + ex.Message); return false; }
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
            // The system proxy is a Proxy-mode feature: in VPN
            // mode it stays off (the preference is restored when
            // Proxy mode connects again).
            if (enable && _activeMode == ConnectionMode.Vpn &&
                (_connected || _connecting || _switching))
            {
                Log("WARN: system proxy refused while VPN mode is active.");
                return false;
            }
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
