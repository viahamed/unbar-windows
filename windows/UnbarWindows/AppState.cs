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
        public AppSettings Settings { get; private set; }
        public int SelectedServerId { get; private set; }
        public ConnectionService Connection { get; private set; }
        // Records every session to history.json from app start (see
        // HistoryRecorder); the History page only renders the list.
        public HistoryRecorder History { get; private set; }

        // Raised on the UI thread whenever the server list changes.
        public event EventHandler ServersChanged;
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
            Settings = SettingsStore.Load();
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
            SelectedServerId = Servers.Count > 0 ? Servers[0].Id : 0;
            Connection = new ConnectionService(dispatcher);
            Connection.LogLine += (sender, line) => OnLog(line);
            Connection.ConnectionChanged += (sender, connected) => { /* pages listen via Connection events */ };
            // History recording starts here, at app start — not when
            // the History page is first opened (see HistoryRecorder).
            History = new HistoryRecorder(Connection);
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

        public StoredServer SelectedServer
        {
            get
            {
                if (Servers == null) return null;
                foreach (var s in Servers) if (s.Id == SelectedServerId) return s;
                return Servers.Count > 0 ? Servers[0] : null;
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
            lock (_lock)
            {
                for (int i = 0; i < Servers.Count; i++)
                {
                    if (Servers[i].Id == server.Id) { Servers[i] = server; break; }
                }
            }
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
            try { ServerStore.Save(Servers); }
            catch (Exception ex) { OnLog("ERROR: could not save servers: " + ex.Message); }
        }

        public void SaveSettings()
        {
            try { SettingsStore.Save(Settings); }
            catch (Exception ex) { OnLog("ERROR: could not save settings: " + ex.Message); }
            if (SettingsChanged != null) SettingsChanged(this, EventArgs.Empty);
        }

        public void OnLog(string message)
        {
            if (LogLine != null) LogLine(this, message);
            if (Settings != null && Settings.LogsEnabled)
            {
                try
                {
                    string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine;
                    System.IO.File.AppendAllText(AppDataPaths.LogFile, line);
                }
                catch (Exception)
                {
                    // Logging must never break the app.
                }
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
            long ms = await Connection.TestServerAsync(server, Settings).ConfigureAwait(false);
            server.LatencyMs = ms;
            server.Health = ms < 0 ? "bad" : "ok";
            server.LastTestedTicks = DateTime.UtcNow.Ticks;
            UpdateServer(server);
        }

        // Sequential, like Android auto-select: each test runs its
        // own probe tunnel in the core, so parallel tests would
        // contend for the same resolvers and skew every result.
        public async Task TestAllLatenciesAsync()
        {
            foreach (var s in Servers) await TestLatencyAsync(s).ConfigureAwait(false);
        }

        public StoredServer PickFastest()
        {
            StoredServer best = null;
            foreach (var s in Servers)
            {
                if (s.LatencyMs < 0 || string.Equals(s.Health, "bad", StringComparison.OrdinalIgnoreCase)) continue;
                if (best == null || s.LatencyMs < best.LatencyMs) best = s;
            }
            if (best == null)
            {
                foreach (var s in Servers)
                {
                    if (s.LatencyMs < 0) continue;
                    if (best == null || s.LatencyMs < best.LatencyMs) best = s;
                }
            }
            return best;
        }
    }
}
