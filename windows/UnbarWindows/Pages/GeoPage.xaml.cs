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
        private bool _geoRefreshing;
        private bool _syncingBypass;

        public GeoPage()
        {
            InitializeComponent();
            _state = AppState.Current;
        }

        public void Refresh()
        {
            if (_state == null || _state.Settings == null) return;
            AppSettings s = _state.Settings;
            IntroText.Text = Strings.Get("geo_intro");
            GeoListsTitle.Text = Strings.Get("geo_lists");
            VersionLabel.Text = Strings.Get("geo_ver") + ":";
            UpdatedLabel.Text = Strings.Get("geo_updated") + ":";
            GeoUpdateButton.Content = Strings.Get("geo_update_btn");
            A11y.Label(GeoUpdateButton, Strings.Get("geo_update_btn"));
            GeoNoteText.Text = Strings.Get("f_geo_note");
            BypassTitle.Text = Strings.Get("bypass_title");
            BypassSwitch.Content = Strings.Get("f_bypass");
            BypassNoteText.Text = Strings.Get("f_bypass_note");
            BypassListLabel.Text = Strings.Get("f_bypass_list");
            A11y.Name(BypassBox, Strings.Get("f_bypass_list"));
            BypassHintText.Text = Strings.Get("f_bypass_list_sub");
            GeoVersionText.Text = string.IsNullOrWhiteSpace(s.GeoVersion) ? Strings.Get("geo_not_downloaded") : s.GeoVersion;
            GeoUpdatedText.Text = string.IsNullOrWhiteSpace(s.GeoUpdated) ? "—" : s.GeoUpdated;
            _syncingBypass = true;
            try { BypassSwitch.IsChecked = s.BypassEnabled; }
            finally { _syncingBypass = false; }
            BypassWarningText.Text = Strings.Get("bypass_warning");
            BypassWarningBox.Visibility = s.BypassEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (!BypassBox.IsKeyboardFocusWithin) BypassBox.Text = s.BypassList ?? string.Empty;
            // Fill the counts (ranges / domains) from the core when it
            // is running; the saved version/date above stay until then.
            _ = RefreshGeoInfoAsync();
        }

        // GET /v1/geo, fire-and-forget from Refresh: shows the live
        // version / update date / counts, and saves the version + date
        // so the Settings geo row shows them too. Never throws.
        private async Task RefreshGeoInfoAsync()
        {
            if (_geoRefreshing || _state == null || _state.Connection == null) return;
            if (!_state.Connection.IsCoreRunning) return;
            _geoRefreshing = true;
            try
            {
                ControlApiClient.GeoFilesInfo info = await _state.Connection.GetGeoAsync().ConfigureAwait(false);
                if (info == null) return;
                Dispatcher.Invoke(() =>
                {
                    GeoCountsText.Text = Strings.F("geo_counts", "ranges", info.Ranges, "domains", info.Domains);
                    if (!string.IsNullOrWhiteSpace(info.Version))
                    {
                        GeoVersionText.Text = info.Version;
                        if (_state.Settings.GeoVersion != info.Version)
                        {
                            _state.Settings.GeoVersion = info.Version;
                            _state.SaveSettings();
                        }
                    }
                    if (info.UpdatedAt > 0)
                    {
                        string updated = DateTimeOffset.FromUnixTimeMilliseconds(info.UpdatedAt)
                            .LocalDateTime.ToString("yyyy-MM-dd HH:mm");
                        GeoUpdatedText.Text = updated;
                        if (_state.Settings.GeoUpdated != updated)
                        {
                            _state.Settings.GeoUpdated = updated;
                            _state.SaveSettings();
                        }
                    }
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
                _geoRefreshing = false;
            }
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

        private void BypassSwitch_Changed(object sender, RoutedEventArgs e)
        {
            if (_state == null || _syncingBypass) return;
            bool previous = _state.Settings.BypassEnabled;
            _state.Settings.BypassEnabled = BypassSwitch.IsChecked == true;
            _state.SaveSettings();
            BypassWarningBox.Visibility = _state.Settings.BypassEnabled ? Visibility.Visible : Visibility.Collapsed;
            // Applied to the live connection right away (VPN and
            // Proxy alike, /v1/live-settings), like Android.
            if (_state.Connection != null && _state.Connection.IsConnected &&
                previous != _state.Settings.BypassEnabled)
                _ = _state.Connection.ApplyLiveSettingsAsync(_state.Settings);
        }

        private void BypassBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_state == null) return;
            string normalized; int count; string errorKey;
            if (!RoutingSettingsValidator.TryNormalizeBypassList(
                    BypassBox.Text, out normalized, out count, out errorKey))
            {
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
                if (_state.Connection != null && _state.Connection.IsConnected)
                    _ = _state.Connection.ApplyLiveSettingsAsync(_state.Settings);
                Toast.ShowKey("toast_saved");
            }
        }
    }

    // Shared by the Settings page geo row and this page.
    //
    // PRIMARY PATH — the core endpoints (POST /v1/geo/refresh, then
    // poll GET /v1/geo until the update finishes). It reports the REAL
    // result: the new version + ranges/domains counts, "already the
    // latest" only when the version is unchanged, or the core's real
    // error text + code when it fails. The version/date are saved to
    // Settings (so both geo rows show them). The update works while
    // disconnected too — the core downloads through the tunnel while
    // connected and directly while disconnected, and never retries
    // outside the tunnel.
    //
    // FALLBACK — when the core has no /v1/geo endpoint (404, old
    // core) or cannot be started: the old honest message. It NEVER
    // writes GeoVersion / GeoUpdated on that path.
    internal static class GeoUpdateHelper
    {
        private const string NoEndpointMessage =
            "The core has no geo-refresh endpoint, so there is nothing to trigger from here. " +
            "The lists download through the tunnel after the first connect; the version above is the last one this app knows.";

        public static async Task<string> RequestUpdateAsync(AppState state)
        {
            if (state == null || state.Connection == null)
            {
                return "Could not reach the core.";
            }
            ConnectionService connection = state.Connection;
            if (!connection.IsCoreRunning)
            {
                bool coreOk = await connection.EnsureCoreAsync().ConfigureAwait(false);
                if (!coreOk) return "Could not reach the core: it did not start. See the log for details.";
            }

            ControlApiClient.GeoFilesInfo before;
            try
            {
                before = await connection.GetGeoAsync().ConfigureAwait(false);
            }
            catch (ControlApiClient.ApiException ex) when (ex.StatusCode == 404)
            {
                return NoEndpointMessage;
            }
            catch (Exception ex)
            {
                return "Could not reach the core: " + ex.Message;
            }
            if (before == null) return NoEndpointMessage;
            string oldVersion = before.Version ?? string.Empty;

            ConnectionService.EndpointStartResult start = await connection.GeoRefreshAsync().ConfigureAwait(false);
            if (start.NoEndpoint) return NoEndpointMessage;
            if (!start.Started && !start.AlreadyRunning)
            {
                if (!string.IsNullOrWhiteSpace(start.Error) &&
                    start.Error.IndexOf("folder", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return Strings.Get("geo_no_folder");
                }
                return "Could not start the geo update" +
                    (string.IsNullOrWhiteSpace(start.Error) ? "." : ": " + start.Error);
            }

            // Poll until the core finishes (at most ~2 minutes).
            ControlApiClient.GeoFilesInfo info = before;
            for (int i = 0; i < 120; i++)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                try
                {
                    info = await connection.GetGeoAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return "Could not reach the core: " + ex.Message;
                }
                if (info == null) return "Could not reach the core.";
                if (!info.Updating) break;
            }
            if (info.Updating) return "The geo update is still running — check again in a moment.";

            string version = info.Version ?? string.Empty;
            string updated = info.UpdatedAt > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(info.UpdatedAt).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
                : string.Empty;
            bool changed = false;
            if (state.Settings.GeoVersion != version) { state.Settings.GeoVersion = version; changed = true; }
            if (state.Settings.GeoUpdated != updated) { state.Settings.GeoUpdated = updated; changed = true; }
            if (changed) state.SaveSettings();

            if (!string.IsNullOrWhiteSpace(info.Error))
            {
                string code = string.IsNullOrWhiteSpace(info.ErrorCode) ? string.Empty : " (" + info.ErrorCode + ")";
                return Strings.F("geo_failed", "e", info.Error + code);
            }
            if (!string.IsNullOrWhiteSpace(version) &&
                string.Equals(version, oldVersion, StringComparison.Ordinal))
            {
                return Strings.F("geo_latest", "v", version);
            }
            return Strings.F("geo_updated_new", "v",
                string.IsNullOrWhiteSpace(version) ? "—" : version,
                "ranges", info.Ranges, "domains", info.Domains);
        }
    }
}
