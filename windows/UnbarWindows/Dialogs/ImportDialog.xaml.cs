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
                EditErrorText.Text = Strings.Get("edit_empty");
                EditErrorText.Visibility = Visibility.Visible;
                return;
            }
            _editServer.Name = name;
            _editServer.Zone = zone;
            _editServer.Pubkey = pubkey;
            AppState.Current.UpdateServer(_editServer);
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
