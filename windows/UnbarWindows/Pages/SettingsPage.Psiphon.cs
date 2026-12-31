using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // Settings page, Psiphon card (partial; see
    // SettingsPage.xaml.cs). Plain card after Resolvers, switch
    // default off; on shows the honest status line and the
    // collapsible exit-country list (opens at once, no expand
    // animation; turning Psiphon off collapses it). Show on Home
    // hides the Home row without touching Psiphon itself.
    public partial class SettingsPage
    {
        private bool _psiphonExpanded;
        private DateTime? _psiphonPendingSinceUtc;
        private string _psiphonRegionsSig = "";
        private string _announcedPsiphonStatus;
        private string _announcedScanStatus;

        private void PsiphonSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            bool on = PsiphonSwitch.IsChecked == true;
            if (!on) _psiphonExpanded = false;
            _state.SetPsiphon(on, null, null);
        }

        private void PsiphonShowOnHomeSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingToggles) return;
            _state.SetPsiphon(null, null,
                PsiphonShowOnHomeSwitch.IsChecked == true);
        }

        private void PsiphonCountryHeader_Click(object sender, RoutedEventArgs e)
        {
            _psiphonExpanded = !_psiphonExpanded;
            RefreshPsiphon();
            if (_psiphonExpanded)
                Dispatcher.BeginInvoke(DispatcherPriority.Input,
                    new Action(() =>
                        PsiphonUi.FocusSelectedOrFirst(PsiphonRegionListPanel)));
            else PsiphonCountryHeader.Focus();
        }

        private void PsiphonRegionListPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || !_psiphonExpanded) return;
            _psiphonExpanded = false;
            RefreshPsiphon();
            PsiphonCountryHeader.Focus();
            e.Handled = true;
        }

        private void RefreshPsiphon()
        {
            if (_state == null || _state.Settings == null ||
                PsiphonSwitch == null) return;
            AppSettings s = _state.Settings;
            PsiphonTitleText.Text = Strings.Get("psiphon_title");
            PsiphonSubText.Text = Strings.Get("psiphon_subtitle");
            PsiphonExitCountryText.Text = Strings.Get("psiphon_exit_country");
            PsiphonShowOnHomeText.Text = Strings.Get("psiphon_show_on_home");
            A11y.Label(PsiphonSwitch, Strings.Get("psiphon_title"));
            A11y.Help(PsiphonSwitch, Strings.Get("psiphon_subtitle"));
            A11y.Heading(PsiphonTitleText);
            A11y.Label(PsiphonShowOnHomeSwitch,
                Strings.Get("psiphon_show_on_home"));
            A11y.Label(PsiphonCountryHeader,
                Strings.Get("psiphon_exit_country") + ": " +
                PsiphonUi.RegionLabel(s.PsiphonRegionEffective));
            A11y.Expanded(PsiphonCountryHeader,
                s.PsiphonEnabled && _psiphonExpanded);

            _syncingToggles = true;
            try
            {
                PsiphonSwitch.IsChecked = s.PsiphonEnabled;
                PsiphonShowOnHomeSwitch.IsChecked =
                    s.PsiphonShowOnHomeEffective;
            }
            finally { _syncingToggles = false; }

            if (!s.PsiphonEnabled) _psiphonExpanded = false;
            PsiphonCountryPanel.Visibility = s.PsiphonEnabled
                ? Visibility.Visible : Visibility.Collapsed;
            PsiphonRegionListPanel.Visibility =
                s.PsiphonEnabled && _psiphonExpanded
                    ? Visibility.Visible : Visibility.Collapsed;
            PsiphonUi.PaintSelector(PsiphonCountryChip,
                PsiphonCountryChipText, PsiphonCountryChevron, null,
                PsiphonUi.RegionLabel(s.PsiphonRegionEffective),
                s.PsiphonEnabled, _psiphonExpanded, false);
            if (s.PsiphonEnabled && _psiphonExpanded)
            {
                PsiphonUi.BuildRegionList(PsiphonRegionListPanel, s,
                    region =>
                    {
                        _state.SetPsiphon(null, region, null);
                        Dispatcher.BeginInvoke(DispatcherPriority.Input,
                            new Action(() => PsiphonCountryHeader.Focus()));
                    });
                _psiphonRegionsSig = PsiphonRegionsSig(s);
            }
            UpdatePsiphonStatus();
        }

        private static string PsiphonRegionsSig(AppSettings s)
        {
            return s.PsiphonRegionEffective + "|" +
                string.Join(",", PsiphonUi.Regions(s));
        }

        // Shown whenever Psiphon is on, also while the tunnel
        // itself is disconnected or connecting: the switch must
        // never look like it does nothing.
        private void UpdatePsiphonStatus()
        {
            if (_state == null || _state.Settings == null ||
                PsiphonStatusText == null) return;
            AppSettings s = _state.Settings;
            if (!s.PsiphonEnabled)
            {
                PsiphonStatusText.Visibility = Visibility.Collapsed;
                _psiphonPendingSinceUtc = null;
                _announcedPsiphonStatus = null;
                return;
            }
            // Regions arriving while the list is open refresh it
            // in place (known regions persist without a settings
            // change event, so the tick is the signal).
            if (_psiphonExpanded &&
                PsiphonRegionsSig(s) != _psiphonRegionsSig)
                RefreshPsiphon();
            ControlApiClient.StatusInfo status =
                _connection != null ? _connection.LastStatus : null;
            bool tunnelConnected = status != null && status.Connected &&
                _connection != null && _connection.IsConnected;
            bool connected = tunnelConnected && status.PsiphonConnected;
            if (connected || !tunnelConnected)
                _psiphonPendingSinceUtc = null;
            else if (_psiphonPendingSinceUtc == null)
                _psiphonPendingSinceUtc = DateTime.UtcNow;
            long pendingMs = _psiphonPendingSinceUtc == null ? 0
                : (long)(DateTime.UtcNow - _psiphonPendingSinceUtc.Value)
                    .TotalMilliseconds;
            PsiphonUi.StatusKind kind = PsiphonUi.Kind(tunnelConnected,
                connected,
                status != null && status.PsiphonRunning,
                status != null ? status.PsiphonLastErr : null,
                pendingMs,
                status != null ? status.PsiphonAttempts : 0);
            string regionLabel =
                PsiphonUi.RegionLabel(s.PsiphonRegionEffective);
            string text;
            switch (kind)
            {
                case PsiphonUi.StatusKind.Connected:
                    // The exit country only when it matches the
                    // chosen region (or Auto): a leftover country
                    // from the previous selection must not read as
                    // the current exit.
                    string exit = status.PsiphonExitCountry ?? string.Empty;
                    string shown = exit.Length > 0 &&
                        (s.PsiphonRegionEffective.Length == 0 ||
                         string.Equals(exit, s.PsiphonRegionEffective,
                             StringComparison.OrdinalIgnoreCase))
                        ? CountryNames.FullName(exit) : regionLabel;
                    text = Strings.F("psiphon_status_connected", "c", shown);
                    break;
                case PsiphonUi.StatusKind.Connecting:
                    text = Strings.F("psiphon_status_connecting", "c", regionLabel);
                    break;
                case PsiphonUi.StatusKind.Retrying:
                    text = Strings.Get("psiphon_status_retrying");
                    break;
                case PsiphonUi.StatusKind.Unavailable:
                    text = Strings.F("psiphon_status_unavailable", "c", regionLabel);
                    break;
                case PsiphonUi.StatusKind.Failed:
                    text = Strings.Get("psiphon_status_failed");
                    break;
                default:
                    text = Strings.Get("psiphon_status_stopped");
                    break;
            }
            PsiphonStatusText.Text = text;
            PsiphonStatusText.Visibility = Visibility.Visible;
            if (_announcedPsiphonStatus != null &&
                _announcedPsiphonStatus != text)
                A11y.Announce(PsiphonStatusText);
            _announcedPsiphonStatus = text;
            // Keep the selector chip in step with a region the
            // dead-region fallback returned to Auto.
            PsiphonUi.PaintSelector(PsiphonCountryChip,
                PsiphonCountryChipText, PsiphonCountryChevron, null,
                regionLabel, s.PsiphonEnabled, _psiphonExpanded, false);
        }
    }
}
