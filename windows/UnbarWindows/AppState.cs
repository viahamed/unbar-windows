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

        // 1.0.5 Fastest: measure every server's latency, then select the
        // fastest healthy one. Uses a real latency probe (a short TCP
        // connect to the server's zone on 443 through a fresh socket is
        // NOT a tunnel probe — it only measures reachability; the real
        // tunnel latency comes from the core's rttMs once connected).
        // Here it is implemented as a lightweight DNS + TCP reachability
        // check; the Servers page calls it and updates LatencyMs/Health.
        public async Task TestLatencyAsync(StoredServer server)
        {
            if (server == null) return;
            long ms = await LatencyProbe.ProbeAsync(server.Zone).ConfigureAwait(false);
            server.LatencyMs = ms;
            server.Health = ms < 0 ? "bad" : ms < 190 ? "ok" : "bad";
            server.LastTestedTicks = DateTime.UtcNow.Ticks;
            UpdateServer(server);
        }

        public async Task TestAllLatenciesAsync()
        {
            var tasks = new List<Task>();
            foreach (var s in Servers) tasks.Add(TestLatencyAsync(s));
            await Task.WhenAll(tasks).ConfigureAwait(false);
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

    // A lightweight reachability probe for the Servers page "Test" button:
    // resolves the zone and opens a short TCP connection to port 443.
    // It does NOT go through the tunnel and it is not a tunnel-latency
    // measurement; the real tunnel RTT comes from the core (rttMs) once
    // connected. A failure returns -1 (unreachable).
    public static class LatencyProbe
    {
        public static async Task<long> ProbeAsync(string zone)
        {
            if (string.IsNullOrWhiteSpace(zone)) return -1;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                System.Net.IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(zone).ConfigureAwait(false);
                if (addresses == null || addresses.Length == 0) return -1;
                using (var socket = new System.Net.Sockets.TcpClient())
                {
                    var connect = socket.ConnectAsync(addresses[0], 443);
                    var timeout = Task.Delay(TimeSpan.FromSeconds(5));
                    Task done = await Task.WhenAny(connect, timeout).ConfigureAwait(false);
                    sw.Stop();
                    if (done != connect || !socket.Connected) return -1;
                    return sw.ElapsedMilliseconds;
                }
            }
            catch (Exception)
            {
                return -1;
            }
        }
    }
}
