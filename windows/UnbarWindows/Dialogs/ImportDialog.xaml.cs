using System;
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
    public partial class ImportDialog : DialogWindow
    {
        private readonly StoredServer _editServer;

        // Set on a successful import parse; null in edit mode and when
        // the dialog is cancelled.
        public ServerConfig ParsedConfig { get; private set; }

        public ImportDialog()
        {
            InitializeComponent();
            SetTitle(Strings.Get("add_server_t"), TitleText);
            HintText.Text = Strings.Get("import_note");
            NameLabel.Text = Strings.Get("server_name");
            ZoneLabel.Text = Strings.Get("zone_lbl");
            PubkeyLabel.Text = Strings.Get("pubkey_lbl");
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = Strings.Get("add");
            A11y.Name(InputBox, Strings.Get("add_import_t"));
            A11y.Name(NameBox, Strings.Get("server_name"));
            A11y.Name(ZoneBox, Strings.Get("zone_lbl"));
            A11y.Name(PubkeyBox, Strings.Get("pubkey_lbl"));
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
            SetTitle(Strings.Get("edit_server"), TitleText);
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
            // Strict validation shared with the manual add:
            // hostname zone, canonical Base64 key of exactly 32
            // bytes, duplicate normalized zone + canonical key
            // refused (excluding this server). A blank name
            // defaults to the zone, like the manual add. Invalid
            // input stays open; the key is never logged or echoed.
            string zone;
            if (!ServerValidation.TryNormalizeZone(ZoneBox.Text, out zone))
            {
                ShowEditError("edit_zone_invalid");
                return;
            }
            string pubkey;
            if (!ServerValidation.TryCanonicalPubkey(PubkeyBox.Text, out pubkey))
            {
                ShowEditError("edit_pubkey_invalid");
                return;
            }
            if (ServerValidation.IsDuplicate(AppState.Current.ServersSnapshot(),
                    zone, pubkey, _editServer.Id))
            {
                ShowEditError("edit_duplicate");
                return;
            }
            string name = NameBox.Text.Trim();
            if (name.Length == 0) name = zone;
            _editServer.Name = name;
            _editServer.Zone = zone;
            _editServer.Pubkey = pubkey;
            if (!AppState.Current.UpdateServer(_editServer))
            {
                Toast.ShowError(Strings.F("save_fail", "e",
                    AppState.Current.LastSaveError ?? string.Empty));
                return;
            }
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
