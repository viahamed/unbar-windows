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
            ServerText.Text = server.Name + " · " + server.Zone;
        }

        private async void OkButton_Click(object sender, RoutedEventArgs e)
        {
            var connection = AppState.Current.Connection;
            if (connection != null && connection.IsConnected
                && connection.CurrentServer != null && connection.CurrentServer.Id == _server.Id)
            {
                await connection.DisconnectAsync().ConfigureAwait(false);
            }
            AppState.Current.RemoveServer(_server.Id);
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
