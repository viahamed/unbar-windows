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

        public event EventHandler<StatusInfo> StatusUpdated;
        public event EventHandler<string> LogLine;
        public event EventHandler<string> CoreDied;
        public event EventHandler<bool> ConnectionChanged;

        public bool IsConnected { get { return _connected; } }
        public bool IsConnecting { get { return _connecting; } }
        public bool IsCoreRunning { get { return _core != null && _core.IsRunning; } }
        public bool SystemProxyOn { get; private set; }
        public DisplayStatus CurrentDisplay { get { return _statusTracker.Current; } }
        public StoredServer CurrentServer { get { return _currentServer; } }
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

        private void RaiseStatus(ControlApiClient.StatusInfo status)
        {
            if (StatusUpdated != null) StatusUpdated(this, status);
        }

        private void RaiseConnectionChanged()
        {
            if (ConnectionChanged != null) ConnectionChanged(this, _connected);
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
                        "Copy the amd64 or x86 unbar-core.exe next to this exe and restart.");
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
            if (string.IsNullOrWhiteSpace(settings.ProxyUser) || string.IsNullOrWhiteSpace(settings.ProxyPassword))
            {
                Log("ERROR: the proxy username and password must not be empty (Settings → Local proxy).");
                return false;
            }
            if (!await EnsureCoreAsync().ConfigureAwait(false)) return false;

            _connecting = true;
            _statusTracker.Update(CoreConnectionState.Connecting, 0, false, false);
            Log("Connecting to " + server.Name + " (" + server.Zone + ")...");
            try
            {
                ControlApiClient.ConnectRequest request = server.ToConnectRequest(
                    settings, settings.ProxyUser, settings.ProxyPassword);
                await _api.ConnectAsync(request).ConfigureAwait(false);
                _connected = true;
                _connecting = false;
                _currentServer = server;
                _pollFailures = 0;
                _dispatcher.Invoke(() =>
                {
                    _pollTimer.Start();
                    Log("Connected (tunnel establishing in the background).");
                    RaiseConnectionChanged();
                });
                return true;
            }
            catch (Exception ex)
            {
                _connecting = false;
                Log("ERROR: connect failed: " + ex.Message);
                _dispatcher.Invoke(() => RaiseConnectionChanged());
                return false;
            }
        }

        public async Task DisconnectAsync()
        {
            if (!_connected && !_connecting) return;
            _disconnecting = true;
            _statusTracker.Update(CoreConnectionState.Disconnecting, 0, false, false);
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
            _dispatcher.Invoke(() =>
            {
                _pollTimer.Stop();
                Log("Disconnected.");
                RaiseConnectionChanged();
            });
        }

        public async Task ShutdownAsync()
        {
            if (_exiting) return;
            _exiting = true;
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

        private async Task PollOnceAsync()
        {
            if (_api == null) return;
            if (_polling) return; // Re-entrancy guard: a slow core must not let polls pile up.
            _polling = true;
            try
            {
                ControlApiClient.StatusInfo status;
                try
                {
                    status = await _api.GetStatusAsync().ConfigureAwait(false);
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
                _dispatcher.Invoke(() => ApplyStatus(status));
            }
            finally
            {
                _polling = false;
            }
        }

        private void ApplyStatus(ControlApiClient.StatusInfo status)
        {
            CoreConnectionState state;
            if (!status.Connected) state = CoreConnectionState.Disconnected;
            else if (_connecting) state = CoreConnectionState.Connecting;
            else if (_disconnecting) state = CoreConnectionState.Disconnecting;
            else if (status.State == "connecting") state = CoreConnectionState.Connecting;
            else if (status.State == "connected") state = CoreConnectionState.Connected;
            else state = CoreConnectionState.Disconnected;

            long silentMs = status.ServerSilentMs < 0 ? 0 : status.ServerSilentMs;
            _statusTracker.Update(state, silentMs, status.ServerEverAuth, killSwitchHolding: false, isStatsTick: true);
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

        // ---- Resolver scan ----

        public async Task<ControlApiClient.ScanInfo> GetScanAsync()
        {
            if (_api == null) return new ControlApiClient.ScanInfo();
            return await _api.GetScanAsync().ConfigureAwait(false);
        }

        public async Task<bool> ScanStartAsync()
        {
            if (_api == null) return false;
            try
            {
                await _api.ScanStartAsync().ConfigureAwait(false);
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
            try { await _api.ScanStopAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log("Scan stop error (ignored): " + ex.Message); }
        }

        public async Task ScanPauseAsync()
        {
            if (_api == null) return;
            try { await _api.ScanPauseAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log("Scan pause error (ignored): " + ex.Message); }
        }

        public async Task ScanResumeAsync()
        {
            if (_api == null) return;
            try { await _api.ScanResumeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log("Scan resume error (ignored): " + ex.Message); }
        }

        // ---- System proxy (WinINet; honest label: only apps that use the
        // system proxy are covered — SOCKS is never set in WinINet). ----

        public bool SetSystemProxy(bool enable)
        {
            if (enable == SystemProxyOn) return true;
            if (enable)
            {
                var applied = new SystemProxy.ProxySetting
                {
                    Enabled = true,
                    ProxyServer = SystemProxy.ProxyServerForPort(8080),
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
