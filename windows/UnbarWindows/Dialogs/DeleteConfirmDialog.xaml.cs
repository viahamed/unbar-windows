using System;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // "Delete this server?" — OK removes it via AppState.RemoveServer.
    // If it is the connected server, it is disconnected first via
    // ConnectionService (never removed while connected).
    public partial class DeleteConfirmDialog : DialogWindow
    {
        private readonly StoredServer _server;

        public DeleteConfirmDialog(StoredServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            _server = server;
            InitializeComponent();
            SetTitle(Strings.Get("delete_t"), TitleText);
            // Body: the server name, and — when it is the active
            // (selected) server — which server becomes active
            // instead (AppState.RemoveServer selects the first
            // remaining server), or that none will be active.
            string body = Strings.F("delete_server_msg", "name", server.Name);
            AppState state = AppState.Current;
            if (state != null && state.SelectedServerId == server.Id)
            {
                StoredServer next = null;
                foreach (StoredServer candidate in state.ServersSnapshot())
                {
                    if (candidate.Id != server.Id) { next = candidate; break; }
                }
                body += " " + (next != null
                    ? Strings.F("delete_server_active_next", "name", next.Name)
                    : Strings.Get("delete_server_active_none"));
            }
            body += " " + Strings.Get("delete_b_full");
            BodyText.Text = body;
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = Strings.Get("delete");
            ServerText.TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            ServerText.Text = server.Name;
            // Safe default focused: Enter/Esc both cancel.
            FocusOnLoaded(CancelButton);
        }

        private async void OkButton_Click(object sender, RoutedEventArgs e)
        {
            // One deliberate activation only: a second Enter/click
            // while the disconnect is in flight must not re-enter.
            OkButton.IsEnabled = false;
            CancelButton.IsEnabled = false;
            try
            {
                var connection = AppState.Current.Connection;
                if (connection != null && connection.IsBusy)
                {
                    Toast.ShowErrorKey("server_busy");
                    OkButton.IsEnabled = true;
                    CancelButton.IsEnabled = true;
                    return;
                }
                if (connection != null && connection.IsConnected
                    && connection.CurrentServer != null && connection.CurrentServer.Id == _server.Id)
                {
                    await connection.DisconnectAsync().ConfigureAwait(true);
                    if (connection.IsConnected)
                    {
                        Toast.ShowErrorKey("server_busy");
                        OkButton.IsEnabled = true;
                        CancelButton.IsEnabled = true;
                        return;
                    }
                }
                if (!AppState.Current.RemoveServer(_server.Id))
                {
                    Toast.ShowError(Strings.F("save_fail", "e",
                        AppState.Current.LastSaveError ?? string.Empty));
                    OkButton.IsEnabled = true;
                    CancelButton.IsEnabled = true;
                    return;
                }
                Toast.ShowKey("toast_server_deleted");
                DialogResult = true;
            }
            catch (Exception ex)
            {
                AppState.Current.OnLog("ERROR: server delete failed: " + ex.Message);
                Toast.ShowError(Strings.F("save_fail", "e", ex.Message));
                OkButton.IsEnabled = true;
                CancelButton.IsEnabled = true;
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
