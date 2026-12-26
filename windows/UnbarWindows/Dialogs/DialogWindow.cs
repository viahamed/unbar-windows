using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace UnbarWindows.Dialogs
{
    // Base for every dialog window: the shared shell (accent
    // DialogFrame in App.xaml) plus the UI language direction,
    // set once here instead of in each dialog's constructor.
    // Each dialog still sets its own localized title, width
    // and labels after InitializeComponent.
    public abstract class DialogWindow : Window
    {
        protected DialogWindow()
        {
            FlowDirection = Strings.Direction;
            // Window shell in code, not a Style resource: the
            // DialogWindowStyle StaticResource threw
            // XamlParseException (Setter.Property null) when the
            // first dialog opened, WPF then dropped the failed
            // deferred resource, and every later dialog failed
            // with "Cannot find resource named
            // 'DialogWindowStyle'" -- no dialog opened at all
            // (beta6 log 2026-12-26: QR, colour picker and
            // Clear logs). Code cannot lose a resource lookup.
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            SetResourceReference(BackgroundProperty, "AppBackground");
            object font = TryFindResource("AppFontFamily");
            if (font is FontFamily) FontFamily = (FontFamily)font;
            FontWeight = FontWeights.Medium;
            // Same text rendering as MainWindow. Set in code, not
            // as style Setters: the Setter form threw
            // XamlParseException when a dialog first opened and
            // closed the app (field log 2026-12-26).
            TextOptions.SetTextFormattingMode(
                this, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(
                this, TextRenderingMode.ClearType);
            TextOptions.SetTextHintingMode(
                this, TextHintingMode.Fixed);
        }

        // Window title and the in-dialog title line always carry
        // the same localized text.
        protected void SetTitle(string title, TextBlock titleText)
        {
            Title = title;
            titleText.Text = title;
        }

        // Open a dialog so a failure inside it (construction,
        // XAML load, ShowDialog) can never close the whole app:
        // log the exception and tell the user, return null like
        // a cancel. Every app dialog opens through here (user QA
        // 2026-12-26: colour picker and Clear logs both closed
        // Unbar instead of opening).
        public static bool? ShowSafe<T>(Func<T> create, out T dialog)
            where T : DialogWindow
        {
            dialog = null;
            try
            {
                dialog = create();
                return dialog.ShowDialog();
            }
            catch (Exception ex)
            {
                dialog = null;
                try
                {
                    if (AppState.Current != null)
                        AppState.Current.OnLog("ERROR: dialog failed: " + ex);
                }
                catch (Exception) { /* logging must not crash either */ }
                try { Toast.ShowErrorKey("dialog_open_fail"); }
                catch (Exception) { /* no window to toast on */ }
                return null;
            }
        }

        // Same guard for the native file dialogs.
        public static bool? ShowFileSafe<T>(Func<T> create, out T dialog)
            where T : CommonDialog
        {
            dialog = null;
            try
            {
                dialog = create();
                return dialog.ShowDialog();
            }
            catch (Exception ex)
            {
                dialog = null;
                try
                {
                    if (AppState.Current != null)
                        AppState.Current.OnLog("ERROR: file dialog failed: " + ex);
                }
                catch (Exception) { /* logging must not crash either */ }
                try { Toast.ShowErrorKey("dialog_open_fail"); }
                catch (Exception) { /* no window to toast on */ }
                return null;
            }
        }

        // Focus a button when the dialog opens (the safe default
        // on confirm dialogs, the primary on the others).
        protected void FocusOnLoaded(Button button)
        {
            Loaded += (sender, args) => button.Focus();
        }
    }
}
