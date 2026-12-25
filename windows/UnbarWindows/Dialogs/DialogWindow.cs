using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Dialogs
{
    // Base for every dialog window: the shared shell (accent
    // DialogFrame, DialogWindowStyle in App.xaml) plus the UI
    // language direction, set once here instead of in each
    // dialog's constructor. Each dialog still sets its own
    // localized title and labels after InitializeComponent.
    public abstract class DialogWindow : Window
    {
        protected DialogWindow()
        {
            FlowDirection = Strings.Direction;
        }

        // Window title and the in-dialog title line always carry
        // the same localized text.
        protected void SetTitle(string title, TextBlock titleText)
        {
            Title = title;
            titleText.Text = title;
        }

        // Focus a button when the dialog opens (the safe default
        // on confirm dialogs, the primary on the others).
        protected void FocusOnLoaded(Button button)
        {
            Loaded += (sender, args) => button.Focus();
        }
    }
}
