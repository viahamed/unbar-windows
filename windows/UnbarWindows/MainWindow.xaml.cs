using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using UnbarWindows.Pages;

namespace UnbarWindows
{
    // Application shell: a 208px sidebar (Home / Servers / Settings /
    // Guide / About, per the preview Space) + a ContentControl that hosts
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
        // hover tooltip. Rates are deltas of the core's cumulative
        // up/down counters between status polls.
        private long _lastDownCounter;
        private long _lastUpCounter;
        private DateTime _lastRateSampleAt;
        private bool _hasRateSample;
        private double _downRate;
        private double _upRate;
        private Forms.ContextMenuStrip _trayMenu;
        private Forms.ToolStripMenuItem _trayShowItem;
        private Forms.ToolStripMenuItem _trayConnectItem;
        private Forms.ToolStripMenuItem _trayDisconnectItem;
        private Forms.ToolStripMenuItem _traySettingsItem;
        private Forms.ToolStripMenuItem _trayGuideItem;
        private Forms.ToolStripMenuItem _trayExitItem;
        private bool _exiting;
        private string _currentPage = "home";
        // Toast (design proposal 9): one timer, replace-on-show.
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
            Loaded += OnLoaded;
            Closing += OnClosing;
            IsVisibleChanged += OnVisibleChanged;
            SetupTrayIcon();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AppState.Current.Initialize(Dispatcher);
            AppState.Current.LogLine += (s, line) => { /* pages show the log; the shell does not keep one */ };
            AppState.Current.Connection.CoreDied += (s, reason) => OnCoreDied(reason);
            AppState.Current.Connection.LogLine += (s, line) => { /* surfaced on the Logs page */ };
            AppState.Current.SettingsChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                ApplyShellLanguage();
                // Toggling "Show speed in the taskbar" applies at
                // once: tray icon and hidden poll cadence follow.
                ApplyPollingCadence();
                UpdateTrayIcon();
            });
            AppState.Current.Connection.StatusUpdated += (s, status) => OnTrayStatus(status);
            AppState.Current.Connection.DisplayStatusChanged += (s, args) => UpdateTrayIcon();
            AppState.Current.Connection.ConnectionChanged += (s, args) => UpdateTrayIcon();
            UpdateTrayIcon();
            ThemeManager.ThemeChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                ApplyTrayTheme();
                ApplySidebarLockup();
                // Nav brushes are resource references and follow
                // the theme swap by themselves; repaint anyway so
                // the selection state is re-asserted with the theme.
                PaintNavSelection();
            });
            ApplyShellLanguage();
            ApplySidebarLockup();
            if (!string.IsNullOrWhiteSpace(App.StartupProxyRestoreSummary))
                AppState.Current.OnLog("Startup proxy restore: " + App.StartupProxyRestoreSummary);
            AppState.Current.OnLog("App started: Unbar for Windows " + UpdateChecker.CurrentVersion +
                " on " + Environment.OSVersion.VersionString +
                (Environment.Is64BitProcess ? " (64-bit)" : " (32-bit)") +
                " — proxy-only (SOCKS + HTTP).");
            ShowPage("home");
            _ = EnsureCoreInBackgroundAsync();
        }

        private async Task EnsureCoreInBackgroundAsync()
        {
            // Start the core early (no secrets involved) so the first
            // Connect is fast; a failure is only logged, not fatal —
            // Connect retries EnsureCore.
            await AppState.Current.Connection.EnsureCoreAsync().ConfigureAwait(false);
        }

        // Shell language: the window direction (RTL in Persian),
        // the nav button labels, and the tray menu texts. Fires on
        // every SettingsChanged (a language save re-renders the shell
        // and, through the pages' own subscriptions, every page).
        // Server names, zones and other user data are never translated.
        private void ApplyShellLanguage()
        {
            FlowDirection = Strings.Direction;
            // Nav content is icon + label (design proposal 5), so
            // the language updates the label text only — never
            // Button.Content, which would replace the icon. The
            // accessible name follows the label, as it did when
            // the content was the plain string.
            SetNavLabel(NavHome, NavHomeLabel, Strings.Get("nav_home"));
            SetNavLabel(NavServers, NavServersLabel, Strings.Get("nav_servers"));
            SetNavLabel(NavSettings, NavSettingsLabel, Strings.Get("nav_settings"));
            SetNavLabel(NavHelp, NavHelpLabel, Strings.Get("nav_help"));
            SetNavLabel(NavAbout, NavAboutLabel, Strings.Get("nav_about"));
            if (_trayShowItem != null) _trayShowItem.Text = Strings.Get("tray_show");
            if (_trayConnectItem != null) _trayConnectItem.Text = Strings.Get("tray_connect");
            if (_trayDisconnectItem != null) _trayDisconnectItem.Text = Strings.Get("tray_disconnect");
            if (_traySettingsItem != null) _traySettingsItem.Text = Strings.Get("nav_settings");
            if (_trayGuideItem != null) _trayGuideItem.Text = Strings.Get("nav_help");
            if (_trayExitItem != null) _trayExitItem.Text = Strings.Get("tray_exit");
            UpdateTrayIcon();
        }

        // Sidebar brand: the final approved lockup artwork, light on
        // the light theme and the dedicated dark lockup on dark —
        // the same assets and swap rule as the About hero.
        private void ApplySidebarLockup()
        {
            SidebarLockupImage.Source = new BitmapImage(new Uri(
                "pack://application:,,,/Assets/lockup-" + (ThemeManager.IsDark ? "dark" : "light") + ".png"));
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

        // Selected nav item (design proposal 5, NavigationView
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
                kv.Value.SetResourceReference(Control.ForegroundProperty,
                    selected ? "PrimaryBrush" : "TextBrush");
            }
        }

        // Sub-pages (Network test, Logs, History, Geo) are shown inside
        // the Settings page's host in the full UI; this helper lets any
        // page ask the shell to open Settings at a given sub-page.
        public void ShowSettingsSubPage(string subPage)
        {
            ShowPage("settings");
            if (_pageCache.TryGetValue("settings", out var page) && page is SettingsPage settings)
            {
                settings.ShowSubPage(subPage);
            }
        }

        private void NavButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string name)
            {
                ShowPage(name);
            }
        }

        // ---- Toast (design proposal 9) ----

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
        public void ShowToast(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            int generation = ++_toastGeneration;
            ToastText.Text = message;
            AutomationProperties.SetName(ToastHost, message);
            ToastHost.Visibility = Visibility.Visible;
            ToastHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
            _toastTimer.Stop();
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
            MessageBox.Show(
                Strings.F("core_died_body", "reason", reason),
                Strings.Get("core_died_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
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
        }

        // ---- Tray + close behaviour (decision 18) ----

        private void SetupTrayIcon()
        {
            _trayIconColour = LoadAppIcon("unbar.ico");
            _trayIconGrey = LoadAppIcon("unbar-grey.ico");
            _trayIconIsColour = false;
            _trayIcon = new Forms.NotifyIcon
            {
                // Grey until the tunnel is established (Proxy ready);
                // coloured only while connected. Startup is always
                // disconnected, so the first icon shown is grey.
                Icon = _trayIconGrey,
                Text = "Unbar",
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            // Tray menu font matches the app font pass (whole-app
            // check 2026-12-11): the WinForms menu does not inherit
            // the WPF window font, so pin Segoe UI Semibold (the
            // Medium-equivalent family present since Windows 7;
            // Persian falls back through GDI as before). Colours
            // and renderer are untouched.
            menu.Font = new System.Drawing.Font("Segoe UI Semibold", 9.5f);
            _trayMenu = menu;
            _trayShowItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_show"), null, (sender, e) => { Show(); Activate(); });
            _trayConnectItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_connect"), null, async (sender, e) => { await TrayConnectAsync().ConfigureAwait(false); });
            _trayDisconnectItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_disconnect"), null, async (sender, e) => { await AppState.Current.Connection.DisconnectAsync().ConfigureAwait(false); });
            menu.Items.Add("-");
            _traySettingsItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("nav_settings"), null, (sender, e) => { Show(); Activate(); ShowPage("settings"); });
            _trayGuideItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("nav_help"), null, (sender, e) => { Show(); Activate(); ShowPage("help"); });
            menu.Items.Add("-");
            _trayExitItem = (Forms.ToolStripMenuItem)menu.Items.Add(Strings.Get("tray_exit"), null, async (sender, e) => { await ExitAppAsync().ConfigureAwait(false); });
            _trayIcon.ContextMenuStrip = menu;
            ApplyTrayTheme();
            _trayIcon.DoubleClick += (sender, e) => { Show(); Activate(); };
        }

        // Status poll feed for the tray speed tooltip. The core's
        // up/down are cumulative byte counters, so the live rate
        // is the delta over the real elapsed time between polls
        // (1 s visible, 5 s hidden without the speed tooltip).
        private void OnTrayStatus(ControlApiClient.StatusInfo status)
        {
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (status != null && connection != null && connection.IsConnected && status.Connected)
            {
                DateTime now = DateTime.UtcNow;
                if (_hasRateSample &&
                    status.Down >= _lastDownCounter && status.Up >= _lastUpCounter)
                {
                    double seconds = (now - _lastRateSampleAt).TotalSeconds;
                    if (seconds >= 0.2 && seconds <= 30)
                    {
                        _downRate = (status.Down - _lastDownCounter) / seconds;
                        _upRate = (status.Up - _lastUpCounter) / seconds;
                    }
                }
                _lastDownCounter = status.Down;
                _lastUpCounter = status.Up;
                _lastRateSampleAt = now;
                _hasRateSample = true;
            }
            UpdateTrayIcon();
        }

        // Tray state: coloured only while connected and established
        // (Proxy ready); grey in every other state (disconnected,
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
            if (!connected)
            {
                _hasRateSample = false;
                _downRate = 0;
                _upRate = 0;
            }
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
                tooltip += "  \u2193 " + FormatFullRate(_downRate) +
                    "  \u2191 " + FormatFullRate(_upRate);
            }
            // NotifyIcon.Text is capped (127 chars on .NET Framework).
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
            return SystemIcons.Application;
        }

        private async Task TrayConnectAsync()
        {
            var state = AppState.Current;
            var server = state.SelectedServer;
            if (server == null) return;
            Show();
            Activate();
            await state.Connection.ConnectAsync(server, state.Settings).ConfigureAwait(false);
        }

        // Closing the window goes to the tray and the proxy stays on
        // (decision 18). Real exit is only from the tray menu.
        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_exiting) return;
            e.Cancel = true;
            Hide();
            AppState.Current.OnLog("Window hidden to the tray (proxy stays on). Exit from the tray menu.");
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
            await connection.ShutdownAsync().ConfigureAwait(false);
            connection.Dispose();
            Dispatcher.Invoke(() =>
            {
                if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
                if (_trayIconColour != null && !object.ReferenceEquals(_trayIconColour, SystemIcons.Application))
                    _trayIconColour.Dispose();
                if (_trayIconGrey != null && !object.ReferenceEquals(_trayIconGrey, SystemIcons.Application) &&
                    !object.ReferenceEquals(_trayIconGrey, _trayIconColour))
                    _trayIconGrey.Dispose();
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
