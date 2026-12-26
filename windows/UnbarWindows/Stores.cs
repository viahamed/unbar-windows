using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace UnbarWindows
{
    // JSON persistence for servers + settings, under
    // %APPDATA%\Unbar\ (servers.json, settings.json). Uses
    // DataContractJsonSerializer (no NuGet dependency). A corrupt or
    // unreadable file falls back to defaults instead of crashing the app;
    // a failed save is reported to the caller, never swallowed silently.
    public static class AppDataPaths
    {
        public static string Dir
        {
            get
            {
                string roaming = Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(roaming))
                {
                    // Broken profile: GetFolderPath can return empty,
                    // which made every path relative to the working
                    // directory (Program Files for an all-users
                    // install) and every write fail silently. Fall
                    // back to the profile folder, then LocalAppData,
                    // then temp, so settings and the log always have
                    // a real, writable home.
                    string profile = Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile);
                    roaming = !string.IsNullOrEmpty(profile)
                        ? Path.Combine(profile, "AppData", "Roaming")
                        : Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrEmpty(roaming))
                        roaming = Path.GetTempPath();
                }
                string dir = Path.Combine(roaming, "Unbar");
                try { Directory.CreateDirectory(dir); }
                catch (Exception)
                {
                    // Broken/locked-down profile: return the path anyway.
                    // Loads fall back to defaults and saves report their
                    // own failure; startup must not die here.
                }
                return dir;
            }
        }

        public static string ServersFile { get { return Path.Combine(Dir, "servers.json"); } }
        public static string SubscriptionsFile { get { return Path.Combine(Dir, "subscriptions.json"); } }
        public static string SettingsFile { get { return Path.Combine(Dir, "settings.json"); } }
        public static string HistoryFile { get { return Path.Combine(Dir, "history.json"); } }
        public static string LogFile { get { return Path.Combine(Dir, "unbar.log"); } }
    }

    public static class JsonStore
    {
        public static T Load<T>(string path) where T : class, new()
        {
            try
            {
                if (!File.Exists(path)) return new T();
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return new T();
                var serializer = new DataContractJsonSerializer(typeof(T));
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    object obj = serializer.ReadObject(stream);
                    return obj as T ?? new T();
                }
            }
            catch (Exception)
            {
                // Corrupt file: start from defaults. The corrupt file is
                // left in place (not deleted) so nothing is lost silently.
                return new T();
            }
        }

        // One lock for every save: a UI toggle and a background
        // refresh saving at the same moment used to share one
        //.tmp file and one of them failed (and was silently lost).
        private static readonly object SaveLock = new object();

        public static void Save<T>(string path, T value)
        {
            lock (SaveLock)
            {
                var serializer = new DataContractJsonSerializer(typeof(T));
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new MemoryStream())
                    {
                        serializer.WriteObject(stream, value);
                        File.WriteAllText(tmp, Encoding.UTF8.GetString(stream.ToArray()), Encoding.UTF8);
                    }
                    // Atomic-ish replace: the.tmp is fully written
                    // before it becomes the live file, so a crash
                    // mid-save cannot corrupt it.
                    File.Copy(tmp, path, true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
                }
            }
        }
    }

    // The server list. The file holds a JSON array of StoredServer.
    public static class ServerStore
    {
        [System.Runtime.Serialization.DataContract]
        private sealed class ServerList
        {
            [System.Runtime.Serialization.DataMember(Name = "servers")]
            public List<StoredServer> Servers { get; set; }
        }

        public static List<StoredServer> Load()
        {
            ServerList list = JsonStore.Load<ServerList>(AppDataPaths.ServersFile);
            return list.Servers ?? new List<StoredServer>();
        }

        public static void Save(List<StoredServer> servers)
        {
            JsonStore.Save(AppDataPaths.ServersFile, new ServerList { Servers = servers ?? new List<StoredServer>() });
        }

        public static int NextId(List<StoredServer> servers)
        {
            int max = 0;
            if (servers != null)
            {
                foreach (var s in servers) if (s.Id > max) max = s.Id;
            }
            return max + 1;
        }
    }

    // The subscription list. The file holds a JSON array of
    // StoredSubscription (URLs included — local only, never logged).
    public static class SubscriptionStore
    {
        [System.Runtime.Serialization.DataContract]
        private sealed class SubscriptionList
        {
            [System.Runtime.Serialization.DataMember(Name = "subscriptions")]
            public List<StoredSubscription> Subscriptions { get; set; }
        }

        public static List<StoredSubscription> Load()
        {
            SubscriptionList list = JsonStore.Load<SubscriptionList>(AppDataPaths.SubscriptionsFile);
            return list.Subscriptions ?? new List<StoredSubscription>();
        }

        public static void Save(List<StoredSubscription> subscriptions)
        {
            JsonStore.Save(AppDataPaths.SubscriptionsFile,
                new SubscriptionList { Subscriptions = subscriptions ?? new List<StoredSubscription>() });
        }

        public static int NextId(List<StoredSubscription> subscriptions)
        {
            int max = 0;
            if (subscriptions != null)
            {
                foreach (var s in subscriptions) if (s.Id > max) max = s.Id;
            }
            return max + 1;
        }
    }

    // App settings (single object). The proxy password inside is
    // DPAPI-encrypted (see AppSettings.ProxyPassword); the file never
    // holds it in clear text.
    public static class SettingsStore
    {
        // True when Load changed the stored settings (a migration ran
        // or a missing field got its default); the caller saves.
        public static bool LastLoadMigrated { get; private set; }

        // True when this load's upgrade turned diagnostic logs off
        // (a pre-1.0.8 file with logs on): the app says so once.
        public static bool LastLoadLogsTurnedOff { get; private set; }

        public static AppSettings Load()
        {
            AppSettings settings = JsonStore.Load<AppSettings>(AppDataPaths.SettingsFile);
            LastLoadMigrated = Migrate(settings);
            return settings;
        }

        // DataContractJsonSerializer does not run the constructor, so a
        // field missing from an older file loads as null/0: give every
        // newer field its default here.
        //
        // Version 2:
        // - Auto switch is off until the user turns it on (Android
        // 1.0.6). Before Windows 1.0.6 it never ran, so a stored
        // "on" was only the old default; a 1.0.6 file keeps its own.
        // - Diagnostic logs are off by default; they
        // now also make the core keep dial destinations.
        // - The imported resolver list moves out of the scan pools
        // (SavedPools["import"] held both) into ImportedResolvers.
        // - Manual 1232 is a real answer size again:
        // nothing to migrate; Auto stays Auto.
        private static bool Migrate(AppSettings s)
        {
            bool changed = false;
            if (s.SavedPools == null) { s.SavedPools = new Dictionary<string, string>(); changed = true; }
            if (s.ImportedResolvers == null) { s.ImportedResolvers = string.Empty; changed = true; }
            if (s.ImportFileName == null) { s.ImportFileName = string.Empty; changed = true; }
            if (s.NetworkPoolOrder == null) { s.NetworkPoolOrder = new List<string>(); changed = true; }
            if (s.LastScans == null) { s.LastScans = new Dictionary<string, CompletedScan>(); changed = true; }
            if (s.PoolMeta == null) { s.PoolMeta = new Dictionary<string, List<PoolEntry>>(); changed = true; }
            if (s.NetworkSettingsList == null) { s.NetworkSettingsList = new List<NetworkSettings>(); changed = true; }
            if (string.IsNullOrEmpty(s.ColorMode)) { s.ColorMode = "unbar"; changed = true; }
            if (s.ColorMain == null) { s.ColorMain = string.Empty; changed = true; }
            if (s.ColorAccent == null) { s.ColorAccent = string.Empty; changed = true; }
            // Version 3 (Android migrateIranGeoBypassDefault): Iran geo
            // bypass is on by default for new installs. Windows always
            // wrote bypassEnabled, so before version 3 a stored "off" was
            // only the old default: it becomes the legacy-off marker and
            // the stored value is cleared, so the install keeps reading
            // off. A stored "on" was the user's choice and is kept.
            // A fresh install never reaches here (no file = defaults).
            if (s.SettingsVersion < 3)
            {
                if (s.BypassStored != true && s.IranGeoBypassLegacyOff == null)
                {
                    s.BypassStored = null;
                    s.IranGeoBypassLegacyOff = true;
                }
            }
            if (s.SettingsVersion < 2)
            {
                // A file written by Windows 1.0.6 carries connectionMode
                // (the constructor does not run on load, so older files
                // read null). 1.0.6 ran Auto switch for real, so its
                // stored value is the user's and is kept; before 1.0.6
                // a stored "on" was only the old default.
                bool from106 = s.ConnectionMode != null;
                if (!from106) s.AutoSwitch = false;
                // Android's default (off) is kept; the app tells the
                // user once that logs went off (1.0.6: null meant on).
                if (s.LogsEnabled != false) LastLoadLogsTurnedOff = true;
                s.LogsEnabled = false;
                string imported;
                if (string.IsNullOrEmpty(s.ImportedResolvers) &&
                    s.SavedPools.TryGetValue("import", out imported) &&
                    !string.IsNullOrWhiteSpace(imported))
                {
                    s.ImportedResolvers = imported;
                }
                // 1.0.6 kept the Import list's scan pool apart under
                // "import-saved" ("import" held the imported list
                // itself): that pool becomes the Import pool.
                string importPool;
                if (s.SavedPools.TryGetValue("import-saved", out importPool))
                {
                    if (string.IsNullOrWhiteSpace(importPool)) s.SavedPools.Remove("import");
                    else s.SavedPools["import"] = importPool;
                    s.SavedPools.Remove("import-saved");
                }
                else if (from106)
                {
                    // 1.0.6 with no saved Import pool: "import" was
                    // only the imported list, not a pool.
                    s.SavedPools.Remove("import");
                }
            }
            // Version 4 (Android UpgradeRunner clearAllPools): the
            // saved resolver pools were kept by the old scan logic (every
            // responding resolver, one Custom / Import pool for any list);
            // forget them once so the next scan saves only Soar-verified
            // resolvers under the per-list keys. The lists, the mode and
            // every other setting are kept.
            if (s.SettingsVersion < 4)
            {
                s.SavedPools.Clear();
                s.NetworkPoolOrder.Clear();
                s.LastScans.Clear();
                s.PoolMeta.Clear();
            }
            // Version 5: a saved pool is only the best 24. Older
            // builds saved every verified resolver (Saved showed
            // e.g. 1641); keep each pool's best 24 (already best
            // first), its measurements and the finished-scan rows.
            if (s.SettingsVersion < 5)
            {
                foreach (string key in new List<string>(s.SavedPools.Keys))
                {
                    string csv = s.SavedPools[key];
                    if (string.IsNullOrWhiteSpace(csv)) continue;
                    var kept = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string part in csv.Split(','))
                    {
                        string addr = part.Trim();
                        if (addr.Length == 0 || !seen.Add(addr)) continue;
                        kept.Add(addr);
                        if (kept.Count >= ResolverLists.SeedCount) break;
                    }
                    s.SavedPools[key] = string.Join(",", kept.ToArray());
                    List<PoolEntry> meta;
                    if (s.PoolMeta.TryGetValue(key, out meta) && meta != null)
                    {
                        var keep = new HashSet<string>(kept, StringComparer.OrdinalIgnoreCase);
                        meta.RemoveAll(e => e == null || e.Addr == null || !keep.Contains(e.Addr));
                    }
                }
                foreach (CompletedScan scan in s.LastScans.Values)
                    if (scan != null && scan.Rows != null &&
                        scan.Rows.Count > ResolverLists.SeedCount)
                        scan.Rows.RemoveRange(ResolverLists.SeedCount,
                            scan.Rows.Count - ResolverLists.SeedCount);
            }
            if (s.SettingsVersion < AppSettings.CurrentSettingsVersion)
            {
                s.SettingsVersion = AppSettings.CurrentSettingsVersion;
                changed = true;
            }
            return changed;
        }

        // One writer at a time (a save queued to the UI thread can meet
        // one made at exit on another thread).
        private static readonly object SaveLock = new object();

        public static void Save(AppSettings settings)
        {
            lock (SaveLock)
            {
                JsonStore.Save(AppDataPaths.SettingsFile, settings);
            }
        }
    }
}
