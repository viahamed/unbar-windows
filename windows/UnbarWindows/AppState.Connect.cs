using System.Threading.Tasks;

namespace UnbarWindows
{
    // Connect entry point kept for the 1.0.8-parity callers (Home).
    //
    // Fastest and Auto switch are independent (Android 1.0.6+ parity);
    // both are off for a fresh install until the user turns them on
    // (an existing settings file keeps its own values).
    //
    // The one implementation lives in AppState.cs (1.0.6): ConnectAsync
    // runs Fastest (manual connects only), resets the core's shared
    // failover policy (/v1/failover) on the user's server, and with
    // Auto switch on moves on to the policy's next server when the
    // connect itself fails; EvaluateFailoverAsync judges the live
    // session from each status poll (about 45 s without a signed
    // answer -> reconnect or switch). Both work identically in VPN and
    // Proxy mode, kill switch included. The user's selected server
    // never changes by itself; a switch only connects another server
    // for this session.
    public sealed partial class AppState
    {
        // Connect the selected server (Home, tray). Returns false when
        // nothing connected.
        public Task<bool> ConnectSelectedAsync()
        {
            return ConnectAsync();
        }
    }
}
