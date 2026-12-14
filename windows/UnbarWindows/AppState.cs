using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // The single source of truth for the UI: the server list, the
    // settings, the selected server, and the connection service. Pages
    // read from here and subscribe to its events; they never keep their
    // own copy of the servers or settings. Persistence is wired here:
    // servers.json + settings.json under %APPDATA%\Unbar (see Stores).
    public sealed class AppState
    {
        private static readonly AppState _instance = new AppState();
        public static AppState Current { get { return _instance; } }

        private readonly object _lock = new object();

        public List<StoredServer> Servers { get; private set; }
        public List<StoredSubscription> Subscriptions { get; private set; }
        public AppSettings Settings { get; private set; }
        public int SelectedServerId { get; private set; }
        public ConnectionService Connection { get; private set; }
        // Records every session to history.json from app start (see
        // HistoryRecorder); the History page only renders the list.
        public HistoryRecorder History { get; private set; }

        // Raised on the UI thread whenever the server list changes.
        public event EventHandler ServersChanged;
        // Raised whenever the subscription list changes.
        public event EventHandler SubscriptionsChanged;
        // Raised on the UI thread whenever a setting changes.
        public event EventHandler SettingsChanged;
        // Raised on the UI thread whenever the selected server changes.
        public event EventHandler SelectedServerChanged;
        // App log lines (also written to unbar.log when logging is on).
        public event EventHandler<string> LogLine;

        private AppState() { }

        // Call once from App startup (on the UI thread) before any page
        // is shown. Loads servers + settings, generates a random proxy
        // password on first run (decision 13), and starts the core lazily
        // (the core is only spawned when the user first connects).
        public void Initialize(System.Windows.Threading.Dispatcher dispatcher)
        {
            Servers = ServerStore.Load();
            Subscriptions = SubscriptionStore.Load();
            Settings = SettingsStore.Load();
            MigrateSubscriptions();
            EnsureProxyCredentials();
            // Settings files written before the auth toggle existed
            // load ProxyAuth as null; that means ON (the old
            // always-on behaviour). Make it explicit so nothing
            // downstream has to guess.
            if (Settings.ProxyAuth == null)
            {
                Settings.ProxyAuth = true;
                SaveSettings();
            }
            // 1.0.6 upgrade: settings files written before VPN
            // existed have no connectionMode / killSwitch /
            // lanDirect. The safe defaults are Proxy mode, kill
            // switch on, local network direct on; make them
            // explicit and persisted once, here.
            bool modeChanged = false;
            string normalizedMode = ConnectionModes.ToWire(
                Settings.EffectiveConnectionMode);
            if (!string.Equals(Settings.ConnectionMode, normalizedMode,
                    StringComparison.Ordinal))
            {
                Settings.ConnectionMode = normalizedMode;
                modeChanged = true;
            }
            if (Settings.KillSwitch == null)
            {
                Settings.KillSwitch = true;
                modeChanged = true;
            }
            if (Settings.LanDirect == null)
            {
                Settings.LanDirect = true;
                modeChanged = true;
            }
            if (modeChanged) SaveSettings();
            SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            Connection = new ConnectionService(dispatcher);
            Connection.LogLine += (sender, line) => OnLog(line);
            Connection.ConnectionChanged += (sender, connected) => { /* pages listen via Connection events */ };
            // History recording starts here, at app start — not when
            // the History page is first opened (see HistoryRecorder).
            History = new HistoryRecorder(Connection);
            // Android parity: with auto-update on, every subscription
            // refreshes when the app opens. Fire-and-forget but fully
            // observed inside RefreshAllSubscriptionsAsync.
            if (Settings.SubAuto && Subscriptions.Count > 0)
            {
                _ = RefreshAllSubscriptionsAsync();
            }
        }

        // Pre-multi-subscription files kept ONE subscription URL in
        // settings and tagged its servers with that URL. Move it into
        // subscriptions.json as a normal entry and link its servers
        // by id, so nothing is lost; then clear the legacy fields.
        // Servers tagged with a URL that has no entry (e.g. the old
        // URL was edited after fetching) get their own entry too.
        private void MigrateSubscriptions()
        {
            bool subsChanged = false;
            bool serversChanged = false;
            bool settingsChanged = false;

            Func<string, StoredSubscription> findOrCreate = url =>
            {
                foreach (var sub in Subscriptions)
                {
                    if (string.Equals(sub.Url, url, StringComparison.Ordinal))
                        return sub;
                }
                var created = new StoredSubscription
                {
                    Id = SubscriptionStore.NextId(Subscriptions),
                    Url = url,
                    CreatedTicks = DateTime.UtcNow.Ticks
                };
                Subscriptions.Add(created);
                subsChanged = true;
                return created;
            };

            string legacyUrl = (Settings.SubUrl ?? string.Empty).Trim();
            if (legacyUrl.Length > 0 && SubscriptionClient.IsValidSubscriptionUrl(legacyUrl))
            {
                StoredSubscription legacy = findOrCreate(legacyUrl);
                if (legacy.LastUpdatedTicks == 0 && Settings.SubUpdatedTicks > 0)
                {
                    legacy.LastUpdatedTicks = Settings.SubUpdatedTicks;
                    subsChanged = true;
                }
            }
            if (!string.IsNullOrEmpty(Settings.SubUrl) || Settings.SubUpdatedTicks != 0)
            {
                Settings.SubUrl = string.Empty;
                Settings.SubUpdatedTicks = 0;
                settingsChanged = true;
            }

            foreach (var server in Servers)
            {
                if (server.SubscriptionId != 0)
                {
                    server.IsSubscription = true;
                    continue;
                }
                if (!server.IsSubscription) continue;
                string url = (server.SubscriptionUrl ?? string.Empty).Trim();
                if (url.Length == 0 || !SubscriptionClient.IsValidSubscriptionUrl(url))
                {
                    // Orphan badge with no usable source: it becomes a
                    // manual server rather than pointing nowhere.
                    server.IsSubscription = false;
                    server.SubscriptionUrl = string.Empty;
                    serversChanged = true;
                    continue;
                }
                server.SubscriptionId = findOrCreate(url).Id;
                serversChanged = true;
            }

            foreach (var sub in Subscriptions)
            {
                int count = 0;
                foreach (var server in Servers)
                    if (server.SubscriptionId == sub.Id) count++;
                if (sub.ServerCount != count)
                {
                    sub.ServerCount = count;
                    subsChanged = true;
                }
            }

            if (subsChanged) SaveSubscriptions();
            if (serversChanged) SaveServers();
            if (settingsChanged) SaveSettings();
        }

        private void EnsureProxyCredentials()
        {
            bool changed = false;
            if (string.IsNullOrWhiteSpace(Settings.ProxyUser))
            {
                Settings.ProxyUser = "unbar-" + RandomAlnum(6);
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(Settings.ProxyPassword))
            {
                Settings.ProxyPassword = RandomAlnum(16);
                changed = true;
            }
            if (changed) SaveSettings();
        }

        private static string RandomAlnum(int length)
        {
            const string alnum = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            byte[] bytes = new byte[length];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            var sb = new System.Text.StringBuilder(length);
            foreach (byte b in bytes) sb.Append(alnum[b % alnum.Length]);
            return sb.ToString();
        }

        // A stable copy for callers that enumerate while background
        // work (latency tests, subscription refresh) may add, remove,
        // or replace entries in the live list. Enumerating Servers
        // directly across an await is what produced the
        // "Collection was modified" background error: writing a test
        // result back replaced the entry being enumerated.
        public List<StoredServer> ServersSnapshot()
        {
            lock (_lock)
            {
                return Servers == null
                    ? new List<StoredServer>()
                    : new List<StoredServer>(Servers);
            }
        }

        public StoredServer SelectedServer
        {
            get
            {
                List<StoredServer> servers = ServersSnapshot();
                foreach (var s in servers) if (s.Id == SelectedServerId) return s;
                return servers.Count > 0 ? servers[0] : null;
            }
        }

        public void SelectServer(int id)
        {
            lock (_lock)
            {
                if (SelectedServerId == id) return;
                SelectedServerId = id;
            }
            if (SelectedServerChanged != null) SelectedServerChanged(this, EventArgs.Empty);
        }

        public void AddServer(StoredServer server)
        {
            if (server == null) return;
            lock (_lock)
            {
                server.Id = ServerStore.NextId(Servers);
                Servers.Add(server);
            }
            SaveServers();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
        }

        public void UpdateServer(StoredServer server)
        {
            if (server == null) return;
            bool found = false;
            lock (_lock)
            {
                for (int i = 0; i < Servers.Count; i++)
                {
                    if (Servers[i].Id == server.Id)
                    {
                        // Replacing an entry with itself still bumps
                        // the list version and breaks any enumeration
                        // in progress; only swap a different object.
                        if (!object.ReferenceEquals(Servers[i], server))
                            Servers[i] = server;
                        found = true;
                        break;
                    }
                }
            }
            if (!found) return;
            SaveServers();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
        }

        public void RemoveServer(int id)
        {
            lock (_lock)
            {
                Servers.RemoveAll(s => s.Id == id);
                if (SelectedServerId == id) SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            }
            SaveServers();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
            if (SelectedServerChanged != null) SelectedServerChanged(this, EventArgs.Empty);
        }

        public void SaveServers()
        {
            // Serialize a snapshot: the live list can change on a
            // background thread while the JSON writer enumerates it.
            try { ServerStore.Save(ServersSnapshot()); }
            catch (Exception ex) { OnLog("ERROR: could not save servers: " + ex.Message); }
        }

        public void SaveSettings()
        {
            try { SettingsStore.Save(Settings); }
            catch (Exception ex) { OnLog("ERROR: could not save settings: " + ex.Message); }
            if (SettingsChanged != null) SettingsChanged(this, EventArgs.Empty);
        }

        // Bounded diagnostic log: unbar.log rotates to unbar.log.1
        // at 2 MB (one backup kept), so debug logging can stay on
        // without growing forever. Every line carries a timestamp
        // and a level (INFO / WARN / ERROR, inferred from the
        // existing "ERROR:" / "WARN:" prefixes) in both the viewer
        // and the file. Callers must never pass credentials,
        // subscription URLs, server zone/pubkey/config, or traffic
        // destinations — only events, counts, hosts, and errors.
        private const long MaxLogBytes = 2L * 1024 * 1024;
        private readonly object _logLock = new object();
        private long _logBytes = -1;

        public void OnLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            string level = message.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)
                ? "ERROR"
                : message.StartsWith("WARN", StringComparison.OrdinalIgnoreCase)
                    ? "WARN" : "INFO";
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                          "] [" + level + "] " + message;
            if (LogLine != null) LogLine(this, line);
            if (Settings == null || !Settings.LogsEnabled) return;
            lock (_logLock)
            {
                try
                {
                    string path = AppDataPaths.LogFile;
                    if (_logBytes < 0)
                        _logBytes = System.IO.File.Exists(path)
                            ? new System.IO.FileInfo(path).Length : 0;
                    long add = System.Text.Encoding.UTF8.GetByteCount(line) +
                               Environment.NewLine.Length;
                    if (_logBytes + add > MaxLogBytes)
                    {
                        string backup = path + ".1";
                        if (System.IO.File.Exists(backup))
                            System.IO.File.Delete(backup);
                        if (System.IO.File.Exists(path))
                            System.IO.File.Move(path, backup);
                        _logBytes = 0;
                    }
                    System.IO.File.AppendAllText(path, line + Environment.NewLine);
                    _logBytes += add;
                }
                catch (Exception)
                {
                    // Logging must never break the app.
                }
            }
        }

        // After the Logs page clears the file, forget the byte
        // counter so rotation timing starts from the empty file.
        public void ResetLogCounter()
        {
            lock (_logLock) { _logBytes = 0; }
        }

        // Host only, for subscription logs: the URL path/query is a
        // bearer token and must never reach the log.
        internal static string SafeHost(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                   !string.IsNullOrEmpty(uri.Host)
                ? uri.Host : "(unknown host)";
        }

        // ---- Subscriptions (Android parity) ----
        //
        // Several subscriptions can exist side by side. Each owns its
        // servers by SubscriptionId: refreshing one replaces only its
        // servers, deleting one removes only its servers, and manual
        // servers are never touched. A fetched config whose zone+key
        // already exists outside this subscription (manual or another
        // subscription) is skipped, never converted — Android's
        // ServerValidation rule. URLs are never logged.

        public sealed class SubscriptionRefreshResult
        {
            public bool Success { get; set; }
            public int ServerCount { get; set; }
            public int Skipped { get; set; }
            public string Error { get; set; }
        }

        private readonly HashSet<int> _updatingSubscriptions = new HashSet<int>();

        public List<StoredSubscription> SubscriptionsSnapshot()
        {
            lock (_lock)
            {
                return Subscriptions == null
                    ? new List<StoredSubscription>()
                    : new List<StoredSubscription>(Subscriptions);
            }
        }

        public bool IsSubscriptionUpdating(int id)
        {
            lock (_lock) { return _updatingSubscriptions.Contains(id); }
        }

        public bool AnySubscriptionUpdating
        {
            get { lock (_lock) { return _updatingSubscriptions.Count > 0; } }
        }

        public void SaveSubscriptions()
        {
            try { SubscriptionStore.Save(SubscriptionsSnapshot()); }
            catch (Exception ex) { OnLog("ERROR: could not save subscriptions: " + ex.Message); }
        }

        private void RaiseSubscriptionsChanged()
        {
            if (SubscriptionsChanged != null) SubscriptionsChanged(this, EventArgs.Empty);
        }

        // Adds a subscription, or returns the existing one when the
        // same URL is already there (Android addOrUpdateSubscription).
        // Returns null for an invalid URL. Does not fetch; call
        // RefreshSubscriptionAsync next.
        public StoredSubscription AddOrGetSubscription(string rawUrl)
        {
            string url = (rawUrl ?? string.Empty).Trim();
            if (!SubscriptionClient.IsValidSubscriptionUrl(url)) return null;
            StoredSubscription result;
            lock (_lock)
            {
                foreach (var sub in Subscriptions)
                {
                    if (string.Equals(sub.Url, url, StringComparison.Ordinal))
                        return sub;
                }
                result = new StoredSubscription
                {
                    Id = SubscriptionStore.NextId(Subscriptions),
                    Url = url,
                    CreatedTicks = DateTime.UtcNow.Ticks
                };
                Subscriptions.Add(result);
            }
            SaveSubscriptions();
            RaiseSubscriptionsChanged();
            return result;
        }

        // Edits a subscription URL in place (same id, servers stay
        // linked until the refresh replaces them). False when the URL
        // is invalid or already owned by another subscription.
        public bool UpdateSubscriptionUrl(int id, string rawUrl)
        {
            string url = (rawUrl ?? string.Empty).Trim();
            if (!SubscriptionClient.IsValidSubscriptionUrl(url)) return false;
            lock (_lock)
            {
                StoredSubscription target = null;
                foreach (var sub in Subscriptions)
                {
                    if (sub.Id == id) target = sub;
                    else if (string.Equals(sub.Url, url, StringComparison.Ordinal))
                        return false;
                }
                if (target == null) return false;
                target.Url = url;
                foreach (var server in Servers)
                {
                    if (server.SubscriptionId == id)
                        server.SubscriptionUrl = url;
                }
            }
            SaveSubscriptions();
            SaveServers();
            RaiseSubscriptionsChanged();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
            return true;
        }

        // Deletes the subscription and only its servers. The caller
        // disconnects first when the connected server belongs to it.
        public void DeleteSubscription(int id)
        {
            lock (_lock)
            {
                Subscriptions.RemoveAll(s => s.Id == id);
                bool selectedRemoved = false;
                foreach (var server in Servers)
                {
                    if (server.SubscriptionId == id && server.Id == SelectedServerId)
                        selectedRemoved = true;
                }
                Servers.RemoveAll(s => s.SubscriptionId == id);
                if (selectedRemoved)
                    SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            }
            SaveSubscriptions();
            SaveServers();
            RaiseSubscriptionsChanged();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
            if (SelectedServerChanged != null) SelectedServerChanged(this, EventArgs.Empty);
            OnLog("Subscription deleted (its servers were removed with it).");
        }

        public async Task RefreshAllSubscriptionsAsync()
        {
            foreach (var sub in SubscriptionsSnapshot())
            {
                try { await RefreshSubscriptionAsync(sub.Id).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    OnLog("ERROR: subscription refresh failed: " + ex.Message);
                }
            }
        }

        // Fetches one subscription and replaces only its servers.
        // Matching servers keep their id and measured latency/health;
        // the selected server follows its zone+key match. When the
        // connected server disappears from the subscription, the
        // connection is dropped before the list changes.
        public async Task<SubscriptionRefreshResult> RefreshSubscriptionAsync(int id)
        {
            StoredSubscription sub = null;
            lock (_lock)
            {
                foreach (var s in Subscriptions) if (s.Id == id) sub = s;
                if (sub == null)
                    return new SubscriptionRefreshResult { Success = false, Error = "not found" };
                if (_updatingSubscriptions.Contains(id))
                    return new SubscriptionRefreshResult { Success = false, Error = "already updating" };
                _updatingSubscriptions.Add(id);
            }
            RaiseSubscriptionsChanged();
            OnLog("Subscription refresh started (host: " + SafeHost(sub.Url) + ").");
            try
            {
                // Connected: fetch through the tunnel first (the
                // subscription host may be unreachable directly —
                // refresh used to fail exactly while connected),
                // with direct fallback inside FetchAsync.
                bool connected = Connection != null && Connection.IsConnected;
                int proxyPort = connected ? Settings.HttpPort : 0;
                string proxyUser = connected && Settings.ProxyAuthEnabled ? Settings.ProxyUser : null;
                string proxyPass = connected && Settings.ProxyAuthEnabled ? Settings.ProxyPassword : null;
                SubscriptionClient.FetchResult fetched =
                    await SubscriptionClient.FetchAsync(sub.Url, proxyPort, proxyUser, proxyPass,
                        route => OnLog("Subscription fetch route: " + route +
                                       " (host: " + SafeHost(sub.Url) + ")."))
                        .ConfigureAwait(false);

                int skipped = fetched.Skipped;
                List<StoredServer> accepted = new List<StoredServer>();
                bool disconnectNeeded = false;
                lock (_lock)
                {
                    // The subscription may have been deleted mid-fetch.
                    bool stillExists = false;
                    foreach (var s in Subscriptions) if (s.Id == id) stillExists = true;
                    if (!stillExists)
                        return new SubscriptionRefreshResult { Success = false, Error = "deleted" };

                    var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var server in Servers)
                    {
                        if (server.SubscriptionId != id)
                            taken.Add(ServerValidation.IdentityKey(server.Zone, server.Pubkey));
                    }
                    var ownByKey = new Dictionary<string, StoredServer>(StringComparer.OrdinalIgnoreCase);
                    foreach (var server in Servers)
                    {
                        if (server.SubscriptionId == id)
                            ownByKey[ServerValidation.IdentityKey(server.Zone, server.Pubkey)] = server;
                    }

                    foreach (var cfg in fetched.Configs)
                    {
                        string key = ServerValidation.IdentityKey(cfg.Zone, cfg.Pubkey);
                        if (taken.Contains(key))
                        {
                            skipped++;
                            continue;
                        }
                        taken.Add(key);
                        StoredServer existing;
                        if (ownByKey.TryGetValue(key, out existing))
                        {
                            existing.Name = cfg.Name;
                            existing.Zone = cfg.Zone;
                            existing.Pubkey = cfg.Pubkey;
                            existing.ResolverMode = string.IsNullOrWhiteSpace(cfg.ResolverMode) ? "DISCOVERY" : cfg.ResolverMode;
                            existing.ResolversCsv = cfg.ResolversCsv ?? string.Empty;
                            existing.Country = string.IsNullOrWhiteSpace(cfg.Country) ? "IR" : cfg.Country;
                            existing.IsSubscription = true;
                            existing.SubscriptionUrl = sub.Url;
                            accepted.Add(existing);
                        }
                        else
                        {
                            accepted.Add(StoredServer.FromConfig(cfg, 0, true, sub.Url, id));
                        }
                    }

                    if (Connection != null && Connection.IsConnected
                        && Connection.CurrentServer != null
                        && Connection.CurrentServer.SubscriptionId == id)
                    {
                        bool survives = false;
                        foreach (var server in accepted)
                        {
                            if (server.Id == Connection.CurrentServer.Id) survives = true;
                        }
                        disconnectNeeded = !survives;
                    }
                }

                if (disconnectNeeded && Connection != null)
                {
                    await Connection.DisconnectAsync().ConfigureAwait(false);
                }

                int selectedBefore;
                lock (_lock)
                {
                    selectedBefore = SelectedServerId;
                    var kept = new List<StoredServer>();
                    foreach (var server in Servers)
                    {
                        if (server.SubscriptionId != id) kept.Add(server);
                    }
                    // New ids must clear the kept servers AND the
                    // surviving own servers (kept excludes the latter).
                    int nextId = ServerStore.NextId(kept);
                    foreach (var server in accepted)
                    {
                        if (server.Id >= nextId) nextId = server.Id + 1;
                    }
                    foreach (var server in accepted)
                    {
                        if (server.Id == 0) server.Id = nextId++;
                        kept.Add(server);
                    }
                    Servers = kept;
                    bool selectedAlive = false;
                    foreach (var server in Servers)
                    {
                        if (server.Id == selectedBefore) selectedAlive = true;
                    }
                    if (!selectedAlive)
                        SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
                    sub.LastUpdatedTicks = DateTime.UtcNow.Ticks;
                    sub.ServerCount = accepted.Count;
                }
                SaveServers();
                SaveSubscriptions();
                OnLog("Subscription refresh succeeded (host: " + SafeHost(sub.Url) + "): " + accepted.Count + " servers, " + skipped + " skipped.");
                if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
                if (SelectedServerChanged != null) SelectedServerChanged(this, EventArgs.Empty);
                return new SubscriptionRefreshResult
                {
                    Success = true,
                    ServerCount = accepted.Count,
                    Skipped = skipped
                };
            }
            catch (Exception ex)
            {
                OnLog("ERROR: subscription refresh failed (host: " + SafeHost(sub.Url) + "): " + ex.Message);
                return new SubscriptionRefreshResult { Success = false, Error = ex.Message };
            }
            finally
            {
                lock (_lock) { _updatingSubscriptions.Remove(id); }
                RaiseSubscriptionsChanged();
            }
        }

        // Server Test / Fastest measurement, Android parity: the core
        // starts a fresh probe tunnel with the server's config, dials
        // through it (health) and measures generate_204 latency. The
        // old UI probe resolved the zone and connected to zone:443 —
        // the zone has no A records and no TCP listener, so every
        // working server showed unreachable. Health is reachability
        // through the tunnel, never a latency threshold (tunnel RTT
        // is ~700ms, so the old <190ms rule marked everything bad).
        public async Task TestLatencyAsync(StoredServer server)
        {
            if (server == null) return;
            int id = server.Id;
            string zone = server.Zone;
            string pubkey = server.Pubkey;
            long ms;
            try
            {
                ms = await Connection.TestServerAsync(server, Settings).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A failed probe is routine (core restart, network
                // drop): keep the previous latency/health and never
                // let it escape as an unobserved task exception.
                OnLog("Server latency test failed: " + ex.Message);
                return;
            }

            bool applied = false;
            lock (_lock)
            {
                foreach (var current in Servers)
                {
                    if (current.Id != id) continue;
                    // The entry may have been edited or replaced by a
                    // subscription refresh while the probe ran; only
                    // record the result against the same config, and
                    // never resurrect a removed server.
                    if (!string.Equals(current.Zone, zone, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(current.Pubkey, pubkey, StringComparison.Ordinal))
                        break;
                    current.LatencyMs = ms;
                    current.Health = ms < 0 ? "bad" : "ok";
                    current.LastTestedTicks = DateTime.UtcNow.Ticks;
                    applied = true;
                    break;
                }
            }
            if (!applied) return;
            OnLog(ms < 0
                ? "Server test: unreachable through the tunnel."
                : "Server test: reachable, latency " + ms + " ms.");
            // Keep the caller's object in step for its status line
            // when it is not the live entry.
            server.LatencyMs = ms;
            server.Health = ms < 0 ? "bad" : "ok";
            server.LastTestedTicks = DateTime.UtcNow.Ticks;
            SaveServers();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
        }

        // Sequential, like Android auto-select: each test runs its
        // own probe tunnel in the core, so parallel tests would
        // contend for the same resolvers and skew every result.
        // Enumerates a snapshot: each result is written back to the
        // live list, and a subscription refresh may replace entries
        // mid-run; neither may break the enumeration.
        public async Task TestAllLatenciesAsync()
        {
            System.Collections.Generic.List<StoredServer> snapshot = ServersSnapshot();
            OnLog("Server test-all started: " + snapshot.Count + " server(s).");
            foreach (var s in snapshot)
            {
                try { await TestLatencyAsync(s).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    // TestLatencyAsync already observes probe errors;
                    // this guard keeps even an unexpected failure in
                    // one entry from aborting the rest or escaping.
                    OnLog("Server latency test failed: " + ex.Message);
                }
            }
            int reachable = 0;
            foreach (var s in ServersSnapshot())
                if (s.LatencyMs >= 0 &&
                    !string.Equals(s.Health, "bad", StringComparison.OrdinalIgnoreCase))
                    reachable++;
            OnLog("Server test-all finished: " + reachable + " reachable.");
        }

        public StoredServer PickFastest()
        {
            List<StoredServer> servers = ServersSnapshot();
            StoredServer best = null;
            foreach (var s in servers)
            {
                if (s.LatencyMs < 0 || string.Equals(s.Health, "bad", StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || s.LatencyMs < best.LatencyMs) best = s;
            }
            if (best == null)
            {
                foreach (var s in servers)
                {
                    if (s.LatencyMs < 0) continue;
                    if (best == null || s.LatencyMs < best.LatencyMs) best = s;
                }
            }
            return best;
        }
    }
}
