using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace UnbarWindows
{
    // The computer's LAN IPv4 address(es), best first — shared by
    // the Settings LAN section (16716b0) and the Telegram proxy QR
    // (the phone needs the LAN address, never 127.0.0.1).
    public static class LanAddresses
    {
    // Private IPv4 addresses of the up network interfaces,
    // best first. Loopback, link-local (169.254.x.x) and tunnel
    // interfaces never count. Virtual adapters (VMware,
    // VirtualBox, Hyper-V, Docker, WSL, Tailscale, ...) are
    // dropped when a real adapter exists, but kept when they
    // are the only address — never hide the only way in.
    // Adapters with a gateway and private-range addresses sort
    // first, so the Wi-Fi/Ethernet address the user needs is
    // the top row.
    public static List<KeyValuePair<string, string>> Get()
    {
        var found = new List<KeyValuePair<int, KeyValuePair<string, string>>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch (Exception) { continue; }

                bool hasGateway = false;
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw.Address != null
                        && gw.Address.AddressFamily == AddressFamily.InterNetwork
                        && !gw.Address.Equals(IPAddress.Any))
                    {
                        hasGateway = true;
                        break;
                    }
                }
                bool virtualNic = IsVirtualAdapter(nic);

                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                {
                    IPAddress ip = addr.Address;
                    if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = ip.GetAddressBytes();
                    if (b[0] == 127) continue;                    // loopback
                    if (b[0] == 169 && b[1] == 254) continue;     // link-local
                    string text = ip.ToString();
                    if (!seen.Add(text)) continue;

                    bool priv = b[0] == 10
                        || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                        || (b[0] == 192 && b[1] == 168);
                    int score = (hasGateway ? 4 : 0) + (priv ? 2 : 0) + (virtualNic ? 0 : 1);
                    found.Add(new KeyValuePair<int, KeyValuePair<string, string>>(
                        score, new KeyValuePair<string, string>(nic.Name, text)));
                }
            }
        }
        catch (Exception)
        {
            // Enumeration failed: fall through with whatever was
            // collected (possibly empty -> the "not found" note).
        }

        bool anyReal = false;
        foreach (var item in found)
        {
            // score bit 0 (value 1) marks a non-virtual adapter.
            if ((item.Key & 1) != 0) { anyReal = true; break; }
        }
        var result = new List<KeyValuePair<string, string>>();
        found.Sort((x, y) => y.Key.CompareTo(x.Key));
        foreach (var item in found)
        {
            if (anyReal && (item.Key & 1) == 0) continue;
            result.Add(item.Value);
        }
        return result;
    }

    private static bool IsVirtualAdapter(NetworkInterface nic)
    {
        string text = ((nic.Name ?? string.Empty) + " " + (nic.Description ?? string.Empty))
            .ToLowerInvariant();
        string[] markers =
        {
            "virtual", "vmware", "virtualbox", "hyper-v", "vethernet",
            "docker", "wsl", "tailscale", "zerotier", "tap-", "tun",
            "loopback", "pseudo",
        };
        foreach (string marker in markers)
        {
            if (text.Contains(marker)) return true;
        }
        return false;
    }
    }
}
