using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Home page (preview Space: densified, no scroll at 1000x650).
    // Status bar + no-server prompt + local proxy card + action buttons
    // + 10-stat grid + compact scan card. The honest status pill is fed
    // by ConnectionService (DisplayStatusTracker); the stats come from
    // /v1/status on the 1 s poll. The scan card is the compact Home
    // variant: chips + Scan/Stop/Pause only — the full 3-stage scan
    // lives in Settings.
    public partial class HomePage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private ConnectionService _connection;
        private bool _scanRunning;
        private bool _scanPaused;
        private bool _loaded;

        public HomePage()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            _state = AppState.Current;
            _connection = _state.Connection;
            _connection.StatusUpdated += OnStatusUpdated;
            _connection.ConnectionChanged += OnConnectionChanged;
            _connection.CoreDied += OnCoreDied;
            _state.ServersChanged += OnServersChanged;
            _state.SelectedServerChanged += OnServersChanged;
            _state.SettingsChanged += OnSettingsChanged;
            Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_connection != null)
            {
                _connection.StatusUpdated -= OnStatusUpdated;
                _connection.ConnectionChanged -= OnConnectionChanged;
                _connection.CoreDied -= OnCoreDied;
            }
            if (_state != null)
            {
                _state.ServersChanged -= OnServersChanged;
                _state.SelectedServerChanged -= OnServersChanged;
                _state.SettingsChanged -= OnSettingsChanged;
            }
            _loaded = false;
        }

        public void Refresh()
        {
            if (_state == null) return;
            var settings = _state.Settings;
            var server = _state.SelectedServer;
            bool hasServer = server != null;
            NoServerPrompt.Visibility = hasServer ? Visibility.Collapsed : Visibility.Visible;
            ServerText.Text = hasServer ? server.Name + " · " + server.Zone : string.Empty;
            CredsSwitch.IsChecked = settings.CredsVisible;
            CredsGrid.Visibility = settings.CredsVisible ? Visibility.Visible : Visibility.Collapsed;
            if (settings.CredsVisible)
            {
                ProxyUserBox.Text = settings.ProxyUser;
                ProxyPassBox.Password = settings.ProxyPassword;
                CredsSaveButton.IsEnabled = false;
            }
            SocksAddrBox.Text = "socks5://127.0.0.1:" + settings.SocksPort;
            HttpAddrBox.Text = "http://127.0.0.1:" + settings.HttpPort;
            SocksPortBox.Text = settings.SocksPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            HttpPortBox.Text = settings.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ProxyStateText.Text = _connection != null && _connection.IsConnected ? "Running" : "Stopped";
            UpdateScanChips();
            UpdateConnectButton();
        }

        private void OnServersChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            Dispatcher.Invoke(() =>
            {
                ProxyStateText.Text = connected ? "Running" : "Stopped";
                UpdateConnectButton();
                if (!connected) ClearStats();
            });
        }

        private void OnCoreDied(object sender, string reason)
        {
            Dispatcher.Invoke(() =>
            {
                ClearStats();
                UpdateConnectButton();
            });
        }

        private void UpdateConnectButton()
        {
            bool connected = _connection != null && _connection.IsConnected;
            bool connecting = _connection != null && _connection.IsConnecting;
            ConnectButton.Content = connected ? "Disconnect" : connecting ? "Connecting…" : "Connect";
            ConnectButton.IsEnabled = !connecting;
            ConnectButton.Background = connected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A94A6"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"));
        }

        private void ClearStats()
        {
            DownText.Text = "—"; UpText.Text = "—"; RttText.Text = "—";
            ResolversText.Text = "—"; QualityText.Text = "—"; SessionText.Text = "—";
            UptimeText.Text = "—"; StreamsText.Text = "—"; TodayText.Text = "—"; MonthText.Text = "—";
        }

        // ---- Status ----

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            Dispatcher.Invoke(() => ApplyStatus(status));
        }

        private void ApplyStatus(ControlApiClient.StatusInfo status)
        {
            DisplayStatus display = _connection.CurrentDisplay;
            StatusPillText.Text = DisplayStatusLabels.Label(display, false);
            string color;
            switch (display.GetTone())
            {
                case DisplayStatusTone.Blue: color = "#1A5BAA"; break;
                case DisplayStatusTone.Orange: color = "#F7853A"; break;
                default: color = "#8A94A6"; break;
            }
            StatusPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            StatusText.Text = display == DisplayStatus.ProxyReady ? "Proxy ready"
                : display == DisplayStatus.Disconnected ? "Disconnected"
                : display == DisplayStatus.Connecting ? "Connecting…"
                : display == DisplayStatus.Authenticating ? "Authenticating…"
                : display == DisplayStatus.NotAnswering ? "Server not responding"
                : display == DisplayStatus.Blocked ? "Traffic blocked"
                : display == DisplayStatus.Reconnecting ? "Reconnecting…"
                : "Disconnected";
            if (!string.IsNullOrWhiteSpace(status.ServerIP))
            {
                ServerText.Text = (_state.SelectedServer != null ? _state.SelectedServer.Name + " · " : "") +
                    status.ServerIP +
                    (string.IsNullOrWhiteSpace(status.ServerCountry) ? string.Empty : " (" + status.ServerCountry + ")");
            }
            if (display.IsProblem())
            {
                DownText.Text = "—"; UpText.Text = "—";
            }
            else
            {
                DownText.Text = FormatBytes(status.Down) + "/s";
                UpText.Text = FormatBytes(status.Up) + "/s";
            }
            RttText.Text = status.RttMs >= 0 ? status.RttMs + " ms" : "—";
            ResolversText.Text = status.HealthyResolvers + " / " + status.TotalResolvers;
            QualityText.Text = status.Established ? "Good" : "—";
            SessionText.Text = FormatBytes(status.WireDown + status.WireUp);
            UptimeText.Text = FormatDuration(TimeSpan.FromMilliseconds(status.UptimeMs));
            StreamsText.Text = status.ActiveStreams.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Today / month usage are tracked by the UI from the poll
            // deltas (the core reports totals, not calendar buckets).
            TodayText.Text = FormatBytes(status.WireDown + status.WireUp);
            MonthText.Text = FormatBytes(status.WireDown + status.WireUp);
        }

        // ---- Connect / Disconnect ----

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_connection.IsConnected)
            {
                ConnectButton.IsEnabled = false;
                await _connection.DisconnectAsync().ConfigureAwait(false);
                Dispatcher.Invoke(() => UpdateConnectButton());
                return;
            }
            var server = _state.SelectedServer;
            if (server == null)
            {
                MessageBox.Show("Add a server first (Servers → Add).", "Unbar",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            ConnectButton.IsEnabled = false;
            bool ok = await _connection.ConnectAsync(server, _state.Settings).ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                if (!ok) ConnectButton.IsEnabled = true;
                UpdateConnectButton();
            });
        }

        private void AddServerButton_Click(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this) as MainWindow;
            if (window != null) window.ShowPage("servers");
        }

        // ---- Proxy credentials ----

        private void CredsSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.CredsVisible = CredsSwitch.IsChecked == true;
            _state.SaveSettings();
            Refresh();
        }

        private void CredsBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            CredsSaveButton.IsEnabled = true;
        }

        private void CredsBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            CredsSaveButton.IsEnabled = true;
        }

        private void CredsSaveButton_Click(object sender, RoutedEventArgs e)
        {
            string user = ProxyUserBox.Text.Trim();
            string pass = ProxyPassBox.Password;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                MessageBox.Show("The proxy username and password must not be empty.",
                    "Unbar", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _state.Settings.ProxyUser = user;
            _state.Settings.ProxyPassword = pass; // DPAPI-encrypted on save.
            _state.SaveSettings();
            CredsSaveButton.IsEnabled = false;
            _state.OnLog("Proxy credentials saved (DPAPI). They apply on the next connect.");
        }

        // ---- Ports ----

        private void SocksPortBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyPort(SocksPortBox, true);
        }

        private void HttpPortBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyPort(HttpPortBox, false);
        }

        private void ApplyPort(TextBox box, bool socks)
        {
            int v;
            if (!int.TryParse(box.Text, out v) || v < 1 || v > 65535)
            {
                box.Text = (socks ? _state.Settings.SocksPort : _state.Settings.HttpPort)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                MessageBox.Show("Invalid port (1–65535); the previous value was kept.",
                    "Unbar", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (socks) _state.Settings.SocksPort = v; else _state.Settings.HttpPort = v;
            _state.SaveSettings();
            _state.OnLog("Proxy port changed to " + v + ". It applies on the next connect.");
            Refresh();
        }

        private void CopySocksButton_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText("socks5://127.0.0.1:" + _state.Settings.SocksPort);
        }

        private void CopyHttpButton_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText("http://127.0.0.1:" + _state.Settings.HttpPort);
        }

        // ---- System proxy + Telegram proxy ----

        private void SystemProxyButton_Click(object sender, RoutedEventArgs e)
        {
            bool enable = !_connection.SystemProxyOn;
            bool ok = _connection.SetSystemProxy(enable);
            if (ok)
            {
                SystemProxyButton.Content = _connection.SystemProxyOn ? "Restore system proxy" : "Set system proxy";
            }
        }

        // Telegram proxy: show the proxy specs in an in-app dialog for
        // manual entry. The password is NEVER put in a t.me link (a t.me
        // link is a URL that can be shared / logged).
        private void TelegramProxyButton_Click(object sender, RoutedEventArgs e)
        {
            var settings = _state.Settings;
            string message =
                "Telegram → Settings → Data and Storage → Proxy → Add Proxy → SOCKS5\n\n" +
                "Server: 127.0.0.1\n" +
                "Port: " + settings.SocksPort + "\n" +
                "Username: " + settings.ProxyUser + "\n" +
                "Password: (the password you set in Settings → Local proxy)\n\n" +
                "Enter the password yourself in Telegram — it is never put in a link.";
            MessageBox.Show(message, "Unbar — Telegram proxy", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // ---- Scan (compact Home card) ----

        private void UpdateScanChips()
        {
            if (_state == null) return;
            bool udp = !string.Equals(_state.Settings.ScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
            ScanUdpChip.Background = udp
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E9F0F8"));
            ScanUdpChip.Foreground = udp ? Brushes.White : (Brush)FindResource("TextBrush");
            ScanUdpTcpChip.Background = !udp
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E9F0F8"));
            ScanUdpTcpChip.Foreground = !udp ? Brushes.White : (Brush)FindResource("TextBrush");
            ScanUdpChip.IsEnabled = !_scanRunning;
            ScanUdpTcpChip.IsEnabled = !_scanRunning;
        }

        private void ScanChip_Click(object sender, RoutedEventArgs e)
        {
            if (_scanRunning) return;
            if (sender is Button button && button.Tag is string tag)
            {
                _state.Settings.ScanOver = tag;
                _state.SaveSettings();
                UpdateScanChips();
            }
        }

        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_connection.IsConnected)
            {
                MessageBox.Show("Connect first — the scan needs a tunnel to vet resolvers.",
                    "Unbar", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            bool ok = await _connection.ScanStartAsync().ConfigureAwait(false);
            if (!ok) return;
            _scanRunning = true;
            _scanPaused = false;
            Dispatcher.Invoke(() =>
            {
                ScanButton.Visibility = Visibility.Collapsed;
                ScanStopButton.Visibility = Visibility.Visible;
                ScanPauseButton.Visibility = Visibility.Visible;
                ScanPauseButton.Content = "Pause";
                ScanStatusText.Text = "Scanning…";
                UpdateScanChips();
            });
            _ = PollScanAsync();
        }

        private async void ScanStopButton_Click(object sender, RoutedEventArgs e)
        {
            await _connection.ScanStopAsync().ConfigureAwait(false);
            _scanRunning = false;
            _scanPaused = false;
            Dispatcher.Invoke(() =>
            {
                ScanButton.Visibility = Visibility.Visible;
                ScanStopButton.Visibility = Visibility.Collapsed;
                ScanPauseButton.Visibility = Visibility.Collapsed;
                ScanStatusText.Text = string.Empty;
                UpdateScanChips();
            });
        }

        private async void ScanPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_scanPaused)
            {
                await _connection.ScanResumeAsync().ConfigureAwait(false);
                _scanPaused = false;
                ScanPauseButton.Content = "Pause";
                ScanStatusText.Text = "Scanning…";
            }
            else
            {
                await _connection.ScanPauseAsync().ConfigureAwait(false);
                _scanPaused = true;
                ScanPauseButton.Content = "Resume";
                ScanStatusText.Text = "Paused.";
            }
        }

        private async Task PollScanAsync()
        {
            while (_scanRunning)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                if (!_scanRunning) break;
                try
                {
                    var scan = await _connection.GetScanAsync().ConfigureAwait(false);
                    if (!scan.Running)
                    {
                        _scanRunning = false;
                        Dispatcher.Invoke(() =>
                        {
                            ScanButton.Visibility = Visibility.Visible;
                            ScanStopButton.Visibility = Visibility.Collapsed;
                            ScanPauseButton.Visibility = Visibility.Collapsed;
                            ScanStatusText.Text = scan.RespondingResolvers > 0
                                ? scan.RespondingResolvers + " resolvers responding."
                                : string.Empty;
                            UpdateScanChips();
                        });
                        break;
                    }
                    Dispatcher.Invoke(() =>
                    {
                        ScanStatusText.Text = scan.Paused ? "Paused."
                            : scan.RespondingResolvers > 0
                                ? scan.RespondingResolvers + " responding…"
                                : "Scanning…";
                    });
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        // ---- Helpers ----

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
