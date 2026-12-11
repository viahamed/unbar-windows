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
        // "Show speed in the taskbar": a dynamic icon with the live
        // down/up rates, regenerated only when the displayed text
        // changes. Rates are deltas of the core's cumulative
        // up/down counters between status polls.
        private System.Drawing.Icon _traySpeedIcon;
        private string _traySpeedText;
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
                // The nav highlight brush is resolved in code, so it
                // must be re-resolved when the theme instances swap.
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
            ApplyPollingCadence();
        }

        private void ApplyPollingCadence()
        {
            var connection = AppState.Current != null ? AppState.Current.Connection : null;
            if (connection == null) return;
            // Polling continues (slower) while hidden so the tray
            // icon still turns grey/coloured on state changes made
            // from the tray or by the server going silent. With the
            // speed tray icon on it stays at 1 s while hidden.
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

        // Status poll feed for the tray speed icon. The core's
        // up/down are cumulative byte counters, so the live rate
        // is the delta over the real elapsed time between polls
        // (1 s visible, 5 s hidden without the speed icon).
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
        // state shows a dynamic icon with the live down/up rates
        // instead of the static coloured icon; every other state
        // (and the setting off) keeps the coloured/grey rule.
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
            if (speedOn && colour)
            {
                string downLine = FormatTrayRate(_downRate);
                string upLine = FormatTrayRate(_upRate);
                string key = downLine + "|" + upLine;
                if (_traySpeedIcon == null || key != _traySpeedText)
                {
                    System.Drawing.Icon fresh = CreateSpeedIcon(downLine, upLine);
                    if (fresh != null)
                    {
                        System.Drawing.Icon old = _traySpeedIcon;
                        _traySpeedIcon = fresh;
                        _traySpeedText = key;
                        _trayIcon.Icon = fresh;
                        if (old != null) old.Dispose();
                    }
                }
                else if (!object.ReferenceEquals(_trayIcon.Icon, _traySpeedIcon))
                {
                    _trayIcon.Icon = _traySpeedIcon;
                }
                _trayIconIsColour = true;
                tooltip += "  \u2193 " + FormatFullRate(_downRate) +
                    "  \u2191 " + FormatFullRate(_upRate);
            }
            else if (colour != _trayIconIsColour ||
                     object.ReferenceEquals(_trayIcon.Icon, _traySpeedIcon))
            {
                _trayIconIsColour = colour;
                _trayIcon.Icon = colour ? _trayIconColour : _trayIconGrey;
            }
            // NotifyIcon.Text is capped (127 chars on .NET Framework).
            if (tooltip.Length > 120) tooltip = tooltip.Substring(0, 120);
            _trayIcon.Text = tooltip;
        }

        // Compact rate for the 32 px tray icon: "512B", "96K",
        // "340K", "1.2M", "12M", "1.0G" (bytes per second).
        private static string FormatTrayRate(double bytesPerSecond)
        {
            if (bytesPerSecond < 0) bytesPerSecond = 0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (bytesPerSecond < 1024)
                return ((long)bytesPerSecond).ToString(inv) + "B";
            double kb = bytesPerSecond / 1024.0;
            if (kb < 100) return kb.ToString("F0", inv) + "K";
            if (kb < 1000) return kb.ToString("F0", inv) + "K";
            double mb = kb / 1024.0;
            if (mb < 10) return mb.ToString("F1", inv) + "M";
            if (mb < 1000) return mb.ToString("F0", inv) + "M";
            return (mb / 1024.0).ToString("F1", inv) + "G";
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

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);

        // Dynamic tray icon: brand-blue rounded square, white bold
        // down rate over up rate, small direction triangles drawn
        // as shapes (arrow glyphs are not in every UI font). The
        // HICON from GetHicon is cloned and the handle destroyed,
        // so regenerating on rate changes leaks no GDI handles.
        private static System.Drawing.Icon CreateSpeedIcon(string downLine, string upLine)
        {
            try
            {
                using (var bitmap = new System.Drawing.Bitmap(32, 32))
                using (var g = System.Drawing.Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    using (var path = new System.Drawing.Drawing2D.GraphicsPath())
                    {
                        const int r = 7;
                        path.AddArc(0, 0, r * 2, r * 2, 180, 90);
                        path.AddArc(32 - r * 2, 0, r * 2, r * 2, 270, 90);
                        path.AddArc(32 - r * 2, 32 - r * 2, r * 2, r * 2, 0, 90);
                        path.AddArc(0, 32 - r * 2, r * 2, r * 2, 90, 90);
                        path.CloseFigure();
                        using (var bg = new System.Drawing.SolidBrush(
                            System.Drawing.Color.FromArgb(0x1A, 0x5B, 0xAA)))
                        {
                            g.FillPath(bg, path);
                        }
                    }
                    DrawSpeedLine(g, downLine, 1.5f, true);
                    DrawSpeedLine(g, upLine, 16.5f, false);
                    IntPtr handle = bitmap.GetHicon();
                    try
                    {
                        using (var fromHandle = System.Drawing.Icon.FromHandle(handle))
                        {
                            return (System.Drawing.Icon)fromHandle.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(handle);
                    }
                }
            }
            catch (Exception)
            {
                // The tray icon must never break the app; the caller
                // keeps the previous icon on failure.
                return null;
            }
        }

        private static void DrawSpeedLine(System.Drawing.Graphics g, string text,
            float top, bool down)
        {
            // Shrink the font until triangle + text fit the 32 px tile.
            float size = 11f;
            System.Drawing.Font font = null;
            System.Drawing.SizeF measured;
            while (true)
            {
                if (font != null) font.Dispose();
                font = new System.Drawing.Font("Segoe UI", size,
                    System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                measured = g.MeasureString(text, font);
                if (measured.Width <= 23f || size <= 7.5f) break;
                size -= 0.5f;
            }
            using (font)
            using (var white = new System.Drawing.SolidBrush(System.Drawing.Color.White))
            {
                float totalWidth = 6f + measured.Width;
                float x = (32f - totalWidth) / 2f;
                float cy = top + 7f;
                var tri = down
                    ? new[]
                    {
                        new System.Drawing.PointF(x, cy - 3f),
                        new System.Drawing.PointF(x + 6f, cy - 3f),
                        new System.Drawing.PointF(x + 3f, cy + 3f)
                    }
                    : new[]
                    {
                        new System.Drawing.PointF(x, cy + 3f),
                        new System.Drawing.PointF(x + 6f, cy + 3f),
                        new System.Drawing.PointF(x + 3f, cy - 3f)
                    };
                g.FillPolygon(white, tri);
                g.DrawString(text, font, white, x + 6f, top + (14f - measured.Height) / 2f);
            }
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
                if (_traySpeedIcon != null) _traySpeedIcon.Dispose();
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
