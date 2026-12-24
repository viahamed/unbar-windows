using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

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
        // Mirrors AppState.Scans (the shared ScanTracker).
        private bool _scanRunning;
        // Last scan status (live or this list's finished scan); drives
        // the stepper.
        private ControlApiClient.ScanInfo _lastScan = new ControlApiClient.ScanInfo();
        // Moves the sliding segment of line 2 while stage 2 runs.
        private readonly DispatcherTimer _slideTimer =
            new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        private readonly Stopwatch _slideWatch = new Stopwatch();
        private bool _loaded;
        // Same credential-edit guard as Settings: Refresh() must
        // not rewrite unsaved edits or force-disable Save.
        private bool _credsDirty;
        private bool _syncingCreds;
        private bool _syncingCredsSwitch;
        private bool _passwordRevealed;
        private bool _syncingPasswordReveal;
        private readonly DispatcherTimer _passwordRevealSafetyTimer =
            new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        // Android latency cadence (TunnelManager): measured once
        // right after connect, then re-measured every 30 s — the
        // displayed value is held between measurements instead of
        // changing on every 1 s stats tick. Other cards stay 1 s.
        private long _displayedRttMs;
        private DateTime _rttUpdatedAtUtc = DateTime.MinValue;
        // (Android 1.0.8 HomeScreen) The status card is surface in
        // every state; only a problem state tints it: orange at 14 %
        // composited over the surface (statusColor in HomeScreen.kt).

        private static Brush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public HomePage()
        {
            InitializeComponent();
            ThemeManager.ThemeChanged += (sender, args) => Dispatcher.Invoke(() =>
            {
                if (_state != null) UpdateScanChips();
                // Segment brushes are assigned in code (not
                // DynamicResource), so re-apply them for the new
                // theme; the dash itself uses DynamicResource.
                UpdateQualityBar();
                if (_connection != null) UpdateConnectButton();
            });
            _passwordRevealSafetyTimer.Tick += (sender, args) => HidePasswordReveal();
            _slideTimer.Tick += (sender, args) => MoveScanSlide();
            ProxyPassTextBox.GotKeyboardFocus += ProxyPassTextBox_GotKeyboardFocus;
            ProxyPassTextBox.LostKeyboardFocus += PasswordReveal_LostKeyboardFocus;
            PassEyeButton.LostKeyboardFocus += PasswordReveal_LostKeyboardFocus;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnPageVisibleChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            _state = AppState.Current;
            _connection = _state.Connection;
            _connection.StatusUpdated += OnStatusUpdated;
            _connection.DisplayStatusChanged += OnDisplayStatusChanged;
            _connection.ConnectionChanged += OnConnectionChanged;
            _connection.VpnStateChanged += OnVpnStateChanged;
            _connection.CoreDied += OnCoreDied;
            if (_state.Scans != null) _state.Scans.Changed += OnScanChanged;
            _state.ServersChanged += OnServersChanged;
            _state.SelectedServerChanged += OnServersChanged;
            _state.SettingsChanged += OnSettingsChanged;
            Refresh();
            RenderScan();
        }

        private void OnPageVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible) HidePasswordReveal();
            else if (_loaded) RenderScan();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            HidePasswordReveal();
            if (_connection != null)
            {
                _connection.StatusUpdated -= OnStatusUpdated;
                _connection.DisplayStatusChanged -= OnDisplayStatusChanged;
                _connection.ConnectionChanged -= OnConnectionChanged;
                _connection.VpnStateChanged -= OnVpnStateChanged;
                _connection.CoreDied -= OnCoreDied;
            }
            if (_state != null && _state.Scans != null) _state.Scans.Changed -= OnScanChanged;
            _scanRunning = false;
            _slideTimer.Stop();
            _slideWatch.Reset();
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
            // A refresh (page shown again, language/theme/settings
            // change) never leaves the password revealed. If the user
            // was editing it, keep focus in the dotted field.
            HidePasswordReveal(true);
            if (_state == null) return;
            var settings = _state.Settings;
            var server = _state.SelectedServer;
            bool hasServer = server != null;
            NoServerPrompt.Visibility = hasServer ? Visibility.Collapsed : Visibility.Visible;
            // Like Android's connection card, never show the zone here:
            // the selected server name only until the live server IP
            // and country arrive in ApplyStatus.
            ShowServerNameOnly();
            _syncingCredsSwitch = true;
            try { CredsSwitch.IsChecked = settings.CredsVisible; }
            finally { _syncingCredsSwitch = false; }
            CredsGrid.Visibility = settings.CredsVisible ? Visibility.Visible : Visibility.Collapsed;
            bool credsFocused = ProxyUserBox.IsKeyboardFocusWithin || ProxyPassBox.IsKeyboardFocusWithin || ProxyPassTextBox.IsKeyboardFocusWithin;
            if (!_credsDirty && !credsFocused)
            {
                _syncingCreds = true;
                try
                {
                    ProxyUserBox.Text = settings.ProxyUser ?? string.Empty;
                    ProxyPassBox.Password = settings.ProxyPassword ?? string.Empty;
                }
                finally { _syncingCreds = false; }
            }
            // Auth off greys out the credential fields here too
            // (the toggle itself lives in Settings): the stored
            // values are kept, only the requirement is lifted.
            bool authOn = settings.ProxyAuthEnabled;
            ProxyUserBox.IsEnabled = authOn;
            ProxyPassBox.IsEnabled = authOn;
            ProxyPassTextBox.IsEnabled = authOn;
            PassEyeButton.IsEnabled = authOn;
            CredsSaveButton.IsEnabled = authOn && _credsDirty;
            SocksAddrBox.Text = "socks5://127.0.0.1:" + settings.SocksPort;
            HttpAddrBox.Text = "http://127.0.0.1:" + settings.HttpPort;
            ProxyStateText.Text = _connection != null && _connection.IsConnected &&
                _connection.ActiveMode == ConnectionMode.Proxy
                ? Strings.Get("proxy_running") : Strings.Get("proxy_stopped");
            UpdateModeUi(settings);
            // Static labels (re-applied on every language change).
            NoServerText.Text = Strings.Get("no_server");
            NoServerAddButton.Content = Strings.Get("add_server_t");
            ProxyCardTitle.Text = Strings.Get("proxy_card");
            CredsSwitch.Content = Strings.Get("creds_show");
            ProxyUserLabel.Text = Strings.Get("proxy_user");
            ProxyPassLabel.Text = Strings.Get("proxy_pass");
            CredsSaveButton.Content = Strings.Get("save");
            PassEyeButton.Content = Strings.Get(_passwordRevealed ? "hide" : "show");
            A11y.Label(PassEyeButton, Strings.Get(_passwordRevealed ? "a11y_hide_password" : "a11y_show_password"));
            // Design B drops the long credentials note from the
            // card; the line appears only when authentication is
            // off, so that state stays explained (the full note
            // still lives in Settings).
            CredsNoteText.Text = Strings.Get("f_proxy_auth_off");
            CredsNoteText.Visibility = settings.ProxyAuthEnabled ? Visibility.Collapsed : Visibility.Visible;
            // Copy is an icon now (design A icon at the right of
            // each address); the word lives in tooltip + accessible
            // name, in the current language.
            A11y.Label(CopySocksButton, Strings.Get("a11y_copy_socks"));
            A11y.Label(CopyHttpButton, Strings.Get("a11y_copy_http"));
            TelegramProxyButton.Content = Strings.Get("tgproxy_set");
            SystemProxyButton.Content = _connection != null && _connection.SystemProxyOn
                ? Strings.Get("sysproxy_restore") : Strings.Get("sysproxy_set");
            ScanCardTitle.Text = Strings.Get("resolvers_title");
            ScanButton.Content = Strings.Get(_scanRunning ? "scan_stop" : "scan_btn");
            DownLabel.Text = Strings.Get("sp_down");
            UpLabel.Text = Strings.Get("sp_up");
            RttLabel.Text = Strings.Get("latency");
            ResolversLabel.Text = Strings.Get("resolvers_active");
            QualityLabel.Text = Strings.Get("quality");
            SessionLabel.Text = Strings.Get("session_total");
            UptimeLabel.Text = Strings.Get("conn_time");
            StreamsLabel.Text = Strings.Get("streams");
            TodayLabel.Text = Strings.Get("usage_today");
            MonthLabel.Text = Strings.Get("usage_month");
            UpdateScanChips();
            UpdateConnectButton();
            // The tag alone carries the status now; keep its label in
            // the current language even before the first status poll.
            UpdateStatusPill(_connection != null ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
            // Quality follows the same rule on every Refresh
            // (startup, language/theme change, returning to Home):
            // dash while disconnected, bar only once established.
            // Without this the XAML default showed the segments
            // before the first poll ever ran.
            UpdateQualityBar();
            // Returning to Home shows the latest polled values at
            // once instead of whatever the cards held when the page
            // was left; the 1 s poll keeps them live from there.
            if (_connection != null && _connection.LastStatus != null)
                ApplyStatus(_connection.LastStatus);
        }

        private void UpdateStatusPill(DisplayStatus display)
        {
            // (Android 1.0.8 StatusPill) Solid brand colours, the same
            // in both themes: Protected = brand blue / white,
            // attention = brand orange / white, grey = surfaceVariant
            // with the muted text. No outline.
            StatusPillText.Text = DisplayStatusLabels.Label(display, Strings.IsPersian);
            switch (display.GetTone())
            {
                case DisplayStatusTone.Blue:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "BrandBlue");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "OnBrandBlue");
                    break;
                case DisplayStatusTone.Orange:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "BrandOrange");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "OnBrandOrange");
                    break;
                default:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    break;
            }
            StatusPill.BorderThickness = new Thickness(0);
            UpdateStatusCardTint(display);
        }

        // (Android 1.0.8) Problem states tint the card orange 14 %
        // over the surface and the footer action turns onSurface;
        // every other state is the plain surface with an orange
        // footer.
        private void UpdateStatusCardTint(DisplayStatus display)
        {
            bool problem = _connection != null && _connection.IsConnected && display.IsProblem();
            if (problem)
            {
                Color surface = ThemeManager.Surface;
                var orangeBrush = TryFindResource("BrandOrange") as SolidColorBrush;
                Color orange = orangeBrush != null ? orangeBrush.Color : Color.FromRgb(0xF7, 0x85, 0x3A);
                const double a = 0.14;
                var tinted = new SolidColorBrush(Color.FromRgb(
                    (byte)Math.Round(orange.R * a + surface.R * (1 - a)),
                    (byte)Math.Round(orange.G * a + surface.G * (1 - a)),
                    (byte)Math.Round(orange.B * a + surface.B * (1 - a))));
                tinted.Freeze();
                StatusBar.Background = tinted;
                ConnectButton.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            }
            else
            {
                StatusBar.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                ConnectButton.SetResourceReference(Control.ForegroundProperty, "BrandOrange");
            }
        }

        // Name only (disconnected, connecting, no live IP yet): like
        // Android, no stale IP/country chip from an earlier session.
        private void ShowServerNameOnly()
        {
            ServerText.Text = ShownServerName();
            IpChip.Visibility = Visibility.Collapsed;
        }

        // Mode-aware Home: the status-bar badge (VPN blue /
        // Proxy orange), the local-proxy card only in Proxy mode,
        // the VPN card only in VPN mode. Proxy-only actions
        // (system proxy, Telegram proxy) live inside the proxy
        // card, so they are hidden honestly in VPN mode.
        private void UpdateModeUi(AppSettings settings)
        {
            bool vpn = settings != null && settings.IsVpnMode;
            bool connected = _connection != null && _connection.IsConnected;
            PaintHomeModeSwitch(vpn);
            ProxyCard.Visibility = vpn ? Visibility.Collapsed : Visibility.Visible;
            VpnCard.Visibility = vpn ? Visibility.Visible : Visibility.Collapsed;
            VpnCardTitle.Text = Strings.Get("home_vpn_title");
            bool running = _connection != null && _connection.IsConnected &&
                _connection.ActiveMode == ConnectionMode.Vpn &&
                _connection.VpnVerified;
            VpnStateText.Text = Strings.Get(running ? "home_vpn_running" : "home_vpn_stopped");
            VpnCardNote.Text = _connection != null &&
                _connection.VpnServiceAvailable == false
                ? Strings.Get("vpn_unavailable")
                : Strings.Get("home_vpn_note");
            if (vpn) HidePasswordReveal(true);
        }

        private void OnVpnStateChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                if (_state != null) UpdateModeUi(_state.Settings);
                UpdateConnectButton();
                UpdateStatusPill(_connection != null
                    ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
            });
        }

        private void OnServersChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => { Refresh(); RenderScan(); });
        }

        // Immediate tag update on transitions that happen outside
        // the 1 s poll (manual disconnect, connect start/failure,
        // core death). Without this the tag kept the last polled
        // state — "Proxy ready" after disconnecting, because the
        // poll timer stops on disconnect.
        private void OnDisplayStatusChanged(object sender, DisplayStatus display)
        {
            Dispatcher.Invoke(() =>
            {
                UpdateStatusPill(display);
                // Quality flips with the tag: dash the moment a
                // manual disconnect starts (the score is only reset
                // after the core call returns), bar only once the
                // connection is established again.
                UpdateQualityBar();
                if (display == DisplayStatus.Disconnected || display == DisplayStatus.Connecting)
                {
                    // Name only, like Android: no stale IP/country
                    // from the previous connection.
                    ShowServerNameOnly();
                }
            });
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            Dispatcher.Invoke(() =>
            {
                ProxyStateText.Text = connected &&
                    _connection.ActiveMode == ConnectionMode.Proxy
                    ? Strings.Get("proxy_running") : Strings.Get("proxy_stopped");
                if (_state != null) UpdateModeUi(_state.Settings);
                UpdateConnectButton();
                UpdateStatusPill(_connection != null ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
                if (!connected)
                {
                    HidePasswordReveal(true);
                    ClearStats();
                    ShowServerNameOnly();
                }
            });
        }

        private void OnCoreDied(object sender, string reason)
        {
            Dispatcher.Invoke(() =>
            {
                HidePasswordReveal(true);
                ClearStats();
                UpdateConnectButton();
                UpdateStatusPill(_connection != null ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
                ShowServerNameOnly();
            });
        }

        private void UpdateConnectButton()
        {
            bool connected = _connection != null && _connection.IsConnected;
            bool busy = _connection != null && _connection.IsBusy;
            DisplayStatus busyDisplay = _connection != null &&
                (_connection.CurrentDisplay == DisplayStatus.Connecting ||
                 _connection.CurrentDisplay == DisplayStatus.Authenticating)
                ? _connection.CurrentDisplay : DisplayStatus.Connecting;
            bool disconnecting = busy && connected && _connection != null &&
                _connection.CurrentDisplay == DisplayStatus.Disconnected;
            ConnectLabel.Text = disconnecting
                ? Strings.Get("status_disconn")
                : busy
                ? DisplayStatusLabels.Label(busyDisplay, Strings.IsPersian)
                : connected ? Strings.Get("tray_disconnect")
                : Strings.Get("tray_connect");
            ConnectButton.IsEnabled = !busy;
            // (Android 1.0.8 status card footer) The action is the
            // power icon + Connect / Disconnect word in orange on the
            // surface card in every state (the card never turns blue);
            // while busy the label shows the progress word and the
            // power icon gives way (Android shows a spinner there).
            ConnectPowerIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            ConnectLabel.Margin = new Thickness(busy ? 0 : 10, 0, 0, 0);
            bool hasServer = _state != null && _state.Servers != null && _state.Servers.Count > 0;
            ConnectButton.Opacity = hasServer || connected || busy ? 1 : 0.4;
            UpdateStatusCardTint(_connection != null ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
            if (_state != null) PaintHomeModeSwitch(_state.Settings != null && _state.Settings.IsVpnMode);
        }

        // (Android 1.0.8 ModeSegment) VPN | Proxy in the status-card
        // footer: the active segment filled (VPN = primary with
        // onPrimary text, Proxy = brand orange with onOrange text),
        // the inactive one plain muted text. Same path as the sidebar
        // selector and the tray (MainWindow.SwitchModeFromShellAsync).
        private void PaintHomeModeSwitch(bool vpn)
        {
            HomeModeVpnButton.Content = Strings.Get("mode_vpn");
            HomeModeProxyButton.Content = Strings.Get("mode_proxy");
            PaintHomeSegment(HomeModeVpnButton, vpn, "PrimaryBrush", "OnPrimaryBrush");
            PaintHomeSegment(HomeModeProxyButton, !vpn, "BrandOrange", "OnBrandOrange");
            bool busy = _connection != null && _connection.IsBusy;
            bool vpnUnavailable = _connection != null && _connection.VpnServiceAvailable == false;
            HomeModeVpnButton.IsEnabled = !busy && !vpnUnavailable;
            HomeModeProxyButton.IsEnabled = !busy;
        }

        private static void PaintHomeSegment(Button button, bool selected, string bgKey, string fgKey)
        {
            if (selected)
            {
                button.SetResourceReference(Control.BackgroundProperty, bgKey);
                button.SetResourceReference(Control.ForegroundProperty, fgKey);
            }
            else
            {
                button.Background = Brushes.Transparent;
                button.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
            }
        }

        private async void HomeModeButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            var main = Window.GetWindow(this) as MainWindow;
            if (main == null) return;
            ConnectionMode target = ConnectionModes.Parse(button.Tag as string);
            try { await main.SwitchModeFromShellAsync(target, false).ConfigureAwait(true); }
            catch (Exception ex) { AppState.Current.OnLog("ERROR: mode switch failed: " + ex.Message); }
            if (_state != null) UpdateModeUi(_state.Settings);
        }

        private void ClearStats()
        {
            _displayedRttMs = 0;
            _rttUpdatedAtUtc = DateTime.MinValue;
            SetEmpty(DownNumber, DownUnit); SetEmpty(UpNumber, UpUnit); SetEmpty(RttNumber, RttUnit);
            SetEmpty(SessionNumber, SessionUnit); SetEmpty(TodayNumber, TodayUnit); SetEmpty(MonthNumber, MonthUnit);
            ResolversText.Text = "—"; UptimeText.Text = "—"; StreamsText.Text = "—";
            UpdateUsageCards();
            UpdateQualityBar();
        }

        // Today / this month come from the usage store (every DNS
        // byte, Android 1.0.8), so they stay visible while
        // disconnected; nothing used yet shows a dash.
        private void UpdateUsageCards()
        {
            UsageRecorder usage = _state != null ? _state.Usage : null;
            long today = usage != null ? usage.TodayTotal : 0;
            long month = usage != null ? usage.MonthTotal : 0;
            if (today > 0) SetValue(TodayNumber, TodayUnit, today, perSecond: false);
            else SetEmpty(TodayNumber, TodayUnit);
            if (month > 0) SetValue(MonthNumber, MonthUnit, month, perSecond: false);
            else SetEmpty(MonthNumber, MonthUnit);
        }

        private static void SetEmpty(Run number, Run unit)
        {
            number.Text = "—";
            unit.Text = string.Empty;
        }

        // Five-segment quality bar (Android QualityStatCard): lit
        // segments from the 0-100 score — >=80: 5, >=60: 4, >=40: 3,
        // >=20: 2, else 1. No shield icon (WPF never shows one), no
        // word, no number — the bar alone shows the quality.
        // Android shows "—" when !isConnected || score < 0; here the
        // bar appears only once the connection is established
        // (Proxy ready or a degraded established state) with a live
        // score. Disconnected / connecting / authenticating, and
        // score -1 (no live verified path), show "—" like the other
        // stat cards — in both themes and both languages. The
        // container height is fixed, so the card never jumps.
        private void UpdateQualityBar()
        {
            int score = _connection != null ? _connection.QualityScore : -1;
            DisplayStatus display = _connection != null
                ? _connection.CurrentDisplay : DisplayStatus.Disconnected;
            bool established = _connection != null && _connection.IsConnected &&
                display != DisplayStatus.Disconnected &&
                display != DisplayStatus.Connecting &&
                display != DisplayStatus.Authenticating;
            if (!established || score < 0)
            {
                QualityBar.Visibility = Visibility.Collapsed;
                QualityEmptyText.Visibility = Visibility.Visible;
                return;
            }
            QualityBar.Visibility = Visibility.Visible;
            QualityEmptyText.Visibility = Visibility.Collapsed;
            int lit = score >= 80 ? 5 : score >= 60 ? 4 : score >= 40 ? 3 : score >= 20 ? 2 : 1;
            Border[] segs = { QualitySeg0, QualitySeg1, QualitySeg2, QualitySeg3, QualitySeg4 };
            Brush onBrush = (Brush)FindResource("BrandOrange");
            Brush offBrush = (Brush)FindResource("SurfaceVariantBrush");
            for (int i = 0; i < segs.Length; i++) segs[i].Background = i < lit ? onBrush : offBrush;
        }

        // ---- Status ----

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            Dispatcher.Invoke(() => ApplyStatus(status));
        }

        private void ApplyStatus(ControlApiClient.StatusInfo status)
        {
            DisplayStatus display = _connection.CurrentDisplay;
            UpdateStatusPill(display);
            // The session server, not the selected one: after an
            // Auto-switch move they differ, and Home must show the
            // server actually carrying the tunnel (ShownServerName).
            if (status.Connected && !string.IsNullOrWhiteSpace(status.ServerIP))
            {
                // (Android 1.0.8 HomeScreen) The name on its own row;
                // under it one soft chip: the country's full name in
                // the app language (SemiBold), a muted dot, then the
                // IP muted and left-to-right. No country: the IP alone.
                ServerText.Text = ShownServerName();
                string country = CountryNames.FullName(status.ServerCountry);
                bool hasCountry = !string.IsNullOrEmpty(country);
                CountryText.Text = hasCountry ? country : string.Empty;
                CountryText.Visibility = hasCountry ? Visibility.Visible : Visibility.Collapsed;
                CountryDot.Visibility = hasCountry ? Visibility.Visible : Visibility.Collapsed;
                IpText.Text = status.ServerIP;
                IpChip.Visibility = Visibility.Visible;
            }
            else
            {
                // Disconnected/connecting (or IP not known yet): name
                // only, like Android — never the zone, and no stale
                // IP/country left over from a previous connection.
                ShowServerNameOnly();
            }
            if (!status.Connected)
            {
                // Disconnected: every card dashes, never a stale
                // 0 ms / 0-of-total from a one-off status fetch.
                ClearStats();
                return;
            }
            if (display.IsProblem())
            {
                SetEmpty(DownNumber, DownUnit); SetEmpty(UpNumber, UpUnit);
            }
            else
            {
                // Instant speed (bytes/s), computed by
                // ConnectionService from the wire-counter delta on
                // each 1 s poll — not the cumulative volume. The
                // session volume lives in the Session total card.
                SetValue(DownNumber, DownUnit, (long)Math.Round(_connection.DownRate), perSecond: true);
                SetValue(UpNumber, UpUnit, (long)Math.Round(_connection.UpRate), perSecond: true);
            }
            // Latency like Android: first value right after
            // connect, then refresh at most every 30 s and hold
            // the displayed number between refreshes (no 1 s
            // jitter). A missing sample keeps the last value,
            // like Android's liveLatencyMs; disconnected dashes
            // via ClearStats above.
            if (status.RttMs > 0 &&
                (_displayedRttMs <= 0 ||
                 DateTime.UtcNow - _rttUpdatedAtUtc >= TimeSpan.FromSeconds(30)))
            {
                _displayedRttMs = status.RttMs;
                _rttUpdatedAtUtc = DateTime.UtcNow;
            }
            if (_displayedRttMs > 0)
            {
                RttNumber.Text = Strings.FaNum(_displayedRttMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
                RttUnit.Text = " ms";
            }
            else SetEmpty(RttNumber, RttUnit);
            ResolversText.Text = Strings.FaNum(status.HealthyResolvers + " / " + status.TotalResolvers);
            UpdateQualityBar();
            // Session / today / month count every DNS byte the
            // network carried (raw counters), like Android 1.0.8; the
            // speed cards above stay payload.
            long session = _state.Usage != null ? _state.Usage.SessionTotal : 0;
            if (session <= 0)
            {
                bool raw = status.RawUp > 0 || status.RawDown > 0;
                session = (long)(raw ? status.RawDown + status.RawUp : status.WireDown + status.WireUp);
            }
            SetValue(SessionNumber, SessionUnit, session, perSecond: false);
            UptimeText.Text = Strings.FaNum(FormatDuration(TimeSpan.FromMilliseconds(status.UptimeMs)));
            StreamsText.Text = Strings.FaNum(status.ActiveStreams.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Today / month: calendar buckets kept by UsageRecorder.
            UpdateUsageCards();
        }

        // The connected server while a session runs (an Auto switch
        // may have moved to another saved server), else the selected.
        private string ShownServerName()
        {
            StoredServer shown = _connection != null && _connection.IsConnected && _connection.CurrentServer != null
                ? _connection.CurrentServer
                : _state != null ? _state.SelectedServer : null;
            return shown != null ? (shown.Name ?? string.Empty) : string.Empty;
        }

        // ---- Connect / Disconnect ----

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            HidePasswordReveal();
            try
            {
            if (_connection.IsConnected)
            {
                ConnectButton.IsEnabled = false;
                await _state.DisconnectAsync().ConfigureAwait(false);
                Dispatcher.Invoke(() => UpdateConnectButton());
                return;
            }
            var server = _state.SelectedServer;
            if (server == null)
            {
                Toast.Show(Strings.Get("no_server"));
                return;
            }
            ConnectButton.IsEnabled = false;
            // Manual connect goes through AppState: Fastest tests
            // every server first when it is on, the failover policy
            // resets on the chosen server, and with Auto switch on a
            // failed connect moves on to the next server.
            bool ok = await _state.ConnectAsync().ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                if (!ok) ConnectButton.IsEnabled = true;
                UpdateConnectButton();
                if (!ok && !string.IsNullOrEmpty(_connection.LastErrorKey))
                    Toast.Show(Strings.Get(_connection.LastErrorKey));
                else if (ok && _connection.KillSwitchHolding)
                    Toast.Show(Strings.Get("vpn_release_failed"));
            });
            }
            catch (Exception ex)
            {
                _state.OnLog("ERROR: connect/disconnect failed: " + ex.Message);
                Dispatcher.Invoke(() => { ConnectButton.IsEnabled = true; UpdateConnectButton(); });
            }
        }

        private void AddServerButton_Click(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this) as MainWindow;
            if (window != null) window.ShowPage("servers");
        }

        // ---- Proxy credentials ----

        private void CredsSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingCredsSwitch) return;
            _state.Settings.CredsVisible = CredsSwitch.IsChecked == true;
            _state.SaveSettings();
            Refresh();
        }

        private void CredsBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_syncingCreds) return;
            _credsDirty = true;
            InlineError.Clear(CredsErrorText);
            CredsSaveButton.IsEnabled = _state != null && _state.Settings.ProxyAuthEnabled;
        }

        private void CredsBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_syncingCreds || _syncingPasswordReveal) return;
            _credsDirty = true;
            InlineError.Clear(CredsErrorText);
            CredsSaveButton.IsEnabled = _state != null && _state.Settings.ProxyAuthEnabled;
        }

        // Show/Hide reveals the password in the same field (a
        // plain TextBox occupying the PasswordBox's exact slot —
        // PasswordBox itself has no reveal). No dialog. Typing a
        // new password is dotted by default; after Show it stays
        // visible while this field keeps keyboard focus, so the
        // user can verify every character they type. It hides as
        // soon as focus moves elsewhere. The one exception is the
        // Hide button itself: focus may move there so it can be
        // pressed, and a 30-second safety timer hides the password
        // if the user then goes idle. Pressing Hide, leaving the
        // page, a refresh, disconnecting, core death, or turning
        // auth off also put the dots back and clear the plain-text
        // copy. Auth off disables Show.
        private void PassEyeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_passwordRevealed)
            {
                HidePasswordReveal();
                return;
            }
            if (_state == null || !_state.Settings.ProxyAuthEnabled) return;
            _syncingPasswordReveal = true;
            try { ProxyPassTextBox.Text = ProxyPassBox.Password ?? string.Empty; }
            finally { _syncingPasswordReveal = false; }
            ProxyPassBox.Visibility = Visibility.Collapsed;
            ProxyPassTextBox.Visibility = Visibility.Visible;
            _passwordRevealed = true;
            PassEyeButton.Content = Strings.Get("hide");
            A11y.Label(PassEyeButton, Strings.Get("a11y_hide_password"));
            _passwordRevealSafetyTimer.Stop();
            ProxyPassTextBox.Focus();
            ProxyPassTextBox.CaretIndex = ProxyPassTextBox.Text.Length;
            // Focus normally lands in the revealed field, where there
            // is deliberately no time limit. If it somehow does not,
            // the safety timer still bounds the exposure.
            if (!ProxyPassTextBox.IsKeyboardFocusWithin)
                _passwordRevealSafetyTimer.Start();
        }

        private void ProxyPassTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // Back in the field: editing may continue without a
            // time limit until focus leaves again.
            _passwordRevealSafetyTimer.Stop();
        }

        private void PasswordReveal_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!_passwordRevealed) return;
            if (e.NewFocus == ProxyPassTextBox)
            {
                _passwordRevealSafetyTimer.Stop();
                return;
            }
            if (e.NewFocus == PassEyeButton)
            {
                // Let the user press Hide. If they instead go idle
                // with focus on that button, hide after 30 seconds.
                _passwordRevealSafetyTimer.Stop();
                _passwordRevealSafetyTimer.Start();
                return;
            }
            HidePasswordReveal();
        }

        private void HidePasswordReveal(bool restoreFocus = false)
        {
            _passwordRevealSafetyTimer.Stop();
            if (!_passwordRevealed) return;
            bool hadFocus = ProxyPassTextBox.IsKeyboardFocusWithin;
            _syncingPasswordReveal = true;
            try
            {
                // Keep any unsaved edit made while revealed.
                ProxyPassBox.Password = ProxyPassTextBox.Text ?? string.Empty;
                ProxyPassTextBox.Clear();
            }
            finally { _syncingPasswordReveal = false; }
            ProxyPassTextBox.Visibility = Visibility.Collapsed;
            ProxyPassBox.Visibility = Visibility.Visible;
            _passwordRevealed = false;
            PassEyeButton.Content = Strings.Get("show");
            A11y.Label(PassEyeButton, Strings.Get("a11y_show_password"));
            if (restoreFocus && hadFocus && IsVisible) ProxyPassBox.Focus();
        }

        private void ProxyPassTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_syncingPasswordReveal || !_passwordRevealed) return;
            _passwordRevealSafetyTimer.Stop();
            _syncingPasswordReveal = true;
            try { ProxyPassBox.Password = ProxyPassTextBox.Text ?? string.Empty; }
            finally { _syncingPasswordReveal = false; }
            _credsDirty = true;
            InlineError.Clear(CredsErrorText);
            CredsSaveButton.IsEnabled = _state != null && _state.Settings.ProxyAuthEnabled;
        }

        private void CredsSaveButton_Click(object sender, RoutedEventArgs e)
        {
            string user = ProxyUserBox.Text.Trim();
            string pass = _passwordRevealed ? ProxyPassTextBox.Text : ProxyPassBox.Password;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                InlineError.Show(CredsErrorText, Strings.Get("cred_empty"));
                if (string.IsNullOrWhiteSpace(user)) ProxyUserBox.Focus();
                else if (_passwordRevealed) ProxyPassTextBox.Focus();
                else ProxyPassBox.Focus();
                return;
            }
            HidePasswordReveal();
            _state.Settings.ProxyUser = user;
            _state.Settings.ProxyPassword = pass; // DPAPI-encrypted on save.
            if (!_state.SaveSettings())
            {
                Toast.Show(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
                return;
            }
            _credsDirty = false;
            CredsSaveButton.IsEnabled = false;
            InlineError.Clear(CredsErrorText);
            InlineError.Clear(TgProxyErrorText);
            Toast.ShowKey("toast_saved");
            _state.OnLog("Proxy credentials saved (DPAPI). They apply on the next connect.");
        }

        private void CopySocksButton_Click(object sender, RoutedEventArgs e)
        {
            ClipboardSafe.TryCopy("socks5://127.0.0.1:" + _state.Settings.SocksPort);
        }

        private void CopyHttpButton_Click(object sender, RoutedEventArgs e)
        {
            ClipboardSafe.TryCopy("http://127.0.0.1:" + _state.Settings.HttpPort);
        }

        // ---- System proxy + Telegram proxy ----

        private void SystemProxyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state.Settings.IsVpnMode) return;
            // While disconnected, only store the preference:
            // pointing WinINet at a dead proxy breaks browsers
            // until the next connect. It applies on connect.
            if (!_connection.IsConnected)
            {
                bool want = !_state.Settings.SystemProxy;
                _state.Settings.SystemProxy = want;
                _connection.SystemProxyPreference = want;
                _state.SaveSettings();
                SystemProxyButton.Content = want
                    ? Strings.Get("sysproxy_restore") : Strings.Get("sysproxy_set");
                Toast.ShowKey("sysproxy_next");
                return;
            }
            bool enable = !_connection.SystemProxyOn;
            bool ok = _connection.SetSystemProxy(enable, _state.Settings.HttpPort);
            if (!ok) Toast.ShowKey("sysproxy_fail");
            if (ok)
            {
                // Persist the preference: it is restored when
                // Proxy mode connects again after VPN mode (where
                // the physical system proxy is forced off).
                _state.Settings.SystemProxy = enable;
                _connection.SystemProxyPreference = enable;
                _state.SaveSettings();
                SystemProxyButton.Content = _connection.SystemProxyOn ? Strings.Get("sysproxy_restore") : Strings.Get("sysproxy_set");
            }
        }

        // Telegram proxy: build the standard tg:// SOCKS5 link from
        // the SAVED credentials and, after one confirmation, hand it
        // to the local Telegram app via the shell. The link is never
        // copied, logged, or sent anywhere else; the confirmation
        // never shows the password.
        private void TelegramProxyButton_Click(object sender, RoutedEventArgs e)
        {
            var settings = _state.Settings;
            if (!_connection.IsConnected) Toast.ShowKey("tgproxy_disconnected");
            // Unsaved credential edits must not silently send the
            // stale saved values to Telegram.
            if (settings.ProxyAuthEnabled && _credsDirty)
            {
                InlineError.Show(TgProxyErrorText, Strings.Get("tgproxy_save_first"));
                return;
            }
            string port = settings.SocksPort.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            string link = "tg://socks?server=127.0.0.1&port=" + port;
            if (settings.ProxyAuthEnabled)
            {
                link += "&user=" + Uri.EscapeDataString(settings.ProxyUser ?? string.Empty)
                      + "&pass=" + Uri.EscapeDataString(settings.ProxyPassword ?? string.Empty);
            }
            // Phone QR: the same standard link with the LAN IP
            // (127.0.0.1 is useless on a phone). Only while LAN is on
            // and a LAN address exists; otherwise the dialog shows a
            // note instead of a QR that could not work.
            string qrLink = null;
            if (settings.Lan)
            {
                var addresses = LanAddresses.Get();
                if (addresses.Count > 0)
                {
                    qrLink = "tg://socks?server=" + addresses[0].Value + "&port=" + port;
                    if (settings.ProxyAuthEnabled)
                    {
                        qrLink += "&user=" + Uri.EscapeDataString(settings.ProxyUser ?? string.Empty)
                                + "&pass=" + Uri.EscapeDataString(settings.ProxyPassword ?? string.Empty);
                    }
                }
            }
            // Warn before opening tg://: if the running Telegram
            // is a different install than the registered handler,
            // the link opens a fresh logged-out instance. The
            // dialog always carries the logged-out warning and
            // the manual alternative; the registry and Telegram's
            // data are never modified, and the password only ever
            // travels in the local tg:// link / QR, never in an
            // https link or a log.
            TelegramHandler.CheckResult handler = TelegramHandler.Check();
            var confirm = new UnbarWindows.Dialogs.TelegramProxyDialog(
                port, qrLink, handler.Mismatch)
            {
                Owner = Window.GetWindow(this)
            };
            if (confirm.ShowDialog() != true) return;
            if (confirm.ResultChoice ==
                UnbarWindows.Dialogs.TelegramProxyDialog.Choice.Manual)
            {
                MessageBox.Show(
                    Strings.F("tgproxy_manual_body", "port", port),
                    Strings.Get("tgproxy_manual_title"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
            }
            catch (Exception)
            {
                MessageBox.Show(Strings.Get("tgproxy_open_fail"),
                    "Unbar — " + Strings.Get("tgproxy_set"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ---- Scan (compact Home card) ----

        // Preview .chip states, same as Settings: selected is solid
        // brand orange; unselected is transparent with an outline
        // border and theme text. Scan mode chips carry no checkmark;
        // selection shows by colour alone, so the label (and chip
        // width) never changes. Brushes resolve at paint time, so
        // ThemeChanged repaints (see constructor).
        // (Android 1.0.8 SettingsScreen TransportSegment) UDP chosen
        // = primary with onPrimary text (the same blue as VPN mode),
        // UDP + TCP chosen = brand orange with onOrange text; the
        // unselected chip is transparent with an outline.
        private void PaintScanChip(Button chip, bool selected, bool udp)
        {
            string fill = udp ? "PrimaryBrush" : "BrandOrange";
            string onFill = udp ? "OnPrimaryBrush" : "OnBrandOrange";
            if (selected)
            {
                chip.SetResourceReference(Control.BackgroundProperty, fill);
                chip.SetResourceReference(Control.BorderBrushProperty, fill);
                chip.SetResourceReference(Control.ForegroundProperty, onFill);
            }
            else
            {
                chip.Background = Brushes.Transparent;
                chip.SetResourceReference(Control.BorderBrushProperty, "OutlineBrush");
                chip.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            }
            string label = chip.Content as string ?? string.Empty;
            if (label.StartsWith("✓ ", StringComparison.Ordinal)) chip.Content = label.Substring(2);
        }

        private void UpdateScanChips()
        {
            if (_state == null) return;
            bool udp = !string.Equals(_state.Settings.ScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
            PaintScanChip(ScanUdpChip, udp, true);
            PaintScanChip(ScanUdpTcpChip, !udp, false);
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

        // One Scan / Stop button (Android 1.0.8-beta2, no Pause). The
        // scan itself is the shared ScanTracker, so a scan started in
        // Settings shows here and the other way round.
        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            ScanTracker tracker = _state == null ? null : _state.Scans;
            if (tracker == null) return;
            if (tracker.Running)
            {
                ScanButton.IsEnabled = false;
                try { await tracker.StopAsync(); }
                finally { ScanButton.IsEnabled = true; RenderScan(); }
                return;
            }
            StoredServer server = _state.SelectedServer;
            if (server == null)
            {
                Toast.Show(Strings.Get("scan_no_server"));
                return;
            }
            if (tracker.Busy) return;
            await tracker.StartAsync(server);
            RenderScan();
        }

        private void OnScanChanged(object sender, EventArgs e)
        {
            if (_loaded) RenderScan();
        }

        // Paints the card from the tracker: the running scan (any
        // list), else this list's finished scan, else nothing yet.
        private void RenderScan()
        {
            if (_state == null || _state.Scans == null) return;
            ScanTracker tracker = _state.Scans;
            string key = ResolverLists.PoolKey(_state.Settings);
            _scanRunning = tracker.Running;
            ScanButton.Content = Strings.Get(_scanRunning ? "scan_stop" : "scan_btn");
            ScanButton.Style = (Style)FindResource(_scanRunning ? "OutlineButton" : "PrimaryButton");
            ScanButton.IsEnabled = !tracker.Starting && !(tracker.Running && tracker.StopRequested);
            ScanUdpChip.Visibility = _scanRunning ? Visibility.Collapsed : Visibility.Visible;
            ScanUdpTcpChip.Visibility = _scanRunning ? Visibility.Collapsed : Visibility.Visible;
            ScanOverText.Visibility = _scanRunning ? Visibility.Visible : Visibility.Collapsed;
            if (_scanRunning)
            {
                bool tcp = string.Equals(tracker.RunningScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
                ScanOverText.Text = Strings.F("scan_running_over", "v", tcp ? "UDP + TCP" : "UDP");
                _lastScan = tracker.Live ?? new ControlApiClient.ScanInfo { Running = true, Stage = 1 };
                ScanStatusText.Text = ScanStageText(_lastScan);
            }
            else
            {
                CompletedScan done = tracker.CompletedFor(key);
                _lastScan = done == null
                    ? new ControlApiClient.ScanInfo()
                    : new ControlApiClient.ScanInfo
                    {
                        Done = true,
                        Stage = 3,
                        Tested = done.Tested,
                        Total = done.Total,
                        RespondingResolvers = done.Responding,
                        ScanVerifiedCount = done.Verified
                    };
                ScanStatusText.Text = tracker.StatusFor(key) ?? string.Empty;
            }
            UpdateScanChips();
            UpdateScanStepper();
        }

        // "1. DNS + RTT screening — Scanned: x / y · Responding: n",
        // then "2. ... — Verified: n", then "3. ... — Saved: n".
        private static string ScanStageText(ControlApiClient.ScanInfo scan)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            string stage = Strings.Get(scan.Stage <= 1 ? "scan_s1" : scan.Stage == 2 ? "scan_s2" : "scan_s3");
            string counts;
            if (scan.Stage <= 1)
            {
                counts = scan.Total > 0
                    ? Strings.F("st_scanned", "x", Strings.FaNum(scan.Tested.ToString(inv)), "y", Strings.FaNum(scan.Total.ToString(inv)))
                      + " · " + Strings.F("st_responding", "n", Strings.FaNum(scan.RespondingResolvers.ToString(inv)))
                    : Strings.F("st_responding", "n", Strings.FaNum(scan.RespondingResolvers.ToString(inv)));
            }
            else if (scan.Stage == 2)
            {
                counts = Strings.F("st_verified", "n", Strings.FaNum(scan.ScanVerifiedCount.ToString(inv)));
            }
            else
            {
                counts = Strings.F("st_saved", "n", Strings.FaNum(scan.ScanVerifiedCount.ToString(inv)));
            }
            return stage + " — " + counts;
        }

        // ---- Scan stepper (Android 1.0.6-beta13 "filling line") ----

        private enum StepState { Pending, Active, Done }

        // Stage states as Android's ScanResolversCard: stage 1 is done
        // once tested reaches total (or the core moved on to stage 2),
        // stage 2 is active while stage 1 is done and the scan still
        // runs, all three are done once the scan completed. All
        // pending before any scan.
        private void UpdateScanStepper()
        {
            ControlApiClient.ScanInfo scan = _lastScan ?? new ControlApiClient.ScanInfo();
            bool running = _scanRunning;
            bool completed = !running && (scan.Done || scan.Tested > 0 ||
                scan.RespondingResolvers > 0 || scan.ScanVerifiedCount > 0);
            bool stage1Done = completed ||
                (scan.Total > 0 && scan.Tested >= scan.Total) ||
                (running && scan.Stage >= 2);
            StepState s1 = stage1Done ? StepState.Done : running ? StepState.Active : StepState.Pending;
            StepState s2 = completed ? StepState.Done : (stage1Done && running) ? StepState.Active : StepState.Pending;
            StepState s3 = completed ? StepState.Done : StepState.Pending;
            PaintStepNode(ScanNode1Halo, ScanNode1Ring, ScanNode1Dot, ScanNode1Check, s1);
            PaintStepNode(ScanNode2Halo, ScanNode2Ring, ScanNode2Dot, ScanNode2Check, s2);
            PaintStepNode(ScanNode3Halo, ScanNode3Ring, ScanNode3Dot, ScanNode3Check, s3);

            double fill1 = stage1Done ? 1.0
                : running && scan.Total > 0 ? Math.Max(0.0, Math.Min(1.0, (double)scan.Tested / scan.Total))
                : 0.0;
            ScanLine1Scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(fill1, TimeSpan.FromMilliseconds(300)));
            ScanLine2Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ScanLine2Scale.ScaleX = s3 == StepState.Done ? 1.0 : 0.0;

            bool slide = s2 == StepState.Active;
            ScanLine2Segment.Visibility = slide ? Visibility.Visible : Visibility.Collapsed;
            if (slide && !_slideTimer.IsEnabled)
            {
                _slideWatch.Restart();
                _slideTimer.Start();
                MoveScanSlide();
            }
            else if (!slide && _slideTimer.IsEnabled)
            {
                _slideTimer.Stop();
                _slideWatch.Reset();
            }
        }

        // A soft orange segment, 35 % of the line, sliding from the
        // start side to the end every 1.2 s (FlowDirection mirrors it
        // in RTL).
        private void MoveScanSlide()
        {
            double w = ScanLine2.ActualWidth;
            if (w <= 0) return;
            double len = w * 0.35;
            ScanLine2Segment.Width = len;
            double t = (_slideWatch.ElapsedMilliseconds % 1200) / 1200.0;
            ScanLine2Slide.X = -len + (w + len) * t;
        }

        // Pending = hollow grey ring; active = orange ring with an
        // orange centre dot on a soft orange halo; done = filled
        // orange with a check. Brushes are resource references, so
        // theme and custom colour changes follow.
        private static void PaintStepNode(Ellipse halo, Ellipse ring, Ellipse dot, Path check, StepState state)
        {
            halo.Visibility = state == StepState.Active ? Visibility.Visible : Visibility.Collapsed;
            dot.Visibility = state == StepState.Active ? Visibility.Visible : Visibility.Collapsed;
            check.Visibility = state == StepState.Done ? Visibility.Visible : Visibility.Collapsed;
            switch (state)
            {
                case StepState.Done:
                    ring.Width = 16; ring.Height = 16;
                    ring.SetResourceReference(Shape.FillProperty, "BrandOrange");
                    ring.SetResourceReference(Shape.StrokeProperty, "BrandOrange");
                    ring.StrokeThickness = 0;
                    break;
                case StepState.Active:
                    ring.Width = 13; ring.Height = 13;
                    ring.SetResourceReference(Shape.FillProperty, "SurfaceBrush");
                    ring.SetResourceReference(Shape.StrokeProperty, "BrandOrange");
                    ring.StrokeThickness = 2.5;
                    break;
                default:
                    ring.Width = 16; ring.Height = 16;
                    ring.SetResourceReference(Shape.FillProperty, "SurfaceBrush");
                    ring.SetResourceReference(Shape.StrokeProperty, "SurfaceVariantBrush");
                    ring.StrokeThickness = 2;
                    break;
            }
        }

        // ---- Helpers ----

        // Splits a byte count into a large number + a small unit,
        // mirroring the preview's fmtBytes magnitudes (B < 1 KB <
        // 1 MB < 1 GB, one decimal above bytes). The number goes
        // through Strings.FaNum (Persian digits in FA); the unit
        // stays Latin, as in the preview ("123 ms", "1.2 KB/s").
        private static void SplitBytes(long bytes, out string number, out string unit)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            if (bytes < 0) { number = "—"; unit = string.Empty; return; }
            if (bytes < 1024) { number = Strings.FaNum(bytes.ToString(inv)); unit = " B"; return; }
            if (bytes < 1024 * 1024) { number = Strings.FaNum((bytes / 1024.0).ToString("F1", inv)); unit = " KB"; return; }
            if (bytes < 1024L * 1024 * 1024) { number = Strings.FaNum((bytes / 1048576.0).ToString("F1", inv)); unit = " MB"; return; }
            number = Strings.FaNum((bytes / 1073741824.0).ToString("F1", inv)); unit = " GB";
        }

        private static void SetValue(Run number, Run unit, long bytes, bool perSecond)
        {
            string n, u;
            SplitBytes(bytes, out n, out u);
            number.Text = n;
            unit.Text = string.IsNullOrEmpty(u) ? string.Empty : u + (perSecond ? "/s" : string.Empty);
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span < TimeSpan.Zero) return "—";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:D2}:{1:D2}:{2:D2}", (int)span.TotalHours, span.Minutes, span.Seconds);
        }
    }
}
