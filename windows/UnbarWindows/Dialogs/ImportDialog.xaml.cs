using System;
using System.Text.RegularExpressions;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // Import dialog: paste an unbar:// link or a JSON config. The text is
    // really parsed with ServerLink.Parse (unbar://, plain JSON, and bare
    // base64 are all accepted; malformed input shows an error and the
    // dialog stays open). On success the parsed config is handed to
    // ImportConfirmDialog by the caller — nothing is added here.
    //
    // The same dialog doubles as the edit form: constructed with a
    // StoredServer it shows name / zone / public key fields instead and
    // saves the edit directly (like the preview's openServerForm).
    public partial class ImportDialog : Window
    {
        private readonly StoredServer _editServer;

        // Set on a successful import parse; null in edit mode and when
        // the dialog is cancelled.
        public ServerConfig ParsedConfig { get; private set; }

        public ImportDialog()
        {
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("add_server_t");
            TitleText.Text = Strings.Get("add_server_t");
            HintText.Text = Strings.Get("import_note");
            NameLabel.Text = Strings.Get("server_name");
            ZoneLabel.Text = Strings.Get("zone_lbl");
            PubkeyLabel.Text = Strings.Get("pubkey_lbl");
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = Strings.Get("add");
            // Focus the first field on open (import box, or the
            // name field in edit mode); Enter there follows the
            // IsDefault/IsCancel rules in the XAML.
            Loaded += (sender, args) =>
            {
                if (_editServer != null) { NameBox.Focus(); NameBox.SelectAll(); }
                else InputBox.Focus();
            };
        }

        public ImportDialog(StoredServer server) : this()
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            _editServer = server;
            Title = Strings.Get("edit_server");
            TitleText.Text = Strings.Get("edit_server");
            OkButton.Content = Strings.Get("save");
            ImportPanel.Visibility = Visibility.Collapsed;
            EditPanel.Visibility = Visibility.Visible;
            NameBox.Text = server.Name;
            ZoneBox.Text = server.Zone;
            PubkeyBox.Text = server.Pubkey;
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            if (_editServer != null)
            {
                SaveEdit();
                return;
            }

            ServerConfig config;
            try
            {
                config = ServerLink.Parse(InputBox.Text);
            }
            catch (Exception ex)
            {
                // Stay open and show the error; the input is never logged
                // (it may hold a key).
                ErrorText.Text = Strings.F("import_fail", "e", ex.Message);
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            ParsedConfig = config;
            DialogResult = true;
        }

        private void SaveEdit()
        {
            string name = NameBox.Text.Trim();
            string zone = ZoneBox.Text.Trim();
            string pubkey = PubkeyBox.Text.Trim();
            if (name.Length == 0 || zone.Length == 0 || pubkey.Length == 0)
            {
                ShowEditError("edit_empty");
                return;
            }
            // Android ServerValidation parity: zone is a hostname,
            // key is base64 of exactly 32 bytes, and the zone+key
            // pair must not duplicate another server. Invalid input
            // stays open with the error; nothing is saved.
            if (zone.Length > 253 || !Regex.IsMatch(zone,
                    @"^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$"))
            {
                ShowEditError("edit_zone_invalid");
                return;
            }
            byte[] keyBytes = null;
            try { keyBytes = Convert.FromBase64String(pubkey); }
            catch (FormatException) { }
            if (keyBytes == null || keyBytes.Length != 32)
            {
                ShowEditError("edit_pubkey_invalid");
                return;
            }
            foreach (StoredServer other in AppState.Current.ServersSnapshot())
            {
                if (other.Id != _editServer.Id
                    && string.Equals(other.Zone.Trim(), zone, StringComparison.Ordinal)
                    && string.Equals(other.Pubkey.Trim(), pubkey, StringComparison.Ordinal))
                {
                    ShowEditError("edit_duplicate");
                    return;
                }
            }
            _editServer.Name = name;
            _editServer.Zone = zone;
            _editServer.Pubkey = pubkey;
            AppState.Current.UpdateServer(_editServer);
            Toast.ShowKey("toast_saved");
            DialogResult = true;
        }

        private void ShowEditError(string key)
        {
            EditErrorText.Text = Strings.Get(key);
            EditErrorText.Visibility = Visibility.Visible;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
