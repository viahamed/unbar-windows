using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Subscription fetch (review doc decision 14): the UI fetches the
    // subscription URL itself over HTTPS, bypassing the system proxy
    // (the subscription host is reached directly, never through the
    // tunnel or the local proxy). Only https:// URLs are accepted.
    // The response is a JSON array of config objects (what the server
    // generates), a single config object, or a list of unbar:// links
    // (one per line); each entry is parsed with ServerLink.Parse and
    // returned as a StoredServer. Nothing is applied automatically:
    // the caller decides what to add/replace.
    public static class SubscriptionClient
    {
        public sealed class FetchResult
        {
            public List<StoredServer> Servers { get; set; }
            public int Added { get; set; }
            public int Updated { get; set; }
            public List<string> Errors { get; set; }
        }

        private static HttpClient DirectClient()
        {
            // NoProxy: bypass the system proxy entirely (decision 14).
            // TLS 1.2 is enabled in App.xaml.cs (AppContext switches).
            var handler = new HttpClientHandler
            {
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("UnbarWindows/1.0.5");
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

        // Fetch + parse. `existing` is used to classify each server as
        // added vs updated (matched by zone + pubkey) and to assign ids.
        public static async Task<FetchResult> FetchAsync(string url, List<StoredServer> existing)
        {
            if (!IsValidSubscriptionUrl(url))
                throw new ArgumentException("Subscription URL must be https:// with a host.", nameof(url));

            string body;
            using (HttpClient client = DirectClient())
            {
                body = await client.GetStringAsync(url.Trim()).ConfigureAwait(false);
            }

            var result = new FetchResult
            {
                Servers = new List<StoredServer>(),
                Errors = new List<string>()
            };
            int nextId = ServerStore.NextId(existing);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existing != null)
            {
                foreach (var s in existing) seen.Add(s.Zone + "|" + s.Pubkey);
            }

            foreach (string entry in ExtractEntries(body))
            {
                string trimmed = entry.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    ServerConfig cfg = ServerLink.Parse(trimmed);
                    var stored = StoredServer.FromConfig(cfg, nextId, true, url.Trim());
                    bool isUpdate = seen.Contains(cfg.Zone + "|" + cfg.Pubkey);
                    if (isUpdate) result.Updated++;
                    else { result.Added++; nextId++; }
                    result.Servers.Add(stored);
                }
                catch (Exception ex)
                {
                    // One bad entry must not kill the whole subscription.
                    // The entry itself is never logged (it may hold a key).
                    result.Errors.Add("Could not parse one subscription entry: " + ex.Message);
                }
            }
            return result;
        }

        // Entry extraction mirrors Android SubscriptionFetcher.parseBody:
        //   [ {...}, {...} ]  JSON array of config objects
        //   { ... }           single config object
        //   unbar://...       one link per line (# comments skipped)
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
