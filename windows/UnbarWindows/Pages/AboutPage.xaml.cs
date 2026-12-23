using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace UnbarWindows.Pages
{
    // About page, aligned with the approved 1.0.5 preview / Android
    // "C2" About: final Unbar lockup (wordmark + "by Break The
    // Barriers") and the Break The Barriers mark on the card surface,
    // the blue slogan band, and the three-column facts strip (live
    // app version / live Soar core version / GPL-3.0) → links card
    // (Website / Telegram channel / Source code list rows) →
    // donation card (same list-row header, collapsed by default,
    // USDT · BEP20 + TON addresses with round copy buttons) → the
    // honest VPN/Proxy note → the check-only update check. The
    // lockup artwork and BTB tile follow the theme like the preview
    // (dark lockup, BTB in a white tile, deeper hero blue). The
    // addresses are verbatim from Android's AboutScreen.
    public partial class AboutPage : UserControl, IPageRefreshable
    {
        private DispatcherTimer _copyTimer;
        private Button _copyingButton;

        public AboutPage()
        {
            InitializeComponent();
            ThemeManager.ThemeChanged += (sender, args) =>
                Dispatcher.Invoke(ApplyThemeAssets);
            Refresh();
        }

        public void Refresh()
        {
            // Facts strip: live app version + live core version.
            AppVersionText.Text = UpdateChecker.CurrentVersion;
            CoreVersionText.Text = CoreVersionFromLive();
            AppStatLabel.Text = Strings.Get("stat_app");
            CoreStatLabel.Text = Strings.Get("stat_core");
            LicenseStatLabel.Text = Strings.Get("stat_license");
            TaglineText.Text = Strings.Get("about_tagline");
            Tagline2Text.Text = Strings.Get("about_tag2");
            ApplyThemeAssets();
            WebsiteTitle.Text = Strings.Get("about_link_website");
            TelegramTitle.Text = Strings.Get("about_link_telegram");
            SourceTitle.Text = Strings.Get("about_link_source");
            string chevron = Strings.IsPersian ? "‹" : "›";
            WebsiteChevron.Text = chevron;
            TelegramChevron.Text = chevron;
            SourceChevron.Text = chevron;
            // LTR subtitles align to the start edge in both languages
            // (preview .al-s): left in English, right in Persian.
            TextAlignment subAlign = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            WebsiteSub.TextAlignment = subAlign;
            TelegramSub.TextAlignment = subAlign;
            SourceSub.TextAlignment = subAlign;
            DonateTitleText.Text = Strings.Get("donate");
            DonateNoteText.Text = Strings.Get("donate_text");
            ProxyNoteText.Text = Strings.Get("about_proxy_note");
            UpdatesTitleText.Text = Strings.Get("upd_title");
            UpdatesSubText.Text = Strings.F("f_update_sub", "v", UpdateChecker.CurrentVersion);
            CheckUpdatesButton.Content = Strings.Get("f_update");
            OpenReleaseButton.Content = Strings.Get("upd_open");
            A11y.Label(CopyUsdtButton, Strings.Get("a11y_copy_usdt"));
            A11y.Label(CopyTonButton, Strings.Get("a11y_copy_ton"));
            // Icon + chevron rows: title as accessible name +
            // tooltip (Grid content gives the button no name).
            A11y.Label(WebsiteRow, Strings.Get("about_link_website"));
            A11y.Label(TelegramRow, Strings.Get("about_link_telegram"));
            A11y.Label(SourceRow, Strings.Get("about_link_source"));
            A11y.Label(DonateToggleButton, Strings.Get("donate"));
        }

        // Hero artwork follows the theme like the preview: dark
        // lockup + BTB in a white tile + deeper hero blue in dark
        // mode; light lockup, bare BTB mark, brand blue otherwise.
        private void ApplyThemeAssets()
        {
            bool dark = ThemeManager.IsDark;
            LockupImage.Source = new BitmapImage(new Uri(
                "pack://application:,,,/Assets/lockup-" + (dark ? "dark" : "light") + ".png"));
            BtbWrap.Background = dark ? Brushes.White : Brushes.Transparent;
            BtbWrap.Padding = dark ? new Thickness(7, 5, 7, 5) : new Thickness(0);
            BtbImage.Height = dark ? 66 : 76;
            // Custom colours (Android 1.0.8): the hero band follows
            // the main colour; Unbar's own keeps its two blues.
            if (ColorPalette.IsCustom)
            {
                HeroBand.Background = (Brush)FindResource("BrandBlue");
                return;
            }
            var band = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(dark ? "#26548F" : "#1A5BAA"));
            band.Freeze();
            HeroBand.Background = band;
        }

        // "core: 1.0.5 (Soar v0.2.6, go-legacy-win7 ...)" → the
        // facts-strip value "v0.2.6". Falls back to the static value
        // when the core has not started or the format is unexpected.
        private static string CoreVersionFromLive()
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
                    if (!string.IsNullOrWhiteSpace(version)) return version;
                }
            }
            return "v0.2.6";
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
                    Toast.ShowKey("link_open_fail");
                    ClipboardSafe.TryCopy(url, false);
                }
            }
        }

        // Copies the address, shows a check on a solid brand-blue
        // round button for 1.5 s (preview/Android copied state),
        // then restores the copy glyph and the tonal style.
        private void CopyAddressButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is string text)) return;
            ClipboardSafe.TryCopy(text);
            RestoreCopyButton();
            _copyingButton = button;
            button.Content = "✓";
            button.Background = (Brush)FindResource("BrandBlue");
            button.Foreground = Brushes.White;
            A11y.Label(button, Strings.Get("copied"));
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
                _copyingButton.ClearValue(Button.BackgroundProperty);
                _copyingButton.ClearValue(Button.ForegroundProperty);
                A11y.Label(_copyingButton, Strings.Get(
                    _copyingButton == CopyUsdtButton ? "a11y_copy_usdt" : "a11y_copy_ton"));
                _copyingButton = null;
            }
        }

        private void DonateToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool show = DonatePanel.Visibility != Visibility.Visible;
            DonatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // Rotate the same chevron glyph used by the link rows:
            // 90 degrees points down (collapsed), -90 points up
            // (expanded), with no change in size or weight.
            DonateChevronRotate.Angle = show ? -90 : 90;
        }

        private string _releaseUrl;

        private void OpenReleaseButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_releaseUrl)) return;
            try { Process.Start(new ProcessStartInfo(_releaseUrl) { UseShellExecute = true }); }
            catch (Exception) { Toast.ShowKey("link_open_fail"); ClipboardSafe.TryCopy(_releaseUrl, false); }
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
                    _releaseUrl = result.ReleaseUrl;
                    OpenReleaseButton.Visibility = Visibility.Visible;
                    UpdateResultText.Text = Strings.F("upd_new", "v", result.LatestVersion);
                }
                else
                {
                    UpdateResultText.Text = Strings.F("upd_latest", "v", UpdateChecker.CurrentVersion);
                }
            }
            catch (Exception ex)
            {
                UpdateResultText.Text = Strings.F("upd_fail", "e", ex.Message);
            }
            finally
            {
                CheckUpdatesButton.IsEnabled = true;
            }
        }
    }
}
