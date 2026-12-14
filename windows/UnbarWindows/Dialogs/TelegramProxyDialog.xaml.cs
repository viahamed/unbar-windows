using System;
using System.Windows;

namespace UnbarWindows.Dialogs
{
    // Set Telegram proxy confirmation (replaces the MessageBox so it
    // can carry a QR code): Yes opens Telegram Desktop with the
    // 127.0.0.1 tg:// link (handled by the caller), Add manually
    // shows the manual steps for the signed-in instance instead,
    // and a warning about a logged-out instance opening is always
    // shown first (with a mismatch line when the running
    // Telegram.exe differs from the registered tg:// handler).
    // The QR encodes
    // the same standard link with the machine's LAN IP so a phone on
    // the same Wi-Fi can scan and add the proxy. The QR contains the
    // proxy credentials by the user's explicit order; it is shown
    // only here and never logged, copied, or saved. When LAN is off
    // or no LAN address exists, a note explains instead of showing a
    // QR that could not work from a phone.
    public partial class TelegramProxyDialog : Window
    {
        public enum Choice { None, Open, Manual }

        public Choice ResultChoice { get; private set; }

        // qrLink: the LAN tg:// link to encode, or null when no QR
        // can work (LAN off / no LAN address).
        public TelegramProxyDialog(string port, string qrLink, bool handlerMismatch = false)
        {
            InitializeComponent();
            FlowDirection = Strings.Direction;
            Title = "Unbar — " + Strings.Get("tgproxy_set");
            TitleText.Text = Strings.Get("tgproxy_set");
            BodyText.Text = Strings.F("tgproxy_confirm", "port", port);
            NoButton.Content = Strings.Get("tgproxy_no");
            YesButton.Content = Strings.Get("tgproxy_yes");
            ManualButton.Content = Strings.Get("tgproxy_manual");
            WarningText.Text = Strings.Get("tgproxy_warning");
            if (handlerMismatch)
            {
                MismatchText.Text = Strings.Get("tgproxy_mismatch");
                MismatchText.Visibility = Visibility.Visible;
            }

            bool shown = false;
            if (!string.IsNullOrEmpty(qrLink))
            {
                try
                {
                    bool[,] modules = QrCode.Encode(qrLink);
                    int scale = Math.Max(2, 200 / (modules.GetLength(0) + 8));
                    QrImage.Source = QrCode.ToBitmap(modules, scale);
                    QrNoteText.Text = Strings.Get("tgproxy_qr_note");
                    QrPanel.Visibility = Visibility.Visible;
                    shown = true;
                }
                catch (Exception)
                {
                    // Encoding must never break the desktop flow; fall
                    // through to the note.
                }
            }
            // Safe default focused: Enter/Esc both answer No.
            Loaded += (sender, args) => NoButton.Focus();
            if (!shown)
            {
                LanOffNoteText.Text = Strings.Get("tgproxy_qr_lan_off");
                LanOffNoteText.Visibility = Visibility.Visible;
            }
        }

        private void YesButton_Click(object sender, RoutedEventArgs e)
        {
            ResultChoice = Choice.Open;
            DialogResult = true;
        }

        private void ManualButton_Click(object sender, RoutedEventArgs e)
        {
            ResultChoice = Choice.Manual;
            DialogResult = true;
        }

        private void NoButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
