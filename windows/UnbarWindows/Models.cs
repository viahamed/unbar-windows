using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.Serialization;

namespace UnbarWindows
{
    // The two connection modes (1.0.6). They are never active at
    // the same time: Proxy is the local SOCKS5 + HTTP proxy, Vpn is
    // the full tunnel through the all-users VPN service.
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

    // Client-side validation for the routing settings that are sent
    // to the core at connect (Iran geo bypass is a plain toggle;
    // the custom bypass list and the bandwidth caps are validated
    // here and again by the core). Error text is a Strings key, and
    // a rejected entry is never echoed back or logged: bypass
    // destinations are private.
    public static class RoutingSettingsValidator
    {
        public const int MaxBypassEntries = 512;
        public const int MaxBandwidthKBps = 10000000;

        // Splits exactly like the core (comma / semicolon /
        // whitespace), normalizes (lower-case, "*." prefix and one
        // trailing dot stripped) and de-duplicates. Returns false
        // with a Strings key when any entry is not a domain with a
        // dot, an IP, or a CIDR.
        public static bool TryNormalizeBypassList(
            string list, out string normalized, out int count, out string errorKey)
        {
            normalized = string.Empty;
            count = 0;
            errorKey = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<string>();
            string[] fields = (list ?? string.Empty).Split(
                new[] { ',', ';', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            foreach (string field in fields)
            {
                string entry = field.Trim().ToLowerInvariant();
                if (entry.StartsWith("*.", StringComparison.Ordinal))
                    entry = entry.Substring(2);
                if (entry.EndsWith(".", StringComparison.Ordinal))
                    entry = entry.Substring(0, entry.Length - 1);
                if (entry.Length == 0 || seen.Contains(entry)) continue;
                if (entry.Length > 253 || !IsValidBypassEntry(entry))
                {
                    errorKey = "bypass_invalid";
                    return false;
                }
                seen.Add(entry);
                entries.Add(entry);
                if (entries.Count > MaxBypassEntries)
                {
                    errorKey = "bypass_invalid";
                    return false;
                }
            }
            count = entries.Count;
            normalized = string.Join("\n", entries.ToArray());
            return true;
        }

        private static bool IsValidBypassEntry(string entry)
        {
            int slash = entry.IndexOf('/');
            if (slash >= 0)
            {
                // CIDR: strict IP + prefix length in range.
                if (entry.IndexOf('/', slash + 1) >= 0) return false;
                string address = entry.Substring(0, slash);
                string prefixText = entry.Substring(slash + 1);
                int prefix;
                if (!int.TryParse(prefixText,
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out prefix))
                    return false;
                bool ipv6 = address.IndexOf(':') >= 0;
                if (!IsStrictIp(address)) return false;
                return prefix >= 0 && prefix <= (ipv6 ? 128 : 32);
            }
            if (IsStrictIp(entry)) return true;
            // Domain: must contain a dot (a single label such as
            // "com" would bypass a whole TLD) and every label must
            // be a strict hostname label.
            if (entry.IndexOf('.') < 0) return false;
            return ServerValidation.IsStrictHostname(entry);
        }

        // Strict IP text: dotted-quad IPv4 with decimal octets, or
        // an IPv6 literal. IPAddress.TryParse alone accepts forms
        // like "1" or "0x7f000001", which must not pass as a
        // bypass destination.
        public static bool IsStrictIp(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (value.IndexOf(':') >= 0)
            {
                IPAddress parsed;
                return IPAddress.TryParse(value, out parsed) &&
                    parsed.AddressFamily ==
                        System.Net.Sockets.AddressFamily.InterNetworkV6;
            }
            string[] parts = value.Split('.');
            if (parts.Length != 4) return false;
            foreach (string part in parts)
            {
                if (part.Length == 0 || part.Length > 3) return false;
                if (part.Length > 1 && part[0] == '0') return false;
                int octet = 0;
                foreach (char c in part)
                {
                    if (c < '0' || c > '9') return false;
                    octet = octet * 10 + (c - '0');
                }
                if (octet > 255) return false;
            }
            return true;
        }

        public static bool IsValidBandwidth(int value)
        {
            return value >= 0 && value <= MaxBandwidthKBps;
        }
    }

    // A server as stored by the Windows UI (persisted to servers.json).
    // Extends the link-parsed ServerConfig with the fields the UI needs:
    // a stable id, subscription origin, and the last measured latency /
    // health (used by Fastest / Auto-switch and the Servers page).
    [DataContract]
    public sealed class StoredServer
    {
        [DataMember(Name = "id")] public int Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "zone")] public string Zone { get; set; }
        [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
        [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
        [DataMember(Name = "resolversCsv")] public string ResolversCsv { get; set; }
        [DataMember(Name = "country")] public string Country { get; set; }
        [DataMember(Name = "isSubscription")] public bool IsSubscription { get; set; }
        [DataMember(Name = "subscriptionUrl")] public string SubscriptionUrl { get; set; }
        // Owning subscription id (StoredSubscription.Id); 0 = manual
        // server. Mirrors Android ServerEntity.subscriptionId: refresh
        // and delete act on exactly the servers of one subscription.
        // IsSubscription/SubscriptionUrl stay for the badge and for
        // migrating pre-multi-subscription files.
        [DataMember(Name = "subscriptionId")] public int SubscriptionId { get; set; }
        // Last measured latency in ms; -1 = never tested.
        [DataMember(Name = "latencyMs")] public long LatencyMs { get; set; }
        // "unknown" | "ok" | "bad".
        [DataMember(Name = "health")] public string Health { get; set; }
        // Ticks (DateTime.UtcNow) of the last latency test; 0 = never.
        [DataMember(Name = "lastTestedTicks")] public long LastTestedTicks { get; set; }

        public StoredServer()
        {
            ResolverMode = "DISCOVERY";
            ResolversCsv = string.Empty;
            Country = "IR";
            LatencyMs = -1;
            Health = "unknown";
        }

        public static StoredServer FromConfig(ServerConfig cfg, int id, bool isSubscription, string subscriptionUrl, int subscriptionId = 0)
        {
            return new StoredServer
            {
                Id = id,
                Name = cfg.Name,
                Zone = cfg.Zone,
                Pubkey = cfg.Pubkey,
                ResolverMode = string.IsNullOrWhiteSpace(cfg.ResolverMode) ? "DISCOVERY" : cfg.ResolverMode,
                ResolversCsv = cfg.ResolversCsv ?? string.Empty,
                Country = string.IsNullOrWhiteSpace(cfg.Country) ? "IR" : cfg.Country,
                IsSubscription = isSubscription,
                SubscriptionUrl = subscriptionUrl ?? string.Empty,
                SubscriptionId = subscriptionId,
                LatencyMs = -1,
                Health = "unknown",
                LastTestedTicks = 0
            };
        }

        // The per-server resolver mode wins; the global setting is only the
        // default for servers imported without one (all links carry one).
        // Builds the /v1/connect body. In Proxy mode proxyUser /
        // proxyPass are the stored local-proxy credentials (empty
        // when auth is off) and the VPN fields stay empty. In VPN
        // mode the caller passes empty proxy credentials plus the
        // fresh per-session internal SOCKS credentials and the
        // physical interface index from the VPN service's prepare;
        // the user proxies, LAN and system proxy stay off. Geo
        // bypass, the custom bypass list and the bandwidth caps
        // are sent in BOTH modes (identical routing semantics).
        public ControlApiClient.ConnectRequest ToConnectRequest(
            AppSettings settings, string proxyUser, string proxyPass,
            ConnectionMode mode = ConnectionMode.Proxy,
            string vpnSocksUser = null, string vpnSocksPass = null,
            int physicalInterfaceIndex = 0)
        {
            string bypassList;
            int bypassCount;
            string bypassError;
            if (!RoutingSettingsValidator.TryNormalizeBypassList(
                    settings == null ? string.Empty : settings.BypassList,
                    out bypassList, out bypassCount, out bypassError))
            {
                // Never echo the list: destinations are private.
                throw new InvalidOperationException(
                    "The custom bypass list is not valid.");
            }
            bool vpn = mode == ConnectionMode.Vpn;
            return new ControlApiClient.ConnectRequest
            {
                Name = Name,
                Zone = Zone,
                Pubkey = Pubkey,
                ResolverMode = string.IsNullOrWhiteSpace(ResolverMode) ? "DISCOVERY" : ResolverMode,
                Resolvers = ResolversCsv ?? string.Empty,
                Country = Country ?? "IR",
                TcpMode = settings == null ? "auto" : settings.TcpMode,
                // "auto" (or anything unparsable) becomes 0; the
                // core normalizes manual values again at connect.
                // This also carries a Network test suggestion,
                // which is stored in DnsSize as an exact size.
                MaxAnswer = settings == null ? 0 : ParseAutoInt(settings.DnsSize),
                Mtu = settings == null ? 0 : ParseAutoInt(settings.Mtu),
                SocksPort = settings == null ? 1080 : settings.SocksPort,
                HttpPort = settings == null ? 8080 : settings.HttpPort,
                ProxyUser = vpn ? string.Empty : proxyUser,
                ProxyPass = vpn ? string.Empty : proxyPass,
                Lan = !vpn && settings != null && settings.Lan,
                // The core needs the explicit flag: it is what
                // allows LAN + no credentials (an explicit user
                // choice); without it, empty credentials in LAN
                // mode are refused. In VPN mode there is no user
                // proxy at all, so auth is explicitly off with
                // empty credentials.
                Auth = vpn ? false
                    : settings == null ? true : settings.ProxyAuthEnabled,
                Mode = ConnectionModes.ToWire(mode),
                VpnSocksUser = vpn ? (vpnSocksUser ?? string.Empty) : string.Empty,
                VpnSocksPass = vpn ? (vpnSocksPass ?? string.Empty) : string.Empty,
                PhysicalInterfaceIndex = vpn ? physicalInterfaceIndex : 0,
                GeoBypass = settings != null && settings.BypassEnabled,
                BypassList = bypassList,
                BwDownKBps = settings == null ? 0 : settings.BwDown,
                BwUpKBps = settings == null ? 0 : settings.BwUp
            };
        }

        // The scan request for this server: its credentials for the
        // stage-2 vetting plus the resolver list from the global
        // settings (built-in bundled list, the custom list, or the
        // imported list), mirroring Android's scan entry. Works
        // while disconnected; while connected the core scans on the
        // live tunnel and only ScanOver applies.
        public ControlApiClient.ScanStartRequest ToScanStartRequest(AppSettings settings)
        {
            string mode = settings == null ? "builtin" : (settings.ResolverMode ?? "builtin").Trim().ToLowerInvariant();
            string resolverMode = "BUILTIN";
            string resolvers = string.Empty;
            if (mode == "custom")
            {
                resolverMode = "CUSTOM";
                resolvers = settings.CustomResolvers ?? string.Empty;
            }
            else if (mode == "import")
            {
                resolverMode = "CUSTOM";
                string csv;
                if (settings.SavedPools != null &&
                    settings.SavedPools.TryGetValue("import", out csv) && csv != null)
                    resolvers = csv;
            }
            return new ControlApiClient.ScanStartRequest
            {
                Zone = Zone,
                Pubkey = Pubkey,
                Country = Country ?? "IR",
                TcpMode = settings == null ? "auto" : settings.TcpMode,
                ResolverMode = resolverMode,
                Resolvers = resolvers,
                ScanOver = settings == null ? "udp" : settings.ScanOver
            };
        }

        // Chip settings are stored as "auto" or a decimal size;
        // the control API takes 0 for Auto/default.
        private static int ParseAutoInt(string value)
        {
            int parsed;
            return int.TryParse(value, out parsed) ? parsed : 0;
        }
    }

    // One subscription (persisted to subscriptions.json), mirroring
    // Android SubscriptionEntity: its own id and URL, last successful
    // update, and how many servers it currently owns. Several can
    // exist side by side; each refreshes and deletes independently.
    // The URL is stored locally only and never logged.
    [DataContract]
    public sealed class StoredSubscription
    {
        [DataMember(Name = "id")] public int Id { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
        // Ticks (DateTime.UtcNow) of the last successful fetch; 0 = never.
        [DataMember(Name = "lastUpdatedTicks")] public long LastUpdatedTicks { get; set; }
        [DataMember(Name = "serverCount")] public int ServerCount { get; set; }
        [DataMember(Name = "createdTicks")] public long CreatedTicks { get; set; }

        public StoredSubscription()
        {
            Url = string.Empty;
        }
    }

    // App settings, persisted to settings.json (see SettingsStore). The
    // proxy password is NOT stored here in clear text: it lives in
    // ProxyPassEncrypted (DPAPI, see DpapiStore) and is decrypted on load.
    // Defaults match the preview Space / review doc decisions.
    [DataContract]
    public sealed class AppSettings
    {
        // Local proxy.
        [DataMember(Name = "socksPort")] public int SocksPort { get; set; }
        [DataMember(Name = "httpPort")] public int HttpPort { get; set; }
        [DataMember(Name = "proxyUser")] public string ProxyUser { get; set; }
        // DPAPI-protected (base64). Empty = not set yet.
        [DataMember(Name = "proxyPassEncrypted")] public string ProxyPassEncrypted { get; set; }
        [DataMember(Name = "lan")] public bool Lan { get; set; }
        [DataMember(Name = "autostart")] public bool Autostart { get; set; }

        // Connection mode (1.0.6): "proxy" | "vpn". Null in
        // settings files written before VPN existed, which means
        // Proxy (the only mode those builds had). AppState makes
        // the value explicit on first load after the upgrade.
        [DataMember(Name = "connectionMode")] public string ConnectionMode { get; set; }

        public ConnectionMode EffectiveConnectionMode
        {
            get { return ConnectionModes.Parse(ConnectionMode); }
        }

        public bool IsVpnMode
        {
            get { return EffectiveConnectionMode == UnbarWindows.ConnectionMode.Vpn; }
        }

        // VPN options. Nullable so pre-1.0.6 settings files load
        // as null, which means the safe defaults: kill switch ON,
        // local network direct ON. The UI always writes explicit
        // true/false once the values have been normalized.
        [DataMember(Name = "killSwitch")] public bool? KillSwitch { get; set; }
        [DataMember(Name = "lanDirect")] public bool? LanDirect { get; set; }

        public bool KillSwitchEnabled { get { return KillSwitch != false; } }
        public bool LanDirectEnabled { get { return LanDirect != false; } }

        // The user's system-proxy preference in Proxy mode. The
        // physical WinINet setting is turned off while VPN mode is
        // active (and on disconnect); this preference is what is
        // restored when Proxy mode connects again.
        [DataMember(Name = "systemProxy")] public bool SystemProxy { get; set; }

        // Whether the shared proxy username/password is required.
        // Nullable so settings files written before this toggle
        // existed load as null, which means ON (the old
        // always-on behaviour). The UI always writes true/false.
        [DataMember(Name = "proxyAuth")] public bool? ProxyAuth { get; set; }

        // The effective toggle: null (old settings file) counts as
        // ON. The stored username/password are never cleared by
        // turning auth off — they are only not sent.
        public bool ProxyAuthEnabled { get { return ProxyAuth != false; } }

        // Servers page: 1.0.5 Fastest / Auto-switch.
        [DataMember(Name = "fastest")] public bool Fastest { get; set; }
        [DataMember(Name = "autoSwitch")] public bool AutoSwitch { get; set; }

        // Connection: TCP mode ("auto" | "on" | "only" | "off"), DNS answer
        // size ("auto" | "512" | "752" | "992"; Auto probes up to
        // 1232 bytes, so there is no separate manual 1232), MTU
        // ("auto" | "1280" | "1400" | "1500").
        [DataMember(Name = "tcpMode")] public string TcpMode { get; set; }
        [DataMember(Name = "dnsSize")] public string DnsSize { get; set; }
        [DataMember(Name = "mtu")] public string Mtu { get; set; }

        // Resolvers: global list source ("builtin" | "custom" | "import"),
        // the custom list text, scan mode ("udp" | "udptcp"), and the
        // per-list saved resolver pools (pool key -> "ip:port,ip:port,...").
        // The pools are the 1.0.5 per-list saved resolver memory.
        [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
        [DataMember(Name = "customResolvers")] public string CustomResolvers { get; set; }
        [DataMember(Name = "scanOver")] public string ScanOver { get; set; }
        [DataMember(Name = "savedPools")] public Dictionary<string, string> SavedPools { get; set; }

        // Routing / geo-bypass (1.0.5 broader Iran lists).
        [DataMember(Name = "bypassEnabled")] public bool BypassEnabled { get; set; }
        [DataMember(Name = "bypassList")] public string BypassList { get; set; }
        [DataMember(Name = "bwDown")] public int BwDown { get; set; }
        [DataMember(Name = "bwUp")] public int BwUp { get; set; }
        [DataMember(Name = "geoVersion")] public string GeoVersion { get; set; }
        [DataMember(Name = "geoUpdated")] public string GeoUpdated { get; set; }

        // Appearance / system.
        [DataMember(Name = "language")] public string Language { get; set; }
        [DataMember(Name = "theme")] public string Theme { get; set; }
        [DataMember(Name = "speedTray")] public bool SpeedTray { get; set; }
        // Nullable so settings files written before this toggle
        // existed load as null, which means ON (the documented
        // default). A plain bool loaded as false for those files
        // (deserialization does not run the constructor), so no
        // unbar.log was ever created and support had nothing to
        // ask for. The UI always writes explicit true/false.
        [DataMember(Name = "logsEnabled")] public bool? LogsEnabled { get; set; }

        public bool LogsEnabledEffective { get { return LogsEnabled != false; } }

        // Subscription. SubAuto is the global auto-update switch.
        // SubUrl/SubUpdatedTicks are the pre-multi-subscription single
        // subscription: migrated into subscriptions.json on first load
        // (AppState.MigrateSubscriptions) and then cleared.
        [DataMember(Name = "subUrl")] public string SubUrl { get; set; }
        [DataMember(Name = "subAuto")] public bool SubAuto { get; set; }
        [DataMember(Name = "subUpdatedTicks")] public long SubUpdatedTicks { get; set; }

        // Network test: saved per-network profiles (max 16).
        [DataMember(Name = "netProfiles")] public int NetProfiles { get; set; }

        // Home: whether the proxy credentials row is expanded.
        [DataMember(Name = "credsVisible")] public bool CredsVisible { get; set; }

        // Selected server id, persisted so a restart keeps the
        // user's choice instead of falling back to the first.
        [DataMember(Name = "selectedServerId")] public int SelectedServerId { get; set; }

        public AppSettings()
        {
            SocksPort = 1080;
            HttpPort = 8080;
            ProxyUser = string.Empty;
            ProxyPassEncrypted = string.Empty;
            Lan = false;
            Autostart = false;
            ConnectionMode = "proxy";
            KillSwitch = true;
            LanDirect = true;
            SystemProxy = false;
            ProxyAuth = true;
            Fastest = false;
            AutoSwitch = true;
            TcpMode = "auto";
            DnsSize = "auto";
            Mtu = "auto";
            ResolverMode = "builtin";
            CustomResolvers = string.Empty;
            ScanOver = "udp";
            SavedPools = new Dictionary<string, string>();
            BypassEnabled = false;
            BypassList = string.Empty;
            BwDown = 0;
            BwUp = 0;
            GeoVersion = string.Empty;
            GeoUpdated = string.Empty;
            Language = "system";
            Theme = "system";
            SpeedTray = false;
            LogsEnabled = true;
            SubUrl = string.Empty;
            SubAuto = false;
            SubUpdatedTicks = 0;
            NetProfiles = 0;
            CredsVisible = false;
        }

        // The decrypted proxy password (empty when none is stored).
        // Kept in memory only; never written to a file or a log.
        // If DPAPI Protect fails (broken/locked-down profile), the
        // password is kept in memory for this session only — never
        // persisted in clear text — instead of crashing startup.
        private string _proxyPasswordMemory;

        public string ProxyPassword
        {
            get
            {
                if (string.IsNullOrEmpty(ProxyPassEncrypted))
                    return _proxyPasswordMemory ?? string.Empty;
                try { return DpapiStore.Unprotect(ProxyPassEncrypted); }
                catch (Exception) { return _proxyPasswordMemory ?? string.Empty; }
            }
            set
            {
                if (string.IsNullOrEmpty(value))
                {
                    ProxyPassEncrypted = string.Empty;
                    _proxyPasswordMemory = null;
                    return;
                }
                try
                {
                    ProxyPassEncrypted = DpapiStore.Protect(value);
                    _proxyPasswordMemory = null;
                }
                catch (Exception)
                {
                    ProxyPassEncrypted = string.Empty;
                    _proxyPasswordMemory = value;
                }
            }
        }
    }
}
