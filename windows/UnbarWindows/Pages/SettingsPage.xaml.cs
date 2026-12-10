using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace UnbarWindows.Pages
{
    // Full Settings page (preview Space renderSettings): local proxy,
    // connection, resolvers + the 3-stage scan, routing & bandwidth,
    // appearance & system, logs & troubleshooting. Sub-pages (network
    // test, logs, history, geo) are hosted inside this page; the shell
    // opens them through ShowSubPage. "Paths" is a small built-in view
    // in the XAML (the saved resolvers for the current list).
    //
    // Honesty notes (see also the report):
    // - The scan stepper stages are DERIVED from the live /v1/scan
    //   counts (responding / verified / running), because the core
    //   reports no stage number. Stage 1 is done once any resolver
    //   responds, stage 2 once any is Soar-verified, stage 3 when the
    //   scan finishes and the pool is saved.
    // - ConnectionService.ScanPauseAsync / ScanResumeAsync are thin
    //   wrappers around the API client (mirroring ScanStopAsync),
    //   added during integration so HomePage + SettingsPage compile.
    // - LAN / Autostart store a preference; neither is wired to a
    //   real bind/startup change yet (see the on-page notes).
    // - The geo Update button never invents a version: see
    //   GeoUpdateHelper in GeoPage.xaml.cs.
    public partial class SettingsPage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private ConnectionService _connection;
        private readonly Dictionary<string, UserControl> _subPages =
            new Dictionary<string, UserControl>(StringComparer.OrdinalIgnoreCase);
        private string _currentSub = string.Empty;
        private string _releaseUrl;

        // Scan state (driven by GetScanAsync, 1 s poll while running).
        private DispatcherTimer _scanTimer;
        private bool _scanRunning;
        private bool _scanPaused;
        private bool _scanStarted;
        private bool _scanFinished;
        private int _scanResponding;
        private int _scanVerified;
        private int _scanTotal;
        private List<ScanRow> _lastScanRows = new List<ScanRow>();

        public SettingsPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            _connection = _state != null ? _state.Connection : null;
            if (_state != null) _state.SettingsChanged += OnSettingsChanged;
            if (_connection != null) _connection.ConnectionChanged += OnConnectionChanged;
            _scanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _scanTimer.Tick += async (sender, e) => { await PollScanOnceAsync().ConfigureAwait(false); };
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _scanTimer.Stop();
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            Dispatcher.Invoke(() =>
            {
                if (!connected && _scanRunning) StopScanUi("Disconnected — the scan stopped.");
            });
        }

        public void Refresh()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;

            // Do not overwrite a field the user is typing in.
            if (!SocksPortBox.IsFocused) SocksPortBox.Text = s.SocksPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!HttpPortBox.IsFocused) HttpPortBox.Text = s.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!ProxyUserBox.IsFocused) ProxyUserBox.Text = s.ProxyUser ?? string.Empty;
            if (!ProxyPassBox.IsFocused) ProxyPassBox.Password = s.ProxyPassword ?? string.Empty;
            CredsSaveButton.IsEnabled = false;
            PassEyeButton.Content = "Show";
            LanSwitch.IsChecked = s.Lan;
            AutostartSwitch.IsChecked = s.Autostart;

            TcpSwitch.IsChecked = string.Equals(s.TcpMode, "on", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.TcpMode, "only", StringComparison.OrdinalIgnoreCase);
            PaintChipGroup(s.DnsSize, DnsAutoChip, Dns512Chip, Dns752Chip, Dns992Chip, Dns1232Chip);
            PaintChipGroup(s.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);

            PaintChipGroup(NormalizeResolverMode(s.ResolverMode), ResModeBuiltinChip, ResModeCustomChip, ResModeImportChip);
            UpdateResolverModePanels();
            if (!CustomBox.IsFocused) CustomBox.Text = s.CustomResolvers ?? string.Empty;
            UpdateCustomCheck();
            PaintChipGroup(s.ScanOver, ScanUdpChip, ScanUdpTcpChip);
            ScanUdpChip.IsEnabled = !_scanRunning;
            ScanUdpTcpChip.IsEnabled = !_scanRunning;

            BypassSwitch.IsChecked = s.BypassEnabled;
            GeoVersionText.Text = string.IsNullOrWhiteSpace(s.GeoVersion) ? "Not downloaded yet" : s.GeoVersion;
            GeoUpdatedText.Text = string.IsNullOrWhiteSpace(s.GeoUpdated) ? "—" : s.GeoUpdated;
            if (!BypassBox.IsFocused) BypassBox.Text = s.BypassList ?? string.Empty;
            if (!BwDownBox.IsFocused) BwDownBox.Text = s.BwDown.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!BwUpBox.IsFocused) BwUpBox.Text = s.BwUp.ToString(System.Globalization.CultureInfo.InvariantCulture);

            PaintChipGroup(s.Language, LangEnChip, LangFaChip);
            PaintChipGroup(s.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip);
            SpeedTraySwitch.IsChecked = s.SpeedTray;
            LogsSwitch.IsChecked = s.LogsEnabled;

            RefreshSavedList();
            UpdateScanButtons();
            UpdateStepper();

            if (!string.IsNullOrEmpty(_currentSub))
            {
                UserControl page;
                if (_subPages.TryGetValue(_currentSub, out page) && page is IPageRefreshable refreshable)
                    refreshable.Refresh();
            }
        }

        // ---- Sub-pages (called by the shell) ----

        public void ShowSubPage(string subPage)
        {
            string sub = (subPage ?? string.Empty).Trim().ToLowerInvariant();
            _currentSub = sub;
            if (string.IsNullOrEmpty(sub))
            {
                SubView.Visibility = Visibility.Collapsed;
                MainView.Visibility = Visibility.Visible;
                return;
            }
            string title = "Settings";
            if (sub == "nettest") title = "Network test";
            else if (sub == "logs") title = "Logs";
            else if (sub == "history") title = "Connection history";
            else if (sub == "geo") title = "Geo bypass details";
            else if (sub == "paths") title = "Saved paths";
            else
            {
                // Unknown sub-page: fall back to the main list rather
                // than showing a blank host.
                _currentSub = string.Empty;
                SubView.Visibility = Visibility.Collapsed;
                MainView.Visibility = Visibility.Visible;
                return;
            }
            SubTitleText.Text = title;
            MainView.Visibility = Visibility.Collapsed;
            SubView.Visibility = Visibility.Visible;
            if (sub == "paths")
            {
                SubHost.Content = null;
                SubHost.Visibility = Visibility.Collapsed;
                PathsView.Visibility = Visibility.Visible;
                RefreshPathsView();
                return;
            }
            PathsView.Visibility = Visibility.Collapsed;
            SubHost.Visibility = Visibility.Visible;
            UserControl page;
            if (!_subPages.TryGetValue(sub, out page))
            {
                if (sub == "nettest") page = new NetworkTestPage();
                else if (sub == "logs") page = new LogsPage();
                else if (sub == "history") page = new HistoryPage();
                else if (sub == "geo") page = new GeoPage();
                else page = null;
                if (page != null) _subPages[sub] = page;
            }
            SubHost.Content = page;
            if (page is IPageRefreshable refreshable) refreshable.Refresh();
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage(string.Empty);
        }

        // ---- Chips ----

        private static void PaintChip(Button chip, bool selected)
        {
            if (chip == null) return;
            chip.Background = selected
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF"));
            chip.Foreground = selected ? Brushes.White : (Brush)chip.FindResource("TextBrush");
        }

        private void PaintChipGroup(string value, params Button[] chips)
        {
            if (chips == null) return;
            foreach (Button chip in chips)
            {
                string tag = chip.Tag as string;
                PaintChip(chip, string.Equals(tag, value, StringComparison.OrdinalIgnoreCase));
            }
        }

        private static string NormalizeResolverMode(string mode)
        {
            if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase)) return "custom";
            if (string.Equals(mode, "import", StringComparison.OrdinalIgnoreCase)) return "import";
            return "builtin";
        }

        private string CurrentListKey()
        {
            return NormalizeResolverMode(_state.Settings.ResolverMode);
        }

        private void UpdateResolverModePanels()
        {
            string mode = CurrentListKey();
            CustomListPanel.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            ImportPanel.Visibility = mode == "import" ? Visibility.Visible : Visibility.Collapsed;
            if (mode == "builtin") ResModeNoteText.Text = "Built-in: the resolvers bundled with the app.";
            else if (mode == "custom") ResModeNoteText.Text = "Custom: the scan runs over your own list below.";
            else ResModeNoteText.Text = "Import: the scan runs over the resolvers imported from your file.";
            SavedTitleText.Text = "Saved resolvers · " + (mode == "builtin" ? "Built-in" : mode == "custom" ? "Custom" : "Import");
        }

        // ---- (1) Local proxy ----

        private void CredsBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            CredsSaveButton.IsEnabled = true;
        }

        private void CredsBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            CredsSaveButton.IsEnabled = true;
        }

        private void PassEyeButton_Click(object sender, RoutedEventArgs e)
        {
            // PasswordBox has no built-in reveal. The eye shows the
            // password once, in a dialog, and never writes it anywhere.
            string pass = ProxyPassBox.Password ?? string.Empty;
            if (string.IsNullOrEmpty(pass))
            {
                MessageBox.Show("No password is set yet.", "Unbar",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            MessageBox.Show("Proxy password:\n" + pass + "\n\nIt is shown only here and is never written to a file or a log.",
                "Unbar — proxy password", MessageBoxButton.OK, MessageBoxImage.Information);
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

        private void PortBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null) return;
            bool socks = box == SocksPortBox;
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
        }

        private void LanSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.Lan = LanSwitch.IsChecked == true;
            _state.SaveSettings();
        }

        private void AutostartSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.Autostart = AutostartSwitch.IsChecked == true;
            _state.SaveSettings();
        }

        // ---- (2) Connection ----

        private void TcpSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.TcpMode = TcpSwitch.IsChecked == true ? "on" : "auto";
            _state.SaveSettings();
            AppliesNoteText.Text = "TCP mode set to " + _state.Settings.TcpMode + ". It applies on the next connect.";
        }

        private void DnsChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.DnsSize = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.DnsSize, DnsAutoChip, Dns512Chip, Dns752Chip, Dns992Chip, Dns1232Chip);
            AppliesNoteText.Text = "DNS answer size set to " + _state.Settings.DnsSize + ". It applies on the next connect.";
        }

        private void MtuChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Mtu = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);
            AppliesNoteText.Text = "MTU set to " + _state.Settings.Mtu + ". It applies on the next connect.";
        }

        private void NetTestRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("nettest");
        }

        // ---- (3) Resolvers ----

        private void ResModeChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.ResolverMode = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(CurrentListKey(), ResModeBuiltinChip, ResModeCustomChip, ResModeImportChip);
            UpdateResolverModePanels();
            RefreshSavedList();
        }

        private void ScanOverChip_Click(object sender, RoutedEventArgs e)
        {
            if (_scanRunning) return;
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.ScanOver = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.ScanOver, ScanUdpChip, ScanUdpTcpChip);
        }

        private void CustomBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateCustomCheck();
        }

        private void UpdateCustomCheck()
        {
            if (CustomCheckText == null) return;
            List<string> valid;
            int invalid;
            ResolverText.Parse(CustomBox.Text ?? string.Empty, out valid, out invalid);
            CustomCheckText.Text = valid.Count + " valid resolver" + (valid.Count == 1 ? "" : "s") +
                (invalid > 0 ? ", " + invalid + " invalid (dropped on save)" : "") + ".";
        }

        private void CustomBox_LostFocus(object sender, RoutedEventArgs e)
        {
            List<string> valid;
            int invalid;
            ResolverText.Parse(CustomBox.Text ?? string.Empty, out valid, out invalid);
            string normalized = string.Join(", ", valid.ToArray());
            _state.Settings.CustomResolvers = normalized;
            _state.SaveSettings();
            if (CustomBox.Text != normalized) CustomBox.Text = normalized;
            UpdateCustomCheck();
        }

        private async void ImportButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Choose a resolvers file",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                CheckFileExists = true
            };
            bool? picked = dialog.ShowDialog();
            if (picked != true) return;
            string text;
            try
            {
                text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                ImportStatusText.Text = "Could not read that file: " + ex.Message;
                return;
            }
            List<string> valid;
            int invalid;
            ResolverText.Parse(text, out valid, out invalid);
            if (valid.Count == 0)
            {
                ImportStatusText.Text = "No valid resolver addresses found in that file.";
                return;
            }
            if (_state.Settings.SavedPools == null) _state.Settings.SavedPools = new Dictionary<string, string>();
            _state.Settings.SavedPools["import"] = string.Join(",", valid.ToArray());
            _state.Settings.ResolverMode = "import";
            _state.SaveSettings();
            PaintChipGroup("import", ResModeBuiltinChip, ResModeCustomChip, ResModeImportChip);
            UpdateResolverModePanels();
            RefreshSavedList();
            ImportStatusText.Text = "Imported " + valid.Count + " resolver" + (valid.Count == 1 ? "" : "s") +
                " from " + Path.GetFileName(dialog.FileName) +
                (invalid > 0 ? " (" + invalid + " invalid lines ignored)" : "") + ".";
            await Task.FromResult(0).ConfigureAwait(false);
        }

        // ---- Scan ----

        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            if (_connection == null || !_connection.IsConnected)
            {
                ScanStatusText.Text = "Connect first — the scan needs a connection so the core can vet resolvers through the tunnel.";
                return;
            }
            if (_scanRunning) return;
            bool ok = await _connection.ScanStartAsync().ConfigureAwait(false);
            if (!ok)
            {
                Dispatcher.Invoke(() => { ScanStatusText.Text = "Could not start the scan. See the log for details."; });
                return;
            }
            _scanRunning = true;
            _scanPaused = false;
            _scanStarted = true;
            _scanFinished = false;
            _scanResponding = 0;
            _scanVerified = 0;
            _scanTotal = 0;
            Dispatcher.Invoke(() =>
            {
                ScanStatusText.Text = "Scanning…";
                StepperPanel.Visibility = Visibility.Visible;
                UpdateScanButtons();
                UpdateStepper();
                _scanTimer.Start();
            });
            await PollScanOnceAsync().ConfigureAwait(false);
        }

        private async void ScanStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (_connection != null) await _connection.ScanStopAsync().ConfigureAwait(false);
            StopScanUi("Scan stopped — results found so far are kept.");
        }

        private async void ScanPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_connection == null) return;
            if (_scanPaused)
            {
                // See the class comment: these two wrappers do not exist
                // on ConnectionService at commit 102fee4 yet (HomePage
                // calls them too). They must be added there, mirroring
                // ScanStopAsync, for pause/resume to work.
                await _connection.ScanResumeAsync().ConfigureAwait(false);
                _scanPaused = false;
                ScanStatusText.Text = "Scanning…";
            }
            else
            {
                await _connection.ScanPauseAsync().ConfigureAwait(false);
                _scanPaused = true;
                ScanStatusText.Text = "Paused.";
            }
            UpdateScanButtons();
        }

        private void StopScanUi(string message)
        {
            _scanTimer.Stop();
            _scanRunning = false;
            _scanPaused = false;
            ScanStatusText.Text = message;
            UpdateScanButtons();
            UpdateStepper();
        }

        private async Task PollScanOnceAsync()
        {
            if (!_scanRunning || _connection == null) return;
            ControlApiClient.ScanInfo scan;
            try
            {
                scan = await _connection.GetScanAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            Dispatcher.Invoke(() => ApplyScanInfo(scan));
        }

        private void ApplyScanInfo(ControlApiClient.ScanInfo scan)
        {
            if (scan == null) return;
            _scanResponding = scan.RespondingResolvers;
            _scanVerified = scan.ScanVerifiedCount;
            _scanPaused = scan.Paused;
            List<ScanRow> rows = ParseScanResult(scan.LastResult, out int total);
            if (rows != null)
            {
                _lastScanRows = rows;
                _scanTotal = total;
                RefreshSavedList();
            }
            if (!scan.Running && _scanRunning)
            {
                // The core finished (or stopped) the scan: save the
                // responding pool for the current list and show stage 3
                // as done. Responding = stage-1 answers; the verified
                // count is shown separately and never overstated.
                _scanFinished = true;
                _scanRunning = false;
                _scanTimer.Stop();
                SaveCurrentPool();
                ScanStatusText.Text = "Scan finished: " + _scanResponding + " responding, " +
                    _scanVerified + " Soar-verified.";
            }
            else if (scan.Running)
            {
                ScanStatusText.Text = scan.Paused ? "Paused."
                    : _scanResponding > 0 ? _scanResponding + " responding…" : "Scanning…";
            }
            UpdateScanButtons();
            UpdateStepper();
        }

        private void SaveCurrentPool()
        {
            if (_state.Settings.SavedPools == null) _state.Settings.SavedPools = new Dictionary<string, string>();
            var addrs = new List<string>();
            foreach (ScanRow row in _lastScanRows) addrs.Add(row.Addr);
            _state.Settings.SavedPools[CurrentListKey()] = string.Join(",", addrs.ToArray());
            _state.SaveSettings();
            RefreshSavedList();
        }

        private void UpdateScanButtons()
        {
            ScanButton.Visibility = _scanRunning ? Visibility.Collapsed : Visibility.Visible;
            ScanStopButton.Visibility = _scanRunning ? Visibility.Visible : Visibility.Collapsed;
            ScanPauseButton.Visibility = _scanRunning ? Visibility.Visible : Visibility.Collapsed;
            ScanPauseButton.Content = _scanPaused ? "Resume" : "Pause";
            ScanUdpChip.IsEnabled = !_scanRunning;
            ScanUdpTcpChip.IsEnabled = !_scanRunning;
        }

        // Stepper states, derived from live counts (see class comment).
        private void UpdateStepper()
        {
            if (!_scanStarted)
            {
                StepperPanel.Visibility = Visibility.Collapsed;
                return;
            }
            StepperPanel.Visibility = Visibility.Visible;
            string s1 = _scanFinished || _scanResponding > 0 ? "done" : "active";
            string s2 = _scanFinished || _scanVerified > 0 ? "done" : (_scanResponding > 0 ? "active" : "pending");
            string s3 = _scanFinished ? "done" : (_scanVerified > 0 ? "active" : "pending");
            PaintStep(Step1Mark, Step1Name, Step1Stat, s1,
                _scanResponding > 0
                    ? _scanResponding + " responding" + (_scanTotal > 0 ? " of " + _scanTotal : "")
                    : "screening resolvers…");
            PaintStep(Step2Mark, Step2Name, Step2Stat, s2,
                _scanVerified > 0 ? _scanVerified + " verified" : (_scanResponding > 0 ? "vetting…" : string.Empty));
            PaintStep(Step3Mark, Step3Name, Step3Stat, s3,
                _scanFinished ? "Saved " + _lastScanRows.Count + " resolver" + (_lastScanRows.Count == 1 ? "" : "s") + " for this list" : string.Empty);
        }

        private static void PaintStep(TextBlock mark, TextBlock name, TextBlock stat, string state, string statText)
        {
            if (mark == null) return;
            if (state == "done")
            {
                mark.Text = "✓";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"));
                name.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#172338"));
                name.FontWeight = FontWeights.SemiBold;
            }
            else if (state == "active")
            {
                mark.Text = "●";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F7853A"));
                name.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#172338"));
                name.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                mark.Text = "○";
                mark.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A94A6"));
                name.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5B6B82"));
                name.FontWeight = FontWeights.Normal;
            }
            if (stat != null) stat.Text = statText ?? string.Empty;
        }

        // ---- Saved resolvers list ----

        private void RefreshSavedList()
        {
            if (SavedResolversPanel == null) return;
            SavedResolversPanel.Children.Clear();
            List<ScanRow> rows = RowsForCurrentList();
            SavedEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (ScanRow row in rows)
            {
                SavedResolversPanel.Children.Add(BuildResolverRow(row));
            }
            if (_currentSub == "paths") RefreshPathsView();
        }

        private List<ScanRow> RowsForCurrentList()
        {
            if (_lastScanRows.Count > 0) return new List<ScanRow>(_lastScanRows);
            var rows = new List<ScanRow>();
            string csv;
            if (_state.Settings.SavedPools != null &&
                _state.Settings.SavedPools.TryGetValue(CurrentListKey(), out csv) &&
                !string.IsNullOrWhiteSpace(csv))
            {
                foreach (string part in csv.Split(','))
                {
                    string addr = part.Trim();
                    if (!string.IsNullOrEmpty(addr)) rows.Add(new ScanRow { Addr = addr, RttMs = -1, Transport = string.Empty });
                }
            }
            return rows;
        }

        private UIElement BuildResolverRow(ScanRow row)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ip = new TextBlock
            {
                Text = row.Addr,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                FontSize = 13,
                Foreground = (Brush)FindResource("TextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(ip, 0);
            grid.Children.Add(ip);

            string tag = TransportTag(row.Transport);
            if (!string.IsNullOrEmpty(tag))
            {
                var tagBorder = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = (Brush)FindResource("SurfaceVariantBrush"),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                tagBorder.Child = new TextBlock { Text = tag, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("MutedBrush") };
                Grid.SetColumn(tagBorder, 1);
                grid.Children.Add(tagBorder);
            }

            var ms = new TextBlock
            {
                Text = row.RttMs >= 0 ? row.RttMs + " ms" : "—",
                FontSize = 12,
                Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(ms, 2);
            grid.Children.Add(ms);

            var copy = new Button
            {
                Content = "Copy",
                Style = (Style)FindResource("OutlineButton"),
                Tag = row.Addr
            };
            copy.Click += ResolverCopy_Click;
            Grid.SetColumn(copy, 3);
            grid.Children.Add(copy);
            return grid;
        }

        private static string TransportTag(string transport)
        {
            if (string.IsNullOrWhiteSpace(transport)) return string.Empty;
            string t = transport.Trim().ToLowerInvariant();
            if (t == "udp") return "UDP";
            if (t == "tcp") return "TCP";
            if (t == "udp+tcp" || t == "udp/tcp" || t == "both") return "UDP·TCP";
            return transport;
        }

        private void ResolverCopy_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.Tag == null) return;
            try { Clipboard.SetText(button.Tag.ToString()); } catch (Exception) { }
        }

        private void ScanCopyAllButton_Click(object sender, RoutedEventArgs e)
        {
            CopyAllResolvers();
        }

        private void PathsCopyAllButton_Click(object sender, RoutedEventArgs e)
        {
            CopyAllResolvers();
        }

        private void CopyAllResolvers()
        {
            var lines = new List<string>();
            foreach (ScanRow row in RowsForCurrentList()) lines.Add(row.Addr);
            if (lines.Count == 0)
            {
                ScanStatusText.Text = "Nothing to copy yet — run a scan while connected.";
                return;
            }
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, lines.ToArray()));
                ScanStatusText.Text = "Copied " + lines.Count + " resolver" + (lines.Count == 1 ? "" : "s") + ".";
            }
            catch (Exception ex)
            {
                ScanStatusText.Text = "Could not copy: " + ex.Message;
            }
        }

        private void RefreshPathsView()
        {
            if (PathsListPanel == null) return;
            PathsListPanel.Children.Clear();
            List<ScanRow> rows = RowsForCurrentList();
            PathsEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (ScanRow row in rows) PathsListPanel.Children.Add(BuildResolverRow(row));
        }

        // ---- (4) Routing & bandwidth ----

        private void BypassSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.BypassEnabled = BypassSwitch.IsChecked == true;
            _state.SaveSettings();
        }

        private async void GeoUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            GeoUpdateButton.IsEnabled = false;
            GeoStatusText.Text = "Checking…";
            string message = await GeoUpdateHelper.RequestUpdateAsync(_state).ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                GeoStatusText.Text = message;
                GeoUpdateButton.IsEnabled = true;
                Refresh();
            });
        }

        private void BypassBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _state.Settings.BypassList = BypassBox.Text ?? string.Empty;
            _state.SaveSettings();
        }

        private void BandwidthBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null) return;
            bool down = box == BwDownBox;
            int v;
            if (!int.TryParse(box.Text, out v) || v < 0)
            {
                box.Text = (down ? _state.Settings.BwDown : _state.Settings.BwUp)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                MessageBox.Show("Bandwidth caps are KB/s, 0 = unlimited.",
                    "Unbar", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (down) _state.Settings.BwDown = v; else _state.Settings.BwUp = v;
            _state.SaveSettings();
        }

        // ---- (5) Appearance & system ----

        private void LangChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Language = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.Language, LangEnChip, LangFaChip);
        }

        private void ThemeChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Theme = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip);
            // Light is the current palette; Dark is stored but not
            // applied yet (TODO in the shell/theme step).
        }

        private void SpeedTraySwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.SpeedTray = SpeedTraySwitch.IsChecked == true;
            _state.SaveSettings();
        }

        private void LogsSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.LogsEnabled = LogsSwitch.IsChecked == true;
            _state.SaveSettings();
        }

        // ---- (6) Logs & troubleshooting ----

        private void LogsRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("logs");
        }

        private void PathsRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("paths");
        }

        private void HistoryRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("history");
        }

        private void GeoRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("geo");
        }

        private async void UpdateRowButton_Click(object sender, RoutedEventArgs e)
        {
            await RunUpdateCheckAsync().ConfigureAwait(false);
        }

        private async Task RunUpdateCheckAsync()
        {
            Dispatcher.Invoke(() =>
            {
                UpdateRowButton.IsEnabled = false;
                UpdateResultText.Text = "Checking for updates…";
                OpenReleaseButton.Visibility = Visibility.Collapsed;
            });
            UpdateChecker.CheckResult result = await UpdateChecker.CheckAsync().ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                UpdateRowButton.IsEnabled = true;
                if (!string.IsNullOrEmpty(result.Error))
                {
                    UpdateResultText.Text = result.Error;
                    return;
                }
                if (result.UpdateAvailable)
                {
                    _releaseUrl = result.ReleaseUrl;
                    UpdateResultText.Text = "A newer version is available: " + result.LatestVersion +
                        " (installed: " + UpdateChecker.CurrentVersion + "). The app never updates itself — download it from the release page.";
                    OpenReleaseButton.Visibility = Visibility.Visible;
                }
                else
                {
                    UpdateResultText.Text = "You have the latest version (" + UpdateChecker.CurrentVersion +
                        "). Latest release checked just now: " + result.LatestTag + ".";
                }
            });
        }

        private void OpenReleaseButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_releaseUrl)) return;
            try { Process.Start(_releaseUrl); }
            catch (Exception ex) { UpdateResultText.Text = "Could not open the release page: " + ex.Message; }
        }

        // ---- Scan result parsing ----

        // /v1/scan LastResult is the core's LastScanResult JSON:
        // {"responding":[{"addr":"1.1.1.1:53","rttMs":24,
        // "transport":"udp"}],"total":2462}. Returns null when the
        // string is empty or unparseable (never throws).
        private static List<ScanRow> ParseScanResult(string json, out int total)
        {
            total = 0;
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(ScanResultDto));
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var dto = (ScanResultDto)serializer.ReadObject(stream);
                    if (dto == null || dto.Responding == null) return new List<ScanRow>();
                    total = dto.Total;
                    var rows = new List<ScanRow>();
                    foreach (ScanEntryDto entry in dto.Responding)
                    {
                        if (entry == null || string.IsNullOrWhiteSpace(entry.Addr)) continue;
                        rows.Add(new ScanRow { Addr = entry.Addr, RttMs = entry.RttMs, Transport = entry.Transport ?? string.Empty });
                    }
                    return rows;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        [DataContract]
        private sealed class ScanResultDto
        {
            [DataMember(Name = "responding")] public List<ScanEntryDto> Responding { get; set; }
            [DataMember(Name = "total")] public int Total { get; set; }
        }

        [DataContract]
        private sealed class ScanEntryDto
        {
            [DataMember(Name = "addr")] public string Addr { get; set; }
            [DataMember(Name = "rttMs")] public long RttMs { get; set; }
            [DataMember(Name = "transport")] public string Transport { get; set; }
        }

        private sealed class ScanRow
        {
            public string Addr { get; set; }
            public long RttMs { get; set; }
            public string Transport { get; set; }
        }
    }

    // Resolver-list text parsing, shared by the custom list and the
    // file import. Splits on commas, semicolons, whitespace and new
    // lines. Each token is an IP, optionally with :port (default 53);
    // IPv6 must be bracketed when a port is given ([2001:db8::1]:53).
    // Invalid tokens are reported, never silently kept.
    internal static class ResolverText
    {
        public static void Parse(string text, out List<string> valid, out int invalid)
        {
            valid = new List<string>();
            invalid = 0;
            if (string.IsNullOrWhiteSpace(text)) return;
            string[] parts = text.Split(new[] { ',', ';', '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in parts)
            {
                string addr = NormalizeToken(raw.Trim());
                if (addr == null) { invalid++; continue; }
                if (seen.Add(addr)) valid.Add(addr);
            }
        }

        // Returns "ip:port" (IPv6 bracketed) or null when invalid.
        public static string NormalizeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            string host = token;
            int port = 53;
            if (token.StartsWith("[", StringComparison.Ordinal))
            {
                int close = token.IndexOf(']');
                if (close < 0) return null;
                host = token.Substring(1, close - 1);
                string rest = token.Substring(close + 1);
                if (rest.Length > 0)
                {
                    if (!rest.StartsWith(":", StringComparison.Ordinal)) return null;
                    if (!int.TryParse(rest.Substring(1), out port) || port < 1 || port > 65535) return null;
                }
            }
            else
            {
                int colon = token.LastIndexOf(':');
                if (colon >= 0)
                {
                    // A second colon means a bare IPv6 address, not a port.
                    if (token.IndexOf(':') != colon) return null;
                    host = token.Substring(0, colon);
                    if (!int.TryParse(token.Substring(colon + 1), out port) || port < 1 || port > 65535) return null;
                }
            }
            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(host, out ip)) return null;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return "[" + ip.ToString() + "]:" + port;
            return ip.ToString() + ":" + port;
        }
    }
}
