using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Dialogs
{
    // "Add this server?" / "Add this subscription?" (Android 1.0.4 H1 +
    // 1.0.8): every new server — a pasted unbar:// link or JSON, the
    // Add server form — and every new subscription is shown first and
    // added only after the user confirms. Shown: the server name, its
    // zone and the key fingerprint (SHA-256 of the decoded key, first
    // 16 hex chars, exactly as Android shows it, so the same server
    // reads the same on both platforms); for a subscription the link's
    // host and every server it carries. Add selects the new server
    // (a subscription's first one), ready to connect or scan — it
    // never connects by itself. Cancel adds nothing.
    public partial class ImportConfirmDialog : Window
    {
        private readonly ServerConfig _config;
        private readonly bool _subscription;

        public ImportConfirmDialog(ServerConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _config = config;
            InitializeComponent();
            ApplyCommonLabels();
            Title = Strings.Get("import_confirm_t");
            TitleText.Text = Strings.Get("import_confirm_t");
            BodyText.Text = Strings.Get("import_confirm_b");
            NameLabel.Text = Strings.Get("fp_name");
            ZoneLabel.Text = Strings.Get("fp_zone");
            CountryLabel.Text = Strings.Get("country_lbl");
            FpLabel.Text = Strings.Get("fp_fp");
            OkButton.Content = Strings.Get("import_confirm_add");
            TextAlignment valueAlign = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            NameText.TextAlignment = valueAlign;
            ZoneText.TextAlignment = valueAlign;
            CountryText.TextAlignment = valueAlign;
            NameText.Text = string.IsNullOrWhiteSpace(config.Name) ? config.Zone : config.Name;
            ZoneText.Text = config.Zone;
            CountryText.Text = string.IsNullOrWhiteSpace(config.Country) ? "IR" : config.Country;
            FingerprintText.Text = ComputeFingerprint(config.Pubkey);
            bool changesResolvers = !string.IsNullOrWhiteSpace(config.ResolversCsv);
            ResolversNoteText.Text = Strings.Get(changesResolvers ? "import_confirm_res_change" : "import_confirm_res_same");
            SelectNoteText.Text = Strings.Get("import_confirm_selected");
        }

        // Subscription mode: the fetched servers that passed the same
        // checks as a refresh (valid, not already in the list).
        public ImportConfirmDialog(string url, IList<ServerConfig> servers, int skipped)
        {
            _subscription = true;
            InitializeComponent();
            ApplyCommonLabels();
            Title = Strings.Get("sub_confirm_t");
            TitleText.Text = Strings.Get("sub_confirm_t");
            BodyText.Text = Strings.Get("sub_confirm_b");
            OkButton.Content = Strings.Get("sub_confirm_add");
            SinglePanel.Visibility = Visibility.Collapsed;
            SubPanel.Visibility = Visibility.Visible;
            SubLinkText.Text = Strings.F("sub_confirm_link", "h", AppState.SafeHost(url));
            int n = servers == null ? 0 : servers.Count;
            SubCountText.Text = Strings.F(n == 1 ? "sub_confirm_count_1" : "sub_confirm_count_n",
                "n", Strings.FaNum(n.ToString(CultureInfo.InvariantCulture)));
            if (servers != null)
            {
                foreach (ServerConfig cfg in servers) SubListPanel.Children.Add(BuildRow(cfg));
            }
            if (skipped > 0)
            {
                SubSkippedText.Text = Strings.F(skipped == 1 ? "sub_confirm_skipped_1" : "sub_confirm_skipped_n",
                    "n", Strings.FaNum(skipped.ToString(CultureInfo.InvariantCulture)));
                SubSkippedText.Visibility = Visibility.Visible;
            }
            ResolversNoteText.Text = Strings.Get("import_confirm_res_same");
            SelectNoteText.Text = Strings.Get("sub_confirm_selected");
        }

        private void ApplyCommonLabels()
        {
            FlowDirection = Strings.Direction;
            CancelButton.Content = Strings.Get("cancel");
            // Safe default focused: Enter/Esc both cancel; adding
            // takes a deliberate move to the Add button.
            Loaded += (sender, args) => CancelButton.Focus();
        }

        private UIElement BuildRow(ServerConfig cfg)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Zone : cfg.Name,
                FontSize = TypeScale.Body,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            panel.Children.Add(new TextBlock
            {
                Text = Strings.Get("fp_zone") + ": " + cfg.Zone,
                FontSize = TypeScale.Caption,
                Foreground = (Brush)FindResource("TextBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = Strings.Get("fp_fp") + ": " + ComputeFingerprint(cfg.Pubkey),
                FontSize = TypeScale.Caption,
                FontFamily = new FontFamily("Consolas, ui-monospace, monospace"),
                Foreground = (Brush)FindResource("MutedBrush"),
                FlowDirection = FlowDirection.LeftToRight,
                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                TextWrapping = TextWrapping.Wrap
            });
            return panel;
        }

        // Android keyFingerprintHex: SHA-256 over the DECODED public
        // key bytes, lowercase hex, first 16 characters. Empty when the
        // key is not valid base64.
        public static string ComputeFingerprint(string pubkey)
        {
            if (string.IsNullOrWhiteSpace(pubkey)) return string.Empty;
            byte[] key;
            try
            {
                string t = pubkey.Trim().Replace('-', '+').Replace('_', '/');
                int pad = (4 - (t.Length % 4)) % 4;
                key = Convert.FromBase64String(t + new string('=', pad));
            }
            catch (FormatException)
            {
                return string.Empty;
            }
            byte[] hash;
            using (SHA256 sha256 = SHA256.Create()) hash = sha256.ComputeHash(key);
            var hex = new StringBuilder(16);
            for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2"));
            return hex.ToString();
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_subscription)
            {
                string error = AppState.Current.ConfirmAddServer(_config);
                if (error != null)
                {
                    MessageBox.Show(this, error, Strings.Get("import_error_t"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    DialogResult = false;
                    return;
                }
                Toast.ShowKey("toast_server_added");
            }
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
