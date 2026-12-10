using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Pages
{
    // Geo-bypass details sub-page: geo list version, last update,
    // Update button, the bypass switch and the editable bypass list
    // (the same Settings.BypassList the Settings page edits). The
    // lists download through the tunnel after the first connect and
    // update only on demand.
    //
    // Honesty: the Update button never invents a version or a date.
    // See GeoUpdateHelper below.
    public partial class GeoPage : UserControl, IPageRefreshable
    {
        private AppState _state;

        public GeoPage()
        {
            InitializeComponent();
            _state = AppState.Current;
        }

        public void Refresh()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            GeoVersionText.Text = string.IsNullOrWhiteSpace(s.GeoVersion) ? "Not downloaded yet" : s.GeoVersion;
            GeoUpdatedText.Text = string.IsNullOrWhiteSpace(s.GeoUpdated) ? "—" : s.GeoUpdated;
            BypassSwitch.IsChecked = s.BypassEnabled;
            if (!BypassBox.IsFocused) BypassBox.Text = s.BypassList ?? string.Empty;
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

        private void BypassSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            _state.Settings.BypassEnabled = BypassSwitch.IsChecked == true;
            _state.SaveSettings();
        }

        private void BypassBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _state.Settings.BypassList = BypassBox.Text ?? string.Empty;
            _state.SaveSettings();
        }
    }

    // Shared by the Settings page geo row and this page. The 1.0.5
    // core has NO geo-refresh endpoint (control-api.md lists only
    // version / status / stats / connect / disconnect / scan* /
    // shutdown), so there is nothing real to trigger: while
    // disconnected the lists cannot download at all, and while
    // connected they download through the tunnel by themselves after
    // the first connect. This helper therefore:
    // - reports "connect first" while disconnected;
    // - while connected, proves the core answers (GET /v1/scan) and
    //   then says plainly that no refresh can be triggered and the
    //   version shown is the last known one.
    // It NEVER writes GeoVersion / GeoUpdated. Adding a real refresh
    // needs a core endpoint first.
    internal static class GeoUpdateHelper
    {
        public static async Task<string> RequestUpdateAsync(AppState state)
        {
            if (state == null || state.Connection == null || !state.Connection.IsConnected)
            {
                return "Connect first — the geo lists download through the tunnel after the first connect.";
            }
            try
            {
                await state.Connection.GetScanAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return "Could not reach the core: " + ex.Message;
            }
            return "The core has no geo-refresh endpoint in 1.0.5, so there is nothing to trigger from here. " +
                "The lists download through the tunnel after the first connect; the version above is the last one this app knows.";
        }
    }
}
