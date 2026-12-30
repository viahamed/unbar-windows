using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.Serialization;

namespace UnbarWindows
{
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

        // A restored Android backup may carry up to 5000
        // bypass entries with no syntax check, while the core accepts
        // at most 512 domains / IPs / CIDRs and refuses the connect for
        // one bad entry. Keeps what TryNormalizeBypassList would accept
        // (same split, normalisation and de-duplication), drops the
        // rest and stops at MaxBypassEntries; dropped counts the
        // invalid entries and the ones past the cap.
        public static string NormalizeBypassListLenient(string list, out int count, out int dropped)
        {
            count = 0;
            dropped = 0;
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
                seen.Add(entry);
                if (entry.Length > 253 || !IsValidBypassEntry(entry) || entries.Count >= MaxBypassEntries)
                {
                    dropped++;
                    continue;
                }
                entries.Add(entry);
            }
            count = entries.Count;
            return string.Join("\n", entries.ToArray());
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

        // Android parity (1.0.6-1.0.8): the resolvers come from the
        // global resolver settings (Built-in / Custom / Import /
        // Network, see ResolverLists), not from the link a server was
        // imported with — Android stores no per-server resolver mode
        // either. The session options (geo bypass, own bypass list,
        // bandwidth caps, diagnostic logging, resolver pool lists)
        // travel with the connect so the core applies them, as
        // Android's service does. Throws InvalidOperationException
        // when the mode cannot run (Network mode with no network
        // DNS): never a silent fallback to the bundled list.
        //
        // 1.0.6 modes: in Proxy mode proxyUser / proxyPass are the
        // stored local-proxy credentials (empty when auth is off) and
        // the VPN fields stay empty. In VPN mode the caller also
        // passes the fresh per-session internal SOCKS credentials and
        // the physical interface index from the VPN service's
        // prepare. The user SOCKS/HTTP proxies run in Proxy mode and,
        // in VPN mode, only when Share LAN is on (bound to all
        // interfaces for other devices); VPN + LAN off sends no user
        // credentials and no user ports. The system proxy stays off
        // in VPN mode either way. Every routing/session option above
        // is sent in BOTH modes (identical semantics).
        public ControlApiClient.ConnectRequest ToConnectRequest(
            AppSettings settings, string proxyUser, string proxyPass,
            ConnectionMode mode = ConnectionMode.Proxy,
            string vpnSocksUser = null, string vpnSocksPass = null,
            int physicalInterfaceIndex = 0)
        {
            ResolverLists.ConnectPlan plan = settings == null
                ? new ResolverLists.ConnectPlan { ResolverMode = "DISCOVERY" }
                : ResolverLists.PlanConnect(settings);
            if (!string.IsNullOrEmpty(plan.Error)) throw new InvalidOperationException(plan.Error);
            NetworkSettings net = settings == null ? null : NetworkSettingsStore.ForCurrentNetwork(settings);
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
            bool lan = settings != null && settings.Lan;
            bool userProxy = !vpn || lan;
            return new ControlApiClient.ConnectRequest
            {
                Name = Name,
                Zone = Zone,
                Pubkey = Pubkey,
                ResolverMode = plan.ResolverMode,
                Resolvers = plan.Resolvers,
                DiscoveryCandidates = plan.DiscoveryCandidates,
                UserCandidates = plan.UserCandidates,
                ProbeResolvers = plan.ProbeResolvers,
                Country = Country ?? "IR",
                // Settings saved for this network with the Network
                // test's "Use for this network" win for this connect.
                TcpMode = net != null && !string.IsNullOrEmpty(net.TcpMode) ? net.TcpMode
                    : settings == null ? "auto" : settings.TcpMode,
                // "auto" (or anything unparsable) becomes 0; the
                // core normalizes manual values again at connect.
                // The per-network size goes through the
                // same normalising as the global one.
                MaxAnswer = net != null && net.MaxAnswer >= 0 ? AnswerSize.Normalize(net.MaxAnswer)
                    : settings == null ? 0 : AnswerSize.Normalize(ParseAutoInt(settings.DnsSize)),
                Mtu = settings == null ? 0 : ParseAutoInt(settings.Mtu),
                SocksPort = !userProxy ? 0
                    : settings == null ? 1080 : settings.SocksPort,
                HttpPort = !userProxy ? 0
                    : settings == null ? 8080 : settings.HttpPort,
                ProxyUser = userProxy ? proxyUser : string.Empty,
                ProxyPass = userProxy ? proxyPass : string.Empty,
                Lan = lan,
                // The core needs the explicit flag: it is what
                // allows LAN + no credentials (an explicit user
                // choice); without it, empty credentials in LAN
                // mode are refused in both connection modes. With
                // no user proxy (VPN + LAN off) auth is explicitly
                // off with empty credentials.
                Auth = !userProxy ? false
                    : settings == null ? true : settings.ProxyAuthEnabled,
                Mode = ConnectionModes.ToWire(mode),
                VpnSocksUser = vpn ? (vpnSocksUser ?? string.Empty) : string.Empty,
                VpnSocksPass = vpn ? (vpnSocksPass ?? string.Empty) : string.Empty,
                PhysicalInterfaceIndex = vpn ? physicalInterfaceIndex : 0,
                GeoBypass = settings != null && settings.BypassEnabled,
                BypassList = bypassList,
                BwDownKBps = settings == null ? 0 : Math.Max(0, settings.BwDown),
                BwUpKBps = settings == null ? 0 : Math.Max(0, settings.BwUp),
                DiagnosticLogs = settings != null && settings.LogsEnabled == true,
                ScanOver = settings == null ? "udp" : settings.ScanOver,
                // Psiphon (1.1.0): off by default, "" region = Auto.
                PsiphonEnabled = settings != null && settings.PsiphonEnabled,
                PsiphonRegion = settings == null ? string.Empty : settings.PsiphonRegionEffective,
                PsiphonShowOnHome = settings == null || settings.PsiphonShowOnHomeEffective
            };
        }

        // The scan request for this server: its credentials for the
        // stage-2 vetting plus the resolver list from the global
        // settings (the bundled list in Built-in; the Custom, Import
        // or current network's list otherwise), mirroring Android's
        // scan entry. Works while disconnected; while connected the
        // core scans on the live tunnel and only ScanOver applies.
        // Error is set when the mode has no list to scan.
        public ControlApiClient.ScanStartRequest ToScanStartRequest(AppSettings settings)
        {
            string error;
            return ToScanStartRequest(settings, out error);
        }

        public ControlApiClient.ScanStartRequest ToScanStartRequest(AppSettings settings, out string error)
        {
            string resolverMode = "BUILTIN";
            string resolvers = string.Empty;
            error = null;
            if (settings != null) ResolverLists.PlanScan(settings, out resolverMode, out resolvers, out error);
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

    // Android normalizeMaxAnswer, for the global DNS answer size and the
    // sizes saved per network alike: 0 = Auto; exact class sizes (512 +
    // 48k, up to 1232) are kept, legacy 768 / 1024 become 752 / 992,
    // anything else becomes Auto.
    public static class AnswerSize
    {
        public static int Normalize(int value)
        {
            if (value == 0) return 0;
            if (value == 768) return 752;
            if (value == 1024) return 992;
            if (value > 1232) return 0;
            if (value >= 512 && (value - 512) % 48 == 0) return value;
            return 0;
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
    // Defaults match the preview / review doc decisions.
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

        // Connection mode: "proxy" | "vpn". Null in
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
        // size ("auto" | "512" | "1232", Android; Auto probes up
        // from 512 and stays at the largest size that gets through,
        // manual 1232 starts at the top; a legacy 752/992 or a network
        // test class size is kept and shown as its own chip), MTU
        // ("auto" | "1280" | "1400" | "1500").
        [DataMember(Name = "tcpMode")] public string TcpMode { get; set; }
        [DataMember(Name = "dnsSize")] public string DnsSize { get; set; }
        [DataMember(Name = "mtu")] public string Mtu { get; set; }

        // Resolvers: global list source ("builtin" | "custom" | "import" | "network"),
        // the custom list text, scan mode ("udp" | "udptcp"), and the
        // per-list saved resolver pools (pool key -> "ip:port,ip:port,...").
        // The pools are the 1.0.5 per-list saved resolver memory.
        [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
        [DataMember(Name = "customResolvers")] public string CustomResolvers { get; set; }
        [DataMember(Name = "scanOver")] public string ScanOver { get; set; }
        [DataMember(Name = "savedPools")] public Dictionary<string, string> SavedPools { get; set; }

        // Routing / geo-bypass (1.0.5 broader Iran lists).
        // (Android parity) Iran geo bypass, read like Android's
        // resolveIranGeoBypass: the stored choice when there is one,
        // otherwise on, except on an install that already had settings
        // from before the default changed (IranGeoBypassLegacyOff, an
        // install-origin marker and not a user choice), which keeps its
        // old implicit off. BypassStored stays absent (null) until the
        // user taps the switch or a backup restore writes a value.
        [DataMember(Name = "bypassEnabled", EmitDefaultValue = false)] public bool? BypassStored { get; set; }
        [DataMember(Name = "iranGeoBypassLegacyOff", EmitDefaultValue = false)] public bool? IranGeoBypassLegacyOff { get; set; }

        [IgnoreDataMember]
        public bool BypassEnabled
        {
            get { return BypassStored ?? !(IranGeoBypassLegacyOff == true); }
            set { BypassStored = value; }
        }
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

        // Psiphon inside Unbar (1.1.0): switch default OFF, region
        // "" = Auto (fastest), Show on Home default ON (nullable so
        // pre-1.1.0 files load as on), known regions = last usable
        // list the core reported (no-usable countries already hidden).
        [DataMember(Name = "psiphonEnabled")] public bool PsiphonEnabled { get; set; }
        [DataMember(Name = "psiphonRegion")] public string PsiphonRegion { get; set; }
        [DataMember(Name = "psiphonShowOnHome", EmitDefaultValue = false)] public bool? PsiphonShowOnHome { get; set; }
        [DataMember(Name = "psiphonKnownRegions")] public List<string> PsiphonKnownRegions { get; set; }

        public bool PsiphonShowOnHomeEffective { get { return PsiphonShowOnHome != false; } }

        // "" = Auto; a manual region is a two-letter ISO code.
        public string PsiphonRegionEffective
        {
            get
            {
                string r = (PsiphonRegion ?? string.Empty).Trim().ToUpperInvariant();
                return r.Length == 2 && char.IsLetter(r[0]) && char.IsLetter(r[1]) ? r : string.Empty;
            }
        }

        // Network test: saved per-network profiles (max 16).
        [DataMember(Name = "netProfiles")] public int NetProfiles { get; set; }

        // Home: whether the proxy credentials row is expanded.
        [DataMember(Name = "credsVisible")] public bool CredsVisible { get; set; }

        // Import resolver list (Android Import mode), kept apart
        // from the scan pools: CSV of the cleaned entries, the file
        // name and when it was imported (UTC ticks).
        [DataMember(Name = "importedResolvers")] public string ImportedResolvers { get; set; }
        [DataMember(Name = "importFileName")] public string ImportFileName { get; set; }
        [DataMember(Name = "importedAtTicks")] public long ImportedAtTicks { get; set; }

        // Network mode: the network pools in the order they were
        // saved (oldest first), so the 17th network drops the oldest.
        [DataMember(Name = "networkPoolOrder")] public List<string> NetworkPoolOrder { get; set; }

        // The last finished manual scan of each tab
        // kind ("builtin", "custom", "import", "network"), with the
        // pool it was for. Kept across restarts, so a scanned tab
        // keeps its stepper and box and an unscanned tab stays empty.
        [DataMember(Name = "lastScans")] public Dictionary<string, CompletedScan> LastScans { get; set; }

        // (Android ResolverHealthStore rows) What the pool rows in
        // SavedPools were measured at: pool key -> one entry per saved
        // resolver (ping, loss, transport, when last verified), so the
        // connected session's saver (SessionPoolSaver) can merge and
        // rank like Android's mergeVerified. SavedPools stays the list
        // of record; an address without an entry here is a pool row
        // saved before this field existed (unknown ping).
        [DataMember(Name = "poolMeta", EmitDefaultValue = false)] public Dictionary<string, List<PoolEntry>> PoolMeta { get; set; }

        // Settings saved per network by the Network test ("Use for
        // this network"), keyed by NetworkIdentity key. At most 16.
        [DataMember(Name = "networkSettings")] public List<NetworkSettings> NetworkSettingsList { get; set; }

        // Colours: "unbar" (the brand blue and
        // orange) or "custom" (the user's own main + accent pair,
        // "#RRGGBB"). One pair serves both themes.
        [DataMember(Name = "colorMode")] public string ColorMode { get; set; }
        [DataMember(Name = "colorMain")] public string ColorMain { get; set; }
        [DataMember(Name = "colorAccent")] public string ColorAccent { get; set; }

        // Settings-file migrations already applied (see
        // SettingsStore.Load). 0 = a file written before 1.0.8 parity.
        [DataMember(Name = "settingsVersion")] public int SettingsVersion { get; set; }

        public const int CurrentSettingsVersion = 5;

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
            // Android: Fastest and Auto switch are both off
            // until the user turns them on, independently.
            AutoSwitch = false;
            TcpMode = "auto";
            DnsSize = "auto";
            Mtu = "auto";
            ResolverMode = "builtin";
            CustomResolvers = string.Empty;
            ScanOver = "udp";
            SavedPools = new Dictionary<string, string>();
            BypassStored = null;
            IranGeoBypassLegacyOff = null;
            BypassList = string.Empty;
            BwDown = 0;
            BwUp = 0;
            GeoVersion = string.Empty;
            GeoUpdated = string.Empty;
            Language = "system";
            Theme = "system";
            SpeedTray = false;
            // Android: diagnostic logs are off by default.
            LogsEnabled = false;
            PsiphonEnabled = false;
            PsiphonRegion = string.Empty;
            PsiphonShowOnHome = true;
            PsiphonKnownRegions = new List<string>();
            SubUrl = string.Empty;
            SubAuto = false;
            SubUpdatedTicks = 0;
            NetProfiles = 0;
            CredsVisible = false;
            ImportedResolvers = string.Empty;
            ImportFileName = string.Empty;
            NetworkPoolOrder = new List<string>();
            LastScans = new Dictionary<string, CompletedScan>();
            PoolMeta = new Dictionary<string, List<PoolEntry>>();
            NetworkSettingsList = new List<NetworkSettings>();
            ColorMode = "unbar";
            ColorMain = string.Empty;
            ColorAccent = string.Empty;
            SettingsVersion = CurrentSettingsVersion;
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

    // Settings saved for one network by the Network test (Android
    // NetworkSettingsStore): TCP mode and answer size for connects on
    // that network only. MaxAnswer -1 = not saved (use the global).
    // (Android CompletedScan) Final counts of a finished manual
    // scan, the pool it was saved to, and the Soar-verified resolvers it
    // saved (best first), shown in that tab's saved box.
    [DataContract]
    public sealed class CompletedScan
    {
        [DataMember(Name = "owner")] public string OwnerKey { get; set; }
        [DataMember(Name = "tested")] public int Tested { get; set; }
        [DataMember(Name = "total")] public int Total { get; set; }
        [DataMember(Name = "responding")] public int Responding { get; set; }
        [DataMember(Name = "verified")] public int Verified { get; set; }
        [DataMember(Name = "rows")] public List<ScanResolver> Rows { get; set; }
    }

    // (Android RememberedResolver) One saved pool row: RttMs -1 =
    // unknown (a row saved before PoolMeta), Loss null = not measured,
    // CheckedAtMs = Unix ms of the last Soar verdict (0 = unknown).
    [DataContract]
    public sealed class PoolEntry
    {
        [DataMember(Name = "addr")] public string Addr { get; set; }
        [DataMember(Name = "rttMs")] public int RttMs { get; set; }
        [DataMember(Name = "loss", EmitDefaultValue = false)] public double? Loss { get; set; }
        [DataMember(Name = "transport", EmitDefaultValue = false)] public string Transport { get; set; }
        [DataMember(Name = "checkedAtMs")] public long CheckedAtMs { get; set; }
    }

    [DataContract]
    public sealed class ScanResolver
    {
        [DataMember(Name = "addr")] public string Addr { get; set; }
        [DataMember(Name = "rttMs")] public int RttMs { get; set; }
        [DataMember(Name = "loss")] public double Loss { get; set; }
        [DataMember(Name = "transport")] public string Transport { get; set; }
    }

    [DataContract]
    public sealed class NetworkSettings
    {
        [DataMember(Name = "key")] public string Key { get; set; }
        [DataMember(Name = "tcpMode")] public string TcpMode { get; set; }
        [DataMember(Name = "maxAnswer")] public int MaxAnswer { get; set; }
        [DataMember(Name = "savedTicks")] public long SavedTicks { get; set; }
    }

    public static class NetworkSettingsStore
    {
        public const int MaxNetworks = 16;

        public static NetworkSettings ForCurrentNetwork(AppSettings s)
        {
            if (s == null || s.NetworkSettingsList == null || s.NetworkSettingsList.Count == 0) return null;
            NetworkIdentity.Info net = NetworkIdentity.Current();
            return net == null ? null : Find(s, net.Key);
        }

        public static NetworkSettings Find(AppSettings s, string key)
        {
            if (s == null || s.NetworkSettingsList == null || string.IsNullOrEmpty(key)) return null;
            foreach (NetworkSettings n in s.NetworkSettingsList)
                if (n != null && string.Equals(n.Key, key, StringComparison.Ordinal)) return n;
            return null;
        }

        public static void Save(AppSettings s, string key, string tcpMode, int maxAnswer)
        {
            if (s == null || string.IsNullOrEmpty(key)) return;
            if (s.NetworkSettingsList == null) s.NetworkSettingsList = new List<NetworkSettings>();
            s.NetworkSettingsList.RemoveAll(n => n == null || string.Equals(n.Key, key, StringComparison.Ordinal));
            s.NetworkSettingsList.Add(new NetworkSettings
            {
                Key = key,
                TcpMode = tcpMode,
                MaxAnswer = maxAnswer < 0 ? -1 : AnswerSize.Normalize(maxAnswer),
                SavedTicks = DateTime.UtcNow.Ticks
            });
            while (s.NetworkSettingsList.Count > MaxNetworks) s.NetworkSettingsList.RemoveAt(0);
        }

        public static bool Forget(AppSettings s, string key)
        {
            if (s == null || s.NetworkSettingsList == null || string.IsNullOrEmpty(key)) return false;
            return s.NetworkSettingsList.RemoveAll(n => n == null || string.Equals(n.Key, key, StringComparison.Ordinal)) > 0;
        }
    }
}
