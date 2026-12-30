using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using UnbarWindows.Pages;

namespace UnbarWindows
{
    // Application shell: a 280px sidebar (logo, Android-style
    // connection-mode selector, Home / Servers / Settings / Guide /
    // About) + a ContentControl that hosts
    // one page at a time. The shell owns the tray icon, close-to-tray,
    // and the core lifecycle (via AppState.Connection); the pages own
    // their own content and talk to AppState / ConnectionService.
    // The sidecar lifecycle itself lives in ConnectionService (extracted
    // from the test build, behaviour unchanged).
    public partial class MainWindow : Window
    {
        private readonly Dictionary<string, Func<UserControl>> _pages =
            new Dictionary<string, Func<UserControl>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, UserControl> _pageCache =
            new Dictionary<string, UserControl>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Button> _navButtons =
            new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);

        private Forms.NotifyIcon _trayIcon;
        private System.Drawing.Icon _trayIconColour;
        private System.Drawing.Icon _trayIconGrey;
        private bool _trayIconIsColour;
        // "Show speed in the taskbar": the icon itself always stays
        // the Ub icon; the live down/up rates appear only in the
        // hover tooltip. Rates come from ConnectionService
        // (wire-counter delta per poll), the same instant speed
        // the Home cards show.
        private Forms.ContextMenuStrip _trayMenu;
        // Embedded Inter (English/Latin) and Vazirmatn (Persian)
        // Medium faces for the WinForms tray menu, which cannot
        // inherit the WPF AppFontFamily composite. WinForms/GDI+
        // takes one family per menu, so ApplyTrayFont picks Inter
        // for the English UI and Vazirmatn for the Persian UI.
        // The collection, fonts and unmanaged buffers stay alive
        // for the menu's whole life and are released on tray Exit;
        // GDI+ may reference the buffers.
        private System.Drawing.Text.PrivateFontCollection _trayFonts;
        private System.Drawing.Font _trayFontInter;
        private System.Drawing.Font _trayFontVazirmatn;
        private readonly System.Collections.Generic.List<IntPtr> _trayFontBuffers =
            new System.Collections.Generic.List<IntPtr>();
        private Forms.ToolStripMenuItem _trayShowItem;
        private Forms.ToolStripMenuItem _trayConnectItem;
        private Forms.ToolStripMenuItem _trayDisconnectItem;
        private Forms.ToolStripMenuItem _trayModeItem;
        private Forms.ToolStripMenuItem _trayModeVpnItem;
        private Forms.ToolStripMenuItem _trayModeProxyItem;
        private Forms.ToolStripMenuItem _traySettingsItem;
        private Forms.ToolStripMenuItem _trayGuideItem;
        private Forms.ToolStripMenuItem _trayExitItem;
        private bool _exiting;
        private string _currentPage = "home";
        // Toast: one timer, replace-on-show.
        private readonly DispatcherTimer _toastTimer =
            new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        private int _toastGeneration;

        public MainWindow()
        {
            InitializeComponent();
            // Sidebar bottom version line: sourced from the single
            // CurrentVersion constant, same Latin LTR text in both
            // languages.
            SidebarVersionText.Text = "Unbar Version " + UpdateChecker.CurrentVersion;
            _navButtons["home"] = NavHome;
            _navButtons["servers"] = NavServers;
            _navButtons["settings"] = NavSettings;
            _navButtons["help"] = NavHelp;
            _navButtons["about"] = NavAbout;

            _pages["home"] = () => new HomePage();
            _pages["servers"] = () => new ServersPage();
            _pages["settings"] = () => new SettingsPage();
            _pages["help"] = () => new GuidePage();
            _pages["about"] = () => new AboutPage();

            _toastTimer.Tick += OnToastTimerTick;
            // Guide promises F1 opens help; make it real.
            PreviewKeyDown += (sender, e) =>
            {
                if (e.Key == Key.F1) { ShowPage("help"); e.Handled = true; }
            };
            Loaded += OnLoaded;
            Closing += OnClosing;
            IsVisibleChanged += OnVisibleChanged;
            StateChanged += (sender, e) => ApplyPollingCadence();
            // Display state for the core's screenOn: a locked
            // session counts as display off, unlock as on.
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            SetupTrayIcon();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AppState.Current.Initialize(Dispatcher);
            // Custom colours need the loaded settings: re-apply the
            // palette once they are there (App startup applied the
            // theme before AppState existed).
            if (ColorPalette.IsCustom)
            {
                try { ThemeManager.ReapplyFromSettings(); }
                catch (Exception) { /* keep the brand colours */ }
            }
            AppState.Current.Connection.CoreDied += (s, reason) => OnCoreDied(reason);
            AppState.Current.SettingsChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                ApplyShellLanguage();
                // Toggling "Show speed in the taskbar" applies at
                // once: tray icon and hidden poll cadence follow.
                ApplyPollingCadence();
                UpdateTrayIcon();
            });
            AppState.Current.Connection.StatusUpdated += (s, status) => OnTrayStatus(status);
            AppState.Current.Connection.DisplayStatusChanged += (s, args) =>
            {
                UpdateTrayIcon();
                PaintModeSelector();
            };
            AppState.Current.Connection.ConnectionChanged += (s, args) =>
            {
                UpdateTrayIcon();
                PaintModeSelector();
            };
            AppState.Current.Connection.VpnStateChanged += (s, args) =>
                Dispatcher.Invoke(() =>
                {
                    PaintModeSelector();
                    UpdateTrayIcon();
                });
            AppState.Current.Connection.UserMessageKey += (s, key) =>
                Dispatcher.Invoke(() => ShowToast(Strings.Get(key)));
            AppState.Current.Connection.SystemProxyPreferenceChanged += (s, value) =>
                Dispatcher.Invoke(() =>
                {
                    if (AppState.Current.Settings.SystemProxy != value)
                    {
                        AppState.Current.Settings.SystemProxy = value;
                        AppState.Current.SaveSettings();
                    }
                });
            AppState.Current.Connection.SystemProxyPreference =
                AppState.Current.Settings.SystemProxy;
            UpdateTrayIcon();
            ThemeManager.ThemeChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                ApplyTrayTheme();
                // Nav brushes are resource references and follow
                // the theme swap by themselves; repaint anyway so
                // the selection state is re-asserted with the theme.
                PaintNavSelection();
            });
            ApplyShellLanguage();
            if (!string.IsNullOrWhiteSpace(App.StartupProxyRestoreSummary))
                AppState.Current.OnLog("Startup proxy restore: " + App.StartupProxyRestoreSummary);
            AppState.Current.OnLog("App started: Unbar for Windows " + UpdateChecker.CurrentVersion +
                " on " + Environment.OSVersion.VersionString +
                (Environment.Is64BitProcess ? " (64-bit)" : " (32-bit)") +
                ", connection mode: " +
                ConnectionModes.ToWire(AppState.Current.Settings.EffectiveConnectionMode) + ".");
            PaintModeSelector();
            ShowPage("home");
            // A core crash report from an earlier run is read before
            // the core starts again, and shown once.
            string coreCrash = CoreCrashReport.Take();
            if (coreCrash != null)
                Dispatcher.BeginInvoke(new Action(() => CoreCrashReport.Show(this, coreCrash)),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            // Upgrading from 1.0.6 turned diagnostic logs
            // off (Android's default): say so once, so a bug report
            // does not arrive without a log.
            if (SettingsStore.LastLoadLogsTurnedOff)
            {
                AppState.Current.OnLog("Diagnostic logs were turned off by the upgrade (the new default); turn them on in Settings to keep unbar.log.");
                Dispatcher.BeginInvoke(new Action(() => Toast.ShowErrorKey("logs_off_after_upgrade")),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            _ = EnsureCoreInBackgroundAsync();
            // Discover a kill-switch hold left by a previous run
            // (crash, service restart) so the blocked state and
            // its release/retry path show immediately.
            _ = RefreshVpnStateSafelyAsync();
        }

        private async Task EnsureCoreInBackgroundAsync()
        {
            try
            {
                await AppState.Current.Connection.EnsureCoreAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppState.Current.OnLog("Core start failed: " + ex.Message);
            }
        }

        private async Task RefreshVpnStateSafelyAsync()
        {
            try
            {
                await AppState.Current.Connection.RefreshVpnServiceStateAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppState.Current.OnLog("VPN service state check failed: " + ex.Message);
            }
            Dispatcher.Invoke(PaintModeSelector);
        }

        // Shell language: the window direction (RTL in Persian),
        // the nav button labels, and the tray menu texts. Fires on
        // every SettingsChanged (a language save re-renders the shell
        // and, through the pages' own subscriptions, every page).
        // Server names, zones and other user data are never translated.
        private void ApplyShellLanguage()
        {
            FlowDirection = Strings.Direction;
            // Nav content is icon + label, so
            // the language updates the label text only — never
            // Button.Content, which would replace the icon. The
            // accessible name follows the label, as it did when
            // the content was the plain string.
            SetNavLabel(NavHome, NavHomeLabel, Strings.Get("nav_home"));
            SetNavLabel(NavServers, NavServersLabel, Strings.Get("nav_servers"));
            SetNavLabel(NavSettings, NavSettingsLabel, Strings.Get("nav_settings"));
            SetNavLabel(NavHelp, NavHelpLabel, Strings.Get("nav_help"));
            SetNavLabel(NavAbout, NavAboutLabel, Strings.Get("nav_about"));
            ConnectionModeLabel.Text = Strings.Get("connection_mode");
            ModeVpnButton.Content = Strings.Get("mode_vpn");
            ModeProxyButton.Content = Strings.Get("mode_proxy");
            AutomationProperties.SetName(ModeVpnButton,
                Strings.Get("connection_mode") + ": " + Strings.Get("mode_vpn"));
            AutomationProperties.SetName(ModeProxyButton,
                Strings.Get("connection_mode") + ": " + Strings.Get("mode_proxy"));
            HoldTitleText.Text = Strings.Get("vpn_hold_title");
            HoldBodyText.Text = Strings.Get("vpn_hold_body");
            HoldRetryButton.Content = Strings.Get("vpn_retry");
            HoldReleaseButton.Content = Strings.Get("vpn_release");
            PaintModeSelector();
            if (_trayShowItem != null) _trayShowItem.Text = Strings.Get("tray_show");
            if (_trayConnectItem != null) _trayConnectItem.Text = Strings.Get("tray_connect");
            if (_trayDisconnectItem != null) _trayDisconnectItem.Text = Strings.Get("tray_disconnect");
            if (_trayModeItem != null) _trayModeItem.Text = Strings.Get("connection_mode");
            if (_trayModeVpnItem != null) _trayModeVpnItem.Text = Strings.Get("mode_vpn");
            if (_trayModeProxyItem != null) _trayModeProxyItem.Text = Strings.Get("mode_proxy");
            RefreshTrayModeItems();
            ApplyTrayFont();
            if (_traySettingsItem != null) _traySettingsItem.Text = Strings.Get("nav_settings");
            if (_trayGuideItem != null) _trayGuideItem.Text = Strings.Get("nav_help");
            if (_trayExitItem != null) _trayExitItem.Text = Strings.Get("tray_exit");
            UpdateTrayIcon();
        }

        // The tray menu is WinForms, so its colours come from the
        // ThemeManager palette directly (the WPF brushes do not apply
        // to it). Re-applied on every theme change.
        private void ApplyTrayTheme()
        {
            if (_trayMenu == null) return;
            _trayMenu.BackColor = System.Drawing.Color.FromArgb(ThemeManager.Surface.A, ThemeManager.Surface.R, ThemeManager.Surface.G, ThemeManager.Surface.B);
            _trayMenu.ForeColor = System.Drawing.Color.FromArgb(ThemeManager.Text.A, ThemeManager.Text.R, ThemeManager.Text.G, ThemeManager.Text.B);
        }

        // ---- Connection-mode selector + kill-switch hold panel ----

        // Paints the Android classic selector from the saved mode:
        // selected VPN solid blue / selected Proxy solid orange,
        // white-or-black on-colour text; unselected transparent
        // with muted text.
        // Disabled while connecting/switching. The hold panel is
        // visible on every screen while the kill switch is
        // holding traffic blocked, with explicit retry/release —
        // the hold is never released silently.
        private void PaintModeSelector()
        {
            if (ModeVpnButton == null) return;
            var state = AppState.Current;
            ConnectionMode mode = state != null && state.Settings != null
                ? state.Settings.EffectiveConnectionMode
                : ConnectionMode.Proxy;
            var connection = state != null ? state.Connection : null;
            bool busy = connection != null && connection.IsBusy;
            // VPN = primary (#1A5BAA light / #6E9FDB dark), Proxy =
            // accent; both take white-or-black on-colour text
            // (white on the light blue, black on the dark blue
            // and on both default oranges).
            PaintModeSegment(ModeVpnButton, mode == ConnectionMode.Vpn, "PrimaryBrush", "OnPrimaryBrush");
            PaintModeSegment(ModeProxyButton, mode == ConnectionMode.Proxy, "AccentBrush", "OnAccentBrush");
            bool vpnKnownUnavailable = connection != null &&
                connection.VpnServiceAvailable == false;
            ModeVpnButton.IsEnabled = !busy && !vpnKnownUnavailable;
            ModeProxyButton.IsEnabled = !busy;
            bool holding = connection != null && connection.KillSwitchHolding;
            HoldPanel.Visibility = holding ? Visibility.Visible : Visibility.Collapsed;
            // Retry only makes sense when not already connected
            // (e.g. Proxy up with a leftover hold: only Release).
            HoldRetryButton.IsEnabled = !busy &&
                !(connection != null && connection.IsConnected);
            HoldReleaseButton.IsEnabled = !busy;
            bool unavailable = mode == ConnectionMode.Vpn && connection != null &&
                connection.VpnServiceAvailable == false && !holding;
            ModeNoteText.Text = unavailable ? Strings.Get("vpn_unavailable") : string.Empty;
            ModeNoteText.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
            // The tray submenu mirrors the same saved mode, busy
            // state and known VPN unavailability.
            RefreshTrayModeItems();
        }

        // Tray "Connection mode" submenu state: a checkmark on the
        // saved mode (the same mode the sidebar selector shows),
        // both entries disabled while connecting / disconnecting /
        // switching, and VPN disabled once the service is known to
        // be unavailable (per-user / portable install). Unknown
        // availability (null, before the first probe) stays enabled:
        // choosing VPN then probes and reports honestly, exactly
        // like the sidebar selector. Refreshed on every menu open
        // and every mode paint, so the checkmark never goes stale
        // while the window is hidden in the tray.
        private void RefreshTrayModeItems()
        {
            if (_trayModeVpnItem == null || _trayModeProxyItem == null) return;
            var state = AppState.Current;
            ConnectionMode mode = state != null && state.Settings != null
                ? state.Settings.EffectiveConnectionMode
                : ConnectionMode.Proxy;
            var connection = state != null ? state.Connection : null;
            bool busy = connection != null && connection.IsBusy;
            bool vpnUnavailable = connection != null &&
                connection.VpnServiceAvailable == false;
            _trayModeVpnItem.Checked = mode == ConnectionMode.Vpn;
            _trayModeProxyItem.Checked = mode == ConnectionMode.Proxy;
            _trayModeVpnItem.Enabled = !busy && !vpnUnavailable;
            _trayModeProxyItem.Enabled = !busy;
            if (_trayModeItem != null) _trayModeItem.Enabled = !busy;
        }

        private void PaintModeSegment(Button button, bool selected, string brushKey, string foregroundKey)
        {
            if (selected)
            {
                button.SetResourceReference(Control.BackgroundProperty, brushKey);
                button.SetResourceReference(Control.ForegroundProperty, foregroundKey);
            }
            else
            {
                button.Background = Brushes.Transparent;
                button.SetResourceReference(Control.ForegroundProperty, "MutedBrush");
            }
        }

        private async void ModeButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            ConnectionMode target = ConnectionModes.Parse(button.Tag as string);
            try { await SwitchModeFromShellAsync(target, false).ConfigureAwait(true); }
            catch (Exception ex) { AppState.Current.OnLog("ERROR: mode switch failed: " + ex.Message); PaintModeSelector(); }
        }

        // The one mode-switch path for the sidebar selector and the
        // tray submenu, so both behave identically: the choice is
        // saved immediately, disconnected or connected; a connected
        // switch stops the current mode and starts the other on the
        // same server inside SwitchModeAsync; failure stays
        // disconnected/blocked with the saved mode showing in the
        // selector and the tray checkmark. A tray switch that fails
        // also brings the window forward, because the toast and the
        // kill-switch hold panel are invisible while hidden.
        internal async Task SwitchModeFromShellAsync(ConnectionMode target, bool fromTray)
        {
            var state = AppState.Current;
            if (state == null || state.Settings == null || state.Connection == null)
                return;
            if (state.Connection.IsBusy)
            {
                PaintModeSelector();
                return;
            }
            if (target == state.Settings.EffectiveConnectionMode &&
                !state.Connection.IsConnected)
            {
                PaintModeSelector();
                return;
            }
            state.Settings.ConnectionMode = ConnectionModes.ToWire(target);
            state.SaveSettings();
            PaintModeSelector();
            bool ok = await state.SwitchModeAsync(target).ConfigureAwait(true);
            PaintModeSelector();
            UpdateTrayIcon();
            if (!ok && !string.IsNullOrEmpty(state.Connection.LastErrorKey))
            {
                if (fromTray) { Show(); Activate(); }
                ShowToast(Strings.Get(state.Connection.LastErrorKey), true);
            }
        }

        private async void HoldRetryButton_Click(object sender, RoutedEventArgs e)
        {
            var state = AppState.Current;
            if (state == null || state.Settings == null) return;
            var server = state.SelectedServer;
            if (server == null)
            {
                ShowToast(Strings.Get("no_server"), true);
                return;
            }
            try
            {
                bool ok = await state.ConnectAsync().ConfigureAwait(true);
                PaintModeSelector();
                UpdateTrayIcon();
                if (!ok && !string.IsNullOrEmpty(state.Connection.LastErrorKey))
                    ShowToast(Strings.Get(state.Connection.LastErrorKey), true);
                else if (ok && state.Connection.KillSwitchHolding)
                    ShowToast(Strings.Get("vpn_release_failed"), true);
            }
            catch (Exception ex)
            {
                state.OnLog("ERROR: hold retry failed: " + ex.Message);
                PaintModeSelector();
            }
        }

        private async void HoldReleaseButton_Click(object sender, RoutedEventArgs e)
        {
            var state = AppState.Current;
            if (state == null) return;
            try
            {
                bool released = await state.Connection.ReleaseHoldAsync()
                    .ConfigureAwait(true);
                PaintModeSelector();
                UpdateTrayIcon();
                ShowToast(Strings.Get(released ? "vpn_released" : "vpn_release_failed"), !released);
            }
            catch (Exception ex)
            {
                state.OnLog("ERROR: hold release failed: " + ex.Message);
                PaintModeSelector();
                ShowToast(Strings.Get("vpn_release_failed"), true);
            }
        }

        // ---- Navigation ----

        public void ShowPage(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "home";
            if (!_pages.TryGetValue(name, out var factory))
            {
                name = "home";
                factory = _pages["home"];
            }
            _currentPage = name;
            if (!_pageCache.TryGetValue(name, out var page))
            {
                page = factory();
                _pageCache[name] = page;
            }
            PageHost.Content = page;
            PaintNavSelection();
            if (page is IPageRefreshable refreshable) refreshable.Refresh();
        }

        private static void SetNavLabel(Button button, TextBlock label, string text)
        {
            label.Text = text;
            AutomationProperties.SetName(button, text);
        }

        // Selected nav item (design, NavigationView
        // style): tinted background, brand-blue icon + label
        // (PrimaryBrush, so it follows the theme) and the orange
        // selection bar at the start edge, which the NavButton
        // template paints from NavSelection.IsSelected. Brushes
        // are set as resource references, not resolved instances,
        // so a theme swap repaints them by itself; the unselected
        // background is cleared rather than set transparent, so
        // the style's hover tint can still show (a local value
        // would outrank the style trigger).
        private void PaintNavSelection()
        {
            foreach (var kv in _navButtons)
            {
                bool selected = string.Equals(kv.Key, _currentPage, StringComparison.OrdinalIgnoreCase);
                NavSelection.SetIsSelected(kv.Value, selected);
                if (selected)
                    kv.Value.SetResourceReference(Control.BackgroundProperty, "SurfaceVariantBrush");
                else
                    kv.Value.ClearValue(Control.BackgroundProperty);
                // (Android FloatingTabBar) The selected page's
                // label is orange (SemiBold), the others
                // onSurfaceVariant; the light-blue PrimaryBrush label
                // read as cyan on the dark sidebar. The icons are
                // two-tone blue/orange in every state, like the
                // Android stat icons.
                kv.Value.SetResourceReference(Control.ForegroundProperty,
                    selected ? "PrimaryBrush" : "MutedBrush");
            }
        }


        private void NavButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string name)
            {
                ShowPage(name);
            }
        }

        // ---- Toast ----

        // Floating success/info pill at the bottom of the window:
        // copy, save and refresh confirmations land here instead
        // of a modal MessageBox. A new toast replaces the current
        // one and restarts the ~2.5 s auto-dismiss, so rapid
        // actions never queue stale messages; the host takes no
        // clicks, so it never blocks the page under it. Audit of
        // the old MessageBox uses: copy/save/refresh success and
        // plain info (no server yet) became toasts; field errors
        // (ports, credentials, bandwidth) became inline text
        // under their field, as the Add/Import dialogs already
        // had; destructive confirmations stay modal with the
        // safe default (proposal 3), and serious errors (core
        // died, Telegram would not open, crash, second instance)
        // stay modal or in their persistent status line.
        public void ShowToast(string message, bool isError = false)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            int generation = ++_toastGeneration;
            ToastText.Text = message;
            ToastCheck.Visibility = isError ? Visibility.Collapsed : Visibility.Visible;
            ToastWarningIcon.Visibility = isError ? Visibility.Visible : Visibility.Collapsed;
            ToastHost.SetResourceReference(Border.BorderBrushProperty,
                isError ? "AccentBrush" : "OutlineBrush");
            ToastHost.BorderThickness = new Thickness(isError ? 1.5 : 1);
            AutomationProperties.SetLiveSetting(ToastHost,
                isError ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
            AutomationProperties.SetName(ToastHost, message);
            ToastHost.Visibility = Visibility.Visible;
            ToastHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(isError ? 5000 : 2500);
            _toastTimer.Tag = generation;
            _toastTimer.Start();
        }

        private void OnToastTimerTick(object sender, EventArgs e)
        {
            _toastTimer.Stop();
            int generation = _toastTimer.Tag is int value ? value : -1;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
            fade.Completed += (s, args) =>
            {
                // A newer toast replaced this one while it faded:
                // leave the new one alone.
                if (generation == _toastGeneration)
                    ToastHost.Visibility = Visibility.Collapsed;
            };
            ToastHost.BeginAnimation(OpacityProperty, fade);
        }

        // ---- Core death ----

        private void OnCoreDied(string reason)
        {
            // The core died while connected: the system proxy points at a
            // dead listener, and ConnectionService already restored it.
            // Show a clear error (never silently stay disconnected).
            // The dialog's own labels are localized; the reason text
            // comes from the core and stays as-is (English).
            bool holding = AppState.Current != null &&
                AppState.Current.Connection != null &&
                AppState.Current.Connection.KillSwitchHolding;
            Dialogs.MessageDialog.Show(this, Strings.Get("core_died_title"),
                holding
                    ? Strings.Get("vpn_core_died_hold")
                    : Strings.F("core_died_body", "reason", reason),
                Strings.Get("dialog_ok"));
            PaintModeSelector();
            ShowPage(_currentPage);
        }

        // ---- Poll backoff when hidden (1.0.5 optimization: no busy loops
        // while the window is in the tray). ----

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ApplyPollingCadence();
        }

        private void ApplyPollingCadence()
        {
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (connection == null) return;
            // Polling continues (slower) while hidden so the tray
            // icon still turns grey/coloured on state changes made
            // from the tray or by the server going silent. With the
            // speed tooltip on it stays at 1 s while hidden so the
            // hover rates are current.
            bool speedTray = AppState.Current.Settings != null &&
                AppState.Current.Settings.SpeedTray;
            connection.SetPollingCadence(IsVisible, speedTray);
            connection.SetScreenOn(IsVisible &&
                WindowState != WindowState.Minimized && !_sessionLocked);
        }

        private bool _sessionLocked;

        private void OnSessionSwitch(object sender,
            Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
                _sessionLocked = true;
            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
                _sessionLocked = false;
            else return;
            Dispatcher.Invoke(ApplyPollingCadence);
        }

        // ---- Tray + close behaviour (decision 18) ----

        private void SetupTrayIcon()
        {
            _trayIconColour = LoadAppIcon("unbar.ico");
            _trayIconGrey = LoadAppIcon("unbar-grey.ico");
            _trayIconIsColour = false;
            _trayIcon = new Forms.NotifyIcon
            {
                // Grey until the tunnel is established (Proxy ready / Protected);
                // coloured only while connected. Startup is always
                // disconnected, so the first icon shown is grey.
                Icon = _trayIconGrey,
                Text = "Unbar",
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            // Tray menu fonts are the same embedded Inter /
            // Vazirmatn Medium faces as the WPF UI (user request
            // 2026-12-15). The WinForms menu does not inherit the
            // WPF window font, so both Medium resources are loaded
            // into a PrivateFontCollection and ApplyTrayFont picks
            // by UI language; if that ever fails the menu falls
            // back to Segoe UI Semibold instead of blocking
            // startup. Colours and renderer are untouched.
            LoadTrayFonts();
            _trayMenu = menu;
            ApplyTrayFont();
            _trayShowItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_show"), null, (sender, e) => { Show(); Activate(); });
            _trayConnectItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_connect"), null, async (sender, e) => { try { await TrayConnectAsync().ConfigureAwait(true); } catch (Exception ex) { AppState.Current.OnLog("ERROR: tray connect failed: " + ex.Message); } });
            _trayDisconnectItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_disconnect"), null, async (sender, e) => { try { await AppState.Current.DisconnectAsync().ConfigureAwait(true); } catch (Exception ex) { AppState.Current.OnLog("ERROR: tray disconnect failed: " + ex.Message); } });
            menu.Items.Add("-");
            // Connection-mode submenu: switch VPN / Proxy without
            // opening the window. CheckOnClick stays off — the
            // checkmark is painted from the saved mode by
            // RefreshTrayModeItems, never toggled by the click
            // itself, so it cannot claim a mode that was not saved.
            _trayModeItem = new Forms.ToolStripMenuItem(Strings.Get("connection_mode"));
            _trayModeVpnItem = new Forms.ToolStripMenuItem(
                Strings.Get("mode_vpn"), null,
                async (sender, e) => { try { await SwitchModeFromShellAsync(ConnectionMode.Vpn, true).ConfigureAwait(true); } catch (Exception ex) { AppState.Current.OnLog("ERROR: tray mode switch failed: " + ex.Message); } });
            _trayModeProxyItem = new Forms.ToolStripMenuItem(
                Strings.Get("mode_proxy"), null,
                async (sender, e) => { try { await SwitchModeFromShellAsync(ConnectionMode.Proxy, true).ConfigureAwait(true); } catch (Exception ex) { AppState.Current.OnLog("ERROR: tray mode switch failed: " + ex.Message); } });
            _trayModeVpnItem.CheckOnClick = false;
            _trayModeProxyItem.CheckOnClick = false;
            _trayModeItem.DropDownItems.Add(_trayModeVpnItem);
            _trayModeItem.DropDownItems.Add(_trayModeProxyItem);
            menu.Items.Add(_trayModeItem);
            menu.Items.Add("-");
            _traySettingsItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("nav_settings"), null, (sender, e) => { Show(); Activate(); ShowPage("settings"); });
            _trayGuideItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("nav_help"), null, (sender, e) => { Show(); Activate(); ShowPage("help"); });
            menu.Items.Add("-");
            _trayExitItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_exit"), null, async (sender, e) => { try { await ExitAppAsync().ConfigureAwait(false); } catch (Exception) { Application.Current.Shutdown(); } });
            _trayIcon.ContextMenuStrip = menu;
            // State may have changed while the window was hidden;
            // repaint the mode checkmark / enabled state on open.
            menu.Opening += (sender, e) =>
            {
                ApplyTrayFont();
                RefreshTrayModeItems();
                var conn = AppState.Current != null ? AppState.Current.Connection : null;
                bool busy = conn != null && conn.IsBusy;
                bool connected = conn != null && conn.IsConnected;
                if (_trayConnectItem != null)
                    _trayConnectItem.Enabled = !busy && !connected;
                if (_trayDisconnectItem != null)
                    _trayDisconnectItem.Enabled = !busy && connected;
            };
            RefreshTrayModeItems();
            ApplyTrayTheme();
            _trayIcon.DoubleClick += (sender, e) => { Show(); Activate(); };
        }

        // Status poll feed for the tray speed tooltip: repaint on
        // every poll so the hover rates stay live (1 s visible and
        // hidden-with-speed-tooltip, 5 s hidden without).
        private void OnTrayStatus(ControlApiClient.StatusInfo status)
        {
            UpdateTrayIcon();
        }

        // Tray state: coloured only while connected and established
        // (Proxy ready in Proxy mode, Protected in VPN mode); grey
        // in every other state (disconnected,
        // connecting, authenticating, not answering, blocked,
        // reconnecting, core dead). The window/taskbar icon and the
        // installer icon stay coloured; only the tray icon changes.
        // With "Show speed in the taskbar" on, the established
        // state's hover tooltip also carries the live down/up
        // rates; the icon itself always stays the Ub icon.
        private void UpdateTrayIcon()
        {
            if (_trayIcon == null) return;
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            bool connected = connection != null && connection.IsConnected;
            // The tracker is reset on disconnect / connect failure /
            // core death, so it can be read directly: the tooltip
            // then also names Connecting/Authenticating instead of
            // claiming Disconnected while a connect is in flight.
            // Colour still requires an established connection.
            DisplayStatus display = connection != null ? connection.CurrentDisplay : DisplayStatus.Disconnected;
            bool colour = connected &&
                (display == DisplayStatus.ProxyReady || display == DisplayStatus.Protected);
            bool speedOn = AppState.Current != null && AppState.Current.Settings != null &&
                AppState.Current.Settings.SpeedTray;
            string tooltip = "Unbar — " + DisplayStatusLabels.Label(display, Strings.IsPersian);
            if (colour != _trayIconIsColour)
            {
                _trayIconIsColour = colour;
                _trayIcon.Icon = colour ? _trayIconColour : _trayIconGrey;
            }
            if (speedOn && colour)
            {
                tooltip += "  \u2193 " + FormatFullRate(connection.DownRate) +
                    "  \u2191 " + FormatFullRate(connection.UpRate);
            }
            // NotifyIcon.Text is capped (127 chars on.NET Framework).
            if (tooltip.Length > 120) tooltip = tooltip.Substring(0, 120);
            _trayIcon.Text = tooltip;
        }

        private static string FormatFullRate(double bytesPerSecond)
        {
            if (bytesPerSecond < 0) bytesPerSecond = 0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (bytesPerSecond < 1024)
                return ((long)bytesPerSecond).ToString(inv) + " B/s";
            if (bytesPerSecond < 1024 * 1024)
                return (bytesPerSecond / 1024.0).ToString("F1", inv) + " KB/s";
            if (bytesPerSecond < 1024L * 1024 * 1024)
                return (bytesPerSecond / 1048576.0).ToString("F1", inv) + " MB/s";
            return (bytesPerSecond / 1073741824.0).ToString("F1", inv) + " GB/s";
        }

        // Inter Medium (English/Latin) and Vazirmatn Medium
        // (Persian) from the embedded WPF resources, for the
        // WinForms tray menu. Each static Medium face reports its
        // family name ("Inter" / "Vazirmatn") with a Regular GDI
        // style, so the menu gets the Medium weight without
        // synthetic bolding. Any failure leaves that language on
        // the Segoe UI Semibold fallback (present since Windows
        // 7); the tray must never block startup.
        private void LoadTrayFonts()
        {
            try
            {
                _trayFonts = new System.Drawing.Text.PrivateFontCollection();
                AddTrayFontResource("Inter-Medium.ttf");
                AddTrayFontResource("Vazirmatn-Medium.ttf");
                foreach (var family in _trayFonts.Families)
                {
                    var font = new System.Drawing.Font(
                        family, 9.5f, System.Drawing.FontStyle.Regular,
                        System.Drawing.GraphicsUnit.Point);
                    if (family.Name == "Inter") _trayFontInter = font;
                    else if (family.Name == "Vazirmatn") _trayFontVazirmatn = font;
                    else font.Dispose();
                }
            }
            catch (Exception)
            {
                // ApplyTrayFont falls back per language below.
            }
            if (_trayFontInter == null)
                _trayFontInter = new System.Drawing.Font("Segoe UI Semibold", 9.5f);
            if (_trayFontVazirmatn == null)
                _trayFontVazirmatn = new System.Drawing.Font("Segoe UI Semibold", 9.5f);
        }

        private void AddTrayFontResource(string fileName)
        {
            var info = Application.GetResourceStream(new Uri(
                "pack://application:,,,/Assets/Fonts/" + fileName));
            if (info == null || info.Stream == null) return;
            using (info.Stream)
            using (var copy = new MemoryStream())
            {
                info.Stream.CopyTo(copy);
                byte[] bytes = copy.ToArray();
                IntPtr buffer = Marshal.AllocCoTaskMem(bytes.Length);
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                _trayFontBuffers.Add(buffer);
                _trayFonts.AddMemoryFont(buffer, bytes.Length);
            }
        }

        // One GDI+ family per WinForms menu: Inter for the
        // English UI, Vazirmatn for the Persian UI (the WPF UI
        // mixes both per character through AppFontFamily).
        private void ApplyTrayFont()
        {
            if (_trayMenu == null) return;
            var font = Strings.IsPersian ? _trayFontVazirmatn : _trayFontInter;
            if (font != null) _trayMenu.Font = font;
        }

        // The real Unbar icon from the embedded resource (same
        // Assets/unbar.ico as the exe ApplicationIcon, plus its
        // greyscale twin for the disconnected tray state). Falls back
        // to the stock icon only if the resource cannot be read.
        private static System.Drawing.Icon LoadAppIcon(string assetFileName)
        {
            try
            {
                var info = Application.GetResourceStream(
                    new Uri("pack://application:,,,/Assets/" + assetFileName));
                if (info != null && info.Stream != null)
                {
                    using (info.Stream)
                    {
                        return new System.Drawing.Icon(
                            info.Stream, Forms.SystemInformation.SmallIconSize);
                    }
                }
            }
            catch (Exception)
            {
                // Tray icon must never block startup.
            }
            return System.Drawing.SystemIcons.Application;
        }

        private async Task TrayConnectAsync()
        {
            var state = AppState.Current;
            var server = state.SelectedServer;
            if (server == null)
            {
                Show(); Activate();
                ShowToast(Strings.Get("toast_no_server"), true);
                return;
            }
            Show();
            Activate();
            // Fastest / Auto switch apply here too (AppState).
            bool ok = await state.ConnectAsync().ConfigureAwait(true);
            PaintModeSelector();
            if (!ok && !string.IsNullOrEmpty(state.Connection.LastErrorKey))
                ShowToast(Strings.Get(state.Connection.LastErrorKey), true);
        }

        // Closing the window goes to the tray and the proxy stays on
        // (decision 18). Real exit is only from the tray menu.
        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_exiting) return;
            e.Cancel = true;
            Hide();
            AppState.Current.OnLog("Window hidden to the tray (connection stays on). Exit from the tray menu.");
        }

        private async Task ExitAppAsync()
        {
            if (_exiting) return;
            _exiting = true;
            var connection = AppState.Current.Connection;
            connection.StopPolling();
            if (connection.SystemProxyOn)
            {
                connection.SetSystemProxy(false);
            }
            AppState.Current.OnLog("App exiting (tray Exit).");
            if (AppState.Current.Usage != null) AppState.Current.Usage.Flush();
            // A parked session pool write is saved before the core stops.
            try { if (AppState.Current.PoolSaver != null) AppState.Current.PoolSaver.Flush(); }
            catch (Exception) { }
            await connection.ShutdownAsync().ConfigureAwait(false);
            connection.Dispose();
            Dispatcher.Invoke(() =>
            {
                if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
                if (_trayIconColour != null && !object.ReferenceEquals(_trayIconColour, System.Drawing.SystemIcons.Application))
                    _trayIconColour.Dispose();
                if (_trayIconGrey != null && !object.ReferenceEquals(_trayIconGrey, System.Drawing.SystemIcons.Application) &&
                    !object.ReferenceEquals(_trayIconGrey, _trayIconColour))
                    _trayIconGrey.Dispose();
                if (_trayMenu != null) _trayMenu.Dispose();
                if (_trayFontInter != null) _trayFontInter.Dispose();
                if (_trayFontVazirmatn != null &&
                    !object.ReferenceEquals(_trayFontVazirmatn, _trayFontInter))
                    _trayFontVazirmatn.Dispose();
                if (_trayFonts != null) _trayFonts.Dispose();
                foreach (IntPtr buffer in _trayFontBuffers)
                    Marshal.FreeCoTaskMem(buffer);
                _trayFontBuffers.Clear();
                Application.Current.Shutdown();
            });
        }
    }

    // Pages that need a refresh when they become visible implement this.
    // The shell calls Refresh() every time the page is shown.
    public interface IPageRefreshable
    {
        void Refresh();
    }
}
