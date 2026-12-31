using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // Home page, Psiphon row (partial; see HomePage.xaml.cs).
    // Model 2 compact: divider, 44px row, no background;
    // «سایفون»/Psiphon + main switch on one side, the neutral
    // country selector opposite. Hidden when Show on Home is off.
    public partial class HomePage
    {
        private bool _syncingPsiphonSwitch;
        private bool _psiphonMenuOpen;

        private void PsiphonHomeSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingPsiphonSwitch) return;
            _state.SetPsiphon(PsiphonHomeSwitch.IsChecked == true, null, null);
        }

        private void PsiphonHomeCountryButton_Click(object sender, RoutedEventArgs e)
        {
            if (_state == null || _state.Settings == null ||
                !_state.Settings.PsiphonEnabled) return;
            if (PsiphonHomePopup.IsOpen)
            {
                PsiphonHomePopup.IsOpen = false;
                _psiphonMenuOpen = false;
                RefreshPsiphonHome();
                PsiphonHomeCountryButton.Focus();
                return;
            }
            PsiphonUi.BuildRegionList(PsiphonHomeRegionListPanel,
                _state.Settings, region =>
                {
                    PsiphonHomePopup.IsOpen = false;
                    _psiphonMenuOpen = false;
                    _state.SetPsiphon(null, region, null);
                    Dispatcher.BeginInvoke(DispatcherPriority.Input,
                        new Action(() => PsiphonHomeCountryButton.Focus()));
                });
            _psiphonMenuOpen = true;
            PsiphonHomePopup.IsOpen = true;
            RefreshPsiphonHome();
            Dispatcher.BeginInvoke(DispatcherPriority.Input,
                new Action(() =>
                    PsiphonUi.FocusSelectedOrFirst(PsiphonHomeRegionListPanel)));
        }

        // Click-away close: drop the open flag and repaint the
        // chevron pointing down again.
        private void PsiphonHomePopup_Closed(object sender, EventArgs e)
        {
            _psiphonMenuOpen = false;
            RefreshPsiphonHome();
        }

        private void PsiphonHomePopup_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            PsiphonHomePopup.IsOpen = false;
            _psiphonMenuOpen = false;
            RefreshPsiphonHome();
            PsiphonHomeCountryButton.Focus();
            e.Handled = true;
        }

        private void RefreshPsiphonHome()
        {
            if (_state == null || _state.Settings == null ||
                PsiphonHomePanel == null) return;
            AppSettings s = _state.Settings;
            PsiphonHomePanel.Visibility = s.PsiphonShowOnHomeEffective
                ? Visibility.Visible : Visibility.Collapsed;
            PsiphonHomeTitle.Text = Strings.Get("psiphon_title");
            A11y.Label(PsiphonHomeSwitch, Strings.Get("psiphon_title"));
            A11y.Label(PsiphonHomeCountryButton,
                Strings.Get("psiphon_exit_country") + ": " +
                PsiphonUi.RegionLabel(s.PsiphonRegionEffective));
            A11y.Expanded(PsiphonHomeCountryButton,
                _psiphonMenuOpen && PsiphonHomePopup.IsOpen);
            _syncingPsiphonSwitch = true;
            try { PsiphonHomeSwitch.IsChecked = s.PsiphonEnabled; }
            finally { _syncingPsiphonSwitch = false; }
            PsiphonHomeCountryButton.IsEnabled = s.PsiphonEnabled;
            ControlApiClient.StatusInfo status =
                _connection != null ? _connection.LastStatus : null;
            bool connecting = s.PsiphonEnabled && status != null &&
                status.Connected && _connection != null &&
                _connection.IsConnected && !status.PsiphonConnected;
            PsiphonUi.PaintSelector(PsiphonHomeCountryChip,
                PsiphonHomeCountryChipText, PsiphonHomeChevron,
                PsiphonHomeSpinner,
                PsiphonUi.RegionLabel(s.PsiphonRegionEffective),
                s.PsiphonEnabled, _psiphonMenuOpen && PsiphonHomePopup.IsOpen,
                connecting);
            if (!s.PsiphonEnabled && PsiphonHomePopup.IsOpen)
            {
                PsiphonHomePopup.IsOpen = false;
                _psiphonMenuOpen = false;
            }
        }
    }
}
