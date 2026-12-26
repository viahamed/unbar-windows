using System;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    public enum MessageDialogResult
    {
        Primary,
        Secondary,
        Cancel
    }

    // Android-style replacement for every native MessageBox: orange
    // (custom accent) frame, two-layer warning icon and the same
    // WarningBox body as inline errors. The safe button is the Enter
    // default and takes focus whenever a secondary/cancel choice is
    // present, matching the old destructive MessageBox defaults.
    public partial class MessageDialog : DialogWindow
    {
        private MessageDialogResult _result = MessageDialogResult.Cancel;

        private MessageDialog(string title, string body, string primaryText,
            string secondaryText, string cancelText)
        {
            InitializeComponent();
            SetTitle(title, TitleText);
            BodyText.Text = body ?? string.Empty;
            PrimaryButton.Content = primaryText;

            if (!string.IsNullOrEmpty(secondaryText))
            {
                SecondaryButton.Content = secondaryText;
                SecondaryButton.Visibility = Visibility.Visible;
                SecondaryButton.IsDefault = true;
                SecondaryButton.IsCancel = string.IsNullOrEmpty(cancelText);
                FocusOnLoaded(SecondaryButton);
            }
            else
            {
                PrimaryButton.IsDefault = true;
                PrimaryButton.IsCancel = true;
                FocusOnLoaded(PrimaryButton);
            }

            if (!string.IsNullOrEmpty(cancelText))
            {
                CancelButton.Content = cancelText;
                CancelButton.Visibility = Visibility.Visible;
            }
        }

        public static MessageDialogResult Show(Window owner, string title, string body,
            string primaryText, string secondaryText = null, string cancelText = null)
        {
            Application app = Application.Current;
            if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                return (MessageDialogResult)app.Dispatcher.Invoke(
                    new Func<MessageDialogResult>(() => Show(owner, title, body,
                        primaryText, secondaryText, cancelText)));
            }

            try
            {
                var dialog = new MessageDialog(title, body, primaryText, secondaryText, cancelText);
                if (owner != null && owner.IsVisible)
                    dialog.Owner = owner;
                else
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.ShowDialog();
                return dialog._result;
            }
            catch (Exception ex)
            {
                // This dialog also carries crash reports: its own
                // failure must never take the app down with it.
                try
                {
                    if (AppState.Current != null)
                        AppState.Current.OnLog("ERROR: message dialog failed: " + ex);
                }
                catch (Exception) { /* logging must not crash either */ }
                return MessageDialogResult.Cancel;
            }
        }

        private void PrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            _result = MessageDialogResult.Primary;
            DialogResult = true;
        }

        private void SecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            _result = MessageDialogResult.Secondary;
            DialogResult = false;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            _result = MessageDialogResult.Cancel;
            DialogResult = false;
        }
    }
}
