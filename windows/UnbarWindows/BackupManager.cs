using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace UnbarWindows
{
    // Full backup & restore (Settings → Backup), Android parity.
    // The file format is Android's BackupManager.kt, field for field, so
    // a backup moves between Windows and Android in both directions:
    //
    // { "format": "unbar-backup", "schema": 1,
    // "appVersionCode": 0, "appVersionName": "...", "createdAtMs":...,
    // "servers": [ { "name", "zone", "pubkey", "subscriptionUrl"? } ],
    // "subscriptions": [ { "url", "lastUpdatedMs"? } ],
    // "activeServer": { "zone", "pubkey" }?,
    // "settings": { <Android DataStore key names> } }
    //
    // Settings use Android's key names and types (only the keys whose
    // value is not the default are written, like Android writes only
    // what the user changed). Windows-only settings travel as extra
    // "windows_*" keys, which Android ignores (it reads only the keys
    // it knows). Never in the file: the proxy password, the scan pools
    // (rescan after a restore), per-network settings, logs, history,
    // usage.
    //
    // Restore: settings are replaced (a key absent from the file goes
    // back to its default); servers and subscriptions are merged — a
    // server with the same zone + key, or a subscription with the same
    // URL, is skipped. The selected server follows the file by zone +
    // key.
    public static class BackupManager
    {
        public const string Format = "unbar-backup";
        public const int Schema = 1;
        public const int MaxBytes = 2 * 1024 * 1024;
        private const int MaxServers = 5000;
        private const int MaxSubscriptions = 500;
        private const int MaxName = 100;
        private const int MaxUrl = 4096;

        private static readonly Regex ZoneRegex = new Regex(
            @"^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$");

        public enum InvalidReason { None, TooLarge, Malformed, NewerSchema, ReadFailed }

        public sealed class BackupServer
        {
            public string Name;
            public string Zone;
            public string Pubkey;
            public string SubscriptionUrl;
        }

        public sealed class BackupSubscription
        {
            public string Url;
            public long? LastUpdatedMs;
        }

        public sealed class Backup
        {
            public string AppVersionName = string.Empty;
            public long CreatedAtMs;
            public List<BackupServer> Servers = new List<BackupServer>();
            public List<BackupSubscription> Subscriptions = new List<BackupSubscription>();
            public string ActiveZone;
            public string ActivePubkey;
            public Dictionary<string, object> Settings = new Dictionary<string, object>();
        }

        public sealed class Preview
        {
            public Backup Backup;
            public int Servers;
            public int Subscriptions;
            public int CustomResolvers;
            public int ImportedResolvers;
            public int BypassDomains;
        }

        public sealed class RestoreResult
        {
            public int ServersAdded;
            public int ServersSkipped;
            public int SubscriptionsAdded;
            public int SubscriptionsSkipped;
            // Custom bypass entries left out of the restore (invalid,
            // or past the core's 512-entry cap).
            public int BypassDropped;
        }

        public static string DefaultFileName()
        {
            return "unbar-backup-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json";
        }

        private static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxBytes * 2, RecursionLimit = 32 };
        }

        private static long NowMs()
        {
            return (DateTime.UtcNow.Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
        }

        private static long TicksToMs(long ticks)
        {
            return ticks <= 0 ? 0 : (ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
        }

        private static long MsToTicks(long ms)
        {
            return ms <= 0 ? 0 : ms * TimeSpan.TicksPerMillisecond + 621355968000000000L;
        }

        // ---- Backup ----

        public static string BuildJson(AppState state)
        {
            List<StoredServer> servers = state.ServersSnapshot();
            List<StoredSubscription> subs = state.SubscriptionsSnapshot();
            var urlById = new Dictionary<int, string>();
            foreach (StoredSubscription s in subs) urlById[s.Id] = s.Url;

            var root = new Dictionary<string, object>();
            root["format"] = Format;
            root["schema"] = Schema;
            root["appVersionCode"] = 0;
            root["appVersionName"] = UpdateChecker.CurrentVersion + " (Windows)";
            root["createdAtMs"] = NowMs();

            var serverList = new List<object>();
            foreach (StoredServer s in servers)
            {
                var o = new Dictionary<string, object>();
                o["name"] = s.Name ?? string.Empty;
                o["zone"] = s.Zone ?? string.Empty;
                o["pubkey"] = s.Pubkey ?? string.Empty;
                string url;
                o["subscriptionUrl"] = s.SubscriptionId != 0 && urlById.TryGetValue(s.SubscriptionId, out url) ? url : null;
                serverList.Add(o);
            }
            root["servers"] = serverList;

            var subList = new List<object>();
            foreach (StoredSubscription s in subs)
            {
                var o = new Dictionary<string, object>();
                o["url"] = s.Url ?? string.Empty;
                if (s.LastUpdatedTicks > 0) o["lastUpdatedMs"] = TicksToMs(s.LastUpdatedTicks);
                else o["lastUpdatedMs"] = null;
                subList.Add(o);
            }
            root["subscriptions"] = subList;

            StoredServer active = state.SelectedServer;
            if (active != null)
            {
                var a = new Dictionary<string, object>();
                a["zone"] = active.Zone ?? string.Empty;
                a["pubkey"] = active.Pubkey ?? string.Empty;
                root["activeServer"] = a;
            }
            else root["activeServer"] = null;

            root["settings"] = ExportSettings(state.Settings);
            return Json().Serialize(root);
        }

        // The user's settings under Android's DataStore key names (see
        // SettingsRepository.backup*Keys). A key equal to the default on
        // both platforms is left out, like Android writes only what the
        // user changed.
        private static Dictionary<string, object> ExportSettings(AppSettings s)
        {
            var o = new Dictionary<string, object>();
            bool tcpOn = string.Equals(s.TcpMode, "on", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(s.TcpMode, "only", StringComparison.OrdinalIgnoreCase);
            if (tcpOn) o["tcp_mode"] = true;
            if (string.Equals(s.ScanOver, "udptcp", StringComparison.OrdinalIgnoreCase)) o["scan_udp_tcp"] = true;
            if (s.AutoSwitch) o["auto_failover"] = true;
            if (s.Fastest) o["auto_select_on_connect"] = true;
            if (s.LogsEnabled == true) o["diagnostic_logs_enabled"] = true;
            // Like Android: the stored choice only; a legacy install
            // that shows off without a stored choice exports false so
            // the restore keeps what the user saw.
            if (s.BypassStored.HasValue) o["iran_geo_bypass"] = s.BypassStored.Value;
            else if (s.IranGeoBypassLegacyOff == true) o["iran_geo_bypass"] = false;
            if (s.SubAuto) o["auto_update_subscriptions"] = true;
            if (s.PsiphonEnabled) o["psiphon_enabled"] = true;
            if (s.PsiphonRegionEffective.Length > 0) o["psiphon_region"] = s.PsiphonRegionEffective;
            if (!s.PsiphonShowOnHomeEffective) o["psiphon_show_on_home"] = false;
            int mtu = ParseInt(s.Mtu);
            if (mtu > 0) o["mtu"] = mtu;
            int answer = ParseInt(s.DnsSize);
            if (answer > 0) o["max_answer"] = answer;
            if (s.SocksPort != 1080) o["socks_port"] = s.SocksPort;
            if (s.BwUp > 0) o["upload_limit_bps"] = (long)s.BwUp * 1024L;
            if (s.BwDown > 0) o["download_limit_bps"] = (long)s.BwDown * 1024L;
            string mode = ResolverLists.Mode(s);
            if (mode != "builtin") o["discovery_mode"] = mode.ToUpperInvariant();
            List<string> custom = ResolverLists.Parse(s.CustomResolvers);
            if (custom.Count > 0) o["custom_resolvers"] = string.Join(",", custom.ToArray());
            List<string> imported = ResolverLists.Parse(s.ImportedResolvers);
            if (imported.Count > 0) o["imported_resolvers"] = string.Join(",", imported.ToArray());
            if (!string.IsNullOrWhiteSpace(s.ImportFileName)) o["import_file_name"] = s.ImportFileName.Trim();
            if (s.ImportedAtTicks > 0) o["imported_at_ms"] = TicksToMs(s.ImportedAtTicks);
            if (!string.IsNullOrWhiteSpace(s.ProxyUser)) o["socks_username"] = s.ProxyUser.Trim();
            string bypass = NormalizeBypass(s.BypassList, out _);
            if (bypass.Length > 0) o["custom_bypass_list"] = bypass;
            if (string.Equals(s.Language, "en", StringComparison.OrdinalIgnoreCase)) o["language"] = "ENGLISH";
            else if (string.Equals(s.Language, "fa", StringComparison.OrdinalIgnoreCase)) o["language"] = "PERSIAN";
            if (string.Equals(s.Theme, "light", StringComparison.OrdinalIgnoreCase)) o["theme_mode"] = "LIGHT";
            else if (string.Equals(s.Theme, "dark", StringComparison.OrdinalIgnoreCase)) o["theme_mode"] = "DARK";
            else if (string.Equals(s.Theme, "high-contrast", StringComparison.OrdinalIgnoreCase)) o["theme_mode"] = "HIGH_CONTRAST";
            // Windows-only (Android ignores keys it does not know).
            if (s.HttpPort != 8080) o["windows_http_port"] = s.HttpPort;
            if (s.Lan) o["windows_lan"] = true;
            if (!s.ProxyAuthEnabled) o["windows_proxy_auth"] = false;
            if (s.SpeedTray) o["windows_speed_tray"] = true;
            if (string.Equals(s.ColorMode, "custom", StringComparison.OrdinalIgnoreCase)) o["windows_color_mode"] = "custom";
            if (!string.IsNullOrWhiteSpace(s.ColorMain)) o["windows_color_main"] = s.ColorMain;
            if (!string.IsNullOrWhiteSpace(s.ColorAccent)) o["windows_color_accent"] = s.ColorAccent;
            return o;
        }

        public static void Write(AppState state, string path)
        {
            string json = BuildJson(state);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // ---- Restore: read + validate ----

        public static Preview Read(string path, out InvalidReason reason)
        {
            byte[] bytes;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > MaxBytes) { reason = InvalidReason.TooLarge; return null; }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception)
            {
                reason = InvalidReason.ReadFailed;
                return null;
            }
            return Parse(bytes, out reason);
        }

        public static Preview Parse(byte[] bytes, out InvalidReason reason)
        {
            reason = InvalidReason.None;
            if (bytes == null || bytes.Length > MaxBytes) { reason = InvalidReason.TooLarge; return null; }
            Dictionary<string, object> root;
            try
            {
                string text = Encoding.UTF8.GetString(bytes);
                if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                root = Json().DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                root = null;
            }
            if (root == null) { reason = InvalidReason.Malformed; return null; }
            if (!string.Equals(Str(root, "format"), Format, StringComparison.Ordinal))
            {
                reason = InvalidReason.Malformed;
                return null;
            }
            long? schema = Num(root, "schema");
            if (schema == null) { reason = InvalidReason.Malformed; return null; }
            if (schema.Value > Schema) { reason = InvalidReason.NewerSchema; return null; }
            if (schema.Value < 1) { reason = InvalidReason.Malformed; return null; }

            var backup = new Backup
            {
                AppVersionName = Str(root, "appVersionName") ?? string.Empty,
                CreatedAtMs = Num(root, "createdAtMs") ?? 0
            };
            try
            {
                foreach (Dictionary<string, object> o in Objects(root, "servers"))
                {
                    string zone = Str(o, "zone");
                    string key = Str(o, "pubkey");
                    // zone and pubkey are required (non-null) in the format.
                    if (zone == null || key == null) { reason = InvalidReason.Malformed; return null; }
                    backup.Servers.Add(new BackupServer
                    {
                        Name = Str(o, "name") ?? string.Empty,
                        Zone = zone,
                        Pubkey = key,
                        SubscriptionUrl = Str(o, "subscriptionUrl")
                    });
                }
                foreach (Dictionary<string, object> o in Objects(root, "subscriptions"))
                {
                    string url = Str(o, "url");
                    if (url == null) { reason = InvalidReason.Malformed; return null; }
                    backup.Subscriptions.Add(new BackupSubscription { Url = url, LastUpdatedMs = Num(o, "lastUpdatedMs") });
                }
            }
            catch (InvalidDataException)
            {
                reason = InvalidReason.Malformed;
                return null;
            }
            object activeObj;
            if (root.TryGetValue("activeServer", out activeObj) && activeObj is Dictionary<string, object> active)
            {
                backup.ActiveZone = Str(active, "zone");
                backup.ActivePubkey = Str(active, "pubkey");
            }
            object settingsObj;
            if (root.TryGetValue("settings", out settingsObj) && settingsObj != null)
            {
                var dict = settingsObj as Dictionary<string, object>;
                if (dict == null) { reason = InvalidReason.Malformed; return null; }
                backup.Settings = dict;
            }
            if (backup.Servers.Count > MaxServers || backup.Subscriptions.Count > MaxSubscriptions)
            {
                reason = InvalidReason.Malformed;
                return null;
            }

            int validServers = 0;
            foreach (BackupServer s in backup.Servers) if (ValidServer(s.Zone, s.Pubkey)) validServers++;
            return new Preview
            {
                Backup = backup,
                Servers = validServers,
                Subscriptions = ValidSubscriptionUrls(backup).Count,
                CustomResolvers = ResolverLists.Parse(SettingStr(backup.Settings, "custom_resolvers")).Count,
                ImportedResolvers = ResolverLists.Parse(SettingStr(backup.Settings, "imported_resolvers")).Count,
                BypassDomains = CountLines(SettingStr(backup.Settings, "custom_bypass_list"))
            };
        }

        private static bool ValidServer(string zone, string pubkey)
        {
            zone = (zone ?? string.Empty).Trim();
            pubkey = (pubkey ?? string.Empty).Trim();
            if (zone.Length == 0 || zone.Length > 253 || !ZoneRegex.IsMatch(zone)) return false;
            try { return Convert.FromBase64String(pubkey).Length == 32; }
            catch (FormatException) { return false; }
        }

        private static List<string> ValidSubscriptionUrls(Backup backup)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();
            foreach (BackupSubscription s in backup.Subscriptions)
            {
                string url = (s.Url ?? string.Empty).Trim();
                if (url.Length == 0 || url.Length > MaxUrl || !SubscriptionClient.IsValidSubscriptionUrl(url)) continue;
                if (seen.Add(url)) result.Add(url);
            }
            return result;
        }

        // ---- Restore: apply ----

        public static RestoreResult Restore(AppState state, Backup backup)
        {
            var result = new RestoreResult();
            var lastUpdatedByUrl = new Dictionary<string, long?>(StringComparer.Ordinal);
            foreach (BackupSubscription s in backup.Subscriptions)
            {
                string url = (s.Url ?? string.Empty).Trim();
                if (!lastUpdatedByUrl.ContainsKey(url)) lastUpdatedByUrl[url] = s.LastUpdatedMs;
            }
            int selectId = state.RestoreServersAndSubscriptions(backup, ValidSubscriptionUrls(backup),
                lastUpdatedByUrl, result);
            result.BypassDropped = ApplySettings(state.Settings, backup.Settings);
            state.SaveSettings();
            if (selectId > 0) state.SelectServer(selectId);
            ThemeManager.Apply(state.Settings.Theme);
            return result;
        }

        internal static bool IsValidServer(string zone, string pubkey) { return ValidServer(zone, pubkey); }
        internal static string CleanName(string name, string zone)
        {
            string n = (name ?? string.Empty).Trim();
            if (n.Length > MaxName) n = n.Substring(0, MaxName);
            return n.Length == 0 ? zone : n;
        }
        internal static long MsToTicksPublic(long ms) { return MsToTicks(ms); }

        // Replaces the settings the file carries: every backup key is
        // reset to its default, then the file's valid values are written
        // (clamped and checked like the setters do). Unknown names and
        // wrong types are ignored. The proxy password is never touched.
        // Returns how many custom bypass entries were left out.
        private static int ApplySettings(AppSettings s, Dictionary<string, object> v)
        {
            int bypassDropped = 0;
            if (v == null) v = new Dictionary<string, object>();
            var d = new AppSettings();
            s.TcpMode = SettingBool(v, "tcp_mode") == true ? "on" : d.TcpMode;
            s.ScanOver = SettingBool(v, "scan_udp_tcp") == true ? "udptcp" : "udp";
            s.AutoSwitch = SettingBool(v, "auto_failover") ?? d.AutoSwitch;
            s.Fastest = SettingBool(v, "auto_select_on_connect") ?? d.Fastest;
            s.LogsEnabled = SettingBool(v, "diagnostic_logs_enabled") ?? d.LogsEnabled;
            // Like Android: the stored choice is cleared and replaced by
            // the file's; absent, it reads the default again (on, or off
            // on a legacy install, whose marker a restore never touches).
            s.BypassStored = SettingBool(v, "iran_geo_bypass");
            s.SubAuto = SettingBool(v, "auto_update_subscriptions") ?? d.SubAuto;
            s.PsiphonEnabled = SettingBool(v, "psiphon_enabled") ?? d.PsiphonEnabled;
            string psiphonRegion = SettingStr(v, "psiphon_region");
            s.PsiphonRegion = psiphonRegion != null &&
                Regex.IsMatch(psiphonRegion.Trim(), "^[A-Za-z]{2}$")
                ? psiphonRegion.Trim().ToUpperInvariant() : string.Empty;
            s.PsiphonShowOnHome = SettingBool(v, "psiphon_show_on_home") ?? true;
            long? mtu = SettingNum(v, "mtu");
            s.Mtu = mtu == 1280 || mtu == 1400 || mtu == 1500 ? mtu.Value.ToString(CultureInfo.InvariantCulture) : "auto";
            long? answer = SettingNum(v, "max_answer");
            int a = answer.HasValue && answer.Value > 0 && answer.Value <= int.MaxValue ? NormalizeMaxAnswer((int)answer.Value) : 0;
            s.DnsSize = a == 0 ? "auto" : a.ToString(CultureInfo.InvariantCulture);
            long? socks = SettingNum(v, "socks_port");
            s.SocksPort = socks.HasValue ? (int)Math.Max(1024, Math.Min(65535, socks.Value)) : d.SocksPort;
            long? up = SettingNum(v, "upload_limit_bps");
            long? down = SettingNum(v, "download_limit_bps");
            s.BwUp = up.HasValue && up.Value > 0 ? (int)Math.Min(int.MaxValue, (up.Value + 1023) / 1024) : 0;
            s.BwDown = down.HasValue && down.Value > 0 ? (int)Math.Min(int.MaxValue, (down.Value + 1023) / 1024) : 0;
            string mode = SettingStr(v, "discovery_mode");
            if (mode == "CUSTOM") s.ResolverMode = "custom";
            else if (mode == "IMPORT") s.ResolverMode = "import";
            else if (mode == "NETWORK") s.ResolverMode = "network";
            else s.ResolverMode = "builtin";
            s.CustomResolvers = string.Join(", ", ResolverLists.Parse(SettingStr(v, "custom_resolvers")).ToArray());
            s.ImportedResolvers = string.Join(",", ResolverLists.Parse(SettingStr(v, "imported_resolvers")).ToArray());
            string file = SettingStr(v, "import_file_name");
            s.ImportFileName = file == null ? string.Empty : Truncate(file.Trim(), 255);
            long? importedAt = SettingNum(v, "imported_at_ms");
            s.ImportedAtTicks = importedAt.HasValue && importedAt.Value > 0 ? MsToTicks(importedAt.Value) : 0;
            string user = SettingStr(v, "socks_username");
            if (user != null && user.Trim().Length > 0) s.ProxyUser = Truncate(user.Trim(), 255);
            string bypass = SettingStr(v, "custom_bypass_list");
            s.BypassList = bypass == null ? string.Empty : NormalizeBypass(bypass, out bypassDropped);
            string lang = SettingStr(v, "language");
            s.Language = lang == "ENGLISH" ? "en" : lang == "PERSIAN" ? "fa" : "system";
            string theme = SettingStr(v, "theme_mode");
            s.Theme = theme == "LIGHT" ? "light" : theme == "DARK" ? "dark" : theme == "HIGH_CONTRAST" ? "high-contrast" : "system";
            long? http = SettingNum(v, "windows_http_port");
            s.HttpPort = http.HasValue ? (int)Math.Max(1024, Math.Min(65535, http.Value)) : d.HttpPort;
            s.Lan = SettingBool(v, "windows_lan") ?? d.Lan;
            s.ProxyAuth = SettingBool(v, "windows_proxy_auth") ?? true;
            s.SpeedTray = SettingBool(v, "windows_speed_tray") ?? d.SpeedTray;
            s.ColorMode = SettingStr(v, "windows_color_mode") == "custom" ? "custom" : "unbar";
            string main = SettingStr(v, "windows_color_main");
            string accent = SettingStr(v, "windows_color_accent");
            s.ColorMain = main != null && Regex.IsMatch(main, "^#[0-9A-Fa-f]{6}$") ? main : string.Empty;
            s.ColorAccent = accent != null && Regex.IsMatch(accent, "^#[0-9A-Fa-f]{6}$") ? accent : string.Empty;
            if (s.SocksPort == s.HttpPort) s.HttpPort = s.SocksPort == 8080 ? 8081 : 8080;
            return bypassDropped;
        }

        private static int NormalizeMaxAnswer(int value)
        {
            return AnswerSize.Normalize(value);
        }

        // Android keeps up to 5000 bypass lines with no syntax check;
        // the core takes at most 512 domains / IPs / CIDRs and refuses
        // every connect for one bad entry. Keep only what it accepts.
        private static string NormalizeBypass(string raw, out int dropped)
        {
            int count;
            return RoutingSettingsValidator.NormalizeBypassListLenient(raw, out count, out dropped);
        }

        private static int CountLines(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 0;
            int n = 0;
            foreach (string part in raw.Split('\n')) if (part.Trim().Length > 0) n++;
            return n;
        }

        private static string Truncate(string s, int max)
        {
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static int ParseInt(string value)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        // ---- JSON helpers (JavaScriptSerializer types: string, bool,
        // int / long / decimal, Dictionary<string, object>, object[]) ----

        private static string Str(Dictionary<string, object> o, string name)
        {
            object v;
            return o.TryGetValue(name, out v) ? v as string : null;
        }

        private static long? Num(Dictionary<string, object> o, string name)
        {
            object v;
            if (!o.TryGetValue(name, out v) || v == null) return null;
            if (v is int i) return i;
            if (v is long l) return l;
            if (v is decimal m && m == Math.Floor(m) && m >= long.MinValue && m <= long.MaxValue) return (long)m;
            if (v is double dd && dd == Math.Floor(dd)) return (long)dd;
            return null;
        }

        private static IEnumerable<Dictionary<string, object>> Objects(Dictionary<string, object> o, string name)
        {
            object v;
            if (!o.TryGetValue(name, out v) || v == null) yield break;
            var list = v as IEnumerable;
            if (list == null || v is string) throw new InvalidDataException(name);
            foreach (object item in list)
            {
                var d = item as Dictionary<string, object>;
                if (d == null) throw new InvalidDataException(name);
                yield return d;
            }
        }

        private static string SettingStr(Dictionary<string, object> v, string name)
        {
            return v == null ? null : Str(v, name);
        }

        private static bool? SettingBool(Dictionary<string, object> v, string name)
        {
            object o;
            return v != null && v.TryGetValue(name, out o) && o is bool b ? b : (bool?)null;
        }

        private static long? SettingNum(Dictionary<string, object> v, string name)
        {
            return v == null ? null : Num(v, name);
        }
    }
}
