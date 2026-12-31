using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    // Full Settings page, in Android 1.1.0 order: Connection,
    // Resolvers (+ the 3-stage scan), Psiphon, Routing, Protection,
    // Local proxy, Share connection, Bandwidth limit, Appearance &
    // language, Backup, System & diagnostics. Sub-pages (network test, logs,
    // history) are hosted inside this page; the shell opens them
    // through ShowSubPage.
    //
    // Honesty notes (see also the report):
    // - The scan is the shared ScanTracker (AppState.Scans), also used
    // by Home: the stepper and the saved box show only on the tab
    // (list) that was scanned, live while it runs and final once it
    // finished. There is no Pause.
    // - LAN binds the proxies to all interfaces when on (the core
    // /v1/connect "lan" flag); the note below the toggle says so
    // honestly, including the password protection and the
    // firewall prompt. Autostart is a real HKCU Run entry
    // (AutostartManager); the toggle always shows the entry's
    // real state, not the stored preference.
    // - The geo Update button never invents a version: see
    // GeoUpdateHelper in GeoPage.xaml.cs.
    public partial class SettingsPage : UserControl, IPageRefreshable
    {
        private AppState _state;
        private ConnectionService _connection;
        private readonly Dictionary<string, UserControl> _subPages =
            new Dictionary<string, UserControl>(StringComparer.OrdinalIgnoreCase);
        private string _currentSub = string.Empty;
        // Path diagnostics panel (System & diagnostics): expanded state,
        // the last fetched live paths (for Copy), and fetch bookkeeping
        // so status ticks cannot stack up /v1/stats requests.
        private bool _pathDiagExpanded;
        private List<ControlApiClient.StatsPath> _pathDiagPaths;
        private bool _pathDiagFetching;
        private DateTime _pathDiagLastFetch = DateTime.MinValue;
        private bool _geoInfoFetching;

        // A manual scan is starting or running (any list): the list and
        // transport choices are locked meanwhile.
        private bool ScanBusy { get { return _state != null && _state.Scans != null && _state.Scans.Busy; } }
        // Saved-resolver box: 5 rows visible, best 24 listed,
        // the stored pool holds the best 96 (1.1.0).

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
        private readonly PasswordReveal _passwordReveal;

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
            _passwordReveal = new PasswordReveal(ProxyPassBox, ProxyPassTextBox,
                PassEyeButton, () => _state != null && _state.Settings != null && _state.Settings.ProxyAuthEnabled, () => IsVisible);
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
            Dispatcher.Invoke(() =>
            {
                UpdateAutoValues();
                UpdatePsiphonStatus();
                _ = RefreshPathDiagAsync(false);
            });
        }

        // Live Auto lines, like Android: only a real value in use on a
        // live connection, never a "waiting" line and never a size
        // still being tested. Manual chip: no value line (a stored
        // exact size shows as its own chip instead).
        private void UpdateAutoValues()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            ControlApiClient.StatusInfo status = _connection != null ? _connection.LastStatus : null;
            bool dnsAuto = string.Equals(s.DnsSize, "auto", StringComparison.OrdinalIgnoreCase);
            int dnsInUse = dnsAuto && status != null && status.Connected && _connection.IsConnected
                ? status.EffectiveMaxAnswer : 0;
            DnsAutoValueText.Visibility = dnsInUse > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (dnsInUse > 0)
                DnsAutoValueText.Text = Strings.F("auto_value", "v", Strings.FaNum(dnsInUse.ToString(CultureInfo.InvariantCulture)));
            // MTU Auto: only the value in use on a live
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
                UpdatePsiphonStatus();
                _ = RefreshPathDiagAsync(true);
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
            SettingsSearchLabel.Text = Strings.Get("settings_search_ph");
            SettingsNoResultsText.Text = Strings.Get("settings_no_results");
            A11y.Label(SettingsSearchClearButton, Strings.Get("settings_search_clear"));
            System.Windows.Automation.AutomationProperties.SetName(
                SettingsSearchBox, Strings.Get("settings_search_ph"));
            ProxySectionTitle.Text = Strings.Get("set_proxy");
            ProtectionSectionTitle.Text = Strings.Get("set_vpn");
            KillSwitchLabelText.Text = Strings.Get("f_kill_switch");
            KillSwitchSubText.Text = Strings.Get("f_kill_switch_note");
            A11y.Label(KillSwitchSwitch, Strings.Get("f_kill_switch"));
            LanDirectLabelText.Text = Strings.Get("f_lan_direct");
            LanDirectSubText.Text = Strings.Get("f_lan_direct_note");
            A11y.Label(LanDirectSwitch, Strings.Get("f_lan_direct"));
            VpnSettingsNoteText.Text = Strings.Get("vpn_settings_note");
            SocksPortLabel.Text = Strings.Get("f_port");
            SocksPortDefaultText.Text = Strings.Get("socks_port_default");
            HttpPortLabel.Text = Strings.Get("f_hport");
            // The port grid is forced LTR so labels stay physically left of the
            // fields; the label text itself follows the UI direction for bidi.
            SocksPortLabel.FlowDirection = Strings.Direction;
            HttpPortLabel.FlowDirection = Strings.Direction;
            ProxyUserLabel.Text = Strings.Get("f_user");
            ProxyPassLabel.Text = Strings.Get("f_pass");
            _passwordReveal.RefreshLabel();
            CredsSaveButton.Content = Strings.Get("save");
            AuthLabelText.Text = Strings.Get("f_proxy_auth");
            AuthSubText.Text = Strings.Get("f_proxy_auth_sub");
            A11y.Label(AuthSwitch, Strings.Get("f_proxy_auth"));
            ShareSectionTitle.Text = Strings.Get("set_share");
            LanLabelText.Text = Strings.Get("f_lan");
            A11y.Label(LanSwitch, Strings.Get("f_lan"));
            UpdateLanNote();
            UpdateLanAddress();
            AutostartLabelText.Text = Strings.Get("f_autostart");
            A11y.Label(AutostartSwitch, Strings.Get("f_autostart"));
            AutostartNoteText.Text = _autostartFailed ? Strings.Get("f_autostart_failed") : Strings.Get("f_autostart_note");
            ConnSectionTitle.Text = Strings.Get("set_conn");
            TcpLabelText.Text = Strings.Get("f_tcp");
            TcpSubText.Text = Strings.Get("f_tcp_note");
            A11y.Label(TcpSwitch, Strings.Get("f_tcp"));
            MtuLabel.Text = Strings.Get("f_mtu");
            MtuAutoChip.Content = Strings.Get("auto");
            Mtu1280Chip.Content = Strings.FaNum("1280");
            Mtu1400Chip.Content = Strings.FaNum("1400");
            Mtu1500Chip.Content = Strings.FaNum("1500");
            MtuNoteText.Text = Strings.Get("f_mtu_note");
            DnsSizeLabel.Text = Strings.Get("f_dns_size");
            DnsAutoChip.Content = Strings.Get("auto");
            Dns512Chip.Content = Strings.FaNum("512");
            Dns1232Chip.Content = Strings.FaNum("1232");
            DnsAutoNoteText.Text = Strings.Get("f_dns_note");
            AppliesNoteText.Text = Strings.Get("applies_note");
            NetTestRowTitle.Text = Strings.Get("nt_title");
            NetTestRowSub.Text = Strings.Get("nt_sub");
            ResSectionTitle.Text = Strings.Get("set_resolvers");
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
            CustomClearButton.Content = Strings.Get("res_clear");
            CustomViewButton.Content = Strings.Get(CustomListBox.Visibility == Visibility.Visible ? "import_hide_list" : "import_view_list");
            ImportClearButton.Content = Strings.Get("res_clear");
            ImportViewButton.Content = Strings.Get(ImportListBox.Visibility == Visibility.Visible ? "import_hide_list" : "import_view_list");
            ImportNoteText.Text = Strings.Get("res_import_note");
            ImportNote2Text.Text = Strings.Get("res_import_note_kept");
            ResRememberText.Text = Strings.Get("applies_note");
            ScanButton.Content = Strings.Get(_state != null && _state.Scans != null && _state.Scans.Running ? "scan_stop" : "scan_btn_long");
            Step1Name.Text = Strings.Get("scan_s1");
            Step2Name.Text = Strings.Get("scan_s2");
            Step3Name.Text = Strings.Get("scan_s3");
            RoutingSectionTitle.Text = Strings.Get("set_routing");
            BypassLabelText.Text = Strings.Get("f_bypass");
            A11y.Label(BypassSwitch, Strings.Get("f_bypass"));
            GeoUpdateButton.Content = Strings.Get("geo_update_btn");
            BypassListLabel.Text = Strings.Get("f_bypass_list");
            BypassPlaceholderText.Text = Strings.Get("f_bypass_list");
            BypassHintText.Text = Strings.Get("f_bypass_list_sub");
            BandwidthSectionTitle.Text = Strings.Get("f_bw_title");
            BwUpLabel.Text = Strings.Get("f_bw_up");
            BwDownLabel.Text = Strings.Get("f_bw_down");
            BwHintText.Text = Strings.Get("f_bw_sub");
            AppearanceTitle.Text = Strings.Get("set_appearance");
            LangLabel.Text = Strings.Get("f_lang");
            ThemeLabel.Text = Strings.Get("f_theme");
            ThemeSystemChip.Content = Strings.Get("theme_system");
            ThemeLightChip.Content = Strings.Get("theme_light");
            ThemeDarkChip.Content = Strings.Get("theme_dark");
            ThemeHcChip.Content = Strings.Get("theme_high_contrast");
            SpeedTrayLabelText.Text = Strings.Get("f_speed_tray");
            SpeedTrayNoteText.Text = Strings.Get("f_speed_tray_sub");
            A11y.Label(SpeedTraySwitch, Strings.Get("f_speed_tray"));
            LangSystemChip.Content = Strings.Get("lang_system");
            LogsLabelText.Text = Strings.Get("f_logs");
            LogsNoteText.Text = Strings.Get("f_logs_sub");
            A11y.Label(LogsSwitch, Strings.Get("f_logs"));
            SystemSectionTitle.Text = Strings.Get("set_logs");
            LogsRowTitle.Text = Strings.Get("view_logs");
            HistoryRowTitle.Text = Strings.Get("hist_title");
            PathDiagTitleText.Text = Strings.Get("path_diag_title");
            PathDiagSubText.Text = Strings.Get("path_diag_subtitle");
            PathDiagCopyButton.Content = Strings.Get("copy");
            SavedEmptyText.Text = Strings.Get("pool_empty");
            BackButton.Content = Strings.IsPersian ? Strings.Get("back") + " ›" : "‹ " + Strings.Get("back");
            string chevron = Strings.IsPersian ? "‹" : "›";
            NetTestChevron.Text = chevron;
            LogsChevron.Text = chevron;
            HistoryChevron.Text = chevron;
            PathDiagChevron.Text = _pathDiagExpanded ? "⌃" : "⌄";
            // Chevron rows carry their title as accessible name +
            // tooltip (the row content is a Grid, so without this
            // a screen reader gets no name for the button).
            A11y.Label(NetTestRowButton, Strings.Get("nt_title"));
            A11y.Label(LogsRowButton, Strings.Get("view_logs"));
            A11y.Label(HistoryRowButton, Strings.Get("hist_title"));
            A11y.Label(PathDiagHeaderButton, Strings.Get("path_diag_title"));
            // Switch/row explanations + expanded state (screen
            // readers do not associate the subtitle text blocks).
            A11y.Help(KillSwitchSwitch, Strings.Get("f_kill_switch_note"));
            A11y.Help(LanDirectSwitch, Strings.Get("f_lan_direct_note"));
            A11y.Help(AuthSwitch, Strings.Get("f_proxy_auth_sub"));
            A11y.Help(AutostartSwitch, AutostartNoteText.Text);
            A11y.Help(TcpSwitch, Strings.Get("f_tcp_note"));
            A11y.Help(SpeedTraySwitch, Strings.Get("f_speed_tray_sub"));
            A11y.Help(LogsSwitch, Strings.Get("f_logs_sub"));
            A11y.Help(NetTestRowButton, Strings.Get("nt_sub"));
            A11y.Help(PathDiagHeaderButton, Strings.Get("path_diag_subtitle"));
            A11y.Expanded(PathDiagHeaderButton, _pathDiagExpanded);
            // Same-named chips carry their group in the name.
            A11y.Name(MtuAutoChip,
                Strings.Get("f_mtu") + ": " + Strings.Get("auto"));
            A11y.Name(DnsAutoChip,
                Strings.Get("f_dns_size") + ": " + Strings.Get("auto"));
            A11y.Name(ThemeSystemChip,
                Strings.Get("f_theme") + ": " + Strings.Get("theme_system"));
            A11y.Name(LangSystemChip,
                Strings.Get("f_lang") + ": " + Strings.Get("lang_system"));
            A11y.Label(GeoUpdateButton, Strings.Get("geo_update_btn"));
            A11y.Label(BackButton, Strings.Get("back"));
            A11y.Label(ScanCopyAllButton, Strings.Get("copy_all"));
            // Field names for Narrator (adjacent labels are not
            // associated automatically) + section headings.
            A11y.Name(SocksPortBox, Strings.Get("f_port"));
            A11y.Name(HttpPortBox, Strings.Get("f_hport"));
            A11y.Name(ProxyUserBox, Strings.Get("f_user"));
            A11y.Name(ProxyPassBox, Strings.Get("f_pass"));
            A11y.Name(ProxyPassTextBox, Strings.Get("f_pass"));
            A11y.Name(CustomBox, Strings.Get("f_custom_list"));
            A11y.Name(CustomListBox, Strings.Get("f_custom_list"));
            A11y.Name(ImportListBox, Strings.Get("res_import"));
            A11y.Name(BypassBox, Strings.Get("f_bypass_list"));
            A11y.Name(BwUpBox, Strings.Get("f_bw_up"));
            A11y.Name(BwDownBox, Strings.Get("f_bw_down"));
            A11y.Heading(SettingsTitleText);
            A11y.Heading(ConnSectionTitle);
            A11y.Heading(ResSectionTitle);
            A11y.Heading(RoutingSectionTitle);
            A11y.Heading(ProtectionSectionTitle);
            A11y.Heading(ProxySectionTitle);
            A11y.Heading(ShareSectionTitle);
            A11y.Heading(BandwidthSectionTitle);
            A11y.Heading(AppearanceTitle);
            A11y.Heading(BackupSectionTitle);
            A11y.Heading(SystemSectionTitle);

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
            _passwordReveal.RefreshLabel();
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
            // The Local SOCKS proxy card stays visible in both modes
            // (Android), so it can be configured before switching.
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

            UpdateGeoLines();
            _ = RefreshGeoInfoAsync();
            if (!BypassBox.IsKeyboardFocusWithin) BypassBox.Text = s.BypassList ?? string.Empty;
            UpdateBypassPlaceholder();
            if (!BwDownBox.IsKeyboardFocusWithin) BwDownBox.Text = s.BwDown.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!BwUpBox.IsKeyboardFocusWithin) BwUpBox.Text = s.BwUp.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Language chips paint the effective language: the
            // stored default is "system", which matches neither chip.
            PaintChipGroup(StoredLanguageKey(), LangSystemChip, LangEnChip, LangFaChip);
            PaintChipGroup(s.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip, ThemeHcChip);
            UpdateColorsPanel();

            RefreshPsiphon();
            RenderScan();
            if (_pathDiagExpanded)
            {
                RenderPathDiag();
                _ = RefreshPathDiagAsync(true);
            }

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

        // ---- Settings search ----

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
                new SettingsSection { Card = ConnSection, Keywords =
                    "connection tcp dns answer size mtu network test packet " +
                    "اتصال اندازه سایز پاسخ تست شبکه" },
                new SettingsSection { Card = ResSection, Keywords =
                    "resolvers resolver scan custom import network dns saved udp list " +
                    "ریزالور اسکن سفارشی وارد کردن شبکه ذخیره شده لیست فهرست" },
                new SettingsSection { Card = PsiphonSection, Keywords =
                    "psiphon exit country auto fastest home " +
                    "سایفون کشور خروجی خودکار سریع‌ترین صفحه اصلی" },
                new SettingsSection { Card = RoutingSection, Keywords =
                    "routing geo bypass iran custom list version update " +
                    "مسیریابی جغرافیایی عبور ایران لیست سفارشی نسخه به‌روزرسانی" },
                new SettingsSection { Card = ProtectionSection, Keywords =
                    "vpn protection kill switch lan direct local network service " +
                    "محافظت قطع اینترنت شبکه محلی مستقیم سرویس" },
                new SettingsSection { Card = ProxySection, Keywords =
                    "local socks proxy http port username password credentials authentication telegram " +
                    "پراکسی محلی پورت نام کاربری رمز عبور احراز هویت تلگرام" },
                new SettingsSection { Card = ShareSection, Keywords =
                    "share connection lan local network address devices " +
                    "اشتراک اتصال شبکه محلی آدرس دستگاه" },
                new SettingsSection { Card = BandwidthSection, Keywords =
                    "bandwidth limit upload download cap speed " +
                    "پهنای باند محدودیت آپلود دانلود سقف سرعت" },
                new SettingsSection { Card = AppearanceSection, Keywords =
                    "appearance language english persian theme dark light colors colours color accent " +
                    "ظاهر زبان فارسی انگلیسی پوسته تم تیره روشن رنگ رنگ‌ها تأکید" },
                new SettingsSection { Card = BackupSection, Keywords =
                    "backup restore export file servers subscriptions settings " +
                    "پشتیبان پشتیبان‌گیری بازگردانی فایل سرورها اشتراک تنظیمات" },
                new SettingsSection { Card = SystemSection, Keywords =
                    "system diagnostics autostart startup sign in windows tray speed logs history connection paths route " +
                    "سیستم عیب‌یابی اجرای خودکار ورود ویندوز سینی سرعت لاگ سابقه اتصال مسیر" },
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
            PaintChipGroup(s.Theme, ThemeSystemChip, ThemeLightChip, ThemeDarkChip, ThemeHcChip);
        }

        private void PaintChipGroup(string value, params Button[] chips)
        {
            if (chips == null) return;
            foreach (Button chip in chips)
            {
                string tag = chip.Tag as string;
                bool selected = string.Equals(tag, value, StringComparison.OrdinalIgnoreCase);
                if (chip == ScanUdpChip || chip == ColorsUnbarChip ||
                    chip == LangSystemChip || chip == ThemeSystemChip ||
                    chip == ResModeBuiltinChip ||
                    chip == MtuAutoChip || chip == DnsAutoChip)
                    ChipPaint.Primary(chip, selected);
                else ChipPaint.Accent(chip, selected);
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

        // DNS answer size chips: Auto / 512 / 1232. A
        // stored size that is none of them (legacy 752/992, or a
        // network test class size) keeps its own selected chip so the
        // choice stays visible; tapping another chip removes it.
        private void PaintDnsChips()
        {
            string v = _state.Settings.DnsSize ?? "auto";
            bool extra = !string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase) && v != "512" && v != "1232";
            DnsExtraChip.Visibility = extra ? Visibility.Visible : Visibility.Collapsed;
            DnsExtraChip.Tag = extra ? v : string.Empty;
            DnsExtraChip.Content = extra ? Strings.FaNum(v) : string.Empty;
            PaintChipGroup(v, DnsAutoChip, Dns512Chip, Dns1232Chip, DnsExtraChip);
        }

        private void UpdateResolverModePanels()
        {
            string mode = CurrentListKey();
            CustomListPanel.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            ImportPanel.Visibility = mode == "import" ? Visibility.Visible : Visibility.Collapsed;
            NetworkPanel.Visibility = mode == "network" ? Visibility.Visible : Visibility.Collapsed;
            // Only Built-in carries a mode note (Android); the other
            // modes explain themselves in their own panels.
            ResModeNoteText.Visibility = mode == "builtin" ? Visibility.Visible : Visibility.Collapsed;
            if (mode == "builtin") ResModeNoteText.Text = Strings.Get("res_mode_builtin");
            if (mode == "network")
            {
                List<string> dns = ResolverLists.ModeList(_state.Settings);
                NetworkDnsText.Text = dns.Count > 0
                    ? Strings.F("net_mode_dns", "n", Strings.FaNum(dns.Count.ToString(CultureInfo.InvariantCulture))) + " " + string.Join(", ", dns.ToArray())
                    : string.Empty;
                NetworkDnsText.Visibility = dns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                NetworkNoneBox.Visibility = dns.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            if (mode == "import") UpdateImportPanel();
            string listName = mode == "builtin" ? Strings.Get("res_builtin") : mode == "custom" ? Strings.Get("res_custom")
                : mode == "network" ? Strings.Get("res_network") : Strings.Get("res_import");
            SavedTitleText.Text = Strings.Get("saved_box_title");
            SavedTitleText.ToolTip = listName;
        }

        // Import panel (Android ResolverImportBlock): with no list, the
        // two notes and the Choose button; with a list, the file card
        // (name, entries · addresses, date) and Replace / View / Clear.
        private void UpdateImportPanel()
        {
            List<string> imported = ResolverLists.Parse(_state.Settings.ImportedResolvers);
            bool hasList = imported.Count > 0;
            ImportNotesPanel.Visibility = hasList ? Visibility.Collapsed : Visibility.Visible;
            ImportFileCard.Visibility = hasList ? Visibility.Visible : Visibility.Collapsed;
            ImportViewButton.Visibility = hasList ? Visibility.Visible : Visibility.Collapsed;
            ImportClearButton.Visibility = hasList ? Visibility.Visible : Visibility.Collapsed;
            ImportButton.Content = Strings.Get(hasList ? "import_replace_file" : "f_import_btn");
            if (!hasList)
            {
                ImportListBox.Visibility = Visibility.Collapsed;
                return;
            }
            CultureInfo inv = CultureInfo.InvariantCulture;
            ImportFileNameText.Text = string.IsNullOrEmpty(_state.Settings.ImportFileName)
                ? "resolvers.txt" : _state.Settings.ImportFileName;
            string meta = Strings.F("import_file_meta",
                "n", Strings.FaNum(imported.Count.ToString(inv)),
                "a", Strings.FaNum(ResolverText.AddressCount(imported).ToString(inv)));
            if (_state.Settings.ImportedAtTicks > 0)
            {
                string date = new DateTime(_state.Settings.ImportedAtTicks, DateTimeKind.Utc)
                    .ToLocalTime().ToString("yyyy-MM-dd", inv);
                meta += " · " + Strings.FaNum(date);
            }
            ImportFileMetaText.Text = meta;
        }

        // Saved box header and footer: "Copy all N" copies the
        // whole stored pool (best 96); the box lists the best 24
        // and the footer counts the rest.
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
                Toast.ShowError(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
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

        // The credential fields show only while the auth switch is on
        // (Android); the stored username/password are kept (DPAPI) for
        // re-enabling, only the requirement is lifted. The note and
        // the LAN warning follow the toggle.
        private void UpdateAuthFields()
        {
            if (_state == null || _state.Settings == null) return;
            bool on = _state.Settings.ProxyAuthEnabled;
            if (!on) HidePasswordReveal();
            if (CredsPanel != null) CredsPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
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
                LanNoteText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            }
            else
            {
                note = lan ? Strings.Get("f_lan_note_on") : Strings.Get("f_lan_note_off");
                LanNoteText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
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
        // other device asks for as host), and tidy SOCKS5 | HTTP
        // endpoint chips with the configured ports underneath. The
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

                // Android ShareProxyDialog for this address:
                // Telegram / SOCKS5 QR tabs and manual values.
                Button qr = new Button
                {
                    Content = Strings.Get("share_qr_button"),
                    Style = (Style)FindResource("CompactAccentOutlineButton"),
                    Padding = new Thickness(11, 5, 11, 5),
                    MinHeight = 32,
                    FontSize = TypeScale.Small,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = ip,
                };
                A11y.Label(qr, Strings.Get("share_qr_title"));
                qr.Click += LanAddressQr_Click;
                Grid.SetColumn(qr, 3);
                row.Children.Add(qr);

                LanAddressRows.Children.Add(row);

                // Two tidy endpoint chips under the adapter row
                // (SOCKS5 | HTTP, like the Home mini-cards), not
                // one long muted line running under Wi-Fi.
                Grid endpoints = new Grid { Margin = new Thickness(0, 6, 0, 8) };
                endpoints.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = GridLength.Auto });
                endpoints.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = GridLength.Auto });
                Border socksChip = LanEndpointChip("SOCKS5",
                    ip + ":" + socksPort.ToString(CultureInfo.InvariantCulture));
                Grid.SetColumn(socksChip, 0);
                endpoints.Children.Add(socksChip);
                Border httpChip = LanEndpointChip("HTTP",
                    ip + ":" + httpPort.ToString(CultureInfo.InvariantCulture));
                httpChip.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(httpChip, 1);
                endpoints.Children.Add(httpChip);
                LanAddressRows.Children.Add(endpoints);
            }
        }

        // One LAN endpoint chip: accent protocol capsule + the
        // ip:port in bold monospace, content-sized, LTR inside
        // (the pair mirrors as a whole in FA RTL, SOCKS5 first
        // at the start edge, like Home).
        private Border LanEndpointChip(string protocol, string endpoint)
        {
            Border chip = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 10, 6),
                VerticalAlignment = VerticalAlignment.Center,
            };
            chip.SetResourceReference(Border.BackgroundProperty, "SurfaceLowBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "OutlineBrush");

            StackPanel content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                FlowDirection = FlowDirection.LeftToRight,
            };
            Border capsule = new Border
            {
                Style = (Style)FindResource("Capsule"),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            capsule.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            TextBlock capsuleText = new TextBlock
            {
                Text = protocol,
                Style = (Style)FindResource("CapsuleText"),
                FlowDirection = FlowDirection.LeftToRight,
            };
            capsuleText.SetResourceReference(
                TextBlock.ForegroundProperty, "OnAccentBrush");
            capsule.Child = capsuleText;
            content.Children.Add(capsule);

            TextBlock endpointText = new TextBlock
            {
                Text = endpoint,
                FontSize = TypeScale.Body,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                FlowDirection = FlowDirection.LeftToRight,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            endpointText.SetResourceReference(
                TextBlock.ForegroundProperty, "TextBrush");
            content.Children.Add(endpointText);
            chip.Child = content;
            return chip;
        }

        private void LanAddressQr_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button == null || button.Tag == null || _state == null) return;
            var settings = _state.Settings;
            // Connected but LAN not live yet (toggled on
            // mid-session): the QR would not work until the next
            // connect, so say that instead of showing it.
            var status = _connection != null ? _connection.LastStatus : null;
            bool liveLan = _connection != null && _connection.IsConnected &&
                status != null && status.Connected && status.Lan &&
                (status.SocksOn || status.HttpOn);
            if (_connection != null && _connection.IsConnected && !liveLan)
            {
                Toast.ShowErrorKey("f_lan_reconnect");
                return;
            }
            if (_connection == null || !_connection.IsConnected)
                Toast.ShowErrorKey("share_qr_disconnected");
            UnbarWindows.Dialogs.ShareProxyDialog dialog;
            UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                () => new UnbarWindows.Dialogs.ShareProxyDialog(
                    button.Tag.ToString(), settings.SocksPort,
                    settings.ProxyAuthEnabled, settings.ProxyUser,
                    settings.ProxyPassword)
                {
                    Owner = Window.GetWindow(this)
                }, out dialog);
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
        }

        private void MtuChip_Click(object sender, RoutedEventArgs e)
        {
            Button chip = sender as Button;
            if (chip == null || chip.Tag == null) return;
            _state.Settings.Mtu = chip.Tag.ToString();
            _state.SaveSettings();
            PaintChipGroup(_state.Settings.Mtu, MtuAutoChip, Mtu1280Chip, Mtu1400Chip, Mtu1500Chip);
            UpdateAutoValues();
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

        // Android Custom row: the expanded count ("%d resolvers", a /24
        // counts 256, capped at the core's 5000), View list + Clear,
        // and the ignored / range-too-large warnings.
        private void UpdateCustomCheck()
        {
            if (CustomCheckText == null) return;
            List<string> valid;
            List<string> dropped;
            ResolverText.ParseDetailed(CustomBox.Text ?? string.Empty, out valid, out dropped);
            CultureInfo inv = CultureInfo.InvariantCulture;
            CustomCheckText.Text = Strings.F("custom_resolvers_count", "n",
                Strings.FaNum(ResolverText.ExpandedCount(valid).ToString(inv)));
            bool hasText = !string.IsNullOrWhiteSpace(CustomBox.Text) ||
                !string.IsNullOrWhiteSpace(_state != null && _state.Settings != null ? _state.Settings.CustomResolvers : null);
            CustomViewButton.Visibility = valid.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CustomClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            if (valid.Count == 0 && CustomListBox.Visibility == Visibility.Visible)
            {
                CustomListBox.Visibility = Visibility.Collapsed;
                CustomViewButton.Content = Strings.Get("import_view_list");
            }
            var warnings = new List<string>();
            if (dropped.Count > 0)
                warnings.Add(Strings.F("custom_ignored", "v", string.Join(", ", dropped.ToArray())));
            List<string> oversize = ResolverText.OversizeRanges(valid);
            if (oversize.Count > 0)
                warnings.Add(Strings.F("custom_range_large", "v", string.Join(", ", oversize.ToArray())));
            CustomWarnBox.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CustomWarnText.Text = string.Join(Environment.NewLine, warnings.ToArray());
        }

        private void CustomViewButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            bool show = CustomListBox.Visibility != Visibility.Visible;
            if (show)
            {
                List<string> valid;
                int invalid;
                ResolverText.Parse(CustomBox.Text ?? string.Empty, out valid, out invalid);
                CustomListBox.Text = ResolverListText(valid);
            }
            CustomListBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            CustomViewButton.Content = Strings.Get(show ? "import_hide_list" : "import_view_list");
        }

        // The list as it will be scanned, one per line, first 200 only
        // with a "… N more" tail (Android View list).
        private static string ResolverListText(List<string> entries)
        {
            var lines = new List<string>();
            int shown = Math.Min(200, entries.Count);
            for (int i = 0; i < shown; i++) lines.Add(entries[i]);
            if (entries.Count > shown)
                lines.Add(Strings.F("import_list_more", "n",
                    Strings.FaNum((entries.Count - shown).ToString(CultureInfo.InvariantCulture))));
            return string.Join(Environment.NewLine, lines.ToArray());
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
                Toast.ShowError(Strings.F("resolver_invalid_n", "n",
                    Strings.FaNum(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            if (CustomBox.Text != normalized) CustomBox.Text = normalized;
            UpdateCustomCheck();
        }

        private void ImportButton_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dialog;
            bool? picked = UnbarWindows.Dialogs.DialogWindow.ShowFileSafe(
                () => new OpenFileDialog
                {
                    Title = "Choose a resolvers file",
                    Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                    CheckFileExists = true
                }, out dialog);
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
            ImportStatusText.Text = invalid > 0
                ? Strings.F("import_invalid", "n", Strings.FaNum(invalid.ToString(System.Globalization.CultureInfo.InvariantCulture))).Trim()
                : string.Empty;
        }

        // ---- Custom / Import: Clear and View list ----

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
                ImportListBox.Text = ResolverListText(list);
            }
            ImportListBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            ImportViewButton.Content = Strings.Get(show ? "import_hide_list" : "import_view_list");
        }

        // ---- Protection / Routing ----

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
            // Android applies the geo bypass live, without a reconnect
            // (VPN and Proxy alike, /v1/live-settings).
            if (_connection != null && _connection.IsConnected &&
                previous != _state.Settings.BypassEnabled)
                _ = _connection.ApplyLiveSettingsAsync(_state.Settings);
        }

        // Geo row lines (Android GeoFilesRow + the counts that used to
        // live on the Geo details subpage): version and last-updated
        // lines and "%d ranges · %d domains" once the lists are
        // downloaded, else Android's not-downloaded text. The saved
        // version/date show at once; RefreshGeoInfoAsync fills the
        // counts (and fresher version/date) from the core.
        private int _geoRanges = -1;
        private int _geoDomains = -1;

        private void UpdateGeoLines()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            bool downloaded = !string.IsNullOrWhiteSpace(s.GeoVersion);
            GeoVersionLineText.Visibility = downloaded ? Visibility.Visible : Visibility.Collapsed;
            GeoUpdatedLineText.Visibility = downloaded && !string.IsNullOrWhiteSpace(s.GeoUpdated)
                ? Visibility.Visible : Visibility.Collapsed;
            GeoCountsText.Visibility = downloaded && _geoRanges >= 0 ? Visibility.Visible : Visibility.Collapsed;
            GeoNoneText.Visibility = downloaded ? Visibility.Collapsed : Visibility.Visible;
            if (downloaded)
            {
                GeoVersionLineText.Text = Strings.F("geo_version_line", "v", s.GeoVersion);
                GeoUpdatedLineText.Text = Strings.F("geo_updated_line", "v", Strings.FaNum(s.GeoUpdated ?? string.Empty));
                if (_geoRanges >= 0)
                    GeoCountsText.Text = Strings.F("geo_counts",
                        "ranges", Strings.FaNum(_geoRanges.ToString(CultureInfo.InvariantCulture)),
                        "domains", Strings.FaNum(_geoDomains.ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                GeoNoneText.Text = Strings.Get("geo_none");
            }
        }

        // GET /v1/geo, fire-and-forget from Refresh: the live version /
        // update date / counts, saved back so the row shows them next
        // time too. Never throws; a stopped core keeps the saved lines.
        private async Task RefreshGeoInfoAsync()
        {
            if (_geoInfoFetching || _state == null || _state.Connection == null) return;
            if (!_state.Connection.IsCoreRunning) return;
            _geoInfoFetching = true;
            try
            {
                ControlApiClient.GeoFilesInfo info = await _state.Connection.GetGeoAsync().ConfigureAwait(false);
                if (info == null) return;
                Dispatcher.Invoke(() =>
                {
                    _geoRanges = info.Ranges;
                    _geoDomains = info.Domains;
                    bool changed = false;
                    if (!string.IsNullOrWhiteSpace(info.Version) && _state.Settings.GeoVersion != info.Version)
                    {
                        _state.Settings.GeoVersion = info.Version;
                        changed = true;
                    }
                    if (info.UpdatedAt > 0)
                    {
                        string updated = DateTimeOffset.FromUnixTimeMilliseconds(info.UpdatedAt)
                            .LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                        if (_state.Settings.GeoUpdated != updated)
                        {
                            _state.Settings.GeoUpdated = updated;
                            changed = true;
                        }
                    }
                    if (changed) _state.SaveSettings();
                    UpdateGeoLines();
                });
            }
            catch (Exception)
            {
                // Old core (no /v1/geo) or a transient failure: the
                // saved version/date stay, and the Update button says
                // so when pressed. Never an error here.
            }
            finally
            {
                _geoInfoFetching = false;
            }
        }

        private void UpdateBypassPlaceholder()
        {
            if (BypassPlaceholderText == null || BypassBox == null) return;
            BypassPlaceholderText.Visibility = string.IsNullOrEmpty(BypassBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;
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
            UpdateBypassPlaceholder();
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

        // ---- Colours ----

        private void UpdateColorsPanel()
        {
            if (_state == null || _state.Settings == null) return;
            bool custom = string.Equals(_state.Settings.ColorMode, "custom", StringComparison.OrdinalIgnoreCase);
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
            if (!_state.SaveSettings())
                Toast.ShowError(Strings.F("save_fail", "e", _state.LastSaveError ?? string.Empty));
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
            // Opening the picker crashed the whole app on a real
            // machine (user QA 2026-12-26); ShowSafe guards every
            // dialog the same way.
            UnbarWindows.Dialogs.ColorPickerDialog dialog;
            if (UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                    () => new UnbarWindows.Dialogs.ColorPickerDialog(
                        Strings.Get(main ? "colors_main" : "colors_accent"),
                        main ? ColorPalette.PickedMain : ColorPalette.PickedAccent)
                    {
                        Owner = Window.GetWindow(this)
                    }, out dialog) != true) return;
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

        // ---- Backup (Android BackupManager format) ----

        private void BackupCreateButton_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog dialog;
            if (UnbarWindows.Dialogs.DialogWindow.ShowFileSafe(
                    () => new SaveFileDialog
                    {
                        Title = Strings.Get("backup_create"),
                        FileName = BackupManager.DefaultFileName(),
                        DefaultExt = ".json",
                        Filter = "Unbar backup (*.json)|*.json|All files (*.*)|*.*",
                        AddExtension = true,
                        OverwritePrompt = true
                    }, out dialog) != true) return;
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
            OpenFileDialog dialog;
            if (UnbarWindows.Dialogs.DialogWindow.ShowFileSafe(
                    () => new OpenFileDialog
                    {
                        Title = Strings.Get("backup_restore"),
                        Filter = "Unbar backup (*.json)|*.json|All files (*.*)|*.*",
                        CheckFileExists = true
                    }, out dialog) != true) return;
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
            body.AppendLine(Strings.Get("backup_count_bypass") + ": " + Strings.FaNum(preview.BypassDomains.ToString(inv)));
            body.AppendLine();
            body.AppendLine(Strings.Get("backup_restore_body"));
            if (_connection != null && _connection.IsConnected) body.AppendLine(Strings.Get("backup_restore_reconnect_note"));
            UnbarWindows.Dialogs.ConfirmDialog confirm;
            if (UnbarWindows.Dialogs.DialogWindow.ShowSafe(
                    () => new UnbarWindows.Dialogs.ConfirmDialog(
                        Strings.Get("backup_restore_t"), body.ToString(),
                        Strings.Get("backup_restore"))
                    {
                        Owner = Window.GetWindow(this)
                    }, out confirm) != true) return;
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

        // ---- System & diagnostics rows ----

        private void LogsRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("logs");
        }

        private void HistoryRowButton_Click(object sender, RoutedEventArgs e)
        {
            ShowSubPage("history");
        }

        // ---- Path diagnostics (Android PathDiagnosticsPanel) ----
        // Live per-resolver-path state from the core's /v1/stats
        // pathStats, collapsed by default; while expanded it re-reads
        // on status ticks (throttled to 3 s, like Android's poll) and
        // Copy puts the Android-format report on the clipboard.

        private void PathDiagHeaderButton_Click(object sender, RoutedEventArgs e)
        {
            _pathDiagExpanded = !_pathDiagExpanded;
            PathDiagPanel.Visibility = _pathDiagExpanded ? Visibility.Visible : Visibility.Collapsed;
            PathDiagChevron.Text = _pathDiagExpanded ? "⌃" : "⌄";
            A11y.Expanded(PathDiagHeaderButton, _pathDiagExpanded);
            if (_pathDiagExpanded) _ = RefreshPathDiagAsync(true);
        }

        private async Task RefreshPathDiagAsync(bool force)
        {
            if (!_pathDiagExpanded || _pathDiagFetching || _connection == null) return;
            if (!force && DateTime.UtcNow - _pathDiagLastFetch < TimeSpan.FromSeconds(3)) return;
            _pathDiagFetching = true;
            _pathDiagLastFetch = DateTime.UtcNow;
            try
            {
                List<ControlApiClient.StatsPath> paths = await _connection.GetStatsPathsAsync().ConfigureAwait(false);
                Dispatcher.Invoke(() =>
                {
                    _pathDiagPaths = paths;
                    RenderPathDiag();
                });
            }
            catch (Exception)
            {
                // Core stopped or unreachable: the empty state says so.
                Dispatcher.Invoke(() =>
                {
                    _pathDiagPaths = null;
                    RenderPathDiag();
                });
            }
            finally
            {
                _pathDiagFetching = false;
            }
        }

        private static string PathStateKey(ControlApiClient.StatsPath p)
        {
            if (p.Suspended) return "path_state_suspended";
            if (!p.Verified) return "path_state_unverified";
            return p.Healthy ? "path_state_healthy" : "path_state_degraded";
        }

        private void RenderPathDiag()
        {
            if (PathDiagRows == null) return;
            List<ControlApiClient.StatsPath> paths = _pathDiagPaths;
            PathDiagRows.Children.Clear();
            if (paths == null || paths.Count == 0)
            {
                PathDiagSummaryText.Text = Strings.Get("path_diag_empty");
                return;
            }
            CultureInfo inv = CultureInfo.InvariantCulture;
            int healthy = 0;
            foreach (ControlApiClient.StatsPath p in paths) if (p.Healthy) healthy++;
            PathDiagSummaryText.Text = Strings.F("path_diag_summary",
                "n", Strings.FaNum(paths.Count.ToString(inv)),
                "h", Strings.FaNum(healthy.ToString(inv)));
            foreach (ControlApiClient.StatsPath p in paths)
                PathDiagRows.Children.Add(BuildPathDiagRow(p));
        }

        private UIElement BuildPathDiagRow(ControlApiClient.StatsPath p)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            var border = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
            var stack = new StackPanel();

            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var addr = new TextBlock
            {
                Text = string.IsNullOrEmpty(p.Resolver) ? "—" : p.Resolver,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                FontSize = TypeScale.Body,
                FontWeight = FontWeights.SemiBold,
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            addr.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            Grid.SetColumn(addr, 0);
            head.Children.Add(addr);
            var state = new TextBlock
            {
                Text = Strings.Get(PathStateKey(p)),
                FontSize = TypeScale.Caption,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            // Android colours: healthy blue (Primary), suspended /
            // unverified orange, degraded grey.
            state.SetResourceReference(TextBlock.ForegroundProperty,
                p.Suspended || !p.Verified ? "AccentBrush"
                : p.Healthy ? "PrimaryBrush" : "MutedBrush");
            Grid.SetColumn(state, 1);
            head.Children.Add(state);
            stack.Children.Add(head);

            long rttMs = p.RttNs / 1000000;
            stack.Children.Add(PathMetricLine(
                Strings.Get("path_diag_transport"), string.IsNullOrEmpty(p.Transport) ? "—" : p.Transport,
                Strings.Get("path_diag_rtt"), Strings.FaNum(rttMs.ToString(inv)) + " ms",
                Strings.Get("path_diag_loss"), Strings.FaNum(Math.Round(p.Loss * 100).ToString(inv)) + "%"));
            stack.Children.Add(PathMetricLine(
                Strings.Get("path_diag_window"), Strings.FaNum(p.Window.ToString("0.0", inv)),
                Strings.Get("path_diag_answer_limit"), Strings.FaNum(p.AnswerLimit.ToString(inv)),
                Strings.Get("path_diag_name_len"), Strings.FaNum(p.NameLen.ToString(inv))));
            border.Child = stack;
            return border;
        }

        private static UIElement PathMetricLine(string l1, string v1, string l2, string v2, string l3, string v3)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            string[] labels = { l1, l2, l3 };
            string[] values = { v1, v2, v3 };
            for (int i = 0; i < 3; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var label = new TextBlock
                {
                    Text = labels[i],
                    FontSize = TypeScale.Caption,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                var value = new TextBlock
                {
                    Text = values[i],
                    FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                    FontSize = TypeScale.Small,
                    FlowDirection = FlowDirection.LeftToRight,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                value.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                cell.Children.Add(label);
                cell.Children.Add(value);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }
            return grid;
        }

        private void PathDiagCopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ClipboardSafe.TryCopy(LogScrub.ScrubForExport(PathDiagnosticsReport(_pathDiagPaths)), false)) return;
            Toast.Show(Strings.Get("path_diag_copied"));
        }

        // The Android report format, for bug reports.
        private static string PathDiagnosticsReport(List<ControlApiClient.StatsPath> paths)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            if (paths == null || paths.Count == 0)
                return "Unbar " + UpdateChecker.CurrentVersion + " path diagnostics: no paths";
            int healthy = 0;
            foreach (ControlApiClient.StatsPath p in paths) if (p.Healthy) healthy++;
            var lines = new List<string>
            {
                "Unbar " + UpdateChecker.CurrentVersion + " path diagnostics: " +
                    paths.Count.ToString(inv) + " paths, " + healthy.ToString(inv) + " healthy"
            };
            foreach (ControlApiClient.StatsPath p in paths)
            {
                string state = p.Suspended ? "suspended" : !p.Verified ? "unverified"
                    : p.Healthy ? "healthy" : "degraded";
                lines.Add((p.Resolver ?? string.Empty) + " state=" + state +
                    " transport=" + (p.Transport ?? string.Empty) +
                    " rtt=" + (p.RttNs / 1000000).ToString(inv) + "ms" +
                    " loss=" + p.Loss.ToString("0.00", inv) +
                    " window=" + p.Window.ToString("0.0", inv) +
                    " answer_limit=" + p.AnswerLimit.ToString(inv) +
                    " name_len=" + p.NameLen.ToString(inv) +
                    " inflight=" + p.Inflight.ToString(inv));
            }
            return string.Join(Environment.NewLine, lines.ToArray());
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
    // lines. Each token is an IP, optionally with:port (default 53),
    // or a CIDR range (Android parity: the core expands ranges at
    // scan/connect, skipping ranges wider than /20 — 4096 addresses —
    // and capping the expanded list at 5000). IPv6 must be bracketed
    // when a port is given ([2001:db8::1]:53); an IPv6 range is
    // written bare (2001:db8::/120). Invalid tokens are reported,
    // never silently kept.
    internal static class ResolverText
    {
        public static void Parse(string text, out List<string> valid, out int invalid)
        {
            List<string> dropped;
            ParseDetailed(text, out valid, out dropped);
            invalid = dropped.Count;
        }

        public static void ParseDetailed(string text, out List<string> valid, out List<string> dropped)
        {
            valid = new List<string>();
            dropped = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return;
            string[] parts = text.Split(new[] { ',', ';', '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in parts)
            {
                string token = raw.Trim();
                string addr = NormalizeToken(token);
                if (addr == null)
                {
                    if (seenDropped.Add(token)) dropped.Add(token);
                    continue;
                }
                if (seen.Add(addr)) valid.Add(addr);
            }
        }

        // How many addresses the entries expand to (a /24 counts 256),
        // ranges wider than /20 counting 0 (the core skips them),
        // capped at the core's 5000 — Android expandedResolverCount.
        public static int ExpandedCount(List<string> entries)
        {
            long total = AddressCount(entries);
            return total >= 5000 ? 5000 : (int)total;
        }

        // The uncapped expanded address count (import file card),
        // oversize ranges counting 0 — Android resolverAddressCount.
        public static long AddressCount(List<string> entries)
        {
            long total = 0;
            if (entries == null) return 0;
            foreach (string entry in entries)
            {
                int slash = entry.IndexOf('/');
                if (slash < 0) { total += 1; continue; }
                int prefix;
                if (!int.TryParse(entry.Substring(slash + 1), out prefix)) continue;
                int bits = entry.Substring(0, slash).IndexOf(':') >= 0 ? 128 : 32;
                int hostBits = bits - prefix;
                if (hostBits >= 0 && hostBits <= 12) total += 1L << hostBits;
            }
            return total;
        }

        // Ranges too large to scan (>4096 addresses): kept in the list
        // but skipped by the core, so the UI warns (Android).
        public static List<string> OversizeRanges(List<string> entries)
        {
            var result = new List<string>();
            if (entries == null) return result;
            foreach (string entry in entries)
            {
                int slash = entry.IndexOf('/');
                if (slash < 0) continue;
                int prefix;
                if (!int.TryParse(entry.Substring(slash + 1), out prefix)) continue;
                int bits = entry.Substring(0, slash).IndexOf(':') >= 0 ? 128 : 32;
                if (bits - prefix > 12) result.Add(entry);
            }
            return result;
        }

        // Returns "ip:port" (IPv6 bracketed), "network/prefix" for a
        // CIDR range, or null when invalid.
        public static string NormalizeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            token = token.Trim();
            int slash = token.IndexOf('/');
            if (slash >= 0) return NormalizeRange(token, slash);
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

        // "5.200.14.7/24" -> "5.200.14.0/24" (host bits cleared, the
        // range the user meant — Android cleanResolverToken). No port
        // on a range.
        private static string NormalizeRange(string token, int slash)
        {
            if (token.IndexOf('/', slash + 1) >= 0) return null;
            string host = token.Substring(0, slash).Trim().Trim('[', ']');
            string prefixText = token.Substring(slash + 1).Trim();
            int prefix;
            if (prefixText.Length == 0 || prefixText.Length > 3 ||
                !int.TryParse(prefixText, out prefix)) return null;
            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(host, out ip)) return null;
            byte[] bytes = ip.GetAddressBytes();
            int bits = bytes.Length * 8;
            if (prefix < 0 || prefix > bits) return null;
            for (int i = 0; i < bytes.Length; i++)
            {
                int keep = prefix - i * 8;
                if (keep <= 0) bytes[i] = 0;
                else if (keep < 8) bytes[i] = (byte)(bytes[i] & (0xFF << (8 - keep)));
            }
            return new System.Net.IPAddress(bytes).ToString() + "/" + prefix;
        }
    }
}
