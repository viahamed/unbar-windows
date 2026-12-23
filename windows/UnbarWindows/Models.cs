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

        // Android parity (1.0.6-1.0.8): the resolvers come from the
        // global resolver settings (Built-in / Custom / Import /
        // Network, see ResolverLists), not from the link a server was
        // imported with — Android stores no per-server resolver mode
        // either. The session options (geo bypass, own bypass list,
        // bandwidth caps, diagnostic logging) travel with the connect
        // so the core applies them, as Android's service does. Throws
        // InvalidOperationException when the mode cannot run (Network
        // mode with no network DNS): never a silent fallback to the
        // bundled list.
        public ControlApiClient.ConnectRequest ToConnectRequest(AppSettings settings, string proxyUser, string proxyPass)
        {
            ResolverLists.ConnectPlan plan = settings == null
                ? new ResolverLists.ConnectPlan { ResolverMode = "DISCOVERY" }
                : ResolverLists.PlanConnect(settings);
            if (!string.IsNullOrEmpty(plan.Error)) throw new InvalidOperationException(plan.Error);
            NetworkSettings net = settings == null ? null : NetworkSettingsStore.ForCurrentNetwork(settings);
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
                MaxAnswer = net != null && net.MaxAnswer >= 0 ? net.MaxAnswer
                    : settings == null ? 0 : ParseAutoInt(settings.DnsSize),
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
                Auth = settings == null ? true : settings.ProxyAuthEnabled,
                GeoBypass = settings != null && settings.BypassEnabled,
                BypassDomains = settings == null ? string.Empty : (settings.BypassList ?? string.Empty),
                UploadLimitBps = settings == null ? 0 : Math.Max(0, (long)settings.BwUp) * 1024L,
                DownloadLimitBps = settings == null ? 0 : Math.Max(0, (long)settings.BwDown) * 1024L,
                DiagnosticLogs = settings != null && settings.LogsEnabled,
                ScanOver = settings == null ? "udp" : settings.ScanOver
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
        // size ("auto" | "512" | "1232", Android 1.0.6; Auto probes up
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

        // Import resolver list (Android 1.0.2 Import mode), kept apart
        // from the scan pools: CSV of the cleaned entries, the file
        // name and when it was imported (UTC ticks).
        [DataMember(Name = "importedResolvers")] public string ImportedResolvers { get; set; }
        [DataMember(Name = "importFileName")] public string ImportFileName { get; set; }
        [DataMember(Name = "importedAtTicks")] public long ImportedAtTicks { get; set; }

        // Network mode: the network pools in the order they were
        // saved (oldest first), so the 17th network drops the oldest.
        [DataMember(Name = "networkPoolOrder")] public List<string> NetworkPoolOrder { get; set; }

        // Settings saved per network by the Network test ("Use for
        // this network"), keyed by NetworkIdentity key. At most 16.
        [DataMember(Name = "networkSettings")] public List<NetworkSettings> NetworkSettingsList { get; set; }

        // (Android 1.0.8) Colours: "unbar" (the brand blue and
        // orange) or "custom" (the user's own main + accent pair,
        // "#RRGGBB"). One pair serves both themes.
        [DataMember(Name = "colorMode")] public string ColorMode { get; set; }
        [DataMember(Name = "colorMain")] public string ColorMain { get; set; }
        [DataMember(Name = "colorAccent")] public string ColorAccent { get; set; }

        // Settings-file migrations already applied (see
        // SettingsStore.Load). 0 = a file written before 1.0.8 parity.
        [DataMember(Name = "settingsVersion")] public int SettingsVersion { get; set; }

        public const int CurrentSettingsVersion = 3;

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
            // Android 1.0.6+: Fastest and Auto switch are both off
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
            // Android 1.0.4+: diagnostic logs are off by default.
            LogsEnabled = false;
            SubUrl = string.Empty;
            SubAuto = false;
            SubUpdatedTicks = 0;
            NetProfiles = 0;
            CredsVisible = false;
            ImportedResolvers = string.Empty;
            ImportFileName = string.Empty;
            NetworkPoolOrder = new List<string>();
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
                MaxAnswer = maxAnswer,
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
