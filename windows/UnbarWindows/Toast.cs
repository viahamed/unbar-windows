using System;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows
{
    // Toast (design proposal 9): short success/info feedback —
    // copied, saved, refreshed — as a floating pill at the bottom
    // of the main window instead of a modal MessageBox the user
    // must dismiss. The host lives in MainWindow.xaml, never
    // takes clicks (IsHitTestVisible=False) and auto-dismisses
    // after about 2.5 s; a new toast replaces the current one and
    // restarts the timer, so rapid copies never queue up stale
    // messages. Field errors do NOT come here (they are inline
    // under their field), and real/serious errors stay modal or
    // in their persistent status line — see the audit note in
    // MainWindow.ShowToast. Safe to call from any thread and
    // while a modal dialog is open (the toast renders on the
    // owner window, below the dialog).
    public static class Toast
    {
        public static void Show(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            Application app = Application.Current;
            if (app == null) return;
            var window = app.MainWindow as MainWindow;
            if (window == null) return;
            if (window.Dispatcher.CheckAccess())
                window.ShowToast(message);
            else
                window.Dispatcher.BeginInvoke(new Action(() => window.ShowToast(message)));
        }

        // Show a localized string by key (Strings.Get), for the
        // common one-line successes.
        public static void ShowKey(string key)
        {
            Show(Strings.Get(key));
        }
    }

    // Inline field error (design proposal 9): the message sits
    // under its field (orange bold, like the Add/Import dialog
    // errors) instead of a modal the user must dismiss before
    // fixing the value. Show on a failed save/validate, Clear as
    // soon as the user edits the field again. The TextBlock
    // carries AutomationProperties.LiveSetting="Assertive" in
    // XAML so a screen reader announces it.
    public static class InlineError
    {
        public static void Show(TextBlock target, string message)
        {
            if (target == null) return;
            target.Text = message ?? string.Empty;
            target.Visibility = Visibility.Visible;
        }

        public static void Clear(TextBlock target)
        {
            if (target == null) return;
            target.Text = string.Empty;
            target.Visibility = Visibility.Collapsed;
        }
    }
}
