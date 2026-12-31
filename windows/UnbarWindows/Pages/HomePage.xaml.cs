using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // Home page (preview: densified, no scroll at 1000x650).
    // Status bar + no-server prompt + local proxy card + action buttons
    // + stat tiles + scan card. The honest status pill is fed
    // by ConnectionService (DisplayStatusTracker); the stats come from
    // /v1/status on the 1 s poll. The scan card shows the shared
    // Android scan flow (chips, main-colour Scan/Stop pill,
    // filling-line stepper, stage names + counts, progress +
    // percent); the saved-resolvers frame lives in Settings.
    public partial class HomePage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private ConnectionService _connection;
        // Mirrors AppState.Scans (the shared ScanTracker).
        private bool _scanRunning;
        // Last scan status (live or this list's finished scan); drives
        // the stepper.
        private ControlApiClient.ScanInfo _lastScan = new ControlApiClient.ScanInfo();
        private string _announcedStatus;
        private string _announcedReason;
        private string _announcedServerStatus;
        private bool? _announcedProxyRunning;
        private bool? _announcedVpnRunning;
        private bool _announcedConnecting;
        private string _announcedScanStatus;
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
        private readonly PasswordReveal _passwordReveal;
        // Android latency cadence (TunnelManager): measured once
        // right after connect, then re-measured every 30 s — the
        // displayed value is held between measurements instead of
        // changing on every 1 s stats tick. Other cards stay 1 s.
        private long _displayedRttMs;
        private DateTime _rttUpdatedAtUtc = DateTime.MinValue;
        // (Android HomeScreen) The status card is surface in
        // every state; only a sustained problem marks it: neutral surface-variant
        // composited over the surface (statusColor in HomeScreen.kt).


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
            _slideTimer.Tick += (sender, args) => MoveScanSlide();
            _passwordReveal = new PasswordReveal(ProxyPassBox, ProxyPassTextBox,
                PassEyeButton, () => _state != null && _state.Settings.ProxyAuthEnabled, () => IsVisible);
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
            // With Share LAN on, Home shows the address other
            // devices actually use (best LAN adapter first, as in
            // Settings); loopback otherwise, and as the fallback
            // when no LAN address exists yet.
            string proxyHost = "127.0.0.1";
            if (settings.Lan)
            {
                var addresses = LanAddresses.Get();
                if (addresses.Count > 0) proxyHost = addresses[0].Value;
            }
            SocksAddrBox.Text = "socks5://" + proxyHost + ":" + settings.SocksPort;
            HttpAddrBox.Text = "http://" + proxyHost + ":" + settings.HttpPort;
            PaintProxyState(IsProxyRunning());
            UpdateModeUi(settings);
            // Static labels (re-applied on every language change).
            NoServerText.Text = Strings.Get("no_server");
            NoServerAddButton.Content = Strings.Get("add_server_t");
            ProxyCardTitle.Text = Strings.Get("proxy_card");
            CredsSwitch.Content = Strings.Get("creds_show");
            ProxyUserLabel.Text = Strings.Get("proxy_user");
            ProxyPassLabel.Text = Strings.Get("proxy_pass");
            A11y.Name(ProxyUserBox, Strings.Get("proxy_user"));
            A11y.Name(ProxyPassBox, Strings.Get("proxy_pass"));
            A11y.Name(ProxyPassTextBox, Strings.Get("proxy_pass"));
            CredsSaveButton.Content = Strings.Get("save");
            _passwordReveal.RefreshLabel();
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
            ShareQrButton.Content = Strings.Get("share_qr_button");
            A11y.Label(ShareQrButton, Strings.Get("share_qr_title"));
            SystemProxyButton.Content = _connection != null && _connection.SystemProxyOn
                ? Strings.Get("sysproxy_restore") : Strings.Get("sysproxy_set");
            ScanCardTitle.Text = Strings.Get("resolvers_title");
            // Fixed scan stage names; only their counts change.
            ScanStage1Name.Text = Strings.Get("scan_s1");
            ScanStage2Name.Text = Strings.Get("scan_s2");
            ScanStage3Name.Text = Strings.Get("scan_s3");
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
            RefreshPsiphonHome();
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
            // (Android StatusPill) Solid brand colours:
            // Protected = primary, attention = accent, both with
            // white-or-black on-colour text; grey = surfaceVariant
            // with the muted text. No outline.
            // The status tag is always on the card (Disconnected /
            // Connecting / Protected / Protected + Proxy ready /
            // problem); it is never collapsed, only recoloured.
            StatusPill.Visibility = Visibility.Visible;
            string statusLabel = DisplayStatusLabels.Label(display, Strings.IsPersian);
            StatusPillText.Text = statusLabel;
            if (_announcedStatus != statusLabel)
            {
                _announcedStatus = statusLabel;
                A11y.Announce(StatusPillText);
            }
            A11y.Help(ConnectButton, statusLabel);
            // Proxy mode healthy: also show the server status
            // (Protected, primary) beside Proxy ready (accent),
            // like VPN mode shows Protected. Every other state
            // already carries the server status in the one tag
            // (Authenticating / Server not responding / Blocked /
            // Reconnecting), so no second pill there.
            bool proxyHealthy = display == DisplayStatus.ProxyReady;
            ServerStatusPill.Visibility = proxyHealthy
                ? Visibility.Visible : Visibility.Collapsed;
            if (proxyHealthy)
            {
                ServerStatusPillText.Text = DisplayStatusLabels.Label(
                    DisplayStatus.Protected, Strings.IsPersian);
                if (_announcedServerStatus != ServerStatusPillText.Text)
                {
                    _announcedServerStatus = ServerStatusPillText.Text;
                    A11y.Announce(ServerStatusPillText);
                }
            }
            else _announcedServerStatus = null;
            switch (display.GetTone())
            {
                case DisplayStatusTone.Blue:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "PrimaryBrush");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "OnPrimaryBrush");
                    break;
                case DisplayStatusTone.Orange:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
                    break;
                default:
                    StatusPill.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                    StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    break;
            }
            StatusPill.BorderThickness = new Thickness(0);
            UpdateStatusCardTint(display);
        }

        // A sustained problem (Blocked / NotAnswering) puts the
        // card on the neutral surface-variant and the footer
        // action turns onSurface; every other state — including
        // transitional Reconnecting and any connect/disconnect/
        // switch in flight — is the plain surface with a solid
        // logo-orange footer, so a normal transition never
        // flashes the card and back. No pale-orange tint
        // (Android 1.1.1: only the logo colours).
        private void UpdateStatusCardTint(DisplayStatus display)
        {
            bool problem = _connection != null && _connection.IsConnected &&
                !_connection.IsBusy && display.TintsStatusCard();
            if (problem)
            {
                StatusBar.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                ConnectButton.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            }
            else
            {
                StatusBar.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                ConnectButton.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            }
        }

        // Name only (disconnected, connecting, no live IP yet): like
        // Android, no stale IP/country chip from an earlier session.
        private void ShowServerNameOnly()
        {
            ServerText.Text = ShownServerName();
            IpChip.Visibility = Visibility.Collapsed;
        }

        // True only when the core's live status says both user
        // listeners are up (Proxy mode, or VPN + Share LAN). Before
        // the first status poll of a fresh connect, the mode plus
        // the LAN setting decide — the listeners start before the
        // connection is reported up, so this cannot claim a proxy
        // that failed to bind (that connect fails instead).
        private bool IsProxyRunning()
        {
            if (_connection == null || !_connection.IsConnected) return false;
            var status = _connection.LastStatus;
            if (status != null && status.Connected &&
                string.Equals(status.Mode,
                    ConnectionModes.ToWire(_connection.ActiveMode),
                    StringComparison.OrdinalIgnoreCase))
                return status.SocksOn && status.HttpOn;
            return _connection.ActiveMode == ConnectionMode.Proxy ||
                (_state != null && _state.Settings != null && _state.Settings.Lan);
        }

        private bool HasLiveLanProxy()
        {
            var status = _connection != null ? _connection.LastStatus : null;
            return _connection != null && _connection.IsConnected &&
                status != null && status.Connected && status.Lan &&
                (status.SocksOn || status.HttpOn);
        }

        // Mode-aware Home: the status-bar badge (VPN blue /
        // Proxy orange); the VPN card in VPN mode, with the
        // local-proxy card beside it when Share LAN is on (or a
        // live LAN proxy from this session is still running after
        // the toggle was turned off — it applies next connect).
        // The system-proxy action is Proxy-mode only and stays
        // hidden in VPN mode; Device connection QR works in both.
        private void UpdateModeUi(AppSettings settings)
        {
            bool vpn = settings != null && settings.IsVpnMode;
            bool showProxy = !vpn || (settings != null && settings.Lan) ||
                HasLiveLanProxy();
            ProxyCard.Visibility = showProxy ? Visibility.Visible : Visibility.Collapsed;
            VpnCard.Visibility = vpn ? Visibility.Visible : Visibility.Collapsed;
            SystemProxyButton.Visibility = vpn
                ? Visibility.Collapsed : Visibility.Visible;
            ShareQrButton.Visibility = showProxy &&
                ((settings != null && settings.Lan) || HasLiveLanProxy())
                ? Visibility.Visible : Visibility.Collapsed;
            ShareQrButton.Margin = vpn
                ? new Thickness(0) : new Thickness(8, 0, 0, 0);
            VpnCardTitle.Text = Strings.Get("home_vpn_title");
            bool running = _connection != null && _connection.IsConnected &&
                _connection.ActiveMode == ConnectionMode.Vpn &&
                _connection.VpnVerified;
            VpnStateText.Text = Strings.Get(running ? "home_vpn_running" : "home_vpn_stopped");
            if (_announcedVpnRunning.HasValue &&
                _announcedVpnRunning.Value != running)
                A11y.Announce(VpnStateText);
            _announcedVpnRunning = running;
            VpnStatePill.SetResourceReference(Border.BackgroundProperty,
                running ? "PrimaryBrush" : "SurfaceVariantBrush");
            VpnStateText.SetResourceReference(TextBlock.ForegroundProperty,
                running ? "OnPrimaryBrush" : "TextBrush");
            VpnCardNote.Text = _connection != null &&
                _connection.VpnServiceAvailable == false
                ? Strings.Get("vpn_unavailable")
                : Strings.Get(showProxy && vpn
                    ? "home_vpn_lan_note" : "home_vpn_note");
            if (!showProxy) HidePasswordReveal(true);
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
                // Read the tracker's current state, not the
                // event's captured one: a poll can advance the
                // tracker while this event waits on the
                // dispatcher, and repainting the captured state
                // afterwards flashed the card (marked, then
                // white) with a state that was already over.
                display = _connection != null
                    ? _connection.CurrentDisplay : display;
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
                PaintProxyState(connected && IsProxyRunning());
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
            bool disconnecting = _connection != null && _connection.IsDisconnecting;
            bool connecting = busy && !disconnecting;
            // While connecting the footer stays enabled as
            // Disconnect (Android): pressing it cancels the
            // attempt (AppState/ConnectionService roll back
            // fail-closed). Only the disconnect teardown itself
            // disables it.
            ConnectLabel.Text = disconnecting
                ? Strings.Get("status_disconn")
                : connecting || connected ? Strings.Get("tray_disconnect")
                : Strings.Get("tray_connect");
            ConnectButton.IsEnabled = !disconnecting;
            A11y.Name(ConnectButton, ConnectLabel.Text);
            A11y.Help(ConnectButton, StatusPillText.Text);
            ConnectPowerIcon.Visibility = Visibility.Visible;
            ConnectLabel.Margin = new Thickness(10, 0, 0, 0);
            ConnectingRow.Visibility = connecting ? Visibility.Visible : Visibility.Collapsed;
            ConnectingText.Text = Strings.Get("status_establishing");
            if (connecting && !_announcedConnecting)
                A11y.Announce(ConnectingText);
            _announcedConnecting = connecting;
            bool hasServer = _state != null && _state.Servers != null && _state.Servers.Count > 0;
            ConnectButton.Opacity = hasServer || connected || busy ? 1 : 0.4;
            UpdateStatusReason();
            UpdateStatusCardTint(_connection != null ? _connection.CurrentDisplay : DisplayStatus.Disconnected);
        }

        // Kill-switch hold / last error reason inside the status
        // card too (the sidebar hold panel stays as it is).
        private void UpdateStatusReason()
        {
            string reason = null;
            if (_connection != null && _connection.KillSwitchHolding)
                reason = Strings.Get("vpn_hold_body");
            else if (_connection != null && !_connection.IsConnected &&
                     !_connection.IsBusy &&
                     !string.IsNullOrEmpty(_connection.LastErrorKey))
                reason = Strings.Get(_connection.LastErrorKey);
            StatusReasonText.Text = reason ?? string.Empty;
            StatusReasonText.Visibility = string.IsNullOrEmpty(reason)
                ? Visibility.Collapsed : Visibility.Visible;
            if (!string.IsNullOrEmpty(reason) && _announcedReason != reason)
            {
                _announcedReason = reason;
                A11y.Announce(StatusReasonText);
            }
            if (string.IsNullOrEmpty(reason)) _announcedReason = null;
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
        // byte, Android), so they stay visible while
        // disconnected; Today always shows its formatted value.
        private void UpdateUsageCards()
        {
            UsageRecorder usage = _state != null ? _state.Usage : null;
            long today = usage != null ? usage.TodayTotal : 0;
            long month = usage != null ? usage.MonthTotal : 0;
            // Today is always formatted, even at 0 (Android).
            SetValue(TodayNumber, TodayUnit, today, perSecond: false);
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
        private void PaintProxyState(bool running)
        {
            ProxyStateText.Text = Strings.Get(running ? "proxy_running" : "proxy_stopped");
            if (_announcedProxyRunning.HasValue &&
                _announcedProxyRunning.Value != running)
                A11y.Announce(ProxyStateText);
            _announcedProxyRunning = running;
            ProxyStatePill.SetResourceReference(Border.BackgroundProperty,
                running ? "AccentBrush" : "SurfaceVariantBrush");
            ProxyStateText.SetResourceReference(TextBlock.ForegroundProperty,
                running ? "OnAccentBrush" : "TextBrush");
        }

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
            // Lit segments are all accent/orange (Android
            // QualityStatCard). Resource references repaint live
            // when custom colours change.
            for (int i = 0; i < segs.Length; i++)
                segs[i].SetResourceReference(Border.BackgroundProperty,
                    i < lit ? "PrimaryBrush" : "SurfaceVariantBrush");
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
            PaintProxyState(IsProxyRunning());
            if (_state != null) UpdateModeUi(_state.Settings);
            // The session server, not the selected one: after an
            // Auto-switch move they differ, and Home must show the
            // server actually carrying the tunnel (ShownServerName).
            RefreshPsiphonHome();
            // Psiphon exit IP + country only while the setting is
            // on AND Psiphon is connected: while Psiphon is on but
            // not connected, no IP row (never the Unbar server's —
            // traffic is held, that is not the exit). No Psiphon
            // tag beside the IP: the Psiphon row says it.
            bool psiphonOn = _state != null && _state.Settings != null &&
                _state.Settings.PsiphonEnabled && status.PsiphonConnected;
            string exitIp = psiphonOn ? status.PsiphonExitIP
                : _state != null && _state.Settings != null &&
                  _state.Settings.PsiphonEnabled ? string.Empty
                : status.ServerIP;
            if (status.Connected && !string.IsNullOrWhiteSpace(exitIp))
            {
                // (Android HomeScreen) The name on its own row;
                // under it one soft chip: the country's full name in
                // the app language (SemiBold), a muted dot, then the
                // IP muted and left-to-right. No country: the IP alone.
                ServerText.Text = ShownServerName();
                string country = CountryNames.FullName(
                    psiphonOn ? status.PsiphonExitCountry : status.ServerCountry);
                bool hasCountry = !string.IsNullOrEmpty(country);
                CountryText.Text = hasCountry ? country : string.Empty;
                CountryText.Visibility = hasCountry ? Visibility.Visible : Visibility.Collapsed;
                CountryDot.Visibility = hasCountry ? Visibility.Visible : Visibility.Collapsed;
                IpText.Text = exitIp;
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
            // network carried (raw counters), like Android; the
            // speed cards above stay payload.
            long session = _state.Usage != null ? _state.Usage.SessionTotal : 0;
            if (session <= 0)
            {
                bool raw = status.RawUp > 0 || status.RawDown > 0;
                session = (long)(raw ? status.RawDown + status.RawUp : status.WireDown + status.WireUp);
            }
            SetValue(SessionNumber, SessionUnit, session, perSecond: false);
            UptimeText.Text = Strings.FaNum(FormatDuration(TimeSpan.FromMilliseconds(status.UptimeMs)));
            StreamsText.Text = Strings.FaNum(status.ActiveStreams + " / 256");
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
            if (_connection.IsConnected || _connection.IsBusy)
            {
                // Connected: disconnect. Connecting: cancel the
                // attempt (the button stays enabled for this).
                await _state.DisconnectAsync().ConfigureAwait(false);
                Dispatcher.Invoke(() => UpdateConnectButton());
                return;
            }
            var server = _state.SelectedServer;
            if (server == null)
            {
                Toast.ShowError(Strings.Get("no_server"));
                return;
            }
            // Manual connect goes through AppState: Fastest tests
            // every server first when it is on, the failover policy
            // resets on the chosen server, and with Auto switch on a
            // failed connect moves on to the next server.
            bool ok = await _state.ConnectAsync().ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                UpdateConnectButton();
                if (!ok && !string.IsNullOrEmpty(_connection.LastErrorKey))
                    Toast.ShowError(Strings.Get(_connection.LastErrorKey));
                else if (ok && _connection.KillSwitchHolding)
                    Toast.ShowError(Strings.Get("vpn_release_failed"));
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
            if (_syncingCreds || _passwordReveal.Syncing) return;
            _credsDirty = true;
            InlineError.Clear(CredsErrorText);
            CredsSaveButton.IsEnabled = _state != null && _state.Settings.ProxyAuthEnabled;
        }

        private void PassEyeButton_Click(object sender, RoutedEventArgs e)
        {
            _passwordReveal.Toggle();
        }

        private void HidePasswordReveal(bool restoreFocus = false)
        {
            _passwordReveal.Hide(restoreFocus);
        }

        private void ProxyPassTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_passwordReveal.HandleTextChanged()) return;
            _credsDirty = true;
            InlineError.Clear(CredsErrorText);
            CredsSaveButton.IsEnabled = _state != null && _state.Settings.ProxyAuthEnabled;
        }

        private void CredsSaveButton_Click(object sender, RoutedEventArgs e)
        {
            string user = ProxyUserBox.Text.Trim();
            string pass = _passwordReveal.CurrentPassword;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                InlineError.Show(CredsErrorText, Strings.Get("cred_empty"));
                if (string.IsNullOrWhiteSpace(user)) ProxyUserBox.Focus();
                else if (_passwordReveal.Revealed) ProxyPassTextBox.Focus();
                else ProxyPassBox.Focus();
                return;
            }
            HidePasswordReveal();
            _state.Settings.ProxyUser = user;
            _state.Settings.ProxyPassword = pass; // DPAPI-encrypted on save.
            if (!_state.SaveSettings())
            {
                Toast.ShowError(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
                return;
            }
            _credsDirty = false;
            CredsSaveButton.IsEnabled = false;
            InlineError.Clear(CredsErrorText);
            InlineError.Clear(ShareQrErrorText);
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

        // ---- System proxy + Device connection QR ----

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
            if (!ok) Toast.ShowErrorKey("sysproxy_fail");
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

        // Device connection QR (Android ShareProxyDialog): Telegram /
        // SOCKS5 QR tabs and manual values, always with this
        // computer's LAN IP — never 127.0.0.1, which on another
        // device points at that device itself. Works in Proxy mode
        // and in VPN mode with Share LAN on. While connected but
        // before LAN has actually applied (toggled on mid-session),
        // say so instead of showing a code that cannot work yet.
        private void ShareQrButton_Click(object sender, RoutedEventArgs e)
        {
            var settings = _state.Settings;
            if (settings.ProxyAuthEnabled && _credsDirty)
            {
                InlineError.Show(ShareQrErrorText, Strings.Get("tgproxy_save_first"));
                return;
            }
            if (_connection.IsConnected && !HasLiveLanProxy())
            {
                InlineError.Show(ShareQrErrorText, Strings.Get("f_lan_reconnect"));
                return;
            }
            var addresses = LanAddresses.Get();
            if (addresses.Count == 0)
            {
                InlineError.Show(ShareQrErrorText, Strings.Get("f_lan_no_address"));
                return;
            }
            InlineError.Clear(ShareQrErrorText);
            if (!_connection.IsConnected) Toast.ShowErrorKey("share_qr_disconnected");
            UnbarWindows.Dialogs.ShareProxyDialog dialog;
            UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                () => new UnbarWindows.Dialogs.ShareProxyDialog(
                    addresses[0].Value, settings.SocksPort,
                    settings.ProxyAuthEnabled, settings.ProxyUser,
                    settings.ProxyPassword)
                {
                    Owner = Window.GetWindow(this)
                }, out dialog);
        }

        // ---- Scan (compact Home card) ----


        private void UpdateScanChips()
        {
            if (_state == null) return;
            bool udp = !string.Equals(_state.Settings.ScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
            ChipPaint.Transport(ScanUdpChip, udp, true);
            ChipPaint.Transport(ScanUdpTcpChip, !udp, false);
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

        // One Scan / Stop button (Android, no Pause). The
        // scan itself is the shared ScanTracker, so a scan started in
        // Settings shows here and the other way round.
        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            ScanTracker tracker = _state == null ? null : _state.Scans;
            if (tracker == null) return;
            if (tracker.Running)
            {
                ScanButton.IsEnabled = false;
                try { await tracker.StopAsync().ConfigureAwait(true); }
                finally { ScanButton.IsEnabled = true; RenderScan(); }
                return;
            }
            StoredServer server = _state.SelectedServer;
            if (server == null)
            {
                Toast.ShowError(Strings.Get("scan_no_server"));
                return;
            }
            if (tracker.Busy) return;
            await tracker.StartAsync(server).ConfigureAwait(true);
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
            ScanText.PaintScanButton(ScanButton, _scanRunning,
                !tracker.Starting && !(tracker.Running && tracker.StopRequested), false);
            bool tcp = string.Equals(tracker.RunningScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
            ScanText.PaintScanOver(ScanUdpChip, ScanUdpTcpChip, ScanOverText, _scanRunning, tcp);
            if (_scanRunning)
            {
                _lastScan = tracker.Live ?? new ControlApiClient.ScanInfo { Running = true, Stage = 1 };
                // No status line while running: the three fixed
                // stage rows below already show stage + counts, so
                // repeating the current stage here duplicated it.
                ScanStatusText.Text = string.Empty;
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
                        ScanVerifiedCount = done.Verified,
                        SavedCount = done.Rows == null
                            ? Math.Min(done.Verified, ResolverLists.PoolCap)
                            : Math.Min(done.Rows.Count, ResolverLists.PoolCap)
                    };
                ScanStatusText.Text = tracker.StatusFor(key) ?? string.Empty;
            }
            ScanStatusText.Visibility = string.IsNullOrEmpty(ScanStatusText.Text)
                ? Visibility.Collapsed : Visibility.Visible;
            if (!string.IsNullOrEmpty(ScanStatusText.Text) &&
                _announcedScanStatus != null && _announcedScanStatus != ScanStatusText.Text)
                A11y.Announce(ScanStatusText);
            _announcedScanStatus = ScanStatusText.Text;
            UpdateScanChips();
            UpdateScanStepper();
            UpdateScanStageRows();
        }

        // The three Android stage names with their counts. The
        // stage line above is the only progress indicator; there
        // is no bottom percent bar (user QA 2026-12-26).
        private void UpdateScanStageRows()
        {
            ControlApiClient.ScanInfo scan = _lastScan ?? new ControlApiClient.ScanInfo();
            bool completed = !_scanRunning && (scan.Done || scan.Tested > 0 ||
                scan.RespondingResolvers > 0 || scan.ScanVerifiedCount > 0);
            // Only the numbers change; stage names are fixed runs.
            ScanStage1Stat.Text =
                ScanText.Stage1Counts(scan.Tested, scan.Total, scan.RespondingResolvers);
            ScanStage2Stat.Text = ScanText.Verified(scan.ScanVerifiedCount);
            ScanStage3Stat.Text = completed
                ? ScanText.Saved(scan.SavedCount > 0
                    ? scan.SavedCount : scan.ScanVerifiedCount)
                : "—";
        }

        // ---- Scan stepper (Android "filling line") ----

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
            ScanStepState s1 = stage1Done ? ScanStepState.Done : running ? ScanStepState.Active : ScanStepState.Pending;
            ScanStepState s2 = completed ? ScanStepState.Done : (stage1Done && running) ? ScanStepState.Active : ScanStepState.Pending;
            ScanStepState s3 = completed ? ScanStepState.Done : ScanStepState.Pending;
            UnbarWindows.ScanStepper.PaintNode(ScanNode1Halo, ScanNode1Ring, ScanNode1Dot, ScanNode1Check, s1);
            UnbarWindows.ScanStepper.PaintNode(ScanNode2Halo, ScanNode2Ring, ScanNode2Dot, ScanNode2Check, s2);
            UnbarWindows.ScanStepper.PaintNode(ScanNode3Halo, ScanNode3Ring, ScanNode3Dot, ScanNode3Check, s3);

            double fill1 = stage1Done ? 1.0
                : running && scan.Total > 0 ? Math.Max(0.0, Math.Min(1.0, (double)scan.Tested / scan.Total))
                : 0.0;
            ScanLine1Scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(fill1, TimeSpan.FromMilliseconds(300)));
            ScanLine2Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ScanLine2Scale.ScaleX = s3 == ScanStepState.Done ? 1.0 : 0.0;

            bool slide = s2 == ScanStepState.Active;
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
            UnbarWindows.ScanStepper.MoveSlide(ScanLine2, ScanLine2Segment, ScanLine2Slide, _slideWatch);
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
