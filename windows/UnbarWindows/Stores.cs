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
        // .tmp file and one of them failed (and was silently lost).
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
                    // Atomic-ish replace: the .tmp is fully written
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
        public static AppSettings Load()
        {
            AppSettings settings = JsonStore.Load<AppSettings>(AppDataPaths.SettingsFile);
            // Android parity: Auto already probes up to 1232 bytes,
            // so beta 1's separate manual "1232" was redundant and
            // its chip was removed. Migrate any stored value to
            // Auto (the core's 0) instead of leaving no chip
            // selected.
            if (string.Equals(settings.DnsSize, "1232", StringComparison.OrdinalIgnoreCase))
                settings.DnsSize = "auto";
            return settings;
        }

        public static void Save(AppSettings settings)
        {
            JsonStore.Save(AppDataPaths.SettingsFile, settings);
        }
    }
}
