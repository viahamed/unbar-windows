using System;

namespace UnbarWindows
{
    // Android ShareManager.telegramLink / socksUri, byte for
    // byte: Telegram's own tg:// SOCKS5 link and the standard
    // socks5:// URI other proxy apps import. When authentication is
    // on, Android puts the username and password in both payloads —
    // that is what makes one scan set the other device up — so the
    // QR is shown only in these dialogs, never logged or saved, and
    // copied only when the user presses Copy. The server is always
    // this computer's LAN address, never 127.0.0.1 (useless on a
    // phone) and never an https link.
    public static class ShareProxyLinks
    {
        public static string TelegramLink(string ip, int port, bool requireAuth,
            string username, string password)
        {
            string link = "tg://socks?server=" + ip + "&port=" + port;
            if (requireAuth)
                link += "&user=" + Uri.EscapeDataString(username ?? string.Empty)
                      + "&pass=" + Uri.EscapeDataString(password ?? string.Empty);
            return link;
        }

        public static string SocksUri(string ip, int port, bool requireAuth,
            string username, string password)
        {
            string uri = "socks5://";
            if (requireAuth)
                uri += Uri.EscapeDataString(username ?? string.Empty) + ":"
                     + Uri.EscapeDataString(password ?? string.Empty) + "@";
            return uri + ip + ":" + port;
        }
    }
}
