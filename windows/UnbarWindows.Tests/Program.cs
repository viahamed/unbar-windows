using System;

namespace UnbarWindows.Tests
{
    // Dependency-free assertions for the pure-logic files linked
    // into this project. Exit code 0 = all passed. Keep this on
    // .NET Framework 4.8 / C# 7.3 like the app; no test packages.
    internal static class Program
    {
        private static int _checks;
        private static int _failures;

        private static int Main()
        {
            ConnectionModeChecks();
            DisplayStatusChecks();
            ShareProxyLinkChecks();
            SystemProxyChecks();
            Console.WriteLine("UnbarWindows.Tests: " + _checks +
                " checks, " + _failures + " failures");
            return _failures == 0 ? 0 : 1;
        }

        private static void Eq<T>(T expected, T actual, string name)
        {
            _checks++;
            if (!object.Equals(expected, actual))
            {
                _failures++;
                Console.WriteLine("FAIL " + name + ": expected <" +
                    expected + "> got <" + actual + ">");
            }
        }

        private static void ConnectionModeChecks()
        {
            Eq(ConnectionMode.Vpn, ConnectionModes.Parse("vpn"), "parse vpn");
            Eq(ConnectionMode.Vpn, ConnectionModes.Parse(" VPN "), "parse VPN padded");
            Eq(ConnectionMode.Proxy, ConnectionModes.Parse("proxy"), "parse proxy");
            Eq(ConnectionMode.Proxy, ConnectionModes.Parse(null), "parse null");
            Eq(ConnectionMode.Proxy, ConnectionModes.Parse(""), "parse empty");
            Eq(ConnectionMode.Proxy, ConnectionModes.Parse("other"), "parse unknown");
            Eq("vpn", ConnectionModes.ToWire(ConnectionMode.Vpn), "wire vpn");
            Eq("proxy", ConnectionModes.ToWire(ConnectionMode.Proxy), "wire proxy");
        }

        private static void DisplayStatusChecks()
        {
            var tracker = new DisplayStatusTracker();
            Eq(DisplayStatus.Disconnected,
                tracker.Update(CoreConnectionState.Disconnected, 0, false, false),
                "disconnected");
            Eq(DisplayStatus.Connecting,
                tracker.Update(CoreConnectionState.Connecting, 0, false, false),
                "connecting");
            Eq(DisplayStatus.Authenticating,
                tracker.Update(CoreConnectionState.Connected, 29999, false, false),
                "authenticating below 30s");
            Eq(DisplayStatus.Blocked,
                tracker.Update(CoreConnectionState.Connected, 30000, false, false),
                "blocked at 30s without auth");
            Eq(DisplayStatus.ProxyReady,
                tracker.Update(CoreConnectionState.Connected, 0, true, false),
                "proxy ready");
            Eq(DisplayStatus.Reconnecting,
                tracker.Update(CoreConnectionState.Connected, 0, true, false,
                    false, ConnectionMode.Vpn, false),
                "vpn unverified is never protected");
            Eq(DisplayStatus.Protected,
                tracker.Update(CoreConnectionState.Connected, 0, true, false,
                    false, ConnectionMode.Vpn, true),
                "vpn verified protected");
            Eq(DisplayStatus.Blocked,
                tracker.Update(CoreConnectionState.Disconnected, 0, true, true),
                "kill-switch hold while disconnected");
            Eq(DisplayStatus.Reconnecting,
                tracker.Update(CoreConnectionState.Connecting, 0, true, true),
                "kill-switch hold while connecting");

            // NOT_ANSWERING: immediate entry at 15s, exit needs two
            // stats ticks below 10s; a non-stats call resets the count.
            var silent = new DisplayStatusTracker();
            Eq(DisplayStatus.NotAnswering,
                silent.Update(CoreConnectionState.Connected, 15000, true, false, true),
                "not answering at 15s");
            Eq(DisplayStatus.NotAnswering,
                silent.Update(CoreConnectionState.Connected, 9999, true, false, true),
                "one good tick keeps not answering");
            Eq(DisplayStatus.NotAnswering,
                silent.Update(CoreConnectionState.Connected, 9999, true, false, false),
                "non-stats call resets exit count");
            Eq(DisplayStatus.NotAnswering,
                silent.Update(CoreConnectionState.Connected, 9999, true, false, true),
                "first good tick again");
            Eq(DisplayStatus.ProxyReady,
                silent.Update(CoreConnectionState.Connected, 9999, true, false, true),
                "second good tick exits");
            Eq(DisplayStatusTone.Blue, DisplayStatus.Protected.GetTone(), "protected tone");
            Eq(DisplayStatusTone.Orange, DisplayStatus.ProxyReady.GetTone(), "proxy tone");
            Eq(DisplayStatusTone.Grey, DisplayStatus.Connecting.GetTone(), "connecting tone");
            Eq(true, DisplayStatus.Blocked.IsProblem(), "blocked is problem");
            Eq(false, DisplayStatus.ProxyReady.IsProblem(), "ready is not problem");
            // Card tint: sustained problems only. Reconnecting is
            // transitional and must never flash the card.
            Eq(true, DisplayStatus.Blocked.TintsStatusCard(), "blocked tints card");
            Eq(true, DisplayStatus.NotAnswering.TintsStatusCard(), "not answering tints card");
            Eq(false, DisplayStatus.Reconnecting.TintsStatusCard(), "reconnecting never tints card");
            Eq(false, DisplayStatus.Protected.TintsStatusCard(), "protected never tints card");
            Eq(false, DisplayStatus.ProxyReady.TintsStatusCard(), "proxy ready never tints card");
            Eq(false, DisplayStatus.Connecting.TintsStatusCard(), "connecting never tints card");
            Eq(false, DisplayStatus.Disconnected.TintsStatusCard(), "disconnected never tints card");
        }

        private static void SystemProxyChecks()
        {
            var applied = new SystemProxy.ProxySetting
            {
                Enabled = true, Flags = 2,
                ProxyServer = "http=127.0.0.1:8080;https=127.0.0.1:8080",
                Bypass = "<local>;127.0.0.1;::1",
                AutoConfigUrl = "", AutoDiscoveryFlags = 0
            };
            // WinINet read-back normalisation must still count as
            // ours, or restore refuses and leaves the proxy set.
            var readBack = new SystemProxy.ProxySetting
            {
                Enabled = true, Flags = 2 | 1,
                ProxyServer = "https=127.0.0.1:8080; http=127.0.0.1:8080;",
                Bypass = "127.0.0.1; <LOCAL>; ::1",
                AutoConfigUrl = "", AutoDiscoveryFlags = 37
            };
            Eq(true, readBack.MatchesSemantically(applied), "proxy read-back normalised matches");
            Eq(false, readBack.EqualsExactly(applied), "proxy read-back is not exact");
            var manual = new SystemProxy.ProxySetting
            {
                Enabled = true, Flags = 2,
                ProxyServer = "http=10.0.0.2:3128;https=10.0.0.2:3128",
                Bypass = "<local>", AutoConfigUrl = ""
            };
            Eq(false, manual.MatchesSemantically(applied), "manual proxy change left alone");
            var pac = new SystemProxy.ProxySetting
            {
                Enabled = true, Flags = 2 | 4,
                ProxyServer = applied.ProxyServer, Bypass = applied.Bypass,
                AutoConfigUrl = "http://example.invalid/proxy.pac"
            };
            Eq(false, pac.MatchesSemantically(applied), "manual PAC change left alone");
        }

        private static void ShareProxyLinkChecks()
        {
            Eq("tg://socks?server=192.168.1.2&port=1080",
                ShareProxyLinks.TelegramLink("192.168.1.2", 1080, false, "u", "p"),
                "telegram without auth");
            Eq("tg://socks?server=192.168.1.2&port=1080&user=u%20x&pass=p%40ss%3A",
                ShareProxyLinks.TelegramLink("192.168.1.2", 1080, true, "u x", "p@ss:"),
                "telegram escapes credentials");
            Eq("socks5://192.168.1.2:1080",
                ShareProxyLinks.SocksUri("192.168.1.2", 1080, false, "u", "p"),
                "socks without auth");
            Eq("socks5://u%20x:p%40ss%3A@192.168.1.2:1080",
                ShareProxyLinks.SocksUri("192.168.1.2", 1080, true, "u x", "p@ss:"),
                "socks escapes credentials");
            Eq("socks5://:@192.168.1.2:1080",
                ShareProxyLinks.SocksUri("192.168.1.2", 1080, true, null, null),
                "socks null credentials become empty");
        }
    }
}
