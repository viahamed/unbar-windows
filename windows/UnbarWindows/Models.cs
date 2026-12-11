using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace UnbarWindows
{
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
        public ControlApiClient.ConnectRequest ToConnectRequest(AppSettings settings, string proxyUser, string proxyPass)
        {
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
                ProxyUser = proxyUser,
                ProxyPass = proxyPass,
                Lan = settings != null && settings.Lan,
                // The core needs the explicit flag: it is what
                // allows LAN + no credentials (an explicit user
                // choice); without it, empty credentials in LAN
                // mode are refused.
                Auth = settings == null ? true : settings.ProxyAuthEnabled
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
        [DataMember(Name = "logsEnabled")] public bool LogsEnabled { get; set; }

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

        public AppSettings()
        {
            SocksPort = 1080;
            HttpPort = 8080;
            ProxyUser = string.Empty;
            ProxyPassEncrypted = string.Empty;
            Lan = false;
            Autostart = false;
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
