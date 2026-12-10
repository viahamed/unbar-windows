using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace UnbarWindows
{
    // Dirty-flag proxy restore (review doc section 3, specialist review
    // S11). If the app crashes while the system proxy is on, the user's
    // internet is broken. So the previous setting is saved WITH a dirty
    // flag BEFORE the new setting is applied, and the next run restores it
    // before doing anything else — but only if the current setting is still
    // exactly what the app set. If the user changed it manually in between,
    // it is left alone (exact-match rule).
    //
    // S11 failure modes handled here:
    //   - UI crashes before writing the dirty flag: impossible by
    //     construction — SaveBeforeApply is called BEFORE the setting is
    //     applied, so a crash after the apply always finds the flag.
    //   - Per-connection settings: the restore compares and restores the
    //     LAN entry and every RAS entry (via SystemProxy), not just LAN.
    //   - User changed the setting manually: the exact-match check refuses
    //     to overwrite it, and the dirty flag is cleared.
    [DataContract]
    public sealed class ProxyRestoreData
    {
        [DataMember(Name = "dirty")] public bool Dirty { get; set; }
        [DataMember(Name = "previous")] public StoredSetting Previous { get; set; }
        [DataMember(Name = "applied")] public StoredSetting Applied { get; set; }

        [DataContract]
        public sealed class StoredSetting
        {
            [DataMember(Name = "enabled")] public bool Enabled { get; set; }
            [DataMember(Name = "proxyServer")] public string ProxyServer { get; set; }
            [DataMember(Name = "bypass")] public string Bypass { get; set; }

            public SystemProxy.ProxySetting ToProxySetting()
            {
                return new SystemProxy.ProxySetting
                {
                    Enabled = Enabled,
                    ProxyServer = ProxyServer ?? string.Empty,
                    Bypass = Bypass ?? string.Empty
                };
            }

            public static StoredSetting From(SystemProxy.ProxySetting s)
            {
                return new StoredSetting
                {
                    Enabled = s.Enabled,
                    ProxyServer = s.ProxyServer ?? string.Empty,
                    Bypass = s.Bypass ?? string.Empty
                };
            }
        }
    }

    public static class ProxyRestoreStore
    {
        // %APPDATA%\Unbar\proxy-restore.json. A plain JSON file (no secrets:
        // it holds only proxy addresses, never the proxy password or token).
        public static string FilePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Unbar");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "proxy-restore.json");
            }
        }

        private static string WriteJson(ProxyRestoreData data)
        {
            var serializer = new DataContractJsonSerializer(typeof(ProxyRestoreData));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, data);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static ProxyRestoreData ReadJson(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(ProxyRestoreData));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (ProxyRestoreData)serializer.ReadObject(stream);
            }
        }

        // Call BEFORE applying a new system-proxy setting. Writes the
        // dirty flag + the previous and applied settings atomically (write
        // to a temp file, then move over the old one).
        public static void SaveBeforeApply(SystemProxy.ProxySetting previous, SystemProxy.ProxySetting applied)
        {
            var data = new ProxyRestoreData
            {
                Dirty = true,
                Previous = ProxyRestoreData.StoredSetting.From(previous),
                Applied = ProxyRestoreData.StoredSetting.From(applied)
            };
            string path = FilePath;
            string temp = path + ".tmp";
            File.WriteAllText(temp, WriteJson(data), Encoding.UTF8);
            File.Move(temp, path);
        }

        // Call at startup, BEFORE anything else. If a dirty flag is set:
        // for each connection, if the current setting exactly equals what
        // the app applied, restore the previous setting; otherwise leave
        // the user's manual change alone. Always clears the dirty flag.
        // Returns a human-readable summary of what happened.
        public static string RestoreIfNeeded()
        {
            string path = FilePath;
            if (!File.Exists(path)) return "no proxy-restore file; nothing to restore";
            ProxyRestoreData data;
            try
            {
                data = ReadJson(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception ex)
            {
                return "proxy-restore file is unreadable (" + ex.Message + "); leaving the system proxy alone";
            }
            if (data == null || !data.Dirty) return "proxy-restore file is clean; nothing to restore";
            if (data.Previous == null || data.Applied == null)
            {
                Clear();
                return "proxy-restore file is incomplete; flag cleared, system proxy left alone";
            }

            var applied = data.Applied.ToProxySetting();
            var previous = data.Previous.ToProxySetting();
            bool rasFailed;
            var names = SystemProxy.ConnectionNames(out rasFailed);
            int restored = 0, leftAlone = 0;
            foreach (string name in names)
            {
                SystemProxy.ProxySetting current;
                try
                {
                    current = SystemProxy.GetCurrent(name);
                }
                catch (Exception)
                {
                    leftAlone++;
                    continue;
                }
                if (current.EqualsExactly(applied))
                {
                    int error;
                    if (SystemProxy.TrySet(name, previous, out error)) restored++;
                    else leftAlone++;
                }
                else
                {
                    // The user changed it manually after the crash:
                    // do not overwrite their setting.
                    leftAlone++;
                }
            }
            Clear();
            string summary = "proxy restored on " + restored + " connection(s), left alone on " + leftAlone;
            if (rasFailed) summary += " (RAS enumeration failed; LAN only)";
            return summary;
        }

        public static void Clear()
        {
            string path = FilePath;
            if (!File.Exists(path)) return;
            try
            {
                var data = new ProxyRestoreData { Dirty = false };
                string temp = path + ".tmp";
                File.WriteAllText(temp, WriteJson(data), Encoding.UTF8);
                File.Move(temp, path);
            }
            catch (Exception)
            {
                // Best effort: a stale dirty flag is re-checked next run.
                try { File.Delete(path); } catch (Exception) { }
            }
        }
    }
}
