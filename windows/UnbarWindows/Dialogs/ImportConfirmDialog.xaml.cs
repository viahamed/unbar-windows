using System;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // "Add this server?" — shows Name, Zone, Country, and the REAL
    // SHA-256 fingerprint of the pubkey (hex, grouped in fours, like the
    // preview's sha256Fingerprint). This is a real hash, not the toy
    // hash the preview used. OK adds the server but does NOT select or
    // activate it; Cancel adds nothing.
    public partial class ImportConfirmDialog : Window
    {
        private readonly ServerConfig _config;

        public ImportConfirmDialog(ServerConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _config = config;
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("import_confirm_t");
            TitleText.Text = Strings.Get("import_confirm_t");
            BodyText.Text = Strings.Get("import_confirm_b");
            NameLabel.Text = Strings.Get("fp_name");
            ZoneLabel.Text = Strings.Get("fp_zone");
            CountryLabel.Text = Strings.Get("country_lbl");
            FpLabel.Text = Strings.Get("fp_fp");
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = Strings.Get("add");
            TextAlignment valueAlign = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            NameText.TextAlignment = valueAlign;
            ZoneText.TextAlignment = valueAlign;
            CountryText.TextAlignment = valueAlign;
            NameText.Text = config.Name;
            ZoneText.Text = config.Zone;
            CountryText.Text = string.IsNullOrWhiteSpace(config.Country) ? "IR" : config.Country;
            FingerprintText.Text = ComputeFingerprint(config.Pubkey);
            // Safe default focused: Enter/Esc both cancel; adding
            // takes a deliberate move to the Add button.
            Loaded += (sender, args) => CancelButton.Focus();
        }

        // SHA-256 over the UTF-8 bytes of the pubkey, uppercase hex,
        // grouped in fours separated by spaces.
        public static string ComputeFingerprint(string pubkey)
        {
            if (string.IsNullOrEmpty(pubkey)) return string.Empty;
            byte[] hash;
            using (SHA256 sha256 = SHA256.Create())
            {
                hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(pubkey));
            }
            var hex = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) hex.Append(b.ToString("X2"));
            var grouped = new StringBuilder(hex.Length + hex.Length / 4);
            for (int i = 0; i < hex.Length; i++)
            {
                if (i > 0 && i % 4 == 0) grouped.Append(' ');
                grouped.Append(hex[i]);
            }
            return grouped.ToString();
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            AppState.Current.AddServer(StoredServer.FromConfig(_config, 0, false, null));
            Toast.ShowKey("toast_server_added");
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
