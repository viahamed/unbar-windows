using System.Windows;

namespace UnbarWindows.Dialogs
{
    // Generic localized confirm (title + body + OK/Cancel wording),
    // e.g. "Restore backup?" with Restore/Cancel buttons instead of
    // the OS MessageBox's OK/Cancel. Cancel is the safe default:
    // Enter and Esc both cancel.
    public partial class ConfirmDialog : DialogWindow
    {
        public ConfirmDialog(string title, string body, string okText)
        {
            InitializeComponent();
            SetTitle(title, TitleText);
            BodyText.Text = body;
            CancelButton.Content = Strings.Get("cancel");
            OkButton.Content = okText;
            FocusOnLoaded(CancelButton);
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
