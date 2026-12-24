using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace UnbarWindows
{
    // Which resolvers a connect, a scan and a server test use, from the
    // global resolver settings (Settings → Resolvers), like Android's
    // TunnelManager (resolveListForSettings, candidateListForSettings,
    // userCandidatesForSettings, probeListForSettings):
    //
    //   Built-in: the bundled Iran list with Discovery; a saved scan
    //     pool seeds the session with its best 24 and the rest go as
    //     Discovery candidates.
    //   Custom / Import: only the user's own list (no bundled list, no
    //     Discovery); a saved pool for that list seeds it, the rest of
    //     the pool plus the list go as user candidates.
    //   Network (Android 1.0.7): only the current network's own DNS
    //     servers, with a saved pool per network. Other modes no longer
    //     add network DNS.
    //
    // Pools are the scan results saved per list in
    // AppSettings.SavedPools: "builtin", "custom#<sig>", "import#<sig>"
    // (Android 1.0.8: one pool per list, <sig> = 16 hex of SHA-256 over
    // the normalised, sorted list, so an edited or newly imported list
    // never reuses the old list's resolvers) and "network#<key>" (one
    // per network, at most 16, oldest dropped). A pool holds only the
    // resolvers a scan verified with Soar, best first.
    public static class ResolverLists
    {
        // Android ResolverHealthStore.SEED_COUNT.
        public const int SeedCount = 24;
        public const int MaxNetworkPools = 16;
        private const string NetworkPoolPrefix = "network#";

        public static string Mode(AppSettings s)
        {
            string mode = s == null ? null : s.ResolverMode;
            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase)) return "custom";
            if (string.Equals(mode, "import", StringComparison.OrdinalIgnoreCase)) return "import";
            if (string.Equals(mode, "network", StringComparison.OrdinalIgnoreCase)) return "network";
            return "builtin";
        }

        // The SavedPools key of the current mode (and, in Network mode,
        // of the current network). Null in Network mode without a
        // network.
        public static string PoolKey(AppSettings s)
        {
            string mode = Mode(s);
            if (mode == "builtin") return mode;
            if (mode == "custom" || mode == "import") return mode + "#" + ListSignature(ModeList(s));
            NetworkIdentity.Info net = NetworkIdentity.Current();
            return net == null ? null : NetworkPoolPrefix + net.Key;
        }

        // The tab a pool key belongs to: "builtin", "custom", "import"
        // or "network".
        public static string KindOf(string poolKey)
        {
            if (string.IsNullOrEmpty(poolKey)) return string.Empty;
            int hash = poolKey.IndexOf('#');
            return hash < 0 ? poolKey : poolKey.Substring(0, hash);
        }

        // Android ResolverHealthStore.listSignature: 16 hex chars of
        // SHA-256 over the normalised, sorted list.
        public static string ListSignature(List<string> entries)
        {
            var norm = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (entries != null)
                foreach (string e in entries)
                {
                    string t = (e ?? string.Empty).Trim().ToLowerInvariant();
                    if (t.Length > 0 && seen.Add(t)) norm.Add(t);
                }
            norm.Sort(StringComparer.Ordinal);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join(",", norm.ToArray())));
                var hex = new StringBuilder();
                for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        // The user's list for the mode: Custom's text, the imported
        // list, the live network DNS; empty in Built-in.
        public static List<string> ModeList(AppSettings s)
        {
            switch (Mode(s))
            {
                case "custom": return Parse(s.CustomResolvers);
                case "import": return Parse(s.ImportedResolvers);
                case "network":
                    NetworkIdentity.Info net = NetworkIdentity.Current();
                    return net == null ? new List<string>() : new List<string>(net.Dns);
                default: return new List<string>();
            }
        }

        // The saved pool for the current list. Network mode keeps only
        // entries that are still one of this network's DNS servers (a
        // DHCP change never leaks an old one in).
        public static List<string> Pool(AppSettings s)
        {
            var result = new List<string>();
            string key = PoolKey(s);
            string csv;
            if (key == null || s.SavedPools == null || !s.SavedPools.TryGetValue(key, out csv) ||
                string.IsNullOrWhiteSpace(csv))
                return result;
            HashSet<string> allowed = null;
            if (Mode(s) == "network")
                allowed = new HashSet<string>(ModeList(s), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in csv.Split(','))
            {
                string addr = part.Trim();
                if (addr.Length == 0 || !seen.Add(addr)) continue;
                if (allowed != null && !allowed.Contains(addr)) continue;
                result.Add(addr);
            }
            return result;
        }

        // Saves scan results as the pool of the current list. Network
        // pools are capped at MaxNetworkPools networks.
        public static void SavePool(AppSettings s, IEnumerable<string> addrs)
        {
            SavePool(s, PoolKey(s), addrs);
        }

        // Saves scan results as the pool of the list the scan was for
        // (its key pinned when the scan started), whatever list is
        // shown when it finishes.
        public static void SavePool(AppSettings s, string key, IEnumerable<string> addrs)
        {
            if (key == null) return;
            if (s.SavedPools == null) s.SavedPools = new Dictionary<string, string>();
            var list = new List<string>();
            if (addrs != null) list.AddRange(addrs);
            s.SavedPools.Remove(key);
            s.SavedPools[key] = string.Join(",", list.ToArray());
            // Rows no longer in this pool lose their measurements.
            List<PoolEntry> meta;
            if (s.PoolMeta != null && s.PoolMeta.TryGetValue(key, out meta) && meta != null)
            {
                var keep = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                meta.RemoveAll(e => e == null || e.Addr == null || !keep.Contains(e.Addr));
            }
            if (key.StartsWith(NetworkPoolPrefix, StringComparison.Ordinal))
            {
                // Oldest network dropped first (the order is kept in
                // NetworkPoolOrder: Dictionary order is not reliable).
                if (s.NetworkPoolOrder == null) s.NetworkPoolOrder = new List<string>();
                s.NetworkPoolOrder.Remove(key);
                s.NetworkPoolOrder.Add(key);
                while (s.NetworkPoolOrder.Count > MaxNetworkPools)
                {
                    s.SavedPools.Remove(s.NetworkPoolOrder[0]);
                    s.NetworkPoolOrder.RemoveAt(0);
                }
            }
            PruneMeta(s);
        }

        // Saves pool rows with their measurements (best first, as
        // given): the list into SavedPools, the rows into PoolMeta.
        public static void SavePoolEntries(AppSettings s, string key, List<PoolEntry> entries)
        {
            if (key == null) return;
            var addrs = new List<string>();
            var rows = new List<PoolEntry>();
            if (entries != null)
                foreach (PoolEntry e in entries)
                    if (e != null && !string.IsNullOrWhiteSpace(e.Addr))
                    {
                        addrs.Add(e.Addr);
                        rows.Add(e);
                    }
            if (s.PoolMeta == null) s.PoolMeta = new Dictionary<string, List<PoolEntry>>();
            s.PoolMeta[key] = rows;
            SavePool(s, key, addrs);
        }

        // The pool stored under key exactly as saved (no Network-mode
        // filter), best first, each row with its measurements when
        // known (RttMs -1 / CheckedAtMs 0 otherwise).
        public static List<PoolEntry> PoolEntries(AppSettings s, string key)
        {
            var result = new List<PoolEntry>();
            string csv;
            if (key == null || s.SavedPools == null || !s.SavedPools.TryGetValue(key, out csv) ||
                string.IsNullOrWhiteSpace(csv))
                return result;
            var meta = new Dictionary<string, PoolEntry>(StringComparer.OrdinalIgnoreCase);
            List<PoolEntry> rows;
            if (s.PoolMeta != null && s.PoolMeta.TryGetValue(key, out rows) && rows != null)
                foreach (PoolEntry e in rows)
                    if (e != null && !string.IsNullOrEmpty(e.Addr)) meta[e.Addr] = e;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in csv.Split(','))
            {
                string addr = part.Trim();
                if (addr.Length == 0 || !seen.Add(addr)) continue;
                PoolEntry m;
                result.Add(meta.TryGetValue(addr, out m)
                    ? new PoolEntry { Addr = addr, RttMs = m.RttMs, Loss = m.Loss, Transport = m.Transport ?? string.Empty, CheckedAtMs = m.CheckedAtMs }
                    : new PoolEntry { Addr = addr, RttMs = -1, Loss = null, Transport = string.Empty, CheckedAtMs = 0 });
            }
            return result;
        }

        // Measurements of pools that no longer exist go.
        private static void PruneMeta(AppSettings s)
        {
            if (s.PoolMeta == null) return;
            var drop = new List<string>();
            foreach (string k in s.PoolMeta.Keys)
                if (s.SavedPools == null || !s.SavedPools.ContainsKey(k)) drop.Add(k);
            foreach (string k in drop) s.PoolMeta.Remove(k);
        }

        public static void ClearPool(AppSettings s)
        {
            string key = PoolKey(s);
            if (key != null && s.SavedPools != null) s.SavedPools.Remove(key);
            PruneMeta(s);
        }

        // (Android 1.0.8 dropOtherListsOfMode) Custom / Import: a manual
        // scan of a list first deletes the saved results of every other
        // list of that mode, so a new list never shows or reuses the
        // previous list's resolvers. No-op for Built-in and Network.
        public static void DropOtherListsOfMode(AppSettings s, string keepKey)
        {
            string kind = KindOf(keepKey);
            if ((kind != "custom" && kind != "import") || s.SavedPools == null) return;
            var drop = new List<string>();
            foreach (string k in s.SavedPools.Keys)
                if (KindOf(k) == kind && k != keepKey) drop.Add(k);
            foreach (string k in drop) s.SavedPools.Remove(k);
            PruneMeta(s);
        }

        // (Android 1.0.8 clearModePools) Custom / Import Clear: delete
        // every saved scan result of that mode (all its lists) and its
        // finished-scan record.
        public static void ClearModePools(AppSettings s, string kind)
        {
            if (kind != "custom" && kind != "import") return;
            if (s.SavedPools != null)
            {
                var drop = new List<string>();
                foreach (string k in s.SavedPools.Keys)
                    if (KindOf(k) == kind) drop.Add(k);
                foreach (string k in drop) s.SavedPools.Remove(k);
            }
            PruneMeta(s);
            if (s.LastScans != null) s.LastScans.Remove(kind);
        }

        public sealed class ConnectPlan
        {
            public string ResolverMode;
            public string Resolvers = string.Empty;
            public string DiscoveryCandidates = string.Empty;
            public string UserCandidates = string.Empty;
            public string ProbeResolvers = string.Empty;
            // Set when the mode cannot run (Network mode with no
            // network DNS): the connect must fail, never fall back to
            // the bundled list.
            public string Error;
        }

        public static ConnectPlan PlanConnect(AppSettings s)
        {
            var plan = new ConnectPlan();
            string mode = Mode(s);
            List<string> pool = Pool(s);
            List<string> seed = Take(pool, 0, SeedCount);
            List<string> rest = Take(pool, SeedCount, int.MaxValue);
            if (mode == "builtin")
            {
                plan.ResolverMode = "DISCOVERY";
                plan.Resolvers = Csv(seed);
                plan.DiscoveryCandidates = Csv(rest);
                plan.ProbeResolvers = Csv(pool);
                return plan;
            }
            List<string> list = ModeList(s);
            plan.ResolverMode = "CUSTOM";
            if (list.Count == 0 && pool.Count == 0)
            {
                plan.Error = mode == "network" ? Strings.Get("net_mode_no_dns") : Strings.Get("res_list_empty");
                return plan;
            }
            if (pool.Count > 0)
            {
                plan.Resolvers = Csv(seed);
                var seedSet = new HashSet<string>(seed, StringComparer.OrdinalIgnoreCase);
                var user = new List<string>(rest);
                foreach (string a in list) if (!seedSet.Contains(a)) user.Add(a);
                plan.UserCandidates = Csv(user);
                plan.ProbeResolvers = Csv(pool);
            }
            else
            {
                plan.Resolvers = Csv(list);
                plan.ProbeResolvers = Csv(list);
            }
            return plan;
        }

        // Scan / server test: Built-in scans the bundled list; every
        // other mode scans exactly its own list.
        public static void PlanScan(AppSettings s, out string resolverMode, out string resolvers, out string error)
        {
            error = null;
            if (Mode(s) == "builtin")
            {
                resolverMode = "BUILTIN";
                resolvers = string.Empty;
                return;
            }
            resolverMode = "CUSTOM";
            List<string> list = ModeList(s);
            if (list.Count == 0)
            {
                // A server test may still use a saved pool.
                list = Pool(s);
            }
            resolvers = Csv(list);
            if (list.Count == 0)
                error = Mode(s) == "network" ? Strings.Get("net_mode_no_dns") : Strings.Get("res_list_empty");
        }

        public static List<string> Parse(string text)
        {
            List<string> valid;
            int invalid;
            Pages.ResolverText.Parse(text ?? string.Empty, out valid, out invalid);
            return valid;
        }

        private static List<string> Take(List<string> list, int skip, int count)
        {
            var result = new List<string>();
            for (int i = skip; i < list.Count && result.Count < count; i++) result.Add(list[i]);
            return result;
        }

        private static string Csv(List<string> list)
        {
            return list == null ? string.Empty : string.Join(",", list.ToArray());
        }
    }

    // The current network and its own DNS servers (Network resolver
    // mode). The network is the interface Windows routes the internet
    // through (GetBestInterface towards a public address). Its key is a
    // hash (never a name or an address in the clear) of the interface
    // id, its gateways and its DNS suffix, so a pool belongs to one
    // network and a different Wi-Fi gets its own.
    public static class NetworkIdentity
    {
        public sealed class Info
        {
            public string Key;
            public string Name;
            public List<string> Dns = new List<string>();
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

        public static Info Current()
        {
            try
            {
                int bestIndex = -1;
                uint idx;
                // 8.8.8.8 in network byte order as GetBestInterface wants it.
                uint dest = BitConverter.ToUInt32(new byte[] { 8, 8, 8, 8 }, 0);
                if (GetBestInterface(dest, out idx) == 0) bestIndex = (int)idx;

                NetworkInterface chosen = null;
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    int index = -1;
                    try
                    {
                        IPv4InterfaceProperties v4 = props.GetIPv4Properties();
                        if (v4 != null) index = v4.Index;
                    }
                    catch (Exception) { }
                    if (bestIndex >= 0 && index == bestIndex) { chosen = nic; break; }
                    if (chosen == null && HasGateway(props)) chosen = nic;
                }
                if (chosen == null) return null;

                IPInterfaceProperties p = chosen.GetIPProperties();
                var info = new Info { Name = chosen.Name };
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (IPAddress dns in p.DnsAddresses)
                {
                    string addr = null;
                    if (dns.AddressFamily == AddressFamily.InterNetwork)
                        addr = dns.ToString() + ":53";
                    else if (dns.AddressFamily == AddressFamily.InterNetworkV6 &&
                             !dns.IsIPv6LinkLocal && !dns.IsIPv6SiteLocal)
                        addr = "[" + dns.ToString() + "]:53";
                    if (addr != null && seen.Add(addr)) info.Dns.Add(addr);
                }
                var sig = new StringBuilder();
                sig.Append(chosen.Id).Append('|').Append(p.DnsSuffix ?? string.Empty);
                foreach (GatewayIPAddressInformation gw in p.GatewayAddresses)
                    sig.Append('|').Append(gw.Address);
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sig.ToString()));
                    var hex = new StringBuilder();
                    for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2"));
                    info.Key = hex.ToString();
                }
                return info;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool HasGateway(IPInterfaceProperties props)
        {
            foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
            {
                if (gw.Address != null && !gw.Address.Equals(IPAddress.Any) &&
                    !gw.Address.Equals(IPAddress.IPv6Any)) return true;
            }
            return false;
        }
    }
}
