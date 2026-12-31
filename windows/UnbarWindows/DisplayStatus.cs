using System;

namespace UnbarWindows
{
    // The DISPLAY state of the connection — what the home status
    // pill shows. A faithful port of the Android DisplayStatus.kt /
    // DisplayStatusTracker and the iOS DisplayStatus.swift, with the same
    // confirmed thresholds. This is display only: no connection logic changes.
    //
    // Mode-aware since 1.0.6: the healthy state is PROXY_READY in
    // Proxy mode and PROTECTED in VPN mode — and PROTECTED is
    // shown only when the core is authenticated/healthy AND the
    // VPN service state has been verified running (vpnVerified).
    // killSwitchHolding means the WFP hold is installed while no
    // verified tunnel is up (mode switch, failure, core death):
    // traffic is blocked, never silently direct.
    //
    // Rules (priority top to bottom; confirmed 2026-12-09):
    // 1. killSwitchHolding while disconnected -> BLOCKED (orange);
    // while connecting/connected -> RECONNECTING (orange).
    // 2. DISCONNECTED / ERROR / DISCONNECTING -> DISCONNECTED (grey).
    // 3. CONNECTING -> CONNECTING (grey).
    // 4. CONNECTED, never authenticated, silent < 30s -> AUTHENTICATING (grey).
    // 5. CONNECTED, never authenticated, silent >= 30s -> BLOCKED (orange).
    // 6. CONNECTED, authenticated, silent >= 15s -> NOT_ANSWERING (orange),
    // immediate entry, no debounce.
    // 7. CONNECTED, authenticated, silent < 15s, but Psiphon
    // enabled and not yet connected -> CONNECTING, or BLOCKED
    // once pending >= 30s: traffic is held fail-closed until
    // Psiphon connects, so the pill must never read
    // Protected/Proxy-ready in that stretch (Android rule 7).
    // 8. CONNECTED, authenticated, silent < 15s -> PROXY_READY
    // (orange, Proxy mode) or PROTECTED (blue, VPN mode with
    // the service verified); VPN without verification ->
    // RECONNECTING, never PROTECTED.
    // Leaving NOT_ANSWERING needs 2 consecutive stats ticks with
    // silentMs < 10s (hysteresis: enter at 15s, exit below 10s).
    // Failover still fires at 45s in the core; the 15s pill warns 30s before it.
    public enum DisplayStatus
    {
        Disconnected,
        Connecting,
        Authenticating,
        Protected,      // VPN mode only, service verified.
        NotAnswering,
        Reconnecting,
        Blocked,
        ProxyReady
    }

    // The three pill tones. Only brand blue/orange + greys, never red/green.
    public enum DisplayStatusTone
    {
        Grey,
        Blue,
        Orange
    }

    public static class DisplayStatusExtensions
    {
        public static DisplayStatusTone GetTone(this DisplayStatus status)
        {
            switch (status)
            {
                case DisplayStatus.Disconnected:
                case DisplayStatus.Connecting:
                case DisplayStatus.Authenticating:
                    return DisplayStatusTone.Grey;
                case DisplayStatus.Protected:
                    return DisplayStatusTone.Blue;
                default:
                    return DisplayStatusTone.Orange;
            }
        }

        // True for the problem states: the UI must surface the problem
        // instead of the live speeds (speeds mean nothing while the server
        // is not answering) — rules 5, 6 and the hold.
        public static bool IsProblem(this DisplayStatus status)
        {
            return status == DisplayStatus.NotAnswering ||
                   status == DisplayStatus.Blocked ||
                   status == DisplayStatus.Reconnecting;
        }

        // Only a sustained problem marks the whole connection
        // card (neutral surface-variant). Reconnecting is
        // transitional by definition (a kill-switch hold being
        // released, VPN verification pending, a mode switch):
        // marking it flashed the card for a moment on an otherwise normal
        // connect, then white again (user QA 2026-12-26). The
        // pill and reason line still show Reconnecting at once.
        public static bool TintsStatusCard(this DisplayStatus status)
        {
            return status == DisplayStatus.NotAnswering ||
                   status == DisplayStatus.Blocked;
        }
    }

    // The core connection state as the control API reports it. The core's
    // state string is one of "stopped", "connecting", "connected" (see
    // core/tunnel.go); the UI adds its own Disconnected / Disconnecting /
    // Error knowledge from the calls it issued, because the core never
    // reports those as a state string.
    public enum CoreConnectionState
    {
        Disconnected,   // No Tunnel (never connected, or stopped), or core error.
        Connecting,     // Connect call in flight, or core state "connecting".
        Connected,      // Core state "connected".
        Disconnecting   // Disconnect call in flight; maps to DISCONNECTED (rule 1).
    }

    // The state machine behind DisplayStatus. One instance lives in the main
    // window and is the single source for the pill. Hysteresis lives here:
    // entering NOT_ANSWERING is immediate, but leaving it needs 2 consecutive
    // stats ticks with serverSilentMs below 10_000. Only stats-tick calls
    // count toward those 2 ticks (isStatsTick = true); transition calls
    // recompute the raw state but never advance the exit counter.
    public class DisplayStatusTracker
    {
        // (F1, confirmed values): silence >= 15s after auth -> the server
        // is not answering; never authenticated for >= 30s -> traffic is
        // blocked; exit NOT_ANSWERING below 10s.
        public const long NotAnsweringMs = 15000;
        public const long BlockedMs = 30000;
        public const long NotAnsweringExitMs = 10000;
        public const int NotAnsweringExitTicks = 2;

        public DisplayStatus Current { get; private set; } = DisplayStatus.Disconnected;

        // Consecutive stats ticks with silentMs < NotAnsweringExitMs while
        // Current == NotAnswering. 0 otherwise.
        private int _goodTicks;

        public DisplayStatus Update(
            CoreConnectionState state,
            long serverSilentMs,
            bool serverEverAuth,
            bool killSwitchHolding,
            bool isStatsTick = false,
            ConnectionMode mode = ConnectionMode.Proxy,
            bool vpnVerified = false,
            bool psiphonEnabled = false,
            bool psiphonConnected = false,
            long psiphonPendingMs = 0)
        {
            DisplayStatus raw = ComputeRaw(state, serverSilentMs, serverEverAuth,
                killSwitchHolding, mode, vpnVerified,
                psiphonEnabled, psiphonConnected, psiphonPendingMs);
            DisplayStatus next;
            if (Current == DisplayStatus.NotAnswering)
            {
                if (raw == DisplayStatus.NotAnswering)
                {
                    _goodTicks = 0;
                    next = DisplayStatus.NotAnswering;
                }
                else if (raw == DisplayStatus.Protected || raw == DisplayStatus.ProxyReady ||
                    // Server answering again but Psiphon still
                    // pending: same exit hysteresis, so the pill
                    // cannot flap between NOT_ANSWERING and the
                    // Psiphon state.
                    (psiphonEnabled && !psiphonConnected &&
                        (raw == DisplayStatus.Connecting ||
                         raw == DisplayStatus.Blocked)))
                {
                    if (isStatsTick && serverSilentMs < NotAnsweringExitMs)
                    {
                        _goodTicks++;
                    }
                    else
                    {
                        _goodTicks = 0;
                    }
                    if (_goodTicks >= NotAnsweringExitTicks)
                    {
                        _goodTicks = 0;
                        next = raw;
                    }
                    else
                    {
                        next = DisplayStatus.NotAnswering;
                    }
                }
                else
                {
                    // A state change out of the connected/healthy path
                    // (disconnect, error, hold, authenticating) leaves
                    // NOT_ANSWERING at once — no debounce on the way out
                    // to a different state.
                    _goodTicks = 0;
                    next = raw;
                }
            }
            else
            {
                _goodTicks = 0;
                next = raw;
            }
            Current = next;
            return next;
        }

        // The hysteresis-free rules 1-8, in priority order.
        private static DisplayStatus ComputeRaw(
            CoreConnectionState state,
            long serverSilentMs,
            bool serverEverAuth,
            bool killSwitchHolding,
            ConnectionMode mode,
            bool vpnVerified,
            bool psiphonEnabled = false,
            bool psiphonConnected = false,
            long psiphonPendingMs = 0)
        {
            // Rule 1: kill-switch hold. With no tunnel up the
            // traffic is blocked (the hold is doing its job and
            // the UI offers release/retry); while a switch or
            // reconnect is in flight it reads Reconnecting.
            if (killSwitchHolding)
            {
                return state == CoreConnectionState.Disconnected ||
                       state == CoreConnectionState.Disconnecting
                    ? DisplayStatus.Blocked
                    : DisplayStatus.Reconnecting;
            }
            // Rule 2: torn down, failed, or tearing down.
            if (state == CoreConnectionState.Disconnected ||
                state == CoreConnectionState.Disconnecting)
            {
                return DisplayStatus.Disconnected;
            }
            // Rule 3: still establishing the tunnel.
            if (state == CoreConnectionState.Connecting) return DisplayStatus.Connecting;
            // Rules 4-7: CONNECTED.
            if (!serverEverAuth)
            {
                return serverSilentMs >= BlockedMs
                    ? DisplayStatus.Blocked
                    : DisplayStatus.Authenticating;
            }
            if (serverSilentMs >= NotAnsweringMs)
            {
                return DisplayStatus.NotAnswering;
            }
            // Rule 7: Psiphon on but not connected yet — app
            // traffic is held fail-closed, so this outranks
            // Protected/Proxy-ready. Connecting first, Blocked
            // after the same 30s the never-authenticated rule uses.
            if (psiphonEnabled && !psiphonConnected)
            {
                return psiphonPendingMs >= BlockedMs
                    ? DisplayStatus.Blocked
                    : DisplayStatus.Connecting;
            }
            // Healthy. Proxy mode is Proxy ready (orange), never
            // Protected. VPN mode is Protected (blue) only with
            // the service verified running; an unverified VPN
            // service reads Reconnecting, never Protected.
            if (mode == ConnectionMode.Vpn)
                return vpnVerified
                    ? DisplayStatus.Protected
                    : DisplayStatus.Reconnecting;
            return DisplayStatus.ProxyReady;
        }
    }

    // Pill labels (EN / FA), matching the Android strings.xml labels for the
    // same states. The tag is a rounded rectangle with 8dp corners (F1 v4),
    // solid brand colours + white-or-black on-colour text:
    // Protected = blue, orange states = accent, grey = theme token.
    public static class DisplayStatusLabels
    {
        public static string Label(DisplayStatus status, bool persian)
        {
            switch (status)
            {
                case DisplayStatus.Disconnected: return persian ? "قطع" : "Disconnected";
                case DisplayStatus.Connecting: return persian ? "در حالِ اتصال…" : "Connecting…";
                case DisplayStatus.Authenticating: return persian ? "در حالِ تأیید…" : "Authenticating…";
                case DisplayStatus.Protected: return persian ? "محافظت‌شده" : "Protected";
                case DisplayStatus.NotAnswering: return persian ? "سرور بی‌پاسخ" : "Server not responding";
                case DisplayStatus.Reconnecting: return persian ? "اتصالِ دوباره…" : "Reconnecting…";
                case DisplayStatus.Blocked: return persian ? "ترافیک مسدود" : "Traffic blocked";
                case DisplayStatus.ProxyReady: return persian ? "پراکسی آماده" : "Proxy ready";
                default: throw new ArgumentOutOfRangeException(nameof(status));
            }
        }
    }
}
