using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // The single source of truth for the UI: the server list, the
    // settings, the selected server, and the connection service. Pages
    // read from here and subscribe to its events; they never keep their
    // own copy of the servers or settings. Persistence is wired here:
    // servers.json + settings.json under %APPDATA%\Unbar (see Stores).
    public sealed partial class AppState
    {
        private static readonly AppState _instance = new AppState();
        public static AppState Current { get { return _instance; } }

        private readonly object _lock = new object();
        private System.Windows.Threading.Dispatcher _dispatcher;

        // Fastest / Auto-switch orchestration state. Generations are
        // the cancellation tokens: turning a toggle off (or a manual
        // disconnect / mode switch / new manual connect) bumps the
        // generation, and every pending automatic step re-checks it
        // before acting, so an off toggle can never change the
        // user's selection or move the session.
        private int _fastestGeneration;
        private int _autoSwitchGeneration;
        private int _manualConnecting;
        private int _manualConnectGeneration;
        private int _failoverBusy;
        private long _lastNetworkChangedTicks;
        // One Fastest measurement round at a time: a connect that
        // arrives while the switch-on round runs waits, then runs
        // its own fresh round (Fastest tests on every connect).
        private readonly SemaphoreSlim _fastestGate = new SemaphoreSlim(1, 1);
        // One test-all round at a time, manual or Fastest: parallel
        // probe tunnels would contend for the same resolvers.
        private readonly SemaphoreSlim _testAllGate = new SemaphoreSlim(1, 1);

        public List<StoredServer> Servers { get; private set; }
        public List<StoredSubscription> Subscriptions { get; private set; }
        public AppSettings Settings { get; private set; }
        public int SelectedServerId { get; private set; }
        public ConnectionService Connection { get; private set; }
        // The manual resolver scan, shared by Home and Settings.
        public ScanTracker Scans { get; private set; }
        // Saves the connected session's verified resolvers into the
        // pool pinned at connect (Android syncVerifiedResolvers).
        public SessionPoolSaver PoolSaver { get; private set; }
        // Records every session to history.json from app start (see
        // HistoryRecorder); the History page only renders the list.
        public HistoryRecorder History { get; private set; }
        public UsageRecorder Usage { get; private set; }

        // All events are raised on the UI thread (marshalled in
        // the raisers below) and a throwing subscriber is isolated
        // so it cannot poison a background refresh/test/connect.
        public event EventHandler ServersChanged;
        public event EventHandler SubscriptionsChanged;
        public event EventHandler SettingsChanged;
        public event EventHandler SelectedServerChanged;

        private void RaiseServersChanged() { UiDispatcher.Raise(_dispatcher, this, ServersChanged); }
        private void RaiseSettingsChanged() { UiDispatcher.Raise(_dispatcher, this, SettingsChanged); }
        private void RaiseSelectedServerChanged() { UiDispatcher.Raise(_dispatcher, this, SelectedServerChanged); }
        // App log lines (also written to unbar.log when logging is on),
        // delivered in batches on the UI thread at Background priority
        // at most every LogFlushMs (see OnLog).
        public event EventHandler<IList<string>> LogLines;

        private AppState() { }

        // Call once from App startup (on the UI thread) before any page
        // is shown. Loads servers + settings, generates a random proxy
        // password on first run (decision 13), and starts the core lazily
        // (the core is only spawned when the user first connects).
        public void Initialize(System.Windows.Threading.Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            Servers = ServerStore.Load();
            Subscriptions = SubscriptionStore.Load();
            Settings = SettingsStore.Load();
            if (SettingsStore.LastLoadMigrated) SaveSettings();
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
            // Settings files predating the diagnostic-log toggle
            // load logsEnabled as null; the documented default is
            // ON, so make it explicit (a plain bool used to load
            // false and unbar.log was never created).
            if (Settings.LogsEnabled == null)
            {
                Settings.LogsEnabled = true;
                modeChanged = true;
            }
            if (modeChanged) SaveSettings();
            SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            foreach (var server in Servers)
                if (server.Id == Settings.SelectedServerId)
                    SelectedServerId = server.Id;
            Connection = new ConnectionService(dispatcher);
            Connection.LogLine += (sender, line) => OnLog(line);
            Scans = new ScanTracker(this, dispatcher);
            PoolSaver = new SessionPoolSaver(this);
            // Pages listen via Connection events; here only the session
            // pool saver: pin at connect, flush at disconnect.
            Connection.ConnectionChanged += (sender, connected) =>
            {
                if (connected) PoolSaver.Begin(Connection.SessionPoolKey, Connection.SessionProbeResolvers);
                else PoolSaver.End();
                if (connected) RetryPendingSubscriptions();
            };
            Connection.StatusUpdated += (sender, status) => PoolSaver.OnStatus(status);
            // Auto-switch: judge every status poll against the
            // core's shared failover policy (see EvaluateFailoverAsync).
            Connection.StatusUpdated += OnStatusForFailover;
            // Psiphon: keep the last reported usable-country list
            // and fall back to Auto when the chosen country dies.
            Connection.StatusUpdated += OnStatusForPsiphon;
            // A network change/return settles the policy for 30 s:
            // silence across a Wi-Fi drop is not the server's fault.
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            // History recording starts here, at app start — not when
            // the History page is first opened (see HistoryRecorder).
            History = new HistoryRecorder(Connection);
            // Usage (session / today / month) counts every DNS byte,
            // like Android; recorded from app start too.
            Usage = new UsageRecorder(Connection);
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
            // Persist the choice: restarting used to silently
            // fall back to the first server.
            if (Settings != null && Settings.SelectedServerId != id)
            {
                Settings.SelectedServerId = id;
                SaveSettings();
            }
            RaiseSelectedServerChanged();
        }

        // The user's own pick wins: it cancels a
        // running Fastest round, so the round never overrides it.
        public void SelectServerManually(int id)
        {
            if (Settings != null && Settings.Fastest) CancelFastestSelection();
            SelectServer(id);
        }

        public bool AddServer(StoredServer server)
        {
            if (server == null) return false;
            lock (_lock)
            {
                server.Id = ServerStore.NextId(Servers);
                Servers.Add(server);
            }
            bool ok = SaveServers();
            RaiseServersChanged();
            return ok;
        }

        public bool UpdateServer(StoredServer server)
        {
            if (server == null) return false;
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
            if (!found) return false;
            bool ok = SaveServers();
            RaiseServersChanged();
            return ok;
        }

        public bool RemoveServer(int id)
        {
            // Deleting a server cancels a running
            // Fastest round (its results include the deleted server).
            CancelFastestSelection();
            lock (_lock)
            {
                Servers.RemoveAll(s => s.Id == id);
                if (SelectedServerId == id) SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            }
            bool ok = SaveServers();
            RaiseServersChanged();
            RaiseSelectedServerChanged();
            return ok;
        }

        // Last persistence failure (null when the last save
        // succeeded). Save methods return the result so callers
        // never toast "saved" for a write that failed.
        public string LastSaveError { get; private set; }

        public bool SaveServers()
        {
            // Serialize a snapshot: the live list can change on a
            // background thread while the JSON writer enumerates it.
            try { ServerStore.Save(ServersSnapshot()); LastSaveError = null; return true; }
            catch (Exception ex) { LastSaveError = ex.Message; OnLog("ERROR: could not save servers: " + ex.Message); return false; }
        }

        // Writes settings.json without SettingsChanged: for background
        // writes (the session pool saver every 30 s at most) that must
        // not repaint the Settings page and reset an edit in progress.
        // Settings are saved on the UI thread only. The UI
        // thread mutates Settings' dictionaries (SavedPools, LastScans,
        // PoolMeta...) without a lock, so a save from a thread-pool
        // thread (Fastest's pick after ConfigureAwait(false)) could
        // enumerate one while it changes ("Collection was modified")
        // and lose the save. A call from another thread is queued to
        // the UI thread (and reports true: the save is on its way).
        private bool MarshalSaveToUi(Action save)
        {
            System.Windows.Threading.Dispatcher d = _dispatcher;
            if (d == null || d.CheckAccess() || d.HasShutdownStarted) return false;
            try
            {
                d.BeginInvoke(save);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public bool SaveSettingsQuiet()
        {
            if (MarshalSaveToUi(() => SaveSettingsQuiet())) return true;
            try { SettingsStore.Save(Settings); LastSaveError = null; return true; }
            catch (Exception ex) { LastSaveError = ex.Message; OnLog("ERROR: could not save settings: " + ex.Message); return false; }
        }

        public bool SaveSettings()
        {
            if (MarshalSaveToUi(() => SaveSettings())) return true;
            bool ok;
            try { SettingsStore.Save(Settings); LastSaveError = null; ok = true; }
            catch (Exception ex) { LastSaveError = ex.Message; OnLog("ERROR: could not save settings: " + ex.Message); ok = false; }
            RaiseSettingsChanged();
            return ok;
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

        // Last failure to write unbar.log (null when the last write
        // succeeded). Surfaced on the Logs page and in the export
        // header: a silently missing log file left support with
        // nothing to ask for and the user with no explanation.
        public string LastLogWriteError { get; private set; }

        // One log entry carries at most 4096
        // characters.
        public const int MaxLogEntryChars = 4096;

        // The log pipeline never runs on the caller's
        // thread beyond formatting and queueing. Before, every line
        // (including each core stderr line) was posted to the UI
        // thread one by one at Normal priority — above input and
        // rendering — and there written to unbar.log (open/append/
        // close per line) and appended to the Logs view, which
        // rebuilt its whole 1000-line TextBox per line. With the
        // core's diagnostic trace (~13 lines/s) and the Logs page
        // open, the UI thread fell behind (log stamps 10-14 s late)
        // and never got to input or rendering: the window froze.
        //
        // Now: OnLog (any thread) stamps the line and queues it; a
        // timer drains the queue every LogFlushMs on the thread
        // pool, appends the batch to unbar.log in one write, and
        // hands it to the UI with at most one dispatcher item in
        // flight, at Background priority (below input and render).
        private const int LogFlushMs = 250;
        // Lines waiting for the flusher; beyond this the oldest are
        // dropped (and counted) instead of growing without bound.
        private const int MaxQueuedLogLines = 5000;
        private readonly object _logQueueLock = new object();
        private readonly Queue<string> _logQueue = new Queue<string>();
        private int _logDropped;
        private bool _logFlushScheduled;
        private Timer _logFlushTimer;
        private readonly object _logFlushGate = new object();
        // Lines handed to the UI but not raised yet (at most the
        // last MaxUiPendingLines: the view keeps 1000).
        private const int MaxUiPendingLines = 1000;
        private readonly object _uiLogLock = new object();
        private readonly List<string> _uiLogPending = new List<string>();
        private bool _uiLogPosted;

        public void OnLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (message.Length > MaxLogEntryChars) message = message.Substring(0, MaxLogEntryChars);
            string line = FormatLogLine(message, DateTime.Now);
            lock (_logQueueLock)
            {
                if (_logQueue.Count >= MaxQueuedLogLines)
                {
                    _logQueue.Dequeue();
                    _logDropped++;
                }
                _logQueue.Enqueue(line);
                if (_logFlushScheduled) return;
                _logFlushScheduled = true;
                try
                {
                    if (_logFlushTimer == null)
                        _logFlushTimer = new Timer(_ => FlushLogQueue(deliverToUi: true), null, Timeout.Infinite, Timeout.Infinite);
                    _logFlushTimer.Change(LogFlushMs, Timeout.Infinite);
                }
                catch (Exception)
                {
                    _logFlushScheduled = false;
                }
            }
        }

        internal static string FormatLogLine(string message, DateTime at)
        {
            string level = message.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)
                ? "ERROR"
                : message.StartsWith("WARN", StringComparison.OrdinalIgnoreCase)
                    ? "WARN" : "INFO";
            return "[" + at.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) +
                   "] [" + level + "] " + message;
        }

        // Writes what is queued now, without the UI (app exit).
        public void FlushLog()
        {
            FlushLogQueue(deliverToUi: false);
        }

        private void FlushLogQueue(bool deliverToUi)
        {
            // One flush at a time, so batches reach the file and the
            // UI in the order they were queued.
            lock (_logFlushGate)
            {
                List<string> batch;
                lock (_logQueueLock)
                {
                    _logFlushScheduled = false;
                    if (_logQueue.Count == 0 && _logDropped == 0) return;
                    batch = new List<string>(_logQueue.Count + 1);
                    if (_logDropped > 0)
                        batch.Add(FormatLogLine("WARN: " + _logDropped.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                            " log lines dropped (the log fell behind).", DateTime.Now));
                    batch.AddRange(_logQueue);
                    _logQueue.Clear();
                    _logDropped = 0;
                }
                try { WriteLogFile(batch); } catch (Exception) { }
                if (deliverToUi) DeliverLogToUi(batch);
            }
        }

        private void WriteLogFile(List<string> batch)
        {
            if (Settings == null || !Settings.LogsEnabledEffective) return;
            lock (_logLock)
            {
                try
                {
                    string path = AppDataPaths.LogFile;
                    if (_logBytes < 0)
                        _logBytes = System.IO.File.Exists(path)
                            ? new System.IO.FileInfo(path).Length : 0;
                    var chunk = new System.Text.StringBuilder();
                    long chunkBytes = 0;
                    foreach (string line in batch)
                    {
                        long add = System.Text.Encoding.UTF8.GetByteCount(line) +
                                   Environment.NewLine.Length;
                        if (_logBytes + chunkBytes + add > MaxLogBytes)
                        {
                            // Write what precedes the rotation point
                            // into the old file, then rotate.
                            if (chunk.Length > 0)
                            {
                                System.IO.File.AppendAllText(path, chunk.ToString());
                                chunk.Clear();
                            }
                            string backup = path + ".1";
                            if (System.IO.File.Exists(backup))
                                System.IO.File.Delete(backup);
                            if (System.IO.File.Exists(path))
                                System.IO.File.Move(path, backup);
                            _logBytes = 0;
                            chunkBytes = 0;
                        }
                        chunk.Append(line).Append(Environment.NewLine);
                        chunkBytes += add;
                    }
                    if (chunk.Length > 0) System.IO.File.AppendAllText(path, chunk.ToString());
                    _logBytes += chunkBytes;
                    LastLogWriteError = null;
                }
                catch (Exception ex)
                {
                    // Logging must never break the app, but the
                    // failure is recorded for the Logs page/export
                    // instead of vanishing. The byte counter is
                    // re-read from the file next time.
                    _logBytes = -1;
                    LastLogWriteError = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        private void DeliverLogToUi(List<string> batch)
        {
            if (LogLines == null) return;
            System.Windows.Threading.Dispatcher d = _dispatcher;
            lock (_uiLogLock)
            {
                _uiLogPending.AddRange(batch);
                int over = _uiLogPending.Count - MaxUiPendingLines;
                if (over > 0) _uiLogPending.RemoveRange(0, over);
                if (_uiLogPosted) return;
                _uiLogPosted = true;
            }
            if (d == null)
            {
                RaiseLogLines();
                return;
            }
            try
            {
                if (d.HasShutdownStarted) return;
                d.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(RaiseLogLines));
            }
            catch (Exception)
            {
                lock (_uiLogLock) { _uiLogPosted = false; }
            }
        }

        private void RaiseLogLines()
        {
            string[] lines;
            lock (_uiLogLock)
            {
                lines = _uiLogPending.ToArray();
                _uiLogPending.Clear();
                _uiLogPosted = false;
            }
            EventHandler<IList<string>> handler = LogLines;
            if (handler == null || lines.Length == 0) return;
            try { handler(this, lines); } catch (Exception) { }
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

        // ---- Psiphon (1.1.0) ----

        private string _psiphonDeadCandidate = string.Empty;
        private DateTime _psiphonDeadSinceUtc = DateTime.MinValue;

        // One entry for every Psiphon control (Settings + Home):
        // persist first, then apply live when connected (the next
        // connect carries the same values while disconnected).
        public void SetPsiphon(bool? enabled, string region, bool? showOnHome)
        {
            if (enabled.HasValue) Settings.PsiphonEnabled = enabled.Value;
            if (region != null)
            {
                string r = region.Trim().ToUpperInvariant();
                Settings.PsiphonRegion = r.Length == 2 ? r : string.Empty;
            }
            if (showOnHome.HasValue) Settings.PsiphonShowOnHome = showOnHome.Value;
            SaveSettings();
            if (Connection != null)
                _ = Connection.ApplyLiveSettingsAsync(Settings);
        }

        private void OnStatusForPsiphon(object sender,
            ControlApiClient.StatusInfo status)
        {
            if (status == null || Settings == null) return;
            if (status.PsiphonRegionsReported)
            {
                var clean = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                if (status.PsiphonRegions != null)
                    foreach (string raw in status.PsiphonRegions)
                    {
                        string r = (raw ?? string.Empty).Trim().ToUpperInvariant();
                        if (r.Length == 2 && char.IsLetter(r[0]) &&
                            char.IsLetter(r[1]) && seen.Add(r))
                            clean.Add(r);
                    }
                clean.Sort(StringComparer.Ordinal);
                List<string> known = Settings.PsiphonKnownRegions ??
                    new List<string>();
                bool same = known.Count == clean.Count;
                if (same)
                    for (int i = 0; i < clean.Count; i++)
                        if (known[i] != clean[i]) { same = false; break; }
                if (!same)
                {
                    Settings.PsiphonKnownRegions = clean;
                    SaveSettingsQuiet();
                }
            }
            // Dead selected region (Android): a reported usable
            // list without the chosen country, sustained 20 s
            // while enabled and not connected, falls back to Auto
            // (saved + applied live). Never while off, never on an
            // unreported list, and only if the choice is unchanged.
            string chosen = Settings.PsiphonRegionEffective;
            bool missing = Settings.PsiphonEnabled && chosen.Length > 0 &&
                status.Connected && !status.PsiphonConnected &&
                status.PsiphonRegionsReported &&
                (status.PsiphonRegions == null ||
                 !status.PsiphonRegions.Contains(chosen));
            if (!missing)
            {
                _psiphonDeadCandidate = string.Empty;
                return;
            }
            if (_psiphonDeadCandidate != chosen)
            {
                _psiphonDeadCandidate = chosen;
                _psiphonDeadSinceUtc = DateTime.UtcNow;
                return;
            }
            if ((DateTime.UtcNow - _psiphonDeadSinceUtc).TotalMilliseconds >= 20000 &&
                Settings.PsiphonRegionEffective == chosen && Settings.PsiphonEnabled)
            {
                _psiphonDeadCandidate = string.Empty;
                OnLog("Psiphon region " + chosen +
                    " has no usable server; back to Auto.");
                SetPsiphon(null, string.Empty, null);
            }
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
        // Subscriptions whose refresh failed while disconnected
        // (the host is often unreachable directly from Iran, so
        // the launch refresh timed out on every start in field
        // logs). Retried once through the tunnel on connect.
        private readonly HashSet<int> _pendingSubscriptions = new HashSet<int>();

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

        public bool SaveSubscriptions()
        {
            try { SubscriptionStore.Save(SubscriptionsSnapshot()); LastSaveError = null; return true; }
            catch (Exception ex) { LastSaveError = ex.Message; OnLog("ERROR: could not save subscriptions: " + ex.Message); return false; }
        }

        private void RaiseSubscriptionsChanged()
        {
            UiDispatcher.Raise(_dispatcher, this, SubscriptionsChanged);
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
            RaiseServersChanged();
            return true;
        }

        // Deletes the subscription and only its servers. The caller
        // disconnects first when the connected server belongs to it.
        public void DeleteSubscription(int id)
        {
            lock (_lock)
            {
                Subscriptions.RemoveAll(s => s.Id == id);
                _pendingSubscriptions.Remove(id);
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
            RaiseServersChanged();
            RaiseSelectedServerChanged();
            OnLog("Subscription deleted (its servers were removed with it).");
        }

        private void RetryPendingSubscriptions()
        {
            List<int> pending;
            lock (_lock)
            {
                if (_pendingSubscriptions.Count == 0) return;
                pending = new List<int>(_pendingSubscriptions);
                _pendingSubscriptions.Clear();
            }
            OnLog("Retrying " + pending.Count +
                  " subscription refresh(es) through the tunnel.");
            _ = Task.Run(async () =>
            {
                foreach (int id in pending)
                {
                    try { await RefreshSubscriptionAsync(id).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        OnLog("ERROR: subscription retry failed: " + ex.Message);
                    }
                }
            });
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

        // Connected: the core fetches through the tunnel itself.
        // That is the only route that works in VPN mode with
        // Share LAN off (no user HTTP proxy runs, direct fetch is
        // kill-switch blocked) and it keeps the subscription host
        // off the local network. Proxy mode keeps the old
        // proxy-then-direct fallback if the core fetch fails.
        private async Task<SubscriptionClient.FetchResult> FetchSubscriptionBodyAsync(
            string url, bool connected, int proxyPort,
            string proxyUser, string proxyPass)
        {
            if (connected)
            {
                try
                {
                    string body = await Connection.FetchThroughTunnelAsync(url)
                        .ConfigureAwait(false);
                    OnLog("Subscription fetch route: tunnel (host: " +
                          SafeHost(url) + ").");
                    return SubscriptionClient.ParseBody(body);
                }
                catch (Exception ex)
                {
                    if (Connection.ActiveMode == ConnectionMode.Vpn) throw;
                    OnLog("Subscription tunnel fetch failed (" + ex.Message +
                          "); falling back to proxy/direct.");
                }
            }
            return await SubscriptionClient.FetchAsync(url, proxyPort, proxyUser, proxyPass,
                    route => OnLog("Subscription fetch route: " + route +
                                   " (host: " + SafeHost(url) + ")."))
                .ConfigureAwait(false);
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
                // A link edited while its refresh runs
                // is fetched again: the old link's servers never land
                // under the new link.
                string fetchUrl;
                lock (_lock) { fetchUrl = sub.Url; }
                SubscriptionClient.FetchResult fetched;
                int fetches = 0;
                while (true)
                {
                    string url = fetchUrl;
                    fetched = await FetchSubscriptionBodyAsync(url, connected,
                            proxyPort, proxyUser, proxyPass)
                        .ConfigureAwait(false);
                    string current;
                    lock (_lock) { current = sub.Url; }
                    if (string.Equals(current, fetchUrl, StringComparison.Ordinal) || ++fetches >= 3) break;
                    OnLog("Subscription link changed during the refresh; fetching the new link.");
                    fetchUrl = current;
                }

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
                    // Checked under the lock that merges: a link edited
                    // after the last fetch (or still changing after
                    // three) never gets the old link's servers.
                    if (!string.Equals(sub.Url, fetchUrl, StringComparison.Ordinal))
                    {
                        OnLog("Subscription link changed during the refresh; nothing was stored.");
                        return new SubscriptionRefreshResult { Success = false, Error = Strings.Get("sub_link_changed") };
                    }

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
                            existing.SubscriptionUrl = fetchUrl;
                            accepted.Add(existing);
                        }
                        else
                        {
                            accepted.Add(StoredServer.FromConfig(cfg, 0, true, fetchUrl, id));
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
                    // The session server is going away: cancel any
                    // pending Auto-switch move first, so the chain
                    // cannot reconnect under the refresh.
                    CancelAutoSwitch();
                    await Connection.DisconnectAsync().ConfigureAwait(false);
                }

                int selectedBefore;
                lock (_lock)
                {
                    // Again after the disconnect await: the merge below
                    // must belong to the link that was fetched.
                    bool gone = true;
                    foreach (var s in Subscriptions) if (s.Id == id) gone = false;
                    if (gone)
                        return new SubscriptionRefreshResult { Success = false, Error = "deleted" };
                    if (!string.Equals(sub.Url, fetchUrl, StringComparison.Ordinal))
                    {
                        OnLog("Subscription link changed during the refresh; nothing was stored.");
                        return new SubscriptionRefreshResult { Success = false, Error = Strings.Get("sub_link_changed") };
                    }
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
                RaiseServersChanged();
                RaiseSelectedServerChanged();
                return new SubscriptionRefreshResult
                {
                    Success = true,
                    ServerCount = accepted.Count,
                    Skipped = skipped
                };
            }
            catch (Exception ex)
            {
                if (Connection == null || !Connection.IsConnected)
                {
                    lock (_lock) { _pendingSubscriptions.Add(id); }
                    OnLog("Subscription refresh will retry through the tunnel after connecting.");
                }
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
            RaiseServersChanged();
        }

        // Sequential, like Android auto-select: each test runs its
        // own probe tunnel in the core, so parallel tests would
        // contend for the same resolvers and skew every result.
        // Enumerates a snapshot: each result is written back to the
        // live list, and a subscription refresh may replace entries
        // mid-run; neither may break the enumeration.
        // shouldContinue is checked before every server: Fastest
        // passes its live toggle + generation, so turning Fastest
        // off mid-round stops the round and cancels the pick (the
        // probe already running finishes, but its result selects
        // nothing). Returns false when cancelled. A manual
        // Test-all passes null and always runs to the end; manual
        // tests never select a server either way.
        public async Task<bool> TestAllLatenciesAsync(Func<bool> shouldContinue = null)
        {
            await _testAllGate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await TestAllLatenciesCoreAsync(shouldContinue)
                    .ConfigureAwait(false);
            }
            finally
            {
                _testAllGate.Release();
            }
        }

        private async Task<bool> TestAllLatenciesCoreAsync(Func<bool> shouldContinue)
        {
            System.Collections.Generic.List<StoredServer> snapshot = ServersSnapshot();
            OnLog("Server test-all started: " + snapshot.Count + " server(s).");
            foreach (var s in snapshot)
            {
                if (shouldContinue != null && !shouldContinue())
                {
                    OnLog("Server test-all cancelled.");
                    return false;
                }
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
            return true;
        }

// ---- Fastest / Auto-switch / manual connect ----
        //
        // Android parity:
        // - Fastest (off by default) tests every server on every
        // manual connect and connects to the fastest reachable
        // one; turning it on also picks once, right away.
        // Turning it off mid-round cancels the pick: the user's
        // selection is left exactly as it was.
        // - Auto-switch (off for a fresh install since the 1.0.8
        // parity work, like Android; saved settings keep their
        // value) feeds each status poll to
        // the core's FailoverPolicy: about 45 s without a signed
        // answer reconnects or moves the session to another
        // healthy server. It changes the session server only,
        // never the user's selected server, and turning it off
        // cancels any pending move.
        // Internal reconnects (mode switch, failover itself) never
        // trigger Fastest: only a manual connect does.

        public void CancelFastestSelection()
        {
            Interlocked.Increment(ref _fastestGeneration);
        }

        public void CancelAutoSwitch()
        {
            Interlocked.Increment(ref _autoSwitchGeneration);
        }

        // Turning Auto-switch on arms it for the live session: any
        // pending move is dropped and the next poll judges afresh.
        public void ArmAutoSwitch()
        {
            Interlocked.Increment(ref _autoSwitchGeneration);
        }

        private StoredServer FindServer(int id)
        {
            foreach (var s in ServersSnapshot())
                if (s.Id == id) return s;
            return null;
        }

        // One Fastest round: test every server (sequentially, like
        // Android), then select the fastest reachable one. Returns
        // the selected server, or null when Fastest is off, the
        // round was cancelled by turning it off, or no server was
        // reachable — in every null case the selection is unchanged
        // and the caller falls back to the user's own server.
        public async Task<StoredServer> MeasureAndPickFastestAsync()
        {
            if (Settings == null || !Settings.Fastest) return null;
            // Captured before waiting on the gate: a manual pick (or an
            // off toggle) made while an earlier round still holds the
            // gate cancels this round too, instead of being folded into
            // the generation it then reads.
            int generation = Volatile.Read(ref _fastestGeneration);
            await _fastestGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Settings.Fastest) return null;
                Func<bool> stillWanted = () => Settings.Fastest &&
                    Volatile.Read(ref _fastestGeneration) == generation;
                if (ServersSnapshot().Count > 0)
                {
                    bool completed = await TestAllLatenciesAsync(stillWanted)
                        .ConfigureAwait(false);
                    if (!completed || !stillWanted())
                    {
                        OnLog("Fastest cancelled: selection unchanged.");
                        return null;
                    }
                }
                if (!stillWanted()) return null;
                StoredServer best = null;
                foreach (var s in ServersSnapshot())
                {
                    if (s.LatencyMs < 0 ||
                        string.Equals(s.Health, "bad", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (best == null || s.LatencyMs < best.LatencyMs) best = s;
                }
                if (best == null)
                {
                    OnLog("Fastest: no reachable server; selection unchanged.");
                    return null;
                }
                // Last check before the pick itself: an off toggle
                // landing here still cancels.
                if (!stillWanted()) return null;
                SelectServer(best.Id);
                StoredServer picked = FindServer(best.Id);
                if (picked == null) return null;
                OnLog("Fastest picked the fastest reachable server (" +
                    picked.LatencyMs + " ms).");
                return picked;
            }
            finally
            {
                _fastestGate.Release();
            }
        }

        // The one manual-connect entry point (Home, tray, kill-switch
        // hold retry). Fastest runs here and only here; the
        // failover policy resets on the user's (or Fastest's)
        // server, so a manual choice always wins.
        public async Task<bool> ConnectAsync()
        {
            if (Connection == null || Connection.IsConnected || Connection.IsBusy)
                return false;
            if (Interlocked.CompareExchange(ref _manualConnecting, 1, 0) != 0)
                return false;
            int manualGeneration = Volatile.Read(ref _manualConnectGeneration);
            try
            {
                StoredServer server = SelectedServer;
                if (server == null) return false;
                CancelAutoSwitch();
                if (Settings.Fastest && ServersSnapshot().Count > 1)
                {
                    StoredServer best = await MeasureAndPickFastestAsync()
                        .ConfigureAwait(false);
                    // Cancelled/off/unreachable: connect to the
                    // user's current selection, unchanged.
                    // Disconnect during the Fastest round cancels
                    // the whole manual connect (it must not fall
                    // back to connecting the current selection).
                    if (Volatile.Read(ref _manualConnectGeneration) != manualGeneration)
                        return false;
                    server = best ?? SelectedServer;
                    if (server == null) return false;
                }
                await FailoverCallAsync("reset", server.Id).ConfigureAwait(false);
                if (Volatile.Read(ref _manualConnectGeneration) != manualGeneration)
                    return false;
                int generation = Volatile.Read(ref _autoSwitchGeneration);
                bool ok = await Connection.ConnectAsync(server, Settings)
                    .ConfigureAwait(false);
                if (ok)
                {
                    await FailoverCallAsync("connected", server.Id)
                        .ConfigureAwait(false);
                    return true;
                }
                // With Auto switch on, a connect that
                // fails moves on to the server the policy picks, each
                // tried once per chain, until one connects, none is
                // left, or Auto switch is turned off / the user acts.
                StoredServer failed = server;
                while (Settings.AutoSwitch && ServersSnapshot().Count > 1 &&
                    Volatile.Read(ref _manualConnectGeneration) == manualGeneration &&
                    Volatile.Read(ref _autoSwitchGeneration) == generation &&
                    !Connection.IsConnected && !Connection.IsBusy)
                {
                    ControlApiClient.FailoverResult failResult =
                        await Connection.FailoverAsync(new ControlApiClient.FailoverRequest
                        {
                            Action = "connectFailed",
                            ServerId = failed.Id,
                            Candidates = FailoverCandidates(),
                        }).ConfigureAwait(false);
                    StoredServer next = failResult == null || failResult.NextId <= 0
                        ? null : FindServer((int)failResult.NextId);
                    if (next == null)
                    {
                        OnLog("Auto-switch: the connect failed and no other server is left to try.");
                        break;
                    }
                    if (!Settings.AutoSwitch ||
                        Volatile.Read(ref _autoSwitchGeneration) != generation)
                        break;
                    OnLog("Auto-switch: the connect failed; trying another saved server.");
                    if (await Connection.ConnectAsync(next, Settings).ConfigureAwait(false))
                    {
                        await FailoverCallAsync("connected", next.Id).ConfigureAwait(false);
                        return true;
                    }
                    failed = next;
                }
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _manualConnecting, 0);
            }
        }

        // Manual disconnect cancels any pending automatic step.
        public async Task DisconnectAsync()
        {
            Interlocked.Increment(ref _manualConnectGeneration);
            CancelFastestSelection();
            CancelAutoSwitch();
            if (Connection != null)
                await Connection.DisconnectAsync().ConfigureAwait(false);
        }

        // Connected mode switch: same server, other mode, no
        // Fastest round (it is not a manual connect). A pending
        // failover is superseded, and the policy gets a fresh
        // connect grace for the new mode.
        public async Task<bool> SwitchModeAsync(ConnectionMode target)
        {
            if (Connection == null) return false;
            CancelAutoSwitch();
            bool wasConnected = Connection.IsConnected;
            ConnectionMode wasMode = Connection.ActiveMode;
            bool ok = await Connection.SwitchModeAsync(
                SelectedServer, Settings, target).ConfigureAwait(false);
            if (ok && wasConnected && target != wasMode &&
                Connection.IsConnected && Connection.CurrentServer != null)
            {
                await FailoverCallAsync("connected", Connection.CurrentServer.Id)
                    .ConfigureAwait(false);
            }
            return ok;
        }

        private async Task<ControlApiClient.FailoverResult> FailoverCallAsync(
            string action, int serverId)
        {
            if (Connection == null) return null;
            var request = new ControlApiClient.FailoverRequest
            {
                Action = action,
                ServerId = serverId,
                Candidates = new List<ControlApiClient.FailoverCandidate>(),
            };
            return await Connection.FailoverAsync(request).ConfigureAwait(false);
        }

        private List<ControlApiClient.FailoverCandidate> FailoverCandidates()
        {
            var candidates = new List<ControlApiClient.FailoverCandidate>();
            foreach (var s in ServersSnapshot())
            {
                bool? healthy = string.Equals(s.Health, "ok", StringComparison.OrdinalIgnoreCase)
                    ? true
                    : string.Equals(s.Health, "bad", StringComparison.OrdinalIgnoreCase)
                        ? false
                        : (bool?)null;
                candidates.Add(new ControlApiClient.FailoverCandidate
                {
                    Id = s.Id,
                    Healthy = healthy,
                    LatencyMs = s.LatencyMs >= 0 ? s.LatencyMs : (long?)null,
                    // DateTime ticks -> Unix milliseconds.
                    TestedAtMs = s.LastTestedTicks > 621355968000000000L
                        ? (s.LastTestedTicks - 621355968000000000L) / 10000L
                        : 0,
                });
            }
            return candidates;
        }

        private void OnNetworkAvailabilityChanged(
            object sender, NetworkAvailabilityEventArgs e)
        {
            if (Connection == null || !Connection.IsConnected) return;
            // Windows can raise this in bursts (adapter up/down);
            // one settle window per burst is enough, and a storm
            // must not postpone failover indefinitely.
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastNetworkChangedTicks);
            if (now - last < TimeSpan.FromSeconds(5).Ticks) return;
            if (Interlocked.CompareExchange(
                    ref _lastNetworkChangedTicks, now, last) != last)
                return;
            _ = Task.Run(async () =>
            {
                try { await FailoverCallAsync("networkChanged", 0).ConfigureAwait(false); }
                catch (Exception ex) { OnLog("Failover network-change call failed: " + ex.Message); }
            });
        }

        private void OnStatusForFailover(
            object sender, ControlApiClient.StatusInfo status)
        {
            if (status == null || Settings == null || !Settings.AutoSwitch) return;
            if (Connection == null || !Connection.IsConnected || Connection.IsBusy)
                return;
            if (!status.Connected) return;
            if (ServersSnapshot().Count < 2) return;
            if (Interlocked.CompareExchange(ref _failoverBusy, 1, 0) != 0) return;
            _ = EvaluateFailoverAsync(status);
        }

        private async Task EvaluateFailoverAsync(ControlApiClient.StatusInfo status)
        {
            try
            {
                int generation = Volatile.Read(ref _autoSwitchGeneration);
                StoredServer current = Connection.CurrentServer;
                if (current == null) return;
                var request = new ControlApiClient.FailoverRequest
                {
                    Action = "evaluate",
                    ServerId = current.Id,
                    ServerSilentMs = status.ServerSilentMs,
                    ResolverErrAgoMs = status.ResolverErrAgoMs,
                    NetworkUp = NetworkInterface.GetIsNetworkAvailable(),
                    Candidates = FailoverCandidates(),
                };
                ControlApiClient.FailoverResult result =
                    await Connection.FailoverAsync(request).ConfigureAwait(false);
                if (result == null || string.IsNullOrEmpty(result.Verdict) ||
                    result.Verdict == "ok")
                    return;
                // Off / disconnect / manual action while the policy
                // judged: the pending move is cancelled and the
                // selection is untouched.
                if (!Settings.AutoSwitch ||
                    Volatile.Read(ref _autoSwitchGeneration) != generation)
                    return;
                if (!Connection.IsConnected || Connection.IsBusy) return;
                if (Connection.CurrentServer == null ||
                    Connection.CurrentServer.Id != current.Id)
                    return;

                StoredServer target = current;
                if (result.Verdict == "switch" && result.NextId > 0)
                    target = FindServer((int)result.NextId) ?? current;
                OnLog(target.Id == current.Id
                    ? "Auto-switch: the server has not answered for about 45 s; reconnecting it."
                    : "Auto-switch: the server has not answered for about 45 s; moving the session to another server.");
                bool ok = await Connection.SwitchServerAsync(target, Settings)
                    .ConfigureAwait(false);
                if (ok)
                {
                    await FailoverCallAsync("connected", target.Id)
                        .ConfigureAwait(false);
                    return;
                }
                // The move failed and the session is down (blocked
                // when the kill switch holds): record the failure
                // and try the policy's next candidate, until the
                // chain runs out or Auto-switch is turned off. The
                // policy never retries a server already tried.
                StoredServer failed = target;
                while (Settings.AutoSwitch &&
                    Volatile.Read(ref _autoSwitchGeneration) == generation &&
                    !Connection.IsConnected && !Connection.IsBusy)
                {
                    var failRequest = new ControlApiClient.FailoverRequest
                    {
                        Action = "connectFailed",
                        ServerId = failed.Id,
                        Candidates = FailoverCandidates(),
                    };
                    ControlApiClient.FailoverResult failResult =
                        await Connection.FailoverAsync(failRequest)
                            .ConfigureAwait(false);
                    if (failResult == null || failResult.NextId <= 0) break;
                    StoredServer next = FindServer((int)failResult.NextId);
                    if (next == null) break;
                    if (!Settings.AutoSwitch ||
                        Volatile.Read(ref _autoSwitchGeneration) != generation)
                        break;
                    OnLog("Auto-switch: trying the next server.");
                    ok = await Connection.ConnectAsync(next, Settings)
                        .ConfigureAwait(false);
                    if (ok)
                    {
                        await FailoverCallAsync("connected", next.Id)
                            .ConfigureAwait(false);
                        return;
                    }
                    failed = next;
                }
            }
            catch (Exception ex)
            {
                OnLog("Auto-switch evaluation failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _failoverBusy, 0);
            }
        }

    }
}
