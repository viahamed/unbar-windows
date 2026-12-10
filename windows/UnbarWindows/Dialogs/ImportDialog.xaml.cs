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
        }

        public ImportDialog(StoredServer server) : this()
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            _editServer = server;
            Title = "Edit server";
            TitleText.Text = "Edit server";
            OkButton.Content = "Save";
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
                ErrorText.Text = "Could not import: " + ex.Message;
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
                EditErrorText.Text = "Name, zone and public key must not be empty.";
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
