using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Subscription fetch: the UI fetches the subscription URL itself
    // over HTTPS, bypassing the system proxy settings. When the
    // tunnel is connected the fetch goes through the local HTTP
    // proxy (the tunnel) first — the subscription host may be
    // unreachable directly, which is exactly when the user is
    // connected and needs the refresh — with a direct fallback.
    // Disconnected, it fetches directly. Only https:// URLs are
    // accepted. Proxy credentials are used internally only and
    // never logged.
    // The response is a JSON array of config objects (what the server
    // generates), a single config object, or a list of unbar:// links
    // (one per line); each entry is parsed with ServerLink.Parse and
    // returned as a ServerConfig. Nothing is applied automatically:
    // the caller (AppState) decides what to accept, exactly like
    // Android's SubscriptionFetcher + MainViewModel split.
    public static class SubscriptionClient
    {
        public sealed class FetchResult
        {
            public List<ServerConfig> Configs { get; set; }
            // Entries that could not be parsed at all.
            public int Skipped { get; set; }
        }

        private static HttpClient MakeClient(string proxyUser, string proxyPass, int proxyPort)
        {
            // TLS 1.2 is enabled in App.xaml.cs (AppContext switches).
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            if (proxyPort > 0)
            {
                // Through the tunnel via the local HTTP proxy. The
                // system proxy settings are never consulted.
                var proxy = new WebProxy("http://127.0.0.1:" + proxyPort);
                if (!string.IsNullOrEmpty(proxyUser))
                    proxy.Credentials = new NetworkCredential(proxyUser, proxyPass ?? string.Empty);
                handler.UseProxy = true;
                handler.Proxy = proxy;
            }
            else
            {
                handler.UseProxy = false;
            }
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UpdateChecker.UserAgent);
            return client;
        }

        public static bool IsValidSubscriptionUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            return string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(uri.Host);
        }

        // Fetch + parse. Duplicate handling against the stored
        // servers is the caller's job (Android parity); unparsable
        // entries are counted, never logged (they may hold a key).
        // proxyPort > 0 (tunnel connected): try the tunnel first,
        // then direct. proxyPort == 0: direct only. The route that
        // succeeded is reported via the optional callback (host-only
        // logging stays with the caller).
        public static async Task<FetchResult> FetchAsync(string url,
            int proxyPort = 0, string proxyUser = null, string proxyPass = null,
            Action<string> routeLog = null)
        {
            if (!IsValidSubscriptionUrl(url))
                throw new ArgumentException("Subscription URL must be https:// with a host.", nameof(url));

            string body = null;
            Exception lastError = null;
            if (proxyPort > 0)
            {
                try
                {
                    using (HttpClient client = MakeClient(proxyUser, proxyPass, proxyPort))
                    {
                        body = await client.GetStringAsync(url.Trim()).ConfigureAwait(false);
                    }
                    if (routeLog != null) routeLog("tunnel");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    body = null;
                }
            }
            if (body == null)
            {
                try
                {
                    using (HttpClient client = MakeClient(null, null, 0))
                    {
                        body = await client.GetStringAsync(url.Trim()).ConfigureAwait(false);
                    }
                    if (routeLog != null) routeLog(proxyPort > 0 ? "direct (tunnel failed)" : "direct");
                }
                catch (Exception ex)
                {
                    // Prefer the tunnel error when connected: it is
                    // the route the user expected to work.
                    throw DescribeFetchError(lastError ?? ex);
                }
            }

            return ParseBody(body);
        }

        // Parse a subscription body fetched elsewhere (the core's
        // through-tunnel fetch). Same entry rules as FetchAsync.
        public static FetchResult ParseBody(string body)
        {
            var result = new FetchResult
            {
                Configs = new List<ServerConfig>(),
                Skipped = 0
            };
            foreach (string entry in ExtractEntries(body))
            {
                string trimmed = entry.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    result.Configs.Add(ServerLink.Parse(trimmed));
                }
                catch (Exception)
                {
                    // One bad entry must not kill the whole subscription.
                    result.Skipped++;
                }
            }
            return result;
        }

        // HttpClient.Timeout surfaces as TaskCanceledException
        // ("A task was canceled" in every field log), which reads
        // like the user cancelled. Name it as the timeout it is,
        // and keep the inner reason of a request failure.
        private static Exception DescribeFetchError(Exception ex)
        {
            if (ex is TaskCanceledException || ex is OperationCanceledException)
                return new TimeoutException(
                    "subscription fetch timed out after 20 seconds", ex);
            var http = ex as HttpRequestException;
            if (http != null && http.InnerException != null)
                return new HttpRequestException(
                    http.Message + " (" + http.InnerException.Message + ")", ex);
            return ex;
        }

        // Entry extraction mirrors Android SubscriptionFetcher.parseBody:
        // [ {...}, {...} ] JSON array of config objects
        // {... } single config object
        // unbar://... one link per line (# comments skipped)
        // A JSON array may also hold link strings; those are unquoted
        // and parsed as links. Anything else is handed to
        // ServerLink.Parse, which rejects it and counts as an error.
        private static IEnumerable<string> ExtractEntries(string body)
        {
            string trimmed = (body ?? string.Empty).Trim();
            if (trimmed.StartsWith("\uFEFF", StringComparison.Ordinal))
                trimmed = trimmed.Substring(1).TrimStart();

            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                var entries = new List<string>();
                foreach (string element in SplitJsonArray(trimmed))
                {
                    string e = element.Trim();
                    if (e.Length == 0) continue;
                    if (e.StartsWith("\"", StringComparison.Ordinal))
                        entries.Add(UnquoteJsonString(e));
                    else
                        entries.Add(e);
                }
                return entries;
            }
            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                return new List<string> { trimmed };
            }
            var lines = new List<string>();
            foreach (string raw in trimmed.Split(new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 ||
                    line.StartsWith("#", StringComparison.Ordinal)) continue;
                lines.Add(line);
            }
            return lines;
        }

        // Splits a JSON array's top-level elements, respecting nested
        // braces/brackets, strings and backslash escapes. Malformed
        // input yields whatever could be split; Parse rejects junk.
        private static IEnumerable<string> SplitJsonArray(string json)
        {
            var elements = new List<string>();
            int depth = 0;
            bool inString = false;
            bool escaped = false;
            int start = -1;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"')
                {
                    inString = true;
                    if (depth == 1 && start < 0) start = i;
                    continue;
                }
                if (c == '[' || c == '{')
                {
                    depth++;
                    if (depth == 2 && start < 0) start = i;
                    continue;
                }
                if (c == ']' || c == '}')
                {
                    depth--;
                    if (depth == 1 && start >= 0)
                    {
                        elements.Add(json.Substring(start, i - start + 1));
                        start = -1;
                    }
                    else if (depth == 0 && start >= 0)
                    {
                        // Scalar/string element before the closing bracket.
                        elements.Add(json.Substring(start, i - start));
                        start = -1;
                    }
                    continue;
                }
                if (c == ',' && depth == 1 && start >= 0)
                {
                    elements.Add(json.Substring(start, i - start));
                    start = -1;
                    continue;
                }
                if (depth == 1 && start < 0 && c != ',' &&
                    !char.IsWhiteSpace(c))
                    start = i;
            }
            return elements;
        }

        // Removes the surrounding quotes of a JSON string element and
        // resolves its backslash escapes.
        private static string UnquoteJsonString(string s)
        {
            if (s.Length < 2 || s[0] != '"' || s[s.Length - 1] != '"')
                return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 1; i < s.Length - 1; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length - 1)
                {
                    sb.Append(c);
                    continue;
                }
                char e = s[++i];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        int code;
                        if (i + 4 < s.Length - 1 &&
                            int.TryParse(s.Substring(i + 1, 4),
                                System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out code))
                        {
                            sb.Append((char)code);
                            i += 4;
                        }
                        else
                        {
                            sb.Append('u');
                        }
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }
    }
}
