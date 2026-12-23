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
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Unbar");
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

        public static void Save<T>(string path, T value)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            string tmp = path + ".tmp";
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, value);
                File.WriteAllText(tmp, Encoding.UTF8.GetString(stream.ToArray()), Encoding.UTF8);
            }
            // Atomic-ish replace: the .tmp is fully written before it
            // becomes the live file, so a crash mid-save cannot corrupt it.
            File.Copy(tmp, path, true);
            File.Delete(tmp);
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
        // Version 2 (Android 1.0.6-1.0.8 parity):
        //  - Auto switch is off until the user turns it on (Android
        //    1.0.6). On Windows it never ran before this version, so a
        //    stored "on" was only the old default.
        //  - Diagnostic logs are off by default (Android 1.0.4); they
        //    now also make the core keep dial destinations.
        //  - The imported resolver list moves out of the scan pools
        //    (SavedPools["import"] held both) into ImportedResolvers.
        //  - Manual 1232 is a real answer size again (Android 1.0.6):
        //    nothing to migrate; Auto stays Auto.
        private static bool Migrate(AppSettings s)
        {
            bool changed = false;
            if (s.SavedPools == null) { s.SavedPools = new Dictionary<string, string>(); changed = true; }
            if (s.ImportedResolvers == null) { s.ImportedResolvers = string.Empty; changed = true; }
            if (s.ImportFileName == null) { s.ImportFileName = string.Empty; changed = true; }
            if (s.NetworkPoolOrder == null) { s.NetworkPoolOrder = new List<string>(); changed = true; }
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
                s.AutoSwitch = false;
                s.LogsEnabled = false;
                string imported;
                if (string.IsNullOrEmpty(s.ImportedResolvers) &&
                    s.SavedPools.TryGetValue("import", out imported) &&
                    !string.IsNullOrWhiteSpace(imported))
                {
                    s.ImportedResolvers = imported;
                }
            }
            if (s.SettingsVersion < AppSettings.CurrentSettingsVersion)
            {
                s.SettingsVersion = AppSettings.CurrentSettingsVersion;
                changed = true;
            }
            return changed;
        }

        public static void Save(AppSettings settings)
        {
            JsonStore.Save(AppDataPaths.SettingsFile, settings);
        }
    }
}
