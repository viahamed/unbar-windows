using System;
using System.Collections.Generic;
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
    // - UI crashes before writing the dirty flag: impossible by
    // construction — SaveBeforeApply is called BEFORE the setting is
    // applied, so a crash after the apply always finds the flag.
    // - Per-connection settings: the restore compares and restores the
    // LAN entry and every RAS entry (via SystemProxy), not just LAN.
    // - User changed the setting manually: the exact-match check refuses
    // to overwrite it, and the dirty flag is cleared.
    [DataContract]
    public sealed class ProxyRestoreData
    {
        [DataMember(Name = "dirty")] public bool Dirty { get; set; }
        [DataMember(Name = "previous")] public StoredSetting Previous { get; set; }
        [DataMember(Name = "applied")] public StoredSetting Applied { get; set; }
        [DataMember(Name = "entries")] public List<StoredEntry> Entries { get; set; }

        [DataContract]
        public sealed class StoredEntry
        {
            [DataMember(Name = "connection")] public string Connection { get; set; }
            [DataMember(Name = "previous")] public StoredSetting Previous { get; set; }
            [DataMember(Name = "applied")] public StoredSetting Applied { get; set; }
        }

        [DataContract]
        public sealed class StoredSetting
        {
            [DataMember(Name = "enabled")] public bool Enabled { get; set; }
            [DataMember(Name = "proxyServer")] public string ProxyServer { get; set; }
            [DataMember(Name = "bypass")] public string Bypass { get; set; }
            [DataMember(Name = "flags")] public int Flags { get; set; }
            [DataMember(Name = "autoConfigUrl")] public string AutoConfigUrl { get; set; }
            [DataMember(Name = "autoDiscoveryFlags")] public int AutoDiscoveryFlags { get; set; }

            public SystemProxy.ProxySetting ToProxySetting()
            {
                return new SystemProxy.ProxySetting
                {
                    Enabled = Enabled,
                    ProxyServer = ProxyServer ?? string.Empty,
                    Bypass = Bypass ?? string.Empty,
                    Flags = Flags,
                    AutoConfigUrl = AutoConfigUrl ?? string.Empty,
                    AutoDiscoveryFlags = AutoDiscoveryFlags
                };
            }

            public static StoredSetting From(SystemProxy.ProxySetting s)
            {
                return new StoredSetting
                {
                    Enabled = s.Enabled,
                    ProxyServer = s.ProxyServer ?? string.Empty,
                    Bypass = s.Bypass ?? string.Empty,
                    Flags = s.Flags,
                    AutoConfigUrl = s.AutoConfigUrl ?? string.Empty,
                    AutoDiscoveryFlags = s.AutoDiscoveryFlags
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
                return Path.Combine(AppDataPaths.Dir, "proxy-restore.json");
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
        private static void WriteAtomically(ProxyRestoreData data)
        {
            string path = FilePath;
            string temp = path + ".tmp";
            File.WriteAllText(temp, WriteJson(data), Encoding.UTF8);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        public static void SaveBeforeApply(SystemProxy.ProxySetting previous, SystemProxy.ProxySetting applied)
        {
            SaveBeforeApply(new List<KeyValuePair<string, SystemProxy.ProxySetting>>
            {
                new KeyValuePair<string, SystemProxy.ProxySetting>(null, previous)
            }, applied);
        }

        public static void SaveBeforeApply(
            List<KeyValuePair<string, SystemProxy.ProxySetting>> previousByConnection,
            SystemProxy.ProxySetting applied)
        {
            var entries = new List<ProxyRestoreData.StoredEntry>();
            foreach (var item in previousByConnection)
            {
                entries.Add(new ProxyRestoreData.StoredEntry
                {
                    Connection = item.Key,
                    Previous = ProxyRestoreData.StoredSetting.From(item.Value),
                    Applied = ProxyRestoreData.StoredSetting.From(applied)
                });
            }
            var data = new ProxyRestoreData
            {
                Dirty = true,
                Previous = entries.Count > 0 ? entries[0].Previous : null,
                Applied = ProxyRestoreData.StoredSetting.From(applied),
                Entries = entries
            };
            WriteAtomically(data);
        }

        // Call at startup, BEFORE anything else. If a dirty flag is set:
        // for each connection, if the current setting exactly equals what
        // the app applied, restore the previous setting; otherwise leave
        // the user's manual change alone. Always clears the dirty flag.
        // Returns a human-readable summary of what happened.
        public static string RestoreIfNeeded()
        {
            bool ok;
            return RestoreIfNeeded(out ok);
        }

        // ok=false only when a setting still exactly matching ours could
        // not be restored/read; a later manual user change is left alone
        // and is not a restore failure.
        public static string RestoreIfNeeded(out bool ok)
        {
            ok = true;
            string path = FilePath;
            if (!File.Exists(path)) return "no proxy-restore file; nothing to restore";
            ProxyRestoreData data;
            try { data = ReadJson(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex)
            {
                ok = false;
                return "proxy-restore file is unreadable (" + ex.Message + "); leaving the system proxy alone";
            }
            if (data == null || !data.Dirty) return "proxy-restore file is clean; nothing to restore";
            var entries = data.Entries;
            if (entries == null || entries.Count == 0)
            {
                if (data.Previous == null || data.Applied == null)
                {
                    Clear();
                    ok = false;
                    return "proxy-restore file is incomplete; flag cleared, system proxy left alone";
                }
                // Legacy file: one previous/applied pair for every entry.
                entries = new List<ProxyRestoreData.StoredEntry>();
                bool legacyRasFailed;
                foreach (string name in SystemProxy.ConnectionNames(out legacyRasFailed))
                    entries.Add(new ProxyRestoreData.StoredEntry { Connection = name, Previous = data.Previous, Applied = data.Applied });
            }
            int restored = 0, leftAlone = 0;
            foreach (var entry in entries)
            {
                if (entry == null || entry.Previous == null || entry.Applied == null) { ok = false; leftAlone++; continue; }
                SystemProxy.ProxySetting current;
                try { current = SystemProxy.GetCurrent(entry.Connection); }
                catch (Exception) { ok = false; leftAlone++; continue; }
                if (current.MatchesSemantically(entry.Applied.ToProxySetting()))
                {
                    int error;
                    if (!SystemProxy.TrySet(entry.Connection, entry.Previous.ToProxySetting(), out error))
                    { ok = false; leftAlone++; }
                    else
                    {
                        // Verify the restore landed; a silent
                        // no-op must keep the dirty flag, not
                        // report success.
                        try
                        {
                            var after = SystemProxy.GetCurrent(entry.Connection);
                            if (after.MatchesSemantically(entry.Previous.ToProxySetting())) restored++;
                            else { ok = false; leftAlone++; }
                        }
                        catch (Exception) { ok = false; leftAlone++; }
                    }
                }
                else leftAlone++;
            }
            if (ok) Clear();
            return "proxy restored on " + restored + " connection(s), left alone on " + leftAlone +
                (ok ? string.Empty : " (restore incomplete; dirty flag kept)");
        }

        public static void Clear()
        {
            string path = FilePath;
            if (!File.Exists(path)) return;
            try
            {
                WriteAtomically(new ProxyRestoreData { Dirty = false });
            }
            catch (Exception)
            {
                // Best effort: a stale dirty flag is re-checked next run.
                try { File.Delete(path); } catch (Exception) { }
            }
        }
    }
}
