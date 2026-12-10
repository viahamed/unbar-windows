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
    // The response is a list of unbar:// links (one per line) or a JSON
    // array of link strings; each link is parsed with ServerLink.Parse
    // and returned as a StoredServer. Nothing is applied automatically:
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

            foreach (string line in SplitLinks(body))
            {
                string trimmed = line.Trim();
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
                    // One bad line must not kill the whole subscription.
                    // The line itself is never logged (it may hold a key).
                    result.Errors.Add("Could not parse one subscription entry: " + ex.Message);
                }
            }
            return result;
        }

        // The body is either one link per line, or a JSON array of links.
        private static IEnumerable<string> SplitLinks(string body)
        {
            string trimmed = (body ?? string.Empty).Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                // JSON array of strings. Parsed leniently: split on quotes.
                var links = new List<string>();
                bool inString = false;
                var cur = new StringBuilder();
                for (int i = 0; i < trimmed.Length; i++)
                {
                    char c = trimmed[i];
                    if (c == '"' && (i == 0 || trimmed[i - 1] != '\\'))
                    {
                        if (inString) { links.Add(cur.ToString()); cur.Clear(); }
                        inString = !inString;
                    }
                    else if (inString) cur.Append(c);
                }
                return links;
            }
            return trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
