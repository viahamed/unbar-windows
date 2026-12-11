using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
        private Forms.ContextMenuStrip _trayMenu;
        private Forms.ToolStripMenuItem _trayShowItem;
        private Forms.ToolStripMenuItem _trayConnectItem;
        private Forms.ToolStripMenuItem _trayDisconnectItem;
        private Forms.ToolStripMenuItem _traySettingsItem;
        private Forms.ToolStripMenuItem _trayGuideItem;
        private Forms.ToolStripMenuItem _trayExitItem;
        private bool _exiting;
        private string _currentPage = "home";

        public MainWindow()
        {
            InitializeComponent();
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
            AppState.Current.SettingsChanged += (s, args) => Dispatcher.Invoke(() => ApplyShellLanguage());
            AppState.Current.Connection.StatusUpdated += (s, args) => UpdateTrayIcon();
            AppState.Current.Connection.DisplayStatusChanged += (s, args) => UpdateTrayIcon();
            AppState.Current.Connection.ConnectionChanged += (s, args) => UpdateTrayIcon();
            UpdateTrayIcon();
            ThemeManager.ThemeChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                ApplyTrayTheme();
                ApplySidebarLockup();
                // The nav highlight brush is resolved in code, so it
                // must be re-resolved when the theme instances swap.
                PaintNavSelection();
            });
            ApplyShellLanguage();
            ApplySidebarLockup();
            SidebarVersionText.Text = "Unbar " + UpdateChecker.CurrentVersion;
            if (!string.IsNullOrWhiteSpace(App.StartupProxyRestoreSummary))
                AppState.Current.OnLog("Startup proxy restore: " + App.StartupProxyRestoreSummary);
            AppState.Current.OnLog("Unbar for Windows " + UpdateChecker.CurrentVersion + " — proxy-only (SOCKS + HTTP).");
            ShowPage("home");
            _ = EnsureCoreInBackgroundAsync();
        }

        private async Task EnsureCoreInBackgroundAsync()
        {
            // Start the core early (no secrets involved) so the first
            // Connect is fast; a failure is only logged, not fatal —
            // Connect retries EnsureCore.
            bool ok = await AppState.Current.Connection.EnsureCoreAsync().ConfigureAwait(false);
            if (ok)
            {
                Dispatcher.Invoke(() =>
                {
                    SidebarCoreText.Text = AppState.Current.Connection.CoreVersion ?? "core: started";
                });
            }
        }

        // Shell language: the window direction (RTL in Persian),
        // the nav button labels, and the tray menu texts. Fires on
        // every SettingsChanged (a language save re-renders the shell
        // and, through the pages' own subscriptions, every page).
        // Server names, zones and other user data are never translated.
        private void ApplyShellLanguage()
        {
            FlowDirection = Strings.Direction;
            // Version/core lines are LTR text (the core line ends in a
            // parenthesis); keep them on the start edge in both languages.
            TextAlignment sidebarAlign = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            SidebarVersionText.TextAlignment = sidebarAlign;
            SidebarCoreText.TextAlignment = sidebarAlign;
            NavHome.Content = Strings.Get("nav_home");
            NavServers.Content = Strings.Get("nav_servers");
            NavSettings.Content = Strings.Get("nav_settings");
            NavHelp.Content = Strings.Get("nav_help");
            NavAbout.Content = Strings.Get("nav_about");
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

        private void PaintNavSelection()
        {
            foreach (var kv in _navButtons)
            {
                bool selected = string.Equals(kv.Key, _currentPage, StringComparison.OrdinalIgnoreCase);
                kv.Value.Background = selected
                    ? (System.Windows.Media.Brush)FindResource("SurfaceVariantBrush")
                    : System.Windows.Media.Brushes.Transparent;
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
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (connection == null) return;
            // Polling continues (slower) while hidden so the tray
            // icon still turns grey/coloured on state changes made
            // from the tray or by the server going silent.
            connection.SetPollingCadence(IsVisible);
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

        // Tray state: coloured only while connected and established
        // (Proxy ready); grey in every other state (disconnected,
        // connecting, authenticating, not answering, blocked,
        // reconnecting, core dead). The window/taskbar icon and the
        // installer icon stay coloured; only the tray icon changes.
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
            if (colour != _trayIconIsColour)
            {
                _trayIconIsColour = colour;
                _trayIcon.Icon = colour ? _trayIconColour : _trayIconGrey;
            }
            _trayIcon.Text = "Unbar — " + DisplayStatusLabels.Label(display, Strings.IsPersian);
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
