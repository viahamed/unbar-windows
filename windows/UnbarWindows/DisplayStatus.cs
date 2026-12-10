using System;

namespace UnbarWindows
{
    // (1.0.5, F1) The DISPLAY state of the connection — what the home status
    // pill shows. A faithful port of the Android DisplayStatus.kt /
    // DisplayStatusTracker and the iOS DisplayStatus.swift, with the same
    // confirmed thresholds. This is display only: no connection logic changes.
    //
    // Windows is proxy-only, so the healthy state is always PROXY_READY
    // (never PROTECTED), and there is no kill switch, so killSwitchHolding
    // is always false — the parameter is kept for parity with the Android
    // tracker and so the rule order stays identical.
    //
    // Rules (priority top to bottom; confirmed 2026-12-09):
    //   1. DISCONNECTED / ERROR / DISCONNECTING -> DISCONNECTED (grey).
    //   2. killSwitchHolding -> RECONNECTING (orange). (Never true on Windows.)
    //   3. CONNECTING -> CONNECTING (grey).
    //   4. CONNECTED, never authenticated, silent < 30s -> AUTHENTICATING (grey).
    //   5. CONNECTED, never authenticated, silent >= 30s -> BLOCKED (orange).
    //   6. CONNECTED, authenticated, silent >= 15s -> NOT_ANSWERING (orange),
    //      immediate entry, no debounce.
    //   7. CONNECTED, authenticated, silent < 15s -> PROXY_READY (orange).
    //      Leaving NOT_ANSWERING needs 2 consecutive stats ticks with
    //      silentMs < 10s (hysteresis: enter at 15s, exit below 10s).
    // Failover still fires at 45s in the core; the 15s pill warns 30s before it.
    public enum DisplayStatus
    {
        Disconnected,
        Connecting,
        Authenticating,
        Protected,      // Unused on Windows (no VPN mode); kept for parity.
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
            bool isStatsTick = false)
        {
            DisplayStatus raw = ComputeRaw(state, serverSilentMs, serverEverAuth, killSwitchHolding);
            DisplayStatus next;
            if (Current == DisplayStatus.NotAnswering)
            {
                if (raw == DisplayStatus.NotAnswering)
                {
                    _goodTicks = 0;
                    next = DisplayStatus.NotAnswering;
                }
                else if (raw == DisplayStatus.Protected || raw == DisplayStatus.ProxyReady)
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

        // The hysteresis-free rules 1-7, in priority order.
        private static DisplayStatus ComputeRaw(
            CoreConnectionState state,
            long serverSilentMs,
            bool serverEverAuth,
            bool killSwitchHolding)
        {
            // Rule 1: torn down, failed, or tearing down.
            if (state == CoreConnectionState.Disconnected ||
                state == CoreConnectionState.Disconnecting)
            {
                return DisplayStatus.Disconnected;
            }
            // Rule 2: kill-switch hold. Never true on Windows (no kill
            // switch); kept so the rule order matches Android exactly.
            if (killSwitchHolding) return DisplayStatus.Reconnecting;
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
            // Windows is proxy-only: the healthy state is PROXY_READY.
            return DisplayStatus.ProxyReady;
        }
    }

    // Pill labels (EN / FA), matching the Android strings.xml labels for the
    // same states. The tag is a rounded rectangle with 8dp corners (F1 v4),
    // solid brand colours + white text: Protected = blue #1A5BAA, orange
    // states = #F7853A, grey = theme token.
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
