using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace UnbarWindows.Dialogs
{
    // Android ShareProxyDialog: connect another device to the
    // shared proxy — a Telegram QR (tg:// link), a SOCKS5 QR
    // (socks5:// URI for v2rayNG/NekoBox/Shadowrocket), or the plain
    // values to type by hand. Payloads come from ShareProxyLinks
    // (Android's exact format, credentials included while auth is
    // on); they are shown only here, copied only on Copy, and never
    // logged or saved. The payload text itself is not printed under
    // the QR — the code is the carrier.
    public partial class ShareProxyDialog : DialogWindow
    {
        private readonly string _ip;
        private readonly int _port;
        private readonly bool _requireAuth;
        private readonly string _username;
        private readonly string _password;
        private string _tab = "telegram";

        public ShareProxyDialog(string ip, int port, bool requireAuth,
            string username, string password)
        {
            InitializeComponent();
            _ip = ip;
            _port = port;
            _requireAuth = requireAuth;
            _username = username ?? string.Empty;
            _password = password ?? string.Empty;
            Title = "Unbar — " + Strings.Get("share_qr_title");
            TitleText.Text = Strings.Get("share_qr_title");
            TelegramChip.Content = Strings.Get("share_qr_telegram");
            SocksChip.Content = Strings.Get("share_qr_socks");
            ManualChip.Content = Strings.Get("share_qr_manual");
            TypeLabel.Text = Strings.Get("share_manual_type");
            ServerLabel.Text = Strings.Get("share_manual_server");
            PortLabel.Text = Strings.Get("share_port");
            UserLabel.Text = Strings.Get("share_username");
            PassLabel.Text = Strings.Get("share_password");
            ServerValue.Text = _ip;
            PortValue.Text = _port.ToString(CultureInfo.InvariantCulture);
            UserValue.Text = _username;
            PassValue.Text = _password;
            UserRow.Visibility = _requireAuth ? Visibility.Visible : Visibility.Collapsed;
            PassRow.Visibility = _requireAuth ? Visibility.Visible : Visibility.Collapsed;
            ManualNoteText.Text = Strings.Get("share_manual_note");
            CloseButton.Content = Strings.Get("close");
            CopyButton.Content = Strings.Get("copy");
            A11y.Label(CloseButton, Strings.Get("close"));
            A11y.Label(CopyButton, Strings.Get("copy"));
            ShowTab("telegram");
            FocusOnLoaded(CloseButton);
        }

        private string Payload
        {
            get
            {
                return _tab == "socks"
                    ? ShareProxyLinks.SocksUri(_ip, _port, _requireAuth, _username, _password)
                    : ShareProxyLinks.TelegramLink(_ip, _port, _requireAuth, _username, _password);
            }
        }

        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            var chip = sender as Button;
            ShowTab(chip != null ? chip.Tag as string : "telegram");
        }

        private void ShowTab(string tab)
        {
            _tab = tab == "socks" || tab == "manual" ? tab : "telegram";
            // The dialog is multi-purpose, so its title follows the
            // selected tab: only the Telegram tab is Telegram-specific
            // and carries the same title as Proxy mode's button.
            string title = _tab == "telegram"
                ? Strings.Get("tgproxy_set")
                : _tab == "socks"
                    ? Strings.Get("share_qr_title") + " — SOCKS5"
                    : Strings.Get("share_qr_title");
            Title = "Unbar — " + title;
            TitleText.Text = title;
            ChipPaint.Accent(TelegramChip, _tab == "telegram", false);
            ChipPaint.Accent(SocksChip, _tab == "socks", false);
            ChipPaint.Accent(ManualChip, _tab == "manual", false);
            CopyButton.Content = Strings.Get("copy");
            bool manual = _tab == "manual";
            ManualPanel.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            QrPanel.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
            if (manual) return;
            QrNoteText.Text = Strings.Get(_tab == "socks"
                ? "share_qr_socks_note" : "tgproxy_qr_note");
            try
            {
                bool[,] modules = QrCode.Encode(Payload);
                int scale = Math.Max(2, 210 / (modules.GetLength(0) + 8));
                QrImage.Source = QrCode.ToBitmap(modules, scale);
                QrImage.Visibility = Visibility.Visible;
            }
            catch (Exception)
            {
                // A payload too long for the encoder keeps the manual
                // tab and Copy; it never breaks the dialog.
                QrImage.Source = null;
                QrImage.Visibility = Visibility.Collapsed;
            }
        }


        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            string text = _tab == "manual" ? ManualText() : Payload;
            if (ClipboardSafe.TryCopy(text))
                CopyButton.Content = "✓ " + Strings.Get("copy");
        }

        private string ManualText()
        {
            string text = Strings.Get("share_manual_type") + ": SOCKS5 / HTTP\n"
                + Strings.Get("share_manual_server") + ": " + _ip + "\n"
                + Strings.Get("share_port") + ": "
                + _port.ToString(CultureInfo.InvariantCulture);
            if (_requireAuth)
                text += "\n" + Strings.Get("share_username") + ": " + _username
                      + "\n" + Strings.Get("share_password") + ": " + _password;
            return text;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
