using System;
using System.Collections.Generic;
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

    // Strict server identity validation, shared by manual add,
    // import, edit and the duplicate guard. A zone is a strict
    // hostname (labels of letters/digits/hyphens, never starting
    // or ending with a hyphen, no empty labels, no scheme/port/
    // path, not an IP literal); a public key is canonical Base64
    // of exactly 32 bytes. Normalization lower-cases the zone,
    // strips one trailing dot, and re-encodes the key canonically,
    // so the duplicate guard compares identities, not spellings.
    // Nothing here logs or echoes a zone or a key.
    public static class ServerValidation
    {
        public static bool IsStrictHostname(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 253) return false;
            if (value[0] == '.' || value[value.Length - 1] == '.') return false;
            string[] labels = value.Split('.');
            bool allNumeric = true;
            foreach (string label in labels)
            {
                if (label.Length == 0 || label.Length > 63) return false;
                if (label[0] == '-' || label[label.Length - 1] == '-') return false;
                bool labelNumeric = true;
                foreach (char c in label)
                {
                    bool digit = c >= '0' && c <= '9';
                    bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                    if (!digit && !letter && c != '-') return false;
                    if (!digit) labelNumeric = false;
                }
                if (!labelNumeric) allNumeric = false;
            }
            // An all-numeric dotted value is an IP literal (or a
            // malformed one), never a tunnel zone hostname.
            if (allNumeric && labels.Length > 1) return false;
            return true;
        }

        public static bool TryNormalizeZone(string raw, out string zone)
        {
            zone = null;
            string value = (raw ?? string.Empty).Trim();
            if (value.EndsWith(".", StringComparison.Ordinal))
                value = value.Substring(0, value.Length - 1);
            value = value.ToLowerInvariant();
            if (!IsStrictHostname(value)) return false;
            zone = value;
            return true;
        }

        // Canonical Base64 of exactly 32 bytes: 44 characters,
        // standard alphabet, exactly one '=' of padding, and the
        // re-encoding of the decoded bytes identical to the input
        // (rejects URL-safe alphabets, missing padding, embedded
        // whitespace and non-canonical trailing bits).
        public static bool TryCanonicalPubkey(string raw, out string canonical)
        {
            canonical = null;
            string value = (raw ?? string.Empty).Trim();
            if (value.Length != 44 || value[43] != '=' || value[42] == '=') return false;
            foreach (char c in value)
            {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') || c == '+' || c == '/' || c == '=';
                if (!ok) return false;
            }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); }
            catch (FormatException) { return false; }
            if (bytes.Length != 32) return false;
            if (!string.Equals(Convert.ToBase64String(bytes), value,
                    StringComparison.Ordinal))
                return false;
            canonical = value;
            return true;
        }

        // Lenient canonicalization for keys that arrived through
        // import/subscription links (URL-safe alphabet or missing
        // padding accepted there, as before): decode, require 32
        // bytes, re-encode canonically. Manual entry uses the
        // strict TryCanonicalPubkey instead.
        public static bool TryCanonicalizePubkeyLenient(string raw, out string canonical)
        {
            canonical = null;
            string value = (raw ?? string.Empty).Trim()
                .Replace('-', '+').Replace('_', '/');
            if (value.Length == 0) return false;
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c)) return false;
            }
            int pad = (4 - (value.Length % 4)) % 4;
            value = value + new string('=', pad);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); }
            catch (FormatException) { return false; }
            if (bytes.Length != 32) return false;
            canonical = Convert.ToBase64String(bytes);
            return true;
        }

        // The duplicate identity of a server: normalized zone +
        // canonical key. Servers stored by older builds with a
        // non-canonical spelling still match their canonical twin.
        public static string IdentityKey(string zone, string pubkey)
        {
            string normalizedZone;
            if (!TryNormalizeZone(zone, out normalizedZone))
                normalizedZone = (zone ?? string.Empty).Trim().ToLowerInvariant();
            string canonical;
            if (!TryCanonicalizePubkeyLenient(pubkey, out canonical))
                canonical = (pubkey ?? string.Empty).Trim();
            return normalizedZone + "|" + canonical;
        }

        public static bool IsDuplicate(
            IEnumerable<StoredServer> servers, string zone, string pubkey,
            int excludeId = 0)
        {
            if (servers == null) return false;
            string key = IdentityKey(zone, pubkey);
            foreach (StoredServer server in servers)
            {
                if (server == null || server.Id == excludeId) continue;
                if (string.Equals(IdentityKey(server.Zone, server.Pubkey), key,
                        StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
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
            string zone, pubkey;
            if (!ServerValidation.TryNormalizeZone(cfg.Zone, out zone))
                throw new FormatException("zone is not a valid hostname");
            if (!ServerValidation.TryCanonicalizePubkeyLenient(cfg.Pubkey, out pubkey))
                throw new FormatException("pubkey is not base64 of 32 bytes");
            return new ServerConfig
            {
                Name = string.IsNullOrWhiteSpace(cfg.Name) ? zone : cfg.Name.Trim(),
                Zone = zone,
                Pubkey = pubkey,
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
                string k = Unescape(pair.Substring(0, eq));
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    return Unescape(pair.Substring(eq + 1));
            }
            return null;
        }

        // Percent-decoding only (%XX, UTF-8). '+' is left as-is, matching
        // Uri.UnescapeDataString, so base64 pubkeys keep their '+' signs.
        private static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('%') < 0) return s;
            var bytes = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '%' && i + 2 < s.Length)
                {
                    int hi = HexValue(s[i + 1]);
                    int lo = HexValue(s[i + 2]);
                    if (hi >= 0 && lo >= 0)
                    {
                        bytes.Add((byte)((hi << 4) | lo));
                        i += 2;
                        continue;
                    }
                }
                bytes.AddRange(Encoding.UTF8.GetBytes(new[] { c }));
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        // Pasted links may wrap across lines; base64 payloads carry no
        // meaningful whitespace, so it is stripped before decoding.
        private static string StripWhitespace(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        public static ServerConfig Parse(string input)
        {
            string trimmed = (input ?? string.Empty).Trim();
            if (trimmed.Length == 0) throw new FormatException("empty config");

            if (trimmed.StartsWith("unbar://", StringComparison.OrdinalIgnoreCase))
            {
                // Manual parsing, never System.Uri: .NET would read the
                // long base64 payload as a hostname and throw
                // UriFormatException before the config is even looked at.
                // Android's Uri.parse is lenient; .NET is not.
                string rest = trimmed.Substring("unbar://".Length);
                int fi = rest.IndexOf('#');
                if (fi >= 0) rest = rest.Substring(0, fi); // fragment ignored
                string head = rest;
                string query = string.Empty;
                int qi = rest.IndexOf('?');
                if (qi >= 0)
                {
                    head = rest.Substring(0, qi);
                    query = rest.Substring(qi + 1);
                }
                head = head.Trim();

                // Old form: unbar://import?data=<base64> (data= wins
                // whatever the head is).
                string data = QueryValue(query, "data");
                if (!string.IsNullOrEmpty(data))
                {
                    return ParseJsonConfig(DecodeB64Lenient(StripWhitespace(data)));
                }

                // Current form: unbar://<base64 JSON>.
                string payload = StripWhitespace(head);
                if (payload.Length > 0)
                {
                    try
                    {
                        byte[] raw = DecodeB64Lenient(payload);
                        string asText = Encoding.UTF8.GetString(raw).Trim();
                        if (asText.StartsWith("{", StringComparison.Ordinal))
                            return ParseJsonConfig(raw);
                    }
                    catch (FormatException) { /* Not base64 JSON: fall through to legacy. */ }
                    catch (DecoderFallbackException) { /* Not base64 JSON: fall through. */ }
                }

                // Legacy param-style link: unbar://<zone>?pubkey=...
                string zone = QueryValue(query, "zone");
                if (string.IsNullOrEmpty(zone))
                {
                    string host = head;
                    int slash = host.IndexOf('/');
                    if (slash >= 0) host = host.Substring(0, slash);
                    if (host.Length > 0 &&
                        !string.Equals(host, "import", StringComparison.OrdinalIgnoreCase))
                        zone = host;
                }
                string pubkey = QueryValue(query, "pubkey") ?? QueryValue(query, "key");
                if (string.IsNullOrEmpty(zone)) throw new FormatException("missing zone in link");
                if (string.IsNullOrEmpty(pubkey)) throw new FormatException("missing pubkey in link");
                string resolvers = QueryValue(query, "resolvers") ?? string.Empty;
                string mode = QueryValue(query, "resolverMode");
                if (string.IsNullOrEmpty(mode)) mode = "DISCOVERY";
                string country = QueryValue(query, "country");
                if (string.IsNullOrEmpty(country)) country = "IR";
                string name = QueryValue(query, "name");
                string normalizedZone, canonicalKey;
                if (!ServerValidation.TryNormalizeZone(zone, out normalizedZone))
                    throw new FormatException("zone is not a valid hostname");
                if (!ServerValidation.TryCanonicalizePubkeyLenient(pubkey, out canonicalKey))
                    throw new FormatException("pubkey is not base64 of 32 bytes");
                if (string.IsNullOrWhiteSpace(name)) name = normalizedZone;
                return new ServerConfig
                {
                    Name = name.Trim(), Zone = normalizedZone, Pubkey = canonicalKey,
                    ResolverMode = mode.Trim().ToUpperInvariant(),
                    ResolversCsv = resolvers, Country = country
                };
            }

            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                return ParseJsonConfig(Encoding.UTF8.GetBytes(trimmed));
            }

            // Bare base64 payload (pasted text may wrap).
            return ParseJsonConfig(DecodeB64Lenient(StripWhitespace(trimmed)));
        }
    }
}
