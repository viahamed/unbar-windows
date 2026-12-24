using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace UnbarWindows.Pages
{
    // Full Settings page (preview Space renderSettings): local proxy,
    // general, connection, resolvers + the 3-stage scan, routing & bandwidth,
    // appearance & system, logs & troubleshooting. Sub-pages (network
    // test, logs, history, geo) are hosted inside this page; the shell
    // opens them through ShowSubPage. "Paths" is a small built-in view
    // in the XAML (the saved resolvers for the current list).
    //
    // Honesty notes (see also the report):
    // - The scan is the shared ScanTracker (AppState.Scans), also used
    //   by Home: the stepper and the saved box show only on the tab
    //   (list) that was scanned, live while it runs and final once it
    //   finished (Android 1.0.8). There is no Pause.
    // - LAN binds the proxies to all interfaces when on (the core
    //   /v1/connect "lan" flag); the note below the toggle says so
    //   honestly, including the password protection and the
    //   firewall prompt. Autostart is a real HKCU Run entry
    //   (AutostartManager); the toggle always shows the entry's
    //   real state, not the stored preference.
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

        // A manual scan is starting or running (any list): the list and
        // transport choices are locked meanwhile.
        private bool ScanBusy { get { return _state != null && _state.Scans != null && _state.Scans.Busy; } }
        // Saved-resolver lists show only the first 5, like Android;
        // Copy all still copies the whole pool.

        // Autostart toggle bookkeeping: _updatingAutostart guards the
        // Checked/Unchecked handler while Refresh() sets the toggle
        // from the real registry state (setting IsChecked would
        // otherwise re-enter the handler and write the registry
        // again); _autostartFailed keeps the failure note visible
        // until the next successful change.
        private bool _updatingAutostart;
        private bool _autostartFailed;

        // Credential edit state. Refresh() runs on every
        // SettingsChanged (including saves triggered by other
        // toggles on this page); without a dirty flag it rewrote
        // the fields and force-disabled Save, so an in-progress
        // username/password edit could neither stick nor be saved.
        private bool _credsDirty;
        private bool _syncingCreds;
        private bool _syncingAuth;
        // Refresh() sets toggle states from settings; without a
        // guard the Checked/Unchecked handlers would re-save and
        // toast "applies on the next connection" on every refresh.
        private bool _syncingToggles;
        private bool _passwordRevealed;
        private bool _syncingPasswordReveal;
        private readonly DispatcherTimer _passwordRevealSafetyTimer =
            new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };

        public SettingsPage()
        {
            InitializeComponent();
            _state = AppState.Current;
            _connection = _state != null ? _state.Connection : null;
            if (_state != null) _state.SettingsChanged += OnSettingsChanged;
            if (_connection != null) _connection.ConnectionChanged += OnConnectionChanged;
            if (_connection != null) _connection.StatusUpdated += OnStatusUpdated;
            ThemeManager.ThemeChanged += (sender, args) => Dispatcher.Invoke(PaintAllChips);
            if (_state != null && _state.Scans != null) _state.Scans.Changed += OnScanChanged;
            _passwordRevealSafetyTimer.Tick += (sender, args) => HidePasswordReveal();
            ProxyPassTextBox.GotKeyboardFocus += ProxyPassTextBox_GotKeyboardFocus;
            ProxyPassTextBox.LostKeyboardFocus += PasswordReveal_LostKeyboardFocus;
            PassEyeButton.LostKeyboardFocus += PasswordReveal_LostKeyboardFocus;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += OnPageVisibleChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        private void OnPageVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible) HidePasswordReveal();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            HidePasswordReveal();
        }

        private void OnSettingsChanged(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() => Refresh());
        }

        private void OnStatusUpdated(object sender, ControlApiClient.StatusInfo status)
        {
            Dispatcher.Invoke(UpdateAutoValues);
        }

        // Under the Auto chips, like Android's measured Auto: show
        // the amount Auto measured/set. DNS answer size is measured
        // on live paths, so before connecting it says so; MTU Auto
        // is measured from the interface, so the core reports it
        // even while disconnected. Manual chip: no value line.
        private void UpdateAutoValues()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            ControlApiClient.StatusInfo status = _connection != null ? _connection.LastStatus : null;
            bool dnsAuto = string.Equals(s.DnsSize, "auto", StringComparison.OrdinalIgnoreCase);
            // A network-test exact size (e.g. 1088) matches no chip;
            // show the stored value instead of hiding it.
            bool dnsExact = !dnsAuto && s.DnsSize != "512" && s.DnsSize != "752" && s.DnsSize != "992";
            DnsAutoValueText.Visibility = (dnsAuto || dnsExact) ? Visibility.Visible : Visibility.Collapsed;
            if (dnsExact)
                DnsAutoValueText.Text = Strings.F("auto_value", "v", s.DnsSize);
            if (dnsAuto)
            {
                int v = status != null && status.Connected && _connection.IsConnected ? status.EffectiveMaxAnswer : 0;
                DnsAutoValueText.Text = v > 0
                    ? Strings.F("auto_value", "v", Strings.FaNum(v.ToString(CultureInfo.InvariantCulture)))
                    : Strings.Get("auto_pending");
            }
            // MTU Auto (Android 1.0.6): only the value in use on a live
            // connection; nothing while disconnected (the "measured for
            // the next connection" line is gone).
            bool mtuAuto = string.Equals(s.Mtu, "auto", StringComparison.OrdinalIgnoreCase);
            int mtuInUse = mtuAuto && status != null && status.Connected && _connection != null && _connection.IsConnected
                ? status.EffectiveMtu : 0;
            MtuAutoValueText.Visibility = mtuInUse > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (mtuInUse > 0)
                MtuAutoValueText.Text = Strings.F("mtu_live", "v", Strings.FaNum(mtuInUse.ToString(CultureInfo.InvariantCulture)));
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            Dispatcher.Invoke(() =>
            {
                if (!connected) HidePasswordReveal(true);
                // Connection state changes the LAN note and the auth
                // note (the "applies on the next connect" suffix).
                UpdateLanNote();
                UpdateAuthNote();
                UpdateAutoValues();
            });
        }

        public void Refresh()
        {
            // A refresh (page shown again, language/theme/settings
            // change) never leaves the password revealed. If the user
            // was editing it, keep focus in the dotted field.
            HidePasswordReveal(true);
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;

            // Static labels (re-applied on every language change).
            SettingsTitleText.Text = Strings.Get("nav_settings");
            SettingsSubText.Text = Strings.Get("settings_saved");
            SettingsSearchLabel.Text = Strings.Get("settings_search_ph");
            SettingsNoResultsText.Text = Strings.Get("settings_no_results");
            A11y.Label(SettingsSearchClearButton, Strings.Get("settings_search_clear"));
            System.Windows.Automation.AutomationProperties.SetName(
                SettingsSearchBox, Strings.Get("settings_search_ph"));
            ProxySectionTitle.Text = Strings.Get("set_proxy");
            VpnSectionTitle.Text = Strings.Get("set_vpn");
            KillSwitchSwitch.Content = Strings.Get("f_kill_switch");
            KillSwitchNoteText.Text = Strings.Get("f_kill_switch_note");
            LanDirectSwitch.Content = Strings.Get("f_lan_direct");
            LanDirectNoteText.Text = Strings.Get("f_lan_direct_note");
            VpnSettingsNoteText.Text = Strings.Get("vpn_settings_note");
            SocksPortLabel.Text = Strings.Get("f_port");
            HttpPortLabel.Text = Strings.Get("f_hport");
            // The port grid is forced LTR so labels stay physically left of the
            // fields; the label text itself follows the UI direction for bidi.
            SocksPortLabel.FlowDirection = Strings.Direction;
            HttpPortLabel.FlowDirection = Strings.Direction;
            ProxyUserLabel.Text = Strings.Get("f_user");
            ProxyPassLabel.Text = Strings.Get("f_pass");
            PassEyeButton.Content = Strings.Get(_passwordRevealed ? "hide" : "show");
            A11y.Label(PassEyeButton, Strings.Get(_passwordRevealed ? "a11y_hide_password" : "a11y_show_password"));
            CredsSaveButton.Content = Strings.Get("save");
            AuthSwitch.Content = Strings.Get("f_proxy_auth");
            LanSwitch.Content = Strings.Get("f_lan");
            UpdateLanNote();
            UpdateLanAddress();
            AutostartSwitch.Content = Strings.Get("f_autostart");
            AutostartNoteText.Text = _autostartFailed ? Strings.Get("f_autostart_failed") : Strings.Get("f_autostart_note");
            ConnSectionTitle.Text = Strings.Get("set_conn");
            TcpSwitch.Content = Strings.Get("f_tcp");
            TcpNoteText.Text = Strings.Get("f_tcp_note");
            DnsSizeLabel.Text = Strings.Get("f_dns_size");
            DnsAutoChip.Content = Strings.Get("auto");
            DnsAutoNoteText.Text = Strings.Get("f_dns_note");
            MtuLabel.Text = Strings.Get("f_mtu");
            MtuAutoChip.Content = Strings.Get("auto");
            MtuNoteText.Text = Strings.Get("f_mtu_note");
            AppliesNoteText.Text = Strings.Get("applies_note");
            NetTestRowTitle.Text = Strings.Get("nt_title");
            NetTestRowSub.Text = Strings.Get("nt_sub");
            ResSectionTitle.Text = Strings.Get("set_resolvers");
            ResListLabel.Text = Strings.Get("res_list");
            ResModeBuiltinChip.Content = Strings.Get("res_builtin");
            ResModeCustomChip.Content = Strings.Get("res_custom");
            ResModeImportChip.Content = Strings.Get("res_import");
            ResModeNetworkChip.Content = Strings.Get("res_network");
            NetworkNoneText.Text = Strings.Get("net_mode_no_dns");
            BypassWarningText.Text = Strings.Get("bypass_warning");
            ColorsLabel.Text = Strings.Get("colors_label");
            ColorsUnbarChip.Content = Strings.Get("colors_unbar");
            ColorsCustomChip.Content = Strings.Get("colors_custom");
            ColorMainLabel.Text = Strings.Get("colors_main");
            ColorAccentLabel.Text = Strings.Get("colors_accent");
            ColorsContrastText.Text = Strings.Get("colors_low_contrast");
            ColorsResetButton.Content = Strings.Get("colors_reset");
            System.Windows.Automation.AutomationProperties.SetName(ColorMainSwatch, Strings.Get("colors_main"));
            System.Windows.Automation.AutomationProperties.SetName(ColorAccentSwatch, Strings.Get("colors_accent"));
            BackupSectionTitle.Text = Strings.Get("backup_title");
            BackupNoteText.Text = Strings.Get("backup_note");
            BackupCreateButton.Content = Strings.Get("backup_create");
            BackupRestoreButton.Content = Strings.Get("backup_restore");
            CustomListLabel.Text = Strings.Get("f_custom_list");
            CustomHintText.Text = Strings.Get("res_custom_hint");
            ImportButton.Content = Strings.Get("f_import_btn");
            CustomClearButton.Content = Strings.Get("res_clear");
            ImportClearButton.Content = Strings.Get("res_clear");
            ImportViewButton.Content = Strings.Get(ImportListBox.Visibility == Visibility.Visible ? "import_hide_list" : "import_view_list");
            ScanOverLabel.Text = Strings.Get("f_scan_over");
            ScanOverNoteText.Text = Strings.Get("scan_over_note");
            ResRememberText.Text = Strings.Get("res_remember");
            ScanButton.Content = Strings.Get(_state != null && _state.Scans != null && _state.Scans.Running ? "scan_stop" : "scan_btn");
            Step1Name.Text = "1. " + Strings.Get("scan_s1");
            Step2Name.Text = "2. " + Strings.Get("scan_s2");
            Step3Name.Text = "3. " + Strings.Get("scan_s3");
            RoutingSectionTitle.Text = Strings.Get("set_routing");
            BypassSwitch.Content = Strings.Get("f_bypass");
            BypassNoteText.Text = Strings.Get("f_bypass_note");
            GeoVerLabel.Text = Strings.Get("geo_ver") + ":";
            GeoUpdatedLabel.Text = Strings.Get("geo_updated") + ":";
            GeoUpdateButton.Content = Strings.Get("geo_update_btn");
            GeoNoteText.Text = Strings.Get("f_geo_note");
            BypassListLabel.Text = Strings.Get("f_bypass_list");
            BypassHintText.Text = Strings.Get("f_bypass_list_sub");
            BwTitleText.Text = Strings.Get("f_bw_title");
            BwDownLabel.Text = Strings.Get("f_bw_down");
            BwUpLabel.Text = Strings.Get("f_bw_up");
            BwNoteText.Text = Strings.Get("f_bw_sub");
            AppearanceTitle.Text = Strings.Get("set_appearance");
            LangLabel.Text = Strings.Get("f_lang");
            LangNoteText.Text = Strings.Get("lang_system_note");
            ThemeLabel.Text = Strings.Get("f_theme");
            ThemeSystemChip.Content = Strings.Get("theme_system");
            ThemeLightChip.Content = Strings.Get("theme_light");
            ThemeDarkChip.Content = Strings.Get("theme_dark");
            ThemeNoteText.Text = Strings.Get("theme_note");
            SpeedTraySwitch.Content = Strings.Get("f_speed_tray");
            SpeedTrayNoteText.Text = Strings.Get("f_speed_tray_sub");
            LangSystemChip.Content = Strings.Get("lang_system");
            LogsSwitch.Content = Strings.Get("f_logs");
            LogsNoteText.Text = Strings.Get("f_logs_sub");
            LogsSectionTitle.Text = Strings.Get("set_logs");
            LogsRowTitle.Text = Strings.Get("f_logs");
            PathsRowTitle.Text = Strings.Get("saved_paths");
            PathsRowSub.Text = Strings.Get("paths_sub");
            HistoryRowTitle.Text = Strings.Get("hist_title");
            HistoryRowSub.Text = Strings.Get("hist_sub");
            UpdateRowTitle.Text = Strings.Get("f_update");
            UpdateRowSub.Text = Strings.F("upd_row_sub", "v", UpdateChecker.CurrentVersion);
            OpenReleaseButton.Content = Strings.Get("upd_open");
            GeoRowTitle.Text = Strings.Get("geo_title");
            GeoRowSub.Text = Strings.Get("geo_row_sub");
            PathsIntroText.Text = Strings.Get("paths_intro");
            PathsEmptyText.Text = Strings.Get("saved_empty");
            SavedEmptyText.Text = Strings.Get("pool_empty");
            PathsCopyAllButton.Content = Strings.Get("copy_all");
            BackButton.Content = Strings.IsPersian ? Strings.Get("back") + " ›" : "‹ " + Strings.Get("back");
            string chevron = Strings.IsPersian ? "‹" : "›";
            NetTestChevron.Text = chevron;
            LogsChevron.Text = chevron;
            PathsChevron.Text = chevron;
            HistoryChevron.Text = chevron;
            UpdateChevron.Text = chevron;
            GeoChevron.Text = chevron;
            // Chevron rows carry their title as accessible name +
            // tooltip (the row content is a Grid, so without this
            // a screen reader gets no name for the button).
            A11y.Label(NetTestRowButton, Strings.Get("nt_title"));
            A11y.Label(LogsRowButton, Strings.Get("f_logs"));
            A11y.Label(PathsRowButton, Strings.Get("saved_paths"));
            A11y.Label(HistoryRowButton, Strings.Get("hist_title"));
            A11y.Label(UpdateRowButton, Strings.Get("f_update"));
            A11y.Label(GeoRowButton, Strings.Get("geo_title"));
            A11y.Label(GeoUpdateButton, Strings.Get("geo_update_btn"));
            A11y.Label(BackButton, Strings.Get("back"));
            A11y.Label(ScanCopyAllButton, Strings.Get("copy_all"));
            A11y.Label(PathsCopyAllButton, Strings.Get("copy_all"));

            // Do not overwrite a field the user is typing in, and
            // never overwrite unsaved credential edits just because
            // an unrelated setting saved and refreshed the page.
            if (!SocksPortBox.IsKeyboardFocusWithin) SocksPortBox.Text = s.SocksPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!HttpPortBox.IsKeyboardFocusWithin) HttpPortBox.Text = s.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool credsFocused = ProxyUserBox.IsKeyboardFocusWithin || ProxyPassBox.IsKeyboardFocusWithin || ProxyPassTextBox.IsKeyboardFocusWithin;
            if (!_credsDirty && !credsFocused)
            {
                _syncingCreds = true;
                try
                {
                    ProxyUserBox.Text = s.ProxyUser ?? string.Empty;
                    ProxyPassBox.Password = s.ProxyPassword ?? string.Empty;
                }
                finally { _syncingCreds = false; }
            }
            PassEyeButton.Content = Strings.Get(_passwordRevealed ? "hide" : "show");
            A11y.Label(PassEyeButton, Strings.Get(_passwordRevealed ? "a11y_hide_password" : "a11y_show_password"));
            _syncingAuth = true;
            try { AuthSwitch.IsChecked = s.ProxyAuthEnabled; }
            finally { _syncingAuth = false; }
            UpdateAuthFields();
            _syncingToggles = true;
            try
            {
                LanSwitch.IsChecked = s.Lan;
                KillSwitchSwitch.IsChecked = s.KillSwitchEnabled;
                LanDirectSwitch.IsChecked = s.LanDirectEnabled;
                BypassSwitch.IsChecked = s.BypassEnabled;
            }
            finally { _syncingToggles = false; }
            // Proxy-only section hidden in VPN mode (the mode
            // selector is always visible in the sidebar to switch
            // back); the VPN section stays visible in both modes
            // so it can be configured before switching.
            ProxySection.Visibility = s.IsVpnMode
                ? Visibility.Collapsed : Visibility.Visible;
            // Autostart shows the REAL state: whether the Windows
            // startup entry exists and points at this exe. If the
            // stored preference disagrees (entry removed outside
            // the app, or the app was moved), correct the stored
            // value so nothing else reads a stale preference.
            bool autostartReal = AutostartManager.IsEnabled();
            _updatingAutostart = true;
            AutostartSwitch.IsChecked = autostartReal;
            _updatingAutostart = false;
            if (s.Autostart != autostartReal)
            {
                s.Autostart = autostartReal;
                _state.SaveSettings();
            }

            // Guarded sync: setting IsChecked fires the handler,
            // which used to rewrite a network-test "only" to "on"
            // (and save it) the moment Settings opened.
            _syncingToggles = true;
            try
            {
                TcpSwitch.IsChecked = string.Equals(s.TcpMode, "on", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s.TcpMode, "only", StringComparison.OrdinalIgnoreCase);
                SpeedTraySwitch.IsChecked = s.SpeedTray;
                LogsSwitch.IsChecked = s.LogsEnabled == true;
            }
            finally { _syncingToggles = false; }
            // LAN-direct only exists inside the kill-switch filter
            // set; with the kill switch off it can do nothing, so
            // it is disabled instead of pretending to work.
            LanDirectSwitch.IsEnabled = s.KillSwitchEnabled;
            PaintDnsChips();
            PaintChipGroup(s.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);
            UpdateAutoValues();
            if (_connection != null) { var ignored = _connection.FetchStatusOnceAsync(); }

            PaintResModeChips();
            UpdateResolverModePanels();
            if (!CustomBox.IsKeyboardFocusWithin) CustomBox.Text = s.CustomResolvers ?? string.Empty;
            UpdateCustomCheck();
            PaintChipGroup(s.ScanOver, ScanUdpChip, ScanUdpTcpChip);

            BypassWarningBox.Visibility = s.BypassEnabled ? Visibility.Visible : Visibility.Collapsed;
            GeoVersionText.Text = string.IsNullOrWhiteSpace(s.GeoVersion) ? Strings.Get("geo_not_downloaded") : s.GeoVersion;
            GeoUpdatedText.Text = string.IsNullOrWhiteSpace(s.GeoUpdated) ? "—" : s.GeoUpdated;
            if (!BypassBox.IsKeyboardFocusWithin) BypassBox.Text = s.BypassList ?? string.Empty;
            if (!BwDownBox.IsKeyboardFocusWithin) BwDownBox.Text = s.BwDown.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!BwUpBox.IsKeyboardFocusWithin) BwUpBox.Text = s.BwUp.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Language chips paint the effective language: the
            // stored default is "system", which matches neither chip.
            PaintChipGroup(StoredLanguageKey(), LangSystemChip, LangEnChip, LangFaChip);
            PaintChipGroup(s.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip);
            UpdateColorsPanel();

            RenderScan();

            if (!string.IsNullOrEmpty(_currentSub))
            {
                UserControl page;
                if (_subPages.TryGetValue(_currentSub, out page) && page is IPageRefreshable refreshable)
                    refreshable.Refresh();
            }

            // Keep an active search applied across refreshes (a
            // language switch re-labels the sections; the filter
            // itself only hides/shows cards, so nothing the user
            // typed or toggled is touched).
            ApplySettingsSearch();
        }

        // ---- Settings search (design proposal 10) ----

        // One searchable section card and its keywords. Both
        // languages' terms are always in the list, so "port",
        // "پورت", "theme" and "تم" all find their section in
        // either UI language; the section titles are included in
        // both languages too. Filtering is hide/show only: the
        // cards and their controls are never rebuilt, so dirty
        // credential edits, port/bandwidth text and every toggle
        // state survive searching and clearing exactly as typed.
        private sealed class SettingsSection
        {
            public Border Card;
            public string Keywords;
        }

        private SettingsSection[] SettingsSections()
        {
            return new[]
            {
                new SettingsSection { Card = ProxySection, Keywords =
                    "local proxy socks http port username password credentials authentication lan network telegram system proxy " +
                    "پراکسی پروکسی محلی پورت نام کاربری رمز عبور احراز هویت شبکه محلی تلگرام پروکسی سیستم" },
                new SettingsSection { Card = VpnSection, Keywords =
                    "vpn protection kill switch lan direct local network service " +
                    "محافظت کیل سوییچ شبکه محلی مستقیم سرویس" },
                new SettingsSection { Card = ConnSection, Keywords =
                    "connection tcp dns answer size mtu network test packet " +
                    "اتصال اندازه پاسخ تست شبکه" },
                new SettingsSection { Card = ResSection, Keywords =
                    "resolvers resolver scan custom import network dns saved udp list " +
                    "ریزالور اسکن دلخواه وارد کردن شبکه ذخیره شده فهرست" },
                new SettingsSection { Card = RoutingSection, Keywords =
                    "routing bandwidth geo bypass iran download upload cap custom list " +
                    "مسیریابی پهنای باند جغرافیایی دور زدن ایران دانلود آپلود سقف فهرست دلخواه" },
                new SettingsSection { Card = AppearanceSection, Keywords =
                    "appearance system language english persian theme dark light colors colours color accent tray speed logs diagnostic general autostart startup sign in windows run " +
                    "ظاهر سیستم زبان فارسی انگلیسی تم تیره روشن رنگ رنگ‌ها تأکید سینی سرعت لاگ عمومی اجرای خودکار ورود ویندوز شروع" },
                new SettingsSection { Card = BackupSection, Keywords =
                    "backup restore export file servers subscriptions settings " +
                    "پشتیبان پشتیبان‌گیری بازگردانی فایل سرورها اشتراک تنظیمات" },
                new SettingsSection { Card = LogsSection, Keywords =
                    "logs troubleshooting history connection paths saved update geo version " +
                    "لاگ عیب یابی سابقه اتصال مسیر ذخیره شده به روزرسانی جغرافیایی نسخه" },
            };
        }

        // Lowercase, Arabic-script variants folded to Persian,
        // zero-width non-joiners dropped — so a query typed with
        // ي/ك or without the ZWNJ still matches.
        private static string NormalizeSettingsSearch(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Trim().ToLowerInvariant()
                .Replace('\u064a', '\u06cc')
                .Replace('\u0643', '\u06a9')
                .Replace("\u200c", string.Empty);
        }

        private void ApplySettingsSearch()
        {
            if (SettingsSearchBox == null) return;
            string query = NormalizeSettingsSearch(SettingsSearchBox.Text);
            SettingsSearchClearButton.Visibility = query.Length == 0
                ? Visibility.Collapsed : Visibility.Visible;
            string[] tokens = query.Split(
                new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int matches = 0;
            foreach (SettingsSection section in SettingsSections())
            {
                if (section.Card == null) continue;
                bool show = tokens.Length == 0;
                if (!show)
                {
                    string haystack = NormalizeSettingsSearch(section.Keywords);
                    show = true;
                    foreach (string token in tokens)
                    {
                        if (haystack.IndexOf(token, StringComparison.Ordinal) < 0)
                        {
                            show = false;
                            break;
                        }
                    }
                }
                // The local-proxy section stays hidden in VPN
                // mode even when a search would match it.
                if (section.Card == ProxySection && _state != null &&
                    _state.Settings != null && _state.Settings.IsVpnMode)
                    show = false;
                section.Card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                // Highlight a match with the soft focus shadow in
                // place of the card shadow (no layout change);
                // clearing the search restores every card.
                section.Card.Effect = (System.Windows.Media.Effects.Effect)FindResource(
                    tokens.Length > 0 && show ? "FocusShadow" : "CardShadow");
                if (show) matches++;
            }
            SettingsNoResults.Visibility = tokens.Length > 0 && matches == 0
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplySettingsSearch();
        }

        private void SettingsSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(SettingsSearchBox.Text))
            {
                SettingsSearchBox.Clear();
                e.Handled = true;
            }
        }

        private void SettingsSearchClearButton_Click(object sender, RoutedEventArgs e)
        {
            SettingsSearchBox.Clear();
            SettingsSearchBox.Focus();
        }

        private void SettingsSearchLabel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            SettingsSearchBox.Focus();
        }

        // ---- Sub-pages (called by the shell) ----

        public void ShowSubPage(string subPage)
        {
            HidePasswordReveal();
            string sub = (subPage ?? string.Empty).Trim().ToLowerInvariant();
            _currentSub = sub;
            if (string.IsNullOrEmpty(sub))
            {
                SubView.Visibility = Visibility.Collapsed;
                MainView.Visibility = Visibility.Visible;
                return;
            }
            string title = Strings.Get("nav_settings");
            if (sub == "nettest") title = Strings.Get("nt_title");
            else if (sub == "logs") title = LogsTitle();
            else if (sub == "history") title = Strings.Get("hist_title");
            else if (sub == "geo") title = Strings.Get("geo_title");
            else if (sub == "paths") title = Strings.Get("saved_paths");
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
                else if (sub == "logs")
                {
                    var logs = new LogsPage();
                    logs.LinesChanged += (sender, args) =>
                    {
                        if (_currentSub == "logs") SubTitleText.Text = LogsTitle();
                    };
                    page = logs;
                }
                else if (sub == "history") page = new HistoryPage();
                else if (sub == "geo") page = new GeoPage();
                else page = null;
                if (page != null) _subPages[sub] = page;
            }
            SubHost.Content = page;
            if (page is IPageRefreshable refreshable) refreshable.Refresh();
            if (sub == "logs") SubTitleText.Text = LogsTitle();
        }

        // "Logs (n/1000)", like Android's Logs title.
        private string LogsTitle()
        {
            UserControl page;
            int count = _subPages.TryGetValue("logs", out page) && page is LogsPage logs ? logs.LineCount : 0;
            CultureInfo inv = CultureInfo.InvariantCulture;
            return Strings.Get("f_logs") + " (" + Strings.FaNum(count.ToString(inv)) + "/" +
                Strings.FaNum(LogsPage.MaxLines.ToString(inv)) + ")";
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
                ? (Brush)chip.FindResource("BrandOrange")
                : Brushes.Transparent;
            chip.BorderBrush = selected
                ? (Brush)chip.FindResource("BrandOrange")
                : (Brush)chip.FindResource("OutlineBrush");
            chip.Foreground = selected ? (Brush)chip.FindResource("OnBrandOrange") : (Brush)chip.FindResource("TextBrush");
            // No checkmark on selected chips anywhere; selection
            // shows by colour alone, so the label (and chip width)
            // never changes. Strip any stale check from older builds.
            string label = chip.Content as string ?? string.Empty;
            if (label.StartsWith("✓ ", StringComparison.Ordinal)) chip.Content = label.Substring(2);
        }

        // Repaint every chip group from the stored settings. Needed
        // after a theme swap: chips hold brush instances resolved at
        // paint time, so a palette change leaves them in the old
        // theme's colours (dark ovals on the light theme) until
        // repainted.
        private void PaintAllChips()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            PaintDnsChips();
            PaintChipGroup(s.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);
            PaintResModeChips();
            UpdateColorsPanel();
            PaintChipGroup(s.ScanOver, ScanUdpChip, ScanUdpTcpChip);
            PaintChipGroup(StoredLanguageKey(), LangSystemChip, LangEnChip, LangFaChip);
            PaintChipGroup(s.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip);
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

        private string CurrentListKey()
        {
            return ResolverLists.Mode(_state.Settings);
        }

        private void PaintResModeChips()
        {
            PaintChipGroup(CurrentListKey(), ResModeBuiltinChip, ResModeCustomChip, ResModeImportChip, ResModeNetworkChip);
        }

        // DNS answer size chips (Android 1.0.6): Auto / 512 / 1232. A
        // stored size that is none of them (legacy 752/992, or a
        // network test class size) keeps its own selected chip so the
        // choice stays visible; tapping another chip removes it.
        private void PaintDnsChips()
        {
            string v = _state.Settings.DnsSize ?? "auto";
            bool extra = !string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase) && v != "512" && v != "1232";
            DnsExtraChip.Visibility = extra ? Visibility.Visible : Visibility.Collapsed;
            DnsExtraChip.Tag = extra ? v : string.Empty;
            DnsExtraChip.Content = extra ? v + " B" : string.Empty;
            PaintChipGroup(v, DnsAutoChip, Dns512Chip, Dns1232Chip, DnsExtraChip);
        }

        private void UpdateResolverModePanels()
        {
            string mode = CurrentListKey();
            CustomListPanel.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            ImportPanel.Visibility = mode == "import" ? Visibility.Visible : Visibility.Collapsed;
            NetworkPanel.Visibility = mode == "network" ? Visibility.Visible : Visibility.Collapsed;
            if (mode == "builtin") ResModeNoteText.Text = Strings.Get("res_mode_builtin");
            else if (mode == "custom") ResModeNoteText.Text = Strings.Get("res_mode_custom");
            else if (mode == "network") ResModeNoteText.Text = Strings.Get("res_mode_network");
            else ResModeNoteText.Text = Strings.Get("res_mode_import");
            if (mode == "network")
            {
                List<string> dns = ResolverLists.ModeList(_state.Settings);
                NetworkDnsText.Text = dns.Count > 0
                    ? Strings.F("net_mode_dns", "n", Strings.FaNum(dns.Count.ToString(CultureInfo.InvariantCulture))) + " " + string.Join(", ", dns.ToArray())
                    : string.Empty;
                NetworkDnsText.Visibility = dns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                NetworkNoneBox.Visibility = dns.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            if (mode == "import")
            {
                List<string> imported = ResolverLists.Parse(_state.Settings.ImportedResolvers);
                ImportActionsPanel.Visibility = imported.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (imported.Count == 0) ImportListBox.Visibility = Visibility.Collapsed;
                if (imported.Count > 0 && string.IsNullOrEmpty(ImportStatusText.Text))
                {
                    ImportStatusText.Text = Strings.F(imported.Count == 1 ? "import_done_1" : "import_done_n",
                        "n", Strings.FaNum(imported.Count.ToString(CultureInfo.InvariantCulture)),
                        "f", string.IsNullOrEmpty(_state.Settings.ImportFileName) ? "—" : _state.Settings.ImportFileName,
                        "inv", string.Empty);
                }
            }
            string listName = mode == "builtin" ? Strings.Get("res_builtin") : mode == "custom" ? Strings.Get("res_custom")
                : mode == "network" ? Strings.Get("res_network") : Strings.Get("res_import");
            SavedTitleText.Text = Strings.Get("saved_box_title");
            SavedTitleText.ToolTip = listName;
        }

        // Saved box header and footer (Android 1.0.8-beta2): "Copy all
        // N" copies the whole pool; the box shows the best 24, and the
        // footer counts the rest.
        private void UpdateSavedBoxChrome(int count)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            ScanCopyAllButton.Content = Strings.F("copy_all_n", "n", Strings.FaNum(count.ToString(inv)));
            ScanCopyAllButton.IsEnabled = count > 0;
            int more = count - ResolverLists.SeedCount;
            SavedFooterText.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SavedFooterText.Text = more > 0
                ? Strings.F("box_footer_more", "n", Strings.FaNum(more.ToString(inv)))
                : Strings.Get("box_footer");
        }

        // ---- (1) Local proxy ----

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
            if (_state == null || _state.Settings == null || !_state.Settings.ProxyAuthEnabled) return;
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
            Toast.ShowKey("toast_saved");
            _state.OnLog("Proxy credentials saved (DPAPI). They apply on the next connect.");
        }

        private void PortBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            InlineError.Clear(PortErrorText);
        }

        private void PortBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null) return;
            bool socks = box == SocksPortBox;
            int previous = socks ? _state.Settings.SocksPort : _state.Settings.HttpPort;
            int v;
            if (!int.TryParse(box.Text, out v) || v < 1 || v > 65535)
            {
                box.Text = previous
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                InlineError.Show(PortErrorText, Strings.Get("port_invalid"));
                return;
            }
            int other = socks ? _state.Settings.HttpPort : _state.Settings.SocksPort;
            if (v == other)
            {
                box.Text = previous.ToString(System.Globalization.CultureInfo.InvariantCulture);
                InlineError.Show(PortErrorText, Strings.Get("ports_equal"));
                return;
            }
            InlineError.Clear(PortErrorText);
            if (socks) _state.Settings.SocksPort = v; else _state.Settings.HttpPort = v;
            if (!_state.SaveSettings())
            {
                Toast.Show(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
                return;
            }
            if (v != previous)
                Toast.Show(_connection != null && _connection.IsConnected
                    ? Strings.Get("toast_restart") : Strings.Get("toast_saved"));
            _state.OnLog((socks ? "SOCKS5" : "HTTP") + " proxy port changed to " + v + ". It applies on the next connect.");
        }

        private void AuthSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingAuth) return;
            _state.Settings.ProxyAuth = AuthSwitch.IsChecked == true;
            _state.SaveSettings();
            _state.OnLog(_state.Settings.ProxyAuthEnabled
                ? "Proxy authentication turned on. It applies on the next connect."
                : "WARN: proxy authentication turned off; the proxy will accept connections without a password. It applies on the next connect.");
            UpdateAuthFields();
        }

        // The auth toggle greys out the credential fields when off:
        // the stored username/password are kept (DPAPI) for
        // re-enabling, only the requirement is lifted. The note and
        // the LAN warning follow the toggle.
        private void UpdateAuthFields()
        {
            if (_state == null || _state.Settings == null) return;
            bool on = _state.Settings.ProxyAuthEnabled;
            if (!on) HidePasswordReveal();
            if (ProxyUserBox != null) ProxyUserBox.IsEnabled = on;
            if (ProxyPassBox != null) ProxyPassBox.IsEnabled = on;
            if (ProxyPassTextBox != null) ProxyPassTextBox.IsEnabled = on;
            if (PassEyeButton != null) PassEyeButton.IsEnabled = on;
            if (CredsSaveButton != null) CredsSaveButton.IsEnabled = on && _credsDirty;
            UpdateAuthNote();
            UpdateLanNote();
        }

        // The credentials note follows the auth toggle: ON repeats
        // the stored-credentials note; OFF says the proxy works
        // without a password on this computer and the saved
        // credentials are kept. While connected, the change applies
        // on the next connect.
        private void UpdateAuthNote()
        {
            if (_state == null || _state.Settings == null || CredsNoteText == null) return;
            string note = _state.Settings.ProxyAuthEnabled ? Strings.Get("creds_note") : Strings.Get("f_proxy_auth_off");
            if (_connection != null && _connection.IsConnected)
                note += " " + Strings.Get("f_lan_reconnect");
            CredsNoteText.Text = note;
        }

        private void LanSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.Lan = LanSwitch.IsChecked == true;
            _state.SaveSettings();
            _state.OnLog(_state.Settings.Lan
                ? "LAN access turned on; other devices on the local network can reach the proxy. It applies on the next connect."
                : "LAN access turned off; only this computer can use the proxy. It applies on the next connect.");
            UpdateLanNote();
            UpdateLanAddress();
        }

        private void AutostartSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _updatingAutostart) return;
            bool want = AutostartSwitch.IsChecked == true;
            try
            {
                if (want) AutostartManager.Enable();
                else AutostartManager.Disable();
                _autostartFailed = false;
                _state.Settings.Autostart = want;
                _state.SaveSettings();
                _state.OnLog(want ? "Autostart turned on." : "Autostart turned off.");
                AutostartNoteText.Text = Strings.Get("f_autostart_note");
            }
            catch (Exception ex)
            {
                // The registry refused the change: snap the toggle
                // back to the real state and say so, instead of
                // showing a toggle that lies about startup.
                _state.OnLog("Autostart change failed: " + ex.Message);
                _autostartFailed = true;
                _updatingAutostart = true;
                AutostartSwitch.IsChecked = AutostartManager.IsEnabled();
                _updatingAutostart = false;
                AutostartNoteText.Text = Strings.Get("f_autostart_failed");
            }
        }

        // The LAN note follows the toggle and the auth toggle. LAN
        // + auth off means the proxy is open to the whole local
        // network — an explicit user choice, so the note says so
        // strongly, in orange. Otherwise ON warns honestly that
        // every device on the local network can reach the proxy and
        // that the password is the only protection (plus the
        // one-time Windows Firewall prompt); OFF says only this
        // computer can use it. While connected, the change applies
        // on the next connect, so that is appended.
        private void UpdateLanNote()
        {
            if (_state == null || _state.Settings == null || LanNoteText == null) return;
            bool lan = _state.Settings.Lan;
            bool authOn = _state.Settings.ProxyAuthEnabled;
            string note;
            if (lan && !authOn)
            {
                note = Strings.Get("f_lan_auth_off_warn");
                LanNoteText.Foreground = (Brush)FindResource("BrandOrange");
            }
            else
            {
                note = lan ? Strings.Get("f_lan_note_on") : Strings.Get("f_lan_note_off");
                LanNoteText.Foreground = (Brush)FindResource("MutedBrush");
            }
            if (_connection != null && _connection.IsConnected)
                note += " " + Strings.Get("f_lan_reconnect");
            LanNoteText.Text = note;
        }

        // The computer's LAN address(es), shown only while LAN is
        // on so the user can read the IP here and type it on the
        // other device instead of hunting through ipconfig.
        // Refreshed on every Refresh() (page shown, settings or
        // ports changed) and when the LAN toggle flips; no polling.
        // Each row: interface name, the IP in the same bold
        // monospace address frame as the Home SOCKS/HTTP addresses,
        // a Copy button (copies the IP only — that is what the
        // other device asks for as host), and the full SOCKS5/HTTP
        // endpoints with the configured ports underneath. The
        // proxy password is never shown here.
        private void UpdateLanAddress()
        {
            if (_state == null || _state.Settings == null || LanAddressPanel == null) return;
            bool lan = _state.Settings.Lan;
            LanAddressPanel.Visibility = lan ? Visibility.Visible : Visibility.Collapsed;
            if (!lan) return;

            LanAddressLabel.Text = Strings.Get("f_lan_address");
            LanAddressRows.Children.Clear();

            List<KeyValuePair<string, string>> addresses = LanAddresses.Get();
            if (addresses.Count == 0)
            {
                LanAddressNoteText.Text = Strings.Get("f_lan_no_address");
                return;
            }
            LanAddressNoteText.Text = Strings.Get("f_lan_address_note");

            int socksPort = _state.Settings.SocksPort;
            int httpPort = _state.Settings.HttpPort;
            foreach (KeyValuePair<string, string> entry in addresses)
            {
                string ip = entry.Value;

                Grid row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                // Auto, not Star: the IP frame hugs its text like the
                // Home SOCKS5/HTTP address frames.
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                TextBlock iface = new TextBlock
                {
                    Text = entry.Key,
                    FontSize = TypeScale.Small,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                    FlowDirection = FlowDirection.LeftToRight,
                };
                iface.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                Grid.SetColumn(iface, 0);
                row.Children.Add(iface);

                Border frame = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(9, 6, 9, 6),
                    MinHeight = 32,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                frame.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                TextBlock ipText = new TextBlock
                {
                    Text = ip,
                    FontSize = TypeScale.BodyLarge,
                    FontWeight = FontWeights.Bold,
                    FlowDirection = FlowDirection.LeftToRight,
                    FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ipText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                frame.Child = ipText;
                Grid.SetColumn(frame, 1);
                row.Children.Add(frame);

                Button copy = new Button
                {
                    Content = Strings.Get("copy"),
                    Style = (Style)FindResource("BlueButton"),
                    Padding = new Thickness(11, 5, 11, 5),
                    MinHeight = 32,
                    FontSize = TypeScale.Small,
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = ip,
                };
                A11y.Label(copy, Strings.F("a11y_copy_value", "v", ip));
                copy.Click += LanAddressCopy_Click;
                Grid.SetColumn(copy, 2);
                row.Children.Add(copy);

                LanAddressRows.Children.Add(row);

                TextBlock endpoints = new TextBlock
                {
                    Text = "SOCKS5  " + ip + ":" + socksPort.ToString(CultureInfo.InvariantCulture)
                        + "   ·   HTTP  " + ip + ":" + httpPort.ToString(CultureInfo.InvariantCulture),
                    FontSize = TypeScale.Small,
                    FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                    FlowDirection = FlowDirection.LeftToRight,
                    Margin = new Thickness(0, 0, 0, 6),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                endpoints.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                LanAddressRows.Children.Add(endpoints);
            }
        }

        private void LanAddressCopy_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.Tag == null) return;
            if (!ClipboardSafe.TryCopy(button.Tag.ToString())) return;
            button.Content = Strings.Get("copied");
            A11y.Label(button, Strings.Get("copied"));
            DispatcherTimer revert = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            revert.Tick += (s, args) =>
            {
                revert.Stop();
                button.Content = Strings.Get("copy");
                A11y.Label(button, Strings.F("a11y_copy_value", "v", button.Tag));
            };
            revert.Start();
        }

        // ---- (3) Connection ----

        private void TcpSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.TcpMode = TcpSwitch.IsChecked == true ? "on" : "auto";
            _state.SaveSettings();
            AppliesNoteText.Text = Strings.F("applies_tcp", "v", _state.Settings.TcpMode == "on" ? Strings.Get("f_tcp") : Strings.Get("auto"));
        }

        private void DnsChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            if (chip.Tag.ToString().Length == 0) return;
            _state.Settings.DnsSize = chip.Tag.ToString();
            _state.SaveSettings();
            PaintDnsChips();
            UpdateAutoValues();
            AppliesNoteText.Text = Strings.F("applies_dns", "v", _state.Settings.DnsSize == "auto" ? Strings.Get("auto") : _state.Settings.DnsSize);
        }

        private void MtuChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Mtu = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);
            UpdateAutoValues();
            AppliesNoteText.Text = Strings.F("applies_mtu", "v", _state.Settings.Mtu == "auto" ? Strings.Get("auto") : _state.Settings.Mtu);
        }

        private void NetTestRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("nettest");
        }

        // ---- (4) Resolvers ----

        private void ResModeChip_Click(object sender, RoutedEventArgs e)
        {
            if (ScanBusy) return;
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            // Each tab shows only its own scan (ScanTracker.CompletedFor).
            _state.Settings.ResolverMode = chip.Tag.ToString();
            _state.SaveSettings();
            PaintResModeChips();
            UpdateResolverModePanels();
            RenderScan();
        }

        private void ScanOverChip_Click(object sender, RoutedEventArgs e)
        {
            if (ScanBusy) return;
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
            CustomCheckText.Text = Strings.F(valid.Count == 1 ? "res_valid_1" : "res_valid_n", "n", Strings.FaNum(valid.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))) +
                (invalid > 0 ? ", " + Strings.F("res_invalid_n", "n", Strings.FaNum(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture))) : "") + ".";
        }

        private void CustomBox_LostFocus(object sender, RoutedEventArgs e)
        {
            List<string> valid;
            int invalid;
            ResolverText.Parse(CustomBox.Text ?? string.Empty, out valid, out invalid);
            string normalized = string.Join(", ", valid.ToArray());
            _state.Settings.CustomResolvers = normalized;
            _state.SaveSettings();
            if (invalid > 0)
                Toast.Show(Strings.F("resolver_invalid_n", "n",
                    Strings.FaNum(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            if (CustomBox.Text != normalized) CustomBox.Text = normalized;
            UpdateCustomCheck();
        }

        private void ImportButton_Click(object sender, RoutedEventArgs e)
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
                ImportStatusText.Text = Strings.Get("import_empty");
                return;
            }
            // The imported list is kept apart from its scan pools
            // (Android IMPORTED_RESOLVERS + file name + date). Pools are
            // per list ("import#<sig>"), so a new file never shows or
            // reuses the previous file's resolvers.
            _state.Settings.ImportedResolvers = string.Join(",", valid.ToArray());
            _state.Settings.ImportFileName = Path.GetFileName(dialog.FileName);
            _state.Settings.ImportedAtTicks = DateTime.UtcNow.Ticks;
            _state.Settings.ResolverMode = "import";
            _state.SaveSettings();
            PaintResModeChips();
            UpdateResolverModePanels();
            RenderScan();
            string inv = invalid > 0 ? Strings.F("import_invalid", "n", Strings.FaNum(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture))) : string.Empty;
            ImportStatusText.Text = Strings.F(valid.Count == 1 ? "import_done_1" : "import_done_n",
                "n", Strings.FaNum(valid.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                "f", Path.GetFileName(dialog.FileName), "inv", inv);
        }

        // ---- Custom / Import: Clear and View list (Android 1.0.8) ----

        private void CustomClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null || ScanBusy) return;
            _state.Settings.CustomResolvers = string.Empty;
            CustomBox.Text = string.Empty;
            if (_state.Scans != null) _state.Scans.ForgetMode("custom");
            else ResolverLists.ClearModePools(_state.Settings, "custom");
            _state.SaveSettings();
            UpdateCustomCheck();
            RenderScan();
        }

        private void ImportClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null || ScanBusy) return;
            _state.Settings.ImportedResolvers = string.Empty;
            _state.Settings.ImportFileName = string.Empty;
            _state.Settings.ImportedAtTicks = 0;
            ImportStatusText.Text = string.Empty;
            ImportListBox.Text = string.Empty;
            ImportListBox.Visibility = Visibility.Collapsed;
            if (_state.Scans != null) _state.Scans.ForgetMode("import");
            else ResolverLists.ClearModePools(_state.Settings, "import");
            _state.SaveSettings();
            UpdateResolverModePanels();
            RenderScan();
        }

        private void ImportViewButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            bool show = ImportListBox.Visibility != Visibility.Visible;
            if (show)
            {
                List<string> list = ResolverLists.Parse(_state.Settings.ImportedResolvers);
                ImportListBox.Text = string.Join(Environment.NewLine, list.ToArray());
            }
            ImportListBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            ImportViewButton.Content = Strings.Get(show ? "import_hide_list" : "import_view_list");
        }

        // ---- Scan ----

        // One Scan / Stop button (Android 1.0.8-beta2, no Pause).
        private async void ScanButton_Click(object sender, RoutedEventArgs e)
        {
            ScanTracker tracker = _state == null ? null : _state.Scans;
            if (tracker == null) return;
            if (tracker.Running)
            {
                ScanButton.IsEnabled = false;
                try { await tracker.StopAsync(); }
                finally { RenderScan(); }
                return;
            }
            if (tracker.Busy) return;
            StoredServer server = _state.SelectedServer;
            if (server == null)
            {
                ScanStatusText.Text = Strings.Get("scan_no_server");
                return;
            }
            // A Custom list typed but not saved yet (focus still in
            // the box) is saved first, so the scan reads it (Android
            // pendingCustomResolvers).
            if (ResolverLists.Mode(_state.Settings) == "custom" && CustomBox.IsKeyboardFocusWithin)
                CustomBox_LostFocus(CustomBox, null);
            // Nothing to scan: say so (the list itself, never an old
            // pool key, decides).
            if (ResolverLists.Mode(_state.Settings) != "builtin" && ResolverLists.ModeList(_state.Settings).Count == 0)
            {
                ScanStatusText.Text = ResolverLists.Mode(_state.Settings) == "network"
                    ? Strings.Get("net_mode_no_dns") : Strings.Get("res_list_empty");
                return;
            }
            await tracker.StartAsync(server);
            RenderScan();
        }

        private void OnScanChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(RenderScan));
        }

        // Paints the Scan button, the status line, the stepper and the
        // saved box from the shared tracker, for the current tab only.
        private void RenderScan()
        {
            if (_state == null || _state.Scans == null || ScanButton == null) return;
            ScanTracker tracker = _state.Scans;
            string key = ResolverLists.PoolKey(_state.Settings);
            bool runningHere = tracker.IsRunningFor(key);
            bool runningElsewhere = tracker.Running && !runningHere;
            bool busy = tracker.Busy;
            ScanButton.Content = Strings.Get(runningHere ? "scan_stop" : "scan_btn");
            ScanButton.Style = (Style)FindResource(runningHere ? "OutlineButton" : "PrimaryButton");
            ScanButton.IsEnabled = runningHere ? !tracker.StopRequested : !busy;
            ScanUdpChip.Visibility = runningHere ? Visibility.Collapsed : Visibility.Visible;
            ScanUdpTcpChip.Visibility = runningHere ? Visibility.Collapsed : Visibility.Visible;
            ScanOverRunningText.Visibility = runningHere ? Visibility.Visible : Visibility.Collapsed;
            if (runningHere)
            {
                bool tcp = string.Equals(tracker.RunningScanOver, "udptcp", StringComparison.OrdinalIgnoreCase);
                ScanOverRunningText.Text = Strings.F("scan_running_over", "v", tcp ? "UDP + TCP" : "UDP");
            }
            ScanUdpChip.IsEnabled = !busy;
            ScanUdpTcpChip.IsEnabled = !busy;
            ResModeBuiltinChip.IsEnabled = !busy;
            ResModeCustomChip.IsEnabled = !busy;
            ResModeImportChip.IsEnabled = !busy;
            ResModeNetworkChip.IsEnabled = !busy;
            ImportButton.IsEnabled = !busy;
            CustomClearButton.IsEnabled = !busy;
            ImportClearButton.IsEnabled = !busy;

            CompletedScan done = runningHere ? null : tracker.CompletedFor(key);
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            if (runningHere)
            {
                ControlApiClient.ScanInfo live = tracker.Live ?? new ControlApiClient.ScanInfo();
                ScanStatusText.Text = live.RespondingResolvers > 0
                    ? Strings.F("scan_responding", "n", Strings.FaNum(live.RespondingResolvers.ToString(inv)))
                    : Strings.Get("scan_scanning");
                UpdateStepper(true, false, live.Stage, live.Tested, live.Total, live.RespondingResolvers, live.ScanVerifiedCount, 0);
            }
            else if (done != null)
            {
                ScanStatusText.Text = tracker.StatusFor(key) ?? string.Empty;
                UpdateStepper(true, true, 3, done.Tested, done.Total, done.Responding, done.Verified,
                    done.Rows == null ? 0 : done.Rows.Count);
            }
            else
            {
                ScanStatusText.Text = runningElsewhere ? Strings.Get("scan_scanning") : (tracker.StatusFor(key) ?? string.Empty);
                UpdateStepper(false, false, 0, 0, 0, 0, 0, 0);
            }
            RefreshSavedList(done != null);
        }

        // Stepper states: live while this tab's scan runs (real core
        // stage: 1 screening, 2 vetting, 3 ranking/saving), final once
        // it finished, hidden before the tab's first scan.
        private void UpdateStepper(bool show, bool completed, int coreStage, int tested, int total, int responding, int verified, int saved)
        {
            if (!show)
            {
                StepperPanel.Visibility = Visibility.Collapsed;
                return;
            }
            StepperPanel.Visibility = Visibility.Visible;
            int stage = completed ? 3 : (coreStage < 1 ? 1 : coreStage);
            string s1 = completed || stage > 1 ? "done" : "active";
            string s2 = completed || stage > 2 ? "done" : (stage == 2 ? "active" : "pending");
            string s3 = completed ? "done" : (stage == 3 ? "active" : "pending");
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            PaintStep(Step1Mark, Step1Name, Step1Stat, s1,
                (total > 0
                    ? Strings.F("st_scanned", "x", Strings.FaNum(tested.ToString(inv)), "y", Strings.FaNum(total.ToString(inv))) + " · "
                    : string.Empty)
                + Strings.F("st_responding", "n", Strings.FaNum(responding.ToString(inv))));
            PaintStep(Step2Mark, Step2Name, Step2Stat, s2,
                stage >= 2 || completed
                    ? Strings.F("st_verified", "n", Strings.FaNum(verified.ToString(inv)))
                    : string.Empty);
            PaintStep(Step3Mark, Step3Name, Step3Stat, s3,
                completed ? Strings.F(saved == 1 ? "step_saved_1" : "step_saved_n", "n", Strings.FaNum(saved.ToString(inv))) : string.Empty);
        }

        private static void PaintStep(TextBlock mark, TextBlock name, TextBlock stat, string state, string statText)
        {
            if (mark == null) return;
            if (state == "done")
            {
                mark.Text = "✓";
                mark.Foreground = (Brush)mark.FindResource("BrandOrange");
                name.Foreground = (Brush)name.FindResource("TextBrush");
                name.FontWeight = FontWeights.SemiBold;
            }
            else if (state == "active")
            {
                mark.Text = "●";
                mark.Foreground = (Brush)mark.FindResource("BrandOrange");
                name.Foreground = (Brush)name.FindResource("TextBrush");
                name.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                mark.Text = "○";
                mark.Foreground = (Brush)mark.FindResource("GreyBrush");
                name.Foreground = (Brush)name.FindResource("MutedBrush");
                name.FontWeight = FontWeights.Medium;
            }
            if (stat != null) stat.Text = statText ?? string.Empty;
        }

        // ---- Saved resolvers list ----

        // The saved box shows only after this tab's own scan finished
        // (Android 1.0.8-beta2): the saved pool, best first.
        private void RefreshSavedList(bool show)
        {
            if (SavedResolversPanel == null) return;
            SavedResolversPanel.Children.Clear();
            SavedBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                List<ScanRow> rows = RowsForCurrentList();
                SavedEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                int shown = Math.Min(ResolverLists.SeedCount, rows.Count);
                for (int i = 0; i < shown; i++)
                    SavedResolversPanel.Children.Add(BuildResolverRow(rows[i]));
                UpdateSavedBoxChrome(rows.Count);
            }
            if (_currentSub == "paths") RefreshPathsView();
        }

        // This list's saved resolvers: the finished scan's rows (with
        // RTT and transport), else the pool itself.
        private List<ScanRow> RowsForCurrentList()
        {
            var rows = new List<ScanRow>();
            if (_state == null) return rows;
            string key = ResolverLists.PoolKey(_state.Settings);
            CompletedScan done = _state.Scans == null ? null : _state.Scans.CompletedFor(key);
            if (done != null && done.Rows != null && done.Rows.Count > 0)
            {
                foreach (ScanResolver r in done.Rows)
                    rows.Add(new ScanRow { Addr = r.Addr, RttMs = r.RttMs, Transport = r.Transport ?? string.Empty });
                return rows;
            }
            foreach (string addr in ResolverLists.Pool(_state.Settings))
                rows.Add(new ScanRow { Addr = addr, RttMs = -1, Transport = string.Empty });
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
                FontSize = TypeScale.Body,
                Foreground = (Brush)FindResource("TextBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(ip, 0);
            grid.Children.Add(ip);

            string tag = TransportTag(row.Transport);
            if (!string.IsNullOrEmpty(tag))
            {
                // Android TransportTag colours (SettingsScreen.kt):
                // UDP = blue 16% bg + blue text; TCP = orange 20% bg +
                // orange text; UDP·TCP = blue 16% bg + ORANGE text —
                // the tag means both transports (blue is UDP, orange
                // is TCP), so Android itself mixes them by design; the
                // bug was the all-grey tag (and the preview's brown
                // text, a colour Android never uses for these tags).
                // Radius 8, padding 6/1, SemiBold. Blue text is
                // BrandBlue in light, BrandBlueLight in dark (plain
                // BrandBlue would be unreadable on the dark tinted bg).
                TransportTagColors(row.Transport, out Brush tagBg, out Brush tagFg);
                var tagBorder = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = tagBg,
                    Padding = new Thickness(7, 0, 7, 2),
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                tagBorder.Child = new TextBlock { Text = tag, FontSize = TypeScale.Caption, FontWeight = FontWeights.Bold, Foreground = tagFg, FlowDirection = FlowDirection.LeftToRight, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(tagBorder, 1);
                grid.Children.Add(tagBorder);
            }

            var ms = new TextBlock
            {
                Text = row.RttMs >= 0 ? Strings.FaNum(row.RttMs.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " ms" : "—",
                FontSize = TypeScale.Small,
                Foreground = (Brush)FindResource("MutedBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(ms, 2);
            grid.Children.Add(ms);

            var copy = new Button
            {
                Content = Strings.Get("copy"),
                Style = (Style)FindResource("OutlineButton"),
                Tag = row.Addr
            };
            A11y.Label(copy, Strings.F("a11y_copy_value", "v", row.Addr));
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

        // Background + text brush for a resolver transport tag, per
        // Android's TransportTag (see BuildResolverRow). Unknown
        // transports fall through to the UDP (blue) pair; callers only
        // call this when TransportTag returned a non-empty label.
        // TCP is solid logo orange with white text, like Android's
        // orange buttons — not orange text on a peach tint. UDP·TCP
        // keeps Android's own pair (orange text on the blue bg: blue
        // is UDP, orange is TCP).
        private void TransportTagColors(string transport, out Brush bg, out Brush fg)
        {
            string t = (transport ?? string.Empty).Trim().ToLowerInvariant();
            if (t == "tcp")
            {
                bg = (Brush)FindResource("BrandOrange");
                fg = (Brush)FindResource("OnBrandOrange");
            }
            else if (t == "udp+tcp" || t == "udp/tcp" || t == "both")
            {
                bg = (Brush)FindResource("TagBlueBg");
                fg = (Brush)FindResource("BrandOrange");
            }
            else
            {
                bg = (Brush)FindResource("TagBlueBg");
                fg = (Brush)FindResource(ThemeManager.IsDark ? "BrandBlueLight" : "BrandBlue");
            }
        }

        private void ResolverCopy_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.Tag == null) return;
            ClipboardSafe.TryCopy(button.Tag.ToString());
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
                Toast.Show(Strings.Get("copy_nothing"));
                return;
            }
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, lines.ToArray()));
                Toast.Show(Strings.F(lines.Count == 1 ? "copied_1" : "copied_n", "n", Strings.FaNum(lines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
            catch (Exception ex)
            {
                // Toast, not ScanStatusText: from the Paths subpage
                // that status line is hidden and the failure was
                // invisible.
                Toast.Show(Strings.F("copy_fail", "e", ex.Message));
            }
        }

        private void RefreshPathsView()
        {
            if (PathsListPanel == null) return;
            PathsListPanel.Children.Clear();
            List<ScanRow> rows = RowsForCurrentList();
            PathsEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            int shown = Math.Min(24, rows.Count);
            for (int i = 0; i < shown; i++) PathsListPanel.Children.Add(BuildResolverRow(rows[i]));
        }

        // ---- (5) Routing & bandwidth ----

        // VPN section: only Kill switch + Local network direct.
        // Both apply at the next VPN connection (the service is
        // started with them); while connected that is said
        // honestly with a toast instead of pretending they apply
        // live.
        private void KillSwitchSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.KillSwitch = KillSwitchSwitch.IsChecked == true;
            _state.SaveSettings();
            _state.OnLog(_state.Settings.KillSwitchEnabled
                ? "Kill switch turned on. It applies on the next VPN connection."
                : "WARN: kill switch turned off; a VPN failure will not hold traffic blocked. It applies on the next VPN connection.");
            LanDirectSwitch.IsEnabled = _state.Settings.KillSwitchEnabled;
            if (_connection != null && _connection.IsConnected)
                Toast.Show(Strings.Get("vpn_next_connect"));
        }

        private void LanDirectSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.LanDirect = LanDirectSwitch.IsChecked == true;
            _state.SaveSettings();
            _state.OnLog(_state.Settings.LanDirectEnabled
                ? "Local network direct turned on. It applies on the next VPN connection."
                : "Local network direct turned off. It applies on the next VPN connection.");
            if (_connection != null && _connection.IsConnected)
                Toast.Show(Strings.Get("vpn_next_connect"));
        }

        private void BypassSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            bool previous = _state.Settings.BypassEnabled;
            _state.Settings.BypassEnabled = BypassSwitch.IsChecked == true;
            _state.SaveSettings();
            BypassWarningBox.Visibility = _state.Settings.BypassEnabled ? Visibility.Visible : Visibility.Collapsed;
            // Android applies the geo bypass live, without a reconnect
            // (VPN and Proxy alike, /v1/live-settings).
            if (_connection != null && _connection.IsConnected &&
                previous != _state.Settings.BypassEnabled)
                _ = _connection.ApplyLiveSettingsAsync(_state.Settings);
        }

        private async void GeoUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            GeoUpdateButton.IsEnabled = false;
            GeoStatusText.Text = Strings.Get("geo_checking");
            try
            {
                string message = await GeoUpdateHelper.RequestUpdateAsync(_state).ConfigureAwait(false);
                Dispatcher.Invoke(() =>
                {
                    GeoStatusText.Text = message;
                    GeoUpdateButton.IsEnabled = true;
                    Refresh();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    GeoStatusText.Text = ex.Message;
                    GeoUpdateButton.IsEnabled = true;
                });
            }
        }

        private void BypassBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            InlineError.Clear(BypassErrorText);
        }

        private void BypassBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            string normalized;
            int count;
            string errorKey;
            if (!RoutingSettingsValidator.TryNormalizeBypassList(
                    BypassBox.Text, out normalized, out count, out errorKey))
            {
                // Invalid entries are never saved, echoed or
                // logged; the text stays for correction and the
                // saved list keeps applying until it is valid.
                InlineError.Show(BypassErrorText, Strings.Get("bypass_invalid"));
                return;
            }
            InlineError.Clear(BypassErrorText);
            string previous = _state.Settings.BypassList ?? string.Empty;
            _state.Settings.BypassList = normalized;
            _state.SaveSettings();
            if (!string.Equals(previous, normalized, StringComparison.Ordinal))
            {
                BypassBox.Text = normalized;
                if (_connection != null && _connection.IsConnected)
                    _ = _connection.ApplyLiveSettingsAsync(_state.Settings);
                Toast.ShowKey("toast_saved");
            }
        }

        private void BandwidthBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            InlineError.Clear(BwErrorText);
        }

        private void BandwidthBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null) return;
            bool down = box == BwDownBox;
            int previous = down ? _state.Settings.BwDown : _state.Settings.BwUp;
            int v;
            if (!int.TryParse(box.Text, out v) ||
                !RoutingSettingsValidator.IsValidBandwidth(v))
            {
                box.Text = previous
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                InlineError.Show(BwErrorText, Strings.Get("bw_invalid"));
                return;
            }
            InlineError.Clear(BwErrorText);
            if (down) _state.Settings.BwDown = v; else _state.Settings.BwUp = v;
            _state.SaveSettings();
            if (v != previous && _connection != null && _connection.IsConnected)
                _ = _connection.ApplyLiveSettingsAsync(_state.Settings);
            if (v != previous) Toast.ShowKey("toast_saved");
        }

        // ---- (6) Appearance & system ----

        private string StoredLanguageKey()
        {
            string stored = _state != null && _state.Settings != null
                ? _state.Settings.Language : null;
            return string.Equals(stored, "en", StringComparison.OrdinalIgnoreCase) ? "en"
                : string.Equals(stored, "fa", StringComparison.OrdinalIgnoreCase) ? "fa"
                : "system";
        }

        private void LangChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Language = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(StoredLanguageKey(), LangSystemChip, LangEnChip, LangFaChip);
        }

        private void ThemeChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Theme = chip.Tag.ToString();
            _state.SaveSettings();
            // Apply at once: ThemeManager swaps the theme brush
            // resources (XAML uses {DynamicResource}), so every page
            // (and the tray menu, via ThemeChanged) follows
            // immediately — no restart. Apply BEFORE painting the
            // chips: PaintChip resolves brush instances, and painting
            // first left the unselected chips in the old theme's
            // colours (dark ovals on the light theme).
            ThemeManager.Apply(_state.Settings.Theme);
            PaintAllChips();
        }

        private void SpeedTraySwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.SpeedTray = SpeedTraySwitch.IsChecked == true;
            _state.SaveSettings();
        }

        private void LogsSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.Settings.LogsEnabled = LogsSwitch.IsChecked == true;
            _state.SaveSettings();
            // The core follows the switch too (dial destinations stay
            // out of its stats while it is off), live.
            if (_connection != null) _ = _connection.ApplyLiveSettingsAsync(_state.Settings);
            // Logged after the switch so turning logging on records
            // itself; turning it off writes nothing further.
            _state.OnLog("Diagnostic logging turned on (bounded, rotates at 2 MB).");
        }

        // ---- Colours (Android 1.0.8) ----

        private void UpdateColorsPanel()
        {
            if (_state == null || _state.Settings == null) return;
            bool custom = ColorPalette.IsCustom;
            PaintChipGroup(custom ? "custom" : "unbar", ColorsUnbarChip, ColorsCustomChip);
            CustomColorsPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            if (!custom) return;
            var main = new SolidColorBrush(ColorPalette.Main); main.Freeze();
            var accent = new SolidColorBrush(ColorPalette.Accent); accent.Freeze();
            ColorMainSwatch.Background = main;
            ColorAccentSwatch.Background = accent;
            Color card = ThemeManager.Surface;
            bool low = ColorPalette.Contrast(ColorPalette.Main, card) < 3.0 ||
                       ColorPalette.Contrast(ColorPalette.Accent, card) < 3.0;
            ColorsContrastBox.Visibility = low ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyColors()
        {
            _state.SaveSettings();
            // Swaps the brand brushes and raises ThemeChanged, so every
            // page repaints its code-painted chips and tags too.
            ThemeManager.Apply(_state.Settings.Theme);
            UpdateColorsPanel();
        }

        private void ColorsChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.ColorMode = string.Equals(chip.Tag.ToString(), "custom", StringComparison.Ordinal) ? "custom" : "unbar";
            ApplyColors();
        }

        private void ColorSwatch_Click(object sender, RoutedEventArgs e)
        {
            Button swatch = sender as Button;
            if (swatch == null) return;
            bool main = string.Equals(swatch.Tag as string, "main", StringComparison.Ordinal);
            var dialog = new UnbarWindows.Dialogs.ColorPickerDialog(
                Strings.Get(main ? "colors_main" : "colors_accent"),
                main ? ColorPalette.PickedMain : ColorPalette.PickedAccent)
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() != true) return;
            if (main) _state.Settings.ColorMain = ColorPalette.ToHex(dialog.Picked);
            else _state.Settings.ColorAccent = ColorPalette.ToHex(dialog.Picked);
            _state.Settings.ColorMode = "custom";
            ApplyColors();
        }

        // Back to Unbar's blue and orange; the picked pair is reset too.
        private void ColorsResetButton_Click(object sender, RoutedEventArgs e)
        {
            _state.Settings.ColorMode = "unbar";
            _state.Settings.ColorMain = string.Empty;
            _state.Settings.ColorAccent = string.Empty;
            ApplyColors();
        }

        // ---- Backup (Android 1.0.8 BackupManager format) ----

        private void BackupCreateButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = Strings.Get("backup_create"),
                FileName = BackupManager.DefaultFileName(),
                DefaultExt = ".json",
                Filter = "Unbar backup (*.json)|*.json|All files (*.*)|*.*",
                AddExtension = true,
                OverwritePrompt = true
            };
            if (dialog.ShowDialog() != true) return;
            try
            {
                BackupManager.Write(_state, dialog.FileName);
                int n = _state.ServersSnapshot().Count;
                BackupStatusText.Text = Strings.F("backup_saved", "n", Strings.FaNum(n.ToString(CultureInfo.InvariantCulture)));
                Toast.Show(BackupStatusText.Text);
                _state.OnLog("Backup saved (" + n + " servers).");
            }
            catch (Exception ex)
            {
                BackupStatusText.Text = Strings.Get("backup_save_failed");
                _state.OnLog("ERROR: backup could not be saved: " + ex.Message);
            }
        }

        private async void BackupRestoreButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = Strings.Get("backup_restore"),
                Filter = "Unbar backup (*.json)|*.json|All files (*.*)|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog() != true) return;
            BackupManager.InvalidReason reason;
            BackupManager.Preview preview = BackupManager.Read(dialog.FileName, out reason);
            if (preview == null)
            {
                string key = reason == BackupManager.InvalidReason.TooLarge ? "backup_invalid_too_large"
                    : reason == BackupManager.InvalidReason.NewerSchema ? "backup_invalid_newer"
                    : reason == BackupManager.InvalidReason.ReadFailed ? "backup_read_failed"
                    : "backup_invalid_malformed";
                BackupStatusText.Text = Strings.Get(key);
                return;
            }
            System.Globalization.CultureInfo inv = CultureInfo.InvariantCulture;
            var body = new StringBuilder();
            string when = preview.Backup.CreatedAtMs > 0
                ? new DateTime(BackupManager.MsToTicksPublic(preview.Backup.CreatedAtMs), DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", inv)
                : "—";
            body.AppendLine(string.IsNullOrEmpty(preview.Backup.AppVersionName)
                ? Strings.F("backup_from", "d", when)
                : Strings.F("backup_from_version", "d", when, "v", preview.Backup.AppVersionName));
            body.AppendLine();
            body.AppendLine(Strings.Get("backup_count_servers") + ": " + Strings.FaNum(preview.Servers.ToString(inv)));
            body.AppendLine(Strings.Get("backup_count_subscriptions") + ": " + Strings.FaNum(preview.Subscriptions.ToString(inv)));
            body.AppendLine(Strings.Get("backup_count_custom") + ": " + Strings.FaNum(preview.CustomResolvers.ToString(inv)));
            body.AppendLine(Strings.Get("backup_count_import") + ": " + Strings.FaNum(preview.ImportedResolvers.ToString(inv)));
            body.AppendLine();
            body.AppendLine(Strings.Get("backup_restore_body"));
            if (_connection != null && _connection.IsConnected) body.AppendLine(Strings.Get("backup_restore_reconnect_note"));
            MessageBoxResult answer = MessageBox.Show(Window.GetWindow(this), body.ToString(),
                Strings.Get("backup_restore_t"), MessageBoxButton.OKCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel);
            if (answer != MessageBoxResult.OK) return;
            try
            {
                BackupManager.RestoreResult result = BackupManager.Restore(_state, preview.Backup);
                // Autostart is not part of a backup; the language and
                // theme are: re-apply the shell labels too.
                string text = Strings.F("backup_restored", "a", Strings.FaNum(result.ServersAdded.ToString(inv)),
                    "s", Strings.FaNum(result.ServersSkipped.ToString(inv)),
                    "u", Strings.FaNum(result.SubscriptionsAdded.ToString(inv)));
                if (result.BypassDropped > 0)
                {
                    text += " " + Strings.F("backup_bypass_dropped", "n", Strings.FaNum(result.BypassDropped.ToString(inv)));
                    _state.OnLog("Backup restore: " + result.BypassDropped.ToString(inv) +
                        " custom bypass entries left out (invalid or past the 512-entry cap).");
                }
                if (_connection != null && _connection.IsConnected)
                {
                    text += " " + Strings.Get("backup_restored_reconnect");
                    await _connection.ApplyLiveSettingsAsync(_state.Settings).ConfigureAwait(true);
                }
                BackupStatusText.Text = text;
                Toast.Show(text);
                Refresh();
            }
            catch (Exception ex)
            {
                BackupStatusText.Text = Strings.Get("backup_restore_failed");
                _state.OnLog("ERROR: backup restore failed: " + ex.Message);
            }
        }

        // ---- (7) Logs & troubleshooting ----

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
            try { await RunUpdateCheckAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    UpdateRowButton.IsEnabled = true;
                    UpdateResultText.Text = Strings.F("upd_fail", "e", ex.Message);
                });
            }
        }

        private async Task RunUpdateCheckAsync()
        {
            Dispatcher.Invoke(() =>
            {
                UpdateRowButton.IsEnabled = false;
                UpdateResultText.Text = Strings.Get("upd_checking");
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
                    UpdateResultText.Text = Strings.F("upd_new", "v", result.LatestVersion);
                    OpenReleaseButton.Visibility = Visibility.Visible;
                }
                else
                {
                    UpdateResultText.Text = Strings.F("upd_latest", "v", UpdateChecker.CurrentVersion);
                }
            });
        }

        private void OpenReleaseButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_releaseUrl)) return;
            try { Process.Start(_releaseUrl); }
            catch (Exception) { Toast.ShowKey("link_open_fail"); ClipboardSafe.TryCopy(_releaseUrl, false); }
        }

        // ---- Scan result parsing ----

        // /v1/scan LastResult is the core's LastScanResult JSON:
        // {"responding":[{"addr":"1.1.1.1:53","rttMs":24,
        // "transport":"udp"}],"total":2462}. Returns null when the
        // string is empty or unparseable (never throws).
        internal static List<ScanRow> ParseScanResult(string json, out int total)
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

        internal sealed class ScanRow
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
