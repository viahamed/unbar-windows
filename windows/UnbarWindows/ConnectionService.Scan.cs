using System;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // ConnectionService, resolver scan / network test / system
    // proxy sections (partial; see ConnectionService.cs).
    public sealed partial class ConnectionService
    {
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
                Toast.ShowError(planError);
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

        // Live per-path stats for Settings' path diagnostics panel
        // (Android PathDiagnosticsPanel): the core's /v1/stats
        // pathStats, or null when the core is not running/reachable.
        public async Task<System.Collections.Generic.List<ControlApiClient.StatsPath>> GetStatsPathsAsync()
        {
            if (_api == null || !IsCoreRunning) return null;
            return await _api.GetStatsPathsAsync().ConfigureAwait(false);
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
            if (enable)
            {
                // Proxy-mode only, and only while its HTTP listener is
                // actually up: pointing WinINet at a dead/wrong port
                // breaks browsers. A port edited mid-session applies on
                // the next connect, so the live status port wins over
                // the stored setting.
                if (!_connected || _activeMode != ConnectionMode.Proxy)
                {
                    Log("WARN: system proxy refused outside a connected Proxy session.");
                    return false;
                }
                if (_activeHttpPort >= 1 && _activeHttpPort <= 65535)
                    httpPort = _activeHttpPort;
                if (httpPort < 1 || httpPort > 65535)
                {
                    Log("ERROR: system proxy refused invalid HTTP port " + httpPort + ".");
                    return false;
                }
            }
            if (enable == SystemProxyOn) return true;
            if (enable)
            {
                var applied = new SystemProxy.ProxySetting
                {
                    Enabled = true,
                    Flags = 0x00000002, // PROXY_TYPE_PROXY; no PAC/auto-detect while Unbar owns it.
                    ProxyServer = SystemProxy.ProxyServerForPort(httpPort),
                    Bypass = SystemProxy.ProxyBypass,
                    AutoConfigUrl = string.Empty,
                    AutoDiscoveryFlags = 0
                };
                try
                {
                    bool rasFailed;
                    var names = SystemProxy.ConnectionNames(out rasFailed);
                    if (rasFailed)
                    {
                        Log("ERROR: could not enumerate RAS connections; system proxy not changed.");
                        return false;
                    }
                    var previous = new System.Collections.Generic.List<
                        System.Collections.Generic.KeyValuePair<string, SystemProxy.ProxySetting>>();
                    foreach (string name in names)
                        previous.Add(new System.Collections.Generic.KeyValuePair<string, SystemProxy.ProxySetting>(
                            name, SystemProxy.GetCurrent(name)));
                    ProxyRestoreStore.SaveBeforeApply(previous, applied);
                    foreach (string name in names)
                    {
                        int error;
                        if (!SystemProxy.TrySet(name, applied, out error))
                        {
                            Log("ERROR: system proxy set failed for " + (name ?? "LAN") +
                                " (Win32 " + error + "); rolling back.");
                            bool rollbackOk;
                            Log("System proxy rollback: " + ProxyRestoreStore.RestoreIfNeeded(out rollbackOk));
                            return false;
                        }
                        var readBack = SystemProxy.GetCurrent(name);
                        if (!readBack.MatchesSemantically(applied))
                        {
                            Log("ERROR: system proxy read-back mismatch for " + (name ?? "LAN") +
                                " (stored: " + readBack + "); rolling back.");
                            bool rollbackOk;
                            Log("System proxy rollback: " + ProxyRestoreStore.RestoreIfNeeded(out rollbackOk));
                            return false;
                        }
                    }
                    SystemProxyOn = true;
                    Log("System proxy set on " + names.Count + " connection(s): " +
                        applied.ProxyServer + " bypass=" + applied.Bypass + ".");
                    return true;
                }
                catch (Exception ex)
                {
                    Log("ERROR: could not set the system proxy: " + ex.Message);
                    try { bool ignored; ProxyRestoreStore.RestoreIfNeeded(out ignored); }
                    catch (Exception) { }
                    return false;
                }
            }
            bool restoreOk;
            string summary = ProxyRestoreStore.RestoreIfNeeded(out restoreOk);
            SystemProxyOn = !restoreOk;
            Log("System proxy restore: " + summary);
            return restoreOk;
        }
    }
}
