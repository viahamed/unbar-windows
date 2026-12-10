using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace UnbarWindows
{
    // Parses an unbar:// server link (or plain JSON / bare base64 config)
    // into the fields the control API's /v1/connect needs. Mirrors the
    // Android ConfigShareCodec.importFromString rules and the Go test
    // harness's parseLink (~/workspace/unbar-core-test/main.go).
    //
    // Accepted forms:
    //   unbar://<base64 JSON>            (data= query param also accepted)
    //   unbar://<zone>?pubkey=<base64>   (legacy param style)
    //   { ...json... }                    (plain JSON)
    //   <base64 JSON>                    (bare base64 payload)
    // JSON fields: v, name, zone, pubkey, resolverMode, resolvers[], country.
    // The link itself is never stored by this class and never logged.
    public sealed class ServerConfig
    {
        public string Name { get; set; }
        public string Zone { get; set; }
        public string Pubkey { get; set; }
        public string ResolverMode { get; set; } // DISCOVERY | BUILTIN | CUSTOM
        public string ResolversCsv { get; set; } // Comma-separated (CUSTOM mode).
        public string Country { get; set; }
    }

    public static class ServerLink
    {
        [DataContract]
        private sealed class ExportedConfig
        {
            [DataMember(Name = "v")] public int V { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "zone")] public string Zone { get; set; }
            [DataMember(Name = "pubkey")] public string Pubkey { get; set; }
            [DataMember(Name = "resolverMode")] public string ResolverMode { get; set; }
            [DataMember(Name = "resolvers")] public string[] Resolvers { get; set; }
            [DataMember(Name = "country")] public string Country { get; set; }
        }

        // Base64 with lenient decoding: URL-safe alphabet, missing padding,
        // and the standard alphabet are all accepted (like the Go harness,
        // which tries RawURLEncoding, URLEncoding, RawStdEncoding, StdEncoding).
        private static byte[] DecodeB64Lenient(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) throw new FormatException("empty base64");
            string t = s.Trim().Replace('-', '+').Replace('_', '/');
            int pad = (4 - (t.Length % 4)) % 4;
            t = t + new string('=', pad);
            return Convert.FromBase64String(t);
        }

        private static ServerConfig ParseJsonConfig(byte[] data)
        {
            var serializer = new DataContractJsonSerializer(typeof(ExportedConfig));
            ExportedConfig cfg;
            using (var stream = new MemoryStream(data))
            {
                cfg = (ExportedConfig)serializer.ReadObject(stream);
            }
            if (cfg == null) throw new FormatException("empty config");
            if (string.IsNullOrWhiteSpace(cfg.Zone)) throw new FormatException("zone is empty");
            if (string.IsNullOrWhiteSpace(cfg.Pubkey)) throw new FormatException("pubkey is empty");
            return new ServerConfig
            {
                Name = string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Zone : cfg.Name,
                Zone = cfg.Zone.Trim(),
                Pubkey = cfg.Pubkey.Trim(),
                ResolverMode = string.IsNullOrWhiteSpace(cfg.ResolverMode) ? "DISCOVERY" : cfg.ResolverMode.Trim().ToUpperInvariant(),
                ResolversCsv = cfg.Resolvers == null ? string.Empty : string.Join(",", cfg.Resolvers),
                Country = string.IsNullOrWhiteSpace(cfg.Country) ? "IR" : cfg.Country.Trim()
            };
        }

        private static string QueryValue(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            string q = query.TrimStart('?');
            foreach (string pair in q.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq < 0) continue;
                string k = Uri.UnescapeDataString(pair.Substring(0, eq));
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            return null;
        }

        public static ServerConfig Parse(string input)
        {
            string trimmed = (input ?? string.Empty).Trim();
            if (trimmed.Length == 0) throw new FormatException("empty config");

            if (trimmed.StartsWith("unbar://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(trimmed);
                string data = QueryValue(uri.Query, "data");
                if (!string.IsNullOrEmpty(data))
                {
                    return ParseJsonConfig(DecodeB64Lenient(data));
                }
                string afterScheme = trimmed.Substring(trimmed.IndexOf("://", StringComparison.Ordinal) + 3);
                int qi = afterScheme.IndexOf('?');
                if (qi >= 0) afterScheme = afterScheme.Substring(0, qi);
                afterScheme = afterScheme.Trim();
                if (afterScheme.Length > 0)
                {
                    try
                    {
                        byte[] raw = DecodeB64Lenient(afterScheme);
                        string asText = Encoding.UTF8.GetString(raw).Trim();
                        if (asText.StartsWith("{", StringComparison.Ordinal))
                            return ParseJsonConfig(raw);
                    }
                    catch (FormatException) { /* Not base64 JSON: fall through to legacy. */ }
                    catch (DecoderFallbackException) { /* Not base64 JSON: fall through. */ }
                }
                // Legacy param-style link: unbar://<zone>?pubkey=...
                string zone = QueryValue(uri.Query, "zone");
                if (string.IsNullOrEmpty(zone) && !string.IsNullOrEmpty(uri.Host) &&
                    !string.Equals(uri.Host, "import", StringComparison.OrdinalIgnoreCase))
                    zone = uri.Host;
                string pubkey = QueryValue(uri.Query, "pubkey") ?? QueryValue(uri.Query, "key");
                if (string.IsNullOrEmpty(zone)) throw new FormatException("missing zone in link");
                if (string.IsNullOrEmpty(pubkey)) throw new FormatException("missing pubkey in link");
                string resolvers = QueryValue(uri.Query, "resolvers") ?? string.Empty;
                string mode = QueryValue(uri.Query, "resolverMode");
                if (string.IsNullOrEmpty(mode)) mode = "DISCOVERY";
                string country = QueryValue(uri.Query, "country");
                if (string.IsNullOrEmpty(country)) country = "IR";
                string name = QueryValue(uri.Query, "name");
                if (string.IsNullOrEmpty(name)) name = zone;
                return new ServerConfig
                {
                    Name = name, Zone = zone, Pubkey = pubkey,
                    ResolverMode = mode.Trim().ToUpperInvariant(),
                    ResolversCsv = resolvers, Country = country
                };
            }

            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                return ParseJsonConfig(Encoding.UTF8.GetBytes(trimmed));
            }

            return ParseJsonConfig(DecodeB64Lenient(trimmed));
        }
    }
}
