using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Full Guide / Help page (1.0.6): a search box that filters the topic
    // list as you type, a three-step quick start, the topic list (21 topics,
    // same order in Persian and English), each expanding/collapsing
    // on click, and a support
    // section with About-style link rows. The bodies are honest about Windows:
    // VPN is full-tunnel only after verification; Proxy never claims
    // "Protected", the
    // SOCKS proxy is not set by the system-proxy button for apps that
    // ignore it, and the proxy password is per-install random and
    // DPAPI-stored; it reaches Telegram only via the local tg:// link
    // after the user's confirmation.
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

        // 21 topics; TopicsFa below mirrors this order exactly.
        private static readonly Topic[] Topics = new[]
        {
            new Topic { Id = "home", Title = "Home: the status bar & connecting",
                Body = new[]
                {
                    "The status bar at the top of Home shows the selected server and the connection state, and the Connect / Disconnect button sits in the same bar. If no server is configured yet, Home asks you to add one first — Unbar ships with no ready-made server.",
                    "While connected, the bar shows the server name, then the country\u2019s full name (for example Germany) with the server\u2019s IP beside it in a lighter colour. The country is looked up from the server IP, so it tells you where your traffic exits. The zone address is not shown here.",
                    "The tag at the end of the bar is honest about the selected mode. In Proxy mode it says “Proxy ready” only when the tunnel is up and the local proxy is answering, and it never says “Protected”. In VPN mode it says “Protected” only after the tunnel is authenticated and Wintun, routes, DNS and the kill switch have been verified. While connecting or authenticating it says so, and if the server stops answering it warns you instead of pretending everything is fine.",
                } },
            new Topic { Id = "mode", Title = "Connection mode: VPN & Proxy",
                Body = new[]
                {
                    "Choose the connection mode in the sidebar under the Unbar logo, below “Connection mode”. VPN is blue and Proxy is orange, like Android. The choice is saved, and the two modes are never active together.",
                    "VPN sends the computer's TCP traffic and DNS through the tunnel, including apps that have no SOCKS5 or HTTP setting. IPv4 and IPv6 are both captured; if the server has no IPv6 exit, IPv6 stays blocked inside the tunnel and apps fall back to IPv4 instead of leaking directly.",
                    "VPN needs the limited Unbar VPN service installed for all users. The interface itself runs without administrator rights and does not ask for UAC on every connect. A per-user or portable copy stays Proxy-only until the all-users installation provides the service.",
                    "In Settings → VPN, Kill switch blocks direct traffic if the tunnel or service fails, and Local network direct keeps printers, file shares and other LAN devices reachable outside the tunnel — it only takes effect while the kill switch is on, and DNS leaks are blocked either way. Iran geo bypass stays in Routing and behaves the same in VPN and Proxy modes.",
                    "Proxy mode is the local SOCKS5 and HTTP proxy: only apps where the proxy is set, or that follow the Windows system proxy, use the tunnel. Its tag says “Proxy ready”, never “Protected”.",
                    "Switching while connected stops the current mode and starts the other mode with the same server. If switching fails, Unbar stays disconnected rather than silently falling back to a direct connection. General UDP, live voice, games and QUIC are not carried by the DNS tunnel; DNS is handled, and other UDP is blocked so apps can fall back to TCP where they support it.",
                    "If VPN mode will not start, try connecting once more so the error is fresh in the log, then export it from Settings → Logs & troubleshooting and send that file to support; it contains no secrets. Never send the hev-socks5-tunnel.yml file from the ProgramData folder — it holds a temporary connection credential.",
                } },
            new Topic { Id = "proxy", Title = "The local proxy card (SOCKS5 & HTTP)",
                Body = new[]
                {
                    "The Local proxy card on Home has two small cards side by side: SOCKS5 and HTTP. Each shows its full address, for example 127.0.0.1:1080 for SOCKS5 and 127.0.0.1:8080 for HTTP, with a copy icon at the right of the address. Copying gives the plain address only, with no username or password. The tag on the card shows whether the proxy is running or stopped.",
                    "Ports are changed only in Settings, in the Local proxy section, where the SOCKS5 port and HTTP port sit on one line. Home always shows the current addresses with the saved ports, and a port change applies from the next connection.",
                    "Below the two cards are the proxy username and password, behind the “Show username & password” switch. They are shared by both proxies, were generated randomly on this machine, and are stored only on this device with DPAPI. You can change them and press Save; the Show button reveals the password while you type. Neither field can be saved empty while authentication is on.",
                    "Authentication can be turned off in Settings with “Require password”. When it is off, the credential fields grey out, the stored password is kept for later, and the proxy works without a username or password from the next connection. Keep authentication on unless you have a reason not to, especially with LAN on.",
                    "Inside the same card are the “Set system proxy” and “Set Telegram proxy” buttons. Set system proxy points the Windows HTTP and HTTPS proxy at the local HTTP address, with local addresses excepted, so browsers and apps that follow the system settings use the tunnel; while it is set, the button becomes “Restore system proxy”. Connect sets it automatically, and Disconnect or exiting the app restores the previous Windows settings.",
                    "Set Telegram proxy first asks for confirmation, then opens Telegram Desktop with the standard proxy link for 127.0.0.1, the saved SOCKS5 port and, while authentication is on, the username and password, so Telegram can add and enable the proxy. The password is not shown in the confirmation, and if you edited the credentials without saving, the app asks you to save first instead of using old values.",
                    "The same confirmation can show a QR code for a phone: it carries this computer's LAN address and the SOCKS5 port, so a phone on the same Wi-Fi can scan it and add the proxy. The QR appears only while LAN is on in Settings; without LAN, the confirmation tells you to enable it first. The QR is shown only in that window and is never saved or logged.",
                } },
            new Topic { Id = "stats", Title = "The connection stat cards",
                Body = new[]
                {
                    "Download and upload — the live speed through the tunnel right now.",
                    "Latency — the round-trip time to your server through the tunnel. Lower is better; under 200 ms feels fast.",
                    "Active resolvers — how many resolvers are currently carrying traffic. Ones that die are replaced automatically, so there is no need to scan again.",
                    "Connection quality — five bars built from path health, latency and loss; more lit bars mean a better connection. A DNS tunnel's normal latency of about 300 ms costs no bars, and a server that sends no signed answer for 10 seconds drops to one bar. While disconnected, connecting or authenticating, the card shows “—” like the other cards, and the bars appear only once the proxy is ready.",
                    "Session total — how much data this session has carried, up and down together. Like your data plan, it counts every DNS byte on the network — queries, answers, empty polls, resends and headers — not only the data inside them, so it is larger than the speeds add up to.",
                    "Connection time — how long the current session has been up. It restarts on every reconnect.",
                    "Streams — how many streams the tunnel is carrying now. More streams usually means more apps or downloads are active.",
                    "Usage today and this month — every DNS byte the tunnel carried today and in this month, counted the same way as the session total and kept on this device. The today counter resets at midnight.",
                } },
            new Topic { Id = "add", Title = "Adding a server",
                Body = new[]
                {
                    "Unbar ships with no pre-configured server. To connect, you need your own server — the one you installed with unbar-server on your VPS.",
                    "On the Servers page, press Add. A window opens with three modes: Import config, Manual server and Subscription, and each mode has its own fields. Manual server takes an optional name, the zone and the server public key; the key must be Base64 for exactly 32 bytes, and a duplicate zone and key is rejected. There is no QR scanning for adding servers in the Windows edition.",
                    "Import config accepts an unbar:// link or a JSON config, and Manual server checks the entry the same way. Before anything is saved, “Add this server?” shows the server name, its zone and the key fingerprint (the first 16 characters of the SHA-256 of the key, the same on Android); check them, then confirm. The server is added and selected, ready to connect or scan; it never connects by itself. If the link carries resolvers, they become your Custom list, and the window says so.",
                    "Subscription takes an HTTPS subscription link. A new link is fetched first and nothing is saved: “Add this subscription?” shows the link's host and every server it carries with its zone and key fingerprint; only Add saves the subscription and its servers, and the first one is selected. You can add several subscriptions, and each one keeps its own servers. Adding the same link again refreshes the existing subscription instead of creating a duplicate.",
                    "Tip: keep the tunnel domain (zone) short — every DNS query carries the zone name, so a shorter name leaves more room for data in each query.",
                    "A server whose zone and public key already exist in your list is rejected as a duplicate, so the same server never appears twice.",
                } },
            new Topic { Id = "servers", Title = "Servers: subscriptions, testing & managing",
                Body = new[]
                {
                    "Each server card shows the name, country code tag, zone, the latest latency test and a health state, plus a Subscription badge for servers that came from a subscription. Click a card to select that server for the next connection.",
                    "Test on a card measures that server through a trial tunnel, and Test all at the top measures every server; manual tests only record latency and health, they never change your selection. Fastest and Auto switch are independent and both off until you turn them on. Fastest tests your servers on every manual connect and selects the fastest reachable one; turning it on also picks the fastest once, right away, and turning it off while it is measuring cancels the pick, leaving your selection unchanged. Auto switch watches the connected server, in VPN and Proxy mode alike: when it sends no signed answer for about 45 seconds, Unbar reconnects it or moves the session to another saved server (your own first, then healthy ones by latency), and a connect that fails moves on to the next server. It needs two or more servers, a failed server rests for a while, and turning it off cancels a pending move. Auto switch changes only the session server shown on Home, never the server you selected here.",
                    "Edit changes a server's name, zone and public key, with the same validation as adding. Export gives the config as an unbar:// link to copy and import elsewhere; the local proxy password never appears in it, and there is no QR export. Delete removes the server for good, after a confirmation, and cannot be undone.",
                    "Subscriptions are listed above the server cards, each with its last update time, server count, Refresh, Edit and Delete. Refreshing replaces only that subscription's own servers; servers you added by hand and other subscriptions are untouched. Editing a subscription opens the Add window directly in Subscription mode, and changing it to another subscription's link is rejected.",
                    "“Auto-update when the app opens” refreshes all subscriptions when Unbar starts. Refresh works while connected too: the list is fetched through the tunnel first and directly only if that fails; while disconnected it is fetched directly over HTTPS. Only HTTPS links are accepted.",
                    "If the server you are connected to is still in the refreshed list, the connection is left alone. If it was removed from the subscription, Unbar disconnects first and then replaces the list, so the tunnel never breaks silently. Deleting the subscription of the connected server disconnects first as well.",
                } },
            new Topic { Id = "setup-server", Title = "Setting up your server & the Telegram bot",
                Body = new[]
                {
                    "Unbar ships with no ready-made server; before you can add a server in this app, you first set up your own. You need a Linux VPS with systemd and root access, plus a domain whose DNS you manage yourself. Setup is done with the open-source unbar-server script: it installs Soar on port 53, gets an HTTPS certificate for the subscription file, and at the end gives you a subscription link and an unbar:// link to enter on the Servers page.",
                    "Before installing, create these records in your domain's DNS panel (the zone r.example.com and the subdomain sub.example.com are only examples) and open ports 53/udp and 53/tcp — and in Caddy mode also 80/tcp and the HTTPS port (443 by default) — in your firewall and cloud Security Group. If your domain is on Cloudflare, the records must be DNS only (grey cloud), not Proxied:",
                    "code:NS r.example.com -> ns.example.com · A ns.example.com -> <SERVER_IP> · A sub.example.com -> <SERVER_IP>",
                    "Option 1 — install directly on the VPS: this one command fetches the script from the unbar-server repo and opens the interactive menu; the downloaded script is checked against its published SHA-256 before it runs, and if it doesn't match, the install stops and the previous version is left untouched. Then the setup wizard asks, in order, for the tunnel zone, the subscription-file subdomain and the server name, and from then on the server is managed with sudo unbar:",
                    "code:curl -fsSL https://raw.githubusercontent.com/viahamed/unbar-server/latest/install.sh | sudo bash",
                    "Option 2 — the Unbar-Server Telegram bot: if you'd rather not use SSH and a terminal, the @UnbarServerBot bot does the same install step by step inside Telegram; it asks for the server IP and password each time and wipes the password from memory right after the job. It can also create the Cloudflare DNS records itself: at the “DNS records” step choose “Automatic with Cloudflare” and give it an API Token with only Zone › DNS › Edit access on that same domain; the token is not stored, and you should revoke it after the install. After installing, the bot's “Server management” section is there for status, links and managing the server.",
                    "Both options end at exactly the same server with the same output; pick whichever is simpler for you. The full step-by-step guide is on the server page of the Unbar website (unbar.cc/server.html) and in the server script repo:",
                    "link:https://github.com/viahamed/unbar-server",
                    "link:https://t.me/UnbarServerBot",
                } },
            new Topic { Id = "connect", Title = "Connecting & setting the proxy in apps",
                Body = new[]
                {
                    "Pick a server and a connection mode, then press Connect on Home. In VPN mode, “Protected” means the full tunnel, DNS and kill switch were verified. In Proxy mode, “Proxy ready” means the tunnel is up and the local SOCKS5 and HTTP proxies are answering; only apps where the proxy is set go through the tunnel, and apps that ignore the proxy connect directly.",
                    "The simplest way to cover most apps is the system proxy: Connect sets the Windows HTTP and HTTPS proxy automatically, with local-network exceptions, and Disconnect, exiting the app or a crash restores the previous Windows settings so your internet is not left broken. Some apps ignore the system proxy; for those, set the SOCKS5 address 127.0.0.1 and port 1080 (or your saved port) in the app itself, with the username and password while authentication is on.",
                    "Firefox: open Settings → General → Network Settings → Settings, choose Manual proxy configuration, set SOCKS Host to 127.0.0.1 and port 1080, select SOCKS v5 and enable “Proxy DNS when using SOCKS v5” so DNS goes through the tunnel too.",
                    "Chrome and Edge have no built-in SOCKS setting; they follow the system proxy, or you can launch them with this flag or use a proxy-manager extension:",
                    "code:--proxy-server=socks5://127.0.0.1:1080",
                    "Telegram Desktop: use the “Set Telegram proxy” button on Home, or enter the SOCKS5 address and port in Telegram's connection settings yourself.",
                    "Closing the window with the × button does not quit the app: the window goes to the system tray next to the clock and the proxy stays on. Full exit is only from the right-click menu of the Ub tray icon.",
                } },
            new Topic { Id = "scan", Title = "Resolver scan",
                Body = new[]
                {
                    "The DNS tunnel passes through public resolvers on your network, and connection quality depends on them. The scan works in three stages — DNS & RTT screening, the Soar handshake, and ranking and saving verified paths — to find the healthiest resolvers for your current network. Only the resolvers the Soar handshake verified are saved. While it runs, the Scan button becomes Stop; Stop ends the scan and keeps what it found so far.",
                    "Run a fresh scan from the Resolvers card on Home whenever your network changes (new Wi-Fi or ISP) or the connection feels slow. The scan works connected or disconnected, using the selected server's config to verify resolvers, so a server must be selected first. Under the buttons, three steps fill in as the scan moves on: screening, vetting and saving. While the scan runs, the UDP / UDP + TCP chips give way to a \u201cScanning over \u2026\u201d line. The card also follows a scan started in Settings, and Stop there or here acts on the same scan; its results are saved to the list that was scanned.",
                    "The chips on the scan card choose the transport: UDP, or UDP + TCP, which also keeps resolvers that answer only over TCP/53; that scan takes longer. The selected chip is shown by its colour. Each saved resolver shows a tag for the transport that verified it — UDP, TCP or UDP·TCP — and is listed once even when it has both paths.",
                    "The app remembers healthy resolvers separately for each network and each list, so reconnecting on a known network starts from resolvers that worked there. Active resolvers manage themselves: ones that die are replaced automatically.",
                    "After a scan finishes, Settings shows the box of saved working resolvers for that list, five rows high with the best 24 inside it; \u201cCopy all\u201d copies the whole list. Each list (Built-in, Custom, Import, Network) shows only its own scan, and the result stays after a restart.",
                } },
            new Topic { Id = "set-proxy", Title = "Settings: local proxy, LAN & general",
                Body = new[]
                {
                    "The Local proxy section is the only place to change ports: the SOCKS5 port and HTTP port sit on one line, each label at the left of its field. A change applies from the next connection, and Home shows the new addresses.",
                    "The proxy username and password can be edited here too, with a Show button beside Save. They are stored with DPAPI, never appear in config exports, and cannot be saved empty while authentication is on.",
                    "“Require password” turns authentication on or off. Off greys the credential fields and lets apps use the proxy without a password from the next connection; the stored password is kept, so turning it back on restores it.",
                    "“Allow connections from the local network (LAN)” is off by default. When it is on, other devices on your network can use this computer's proxy: Settings shows the computer's LAN address, the adapter name and the full SOCKS5 and HTTP endpoints, with a Copy button for the address. If several adapters have addresses, they are all listed. Allow Unbar through the Windows firewall on private networks if the phone cannot connect.",
                    "LAN with authentication off is allowed, but then anyone on your local network can use the proxy without a password; the app shows a clear warning in Settings and on Home in that state. Turn authentication on, or LAN off, when you do not need it.",
                    "In the separate General section, “Run when I sign in to Windows” opens Unbar when you sign in to Windows. The connection and proxy do not start automatically; you still connect yourself. The switch always shows the real Windows setting, and uninstalling removes it.",
                } },
            new Topic { Id = "set-conn", Title = "Settings: connection",
                Body = new[]
                {
                    "TCP mode adds a TCP/53 path for every resolver next to UDP. It helps when UDP is throttled or blocked, but uses more resources. When it is off, TCP is used only where UDP never answers. It applies on the next connect.",
                    "DNS answer size is the maximum size of each DNS answer. Auto, the default, starts at 512 and stays at the largest size that gets through; while connected a line under the chips shows the size Auto uses now. 512 suits a lossy network and 1232 a good one: manual 1232 starts at the top size and steps down only if large answers are dropped. A size saved by the Network test shows as its own chip. A change applies on the next connect.",
                    "Tunnel MTU is the size of each tunnel packet. Auto measures your network interface and, while connected, shows the value in use under the chips; it is best for most networks. Manual choices are 1280, 1400 and 1500.",
                    "The Network test lives in this section too; it suggests the best TCP mode and answer size for your current network. Answers to DNS lookups are cached, so if the tunnel drops for a moment, recently resolved names still answer and apps keep working.",
                } },
            new Topic { Id = "set-res", Title = "Settings: resolvers",
                Body = new[]
                {
                    "Resolvers are the DNS servers the tunnel uses, for connecting (VPN and Proxy mode alike), scanning and testing. Built-in uses the built-in list; Custom uses only the resolvers you entered yourself; Import uses only the list loaded from a .txt file of single IP addresses, optionally with :port (ranges such as 0.0.0.0/24 are not supported and count as invalid). Network uses only the DNS servers of the network you are on (Wi-Fi or Ethernet), scans them and keeps the ones that answer, with a saved list per network; the other modes no longer add your network's DNS. If the network has no DNS, Network mode says so and does not connect or scan.",
                    "Each list — Built-in, Custom, Import and Network — keeps its own verified pool (Network one per network, up to 16), so switching lists never mixes their saved resolvers. The saved list shows each verified resolver with its transport tag (UDP, TCP or UDP·TCP) and response time.",
                    "The Scan button in this section runs the same three-stage scan as the Home card, with the same UDP or UDP + TCP choice beside it; while it runs it becomes Stop. The three steps and the saved box show only on the list that was scanned. Scanning a new Custom or imported list first deletes the previous list\u2019s saved resolvers. View list shows the imported list as it will be scanned, and Clear empties the Custom or imported list and deletes its saved resolvers.",
                } },
            new Topic { Id = "set-routing", Title = "Settings: routing & bandwidth",
                Body = new[]
                {
                    "Iran geo bypass (Iranian sites & IPs) is on by default on a new install, like on Android (an install that existed before this change keeps it off until you turn it on); while it is on, an orange warning reminds you that those sites see your real IP. It connects Iranian domains and IPs, and Iranian sites outside .ir, directly without the tunnel, so domestic sites open faster. If a direct connection fails within 5 seconds, it falls back to the tunnel. Your real IP is visible to those sites, so turn it off if that matters to you.",
                    "The geo lists are not bundled: they download through the tunnel after the first connect, and this section shows their version and last update, with a button to update them. The geo details page shows the list version, counts and update state.",
                    "The custom bypass list holds domains, IPs or CIDR ranges you want to keep out of the tunnel, one per line (at most 512). These always go direct, and your real IP is visible to them.",
                    "The bandwidth limit caps the tunnel's upload and download speed in KB/s. Zero means no limit. The geo bypass, the bypass list and the limits apply at once, even while connected, and work the same in VPN and Proxy mode.",
                } },
            new Topic { Id = "set-system", Title = "Settings: appearance, logs & history",
                Body = new[]
                {
                    "Language follows Windows by default — Persian if Windows is Persian, otherwise English — and can be changed here any time; the whole interface, including this guide, follows. The theme has three options: System, Light and Dark, and applies immediately. Colors: Unbar keeps the blue and orange; Custom lets you pick your own main and accent colour, used in both themes, with text on buttons turning white or dark by itself and a warning when a colour is hard to read. Reset to default brings the brand colours back.",
                    "“Show speed on the tray icon” does not change the tray icon, which stays the same Ub. While it is on and you are connected, hovering the tray icon shows a tooltip with the state and the live download and upload speeds, updated every second.",
                    "Diagnostic logs are off by default and size-bounded, so the log file never grows without limit. Every line has a time and a level — INFO, WARN or ERROR — and covers app and core start and stop, connection state changes, VPN service steps, scans, subscription refreshes, server tests, system proxy changes and errors. Passwords, tokens, subscription links, server configs and traffic destinations are never recorded.",
                    "The Logs page shows the live log and survives restarts. It keeps the latest 1000 lines, and its title shows how many it holds out of 1000. Copy puts it on the clipboard, Export always saves a text file (even if no log file exists yet — its header then says whether logging is on, where the log file should be, and any write error), and Clear asks for confirmation first, with No as the safe default. Send the exported file to support when asked; it contains no secrets.",
                    "Path troubleshooting shows the resolver paths the tunnel uses, with their state, transport and response time, and “Copy for support” puts the whole report on the clipboard.",
                    "Connection history lists previous sessions on this device with server name, time, duration and data used, keeping the latest sessions. Deleting the history asks for confirmation first, with No as the safe default.",
                    "Check for a new version only checks and shows a download link when one exists; the app never updates itself automatically.",
                    "Backup saves your servers, subscription links, the Custom and Imported resolver lists, the bypass list and your settings to one file you choose, in the same format as Unbar for Android, so it moves between the two. Keep the file private: it holds your server keys and subscription links. Restore first shows what the file holds; your settings are replaced by the backup's, servers and subscriptions are added, and ones you already have are skipped. Not in the file: the proxy password, the resolvers a scan found (scan again after a restore) and settings saved for one network.",
                } },
            new Topic { Id = "nettest", Title = "Network test",
                Body = new[]
                {
                    "In Settings, under Connection, the Network test checks step by step what gets through on the current network: plain DNS, DNS reaching your server over UDP and TCP, and a real tunnel handshake. It works whether or not you are connected, and it changes nothing by itself.",
                    "The test suggests a TCP mode and the exact answer size the tunnel reached, in 48-byte steps from 512 to 1232, where 1232 means Auto. “Use for this network” saves those settings for that network only and applies them on every connect there; Forget removes them, and other networks keep your global settings.",
                    "The test report lists resolver addresses only, never your server's address or key, so you can copy it and send it to support.",
                    "Note: DNS-tunnel traffic can be recognised as a tunnel; Unbar does not hide that fact.",
                } },
            new Topic { Id = "geo", Title = "Iran geo bypass & the geo files",
                Body = new[]
                {
                    "The Iran geo bypass connects Iranian sites and IPs directly, including a large list of Iranian sites outside .ir. It is on by default on a new install, and your real IP is visible to the sites that go direct.",
                    "The lists are not bundled, so the app stays small: they download through the tunnel after you connect with the bypass on, refresh by themselves when they are a day old (with a pause after a failed try), and you can update them any time with “Update geo files”. Settings → Routing and the geo details page show the lists' version, counts and last update, and a download error is shown as a short, clear message.",
                    "While you are connected, the update check and the geo downloads go through the tunnel and are not retried outside it if they fail.",
                } },
            new Topic { Id = "tray", Title = "Tray icon, closing & exiting",
                Body = new[]
                {
                    "Closing the window with the × button does not quit Unbar: the window hides to the system tray next to the clock and the proxy stays on. Click the Ub tray icon to bring the window back.",
                    "The tray icon is grey while disconnected and coloured only while the proxy is ready, so its colour always tells the truth about the connection. Hovering it shows the state, and with “Show speed on the tray icon” on, the live download and upload speeds as well; the icon itself never changes.",
                    "The tray right-click menu can show or hide the window, connect or disconnect, switch the connection mode, and exit. Under “Connection mode”, VPN and Proxy carry a checkmark on the current mode; switching there behaves exactly like the sidebar selector — while connected it stops the current mode and starts the other on the same server, and the entries are disabled while connecting or switching, with VPN also disabled when this copy has no VPN service (per-user or portable). If a tray switch fails, the window opens so you can see the error. Exit is the only full quit: it stops the proxy and restores the previous Windows system proxy settings.",
                    "Only one copy of Unbar runs at a time; opening it again brings the existing window forward. If you install a new version, exit Unbar from the tray first, because the installer asks the running app to close.",
                } },
            new Topic { Id = "about", Title = "About, updates & supporting Unbar",
                Body = new[]
                {
                    "The About page shows the app version, the Soar core version, and links to the website, the Telegram channel and the source code. The interface fonts are embedded in the app — Inter for English and Latin digits, Vazirmatn for Persian — so no font needs to be installed on Windows.",
                    "Check for a new version only checks: if a newer version exists, it shows the version and a download link to the release page. Nothing is downloaded or installed automatically.",
                    "The support section holds the donation addresses with copy buttons, for anyone who wants to support development. Copying an address never sends anything by itself.",
                    "The portable zip and a per-user install provide Proxy mode; keep the core files next to the app file, because the interface starts the core beside it. VPN mode needs the all-users installation in Program Files, which registers the limited VPN service with administrator approval once. Uninstalling removes the service and VPN rules, keeps your settings and servers in your user folder, and removes your autostart entry. If uninstall ever stops because VPN cleanup failed, do not delete the program files by hand: restart Windows and uninstall again, or install a newer Unbar build over this one first — the newer installer carries its own cleanup tool and can clear the old rules.",
                } },
            new Topic { Id = "fix", Title = "Troubleshooting",
                Body = new[]
                {
                    "Won't connect? Make sure a server is selected and its zone and public key are correct; the Test button on the server card checks whether it answers through a trial tunnel.",
                    "Slow or dropping? Run a fresh resolver scan, turn on Fastest on the Servers page, run the Network test in Settings → Connection, and if your network throttles UDP, turn on TCP mode — it helps, but uses more resources.",
                    "One app or site won't open while others work? In Proxy mode, check that the app itself uses the proxy, or follows the system proxy, and that DNS goes through the proxy; in Firefox, “Proxy DNS when using SOCKS v5” must be on. In VPN mode, check whether the app needs general UDP, live voice or QUIC, which the DNS tunnel does not carry.",
                    "A phone cannot use the LAN proxy? Check that LAN is on, the phone is on the same Wi-Fi, the address is the LAN address shown in Settings (not 127.0.0.1), and Unbar is allowed through the Windows firewall on private networks.",
                    "Settings such as ports, authentication, LAN, TCP mode and DNS answer size apply from the next connection; disconnect and reconnect once after changing them. If you edited the username or password, press Save before using the Telegram proxy button.",
                    "Still stuck? Open the Logs page, try again, and export the log or copy the path report to send to support. The log has times and error levels and contains no passwords or subscription links.",
                } },
            new Topic { Id = "privacy", Title = "Privacy & security",
                Body = new[]
                {
                    "Unbar has no account and no tracking. You bring your own server, and the app ships with none, so nobody else runs your exit point.",
                    "VPN mode captures IPv4, IPv6 and DNS and can keep traffic blocked with the kill switch if the tunnel fails. Proxy mode covers only apps where the proxy is set, or that follow the system proxy; other traffic connects directly, so its tag says “Proxy ready” and never claims you are protected.",
                    "The proxy username and password are generated randomly on this machine, stored with DPAPI, and never appear in config exports or logs. They reach Telegram only through the local link after your confirmation, and the phone QR shows them only inside that confirmation window while LAN is on.",
                    "LAN is off by default. With LAN on and authentication off, anyone on your local network can use the proxy without a password; the app warns about this state in Settings and on Home.",
                    "Iran geo bypass and the custom bypass list send those sites direct, and your real IP is visible to them. The geo bypass is on by default on a new install and the bypass list starts empty.",
                    "Logs stay on this device, are size-bounded, and are never uploaded. Subscription links, server configs, passwords and traffic destinations are not recorded in them.",
                } },
            new Topic { Id = "keys", Title = "Keyboard shortcuts", Body = null, Keys = new[]
            {
                new[] { "F1", "Open this guide" },
                new[] { "Esc", "Close open dialogs" },
                new[] { "Tab · Shift + Tab", "Move between buttons and fields" },
                new[] { "Enter · Space", "Activate the focused button" },
            } }
        };

        // The same topics, same order, in Persian. BuildTopics picks
        // TopicsFa when the effective language is Persian, Topics
        // otherwise. Keep both arrays in sync topic by topic.
        private static readonly Topic[] TopicsFa = new[]
        {
            new Topic { Id = "home", Title = "صفحهٔ خانه: نوار وضعیت و اتصال",
                Body = new[]
                {
                    "نوار وضعیت بالای صفحهٔ خانه سرور انتخاب‌شده و وضعیت اتصال را نشان می‌دهد و دکمهٔ «اتصال / قطع اتصال» در همان نوار است. اگر هنوز سروری اضافه نکرده باشید، خانه اول از شما می‌خواهد سرور اضافه کنید؛ آنبار هیچ سرور آماده‌ای ندارد.",
                    "موقع وصل بودن، نوار نام سرور و بعد نام کامل کشور (مثلاً آلمان) را نشان می‌دهد و IP سرور کنارش کم‌رنگ‌تر دیده می‌شود. کشور از روی IP سرور پیدا می‌شود، پس می‌گوید ترافیک شما از کجا خارج می‌شود. نشانی زون در این نوار دیده نمی‌شود.",
                    "برچسب انتهای نوار دربارهٔ حالت انتخاب‌شده صادق است. در حالت پراکسی فقط وقتی تونل برقرار است و پراکسی محلی جواب می‌دهد «پراکسی آماده» می‌گوید و هرگز «محافظت‌شده» نمی‌گوید. در حالت VPN فقط بعد از احراز تونل و بررسی Wintun، مسیرها، DNS و kill switch «محافظت‌شده» می‌گوید. هنگام اتصال یا احراز هویت همان را نشان می‌دهد و اگر سرور جواب ندهد هشدار می‌دهد.",
                } },
            new Topic { Id = "mode", Title = "حالت اتصال: VPN و پراکسی",
                Body = new[]
                {
                    "حالت اتصال را در نوار کناری، زیر لوگوی آنبار و زیر عنوان «حالت اتصال» انتخاب کنید. VPN آبی و پراکسی نارنجی است، مثل اندروید. انتخاب ذخیره می‌شود و دو حالت هرگز هم‌زمان فعال نیستند.",
                    "حالت VPN ترافیک TCP و DNS رایانه را از تونل رد می‌کند، از جمله برنامه‌هایی که تنظیم SOCKS5 یا HTTP ندارند. IPv4 و IPv6 هر دو گرفته می‌شوند؛ اگر سرور خروجی IPv6 نداشته باشد، IPv6 داخل تونل بسته می‌ماند و برنامه‌ها به IPv4 برمی‌گردند و مستقیم نشت نمی‌کنند.",
                    "حالت VPN به سرویس محدود VPN آنبار نیاز دارد که برای همهٔ کاربران نصب شده باشد. خود رابط کاربری بدون دسترسی مدیر اجرا می‌شود و در هر اتصال UAC نمی‌خواهد. نسخهٔ فقط برای یک کاربر یا قابل‌حمل، تا وقتی نصب برای همهٔ کاربران سرویس را فراهم نکند، فقط پراکسی است.",
                    "در تنظیمات ← VPN، «Kill switch» اگر تونل یا سرویس خراب شود ترافیک مستقیم را می‌بندد و «شبکهٔ محلی مستقیم» چاپگر، اشتراک فایل و دستگاه‌های دیگر شبکهٔ محلی را بیرون از تونل در دسترس نگه می‌دارد و فقط وقتی kill switch روشن است اثر دارد؛ نشت DNS در هر دو حالت بسته است. عبور مستقیم ایران در بخش مسیریابی می‌ماند و در حالت VPN و پراکسی یکسان کار می‌کند.",
                    "حالت پراکسی همان پراکسی محلی SOCKS5 و HTTP است: فقط برنامه‌هایی که پراکسی در آن‌ها تنظیم شده یا از پراکسی سیستمی ویندوز پیروی می‌کنند از تونل می‌گذرند. برچسبش «پراکسی آماده» است و هرگز «محافظت‌شده» نمی‌گوید.",
                    "تعویض حالت هنگام اتصال، حالت فعلی را متوقف و حالت دیگر را با همان سرور شروع می‌کند. اگر تعویض ناموفق باشد، آنبار قطع می‌ماند و بی‌صدا به اتصال مستقیم برنمی‌گردد. UDP عمومی، تماس زنده، بازی و QUIC از تونل DNS عبور نمی‌کنند؛ DNS رسیدگی می‌شود و UDP دیگر بسته می‌شود تا برنامه‌ها در صورت پشتیبانی به TCP برگردند.",
                    "اگر حالت VPN شروع نشد، یک بار دیگر اتصال را بزنید تا خطا تازه در لاگ ثبت شود، بعد از تنظیمات ← لاگ‌ها و عیب‌یابی خروجی بگیرید و همان فایل را برای پشتیبانی بفرستید؛ هیچ رازی در آن نیست. فایل hev-socks5-tunnel.yml در پوشهٔ ProgramData را هرگز نفرستید؛ اعتبارنامهٔ موقت اتصال داخلش است.",
                } },
            new Topic { Id = "proxy", Title = "کارت پراکسی محلی (SOCKS5 و HTTP)",
                Body = new[]
                {
                    "کارت «پراکسی محلی» در خانه دو کارت کوچک کنار هم دارد: SOCKS5 و HTTP. هر کدام نشانی کاملش را نشان می‌دهد، مثلاً 127.0.0.1:1080 برای SOCKS5 و 127.0.0.1:8080 برای HTTP، و آیکن کپی سمت راست نشانی است. کپی فقط نشانی ساده را می‌دهد، بدون نام کاربری و رمز. برچسب روی کارت هم می‌گوید پراکسی در حال اجراست یا متوقف است.",
                    "پورت‌ها فقط در تنظیمات عوض می‌شوند، در بخش «پراکسی محلی»، جایی که پورت SOCKS5 و پورت HTTP در یک خط کنار هم‌اند. خانه همیشه نشانی‌های فعلی را با پورت‌های ذخیره‌شده نشان می‌دهد و تغییر پورت از اتصال بعدی اعمال می‌شود.",
                    "زیر دو کارت، نام کاربری و رمز پراکسی پشت کلید «نمایش نام کاربری و رمز» هستند. برای هر دو پراکسی یکی‌اند، روی همین دستگاه به‌صورت تصادفی ساخته شده‌اند و با DPAPI فقط روی همین دستگاه نگه داشته می‌شوند. می‌توانید عوضشان کنید و «ذخیره» را بزنید؛ دکمهٔ «نمایش» رمز را هنگام تایپ نشان می‌دهد. تا وقتی احراز هویت روشن است، هیچ‌کدام خالی ذخیره نمی‌شوند.",
                    "احراز هویت را می‌شود در تنظیمات با گزینهٔ «رمز عبور لازم باشد» خاموش کرد. وقتی خاموش است، فیلدهای نام کاربری و رمز خاکستری می‌شوند، رمز ذخیره‌شده برای بعد می‌ماند و پراکسی از اتصال بعدی بدون نام کاربری و رمز کار می‌کند. مگر دلیل خاصی داشته باشید، احراز هویت را روشن نگه دارید، مخصوصاً وقتی LAN روشن است.",
                    "داخل همان کارت، دکمه‌های «تنظیم پراکسی سیستمی» و «تنظیم پراکسی تلگرام» هستند. «تنظیم پراکسی سیستمی» پراکسی HTTP و HTTPS ویندوز را روی نشانی HTTP محلی می‌گذارد و نشانی‌های محلی را استثنا می‌کند تا مرورگرها و برنامه‌هایی که از تنظیمات سیستم استفاده می‌کنند از تونل بگذرند؛ وقتی تنظیم است، دکمه «بازگردانی پراکسی سیستمی» می‌شود. با «اتصال» خودکار تنظیم می‌شود و با «قطع اتصال» یا خروج از برنامه، تنظیمات قبلی ویندوز برمی‌گردد.",
                    "«تنظیم پراکسی تلگرام» اول تأیید می‌گیرد، بعد تلگرام دسکتاپ را با لینک استاندارد پراکسی برای 127.0.0.1 و پورت ذخیره‌شدهٔ SOCKS5 باز می‌کند و تا وقتی احراز هویت روشن است نام کاربری و رمز را هم می‌دهد تا تلگرام پراکسی را اضافه و فعال کند. رمز در پنجرهٔ تأیید دیده نمی‌شود و اگر نام کاربری یا رمز را ویرایش کرده باشید ولی ذخیره نکرده باشید، برنامه اول از شما می‌خواهد ذخیره کنید تا مقدار قدیمی استفاده نشود.",
                    "در همان پنجرهٔ تأیید می‌تواند کد QR برای گوشی هم باشد: نشانی شبکهٔ محلی این رایانه و پورت SOCKS5 را دارد تا گوشی روی همان وای‌فای آن را اسکن و پراکسی را اضافه کند. QR فقط وقتی LAN در تنظیمات روشن است دیده می‌شود؛ بدون LAN، پنجره می‌گوید اول آن را روشن کنید. QR فقط در همان پنجره دیده می‌شود و هیچ‌وقت ذخیره یا لاگ نمی‌شود.",
                } },
            new Topic { Id = "stats", Title = "کارت‌های آمار اتصال",
                Body = new[]
                {
                    "دانلود و آپلود — سرعت زندهٔ تونل در همین لحظه است.",
                    "تأخیر — زمان رفت‌وبرگشت تا سرور از داخل تونل است. کمتر بهتر است؛ زیر ۲۰۰ میلی‌ثانیه سریع حس می‌شود.",
                    "ریزالورهای فعال — چند ریزالور در حال حاضر ترافیک را حمل می‌کنند. خراب‌ها خودکار جایگزین می‌شوند و نیازی به اسکن دوباره نیست.",
                    "کیفیت اتصال — پنج نوار بر اساس سلامت مسیرها، تأخیر و لاس است؛ نوار روشن بیشتر یعنی اتصال بهتر. تأخیر عادی تونل DNS (حدود ۳۰۰ میلی‌ثانیه) نواری کم نمی‌کند و سروری که ۱۰ ثانیه جواب امضاشده نفرستد به یک نوار می‌رسد. وقتی قطع هستید یا در حال اتصال و احراز هویت، کارت مثل بقیهٔ کارت‌ها «—» نشان می‌دهد و نوارها فقط وقتی پراکسی آماده شد دیده می‌شوند.",
                    "مجموع نشست — این نشست چقدر داده جابه‌جا کرده است، ارسال و دریافت با هم. مثل بستهٔ اینترنت شما، هر بایت DNS روی شبکه را می‌شمارد — کوئری‌ها، جواب‌ها، نظرسنجی‌های خالی، ارسال‌های دوباره و سرآیندها — نه فقط دادهٔ داخل آن‌ها را؛ برای همین از جمع سرعت‌ها بیشتر است.",
                    "زمان اتصال — نشست فعلی چقدر وصل بوده است. با هر بار وصل شدن دوباره از اول شروع می‌شود.",
                    "استریم‌ها — تونل در حال حاضر چند استریم را حمل می‌کند. استریم بیشتر معمولاً یعنی برنامه یا دانلود فعال بیشتر.",
                    "مصرف امروز و این ماه — همهٔ بایت‌های DNS که تونل امروز و در این ماه جابه‌جا کرده، به همان شیوهٔ مجموع نشست، روی همین دستگاه نگه داشته می‌شود. شمارندهٔ امروز نیمه‌شب صفر می‌شود.",
                } },
            new Topic { Id = "add", Title = "افزودن سرور",
                Body = new[]
                {
                    "آنبار هیچ سرور آماده‌ای ندارد. برای اتصال باید سرور خودتان را داشته باشید؛ همان سروری که با unbar-server روی سرور مجازی‌تان نصب کرده‌اید.",
                    "در صفحهٔ «سرورها» دکمهٔ «افزودن» را بزنید. پنجره‌ای با سه حالت باز می‌شود: «ورودی تنظیمات»، «سرور دستی» و «اشتراک» و هر حالت فیلدهای خودش را دارد. سرور دستی نام اختیاری، زون و کلید عمومی سرور را می‌گیرد؛ کلید باید Base64 دقیقاً ۳۲ بایتی باشد و زون و کلید تکراری رد می‌شود. در نسخهٔ ویندوز برای افزودن سرور اسکن QR وجود ندارد.",
                    "«ورودی تنظیمات» لینک unbar://‎ یا کانفیگ JSON می‌گیرد و «سرور دستی» ورودی را به همان شکل بررسی می‌کند. پیش از ذخیرهٔ هر چیز، «این سرور اضافه شود؟» نام سرور، زون و اثر انگشت کلیدش (۱۶ نویسهٔ اول SHA-256 کلید، همان که در اندروید می‌بینید) را نشان می‌دهد؛ آن‌ها را بررسی کنید و بعد تأیید کنید. سرور اضافه و انتخاب می‌شود تا برای اتصال یا اسکن آماده باشد؛ خودش وصل نمی‌شود. اگر لینک ریزالور داشته باشد، فهرست سفارشی شما همان می‌شود و پنجره این را می‌گوید.",
                    "«اشتراک» لینک اشتراک HTTPS می‌گیرد. لینک تازه اول گرفته می‌شود و چیزی ذخیره نمی‌شود: «این اشتراک اضافه شود؟» میزبان لینک و همهٔ سرورهایش را با زون و اثر انگشت کلید نشان می‌دهد و فقط «افزودن اشتراک» آن را با سرورهایش ذخیره می‌کند و اولین سرور انتخاب می‌شود. می‌توانید چند اشتراک اضافه کنید و هر کدام سرورهای خودش را نگه می‌دارد. افزودن دوبارهٔ همان لینک، اشتراک موجود را تازه می‌کند و نسخهٔ تکراری نمی‌سازد.",
                    "نکته: دامنهٔ تونل (زون) را کوتاه بگیرید؛ هر کوئری DNS نام زون را با خودش می‌برد، پس نام کوتاه‌تر یعنی جای بیشتر برای داده در هر کوئری.",
                    "سروری که زون و کلید عمومی‌اش از قبل در فهرست شما باشد به‌عنوان تکراری رد می‌شود تا یک سرور دوبار نیاید.",
                } },
            new Topic { Id = "servers", Title = "سرورها: اشتراک‌ها، تست و مدیریت",
                Body = new[]
                {
                    "روی کارت هر سرور نام، برچسب کد کشور، زون، تأخیر آخرین تست و وضعیت سلامتش دیده می‌شود و اگر از اشتراک آمده باشد برچسب «اشتراک» دارد. روی کارت بزنید تا همان سرور برای اتصال بعدی انتخاب شود.",
                    "«تست» روی هر کارت همان سرور را از راه یک تونل آزمایشی می‌سنجد و «تست همه» بالای صفحه همهٔ سرورها را می‌سنجد؛ تست دستی فقط تأخیر و سلامت را ثبت می‌کند و هیچ‌وقت انتخاب شما را تغییر نمی‌دهد. «سریع‌ترین» و «تعویض خودکار» مستقل از هم هستند و هر دو تا وقتی خودتان روشنشان نکنید خاموش‌اند. «سریع‌ترین» در هر اتصال دستی سرورها را می‌سنجد و سریع‌ترین سرور قابل‌دسترس را انتخاب می‌کند؛ روشن‌کردنش همان لحظه هم یک بار سریع‌ترین را انتخاب می‌کند و خاموش‌کردنش وسط سنجش، انتخاب را لغو می‌کند و سرور انتخابی‌تان دست‌نخورده می‌ماند. «تعویض خودکار» سرور متصل را در هر دو حالت VPN و پراکسی زیر نظر دارد: اگر حدود ۴۵ ثانیه جواب امضاشده نفرستد، آنبار دوباره به آن وصل می‌شود یا جلسه را به سرور ذخیره‌شدهٔ دیگری می‌برد (اول سرور خودتان، بعد سرورهای سالم به ترتیب تأخیر) و اتصالی که ناموفق باشد به سرور بعدی می‌رود. به دو سرور یا بیشتر نیاز دارد، سرور ازکارافتاده مدتی کنار گذاشته می‌شود و خاموش‌کردنش جابه‌جایی در انتظار را لغو می‌کند. تعویض خودکار فقط سرور جلسه را که در خانه دیده می‌شود تغییر می‌دهد، نه سروری را که اینجا انتخاب کرده‌اید.",
                    "«ویرایش» نام، زون و کلید عمومی سرور را با همان بررسی‌های افزودن تغییر می‌دهد. «خروجی» کانفیگ را به‌صورت لینک unbar://‎ می‌دهد تا کپی کنید و جای دیگری وارد کنید؛ رمز پراکسی محلی هرگز در خروجی نمی‌آید و خروجی QR هم وجود ندارد. «حذف» بعد از تأیید، سرور را برای همیشه پاک می‌کند و قابل برگشت نیست.",
                    "اشتراک‌ها بالای کارت‌های سرور فهرست می‌شوند و هر کدام زمان آخرین به‌روزرسانی، تعداد سرورها، «تازه‌سازی»، «ویرایش» و «حذف» خودش را دارد. تازه‌سازی فقط سرورهای همان اشتراک را جایگزین می‌کند؛ سرورهای دستی و اشتراک‌های دیگر دست نمی‌خورند. ویرایش اشتراک، پنجرهٔ افزودن را مستقیم در حالت «اشتراک» باز می‌کند و تغییر لینک به لینک اشتراک دیگر رد می‌شود.",
                    "«به‌روزرسانی خودکار هنگام باز شدن برنامه» هنگام شروع آنبار همهٔ اشتراک‌ها را تازه می‌کند. تازه‌سازی هنگام اتصال هم کار می‌کند: فهرست اول از راه تونل گرفته می‌شود و فقط اگر نشد مستقیم؛ وقتی قطع هستید، مستقیم از راه HTTPS گرفته می‌شود. فقط لینک‌های HTTPS پذیرفته می‌شوند.",
                    "اگر سروری که به آن وصل هستید بعد از تازه‌سازی هنوز در فهرست باشد، اتصال دست نمی‌خورد. اگر از اشتراک حذف شده باشد، آنبار اول قطع می‌شود و بعد فهرست را جایگزین می‌کند تا تونل بی‌صدا نشکند. حذف اشتراک سرور متصل هم اول اتصال را قطع می‌کند.",
                } },
            new Topic { Id = "setup-server", Title = "راه‌اندازی سرور و بات تلگرام",
                Body = new[]
                {
                    "آنبار سرور آماده ندارد؛ پیش از افزودن سرور در این برنامه، باید سرور خودتان را راه بیندازید. برای این کار یک VPS لینوکسی با systemd و دسترسی root و یک دامنه لازم است که مدیریت DNS آن دست خودتان باشد. راه‌اندازی با اسکریپت متن‌باز unbar-server انجام می‌شود: Soar را روی پورت ۵۳ نصب می‌کند، برای فایل اشتراک گواهی HTTPS می‌گیرد و در پایان لینک اشتراک و لینک unbar://‎ می‌دهد تا در صفحهٔ «سرورها» وارد کنید.",
                    "پیش از نصب، این رکوردها را در پنل DNS دامنه بسازید (زون r.example.com و ساب‌دامنهٔ sub.example.com فقط مثال‌اند) و پورت‌های 53/udp و 53/tcp و در حالت Caddy پورت‌های 80/tcp و HTTPS (پیش‌فرض 443) را در فایروال و Security Group باز کنید. اگر دامنه روی Cloudflare است، رکوردها باید DNS only (ابر خاکستری) باشند، نه Proxied:",
                    "code:NS r.example.com -> ns.example.com · A ns.example.com -> <SERVER_IP> · A sub.example.com -> <SERVER_IP>",
                    "روش اول — نصب مستقیم روی VPS: این یک دستور اسکریپت را از ریپوی unbar-server می‌گیرد و منوی تعاملی را باز می‌کند؛ اسکریپتِ دانلودشده پیش از اجرا با SHA-256 بررسی می‌شود و اگر نخواند، نصب متوقف می‌شود و نسخهٔ قبلی دست نمی‌خورد. بعد در ویزارد setup به‌ترتیب زون تانل، ساب‌دامنهٔ فایل اشتراک و نام سرور را می‌دهید و از آن به بعد مدیریت سرور با دستور sudo unbar در دسترس است:",
                    "code:curl -fsSL https://raw.githubusercontent.com/viahamed/unbar-server/latest/install.sh | sudo bash",
                    "روش دوم — بات تلگرام Unbar-Server: اگر نمی‌خواهید با SSH و ترمینال کار کنید، بات ‎@UnbarServerBot همان نصب را قدم‌به‌قدم داخل تلگرام انجام می‌دهد؛ IP و رمز سرور را هر بار می‌پرسد و رمز را بلافاصله بعد از کار از حافظه پاک می‌کند. رکوردهای DNS روی Cloudflare را هم می‌تواند خودش بسازد: در مرحلهٔ «رکوردهای DNS» گزینهٔ «خودکار با Cloudflare» را بزنید و یک API Token با دسترسی فقط Zone › DNS › Edit روی همان دامنه بدهید؛ توکن ذخیره نمی‌شود و بهتر است بعد از نصب باطلش کنید. بعد از نصب هم بخش «مدیریت سرور» بات برای دیدن وضعیت و لینک‌ها و مدیریت سرور است.",
                    "هر دو روش دقیقاً به یک سرور می‌رسند و خروجی‌شان یکی است؛ هر کدام برایتان ساده‌تر است همان را انتخاب کنید. آموزش کامل قدم‌به‌قدم در صفحهٔ سرور وب‌سایت آنبار (unbar.cc/server.html) و در ریپوی اسکریپت سرور است:",
                    "link:https://github.com/viahamed/unbar-server",
                    "link:https://t.me/UnbarServerBot",
                } },
            new Topic { Id = "connect", Title = "اتصال و تنظیم پراکسی در برنامه‌ها",
                Body = new[]
                {
                    "سرور و حالت اتصال را انتخاب کنید و در خانه «اتصال» را بزنید. در حالت VPN، «محافظت‌شده» یعنی تونل کامل، DNS و kill switch بررسی شده‌اند. در حالت پراکسی، «پراکسی آماده» یعنی تونل برقرار است و پراکسی‌های محلی SOCKS5 و HTTP جواب می‌دهند؛ فقط برنامه‌هایی که پراکسی در آن‌ها تنظیم شده از تونل می‌گذرند و برنامه‌هایی که پراکسی را نادیده می‌گیرند مستقیم وصل می‌شوند.",
                    "ساده‌ترین راه برای بیشتر برنامه‌ها پراکسی سیستمی است: با «اتصال» پراکسی HTTP و HTTPS ویندوز خودکار تنظیم می‌شود و شبکهٔ محلی استثنا می‌شود؛ با «قطع اتصال»، خروج از برنامه یا کرش، تنظیمات قبلی ویندوز برمی‌گردد تا اینترنت‌تان قطع نماند. بعضی برنامه‌ها پراکسی سیستمی را نادیده می‌گیرند؛ برای آن‌ها نشانی SOCKS5 یعنی 127.0.0.1 و پورت 1080 (یا پورت ذخیره‌شدهٔ خودتان) را در خود برنامه وارد کنید و تا وقتی احراز هویت روشن است نام کاربری و رمز را هم بدهید.",
                    "فایرفاکس: از Settings به General و بخش Network Settings بروید، Settings را بزنید و Manual proxy configuration را انتخاب کنید؛ در SOCKS Host بنویسید 127.0.0.1 و پورت 1080، گزینهٔ SOCKS v5 و «Proxy DNS when using SOCKS v5» را فعال کنید تا DNS هم از تونل بگذرد.",
                    "کروم و اج تنظیم SOCKS جداگانه ندارند؛ از پراکسی سیستمی استفاده می‌کنند، یا می‌توانید آن‌ها را با این پرچم اجرا کنید یا از یک افزونهٔ مدیریت پراکسی استفاده کنید:",
                    "code:--proxy-server=socks5://127.0.0.1:1080",
                    "تلگرام دسکتاپ: از دکمهٔ «تنظیم پراکسی تلگرام» در خانه استفاده کنید، یا نشانی و پورت SOCKS5 را خودتان در تنظیمات اتصال تلگرام وارد کنید.",
                    "بستن پنجره با دکمهٔ × برنامه را نمی‌بندد: پنجره به سینی سیستم کنار ساعت می‌رود و پراکسی روشن می‌ماند. خروج کامل فقط از منوی راست‌کلیک آیکن Ub در سینی سیستم است.",
                } },
            new Topic { Id = "scan", Title = "اسکن ریزالورها",
                Body = new[]
                {
                    "تونل DNS از ریزالورهای عمومی شبکه می‌گذرد و کیفیت اتصال به آن‌ها بستگی دارد. اسکن در سه مرحله — غربال DNS و RTT، هندشیک Soar و رتبه‌بندی و ذخیرهٔ مسیرهای تأییدشده — سالم‌ترین ریزالورها را برای شبکهٔ فعلی‌تان پیدا می‌کند. فقط ریزالورهایی که هندشیک Soar تأییدشان کرده ذخیره می‌شوند. حین اسکن، دکمهٔ «اسکن» به «توقف» تبدیل می‌شود؛ توقف اسکن را تمام می‌کند و هر چه تا آن لحظه پیدا شده نگه داشته می‌شود.",
                    "هر وقت شبکه عوض شد (وای‌فای یا اینترنت تازه) یا اتصال کند شد، از کارت «ریزالورها» در خانه اسکن تازه بگیرید. اسکن چه وصل باشید چه قطع کار می‌کند و برای تأیید ریزالورها از کانفیگ سرور انتخاب‌شده استفاده می‌کند، پس اول باید یک سرور انتخاب شده باشد. زیر دکمه‌ها سه مرحله با پیشرفت اسکن پر می‌شوند: غربال، بررسی و ذخیره. حین اسکن، به جای چیپ‌های UDP و UDP + TCP یک خط «در حال اسکن روی …» دیده می‌شود. کارت اسکنی را هم که از تنظیمات شروع شده دنبال می‌کند و توقف در هر کدام روی همان اسکن اثر دارد؛ نتیجه در فهرستی ذخیره می‌شود که اسکن شده است.",
                    "چیپ‌های روی کارت اسکن نوع انتقال را تعیین می‌کنند: UDP، یا UDP + TCP که ریزالورهایی را هم نگه می‌دارد که فقط از راه TCP/53 جواب می‌دهند؛ آن اسکن طولانی‌تر می‌شود. چیپ انتخاب‌شده با رنگش مشخص است. کنار هر ریزالور ذخیره‌شده برچسب انتقالی که با آن تأیید شده دیده می‌شود — UDP، TCP یا UDP·TCP — و هر ریزالور فقط یک بار فهرست می‌شود، حتی اگر هر دو مسیر را داشته باشد.",
                    "برنامه ریزالورهای سالم را برای هر شبکه و هر فهرست جدا به خاطر می‌سپارد، پس اتصال دوباره روی شبکهٔ آشنا از ریزالورهایی شروع می‌شود که همان‌جا کار کرده‌اند. ریزالورهای فعال خودکار مدیریت می‌شوند: آن‌هایی که از کار بیفتند جایگزین می‌شوند.",
                    "بعد از تمام شدن اسکن، تنظیمات کادر ریزالورهای سالم ذخیره‌شدهٔ همان فهرست را نشان می‌دهد؛ کادر پنج ردیف است و ۲۴ تای برتر داخلش هستند و «کپی همه» کل فهرست را کپی می‌کند. هر فهرست (داخلی، سفارشی، وارد کردن، شبکه) فقط نتیجهٔ اسکن خودش را نشان می‌دهد و نتیجه بعد از بستن و باز کردن برنامه هم می‌ماند.",
                } },
            new Topic { Id = "set-proxy", Title = "تنظیمات: پراکسی محلی، LAN و عمومی",
                Body = new[]
                {
                    "بخش «پراکسی محلی» تنها جای تغییر پورت‌هاست: پورت SOCKS5 و پورت HTTP در یک خط کنار هم‌اند و برچسب هر کدام سمت چپ فیلدش است. تغییر از اتصال بعدی اعمال می‌شود و خانه نشانی‌های تازه را نشان می‌دهد.",
                    "نام کاربری و رمز پراکسی اینجا هم قابل ویرایش است و دکمهٔ «نمایش» کنار «ذخیره» هست. با DPAPI نگه داشته می‌شوند، هرگز در خروجی تنظیمات نمی‌آیند و تا وقتی احراز هویت روشن است خالی ذخیره نمی‌شوند.",
                    "«رمز عبور لازم باشد» احراز هویت را روشن و خاموش می‌کند. خاموش‌کردنش فیلدهای نام کاربری و رمز را خاکستری می‌کند و برنامه‌ها از اتصال بعدی بدون رمز از پراکسی استفاده می‌کنند؛ رمز ذخیره‌شده می‌ماند تا با روشن‌کردن دوباره برگردد.",
                    "«اجازهٔ اتصال از شبکهٔ محلی (LAN)» پیش‌فرض خاموش است. وقتی روشن باشد، دستگاه‌های دیگر شبکه‌تان هم می‌توانند از پراکسی این رایانه استفاده کنند: تنظیمات نشانی شبکهٔ محلی رایانه، نام کارت شبکه و نشانی کامل SOCKS5 و HTTP را نشان می‌دهد و دکمهٔ کپی برای نشانی دارد. اگر چند کارت شبکه نشانی داشته باشند، همه فهرست می‌شوند. اگر گوشی وصل نشد، آنبار را در فایروال ویندوز برای شبکه‌های خصوصی مجاز کنید.",
                    "LAN با احراز هویت خاموش مجاز است، ولی آن‌وقت هر کسی در شبکهٔ محلی شما بدون رمز می‌تواند از پراکسی استفاده کند؛ برنامه در این حالت در تنظیمات و خانه هشدار روشنی نشان می‌دهد. وقتی لازمش ندارید، احراز هویت را روشن یا LAN را خاموش کنید.",
                    "در بخش جداگانهٔ «عمومی»، «اجرا هنگام ورود به ویندوز» هنگام ورود شما به ویندوز آنبار را باز می‌کند. اتصال و پراکسی خودکار شروع نمی‌شوند و وصل‌شدن همچنان با خودتان است. کلید همیشه وضعیت واقعی ویندوز را نشان می‌دهد و حذف نصب آن را پاک می‌کند.",
                } },
            new Topic { Id = "set-conn", Title = "تنظیمات: اتصال",
                Body = new[]
                {
                    "«حالت TCP» برای هر ریزالور، کنار UDP یک مسیر TCP/53 هم اضافه می‌کند. وقتی UDP محدود یا مسدود است کمک می‌کند، ولی منابع بیشتری مصرف می‌کند. در حالت خاموش، TCP فقط جایی به کار می‌رود که UDP هیچ‌وقت جواب ندهد. از اتصال بعدی اعمال می‌شود.",
                    "«اندازهٔ پاسخ DNS» حداکثر حجم هر پاسخ DNS است. «خودکار» (پیش‌فرض) از ۵۱۲ شروع می‌کند و روی بزرگ‌ترین اندازه‌ای که عبور می‌کند می‌ماند؛ وقتی وصل هستید، زیر چیپ‌ها اندازه‌ای که خودکار الآن به کار می‌برد نوشته می‌شود. ۵۱۲ برای شبکهٔ پرخطا و ۱۲۳۲ برای شبکهٔ خوب است: ۱۲۳۲ دستی از بزرگ‌ترین اندازه شروع می‌کند و فقط اگر جواب‌های بزرگ گم شوند پایین می‌آید. اندازه‌ای که تست شبکه ذخیره کرده چیپ جداگانهٔ خودش را دارد. تغییر از اتصال بعدی اعمال می‌شود.",
                    "«MTU تونل» اندازهٔ هر بستهٔ تونل است. «خودکار» کارت شبکه را اندازه می‌گیرد و وقتی وصل هستید مقدار در حال استفاده را زیر چیپ‌ها نشان می‌دهد؛ برای بیشتر شبکه‌ها بهترین است. گزینه‌های دستی ۱۲۸۰، ۱۴۰۰ و ۱۵۰۰ هستند.",
                    "«تست شبکه» هم در همین بخش است و برای شبکهٔ فعلی‌تان بهترین حالت TCP و اندازهٔ جواب را پیشنهاد می‌دهد. پاسخ‌های جستجوی DNS در حافظه نگه داشته می‌شوند؛ اگر تونل لحظه‌ای قطع شود، نام‌هایی که تازه پیدا شده‌اند همچنان جواب می‌گیرند تا برنامه‌ها از کار نیفتند.",
                } },
            new Topic { Id = "set-res", Title = "تنظیمات: ریزالورها",
                Body = new[]
                {
                    "ریزالورها سرورهای DNS هستند که تونل برای اتصال (در هر دو حالت VPN و پراکسی)، اسکن و تست از آن‌ها استفاده می‌کند. حالت «داخلی» از فهرست داخلی استفاده می‌کند؛ در حالت «سفارشی» فقط ریزالورهایی که خودتان وارد کرده‌اید به کار می‌روند؛ حالت «وارد کردن» فقط از فهرستی استفاده می‌کند که از یک فایل ‎.txt‎ با آی‌پی تکی و پورت اختیاری بارگذاری شده است (رنج‌هایی مثل ‎0.0.0.0/24‎ پشتیبانی نمی‌شوند و نامعتبر شمرده می‌شوند). حالت «شبکه» فقط از DNSهای همان شبکه‌ای که به آن وصل هستید (وای‌فای یا اترنت) استفاده می‌کند، آن‌ها را اسکن می‌کند و فقط آن‌هایی را که جواب می‌دهند نگه می‌دارد، با فهرست ذخیره‌شدهٔ جدا برای هر شبکه؛ حالت‌های دیگر دیگر DNS شبکه را اضافه نمی‌کنند. اگر شبکه DNS نداشته باشد، حالت «شبکه» همین را می‌گوید و وصل یا اسکن نمی‌کند.",
                    "هر فهرست — داخلی، سفارشی، واردشده و شبکه — مجموعهٔ تأییدشدهٔ خودش را نگه می‌دارد (شبکه برای هر شبکه جدا، تا ۱۶ شبکه)، پس عوض‌کردن فهرست، ریزالورهای ذخیره‌شدهٔ آن‌ها را با هم قاطی نمی‌کند. فهرست ذخیره‌شده هر ریزالور تأییدشده را با برچسب انتقالش (UDP، TCP یا UDP·TCP) و زمان پاسخ نشان می‌دهد.",
                    "دکمهٔ اسکن این بخش همان اسکن سه‌مرحله‌ای کارت خانه را با همان انتخاب UDP یا UDP + TCP کنارش اجرا می‌کند و حین اسکن به «توقف» تبدیل می‌شود. سه مرحله و کادر ذخیره‌شده فقط روی فهرستی که اسکن شده دیده می‌شوند. اسکن یک فهرست سفارشی یا واردشدهٔ تازه، اول ریزالورهای ذخیره‌شدهٔ فهرست قبلی را پاک می‌کند. «نمایش لیست» فهرست واردشده را همان‌طور که اسکن می‌شود نشان می‌دهد و «پاک کردن» فهرست سفارشی یا واردشده را خالی می‌کند و ریزالورهای ذخیره‌شده‌اش را هم پاک می‌کند.",
                } },
            new Topic { Id = "set-routing", Title = "تنظیمات: مسیریابی و پهنای باند",
                Body = new[]
                {
                    "«عبور مستقیم ایران (سایت‌ها و IPهای ایران)» در نصب تازه، مثل اندروید، پیش‌فرض روشن است (نصبی که پیش از این تغییر وجود داشت تا وقتی خودتان روشنش نکنید خاموش می‌ماند) و وقتی روشن باشد، یک هشدار نارنجی یادآوری می‌کند که آن سایت‌ها IP واقعی شما را می‌بینند. دامنه‌ها و IPهای ایرانی و سایت‌های ایرانی بیرون از ‎.ir‎ را مستقیم وصل می‌کند و از تونل رد نمی‌کند تا سایت‌های داخلی سریع‌تر باز شوند. اگر اتصال مستقیم در ۵ ثانیه جواب ندهد، به تونل برمی‌گردد. IP واقعی شما برای آن سایت‌ها دیده می‌شود، پس اگر این برایتان مهم است خاموشش کنید.",
                    "فهرست‌های جغرافیایی همراه برنامه نیستند: بعد از اولین اتصال از راه تونل دانلود می‌شوند و این بخش نسخه و آخرین به‌روزرسانی‌شان را با دکمهٔ به‌روزرسانی نشان می‌دهد. صفحهٔ جزئیات عبور جغرافیایی نسخهٔ فهرست‌ها، شمارش‌ها و وضعیت به‌روزرسانی را نشان می‌دهد.",
                    "«فهرست عبور سفارشی» دامنه‌ها، IPها یا رنج‌های CIDR را نگه می‌دارد که می‌خواهید از تونل رد نشوند؛ هر کدام در یک خط (حداکثر ۵۱۲). این‌ها همیشه مستقیم وصل می‌شوند و IP واقعی شما برایشان دیده می‌شود.",
                    "«محدودیت پهنای باند» حداکثر سرعت آپلود و دانلود تونل را بر حسب KB/s محدود می‌کند. صفر یعنی بدون محدودیت. عبور مستقیم، فهرست عبور و محدودیت‌ها همان لحظه اعمال می‌شوند، حتی وقتی وصل هستید، و در حالت VPN و پراکسی یکسان کار می‌کنند.",
                } },
            new Topic { Id = "set-system", Title = "تنظیمات: ظاهر، لاگ‌ها و سابقه",
                Body = new[]
                {
                    "زبان پیش‌فرض از ویندوز پیروی می‌کند — اگر ویندوز فارسی باشد فارسی، وگرنه انگلیسی — و هر وقت خواستید از همین‌جا عوض می‌شود؛ کل رابط، از جمله همین راهنما، با آن عوض می‌شود. پوسته سه حالت دارد: سیستم، روشن و تیره و بلافاصله اعمال می‌شود. «رنگ‌ها»: «آنبار» همان آبی و نارنجی را نگه می‌دارد و «سفارشی» اجازه می‌دهد رنگ اصلی و رنگ تأکید خودتان را انتخاب کنید که در هر دو پوسته به کار می‌رود؛ متن روی دکمه‌ها خودش سفید یا تیره می‌شود و اگر رنگی کم‌رنگ دیده شود هشدار می‌آید. «بازگشت به پیش‌فرض» رنگ‌های آنبار را برمی‌گرداند.",
                    "«نمایش سرعت روی آیکون تری» آیکن سینی را عوض نمی‌کند و همان Ub می‌ماند. وقتی روشن است و وصل هستید، با نگه‌داشتن نشانگر روی آیکن سینی، تول‌تیپ وضعیت و سرعت زندهٔ دانلود و آپلود را نشان می‌دهد و هر ثانیه به‌روز می‌شود.",
                    "لاگ‌های عیب‌یابی پیش‌فرض خاموش‌اند و اندازه‌شان محدود می‌ماند تا فایل لاگ بی‌نهایت بزرگ نشود. هر خط زمان و سطح دارد — INFO و WARN و ERROR — و شروع و توقف برنامه و هسته، تغییر وضعیت‌های اتصال، مراحل سرویس VPN، اسکن‌ها، تازه‌سازی اشتراک، تست سرورها، تغییر پراکسی سیستمی و خطاها را پوشش می‌دهد. رمز، توکن، لینک اشتراک، کانفیگ سرور و مقصدهای ترافیک هرگز ثبت نمی‌شوند.",
                    "صفحهٔ لاگ، لاگ زنده را نشان می‌دهد و بعد از راه‌اندازی دوباره هم می‌ماند. ۱۰۰۰ خط آخر را نگه می‌دارد و عنوانش نشان می‌دهد چند خط از ۱۰۰۰ را دارد. «کپی» آن را در کلیپ‌بورد می‌گذارد، «خروجی گرفتن» همیشه فایل متنی می‌سازد (حتی اگر هنوز فایل لاگی نباشد؛ سربرگش آن‌وقت می‌گوید لاگ‌گیری روشن است یا نه، فایل لاگ کجا باید باشد و خطای نوشتن چه بوده است) و «پاک کردن» اول تأیید می‌گیرد و پیش‌فرض امن «خیر» است. وقتی پشتیبانی خواست، فایل خروجی را بفرستید؛ هیچ رازی در آن نیست.",
                    "«عیب‌یابی مسیرها» مسیرهای ریزالوری را که تونل استفاده می‌کند با وضعیت، نوع انتقال و زمان پاسخ نشان می‌دهد و «کپی برای پشتیبانی» کل گزارش را در کلیپ‌بورد می‌گذارد.",
                    "«سابقهٔ اتصال» نشست‌های قبلی روی همین دستگاه را با نام سرور، زمان، مدت و حجم مصرفی فهرست می‌کند و تازه‌ترین نشست‌ها را نگه می‌دارد. حذف سابقه اول تأیید می‌گیرد و پیش‌فرض امن «خیر» است.",
                    "«بررسی نسخهٔ جدید» فقط بررسی می‌کند و اگر نسخه‌ای باشد لینک دانلود می‌دهد؛ برنامه خودش را خودکار به‌روز نمی‌کند.",
                    "«پشتیبان‌گیری» سرورها، لینک‌های اشتراک، فهرست‌های ریزالور سفارشی و واردشده، فهرست عبور و تنظیمات را در یک فایل دلخواه ذخیره می‌کند، با همان قالب آنبار اندروید، پس بین این دو جابه‌جا می‌شود. فایل را خصوصی نگه دارید، چون کلید سرورها و لینک‌های اشتراک در آن است. «بازگردانی» اول نشان می‌دهد چه چیزهایی در فایل است؛ تنظیمات فعلی با تنظیمات پشتیبان جایگزین می‌شوند، سرورها و اشتراک‌ها اضافه می‌شوند و آن‌هایی که از قبل دارید نادیده گرفته می‌شوند. در فایل نیست: رمز پراکسی، ریزالورهایی که اسکن پیدا کرده (بعد از بازگردانی دوباره اسکن کنید) و تنظیماتی که برای یک شبکهٔ خاص ذخیره شده‌اند.",
                } },
            new Topic { Id = "nettest", Title = "تست شبکه",
                Body = new[]
                {
                    "در تنظیمات، زیر بخش «اتصال»، «تست شبکه» قدم‌به‌قدم بررسی می‌کند روی شبکهٔ فعلی چه چیزی عبور می‌کند: DNS ساده، رسیدن DNS به سرور شما روی UDP و TCP، و یک دست‌دادن واقعی تونل. چه وصل باشید چه نه کار می‌کند و خودش چیزی را تغییر نمی‌دهد.",
                    "تست، حالت TCP و دقیقاً همان اندازهٔ جوابی را پیشنهاد می‌دهد که تونل به آن رسید، با پله‌های ۴۸ بایتی از ۵۱۲ تا ۱۲۳۲ که ۱۲۳۲ یعنی «خودکار». دکمهٔ «برای این شبکه استفاده کن» آن تنظیمات را فقط برای همان شبکه ذخیره می‌کند و در هر اتصال روی آن شبکه به کار می‌برد؛ با «فراموش کن» حذف می‌شود و شبکه‌های دیگر تنظیمات عمومی خودشان را نگه می‌دارند.",
                    "گزارش تست فقط نشانی ریزالورها را دارد، نه نشانی یا کلید سرور شما؛ می‌توانید آن را کپی کنید و برای پشتیبانی بفرستید.",
                    "توجه: ترافیک تونل DNS را می‌توان به‌عنوان تونل شناخت؛ آنبار این واقعیت را پنهان نمی‌کند.",
                } },
            new Topic { Id = "geo", Title = "عبور مستقیم ایران و فایل‌های جغرافیایی",
                Body = new[]
                {
                    "عبور مستقیم ایران سایت‌ها و IPهای ایرانی را مستقیم وصل می‌کند، از جمله فهرست بزرگی از سایت‌های ایرانی بیرون از ‎.ir‎. در نصب تازه پیش‌فرض روشن است و IP واقعی شما برای سایت‌هایی که مستقیم می‌روند دیده می‌شود.",
                    "این فهرست‌ها داخل برنامه نیستند تا برنامه کوچک بماند: وقتی با عبور مستقیم روشن وصل شوید از داخل تونل دانلود می‌شوند، وقتی یک روز از عمرشان بگذرد خودشان تازه می‌شوند (بعد از تلاش ناموفق با کمی مکث) و هر وقت خواستید با «به‌روزرسانی فایل‌های جغرافیایی» به‌روزشان کنید. تنظیمات ← مسیریابی و صفحهٔ جزئیات عبور جغرافیایی نسخهٔ فهرست‌ها، شمارش‌ها و تاریخ آخرین به‌روزرسانی را نشان می‌دهند و خطای دانلود با پیامی کوتاه و روشن نمایش داده می‌شود.",
                    "وقتی وصل هستید، بررسی به‌روزرسانی و دانلود فهرست‌ها از داخل تونل انجام می‌شوند و اگر ناموفق شوند، بیرون از تونل دوباره امتحان نمی‌شوند.",
                } },
            new Topic { Id = "tray", Title = "آیکن سینی، بستن و خروج",
                Body = new[]
                {
                    "بستن پنجره با دکمهٔ × آنبار را نمی‌بندد: پنجره به سینی سیستم کنار ساعت می‌رود و پراکسی روشن می‌ماند. روی آیکن Ub در سینی بزنید تا پنجره برگردد.",
                    "آیکن سینی وقتی قطع هستید خاکستری است و فقط وقتی پراکسی آماده است رنگی می‌شود، پس رنگش همیشه حقیقت اتصال را می‌گوید. با نگه‌داشتن نشانگر روی آن وضعیت دیده می‌شود و اگر «نمایش سرعت روی آیکون تری» روشن باشد سرعت زندهٔ دانلود و آپلود هم هست؛ خود آیکن هیچ‌وقت عوض نمی‌شود.",
                    "منوی راست‌کلیک سینی می‌تواند پنجره را نشان دهد یا پنهان کند، وصل یا قطع کند، حالت اتصال را عوض کند و خارج شود. زیر «حالت اتصال»، گزینه‌های VPN و پراکسی روی حالت فعلی تیک دارند؛ تعویض از آنجا دقیقاً مثل انتخابگر نوار کناری است — هنگام اتصال حالت فعلی را متوقف و حالت دیگر را با همان سرور شروع می‌کند و هنگام وصل‌شدن یا تعویض، گزینه‌ها غیرفعال‌اند و VPN هم وقتی این نسخه سرویس VPN ندارد (نصب فقط برای یک کاربر یا قابل‌حمل) غیرفعال است. اگر تعویض از سینی ناموفق باشد، پنجره باز می‌شود تا خطا را ببینید. «خروج» تنها بستن کامل است: پراکسی را متوقف می‌کند و تنظیمات قبلی پراکسی سیستمی ویندوز را برمی‌گرداند.",
                    "فقط یک نسخه از آنبار هم‌زمان اجرا می‌شود؛ بازکردن دوباره‌اش همان پنجرهٔ موجود را جلو می‌آورد. اگر نسخهٔ تازه نصب می‌کنید، اول از سینی از آنبار خارج شوید، چون نصب‌کننده از برنامهٔ در حال اجرا می‌خواهد بسته شود.",
                } },
            new Topic { Id = "about", Title = "درباره، به‌روزرسانی و حمایت از آنبار",
                Body = new[]
                {
                    "صفحهٔ «درباره» نسخهٔ برنامه، نسخهٔ هستهٔ Soar و لینک‌های وب‌سایت، کانال تلگرام و کد منبع را نشان می‌دهد. فونت‌های رابط کاربری داخل خود برنامه قرار دارند — «Inter» برای انگلیسی و ارقام لاتین و «وزیرمتن» برای فارسی — تا بدون نیاز به نصب فونت روی ویندوز درست دیده شوند.",
                    "«بررسی نسخهٔ جدید» فقط بررسی می‌کند: اگر نسخهٔ تازه‌تری باشد، نسخه و لینک دانلود صفحهٔ انتشار را نشان می‌دهد. هیچ چیزی خودکار دانلود یا نصب نمی‌شود.",
                    "بخش حمایت، نشانی‌های کمک مالی را با دکمهٔ کپی دارد، برای هر کسی که بخواهد از توسعه حمایت کند. کپی‌کردن نشانی به‌خودی‌خود چیزی نمی‌فرستد.",
                    "نسخهٔ قابل‌حمل و نصب فقط برای یک کاربر حالت پراکسی را می‌دهند؛ فایل‌های هسته را کنار فایل برنامه نگه دارید، چون رابط کاربری هسته را کنار خودش اجرا می‌کند. حالت VPN به نصب برای همهٔ کاربران در Program Files نیاز دارد که سرویس محدود VPN را یک بار با تأیید مدیر ثبت می‌کند. حذف نصب سرویس و قواعد VPN را پاک می‌کند، تنظیمات و سرورهایتان را در پوشهٔ کاربری نگه می‌دارد و ورودی اجرای خودکارتان را حذف می‌کند. اگر حذف نصب روزی به‌خاطر ناموفق‌بودن پاک‌سازی VPN متوقف شد، فایل‌های برنامه را دستی پاک نکنید: ویندوز را راه‌اندازی مجدد کنید و دوباره حذف نصب کنید، یا اول نسخهٔ تازه‌تر آنبار را روی همین نسخه نصب کنید؛ نصب‌کنندهٔ تازه ابزار پاک‌سازی خودش را دارد و قواعد قدیمی را پاک می‌کند.",
                } },
            new Topic { Id = "fix", Title = "عیب‌یابی اتصال",
                Body = new[]
                {
                    "وصل نمی‌شود؟ مطمئن شوید یک سرور انتخاب شده و زون و کلید عمومی‌اش درست است؛ دکمهٔ «تست» روی کارت سرور بررسی می‌کند از راه تونل آزمایشی جواب می‌دهد یا نه.",
                    "کند است یا قطع‌ووصل می‌شود؟ اسکن ریزالور تازه بگیرید، «سریع‌ترین» را در صفحهٔ سرورها روشن کنید، «تست شبکه» را در تنظیمات ← اتصال اجرا کنید و اگر شبکه‌تان UDP را محدود می‌کند «حالت TCP» را روشن کنید؛ کمک می‌کند، ولی منابع بیشتری مصرف می‌کند.",
                    "یک برنامه یا سایت باز نمی‌شود ولی بقیه کار می‌کنند؟ در حالت پراکسی بررسی کنید خود برنامه از پراکسی استفاده می‌کند یا از پراکسی سیستمی پیروی می‌کند و DNS از روی پراکسی رد می‌شود؛ در فایرفاکس گزینهٔ «Proxy DNS when using SOCKS v5» باید روشن باشد. در حالت VPN بررسی کنید برنامه به UDP عمومی، تماس زنده یا QUIC نیاز دارد یا نه؛ تونل DNS آن‌ها را حمل نمی‌کند.",
                    "گوشی نمی‌تواند از پراکسی شبکهٔ محلی استفاده کند؟ بررسی کنید LAN روشن است، گوشی روی همان وای‌فای است، نشانی همان نشانی شبکهٔ محلی در تنظیمات است نه 127.0.0.1، و آنبار در فایروال ویندوز برای شبکه‌های خصوصی مجاز است.",
                    "تنظیماتی مثل پورت، احراز هویت، LAN، حالت TCP و اندازهٔ جواب DNS از اتصال بعدی اعمال می‌شوند؛ بعد از تغییرشان یک بار قطع و وصل کنید. اگر نام کاربری یا رمز را ویرایش کرده‌اید، پیش از دکمهٔ پراکسی تلگرام «ذخیره» را بزنید.",
                    "مشکل ماند؟ صفحهٔ لاگ را باز کنید، دوباره امتحان کنید و لاگ را خروجی بگیرید یا گزارش مسیرها را برای پشتیبانی کپی کنید. لاگ زمان و سطح خطا دارد و رمز یا لینک اشتراک در آن نیست.",
                } },
            new Topic { Id = "privacy", Title = "حریم خصوصی و امنیت",
                Body = new[]
                {
                    "آنبار حساب کاربری ندارد و ردیابی نمی‌کند. سرور را خودتان می‌آورید و برنامه هیچ سرور آماده‌ای ندارد، پس نقطهٔ خروجتان دست کس دیگری نیست.",
                    "حالت VPN، IPv4 و IPv6 و DNS را می‌گیرد و با kill switch می‌تواند هنگام خرابی تونل ترافیک را بسته نگه دارد. حالت پراکسی فقط برنامه‌هایی را پوشش می‌دهد که پراکسی در آن‌ها تنظیم شده یا از پراکسی سیستمی پیروی می‌کنند؛ بقیهٔ ترافیک مستقیم وصل می‌شود، پس برچسبش «پراکسی آماده» است و ادعا نمی‌کند محافظت شده‌اید.",
                    "نام کاربری و رمز پراکسی روی همین دستگاه به‌صورت تصادفی ساخته می‌شوند، با DPAPI نگه داشته می‌شوند و هرگز در خروجی تنظیمات یا لاگ نمی‌آیند. فقط از راه لینک محلی و بعد از تأیید شما به تلگرام می‌رسند و QR گوشی هم آن‌ها را فقط داخل همان پنجرهٔ تأیید و وقتی LAN روشن است نشان می‌دهد.",
                    "LAN پیش‌فرض خاموش است. با LAN روشن و احراز هویت خاموش، هر کسی در شبکهٔ محلی شما بدون رمز می‌تواند از پراکسی استفاده کند؛ برنامه در تنظیمات و خانه دربارهٔ این حالت هشدار می‌دهد.",
                    "عبور مستقیم ایران و فهرست عبور سفارشی آن سایت‌ها را مستقیم می‌فرستند و IP واقعی شما برایشان دیده می‌شود. عبور مستقیم ایران در نصب تازه پیش‌فرض روشن است و فهرست عبور سفارشی خالی شروع می‌شود.",
                    "لاگ‌ها روی همین دستگاه می‌مانند، اندازه‌شان محدود است و هیچ‌وقت آپلود نمی‌شوند. لینک اشتراک، کانفیگ سرور، رمز و مقصدهای ترافیک در آن‌ها ثبت نمی‌شود.",
                } },
            new Topic { Id = "keys", Title = "میانبرهای صفحه‌کلید", Body = null, Keys = new[]
            {
                new[] { "F1", "باز کردن همین راهنما" },
                new[] { "Esc", "بستن پنجره‌های بازشونده" },
                new[] { "Tab · Shift + Tab", "حرکت بین دکمه‌ها و فیلدها" },
                new[] { "Enter · Space", "فعال‌کردن دکمهٔ انتخاب‌شده" },
            } }
        };

        private readonly Dictionary<string, TopicWidgets> _widgets =
            new Dictionary<string, TopicWidgets>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Border> _topicBorders =
            new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        private string _openTopicId = "home";
        private bool _builtPersian;

        public GuidePage()
        {
            InitializeComponent();
            BuildTopics();
            SearchBox.Text = string.Empty;
            // Topic widgets resolve theme brushes in code once, so a
            // theme swap must rebuild them (open topic + search text
            // survive, same as the language-change rebuild).
            ThemeManager.ThemeChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                BuildTopics();
                SearchBox_TextChanged(this, null);
            });
        }

        public void Refresh()
        {
            TitleText.Text = Strings.Get("help_title");
            SubtitleText.Text = Strings.Get("help_sub");
            SearchLabelText.Text = Strings.Get("help_search_ph");
            QuickStartTitle.Text = Strings.Get("qs_title");
            Step1Title.Text = Strings.Get("qs1_t");
            Step1Body.Text = Strings.Get("qs1_b");
            Step2Title.Text = Strings.Get("qs2_t");
            Step2Body.Text = Strings.Get("qs2_b");
            Step3Title.Text = Strings.Get("qs3_t");
            Step3Body.Text = Strings.Get("qs3_b");
            AddServerButton.Content = Strings.Get("add_server_t");
            GoHomeButton.Content = Strings.Get("qs_go_home");
            CopyProxyButton.Content = Strings.Get("qs_copy_proxy");
            TopicsTitleText.Text = Strings.Get("topics_title");
            NoResultsText.Text = Strings.Get("help_no_results");
            SupportTitleText.Text = Strings.Get("help_support_t");
            SupportBodyText.Text = Strings.Get("help_support_b");
            SupportWebsiteTitle.Text = Strings.Get("al_support");
            SupportTelegramTitle.Text = Strings.Get("about_link_telegram");
            string supportChevron = Strings.IsPersian ? "‹" : "›";
            SupportWebsiteChevron.Text = supportChevron;
            SupportTelegramChevron.Text = supportChevron;
            // LTR address subtitles align to the start edge in both
            // languages, exactly like the About link rows: left in
            // English, right in Persian.
            TextAlignment subAlign = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left;
            SupportWebsiteSub.TextAlignment = subAlign;
            SupportTelegramSub.TextAlignment = subAlign;
            A11y.Label(SupportWebsiteRow, Strings.Get("al_support"));
            A11y.Label(SupportTelegramRow, Strings.Get("about_link_telegram"));
            A11y.Label(CopyProxyButton, Strings.Get("qs_copy_proxy"));
            // The topics are built per language; rebuild when the
            // language changed (search text + open topic survive: the
            // search re-runs on the new list, the open topic id stays).
            if (_builtPersian != Strings.IsPersian)
            {
                BuildTopics();
                SearchBox_TextChanged(this, null);
            }
        }

        // The topic list in the effective language (FA when Persian).
        private static Topic[] ActiveTopics()
        {
            return Strings.IsPersian ? TopicsFa : Topics;
        }

        private void BuildTopics()
        {
            TopicsPanel.Children.Clear();
            _widgets.Clear();
            _topicBorders.Clear();
            _builtPersian = Strings.IsPersian;
            foreach (var topic in ActiveTopics())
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
                    // Same row style as About/Settings rows: transparent,
                    // hover wash, content stretched (title at the start
                    // edge, chevron at the end edge, mirrored in RTL).
                    Style = (Style)FindResource("LinkRowButton"),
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
                    FontSize = TypeScale.Body,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var chevron = new TextBlock
                {
                    Text = "▸",
                    FontSize = TypeScale.Body,
                    Foreground = (Brush)FindResource("MutedBrush"),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(title, 0);
                Grid.SetColumn(chevron, 1);
                headerGrid.Children.Add(title);
                headerGrid.Children.Add(chevron);
                header.Content = headerGrid;
                A11y.Label(header, topic.Title);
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
                            FontSize = TypeScale.Body,
                            Foreground = (Brush)FindResource("TextBrush"),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        // (1.0.8-beta3) Keycap on the shared capsule
                        // style: fixed height, text centred. Consolas
                        // (ascent 1521 / descent 527 per 2048) puts its
                        // cap height ~0.08em above the line-box centre,
                        // so the label is nudged down 1px (top margin 2
                        // inside a centred box = 1px shift).
                        var kbd = new Border
                        {
                            Style = (Style)FindResource("Capsule"),
                            BorderBrush = (Brush)FindResource("OutlineBrush"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(8, 0, 8, 0),
                            Margin = new Thickness(8, 0, 0, 0),
                            Background = (Brush)FindResource("SurfaceVariantBrush")
                        };
                        kbd.Child = new TextBlock
                        {
                            Style = (Style)FindResource("CapsuleText"),
                            Text = key[0],
                            FontSize = TypeScale.Small,
                            FontWeight = FontWeights.Normal,
                            FontFamily = new FontFamily("Consolas"),
                            Foreground = (Brush)FindResource("TextBrush"),
                            FlowDirection = FlowDirection.LeftToRight,
                            Margin = new Thickness(0, 2, 0, 0)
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
                                FontSize = TypeScale.Small,
                                FontFamily = new FontFamily("Consolas"),
                                Foreground = (Brush)FindResource("TextBrush"),
                                Background = (Brush)FindResource("SurfaceVariantBrush"),
                                Padding = new Thickness(8, 6, 8, 6),
                                Margin = new Thickness(0, 4, 0, 4),
                                FlowDirection = FlowDirection.LeftToRight,
                                TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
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
                                FontSize = TypeScale.Body,
                                Foreground = (Brush)FindResource("BrandBlue"),
                                Background = Brushes.Transparent,
                                BorderThickness = new Thickness(0),
                                Padding = new Thickness(0),
                                FlowDirection = FlowDirection.LeftToRight,
                                VerticalContentAlignment = VerticalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            };
                            var copy = new Button
                            {
                                Content = Strings.Get("copy"),
                                Style = (Style)FindResource("OutlineButton"),
                                Tag = url
                            };
                            A11y.Label(copy, Strings.F("a11y_copy_value", "v", url));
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
                                FontSize = TypeScale.Body,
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

        // Clicking the label focuses the field, like a placeholder.
        private void SearchLabel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text != null ? SearchBox.Text.Length : 0;
            e.Handled = true;
        }

        // Esc clears the query (and only the query) while searching.
        private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Clear();
                e.Handled = true;
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = NormalizeSearch(SearchBox.Text);
            int shown = 0;
            foreach (var topic in ActiveTopics())
            {
                // Never throw while typing, even if a theme/language
                // rebuild is mid-flight and a widget is not there yet.
                Border border;
                TopicWidgets widgets;
                if (!_topicBorders.TryGetValue(topic.Id, out border) ||
                    !_widgets.TryGetValue(topic.Id, out widgets))
                    continue;
                bool match = string.IsNullOrEmpty(query) || TopicMatches(topic, query);
                border.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match)
                {
                    shown++;
                    // While searching, expand every match so the user sees
                    // the text; with no query, restore the single open topic.
                    widgets.Body.Visibility = string.IsNullOrEmpty(query)
                        ? (string.Equals(topic.Id, _openTopicId, StringComparison.OrdinalIgnoreCase)
                            ? Visibility.Visible : Visibility.Collapsed)
                        : Visibility.Visible;
                    widgets.Chevron.Text = widgets.Body.Visibility == Visibility.Visible ? "▾" : "▸";
                }
            }
            NoResultsText.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool TopicMatches(Topic topic, string query)
        {
            if (NormalizeSearch(topic.Title).Contains(query)) return true;
            if (topic.Body != null)
            {
                foreach (var p in topic.Body)
                {
                    if (NormalizeSearch(p).Contains(query)) return true;
                }
            }
            if (topic.Keys != null)
            {
                foreach (var key in topic.Keys)
                {
                    if (NormalizeSearch(key[0]).Contains(query) ||
                        NormalizeSearch(key[1]).Contains(query)) return true;
                }
            }
            return false;
        }

        // Search normalization for FA + EN: case-fold, unify the
        // Arabic/Persian letter variants a keyboard may produce
        // (ي/ی, ك/ک, ة/ه), drop ZWNJ and Arabic diacritics, and fold
        // Persian/Arabic digits to Latin so "۵۱۲" finds "512".
        private static string NormalizeSearch(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var chars = new char[text.Length];
            int n = 0;
            foreach (char c in text.Trim().ToLowerInvariant())
            {
                if (c == '\u200C' || c == '\u200D' || (c >= '\u064B' && c <= '\u0652'))
                    continue;
                char mapped = c;
                if (c == '\u064A') mapped = '\u06CC';       // ي -> ی
                else if (c == '\u0643') mapped = '\u06A9';  // ك -> ک
                else if (c == '\u0629') mapped = '\u0647';  // ة -> ه
                else if (c >= '\u06F0' && c <= '\u06F9') mapped = (char)('0' + (c - '\u06F0'));
                else if (c >= '\u0660' && c <= '\u0669') mapped = (char)('0' + (c - '\u0660'));
                chars[n++] = mapped;
            }
            return new string(chars, 0, n);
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
            ClipboardSafe.TryCopy("socks5://127.0.0.1:" + AppState.Current.Settings.SocksPort);
        }

        // Topic-body link rows keep their Copy button (only the
        // bottom support section uses About-style link rows).
        private void CopyLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string url)
            {
                ClipboardSafe.TryCopy(url);
            }
        }

        // Whole support rows open their target in the default
        // browser/app, the same pattern as the About link rows.
        private void SupportRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string url && !string.IsNullOrWhiteSpace(url))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception)
                {
                    Toast.ShowKey("link_open_fail");
                    ClipboardSafe.TryCopy(url, false);
                }
            }
        }
    }
}
