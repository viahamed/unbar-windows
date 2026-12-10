using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
            SidebarVersionText.Text = "Unbar " + UpdateChecker.CurrentVersion + " (test build — full UI)";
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
            foreach (var kv in _navButtons)
            {
                bool selected = string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase);
                kv.Value.Background = selected
                    ? (Brush)FindResource("SurfaceVariantBrush")
                    : Brushes.Transparent;
            }
            if (page is IPageRefreshable refreshable) refreshable.Refresh();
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
            MessageBox.Show(
                "The Unbar core stopped unexpectedly (" + reason + ").\n" +
                "The system proxy was restored. Press Connect to try again.",
                "Unbar — core stopped", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowPage(_currentPage);
        }

        // ---- Poll backoff when hidden (1.0.5 optimization: no busy loops
        // while the window is in the tray). ----

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (connection == null) return;
            if (IsVisible) connection.StartPolling();
            else connection.StopPolling();
        }

        // ---- Tray + close behaviour (decision 18) ----

        private void SetupTrayIcon()
        {
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = SystemIcons.Application, // Placeholder: the real Ub icon is a full-UI item.
                Text = "Unbar — SOCKS",
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show window", null, (sender, e) => { Show(); Activate(); });
            menu.Items.Add("Connect", null, async (sender, e) => { await TrayConnectAsync().ConfigureAwait(false); });
            menu.Items.Add("Disconnect", null, async (sender, e) => { await AppState.Current.Connection.DisconnectAsync().ConfigureAwait(false); });
            menu.Items.Add("-");
            menu.Items.Add("Settings", null, (sender, e) => { Show(); Activate(); ShowPage("settings"); });
            menu.Items.Add("Guide", null, (sender, e) => { Show(); Activate(); ShowPage("help"); });
            menu.Items.Add("-");
            menu.Items.Add("Exit", null, async (sender, e) => { await ExitAppAsync().ConfigureAwait(false); });
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += (sender, e) => { Show(); Activate(); };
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
