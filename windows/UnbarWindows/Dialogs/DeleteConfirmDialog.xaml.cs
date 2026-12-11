using System;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // "Delete this server?" — OK removes it via AppState.RemoveServer.
    // If it is the connected server, it is disconnected first via
    // ConnectionService (never removed while connected).
    public partial class DeleteConfirmDialog : Window
    {
        private readonly StoredServer _server;

        public DeleteConfirmDialog(StoredServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            _server = server;
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = Strings.Get("delete_t");
            TitleText.Text = Strings.Get("delete_t");
            BodyText.Text = Strings.Get("delete_b_full");
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = Strings.Get("delete");
            ServerText.TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            ServerText.Text = server.Name + " · " + server.Zone;
            // Safe default focused: Enter/Esc both cancel.
            Loaded += (sender, args) => CancelButton.Focus();
        }

        private async void OkButton_Click(object sender, RoutedEventArgs e)
        {
            // One deliberate activation only: a second Enter/click
            // while the disconnect is in flight must not re-enter.
            OkButton.IsEnabled = false;
            CancelButton.IsEnabled = false;
            var connection = AppState.Current.Connection;
            if (connection != null && connection.IsConnected
                && connection.CurrentServer != null && connection.CurrentServer.Id == _server.Id)
            {
                await connection.DisconnectAsync().ConfigureAwait(false);
            }
            AppState.Current.RemoveServer(_server.Id);
            Toast.ShowKey("toast_server_deleted");
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
