using System;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Pages
{
    // Full About page (1.0.5), per the preview Space's renderAbout():
    // the Unbar lockup ("Un" blue + "bar" orange, "by Break The Barriers"),
    // version 1.0.5 + the core version from AppState, the toolchain line,
    // an honest proxy-only note (no VPN mode, no kill switch, apps that do
    // not use the proxy are not protected), "What's new in 1.0.5", links as
    // copyable text (never auto-opening buttons), a check-only "Check for
    // updates" button (UpdateChecker.CheckAsync — never downloads or
    // installs), and a Donate section with the USDT/TON addresses copied
    // verbatim from the preview (never invented).
    public partial class AboutPage : UserControl, IPageRefreshable
    {
        public AboutPage()
        {
            InitializeComponent();
            Refresh();
        }

        public void Refresh()
        {
            VersionText.Text = "Version " + UpdateChecker.CurrentVersion + " · Windows (SOCKS)";
            string core = AppState.Current != null && AppState.Current.Connection != null
                ? AppState.Current.Connection.CoreVersion
                : null;
            CoreVersionText.Text = string.IsNullOrWhiteSpace(core) ? "core: not started" : core;
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string text)
            {
                Clipboard.SetText(text);
            }
        }

        private void DonateToggleButton_Click(object sender, RoutedEventArgs e)
        {
            DonatePanel.Visibility = DonatePanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateResultText.Visibility = Visibility.Visible;
            UpdateResultText.Text = "Checking for updates…";
            try
            {
                var result = await UpdateChecker.CheckAsync();
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    UpdateResultText.Text = result.Error;
                }
                else if (result.UpdateAvailable)
                {
                    UpdateResultText.Text = "Version " + result.LatestVersion + " is available. "
                        + "Download it from " + result.ReleaseUrl
                        + " — the app never updates itself automatically.";
                }
                else
                {
                    UpdateResultText.Text = "You are on the latest version ("
                        + UpdateChecker.CurrentVersion + "). Latest release: "
                        + (result.LatestTag ?? result.LatestVersion) + ".";
                }
            }
            catch (Exception ex)
            {
                UpdateResultText.Text = "Could not check for updates: " + ex.Message;
            }
            finally
            {
                CheckUpdatesButton.IsEnabled = true;
            }
        }
    }
}
