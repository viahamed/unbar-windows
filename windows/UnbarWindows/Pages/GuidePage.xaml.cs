using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Full Guide / Help page (1.0.5): a search box that filters the topic
    // list as you type, a three-step quick start, the topic list from the
    // preview Space's HELP_TOPICS (same 18 topics, same order, same short
    // bodies — English), each expanding/collapsing on click, and a support
    // section with copyable links. The bodies are honest about Windows:
    // proxy-only, no VPN mode, no kill switch, no "Protected" claim, the
    // SOCKS proxy is not set by the system-proxy button for apps that
    // ignore it, and the proxy password is per-install random, DPAPI-
    // stored, and never put in a link.
    public partial class GuidePage : UserControl, IPageRefreshable
    {
        // One topic. Paragraphs starting with "code:" render monospace,
        // "link:" renders as a copyable address; Keys is used only by the
        // Keyboard shortcuts topic.
        private sealed class Topic
        {
            public string Id;
            public string Title;
            public string[] Body;
            public string[][] Keys;
        }

        private sealed class TopicWidgets
        {
            public StackPanel Body;
            public TextBlock Chevron;
        }

        // Same 18 topics, same order as HELP_TOPICS in the preview Space.
        private static readonly Topic[] Topics = new[]
        {
            new Topic { Id = "home", Title = "Home: the status bar & connecting", Body = new[]
            {
                "The status bar at the top of Home shows whether the tunnel is up and which server you are on; the Connect / Disconnect button in the same bar connects or disconnects. If no server is configured, add your own server first — the app ships with none.",
                "While connected, the bar shows the server's name, its IP address, and its country flag and tag. The country is looked up from the server's IP, so it tells you where your traffic exits.",
                "The “Proxy mode” badge next to the bar is a reminder that the Windows edition is proxy-only, with no VPN mode: only apps where you set the proxy send their traffic through the tunnel."
            } },
            new Topic { Id = "proxy", Title = "The local proxy card (SOCKS5 & HTTP)", Body = new[]
            {
                "The SOCKS5 row is the main proxy address: socks5://127.0.0.1:1080. The Copy button copies that plain address, with no username or password. The proxy listens only on this device (localhost). You can change the port in the box beside the row; the change applies from the next connection, and the copied address is always built from the currently saved port.",
                "The HTTP row is the http://127.0.0.1:8080 proxy, for apps that take an HTTP proxy; its Copy button copies that plain address the same way. Its port can be changed too. The Windows system proxy uses this same HTTP address.",
                "The “Set system proxy” button sits directly below this card, outside it: pressing it sets the Windows HTTP and HTTPS proxy to 127.0.0.1:8080, with local addresses excepted, so browsers and apps that follow the system settings go through the tunnel. While the system proxy is set, the same button becomes “Restore system proxy”, and pressing it brings back the previous Windows settings. Pressing Connect also sets the system proxy automatically, and Disconnect or exiting the app restores it automatically — the button always shows the current state. To its right sits the “Set Telegram proxy” button: pressing it shows the SOCKS details (127.0.0.1, the currently saved port, username and password) in a dialog to type into Telegram by hand; the password is never placed in a link and never leaves the device.",
                "The username and password at the top of the card are shared by both proxies, and since 1.0.5 they sit behind the “Show proxy username & password” switch: they are visible only while it is on and fold away when it is off. They were generated randomly at install time and are different on every machine. You can change both: the Save button turns blue while something has changed and goes gray and disabled after saving. Neither can be left empty, and they are kept only on this device with DPAPI."
            } },
            new Topic { Id = "stats", Title = "The connection stat cards", Body = new[]
            {
                "Download and upload — live speeds on the wire, as actually sent through the tunnel.",
                "Latency — the round-trip time to your server, measured through the tunnel. Lower is better; under 200 ms feels fast.",
                "Active resolvers — how many resolvers are currently carrying traffic. Dead ones are replaced automatically, so there is no need to scan again.",
                "Connection quality — a score from 0 to 100 built from path health, latency and loss. The card shows the same score in five bars: more lit bars, a better connection.",
                "Session total — how much data this session has carried, up and down combined. It keeps counting across reconnects.",
                "Connection time — how long the current session has been up. It restarts on every reconnect.",
                "Streams — how many streams the tunnel is currently carrying. More streams usually means more apps or downloads active.",
                "Today and this month — how much data the tunnel has carried today; the today counter resets at midnight, and the total for this month is shown beside it."
            } },
            new Topic { Id = "add", Title = "Adding a server", Body = new[]
            {
                "Unbar ships with no pre-configured server; to connect you need your own — the one you installed with unbar-server on your VPS.",
                "On the Servers page, the Add button gives you two ways in: Import config (paste an unbar:// link or JSON), and Add server to type the name, zone and Ed25519 public key by hand.",
                "If you have a subscription link, paste it into the Subscription card at the top of the same page; subscription servers update automatically and only HTTPS links are accepted.",
                "Before confirming any new server, check its details and key fingerprint. A new server is never activated automatically — choosing it is always up to you.",
                "Adding by hand: enter the server name, zone, and the server's public key. Without a server, you cannot connect. Tip: keep the tunnel domain (zone) short — every DNS query carries the zone name, so a shorter name leaves more room for data in each query.",
                "Importing: instead of typing the details, paste an unbar:// link or a JSON config; a confirmation shows the server name, zone and key fingerprint — check them, then confirm. The server is added but never activated: select it yourself. The Windows edition has no QR scanning; import and export work with links only."
            } },
            new Topic { Id = "servers", Title = "Server cards: selecting, testing & managing", Body = new[]
            {
                "Each server card shows the name, country flag, zone, the latest latency test and a health state, plus a Subscription badge for servers that came from a subscription. Click the card body to select it; the connection uses that server.",
                "The Test button on a card measures how fast that server responds, and Test all at the top of the page measures every server. The page also has the two new 1.0.5 switches: Fastest (off by default) tests your servers on every connect and uses the fastest one — turning it on also picks the fastest once, right away; Auto-switch (on by default) reconnects or moves to the fastest other healthy server when the connected server sends no signed answer for about 45 seconds, and a failed server rests for a while — it needs two or more servers.",
                "The Edit button changes the name, zone and public key. The Delete button removes the server for good; it cannot be undone.",
                "The Export button gives the server's config as an unbar:// link to copy and import elsewhere; the local proxy password never appears in it. The Windows edition has no QR export.",
                "The Subscription card at the top of the page: enter a subscription link and the server list updates automatically from that link; only HTTPS links are accepted. Subscription servers are kept separate from your manual servers and are replaced on every update, while servers you added by hand are left untouched. The “Auto-update when the app opens” switch lives in the same card."
            } },
            new Topic { Id = "setup-server", Title = "Setting up your server & the Telegram bot", Body = new[]
            {
                "Unbar ships with no ready-made server; before you can add a server in this app, you first set up your own. You need a Linux VPS with systemd and root access, plus a domain whose DNS you manage yourself. Setup is done with the open-source unbar-server script: it installs Soar on port 53, gets an HTTPS certificate for the subscription file, and at the end gives you a subscription link and an unbar:// link to enter on the Servers page.",
                "Before installing, create these records in your domain's DNS panel (the zone r.example.com and the subdomain sub.example.com are only examples) and open ports 53/udp and 53/tcp — and in Caddy mode also 80/tcp and the HTTPS port (443 by default) — in your firewall and cloud Security Group. If your domain is on Cloudflare, the records must be DNS only (grey cloud), not Proxied:",
                "code:NS r.example.com -> ns.example.com · A ns.example.com -> <SERVER_IP> · A sub.example.com -> <SERVER_IP>",
                "Option 1 — install directly on the VPS: this one command fetches the script from the unbar-server repo and opens the interactive menu; the downloaded script is checked against its published SHA-256 before it runs, and if it doesn't match, the install stops and the previous version is left untouched. Then the setup wizard asks, in order, for the tunnel zone, the subscription-file subdomain and the server name, and from then on the server is managed with sudo unbar:",
                "code:curl -fsSL https://raw.githubusercontent.com/viahamed/unbar-server/latest/install.sh | sudo bash",
                "Option 2 — the Unbar-Server Telegram bot: if you'd rather not use SSH and a terminal, the @UnbarServerBot bot does the same install step by step inside Telegram; it asks for the server IP and password each time and wipes the password from memory right after the job. It can also create the Cloudflare DNS records itself: at the “DNS records” step choose “Automatic with Cloudflare” and give it an API Token with only Zone › DNS › Edit access on that same domain; the token is not stored, and you should revoke it after the install. After installing, the bot's “Server management” section is there for status, links and managing the server.",
                "Both options end at exactly the same server with the same output; pick whichever is simpler for you. The full step-by-step guide is on the server page of the Unbar website (unbar.cc/server.html) and in the server script repo:",
                "link:https://github.com/viahamed/unbar-server",
                "link:https://t.me/UnbarServerBot"
            } },
            new Topic { Id = "connect", Title = "Connecting & setting the proxy in apps", Body = new[]
            {
                "On the Home page, pick a server and press Connect. When the status bar turns blue and the tag says “Proxy ready”, the tunnel is up and the server's exit IP is shown. The Windows edition never claims “Protected”, because it has no VPN mode: only apps where the proxy is set go through the tunnel. While connecting, no direct traffic slips out either.",
                "The Windows edition has no VPN mode: it runs a local SOCKS5 proxy (127.0.0.1:1080 by default), and only apps where you set this proxy send their traffic through the tunnel. The Copy button next to the proxy address copies the full link for you, username and password included.",
                "Alongside SOCKS there is an HTTP proxy on 127.0.0.1:8080 (both ports can be changed) that uses the same username and password as SOCKS; that username and password were generated randomly at install time and are different on every machine, but you can change and save them in the proxy card on the Home page or in Settings.",
                "Pressing Connect sets the Windows HTTP and HTTPS proxy to 127.0.0.1:8080 automatically, with local-network exceptions, so browsers and most apps use the tunnel. The “Set system proxy” button below the local proxy card on the Home page does the same thing manually, and turns into “Restore system proxy” while the system proxy is set. On disconnect, exit, or a crash, the previous Windows proxy settings are restored automatically so your internet is not left broken.",
                "Closing the window with the × button does not quit the app: the window goes to the system tray (next to the clock) and the proxy stays on. Full exit is only from the right-click menu of the Ub tray icon.",
                "Firefox: open Settings → General → Network Settings → Settings, choose Manual proxy configuration, set SOCKS Host to 127.0.0.1 and port 1080, select SOCKS v5 and enable “Proxy DNS when using SOCKS v5” so DNS goes through the tunnel too.",
                "Chrome and Edge have no built-in SOCKS setting; launch them with this flag, or use a proxy-manager extension:",
                "code:--proxy-server=socks5://127.0.0.1:1080",
                "Chrome and Edge ask for the proxy username and password on every launch; Firefox can save it.",
                "Telegram Desktop and many other apps accept a SOCKS5 proxy in their connection settings; enter the same 127.0.0.1 address and port 1080."
            } },
            new Topic { Id = "scan", Title = "Resolver scan", Body = new[]
            {
                "The DNS tunnel passes through public resolvers on your network, and connection quality depends on them. The scan works in three stages — DNS & RTT screening, the Soar handshake, and saving verified paths — to find the healthiest resolvers for your current network.",
                "Whenever your network changes (new Wi-Fi or ISP) or the connection feels slow, run a fresh scan from the Resolver scan card on the Home page. The app remembers healthy resolvers separately for each network.",
                "The default mode is the built-in list of 2,462 resolvers. In Settings you can switch to a custom list or import an IP file, and choose whether scans run over UDP only or UDP+TCP.",
                "“Scan over” in Settings picks the transport: UDP (default) or UDP + TCP, which also keeps resolvers that answer only over TCP/53 — the scan takes longer. Each saved resolver shows a tag for the transport that verified it: UDP, TCP or UDP·TCP; it is listed once even when it has both paths.",
                "In Custom and Import modes the scan card shows how many resolvers your list gives. Active resolvers manage themselves, too: ones that die are replaced automatically, so there is no need to scan again.",
                "Healthy resolvers can be copied, just like on Android: after a scan finishes, the list of healthy resolvers appears under the scan card — tap any resolver (or the copy button next to it) to copy it in full IP:53 form, or use “Copy all” to copy every healthy resolver at once, one per line. The same list is in Settings, under “Saved resolvers for this network”."
            } },
            new Topic { Id = "set-proxy", Title = "Settings: local proxy", Body = new[]
            {
                "The SOCKS port and HTTP port are the same ports as in the Home proxy card and can be changed in either place; a change applies from the next connection.",
                "The proxy username and password can be edited here too: they were generated randomly at install time, are different on every machine, are stored with DPAPI, and never appear in config exports. They cannot be saved empty either.",
                "“Allow connections from the local network (LAN)” is off by default; when on, other devices on your network can also use the proxy.",
                "“Run when I sign in to Windows” starts Unbar with Windows and keeps the proxy ready; you still start the tunnel yourself."
            } },
            new Topic { Id = "set-conn", Title = "Settings: connection", Body = new[]
            {
                "TCP mode — adds a TCP/53 path for every resolver next to UDP. It helps when UDP is blocked, but uses more resources. When off, TCP is used only where UDP fails. It applies on the next connect.",
                "DNS answer size — the maximum size of each DNS answer (default Auto). Auto probes up to 1232 bytes and picks the best value; the manual choices 512, 752 and 992 cap it lower (the tunnel works in 48-byte steps). With Auto on and connected, a line under the chips shows how many bytes Auto is using right now. Change it only if you have a problem; a change applies on the next connect.",
                "Tunnel MTU — the size of each tunnel packet; Auto is best for most networks, with a one-line explanation under it. The Network test lives in this section too, and suggests the best TCP mode and answer size for your current network.",
                "Answers to DNS lookups are cached; if the tunnel drops for a moment, names resolved in the last day still answer so apps keep working."
            } },
            new Topic { Id = "set-res", Title = "Settings: resolvers", Body = new[]
            {
                "Resolvers are the DNS servers the tunnel uses. Built-in uses the built-in list of Iranian resolvers; in Custom mode only the resolvers you entered yourself are used; Import uses only the list loaded from a .txt file (single IPs and ranges, such as 0.0.0.0/24, cleaned and sorted automatically).",
                "Built-in remembers the healthy resolvers separately for each network, so reconnecting on a known network starts from resolvers that worked there. In 1.0.5 each list — Built-in, Custom and Import — keeps its own verified pool, shown in the same Saved resolvers box; a UDP+TCP scan also verifies over TCP the resolvers that answered over both.",
                "The “Saved resolvers for this network” list shows the verified resolvers for the current network with their transport tag (UDP, TCP or UDP·TCP) and response time. The Scan button in this section runs the same three-stage scan as the Home card, right here. Tap any resolver to copy it in full IP:53 form, or use the “Copy all” button to put the whole list on the clipboard — just like on Android."
            } },
            new Topic { Id = "set-routing", Title = "Settings: routing & bandwidth", Body = new[]
            {
                "Iran geo bypass (Iranian sites & IPs) — off by default. It connects Iranian domains and IPs, and Iranian sites outside .ir, directly without sending them through the tunnel, so domestic sites open faster. If the direct connection fails within 5 seconds, it falls back to the tunnel. Your real IP is visible to those sites. The lists are not bundled: they download through the tunnel after the first connect, and this section shows their version and last update.",
                "Custom bypass list — write the domains or IPs you want to keep out of the tunnel here, one per line. These always go direct.",
                "Bandwidth limit — limits the maximum upload and download speed of the tunnel, in KB/s. 0 means no limit."
            } },
            new Topic { Id = "set-system", Title = "Settings: appearance, system & diagnostics", Body = new[]
            {
                "Language — the default language is the system language: Persian if Windows is Persian, otherwise English, and you can change it here any time. The theme has three options: System, Light and Dark.",
                "“Show speed in the taskbar” shows the live tunnel speed next to the Windows clock.",
                "Diagnostic logs — off by default; they stay only on this device, are never uploaded, and traffic destinations are not recorded in them. The log page shows connection events, errors and warnings, with Copy and Clear buttons.",
                "Path troubleshooting — shows the resolver paths the tunnel uses, with their state, transport (UDP/TCP) and response time. The “Copy for support” button puts the whole report on the clipboard to send to support; tap any path to copy that resolver in full IP:53 form, or use “Copy all” for every resolver at once.",
                "Connection history — previous sessions on this device, with the server name, time, duration and data used.",
                "Check for a new version — it only checks and gives a download link; the app never updates itself automatically."
            } },
            new Topic { Id = "nettest", Title = "Network test (new in 1.0.5)", Body = new[]
            {
                "In Settings, under Connection, the Network test checks each resolver step by step to see what gets through on the current network: plain DNS, DNS reaching your server over UDP and TCP, and a real tunnel handshake. It works whether or not you are connected, and it changes nothing.",
                "The test suggests a TCP mode and the exact answer size the tunnel reached (48-byte steps from 512 to 1232 — for example 1088, where 1232 means Auto), not rounded down to 512, 752 or 992. “Use for this network” saves those settings for that network only and applies them on every connect there (up to 16 networks); Forget removes them, and other networks keep your global settings.",
                "The test report lists resolver addresses only, never your server's address or key, so you can copy it and send it to support.",
                "Note: DNS-tunnel traffic can be recognised as a tunnel; Unbar does not hide that fact."
            } },
            new Topic { Id = "geo", Title = "Iran geo bypass & the geo files (1.0.5)", Body = new[]
            {
                "In 1.0.5 the Iran geo bypass grew broader: new IP ranges and a large list of Iranian sites outside .ir connect directly too. The option is now labelled “Iran geo bypass (Iranian sites & IPs)” and is still off by default.",
                "The lists are not bundled, so the app stays small: they download once through the tunnel after the first connect, and after that only when you press “Update geo files” in Settings → Routing. That section shows the lists' version and last update, and a download error is shown as a short, clear message.",
                "While you are connected, the update check and the geo list downloads go through the tunnel, and are not retried outside it if they fail."
            } },
            new Topic { Id = "fix", Title = "Troubleshooting", Body = new[]
            {
                "Won't connect? First make sure a server is selected and its zone and public key are correct; the Test button on the server card checks whether it is reachable.",
                "Slow or dropping? Run a fresh scan, turn on Fastest on the Servers page, run the Network test in Settings → Connection to see what gets through on this network, and if your network blocks UDP, turn on TCP mode in Settings — it helps, but uses more resources.",
                "One site won't open while others work? Check that the app itself has the SOCKS5 proxy set and that DNS goes through the proxy; in Firefox, “Proxy DNS when using SOCKS v5” must be on.",
                "Settings such as the port and DNS answer size apply from the next connection; disconnect and reconnect once after changing them.",
                "Still stuck? Turn on Diagnostic logs in Settings, try again, and copy the report from Path troubleshooting to send to support."
            } },
            new Topic { Id = "privacy", Title = "Privacy & security", Body = new[]
            {
                "Unbar has no account and no tracking. Logs are off by default, stay only on this device, are never uploaded, and traffic destinations are not recorded in them.",
                "The proxy username and password are generated randomly at install time and are different on every machine; they are kept on this device with DPAPI and never appear in config exports.",
                "“Allow connections from the local network (LAN)” is off by default; turn it on only when you want other devices on your network to use your proxy too.",
                "“Iran direct bypass” is off by default as well; when on, .ir domains and Iranian IP ranges connect directly and your real IP is visible to them."
            } },
            new Topic { Id = "keys", Title = "Keyboard shortcuts", Body = null, Keys = new[]
            {
                new[] { "F1", "Open this guide" },
                new[] { "Esc", "Close open dialogs" },
                new[] { "Tab · Shift + Tab", "Move between buttons and fields" },
                new[] { "Enter · Space", "Activate the focused button" }
            } }
        };

        private readonly Dictionary<string, TopicWidgets> _widgets =
            new Dictionary<string, TopicWidgets>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Border> _topicBorders =
            new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        private string _openTopicId = "home";

        public GuidePage()
        {
            InitializeComponent();
            BuildTopics();
            SearchBox.Text = string.Empty;
        }

        public void Refresh()
        {
            // Nothing live to refresh; the search box keeps its text and
            // the open topic stays open across visits.
        }

        private void BuildTopics()
        {
            foreach (var topic in Topics)
            {
                var border = new Border
                {
                    BorderBrush = (Brush)FindResource("OutlineBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 0, 0, 6),
                    Padding = new Thickness(0)
                };
                var stack = new StackPanel();

                var header = new Button
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(10, 9, 10, 9),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Tag = topic.Id
                };
                var headerGrid = new Grid();
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var title = new TextBlock
                {
                    Text = topic.Title,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var chevron = new TextBlock
                {
                    Text = "▸",
                    FontSize = 13,
                    Foreground = (Brush)FindResource("MutedBrush"),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(title, 0);
                Grid.SetColumn(chevron, 1);
                headerGrid.Children.Add(title);
                headerGrid.Children.Add(chevron);
                header.Content = headerGrid;
                header.Click += TopicHeader_Click;

                var body = new StackPanel
                {
                    Margin = new Thickness(10, 0, 10, 10),
                    Visibility = Visibility.Collapsed
                };
                if (topic.Keys != null)
                {
                    foreach (var key in topic.Keys)
                    {
                        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var desc = new TextBlock
                        {
                            Text = key[1],
                            FontSize = 13,
                            Foreground = (Brush)FindResource("TextBrush"),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        var kbd = new Border
                        {
                            BorderBrush = (Brush)FindResource("OutlineBrush"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(8, 2, 8, 2),
                            Margin = new Thickness(8, 0, 0, 0),
                            Background = (Brush)FindResource("SurfaceVariantBrush")
                        };
                        kbd.Child = new TextBlock
                        {
                            Text = key[0],
                            FontSize = 12,
                            FontFamily = new FontFamily("Consolas"),
                            Foreground = (Brush)FindResource("TextBrush")
                        };
                        Grid.SetColumn(desc, 0);
                        Grid.SetColumn(kbd, 1);
                        row.Children.Add(desc);
                        row.Children.Add(kbd);
                        body.Children.Add(row);
                    }
                }
                else if (topic.Body != null)
                {
                    foreach (var paragraph in topic.Body)
                    {
                        if (paragraph.StartsWith("code:", StringComparison.Ordinal))
                        {
                            body.Children.Add(new TextBlock
                            {
                                Text = paragraph.Substring(5),
                                FontSize = 12,
                                FontFamily = new FontFamily("Consolas"),
                                Foreground = (Brush)FindResource("TextBrush"),
                                Background = (Brush)FindResource("SurfaceVariantBrush"),
                                Padding = new Thickness(8, 6, 8, 6),
                                Margin = new Thickness(0, 4, 0, 4),
                                TextWrapping = TextWrapping.Wrap
                            });
                        }
                        else if (paragraph.StartsWith("link:", StringComparison.Ordinal))
                        {
                            string url = paragraph.Substring(5);
                            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            var box = new TextBox
                            {
                                Text = url,
                                IsReadOnly = true,
                                FontSize = 13,
                                Foreground = (Brush)FindResource("BrandBlue"),
                                Background = Brushes.Transparent,
                                BorderThickness = new Thickness(0),
                                VerticalAlignment = VerticalAlignment.Center
                            };
                            var copy = new Button
                            {
                                Content = "Copy",
                                Style = (Style)FindResource("OutlineButton"),
                                Tag = url
                            };
                            copy.Click += CopyLinkButton_Click;
                            Grid.SetColumn(box, 0);
                            Grid.SetColumn(copy, 1);
                            row.Children.Add(box);
                            row.Children.Add(copy);
                            body.Children.Add(row);
                        }
                        else
                        {
                            body.Children.Add(new TextBlock
                            {
                                Text = paragraph,
                                FontSize = 13,
                                Foreground = (Brush)FindResource("TextBrush"),
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 4, 0, 4)
                            });
                        }
                    }
                }

                stack.Children.Add(header);
                stack.Children.Add(body);
                border.Child = stack;
                TopicsPanel.Children.Add(border);
                _widgets[topic.Id] = new TopicWidgets { Body = body, Chevron = chevron };
                _topicBorders[topic.Id] = border;
            }
            SetOpenTopic(_openTopicId);
        }

        private void SetOpenTopic(string id)
        {
            _openTopicId = id;
            foreach (var kv in _widgets)
            {
                bool open = string.Equals(kv.Key, id, StringComparison.OrdinalIgnoreCase);
                kv.Value.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                kv.Value.Chevron.Text = open ? "▾" : "▸";
            }
        }

        private void TopicHeader_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string id)
            {
                // Clicking the open topic closes it; clicking another
                // opens that one instead (one topic open at a time).
                SetOpenTopic(string.Equals(_openTopicId, id, StringComparison.OrdinalIgnoreCase) ? null : id);
            }
        }

        // ---- Search ----

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = (SearchBox.Text ?? string.Empty).Trim().ToLowerInvariant();
            int shown = 0;
            foreach (var topic in Topics)
            {
                bool match = string.IsNullOrEmpty(query) || TopicMatches(topic, query);
                _topicBorders[topic.Id].Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match)
                {
                    shown++;
                    // While searching, expand every match so the user sees
                    // the text; with no query, restore the single open topic.
                    _widgets[topic.Id].Body.Visibility = string.IsNullOrEmpty(query)
                        ? (string.Equals(topic.Id, _openTopicId, StringComparison.OrdinalIgnoreCase)
                            ? Visibility.Visible : Visibility.Collapsed)
                        : Visibility.Visible;
                    _widgets[topic.Id].Chevron.Text = _widgets[topic.Id].Body.Visibility == Visibility.Visible ? "▾" : "▸";
                }
            }
            NoResultsText.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool TopicMatches(Topic topic, string query)
        {
            if (topic.Title.ToLowerInvariant().Contains(query)) return true;
            if (topic.Body != null)
            {
                foreach (var p in topic.Body)
                {
                    if (p.ToLowerInvariant().Contains(query)) return true;
                }
            }
            if (topic.Keys != null)
            {
                foreach (var key in topic.Keys)
                {
                    if (key[0].ToLowerInvariant().Contains(query) || key[1].ToLowerInvariant().Contains(query)) return true;
                }
            }
            return false;
        }

        // ---- Quick start + support ----

        private void AddServerButton_Click(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this) as MainWindow;
            if (window != null) window.ShowPage("servers");
        }

        private void GoHomeButton_Click(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this) as MainWindow;
            if (window != null) window.ShowPage("home");
        }

        private void CopyProxyButton_Click(object sender, RoutedEventArgs e)
        {
            // Plain address only — no username or password in the copy.
            Clipboard.SetText("socks5://127.0.0.1:" + AppState.Current.Settings.SocksPort);
        }

        private void CopyLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string url)
            {
                Clipboard.SetText(url);
            }
        }
    }
}
