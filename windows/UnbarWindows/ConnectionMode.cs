using System;

namespace UnbarWindows
{
    // The two connection modes. They are never active at the same
    // time: Proxy is the local SOCKS5 + HTTP proxy, Vpn is the full
    // tunnel through the all-users VPN service.
    public enum ConnectionMode
    {
        Proxy,
        Vpn
    }

    public static class ConnectionModes
    {
        public static ConnectionMode Parse(string value)
        {
            return string.Equals((value ?? string.Empty).Trim(), "vpn",
                StringComparison.OrdinalIgnoreCase)
                ? ConnectionMode.Vpn
                : ConnectionMode.Proxy;
        }

        public static string ToWire(ConnectionMode mode)
        {
            return mode == ConnectionMode.Vpn ? "vpn" : "proxy";
        }
    }
}
