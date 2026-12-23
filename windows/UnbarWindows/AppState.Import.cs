using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace UnbarWindows
{
    // Confirm-before-add (Android 1.0.8): a new server or subscription is
    // staged, shown in ImportConfirmDialog, and only saved when the user
    // confirms. A confirmed server becomes the selected one (a
    // subscription's first server), ready to connect or scan; nothing
    // connects by itself.
    public sealed partial class AppState
    {
        // Adds a confirmed server. Returns null on success, else the
        // message to show (duplicate zone + key). A config that carries
        // resolvers makes them the Custom list (Android
        // confirmPendingImport); one without leaves the resolver
        // settings untouched.
        public string ConfirmAddServer(ServerConfig config)
        {
            if (config == null) return Strings.Get("import_err");
            string zone = (config.Zone ?? string.Empty).Trim();
            string key = (config.Pubkey ?? string.Empty).Trim();
            foreach (StoredServer s in ServersSnapshot())
            {
                if (string.Equals((s.Zone ?? string.Empty).Trim(), zone, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals((s.Pubkey ?? string.Empty).Trim(), key, StringComparison.Ordinal))
                    return Strings.Get("import_dup");
            }
            StoredServer server = StoredServer.FromConfig(config, 0, false, null);
            if (string.IsNullOrWhiteSpace(server.Name)) server.Name = zone;
            AddServer(server);
            SelectServer(server.Id);
            if (!string.IsNullOrWhiteSpace(config.ResolversCsv))
            {
                List<string> list = ResolverLists.Parse(config.ResolversCsv);
                if (list.Count > 0)
                {
                    Settings.CustomResolvers = string.Join(", ", list.ToArray());
                    Settings.ResolverMode = "custom";
                    SaveSettings();
                }
            }
            OnLog("Server added after confirmation (selected; it does not connect by itself).");
            return null;
        }

        public sealed class SubscriptionPreview
        {
            public string Url { get; set; }
            public List<ServerConfig> Servers { get; set; }
            public int Skipped { get; set; }
            public string Error { get; set; }
        }

        // Fetches a NEW subscription link without saving anything and
        // keeps the servers that pass the same checks as a refresh
        // (valid, not a duplicate of a saved server or of an earlier
        // entry in the feed).
        public async Task<SubscriptionPreview> PreviewSubscriptionAsync(string rawUrl)
        {
            string url = (rawUrl ?? string.Empty).Trim();
            var preview = new SubscriptionPreview { Url = url, Servers = new List<ServerConfig>() };
            if (!SubscriptionClient.IsValidSubscriptionUrl(url))
            {
                preview.Error = Strings.Get("sub_err_new");
                return preview;
            }
            OnLog("New subscription: fetching for confirmation (host: " + SafeHost(url) + ").");
            try
            {
                bool connected = Connection != null && Connection.IsConnected;
                int proxyPort = connected ? Settings.HttpPort : 0;
                string proxyUser = connected && Settings.ProxyAuthEnabled ? Settings.ProxyUser : null;
                string proxyPass = connected && Settings.ProxyAuthEnabled ? Settings.ProxyPassword : null;
                SubscriptionClient.FetchResult fetched =
                    await SubscriptionClient.FetchAsync(url, proxyPort, proxyUser, proxyPass,
                        route => OnLog("Subscription fetch route: " + route + " (host: " + SafeHost(url) + ")."))
                        .ConfigureAwait(false);
                preview.Skipped = fetched.Skipped;
                var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (StoredServer s in ServersSnapshot()) taken.Add(s.Zone + "|" + s.Pubkey);
                foreach (ServerConfig cfg in fetched.Configs)
                {
                    if (!taken.Add(cfg.Zone + "|" + cfg.Pubkey)) { preview.Skipped++; continue; }
                    preview.Servers.Add(cfg);
                }
                if (preview.Servers.Count == 0) preview.Error = Strings.Get("sub_none_usable");
            }
            catch (Exception ex)
            {
                OnLog("ERROR: subscription fetch failed (host: " + SafeHost(url) + "): " + ex.Message);
                preview.Error = Strings.F("sub_failed", "e", ex.Message);
            }
            return preview;
        }

        // The user confirmed "Add this subscription?": save the link and
        // its staged servers (duplicates checked again: the list may
        // have changed), select the first one.
        public int ConfirmAddSubscription(SubscriptionPreview preview)
        {
            if (preview == null || string.IsNullOrEmpty(preview.Url)) return 0;
            StoredSubscription sub;
            var added = new List<StoredServer>();
            lock (_lock)
            {
                foreach (StoredSubscription existing in Subscriptions)
                {
                    if (string.Equals(existing.Url, preview.Url, StringComparison.Ordinal)) return 0;
                }
                sub = new StoredSubscription
                {
                    Id = SubscriptionStore.NextId(Subscriptions),
                    Url = preview.Url,
                    CreatedTicks = DateTime.UtcNow.Ticks,
                    LastUpdatedTicks = DateTime.UtcNow.Ticks
                };
                Subscriptions.Add(sub);
                var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (StoredServer s in Servers) taken.Add(s.Zone + "|" + s.Pubkey);
                int nextId = ServerStore.NextId(Servers);
                foreach (ServerConfig cfg in preview.Servers)
                {
                    if (!taken.Add(cfg.Zone + "|" + cfg.Pubkey)) continue;
                    StoredServer server = StoredServer.FromConfig(cfg, nextId++, true, preview.Url, sub.Id);
                    if (string.IsNullOrWhiteSpace(server.Name)) server.Name = server.Zone;
                    Servers.Add(server);
                    added.Add(server);
                }
                sub.ServerCount = added.Count;
            }
            SaveSubscriptions();
            SaveServers();
            RaiseSubscriptionsChanged();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
            if (added.Count > 0) SelectServer(added[0].Id);
            OnLog("Subscription added after confirmation (host: " + SafeHost(preview.Url) + "): " +
                  added.Count + " servers; the first one is selected.");
            return added.Count;
        }
    
        // Backup restore (BackupManager.Restore): merge subscriptions
        // (same URL -> skipped, its servers stay linked to the existing
        // one) and servers (invalid, or same zone + key as one already
        // here or earlier in the file -> skipped), in the file's order.
        // Returns the id of the file's selected server (by zone + key),
        // or 0.
        internal int RestoreServersAndSubscriptions(BackupManager.Backup backup, List<string> validUrls,
            Dictionary<string, long?> lastUpdatedByUrl, BackupManager.RestoreResult result)
        {
            int selectId = 0;
            lock (_lock)
            {
                var subIdByUrl = new Dictionary<string, int>(StringComparer.Ordinal);
                var newSubs = new Dictionary<int, StoredSubscription>();
                foreach (string url in validUrls)
                {
                    StoredSubscription existing = null;
                    foreach (StoredSubscription sub in Subscriptions)
                        if (string.Equals(sub.Url, url, StringComparison.Ordinal)) existing = sub;
                    if (existing != null)
                    {
                        subIdByUrl[url] = existing.Id;
                        result.SubscriptionsSkipped++;
                        continue;
                    }
                    long? lastMs;
                    lastUpdatedByUrl.TryGetValue(url, out lastMs);
                    var created = new StoredSubscription
                    {
                        Id = SubscriptionStore.NextId(Subscriptions),
                        Url = url,
                        CreatedTicks = DateTime.UtcNow.Ticks,
                        LastUpdatedTicks = lastMs.HasValue ? BackupManager.MsToTicksPublic(lastMs.Value) : 0,
                        ServerCount = 0
                    };
                    Subscriptions.Add(created);
                    subIdByUrl[url] = created.Id;
                    newSubs[created.Id] = created;
                    result.SubscriptionsAdded++;
                }

                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (StoredServer s in Servers) known.Add((s.Zone ?? string.Empty).Trim() + "|" + (s.Pubkey ?? string.Empty).Trim());
                int nextId = ServerStore.NextId(Servers);
                foreach (BackupManager.BackupServer b in backup.Servers)
                {
                    string zone = (b.Zone ?? string.Empty).Trim();
                    string key = (b.Pubkey ?? string.Empty).Trim();
                    if (!BackupManager.IsValidServer(zone, key) || !known.Add(zone + "|" + key))
                    {
                        result.ServersSkipped++;
                        continue;
                    }
                    int subId = 0;
                    string url = b.SubscriptionUrl == null ? null : b.SubscriptionUrl.Trim();
                    if (url != null) subIdByUrl.TryGetValue(url, out subId);
                    var server = new StoredServer
                    {
                        Id = nextId++,
                        Name = BackupManager.CleanName(b.Name, zone),
                        Zone = zone,
                        Pubkey = key,
                        SubscriptionId = subId,
                        IsSubscription = subId != 0,
                        SubscriptionUrl = subId != 0 ? url : string.Empty
                    };
                    Servers.Add(server);
                    result.ServersAdded++;
                    StoredSubscription ns;
                    if (subId != 0 && newSubs.TryGetValue(subId, out ns)) ns.ServerCount++;
                }

                if (!string.IsNullOrEmpty(backup.ActiveZone) && !string.IsNullOrEmpty(backup.ActivePubkey))
                {
                    string zone = backup.ActiveZone.Trim();
                    string key = backup.ActivePubkey.Trim();
                    foreach (StoredServer s in Servers)
                    {
                        if (string.Equals((s.Zone ?? string.Empty).Trim(), zone, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals((s.Pubkey ?? string.Empty).Trim(), key, StringComparison.Ordinal))
                        {
                            selectId = s.Id;
                            break;
                        }
                    }
                }
            }
            SaveSubscriptions();
            SaveServers();
            RaiseSubscriptionsChanged();
            if (ServersChanged != null) ServersChanged(this, EventArgs.Empty);
            if (SelectedServerChanged != null) SelectedServerChanged(this, EventArgs.Empty);
            OnLog("Backup restored: servers " + result.ServersAdded + " added, " + result.ServersSkipped +
                  " skipped; subscriptions " + result.SubscriptionsAdded + " added, " + result.SubscriptionsSkipped + " skipped.");
            return selectId;
        }
    }
}
