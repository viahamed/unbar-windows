using System.Text.RegularExpressions;

namespace UnbarWindows
{
    // Export scrubbing for log Share/Copy/Export (Android 1.1.0
    // LogScrub, same rules): subscription and config links,
    // Telegram proxy links, URL paths/queries (the secret part of
    // a subscription link), credentials, Authorization headers,
    // e-mail addresses and long base64/base64url keys (incl.
    // JWTs) never leave the computer. Hosts, zones, resolver and
    // server IPs stay: they are what makes a report useful.
    public static class LogScrub
    {
        private static readonly Regex ConfigLink =
            new Regex(@"(?i)\bunbar://\S+");
        private static readonly Regex TelegramLink =
            new Regex(@"(?i)\btg://\S+");
        private static readonly Regex ProxyUrl =
            new Regex(@"(?i)\b(socks5|socks)://\S+");
        private static readonly Regex Url = new Regex(
            @"(?i)\b(https?)://([^/\s?#@]+@)?(\[[^\]\s]+\]|[^/\s?#:@]+)(:\d+)?([/?#]\S*)?");
        private static readonly Regex Authorization = new Regex(
            @"(?i)\b((?:proxy-)?authorization)(?:\s*[:=]\s*(?:(?:basic|bearer|digest|token)\s+)?\S+|\s+(?:basic|bearer|digest|token)\s+\S+)");
        private static readonly Regex Bearer =
            new Regex(@"(?i)\b(bearer)\s+[A-Za-z0-9._~+/=-]{8,}");
        private static readonly Regex Credential = new Regex(
            @"(?i)[""']?\b(password|passwd|pass|token|secret|api[-_]?key|public[-_]?key|key)\b[""']?\s*[:=]\s*(?:""[^""]*""|'[^']*'|[^\s,}]+)");
        private static readonly Regex AnyLink = new Regex(
            @"(?i)\b(?!https?://)([a-z][a-z0-9+.-]{1,15})://(?!\[redacted\])\S+");
        private static readonly Regex SchemelessPath = new Regex(
            @"(?i)(?<![\w/:.@-])((?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,})(:\d+)?/(?!\[redacted\])[^\s]+");
        private static readonly Regex Email =
            new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}");
        private static readonly Regex Jwt =
            new Regex(@"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b");
        private static readonly Regex LongBase64 =
            new Regex(@"\b[A-Za-z0-9+/_-]{40,}={0,2}\b");

        public static string ScrubForExport(string message)
        {
            if (string.IsNullOrEmpty(message)) return message ?? string.Empty;
            string result = ConfigLink.Replace(message, "unbar://[redacted]");
            result = TelegramLink.Replace(result, "tg://[redacted]");
            result = ProxyUrl.Replace(result,
                m => m.Groups[1].Value.ToLowerInvariant() + "://[redacted]");
            result = Url.Replace(result, m =>
            {
                string scheme = m.Groups[1].Value.ToLowerInvariant();
                string host = m.Groups[3].Value;
                string port = m.Groups[4].Value;
                string suffix = m.Groups[5].Value;
                return suffix.Length == 0 || suffix == "/"
                    ? scheme + "://" + host + port
                    : scheme + "://" + host + port + "/[redacted]";
            });
            result = AnyLink.Replace(result,
                m => m.Groups[1].Value.ToLowerInvariant() + "://[redacted]");
            result = SchemelessPath.Replace(result,
                m => m.Groups[1].Value + m.Groups[2].Value + "/[redacted]");
            result = Authorization.Replace(result,
                m => m.Groups[1].Value + ": [redacted]");
            result = Bearer.Replace(result,
                m => m.Groups[1].Value + " [redacted]");
            result = Credential.Replace(result,
                m => m.Groups[1].Value + "=[redacted]");
            result = Email.Replace(result, "[redacted]");
            result = Jwt.Replace(result, "[redacted]");
            result = LongBase64.Replace(result, "[redacted]");
            return result;
        }
    }
}
