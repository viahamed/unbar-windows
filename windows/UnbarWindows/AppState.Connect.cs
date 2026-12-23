using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Connect entry point + Fastest + Auto switch (Android 1.0.6
    // parity: the two are independent, both off until the user turns
    // them on).
    //
    // Fastest: a manual connect first tests the saved servers and
    // makes the fastest one the selected server (never on an Auto
    // switch reconnect).
    //
    // Auto switch: the core's shared failover policy (/v1/failover,
    // the one Android and iOS use) judges the connected server from
    // its own liveness signals — about 45 s without an authenticated
    // answer — and answers reconnect (same server) or switch (to the
    // server it picks: the user's own first, then healthy by latency,
    // then untested). A connect that fails also moves on to the next
    // server, each tried once per chain. The user's selected server
    // never changes by itself; a switch only connects another one for
    // this session.
    public sealed partial class AppState
    {
        private bool _connectBusy;
        private bool _failoverBusy;
        private DateTime _lastFailoverEvalUtc = DateTime.MinValue;
        private bool _failoverHooked;

        // Connect the selected server (Home, tray). Returns false when
        // nothing connected.
        public async Task<bool> ConnectSelectedAsync()
        {
            if (_connectBusy || Connection == null) return false;
            _connectBusy = true;
            try
            {
                HookFailover();
                if (Settings.Fastest && ServersSnapshot().Count > 1)
                {
                    OnLog("Connect: Fastest is on, testing the saved servers first.");
                    await TestAllLatenciesAsync().ConfigureAwait(false);
                    StoredServer best = Settings.Fastest ? PickFastest() : null;
                    if (best != null)
                    {
                        RunOnUi(() => SelectServer(best.Id));
                        OnLog("Connect: the fastest server is selected (" + best.LatencyMs + " ms).");
                    }
                }
                StoredServer server = SelectedServer;
                if (server == null) return false;
                await Connection.FailoverAsync("reset", server.Id).ConfigureAwait(false);
                return await ConnectChainAsync(server).ConfigureAwait(false);
            }
            finally
            {
                _connectBusy = false;
            }
        }

        // Connects server; with Auto switch on, a failed connect moves
        // on to the server the policy picks until one connects or none
        // is left.
        private async Task<bool> ConnectChainAsync(StoredServer server)
        {
            while (server != null)
            {
                bool ok = await Connection.ConnectAsync(server, Settings).ConfigureAwait(false);
                if (ok)
                {
                    await Connection.FailoverAsync("connected", server.Id).ConfigureAwait(false);
                    return true;
                }
                if (!Settings.AutoSwitch || ServersSnapshot().Count < 2) return false;
                await Connection.FailoverAsync("connectFailed", server.Id).ConfigureAwait(false);
                StoredServer next = await PickFailoverServerAsync().ConfigureAwait(false);
                if (next == null)
                {
                    OnLog("Auto switch: the connect failed and no other server is left to try.");
                    return false;
                }
                OnLog("Auto switch: the connect failed; trying another saved server.");
                server = next;
            }
            return false;
        }

        private void HookFailover()
        {
            if (_failoverHooked || Connection == null) return;
            _failoverHooked = true;
            Connection.StatusUpdated += (sender, status) => OnStatusForFailover(status);
        }

        private void OnStatusForFailover(ControlApiClient.StatusInfo status)
        {
            if (status == null || !status.Connected || !Settings.AutoSwitch) return;
            if (_failoverBusy || _connectBusy || !Connection.IsConnected) return;
            // Every 5 s is plenty for a 45 s limit.
            if (DateTime.UtcNow - _lastFailoverEvalUtc < TimeSpan.FromSeconds(5)) return;
            _lastFailoverEvalUtc = DateTime.UtcNow;
            _ = EvaluateFailoverAsync();
        }

        private async Task EvaluateFailoverAsync()
        {
            _failoverBusy = true;
            try
            {
                bool networkUp = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
                ControlApiClient.FailoverResult verdict =
                    await Connection.FailoverAsync("evaluate", 0, networkUp).ConfigureAwait(false);
                if (verdict == null || verdict.Verdict == null || verdict.Verdict == "ok") return;
                if (!Settings.AutoSwitch || !Connection.IsConnected) return;
                StoredServer current = Connection.CurrentServer;
                if (current == null) return;
                StoredServer next = null;
                if (verdict.Verdict == "switch" && ServersSnapshot().Count > 1)
                    next = await PickFailoverServerAsync().ConfigureAwait(false);
                long silentS = Math.Max(0, verdict.ServerSilentMs) / 1000;
                if (next != null)
                    OnLog("Auto switch: the server sent no signed answer for " + silentS + " s; switching to another saved server.");
                else
                    OnLog("Auto switch: the server sent no signed answer for " + silentS + " s; reconnecting it" +
                          (verdict.Verdict == "switch" ? " (no other server available)." : "."));
                await Connection.DisconnectAsync().ConfigureAwait(false);
                await ConnectChainAsync(next ?? current).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnLog("Auto switch error (ignored): " + ex.Message);
            }
            finally
            {
                _failoverBusy = false;
            }
        }

        private async Task<StoredServer> PickFailoverServerAsync()
        {
            List<StoredServer> servers = ServersSnapshot();
            var json = new StringBuilder("[");
            for (int i = 0; i < servers.Count; i++)
            {
                StoredServer s = servers[i];
                if (i > 0) json.Append(',');
                json.Append("{\"id\":").Append(s.Id.ToString(CultureInfo.InvariantCulture));
                bool tested = s.LastTestedTicks > 0;
                if (tested && !string.Equals(s.Health, "unknown", StringComparison.OrdinalIgnoreCase))
                    json.Append(",\"healthy\":").Append(string.Equals(s.Health, "ok", StringComparison.OrdinalIgnoreCase) ? "true" : "false");
                if (tested && s.LatencyMs >= 0)
                    json.Append(",\"latencyMs\":").Append(s.LatencyMs.ToString(CultureInfo.InvariantCulture));
                long testedMs = tested
                    ? (s.LastTestedTicks - 621355968000000000L) / TimeSpan.TicksPerMillisecond : 0;
                json.Append(",\"testedAtMs\":").Append(Math.Max(0, testedMs).ToString(CultureInfo.InvariantCulture)).Append('}');
            }
            json.Append(']');
            ControlApiClient.FailoverResult result =
                await Connection.FailoverAsync("next", 0, null, json.ToString()).ConfigureAwait(false);
            if (result == null || result.Next <= 0) return null;
            foreach (StoredServer s in servers) if (s.Id == result.Next) return s;
            return null;
        }

        private void RunOnUi(Action action)
        {
            System.Windows.Application app = System.Windows.Application.Current;
            if (app == null || app.Dispatcher.CheckAccess()) { action(); return; }
            app.Dispatcher.Invoke(action);
        }
    }
}
