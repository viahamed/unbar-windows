using System;
using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace UnbarWindows
{
    // Minimal WPF test window (review doc step 6). It proves the sidecar
    // lifecycle, not the full UI: it spawns unbar-core.exe with a random
    // token, shows Connect/Disconnect + the live honest status pill, polls
    // /v1/status, and owns the system-proxy set/restore + tray lifecycle.
    // The full UI (servers screen, settings, guide, tray menu, DPAPI
    // storage) comes after this build proves the sidecar works.
    public partial class MainWindow : Window
    {
        private const int SocksPort = 1080;
        private const int HttpPort = 8080;
        private const int PollIntervalMs = 1000;
        private const int MaxConsecutivePollFailures = 3;

        private CoreProcess _core;
        private ControlApiClient _api;
        private readonly DisplayStatusTracker _statusTracker = new DisplayStatusTracker();
        private readonly DispatcherTimer _pollTimer;
        private Forms.NotifyIcon _trayIcon;

        private bool _connecting;
        private bool _disconnecting;
        private bool _connected;
        private bool _systemProxyOn;
        private bool _coreDead;
        private int _pollFailures;
        private bool _exiting;
        private bool _polling;

        public MainWindow()
        {
            InitializeComponent();
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
            _pollTimer.Tick += async (sender, e) => { await PollOnceAsync().ConfigureAwait(false); };
            Loaded += async (sender, e) => { await OnLoadedAsync().ConfigureAwait(false); };
            Closing += OnClosing;
            SetupTrayIcon();
        }

        // ---- Startup ----

        private async Task OnLoadedAsync()
        {
            Log("Unbar for Windows — test build (sidecar lifecycle only).");
            if (!string.IsNullOrWhiteSpace(App.StartupProxyRestoreSummary))
                Log("Startup proxy restore: " + App.StartupProxyRestoreSummary);

            // Proxy credentials: a random default on first run (decision 13).
            // The test build keeps them in memory only; the full UI will
            // DPAPI-store the user-chosen pair.
            ProxyUserBox.Text = "unbar-" + RandomAlnum(6);
            ProxyPassBox.Text = RandomAlnum(16);
            Log("Proxy credentials generated for this run (in memory only).");

            string coreExe = CoreProcess.FindCoreExe();
            if (coreExe == null)
            {
                Log("ERROR: unbar-core.exe not found next to UnbarWindows.exe. " +
                    "Copy the amd64 or x86 unbar-core.exe next to this exe and restart.");
                ConnectButton.IsEnabled = false;
                UpdatePill(DisplayStatus.Disconnected);
                return;
            }
            await EnsureCoreAsync().ConfigureAwait(false);
        }

        private static string RandomAlnum(int length)
        {
            const string alnum = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            byte[] bytes = new byte[length];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(length);
            foreach (byte b in bytes) sb.Append(alnum[b % alnum.Length]);
            return sb.ToString();
        }

        // Start the sidecar if it is not running. Returns false on failure.
        private async Task<bool> EnsureCoreAsync()
        {
            if (_core != null && _core.IsRunning && _api != null) return true;
            _coreDead = false;
            _core = new CoreProcess();
            _core.LogLine += (sender, line) => Dispatcher.Invoke(() => Log(line));
            _core.Exited += (sender, e) => Dispatcher.Invoke(() => OnCoreExited());
            try
            {
                string coreExe = CoreProcess.FindCoreExe();
                int port = await _core.StartAsync(coreExe, SocksPort, HttpPort).ConfigureAwait(false);
                _api = new ControlApiClient("127.0.0.1", port, _core.Token);
                ControlApiClient.VersionInfo version = await _api.GetVersionAsync().ConfigureAwait(false);
                Dispatcher.Invoke(() =>
                {
                    CoreVersionText.Text = "core: " + version.Core + " (Soar " + version.Soar + ", " + version.Toolchain + ")";
                    Log("Core started: control API on 127.0.0.1:" + port + ", core " + version.Core + ", Soar " + version.Soar + ".");
                });
                return true;
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    Log("ERROR: could not start the core: " + ex.Message);
                    UpdatePill(DisplayStatus.Disconnected);
                });
                return false;
            }
        }

        // ---- Connect / Disconnect ----

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            ConnectButton.IsEnabled = false;
            try
            {
                ServerConfig cfg;
                try
                {
                    cfg = ServerLink.Parse(LinkBox.Text);
                }
                catch (Exception ex)
                {
                    Log("ERROR: bad server link: " + ex.Message);
                    ConnectButton.IsEnabled = true;
                    return;
                }
                if (string.IsNullOrWhiteSpace(ProxyUserBox.Text) || string.IsNullOrWhiteSpace(ProxyPassBox.Text))
                {
                    Log("ERROR: the proxy username and password must not be empty.");
                    ConnectButton.IsEnabled = true;
                    return;
                }
                if (!await EnsureCoreAsync().ConfigureAwait(false)) { ConnectButton.IsEnabled = true; return; }

                _connecting = true;
                UpdatePill(DisplayStatus.Connecting);
                Log("Connecting to " + cfg.Name + " (" + cfg.Zone + ")...");
                var request = new ControlApiClient.ConnectRequest
                {
                    Name = cfg.Name,
                    Zone = cfg.Zone,
                    Pubkey = cfg.Pubkey,
                    ResolverMode = cfg.ResolverMode,
                    Resolvers = cfg.ResolversCsv,
                    Country = cfg.Country,
                    TcpMode = "auto",
                    SocksPort = SocksPort,
                    HttpPort = HttpPort,
                    ProxyUser = ProxyUserBox.Text.Trim(),
                    ProxyPass = ProxyPassBox.Text
                };
                await _api.ConnectAsync(request).ConfigureAwait(false);
                _connected = true;
                _connecting = false;
                _pollFailures = 0;
                Dispatcher.Invoke(() =>
                {
                    ServerNameText.Text = cfg.Name;
                    ServerDetailText.Text = "zone " + cfg.Zone + " · country " + cfg.Country +
                        " · SOCKS 127.0.0.1:" + SocksPort + " · HTTP 127.0.0.1:" + HttpPort;
                    DisconnectButton.IsEnabled = true;
                    _pollTimer.Start();
                    Log("Connected (tunnel establishing in the background).");
                });
            }
            catch (Exception ex)
            {
                _connecting = false;
                Dispatcher.Invoke(() =>
                {
                    Log("ERROR: connect failed: " + ex.Message);
                    UpdatePill(DisplayStatus.Disconnected);
                    ConnectButton.IsEnabled = true;
                });
            }
        }

        private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
        {
            DisconnectButton.IsEnabled = false;
            _disconnecting = true;
            UpdatePill(DisplayStatus.Disconnected);
            try
            {
                if (_api != null) await _api.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Disconnect error (ignored): " + ex.Message);
            }
            _disconnecting = false;
            _connected = false;
            _pollTimer.Stop();
            Dispatcher.Invoke(() =>
            {
                ServerNameText.Text = "No server configured";
                ServerDetailText.Text = string.Empty;
                UpText.Text = "—"; DownText.Text = "—"; RttText.Text = "—";
                ResolversText.Text = "—"; StreamsText.Text = "—"; UptimeText.Text = "—";
                ConnectButton.IsEnabled = true;
                Log("Disconnected.");
            });
        }

        // ---- Status polling ----

        private async Task PollOnceAsync()
        {
            if (_api == null) return;
            // Re-entrancy guard: a slow core must not let polls pile up
            // (the HttpClient timeout is 30 s, the timer ticks every 1 s).
            if (_polling) return;
            _polling = true;
            try
            {
                ControlApiClient.StatusInfo status;
                try
                {
                    status = await _api.GetStatusAsync().ConfigureAwait(false);
                    _pollFailures = 0;
                }
                catch (Exception)
                {
                    _pollFailures++;
                    if (_pollFailures >= MaxConsecutivePollFailures)
                    {
                        _pollTimer.Stop();
                        Dispatcher.Invoke(() => OnCoreDead("status polling failed " + MaxConsecutivePollFailures + " times in a row"));
                    }
                    return;
                }
                Dispatcher.Invoke(() => ApplyStatus(status));
            }
            finally
            {
                _polling = false;
            }
        }

        private void ApplyStatus(ControlApiClient.StatusInfo status)
        {
            CoreConnectionState state;
            if (!status.Connected) state = CoreConnectionState.Disconnected;
            else if (_connecting) state = CoreConnectionState.Connecting;
            else if (_disconnecting) state = CoreConnectionState.Disconnecting;
            else if (status.State == "connecting") state = CoreConnectionState.Connecting;
            else if (status.State == "connected") state = CoreConnectionState.Connected;
            else state = CoreConnectionState.Disconnected;

            // serverSilentMs is -1 when there is no event yet; clamp to 0
            // (less than every threshold, so it reads as "answering").
            long silentMs = status.ServerSilentMs < 0 ? 0 : status.ServerSilentMs;
            DisplayStatus display = _statusTracker.Update(
                state, silentMs, status.ServerEverAuth,
                killSwitchHolding: false, isStatsTick: true);
            UpdatePill(display);

            if (display.IsProblem())
            {
                UpText.Text = "—"; DownText.Text = "—";
            }
            else
            {
                UpText.Text = FormatBytes(status.Up);
                DownText.Text = FormatBytes(status.Down);
            }
            RttText.Text = status.RttMs >= 0 ? status.RttMs + " ms" : "—";
            ResolversText.Text = status.HealthyResolvers + " / " + status.TotalResolvers;
            StreamsText.Text = status.ActiveStreams.ToString(System.Globalization.CultureInfo.InvariantCulture);
            UptimeText.Text = FormatDuration(TimeSpan.FromMilliseconds(status.UptimeMs));
            if (!string.IsNullOrWhiteSpace(status.ServerIP))
            {
                ServerDetailText.Text = "server " + status.ServerIP +
                    (string.IsNullOrWhiteSpace(status.ServerCountry) ? string.Empty : " (" + status.ServerCountry + ")") +
                    " · SOCKS 127.0.0.1:" + status.SocksPort + " · HTTP 127.0.0.1:" + status.HttpPort;
            }
        }

        private void UpdatePill(DisplayStatus status)
        {
            StatusPillText.Text = DisplayStatusLabels.Label(status, persian: false);
            string color;
            switch (status.GetTone())
            {
                case DisplayStatusTone.Blue: color = "#1A5BAA"; break;
                case DisplayStatusTone.Orange: color = "#F7853A"; break;
                default: color = "#8A94A6"; break;
            }
            StatusPill.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        }

        // ---- Core death ----

        private void OnCoreExited()
        {
            if (_exiting) return;
            if (_core != null && !_core.IsRunning && _connected)
            {
                _pollTimer.Stop();
                OnCoreDead("the core process exited");
            }
        }

        private void OnCoreDead(string reason)
        {
            if (_coreDead) return;
            _coreDead = true;
            _connected = false;
            _connecting = false;
            Log("ERROR: the core died (" + reason + "). Restoring the system proxy and showing a clear error — not silently staying disconnected.");
            // The system proxy points at a dead listener (127.0.0.1:8080
            // with nothing listening), so restore it immediately.
            if (_systemProxyOn)
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                _systemProxyOn = false;
                SystemProxyButton.Content = "Set system proxy";
                Log("System proxy restore: " + summary);
            }
            UpdatePill(DisplayStatus.Disconnected);
            DisconnectButton.IsEnabled = false;
            ConnectButton.IsEnabled = true;
            MessageBox.Show(
                "The Unbar core stopped unexpectedly (" + reason + ").\n" +
                "The system proxy was restored. Press Connect to try again.",
                "Unbar — core stopped", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // ---- System proxy ----

        private void SystemProxyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_systemProxyOn)
            {
                var applied = new SystemProxy.ProxySetting
                {
                    Enabled = true,
                    ProxyServer = SystemProxy.ProxyServerForPort(HttpPort),
                    Bypass = SystemProxy.ProxyBypass
                };
                try
                {
                    // Save the previous setting + dirty flag BEFORE
                    // applying the new one (S11: a crash after the apply
                    // must always find the flag).
                    bool rasFailed;
                    var names = SystemProxy.ConnectionNames(out rasFailed);
                    var previous = SystemProxy.GetCurrent(null);
                    ProxyRestoreStore.SaveBeforeApply(previous, applied);
                    var results = SystemProxy.SetForAllConnections(applied, out rasFailed);
                    int okCount = 0;
                    foreach (var r in results) if (r.Value) okCount++;
                    _systemProxyOn = true;
                    SystemProxyButton.Content = "Restore system proxy";
                    Log("System proxy set on " + okCount + "/" + results.Count + " connection(s)" +
                        (rasFailed ? " (RAS enumeration failed; LAN only)" : "") + ".");
                }
                catch (Exception ex)
                {
                    Log("ERROR: could not set the system proxy: " + ex.Message);
                }
            }
            else
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                _systemProxyOn = false;
                SystemProxyButton.Content = "Set system proxy";
                Log("System proxy restore: " + summary);
            }
        }

        // ---- Tray + close behaviour (decision 18) ----

        private void SetupTrayIcon()
        {
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = SystemIcons.Application, // Placeholder: the real Ub icon is a full-UI item.
                Text = "Unbar — SOCKS (test build)",
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show window", null, (sender, e) => { Show(); Activate(); });
            menu.Items.Add("Exit", null, async (sender, e) => { await ExitAppAsync().ConfigureAwait(false); });
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += (sender, e) => { Show(); Activate(); };
        }

        // Closing the window goes to the tray and the proxy stays on
        // (decision 18). Real exit is only from the tray menu.
        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_exiting) return;
            e.Cancel = true;
            Hide();
            Log("Window hidden to the tray (proxy stays on). Exit from the tray menu.");
        }

        private async Task ExitAppAsync()
        {
            if (_exiting) return;
            _exiting = true;
            _pollTimer.Stop();
            if (_systemProxyOn)
            {
                string summary = ProxyRestoreStore.RestoreIfNeeded();
                Log("System proxy restore on exit: " + summary);
            }
            if (_api != null)
            {
                try { await _api.ShutdownAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (_core != null) _core.Dispose();
            Dispatcher.Invoke(() =>
            {
                if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
                Application.Current.Shutdown();
            });
        }

        // ---- Helpers ----

        private void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + "\n";
            LogBox.AppendText(line);
            LogBox.ScrollToEnd();
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "—";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("F1") + " MB";
            return (bytes / 1073741824.0).ToString("F1") + " GB";
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span < TimeSpan.Zero) return "—";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:D2}:{1:D2}:{2:D2}", (int)span.TotalHours, span.Minutes, span.Seconds);
        }
    }
}
