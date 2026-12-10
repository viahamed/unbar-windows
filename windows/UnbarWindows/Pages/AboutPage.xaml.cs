using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // About page, redesigned to match Android's AboutScreen (1.0.3 "F"
    // mockup): blue hero card (icon tiles, white/orange wordmark,
    // "by Break The Barriers", tagline, App / Soar-core / GPL-3.0
    // chips) → links card (Website / Telegram channel / Source code,
    // rows open their URL) → donation card (collapsed by default,
    // USDT · BEP20 + TON addresses with square copy buttons) → the
    // honest proxy-only note → the check-only update check. There is
    // NO "What's new" card on the WPF About page (removed at the
    // parent's order; the preview Space keeps its own). No license
    // line about Apache (the repo is GPL-3.0); no Soar link here.
    // The App chip reads the live version; the core chip reads the
    // live core version from AppState and falls back to "Soar core
    // v0.2.6" when the core has not started. The addresses are
    // verbatim from Android's AboutScreen (never invented).
    public partial class AboutPage : UserControl, IPageRefreshable
    {
        private DispatcherTimer _copyTimer;
        private Button _copyingButton;

        public AboutPage()
        {
            InitializeComponent();
            Refresh();
        }

        public void Refresh()
        {
            // Chips: live version + live core version (fallback static).
            AppChipText.Text = "App v" + UpdateChecker.CurrentVersion;
            CoreChipText.Text = CoreChipTextFromLive();
            TaglineText.Text = Strings.Get("about_tagline");
            WebsiteTitle.Text = Strings.Get("about_link_website");
            TelegramTitle.Text = Strings.Get("about_link_telegram");
            SourceTitle.Text = Strings.Get("about_link_source");
            string chevron = Strings.IsPersian ? "‹" : "›";
            WebsiteChevron.Text = chevron;
            TelegramChevron.Text = chevron;
            SourceChevron.Text = chevron;
            DonateTitleText.Text = Strings.Get("donate");
            DonateNoteText.Text = Strings.Get("donate_text");
            ProxyNoteText.Text = Strings.Get("about_proxy_note");
            UpdatesTitleText.Text = Strings.Get("upd_title");
            UpdatesSubText.Text = Strings.Get("f_update_sub");
            CheckUpdatesButton.Content = Strings.Get("f_update");
            CopyUsdtButton.ToolTip = Strings.Get("copy");
            CopyTonButton.ToolTip = Strings.Get("copy");
        }

        // "core: 1.0.5 (Soar v0.2.6, go-legacy-win7 ...)" → the chip
        // "Soar core v0.2.6". Falls back to the static chip text when
        // the core has not started or the format is unexpected.
        private static string CoreChipTextFromLive()
        {
            string live = AppState.Current != null && AppState.Current.Connection != null
                ? AppState.Current.Connection.CoreVersion
                : null;
            if (!string.IsNullOrWhiteSpace(live))
            {
                int at = live.IndexOf("Soar ", StringComparison.Ordinal);
                if (at >= 0)
                {
                    string rest = live.Substring(at + 5).Trim();
                    int end = rest.IndexOfAny(new[] { ',', ')' });
                    string version = (end >= 0 ? rest.Substring(0, end) : rest).Trim();
                    if (!string.IsNullOrWhiteSpace(version)) return "Soar core " + version;
                }
            }
            return "Soar core v0.2.6";
        }

        private void LinkRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string url && !string.IsNullOrWhiteSpace(url))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception)
                {
                    // Opening a browser must never crash the page; the
                    // URL is visible in the row subtitle either way.
                }
            }
        }

        // Copies the address, shows a check for 1.5 s (Android's
        // DonationAddress behaviour), then restores the copy glyph.
        private void CopyAddressButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is string text)) return;
            Clipboard.SetText(text);
            RestoreCopyButton();
            _copyingButton = button;
            button.Content = "✓";
            button.ToolTip = Strings.Get("copied");
            if (_copyTimer == null)
            {
                _copyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _copyTimer.Tick += (s, args) => RestoreCopyButton();
            }
            _copyTimer.Stop();
            _copyTimer.Start();
        }

        private void RestoreCopyButton()
        {
            if (_copyTimer != null) _copyTimer.Stop();
            if (_copyingButton != null)
            {
                _copyingButton.Content = "⧉";
                _copyingButton.ToolTip = Strings.Get("copy");
                _copyingButton = null;
            }
        }

        private void DonateToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool show = DonatePanel.Visibility != Visibility.Visible;
            DonatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            DonateChevron.Text = show ? "⌃" : "⌄";
        }

        private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateResultText.Visibility = Visibility.Visible;
            UpdateResultText.Text = Strings.Get("upd_checking");
            try
            {
                var result = await UpdateChecker.CheckAsync();
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    UpdateResultText.Text = result.Error;
                }
                else if (result.UpdateAvailable)
                {
                    UpdateResultText.Text = Strings.F("upd_new", "v", result.LatestVersion)
                        + " Download it from " + result.ReleaseUrl
                        + " — the app never updates itself automatically.";
                }
                else
                {
                    UpdateResultText.Text = Strings.F("upd_latest", "v", UpdateChecker.CurrentVersion);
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
