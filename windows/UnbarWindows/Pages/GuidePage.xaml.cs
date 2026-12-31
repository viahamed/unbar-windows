using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Guide page (Android parity, adapted to the desktop): a
    // search box that filters the topic list as you type and opens the
    // matches, a mode-aware three-step quick start, the topics in
    // app order on one page (27 topics in 5 groups, same
    // order and paragraph counts in Persian and English), each topic
    // expanding/collapsing independently (all closed at first), and a
    // support-links section at the end (questions/problems, not the
    // donation card on About). The bodies are honest about Windows:
    // VPN is full-tunnel only after verification; in Proxy mode
    // "Protected" means the server tunnel is authenticated and
    // answering (beside "Proxy ready" for the local proxy), the
    // SOCKS proxy is not set by the system-proxy
    // button for apps that ignore it, and the proxy password is
    // per-install random and DPAPI-stored; it reaches Telegram only
    // via the local tg:// link after the user's confirmation.
    public partial class GuidePage : UserControl, IPageRefreshable
    {
        // One topic. Paragraphs starting with "code:" render monospace,
        // "link:" renders as a copyable address; Keys is used only by
        // the Keyboard shortcuts topic.
        private sealed class Topic
        {
            public string Id;
            public string Title;
            public string[] Body;
            public string[][] Keys;
        }

        private sealed class TopicGroup
        {
            public string Id;
            public string Title;
            public Topic[] Topics;
        }

        private sealed class TopicWidgets
        {
            public StackPanel Body;
            public Button Header;
            public RotateTransform ChevronRotate;
        }

        // 27 topics in 5 groups, in app order. Settings topics
        // follow the Settings cards exactly: Connection, Resolvers,
        // Psiphon, Routing, Protection, Local proxy, Share,
        // Bandwidth, Appearance, Backup, System. GroupsFa
        // below mirrors this order and the paragraph counts exactly.
        private static readonly TopicGroup[] Groups = new[]
        {
            new TopicGroup { Id = "start", Title = "Getting started", Topics = new[]
            {
                new Topic { Id = "start", Title = "Start here",
                    Body = new[]
                    {
                    "Unbar gets you online when normal internet is cut and only DNS still works. It hides your traffic inside ordinary DNS lookups and sends them through DNS servers (called resolvers) to your own Unbar server, which then reaches the open internet.",
                    "1. Open Servers and add a server: press Add and type its details, or import an unbar:// link, a JSON config or a subscription someone gave you. There is no QR scanning for adding servers on Windows. The app comes with no server.",
                    "2. Come back to Home, choose VPN (blue, the whole computer) or Proxy (orange, only apps you set up) in the sidebar, and press Connect. The first connect can take up to a minute while Unbar finds resolvers that work on your network.",
                    "3. When the button reads Disconnect, you are online: in VPN mode every app is covered; in Proxy mode set the local proxy in your apps (or let Connect set the Windows system proxy). Leave the rest on its defaults; the topics below explain each part when you need it.",
                    } },
                new Topic { Id = "detectability", Title = "What the tunnel hides — and what it doesn’t",
                    Body = new[]
                    {
                    "Your traffic inside the tunnel is encrypted, so no one watching the network can read what you send or receive. But they can still tell you are using a DNS tunnel: all your lookups go to one tunnel domain, and their shape, timing and volume stand out from ordinary DNS traffic. While a session lasts, it can also be linked across the resolvers it uses. This is how DNS tunneling works, not a flaw in the app — anyone who can see your DNS traffic, such as your network operator, can tell a tunnel is in use, even though they cannot read what is inside it.",
                    } },
                new Topic { Id = "sidebar", Title = "Sidebar and Guide",
                    Body = new[]
                    {
                    "The sidebar always stays in place: Home, Servers, Settings, About and Guide, with the connection-mode selector (VPN in logo blue, Proxy in logo orange) under the Unbar logo. The highlighted entry is the page you are on. This Guide is one page: search at the top filters the topics and opens the matches, the quick start sits above them, and each topic below opens and closes on its own — several can stay open at once. F1 opens this Guide from anywhere in the app.",
                    } },
                new Topic { Id = "setup-server", Title = "Setting up your server & the Telegram bot",
                    Body = new[]
                    {
                    "Unbar ships with no ready-made server; before you can add a server in this app, you first set up your own. You need a Linux VPS with systemd and root access, plus a domain whose DNS you manage yourself. Setup is done with the open-source unbar-server script: it installs Soar on port 53, gets an HTTPS certificate for the subscription file, and at the end gives you a subscription link and an unbar:// link to enter on the Servers page.",
                    "Before installing, create these records in your domain's DNS panel (the zone r.example.com and the subdomain sub.example.com are only examples) and open ports 53/udp and 53/tcp — and in Caddy mode also 80/tcp and the HTTPS port (443 by default) — in your firewall and cloud Security Group. If your domain is on Cloudflare, the records must be DNS only (grey cloud), not Proxied.",
                    "code:NS r.example.com -> ns.example.com · A ns.example.com -> <SERVER_IP> · A sub.example.com -> <SERVER_IP>",
                    "Option 1 — install directly on the VPS: this one command fetches the script from the unbar-server repo and opens the interactive menu; the downloaded script is checked against its published SHA-256 before it runs, and if it doesn't match, the install stops and the previous version is left untouched. Then the setup wizard asks, in order, for the tunnel zone, the subscription-file subdomain and the server name, and from then on the server is managed with sudo unbar.",
                    "code:curl -fsSL https://raw.githubusercontent.com/viahamed/unbar-server/latest/install.sh | sudo bash",
                    "Option 2 — the Unbar-Server Telegram bot: if you'd rather not use SSH and a terminal, the @UnbarServerBot bot does the same install step by step inside Telegram; it asks for the server IP and password each time and wipes the password from memory right after the job. It can also create the Cloudflare DNS records itself: at the “DNS records” step choose “Automatic with Cloudflare” and give it an API Token with only Zone › DNS › Edit access on that same domain; the token is not stored, and you should revoke it after the install. After installing, the bot's “Server management” section is there for status, links and managing the server.",
                    "Both options end at exactly the same server with the same output; pick whichever is simpler for you. The full step-by-step guide is on the server page of the Unbar website (unbar.cc/server.html) and in the server script repo.",
                    "link:https://github.com/viahamed/unbar-server",
                    "link:https://t.me/UnbarServerBot",
                    } },
            } },
            new TopicGroup { Id = "home", Title = "Home and connection", Topics = new[]
            {
                new Topic { Id = "status", Title = "Status and IP",
                    Body = new[]
                    {
                    "The status card at the top of Home shows the server you use. Press Connect at the bottom of the card to start; while it works the button says “Connecting…” and then “Authenticating…”. When the button reads Disconnect, you are connected; press it to stop. If the server stops answering or traffic is blocked, the card turns grey and the tag says so, instead of pretending everything is fine; brief reconnecting does not colour the card. If you have no server yet, Home shows an Add server button instead — Unbar ships with no ready-made server.",
                    "While connected, a chip under the server's name shows the country's full name (for example Germany) and the server's IP beside it. This is where your traffic comes out on the internet; sites see this IP, not yours. The country is looked up from the server IP, the zone address is not shown here, and no stale IP or country from an earlier session is kept while disconnected or connecting.",
                    "The tags on the card show the server status and the mode. In Proxy mode, “Protected” means the tunnel to the server is authenticated and answering, and “Proxy ready” beside it means the local proxy is answering; only apps set to use the proxy go through the tunnel. In VPN mode, “Protected” shows only after the tunnel is authenticated and Wintun, routes, DNS and the kill switch have been verified, and every app is covered.",
                    } },
                new Topic { Id = "mode", Title = "VPN or Proxy mode",
                    Body = new[]
                    {
                    "Choose the connection mode in the sidebar under the Unbar logo, below “Connection mode”. VPN uses logo blue and Proxy uses logo orange. The choice is saved, and the two modes are never active together. Switching while connected stops the current mode and reconnects in the new mode on the same server, which takes about 10 seconds; if switching fails, Unbar stays disconnected rather than silently falling back to a direct connection.",
                    "VPN sends the computer's TCP traffic and DNS through the tunnel, including apps that have no SOCKS5 or HTTP setting; this is what most people want. IPv4 and IPv6 are both captured; if the server has no IPv6 exit, IPv6 stays blocked inside the tunnel and apps fall back to IPv4 instead of leaking directly.",
                    "VPN needs the limited Unbar VPN service installed for all users. The interface itself runs without administrator rights and does not ask for UAC on every connect. A per-user or portable copy stays Proxy-only until the all-users installation provides the service.",
                    "Proxy mode only serves the apps you set up yourself to use Unbar's local SOCKS5 and HTTP proxy, or that follow the Windows system proxy. Its tags say “Protected” for the server tunnel and “Proxy ready” for the local proxy; apps that ignore the proxy still connect directly. Either way, Unbar remembers recent DNS answers, so apps keep working through a short drop.",
                    "General UDP, games and QUIC are not carried by the DNS tunnel, in either mode. DNS is handled, and other UDP is blocked so apps can fall back to TCP where they support it.",
                    "If VPN mode will not start, try connecting once more so the error is fresh in the log, then export it from Settings → System & diagnostics and send that file to support; it contains no secrets. Never send the hev-socks5-tunnel.yml file from the ProgramData folder — it holds a temporary connection credential.",
                    } },
                new Topic { Id = "psiphon-home", Title = "Psiphon on Home",
                    Body = new[]
                    {
                    "The Psiphon row sits at the bottom of the connection card. The title and switch sit together, with the country opposite them. Fastest is a neutral chip. A manually chosen country is accent-coloured in the list. While Psiphon connects, a small spinner replaces the arrow beside the country. Hide the row with Show on Home in Settings.",
                    } },
                new Topic { Id = "proxy-card", Title = "The local proxy card",
                    Body = new[]
                    {
                    "In Proxy mode, the Local proxy card on Home has one panel with SOCKS5 and HTTP on one row, each label beside its full address, for example 127.0.0.1:1080 for SOCKS5 and 127.0.0.1:8080 for HTTP, with a copy icon beside the address. Copying gives the plain address only, with no username or password. The tag on the card shows whether the proxy is running or stopped. In VPN mode the VPN card is shown, and this Local proxy card joins it when “Share connection (LAN)” is on, so other devices can use the proxy while this computer uses the VPN; with LAN off it stays hidden in VPN mode.",
                    "Ports are changed only in Settings, in the Local SOCKS proxy section, where the SOCKS5 port and HTTP port sit on one line. Home always shows the current addresses with the saved ports, and a port change applies from the next connection.",
                    "Below the panel are the proxy username and password, behind the “Show username & password” switch at the end of its row. Both proxies share them. Change them here or in Settings, then press Save.",
                    "Turn authentication on or off in Settings with “Require password”. Keep it on unless you have a reason not to, especially with LAN on.",
                    "Inside the same card are the “Set system proxy” button (Proxy mode only; hidden in VPN mode) and, while Share LAN is on, the “Device connection QR” button. Set system proxy points the Windows HTTP and HTTPS proxy at the local HTTP address, with local addresses excepted, so browsers and apps that follow the system settings use the tunnel; while it is set, the button becomes “Restore system proxy”. Connect sets it automatically, and Disconnect or exiting the app restores the previous Windows settings. The username and password are never written into Windows settings; while authentication is on, the browser or app asks for them itself.",
                    "“Device connection QR” opens one window with Telegram, SOCKS5 and Manual tabs for another device on the same Wi-Fi. The Telegram tab carries this computer's LAN address and the SOCKS5 port in a standard Telegram proxy QR; the SOCKS5 tab is for other proxy apps, and Manual shows the exact address, port and credentials to type. If you edited the credentials without saving, the app asks you to save first instead of using old values. The QR is shown only in that window and is never saved or logged.",
                    } },
                new Topic { Id = "connect-apps", Title = "Connecting & setting the proxy in apps",
                    Body = new[]
                    {
                    "Pick a server and a connection mode, then press Connect on Home. VPN needs no per-app setup. In Proxy mode, set the proxy in each app or use the system proxy.",
                    "The simplest way to cover most apps in Proxy mode is the system proxy: Connect sets the Windows HTTP and HTTPS proxy automatically, with local-network exceptions, and Disconnect, exiting the app or a crash restores the previous Windows settings so your internet is not left broken. Some apps ignore the system proxy; for those, set the SOCKS5 address 127.0.0.1 and port 1080 (or your saved port) in the app itself, with the username and password while authentication is on.",
                    "Firefox: open Settings → General → Network Settings → Settings, choose Manual proxy configuration, set SOCKS Host to 127.0.0.1 and port 1080, select SOCKS v5 and enable “Proxy DNS when using SOCKS v5” so DNS goes through the tunnel too.",
                    "Chrome and Edge have no built-in SOCKS setting; they follow the system proxy, or you can launch them with this flag or use a proxy-manager extension.",
                    "code:--proxy-server=socks5://127.0.0.1:1080",
                    "Telegram Desktop: enter the SOCKS5 address 127.0.0.1 and the saved port in Telegram's connection settings yourself, with the username and password while authentication is on. For Telegram on another device, use the Telegram tab in “Device connection QR” while Share LAN is on.",
                    } },
                new Topic { Id = "stats", Title = "The connection stat cards",
                    Body = new[]
                    {
                    "Download and upload — how fast data is moving through the tunnel right now. DNS tunnels are much slower than normal internet, so expect kilobytes per second rather than megabytes: fine for messaging and light browsing, slow for video.",
                    "Latency — how long a round trip to your server takes through the tunnel, measured again every 10 seconds. Lower is better; under 200 ms feels fast, and a few seconds is normal on a heavily filtered network.",
                    "Connection quality — five bars show how well the connection is working: more lit bars, a better connection. Bars go out when answers get lost, when replies are slow, when some of the resolvers in use stop working, or when the server stops answering; a server that sends no signed answer for 10 seconds drops to one bar, while a DNS tunnel's normal latency of about 300 ms costs no bars. Before you connect, while connecting or authenticating, and until a resolver is working, the card shows a dash (—).",
                    "Active resolvers — how many resolvers are carrying your traffic right now. More is usually steadier. When one stops working, Unbar replaces it by itself, so you do not need to scan again.",
                    "Usage today and this month — every DNS byte the tunnel carried today and in this month, counted the same way as the session total and kept on this device. The today counter resets at midnight, and both stay visible while disconnected.",
                    "Session total — how much data this session has carried, upload and download together. It keeps counting if Unbar reconnects on its own. Like your data plan, it counts every DNS byte on the network — queries, answers, empty polls, resends and headers — not only the data inside them, so it is larger than the speeds add up to.",
                    "Connection time — how long you have been connected this time. It starts again after each reconnect.",
                    "Streams — how many connections your apps have open through the tunnel, out of the most it can hold (256). Each app download, chat or page uses a few. If it reaches the limit, new connections wait for a free slot instead of failing.",
                    } },
            } },
            new TopicGroup { Id = "servers", Title = "Servers", Topics = new[]
            {
                new Topic { Id = "add", Title = "Adding a server",
                    Body = new[]
                    {
                    "Use the server you installed with unbar-server on your VPS. See “Setting up your server & the Telegram bot” under Getting started.",
                    "On the Servers page, press Add, beside Fastest and Auto switch. A window opens with three modes: Import config, Manual server and Subscription, and each mode has its own fields. Manual server takes an optional name, the zone (the tunnel domain) and the server public key; the key must be Base64 for exactly 32 bytes, and a duplicate zone and key is rejected, so the same server never appears twice. There is no QR scanning for adding servers in the Windows edition.",
                    "Import config is easier than typing: paste an unbar:// link or a JSON config. Before anything is saved, “Add this server?” shows the server name, its zone and the key fingerprint (the first 16 characters of the SHA-256 of the key, the same on Android); check them, then confirm. The server is added and selected, ready to connect or scan; it never connects by itself. If the link carries resolvers, they become your Custom list, and the window says so.",
                    "Subscription takes an HTTPS subscription link; only HTTPS links are accepted. A new link is fetched first and nothing is saved: “Add this subscription?” shows the link's host and every server it carries with its zone and key fingerprint; only Add saves the subscription and its servers, and the first one is selected. You can add several subscriptions, and each one keeps its own servers. Adding the same link again refreshes the existing subscription instead of creating a duplicate.",
                    "Tip: keep the tunnel domain (zone) short — every DNS query carries the zone name, so a shorter name leaves more room for data in each query and is a little faster.",
                    } },
                new Topic { Id = "servers-manage", Title = "Subscriptions, testing, Fastest, Auto switch & managing",
                    Body = new[]
                    {
                    "Each server card shows the name, country code tag, zone, the latest latency test and a health state, plus a Subscription badge for servers that came from a subscription. Click a card to select that server for the next connection.",
                    "Subscriptions sit in the collapsible Subscription card above the server cards; expand it to see every link. A status pill beside the Subscription heading shows how many servers they hold in total (for example “8 servers”), and each subscription shows its last update time and its own Refresh, Edit and Delete. Refreshing replaces only that subscription's own servers; servers you added by hand and other subscriptions are untouched, and updating a subscription you already added needs no confirmation. Editing a subscription opens the Add window directly in Subscription mode, and changing it to another subscription's link is rejected.",
                    "“Auto-update when the app opens” refreshes all subscriptions when Unbar starts. Refresh works while connected too: the list is fetched through the tunnel; in VPN mode there is no direct fallback, and in Proxy mode a direct HTTPS fetch is tried only if the tunnel fetch fails. While disconnected it is fetched directly over HTTPS, and if that fails it is retried through the tunnel after you connect. Only HTTPS links are accepted.",
                    "If the server you are connected to is still in the refreshed list, the connection is left alone. If it was removed from the subscription, Unbar disconnects first and then replaces the list, so the tunnel never breaks silently. Deleting the subscription of the connected server disconnects first as well.",
                    "Test on a card measures that server through a trial tunnel, and Test all at the top measures every server; manual tests only record latency and health, they never change your selection. Fastest and Auto switch sit side by side at the top of the list, above Subscription, with Add beside them, and work independently; both are off until you turn them on.",
                    "With Fastest on, every manual connect first tests your servers and uses the quickest reachable one; connecting takes a little longer. Turning it on while disconnected also picks the fastest server once, right away. With Fastest off, Unbar uses the server you chose; turning it off while it is measuring cancels the pick, leaving your selection unchanged.",
                    "Auto switch is useful once you have two or more servers, in VPN and Proxy mode alike. If your server stops answering for about 45 seconds while the internet is still there, Unbar first tries reconnecting, then moves the session to another working server (your chosen server is always tried first and is not overwritten; then healthy ones by latency), and lets the failed one rest for a while before trying it again. A connect that fails moves on to the next server, and turning Auto switch off cancels a pending move. It changes only the session server shown on Home, never the server you selected here.",
                    "Edit changes a server's name, zone and public key, with the same validation as adding. Export gives the config as an unbar:// link to copy and import elsewhere, so a friend can add it in one step; the local proxy password never appears in it, and there is no QR export. Share an exported link — and above all a subscription link, which hands over the whole subscription — only with people you trust. Delete removes the server for good, after a confirmation, and cannot be undone.",
                    } },
            } },
            new TopicGroup { Id = "settings", Title = "Settings", Topics = new[]
            {
                new Topic { Id = "set-connection", Title = "Connection: mode, TCP, MTU, DNS answer size & Network test",
                    Body = new[]
                    {
                    "The connection mode itself (VPN blue, Proxy orange) is chosen in the sidebar, not here; see “VPN or Proxy mode” under Home and connection. The settings in this section apply on the next connect.",
                    "TCP mode: normally Unbar talks to resolvers over UDP. TCP mode adds a second, TCP/53 path to each one, which helps on networks that block or slow down UDP, but uses more resources. Even when it is off, Unbar uses TCP for resolvers where UDP never answers. Turn it on if connecting is slow or keeps failing.",
                    "MTU is the largest inner IP packet the VPN interface accepts, and it is VPN mode only. Auto matches your network interface, between 1280 and 1500, and is right for most people; the manual choices are 1280, 1400 and 1500. It is separate from DNS answer size, which controls the outer DNS packets. Under Auto, the value is measured from your network interface for the next connection; Settings shows it only while it is in use on a live VPN connection, and shows nothing while disconnected or in Proxy mode.",
                    "DNS answer size is the maximum size of each DNS answer. Bigger is faster; smaller holds up better on weak or filtered networks. Auto, the default, starts safely at 512, checks the sizes in between, and stays on the largest size that really gets through, up to 1232; a larger size fails only if it loses clearly more than the current one, so more networks reach 1232. Use 512 only on a very lossy network; on a good network, 1232 starts at the top and steps down by itself if large answers are dropped. Under Auto, Settings shows only the size that has really got through and stayed in use, never a size still being tested, and it refreshes while Settings is open and connected. A size saved by the Network test shows as its own chip.",
                    "The Network test lives in this section too. It checks, step by step, what works on the network you are on right now: plain DNS, DNS reaching your server over UDP and TCP, and a real tunnel handshake. It works whether or not you are connected, and it changes nothing by itself. It suggests a TCP mode and the exact answer size the tunnel reached, in 48-byte steps from 512 to 1232, where 1232 means Auto. “Use for this network” saves those settings for that network only and applies them on every connect there; Forget removes them, and other networks keep your global settings. The test report lists resolver addresses only, never your server's address or key, so you can copy it and send it to support. Answers to DNS lookups are cached, so if the tunnel drops for a moment, recently resolved names still answer and apps keep working.",
                    } },
                new Topic { Id = "set-resolvers", Title = "Resolvers and scanning",
                    Body = new[]
                    {
                    "Resolvers are the DNS servers your traffic passes through, for connecting (VPN and Proxy mode alike), scanning and testing. Built-in uses Unbar's own list of Iranian and public resolvers and is right for most people; it remembers which resolvers worked on each network, so reconnecting there is quicker. Custom uses only the resolvers you type in, and Import loads them with the Choose .txt file button from a .txt file of single IP addresses, optionally with :port (ranges such as 0.0.0.0/24 are not supported and count as invalid), cleaned up for you. Network uses only the DNS servers of the Wi-Fi or Ethernet network you are on (IPv4 and IPv6); they are scanned like any other list, only the ones that answer are kept, each network gets its own saved list, and Network never falls back to the built-in list. If the network has no DNS, Network mode says so and does not connect or scan. In Built-in, Custom and Import your network's own DNS is no longer added automatically; to use it, type it into Custom yourself.",
                    "Each list — Built-in, Custom, Import and Network — keeps its own verified pool (Network one per network, up to 16), so switching lists never mixes their saved resolvers. Custom and Import each keep their own saved resolvers after a scan and connect with the best of them first, like Built-in. Scanning a new list (typed in or imported) first deletes the previous list's saved resolvers, then scans exactly like Built-in. View list, under the Custom list or the imported file, shows the list as it will be scanned, one per line; Clear, beside it, empties the list and deletes its saved resolvers. The Custom and Import cards also show how many resolvers your list has and warn if part of it was skipped as invalid.",
                    "Scan looks for resolvers that work on your network and saves the good ones; run it from the Resolvers card on Home or from this section — it is the same scan, and Stop in either place acts on it. It works connected or not, using the selected server's config to verify resolvers, so a server must be selected first. Scan when connecting is slow or after you change network; otherwise there is no need. While it runs, the button becomes Stop, and Stop keeps what it found so far. The scan works in three stages — DNS & RTT screening, the Soar handshake, and ranking and saving verified paths — and the best 96 of the resolvers the Soar handshake verified are kept in the saved pool. Three steps show its progress with a count under each: answering, verified and saved. While a scan runs, the UDP / UDP + TCP chips give way to a “Scanning over …” line.",
                    "Next to Scan, choose UDP (the default, blue) or UDP + TCP (orange): UDP + TCP also keeps resolvers that only answer over TCP/53, and checks those that answer over both on TCP too, but takes longer. Once a scan has finished, the saved resolvers box stays open below the steps in every mode, five rows high listing the best 24, with a line counting the rest of the pool; each list (Built-in, Custom, Import, Network) shows only its own scan, and the result stays after a restart. Each saved resolver shows how it worked and its response time: UDP in blue, TCP in orange, or both, listed once even when it has both paths. Copy all copies the whole saved pool, up to 96. The app remembers healthy resolvers separately for each network and each list, so reconnecting on a known network starts from resolvers that worked there, and active resolvers that die are replaced automatically.",
                    } },
                new Topic { Id = "set-psiphon", Title = "Psiphon",
                    Body = new[]
                    {
                    "The Psiphon switch sits at the end of its row. With Psiphon on, traffic exits from Fastest, the default, or the country you pick. Fastest is neutral. A manually chosen country is accent-coloured in the list. The country list updates automatically. A country with no usable server is hidden until it gets one; if your chosen country disappears from the list, Psiphon returns to Fastest. The Home card then shows Psiphon's exit IP and country. Until Psiphon connects, traffic is held and does not go out without it. Psiphon itself connects only inside the Unbar tunnel, so your operator still sees only DNS. Connecting takes longer and speed can drop. Off, Unbar works exactly as before. Iranian sites still open directly when that option is on. The switch and country also sit on Home; hide them with Show on Home in Settings.",
                    } },
                new Topic { Id = "set-routing", Title = "Routing: Iran geo bypass & bypass list",
                    Body = new[]
                    {
                    "Open Iranian sites directly (Iran geo bypass) is on for a fresh install, and your previous choice is not changed; an install that existed before this default keeps it off until you turn it on. When it is on, .ir domains, listed Iranian sites and Iranian IPs connect directly in both VPN and Proxy modes instead of going through the tunnel, so banking and other domestic sites usually open faster and the tunnel carries less traffic, and an orange warning reminds you of the trade-off. In return, those sites and your network can see the direct connection and your real IP. Outside Iran, some Iranian sites may not open directly; if a direct connection does not answer within 5 seconds, Unbar uses the tunnel instead. Turn it off if you want everything to go through the tunnel or do not want Iranian sites to see your real IP.",
                    "Unbar recognises Iranian sites by .ir domains, a domain list and Iranian IP ranges, and temporarily remembers IPs that Iranian domains resolve to. The geo lists are not bundled with the app, so it stays small; while this option is on and you are connected, they download through the tunnel, refresh automatically when they are a day old (with a pause after a failed try), and can also be refreshed manually with Update geo files. Until the first download, only .ir domains go direct. This section and the geo details page show the lists' version, counts and last update, and a download error is shown as a short, clear message. While you are connected, the update check and the geo downloads go through the tunnel and are not retried outside it if they fail. Changing this switch takes effect at once for new connections; connections that are already open keep their previous route until they close.",
                    "Your own bypass list holds domains, IPs or CIDR ranges you want to open directly, outside the tunnel, one per line (at most 512). These always go direct, and your real IP is visible to them. The list starts empty.",
                    } },
                new Topic { Id = "set-protection", Title = "Protection: kill switch, local network & blocked traffic",
                    Body = new[]
                    {
                    "Kill switch is on by default (VPN mode only). If the connection drops without you disconnecting, Unbar blocks all traffic instead of letting apps go out unprotected, and keeps reconnecting by itself. It starts only after you have connected once, so a failed first connect blocks nothing. Press Disconnect to get normal internet back. There is no always-on VPN on Windows: if you exit Unbar or restart Windows, nothing stays blocked or protected until you open Unbar and connect again.",
                    "Local network direct keeps printers, file shares and other LAN devices reachable outside the tunnel while VPN is connected. It only takes effect while the kill switch is on, and DNS leaks are blocked either way. Iran geo bypass stays in Routing and behaves the same in VPN and Proxy modes.",
                    "Traffic blocked until reconnected: you see this in orange on Home when the kill switch is on and the connection dropped without you disconnecting. Until Unbar reconnects, nothing leaves the computer outside the tunnel, so nothing leaks. Unbar keeps trying by itself (and with Auto switch on, tries another server first). Press Disconnect if you want normal internet back right away.",
                    } },
                new Topic { Id = "set-proxy", Title = "Local proxy",
                    Body = new[]
                    {
                    "The Local SOCKS proxy section is the only place to change ports: the SOCKS5 port (default 1080) and HTTP port sit on one line, each label at the left of its field. A change applies from the next connection, and Home shows the new addresses. In VPN mode this section matters when Share LAN is on: the same ports and credentials serve the other devices.",
                    "The proxy username and password can be edited here too, with a Show button beside Save. They are generated randomly on this machine, stored with DPAPI, never appear in config exports, and cannot be saved empty while authentication is on. “Require password” turns authentication on or off: off greys the credential fields and lets apps use the proxy without a password from the next connection; the stored password is kept, so turning it back on restores it.",
                    } },
                new Topic { Id = "set-share", Title = "Share connection",
                    Body = new[]
                    {
                    "“Allow connections from the local network (LAN)” is off by default. When it is on and you are connected — in Proxy mode or in VPN mode — a laptop, TV or another phone on your Wi-Fi can use this computer's proxy, and Home shows the Local proxy card in both modes: Settings shows the computer's LAN address, the adapter name and the full SOCKS5 and HTTP endpoints, with a Copy button for the address, and if several adapters have addresses they are all listed. Press “Device connection QR” beside the address in Settings, or on the Home Local proxy card, to open the Device connection QR window: scan its Telegram tab in Telegram, its SOCKS5 tab in apps like v2rayNG, or use its Manual tab and enter the address, port, username and password shown. Only devices on your Wi-Fi or wired network can reach it. Allow Unbar through the Windows firewall on private networks if the phone cannot connect.",
                    "Keep the password on: LAN with authentication off is allowed, but then anyone on your local network can use the proxy without a password; the app shows a clear warning in Settings and on Home in that state. Turn authentication on, or LAN off, when you do not need it. LAN and authentication changes apply from the next connection.",
                    } },
                new Topic { Id = "set-bandwidth", Title = "Bandwidth limit",
                    Body = new[]
                    {
                    "The bandwidth limit caps upload and download speed through the tunnel, in KB/s, for example to save data. 0 means no limit. The geo bypass, the bypass list and the limits apply at once, even while connected, and work the same in VPN and Proxy mode.",
                    } },
                new Topic { Id = "set-appearance", Title = "Appearance & language",
                    Body = new[]
                    {
                    "Language follows Windows by default. Choose System, English or فارسی here. The whole interface, including this guide, follows. Theme has four options: System, Light, Dark and High contrast. High contrast is always light, with a white background, black text and outlines, and logo blue for actions. In the main theme, blue and orange are only the logo colours in light and dark. There are no lighter or darker blue or orange variants. Custom lets you pick main and accent colours for light and dark. High contrast sets custom colours aside without deleting them. Switches sit at the end of their rows. Screen readers get names, states, selected and expanded items, headings and status announcements. Keyboard focus is visible, and Escape closes the Psiphon country list and returns focus. Changes apply at once.",
                    } },
                new Topic { Id = "set-backup", Title = "Backup",
                    Body = new[]
                    {
                    "Back up saves everything you set up in Unbar to one file you choose: servers, subscription links, the Custom and Imported resolver lists, your bypass list and your settings, in the same format as Unbar for Android, so it moves between the two. Keep the file private, since it holds your server keys and subscription links. Restore reads such a file and first shows what it holds. Your current settings are replaced by the backup's; servers and subscriptions are added, and ones you already have are skipped. Not in the file: the proxy password (this computer keeps its own), the resolvers a scan found and the hashed network codes they are saved under (scan again after a restore), settings saved for one network, logs and history. While connected, some settings apply after you reconnect.",
                    } },
                new Topic { Id = "set-system", Title = "System & diagnostics: history, logs, paths, privacy",
                    Body = new[]
                    {
                    "Connection history lists your past sessions on this device: which server, when, for how long and how much data, keeping the latest sessions. The top card shows this month's total. Deleting the history asks for confirmation first, with No as the safe default.",
                    "Logs: if something goes wrong, the log helps the developer find out why. Diagnostic logs are off by default and size-bounded, so the log file never grows without limit. View logs shows connections, errors and what you did; every line has a time and a level — INFO, WARN or ERROR — and covers app and core start and stop, connection state changes, VPN service steps, scans, subscription refreshes, server tests, system proxy changes and errors. Passwords, tokens, subscription links, server configs and traffic destinations are never recorded. The Logs page shows the live log and survives restarts; it keeps the latest 1000 lines, and its title shows how many it holds out of 1000. Copy puts it on the clipboard, Export always saves a text file (even if no log file exists yet — its header then says whether logging is on, where the log file should be, and any write error), and Clear asks for confirmation first, with No as the safe default. Copy and Export are scrubbed first: links, passwords and tokens are removed before anything leaves the app. To report a problem: turn on Diagnostic logs, reproduce the problem, export the file and send it to support; it contains no secrets. Turn Diagnostic logs off afterwards to save resources.",
                    "Path diagnostics is for troubleshooting. While connected, it lists every resolver in use and how each is doing: working, weak, resting or not yet checked, with its transport, speed and lost answers. Copy puts it on the clipboard for a bug report.",
                    "Privacy: Unbar has no account and no tracking. You bring your own server, and the app ships with none, so nobody else runs your exit point. While connected, its own update check and the geo downloads go through the tunnel and are not retried outside it, so those sites see your server's IP, not yours; a subscription refresh goes through the tunnel while connected (in Proxy mode only, it falls back to a direct HTTPS fetch if the tunnel fetch fails); while disconnected it fetches directly, and if that fails it retries through the tunnel after you connect. Networks are remembered only by a hashed code made on this computer, never by name or address in the clear, and those codes are not in a backup file. Logs stay on this device, are size-bounded, and are never uploaded. The proxy username and password are generated randomly on this machine, stored with DPAPI, and never appear in config exports or logs; they reach Telegram only through the local link after your confirmation, and the phone QR shows them only inside that confirmation window while LAN is on.",
                    } },
            } },
            new TopicGroup { Id = "windows", Title = "Windows", Topics = new[]
            {
                new Topic { Id = "tray", Title = "Tray icon, closing & exiting",
                    Body = new[]
                    {
                    "Closing the window with the × button does not quit Unbar: the window hides to the system tray next to the clock and the connection stays on. Click the Ub tray icon to bring the window back. Only one copy of Unbar runs at a time; opening it again brings the existing window forward.",
                    "The tray icon is grey while disconnected and coloured only while the connection is ready, so its colour always tells the truth about the connection. Hovering it shows the state, and with “Show speed on the tray icon” on in Settings, the live download and upload speeds as well, updated every second; the icon itself never changes.",
                    "The tray right-click card shows the connection state and can show the window, connect or disconnect, switch the connection mode, open Settings or the Guide, and exit. Under “Connection mode”, VPN and Proxy are direct buttons and the current mode is filled; switching there behaves exactly like the sidebar selector — while connected it stops the current mode and starts the other on the same server, and the entries are disabled while connecting or switching, with VPN also disabled when this copy has no VPN service (per-user or portable). If a tray switch fails, the window opens so you can see the error. Exit is the only full quit: it stops the connection and restores the previous Windows system proxy settings.",
                    "“Run when I sign in to Windows” in Settings opens Unbar when you sign in to Windows. The connection and proxy do not start automatically; you still connect yourself. The switch always shows the real Windows setting, and uninstalling removes it. If you install a new version, exit Unbar from the tray first, because the installer asks the running app to close.",
                    } },
                new Topic { Id = "about", Title = "About, updates & installation",
                    Body = new[]
                    {
                    "The About page shows the app version, the Soar core version, and links to the website, the Telegram channel and the source code. The interface fonts are embedded in the app — Inter for English and Latin digits, Vazirmatn for Persian — so no font needs to be installed on Windows.",
                    "Check for a new version only checks: if a newer version exists, it shows the version and a download link to the release page. Nothing is downloaded or installed automatically.",
                    "The support section on About holds the donation addresses with copy buttons, for anyone who wants to support development; the text and addresses there can be selected and copied by hand too. Copying an address never sends anything by itself. That is separate from the support links at the end of this Guide, which are for questions and problems.",
                    "The portable zip and a per-user install provide Proxy mode; keep the core files next to the app file, because the interface starts the core beside it. VPN mode needs the all-users installation in Program Files, which registers the limited VPN service with administrator approval once. Uninstalling removes everything: the service, the VPN rules, your settings, servers, subscriptions, history and logs, the Unbar data folders and your autostart entry, after restoring the previous Windows system proxy. If VPN cleanup fails during install or uninstall, Setup offers to continue anyway instead of blocking; a newer installer also retries cleanup with its own cleanup tool.",
                    } },
                new Topic { Id = "fix", Title = "Troubleshooting a connection",
                    Body = new[]
                    {
                    "Won't connect? Make sure a server is selected and its zone and public key are correct; the Test button on the server card checks whether it answers through a trial tunnel.",
                    "Slow or dropping? Run a fresh resolver scan, turn on Fastest on the Servers page, run the Network test in Settings → Connection, and if your network throttles UDP, turn on TCP mode — it helps, but uses more resources.",
                    "One app or site won't open while others work? In Proxy mode, check that the app itself uses the proxy, or follows the system proxy, and that DNS goes through the proxy; in Firefox, “Proxy DNS when using SOCKS v5” must be on. In VPN mode, check whether the app needs general UDP or QUIC, which the DNS tunnel does not carry.",
                    "A phone cannot use the LAN proxy? Check that LAN is on, the phone is on the same Wi-Fi, the address is the LAN address shown in Settings (not 127.0.0.1), and Unbar is allowed through the Windows firewall on private networks.",
                    "Settings such as ports, authentication, LAN, TCP mode, MTU and DNS answer size apply from the next connection; disconnect and reconnect once after changing them. If you edited the username or password, press Save before using Device connection QR.",
                    "Still stuck? Open the Logs page, try again, and export the log or copy the path report to send to support. The log has times and error levels and contains no passwords or subscription links.",
                    } },
                new Topic { Id = "keys", Title = "Keyboard shortcuts", Body = null, Keys = new[]
                {
                new[] { "F1", "Open this guide." },
                new[] { "Esc", "Close open dialogs." },
                new[] { "Tab · Shift + Tab", "Move between buttons and fields." },
                new[] { "Enter · Space", "Activate the focused button." },
                } },
            } },
        };

        private static readonly TopicGroup[] GroupsFa = new[]
        {
            new TopicGroup { Id = "start", Title = "شروع", Topics = new[]
            {
                new Topic { Id = "start", Title = "از اینجا شروع کنید",
                    Body = new[]
                    {
                    "آنبار وقتی اینترنت معمولی قطع است و فقط DNS کار می‌کند، شما را به اینترنت وصل می‌کند. ترافیک شما در قالب درخواست‌های معمولی DNS پنهان می‌شود، از سرورهای DNS (که به آن‌ها ریزالور می‌گوییم) می‌گذرد و به سرور آنبار شما می‌رسد، و سرور آن را به اینترنت آزاد می‌فرستد.",
                    "۱. به صفحهٔ «سرورها» بروید و یک سرور اضافه کنید: «افزودن» را بزنید و مشخصات را وارد کنید، یا لینک unbar://‎، کانفیگ JSON یا اشتراکی را که به شما داده‌اند وارد کنید. در ویندوز برای افزودن سرور اسکن QR وجود ندارد. برنامه هیچ سرور آماده‌ای ندارد.",
                    "۲. به «خانه» برگردید، در نوار کناری VPN (آبی، کل رایانه) یا پراکسی (نارنجی، فقط برنامه‌هایی که تنظیم می‌کنید) را انتخاب کنید و «اتصال» را بزنید. اولین اتصال ممکن است تا یک دقیقه طول بکشد، چون آنبار دنبال ریزالورهایی می‌گردد که روی شبکهٔ شما کار می‌کنند.",
                    "۳. وقتی دکمه «قطع اتصال» شد، وصل هستید: در حالت VPN همهٔ برنامه‌ها پوشش داده می‌شوند و در حالت پراکسی، پراکسی محلی را در برنامه‌ها تنظیم کنید (یا بگذارید «اتصال» پراکسی سیستمی ویندوز را تنظیم کند). بقیهٔ تنظیمات را روی پیش‌فرض بگذارید؛ هر وقت لازم شد، موضوع‌های زیر هر قسمت را توضیح می‌دهند.",
                    } },
                new Topic { Id = "detectability", Title = "تونل چه چیزی را پنهان می‌کند — و چه چیزی را نه",
                    Body = new[]
                    {
                    "ترافیکی که داخل تونل می‌رود رمزگذاری شده است، پس کسی که شبکه را زیر نظر دارد نمی‌تواند ببیند چه می‌فرستید یا چه می‌گیرید. اما می‌تواند بفهمد که دارید از یک تونل DNS استفاده می‌کنید: همهٔ درخواست‌های شما به یک دامنهٔ تونل می‌روند و شکل، زمان‌بندی و حجم آن‌ها با DNS معمولی فرق دارد. تا وقتی یک نشست ادامه دارد، می‌توان آن را بین ریزالورهای مختلف هم به هم پیوند داد. این ذات تونل DNS است، نه اشکال برنامه — هر کسی که ترافیک DNS شما را ببیند، مثل اپراتور شبکه‌تان، می‌تواند بفهمد تونلی در کار است، هرچند نمی‌تواند ببیند داخل آن چیست.",
                    } },
                new Topic { Id = "sidebar", Title = "نوار کناری و راهنما",
                    Body = new[]
                    {
                    "نوار کناری همیشه سر جایش می‌ماند: خانه، سرورها، تنظیمات، درباره و راهنما، و انتخابگر حالت اتصال (VPN با آبی لوگو و پراکسی با نارنجی لوگو) زیر لوگوی آنبار است. گزینهٔ برجسته همان صفحه‌ای است که در آن هستید. این راهنما یک صفحه است: جستجوی بالای آن موضوع‌ها را فیلتر و موارد منطبق را باز می‌کند، شروع سریع بالای آن‌هاست و هر موضوع زیر آن جدا باز و بسته می‌شود؛ چند موضوع می‌توانند هم‌زمان باز بمانند. کلید F1 از هر جای برنامه این راهنما را باز می‌کند.",
                    } },
                new Topic { Id = "setup-server", Title = "راه‌اندازی سرور و بات تلگرام",
                    Body = new[]
                    {
                    "آنبار سرور آماده ندارد؛ پیش از افزودن سرور در این برنامه، باید سرور خودتان را راه بیندازید. برای این کار یک VPS لینوکسی با systemd و دسترسی root و یک دامنه لازم است که مدیریت DNS آن دست خودتان باشد. راه‌اندازی با اسکریپت متن‌باز unbar-server انجام می‌شود: Soar را روی پورت ۵۳ نصب می‌کند، برای فایل اشتراک گواهی HTTPS می‌گیرد و در پایان لینک اشتراک و لینک unbar://‎ می‌دهد تا در صفحهٔ «سرورها» وارد کنید.",
                    "پیش از نصب، این رکوردها را در پنل DNS دامنه بسازید (زون r.example.com و ساب‌دامنهٔ sub.example.com فقط مثال‌اند) و پورت‌های 53/udp و 53/tcp و در حالت Caddy پورت‌های 80/tcp و HTTPS (پیش‌فرض 443) را در فایروال و Security Group باز کنید. اگر دامنه روی Cloudflare است، رکوردها باید DNS only (ابر خاکستری) باشند، نه Proxied.",
                    "code:NS r.example.com -> ns.example.com · A ns.example.com -> <SERVER_IP> · A sub.example.com -> <SERVER_IP>",
                    "روش اول — نصب مستقیم روی VPS: این یک دستور اسکریپت را از ریپوی unbar-server می‌گیرد و منوی تعاملی را باز می‌کند؛ اسکریپتِ دانلودشده پیش از اجرا با SHA-256 بررسی می‌شود و اگر نخواند، نصب متوقف می‌شود و نسخهٔ قبلی دست نمی‌خورد. بعد در ویزارد setup به‌ترتیب زون تانل، ساب‌دامنهٔ فایل اشتراک و نام سرور را می‌دهید و از آن به بعد مدیریت سرور با دستور sudo unbar در دسترس است.",
                    "code:curl -fsSL https://raw.githubusercontent.com/viahamed/unbar-server/latest/install.sh | sudo bash",
                    "روش دوم — بات تلگرام Unbar-Server: اگر نمی‌خواهید با SSH و ترمینال کار کنید، بات ‎@UnbarServerBot همان نصب را قدم‌به‌قدم داخل تلگرام انجام می‌دهد؛ IP و رمز سرور را هر بار می‌پرسد و رمز را بلافاصله بعد از کار از حافظه پاک می‌کند. رکوردهای DNS روی Cloudflare را هم می‌تواند خودش بسازد: در مرحلهٔ «رکوردهای DNS» گزینهٔ «خودکار با Cloudflare» را بزنید و یک API Token با دسترسی فقط Zone › DNS › Edit روی همان دامنه بدهید؛ توکن ذخیره نمی‌شود و بهتر است بعد از نصب باطلش کنید. بعد از نصب هم بخش «مدیریت سرور» بات برای دیدن وضعیت و لینک‌ها و مدیریت سرور است.",
                    "هر دو روش دقیقاً به یک سرور می‌رسند و خروجی‌شان یکی است؛ هر کدام برایتان ساده‌تر است همان را انتخاب کنید. آموزش کامل قدم‌به‌قدم در صفحهٔ سرور وب‌سایت آنبار (unbar.cc/server.html) و در ریپوی اسکریپت سرور است.",
                    "link:https://github.com/viahamed/unbar-server",
                    "link:https://t.me/UnbarServerBot",
                    } },
            } },
            new TopicGroup { Id = "home", Title = "خانه و اتصال", Topics = new[]
            {
                new Topic { Id = "status", Title = "وضعیت و IP",
                    Body = new[]
                    {
                    "کارت وضعیت بالای صفحهٔ خانه سروری را که استفاده می‌کنید نشان می‌دهد. برای شروع، «اتصال» در پایین کارت را بزنید؛ در این مدت دکمه «در حالِ اتصال…» و بعد «در حالِ تأیید…» می‌گوید. وقتی دکمه «قطع اتصال» شد، وصل هستید و با زدن آن، اتصال قطع می‌شود. اگر سرور جواب ندهد یا ترافیک مسدود باشد، کارت خاکستری می‌شود و برچسبش همان را می‌گوید، نه اینکه وانمود کند همه‌چیز خوب است؛ اتصال دوبارهٔ کوتاه کارت را رنگی نمی‌کند. اگر هنوز سروری ندارید، خانه به‌جای آن دکمهٔ «افزودن سرور» را نشان می‌دهد؛ آنبار هیچ سرور آماده‌ای ندارد.",
                    "وقتی وصل هستید، زیر نام سرور یک برچسب نام کامل کشور (مثلاً آلمان) و کنارش IP سرور را نشان می‌دهد. ترافیک شما از همین‌جا به اینترنت می‌رود و سایت‌ها این IP را می‌بینند، نه IP شما را. کشور از روی IP سرور پیدا می‌شود، نشانی زون اینجا دیده نمی‌شود و وقتی قطع هستید یا در حال اتصال، IP یا کشور کهنهٔ نشست قبلی نگه داشته نمی‌شود.",
                    "برچسب‌های روی کارت وضعیت سرور و حالت اتصال را نشان می‌دهند. در حالت پراکسی، «محافظت‌شده» یعنی تونل تا سرور احراز شده و جواب می‌دهد و «پراکسی آماده» کنار آن یعنی پراکسی محلی جواب می‌دهد؛ فقط برنامه‌هایی که پراکسی در آن‌ها تنظیم شده از تونل می‌گذرند. در حالت VPN، «محافظت‌شده» فقط بعد از احراز تونل و بررسی Wintun، مسیرها، DNS و kill switch نمایش داده می‌شود و همهٔ برنامه‌ها پوشش داده می‌شوند.",
                    } },
                new Topic { Id = "mode", Title = "حالت VPN یا پراکسی",
                    Body = new[]
                    {
                    "حالت اتصال را در نوار کناری، زیر لوگوی آنبار و زیر عنوان «حالت اتصال» انتخاب کنید. VPN آبی لوگو و پراکسی نارنجی لوگو است. انتخاب ذخیره می‌شود و دو حالت هرگز هم‌زمان فعال نیستند. تعویض حالت هنگام اتصال، حالت فعلی را متوقف و با همان سرور در حالت تازه دوباره وصل می‌شود و حدود ۱۰ ثانیه طول می‌کشد؛ اگر تعویض ناموفق باشد، آنبار قطع می‌ماند و بی‌صدا به اتصال مستقیم برنمی‌گردد.",
                    "حالت VPN ترافیک TCP و DNS رایانه را از تونل رد می‌کند، از جمله برنامه‌هایی که تنظیم SOCKS5 یا HTTP ندارند؛ بیشتر کاربران همین را می‌خواهند. IPv4 و IPv6 هر دو گرفته می‌شوند؛ اگر سرور خروجی IPv6 نداشته باشد، IPv6 داخل تونل بسته می‌ماند و برنامه‌ها به IPv4 برمی‌گردند و مستقیم نشت نمی‌کنند.",
                    "حالت VPN به سرویس محدود VPN آنبار نیاز دارد که برای همهٔ کاربران نصب شده باشد. خود رابط کاربری بدون دسترسی مدیر اجرا می‌شود و در هر اتصال UAC نمی‌خواهد. نسخهٔ فقط برای یک کاربر یا قابل‌حمل، تا وقتی نصب برای همهٔ کاربران سرویس را فراهم نکند، فقط پراکسی است.",
                    "حالت پراکسی فقط به برنامه‌هایی سرویس می‌دهد که خودتان برای استفاده از پراکسی محلی SOCKS5 و HTTP آنبار تنظیم کرده‌اید، یا از پراکسی سیستمی ویندوز پیروی می‌کنند. برچسب‌هایش «محافظت‌شده» برای تونل سرور و «پراکسی آماده» برای پراکسی محلی هستند؛ برنامه‌هایی که پراکسی را نادیده می‌گیرند همچنان مستقیم وصل می‌شوند. در هر دو حالت، آنبار پاسخ‌های تازهٔ DNS را به خاطر می‌سپارد تا برنامه‌ها در یک قطعی کوتاه هم کار کنند.",
                    "UDP عمومی، بازی و QUIC در هیچ‌کدام از دو حالت از تونل DNS عبور نمی‌کنند. DNS رسیدگی می‌شود و UDP دیگر بسته می‌شود تا برنامه‌ها در صورت پشتیبانی به TCP برگردند.",
                    "اگر حالت VPN شروع نشد، یک بار دیگر اتصال را بزنید تا خطا تازه در لاگ ثبت شود، بعد از تنظیمات ← سیستم و عیب‌یابی خروجی بگیرید و همان فایل را برای پشتیبانی بفرستید؛ هیچ رازی در آن نیست. فایل hev-socks5-tunnel.yml در پوشهٔ ProgramData را هرگز نفرستید؛ اعتبارنامهٔ موقت اتصال داخلش است.",
                    } },
                new Topic { Id = "psiphon-home", Title = "سایفون در صفحهٔ اصلی",
                    Body = new[]
                    {
                    "ردیف سایفون پایین کارت اتصال است. عنوان و سوییچ کنار هم‌اند و کشور روبه‌روی آن‌هاست. «سریع‌ترین» کادر خنثی دارد. کشور دستی در فهرست با رنگ تأکید دیده می‌شود. هنگام اتصال سایفون، چرخان کوچکی جای فلش کنار کشور می‌آید. با «نمایش در صفحهٔ اصلی» در تنظیمات می‌توانید این ردیف را پنهان کنید.",
                    } },
                new Topic { Id = "proxy-card", Title = "کارت پراکسی محلی",
                    Body = new[]
                    {
                    "در حالت پراکسی، کارت «پراکسی محلی» در خانه یک قاب دارد که SOCKS5 و HTTP در یک ردیف کنار هم‌اند و برچسب هر کدام کنار نشانی کاملش است، مثلاً 127.0.0.1:1080 برای SOCKS5 و 127.0.0.1:8080 برای HTTP، و آیکن کپی کنار نشانی است. کپی فقط نشانی ساده را می‌دهد، بدون نام کاربری و رمز. برچسب روی کارت هم می‌گوید پراکسی در حال اجراست یا متوقف است. در حالت VPN کارت VPN نمایش داده می‌شود و وقتی «اشتراک اتصال (LAN)» روشن باشد، کارت «پراکسی محلی» هم کنار آن می‌آید تا دستگاه‌های دیگر از پراکسی استفاده کنند و ترافیک همین رایانه از VPN بگذرد؛ با LAN خاموش، این کارت در حالت VPN پنهان می‌ماند.",
                    "پورت‌ها فقط در تنظیمات عوض می‌شوند، در بخش «پراکسی SOCKS محلی»، جایی که پورت SOCKS5 و پورت HTTP در یک خط کنار هم‌اند. خانه همیشه نشانی‌های فعلی را با پورت‌های ذخیره‌شده نشان می‌دهد و تغییر پورت از اتصال بعدی اعمال می‌شود.",
                    "زیر این قاب، نام کاربری و رمز پراکسی پشت سوییچ «نمایش نام کاربری و رمز» در انتهای ردیف هستند. برای هر دو پراکسی یکی‌اند. اینجا یا در تنظیمات عوضشان کنید و «ذخیره» را بزنید.",
                    "احراز هویت را در تنظیمات با سوییچ «رمز عبور لازم باشد» روشن یا خاموش کنید. مگر دلیل خاصی داشته باشید، روشن نگهش دارید، مخصوصاً وقتی LAN روشن است.",
                    "داخل همان کارت، دکمهٔ «تنظیم پراکسی سیستمی» (فقط در حالت پراکسی؛ در حالت VPN پنهان است) و وقتی اشتراک LAN روشن باشد دکمهٔ «QR اتصال دستگاه» هستند. «تنظیم پراکسی سیستمی» پراکسی HTTP و HTTPS ویندوز را روی نشانی HTTP محلی می‌گذارد و نشانی‌های محلی را استثنا می‌کند تا مرورگرها و برنامه‌هایی که از تنظیمات سیستم استفاده می‌کنند از تونل بگذرند؛ وقتی تنظیم است، دکمه «بازگردانی پراکسی سیستمی» می‌شود. با «اتصال» خودکار تنظیم می‌شود و با «قطع اتصال» یا خروج از برنامه، تنظیمات قبلی ویندوز برمی‌گردد. نام کاربری و رمز هرگز داخل تنظیمات ویندوز نوشته نمی‌شوند؛ وقتی احراز هویت روشن است، مرورگر یا برنامه خودش آن‌ها را می‌پرسد.",
                    "«QR اتصال دستگاه» یک پنجره با زبانه‌های تلگرام، SOCKS5 و دستی برای دستگاه دیگری روی همان وای‌فای باز می‌کند. زبانهٔ تلگرام نشانی شبکهٔ محلی این رایانه و پورت SOCKS5 را در QR استاندارد پراکسی تلگرام دارد؛ زبانهٔ SOCKS5 برای برنامه‌های پراکسی دیگر است و زبانهٔ دستی نشانی، پورت و نام کاربری و رمز دقیق را نشان می‌دهد. اگر نام کاربری یا رمز را ویرایش کرده باشید ولی ذخیره نکرده باشید، برنامه اول از شما می‌خواهد ذخیره کنید تا مقدار قدیمی استفاده نشود. QR فقط در همان پنجره دیده می‌شود و هیچ‌وقت ذخیره یا لاگ نمی‌شود.",
                    } },
                new Topic { Id = "connect-apps", Title = "اتصال و تنظیم پراکسی در برنامه‌ها",
                    Body = new[]
                    {
                    "سرور و حالت اتصال را انتخاب کنید و در خانه «اتصال» را بزنید. حالت VPN برای هر برنامه تنظیم جداگانه نمی‌خواهد. در حالت پراکسی، پراکسی را در هر برنامه تنظیم کنید یا از پراکسی سیستمی استفاده کنید.",
                    "ساده‌ترین راه برای بیشتر برنامه‌ها در حالت پراکسی، پراکسی سیستمی است: با «اتصال» پراکسی HTTP و HTTPS ویندوز خودکار تنظیم می‌شود و شبکهٔ محلی استثنا می‌شود؛ با «قطع اتصال»، خروج از برنامه یا کرش، تنظیمات قبلی ویندوز برمی‌گردد تا اینترنت‌تان قطع نماند. بعضی برنامه‌ها پراکسی سیستمی را نادیده می‌گیرند؛ برای آن‌ها نشانی SOCKS5 یعنی 127.0.0.1 و پورت 1080 (یا پورت ذخیره‌شدهٔ خودتان) را در خود برنامه وارد کنید و تا وقتی احراز هویت روشن است نام کاربری و رمز را هم بدهید.",
                    "فایرفاکس: از Settings به General و بخش Network Settings بروید، Settings را بزنید و Manual proxy configuration را انتخاب کنید؛ در SOCKS Host بنویسید 127.0.0.1 و پورت 1080، گزینهٔ SOCKS v5 و «Proxy DNS when using SOCKS v5» را فعال کنید تا DNS هم از تونل بگذرد.",
                    "کروم و اج تنظیم SOCKS جداگانه ندارند؛ از پراکسی سیستمی استفاده می‌کنند، یا می‌توانید آن‌ها را با این پرچم اجرا کنید یا از یک افزونهٔ مدیریت پراکسی استفاده کنید.",
                    "code:--proxy-server=socks5://127.0.0.1:1080",
                    "تلگرام دسکتاپ: نشانی SOCKS5 یعنی 127.0.0.1 و پورت ذخیره‌شده را خودتان در تنظیمات اتصال تلگرام وارد کنید و تا وقتی احراز هویت روشن است نام کاربری و رمز را هم بدهید. برای تلگرام روی دستگاه دیگر، وقتی اشتراک LAN روشن است از زبانهٔ تلگرام در «QR اتصال دستگاه» استفاده کنید.",
                    } },
                new Topic { Id = "stats", Title = "کارت‌های آمار اتصال",
                    Body = new[]
                    {
                    "دانلود و آپلود — سرعت فعلی عبور داده از تونل. تونل DNS خیلی کندتر از اینترنت معمولی است، پس انتظار کیلوبایت بر ثانیه داشته باشید، نه مگابایت: برای پیام‌رسانی و مرور سبک خوب است و برای ویدیو کند است.",
                    "تأخیر — مدت زمان رفت‌وبرگشت تا سرور شما از داخل تونل، که هر ۱۰ ثانیه دوباره اندازه‌گیری می‌شود. هرچه کمتر باشد، بهتر است؛ زیر ۲۰۰ میلی‌ثانیه سریع حس می‌شود و روی شبکهٔ به‌شدت فیلترشده، چند ثانیه عادی است.",
                    "کیفیت اتصال — پنج خط نشان می‌دهند اتصال چقدر خوب کار می‌کند؛ هرچه خط‌های روشن بیشتر باشند، اتصال بهتر است. وقتی پاسخ‌ها از دست می‌روند، پاسخ‌ها دیر می‌رسند، بعضی ریزالورهای در حال استفاده از کار می‌افتند یا سرور دیگر جواب نمی‌دهد، خط‌ها خاموش می‌شوند؛ سروری که ۱۰ ثانیه جواب امضاشده نفرستد به یک خط می‌رسد، ولی تأخیر عادی تونل DNS (حدود ۳۰۰ میلی‌ثانیه) خطی کم نمی‌کند. پیش از اتصال، هنگام اتصال یا احراز هویت، و تا وقتی ریزالوری کار نکند، کارت خط تیره (—) نشان می‌دهد.",
                    "ریزالورهای فعال — تعداد ریزالورهایی که همین حالا ترافیک شما را جابه‌جا می‌کنند. معمولاً هرچه بیشتر باشند، اتصال پایدارتر است. اگر یکی از کار بیفتد، آنبار خودش جایگزینش می‌کند و نیازی به اسکن دوباره نیست.",
                    "مصرف امروز و این ماه — همهٔ بایت‌های DNS که تونل امروز و در این ماه جابه‌جا کرده، به همان شیوهٔ مجموع نشست، روی همین دستگاه نگه داشته می‌شود. شمارندهٔ امروز نیمه‌شب صفر می‌شود و هر دو وقتی قطع هستید هم دیده می‌شوند.",
                    "مجموع نشست — حجم داده‌ای که در این نشست، دانلود و آپلود روی هم، عبور کرده است. اگر آنبار خودش دوباره وصل شود، شمارش ادامه پیدا می‌کند. مثل بستهٔ اینترنت شما، هر بایت DNS روی شبکه را می‌شمارد — کوئری‌ها، جواب‌ها، نظرسنجی‌های خالی، ارسال‌های دوباره و سرآیندها — نه فقط دادهٔ داخل آن‌ها را؛ برای همین از جمع سرعت‌ها بیشتر است.",
                    "زمان اتصال — مدت زمانی که این بار وصل بوده‌اید. بعد از هر اتصال دوباره، از صفر شروع می‌شود.",
                    "استریم‌ها — تعداد اتصال‌هایی که برنامه‌هایتان همین حالا از تونل باز کرده‌اند، از بیشترین تعدادی که تونل می‌تواند نگه دارد (۲۵۶). هر دانلود، گفتگو یا صفحه چند استریم می‌گیرد. اگر به سقف برسد، اتصال‌های تازه به‌جای خطا، منتظر جای خالی می‌مانند.",
                    } },
            } },
            new TopicGroup { Id = "servers", Title = "سرورها", Topics = new[]
            {
                new Topic { Id = "add", Title = "افزودن سرور",
                    Body = new[]
                    {
                    "از سروری استفاده کنید که با unbar-server روی سرور مجازی‌تان نصب کرده‌اید. به «راه‌اندازی سرور و بات تلگرام» در بخش شروع نگاه کنید.",
                    "در صفحهٔ «سرورها» دکمهٔ «افزودن» کنار «سریع‌ترین» و «تعویض خودکار» را بزنید. پنجره‌ای با سه حالت باز می‌شود: «ورودی تنظیمات»، «سرور دستی» و «اشتراک» و هر حالت فیلدهای خودش را دارد. سرور دستی نام اختیاری، زون (دامنهٔ تونل) و کلید عمومی سرور را می‌گیرد؛ کلید باید Base64 دقیقاً ۳۲ بایتی باشد و زون و کلید تکراری رد می‌شود تا یک سرور دوبار نیاید. در نسخهٔ ویندوز برای افزودن سرور اسکن QR وجود ندارد.",
                    "«ورودی تنظیمات» راحت‌تر از تایپ است: لینک unbar://‎ یا کانفیگ JSON را بچسبانید. پیش از ذخیرهٔ هر چیز، «این سرور اضافه شود؟» نام سرور، زون و اثر انگشت کلیدش (۱۶ نویسهٔ اول SHA-256 کلید، همان که در اندروید می‌بینید) را نشان می‌دهد؛ آن‌ها را بررسی کنید و بعد تأیید کنید. سرور اضافه و انتخاب می‌شود تا برای اتصال یا اسکن آماده باشد؛ خودش وصل نمی‌شود. اگر لینک ریزالور داشته باشد، فهرست سفارشی شما همان می‌شود و پنجره این را می‌گوید.",
                    "«اشتراک» لینک اشتراک HTTPS می‌گیرد و فقط لینک‌های HTTPS پذیرفته می‌شوند. لینک تازه اول گرفته می‌شود و چیزی ذخیره نمی‌شود: «این اشتراک اضافه شود؟» میزبان لینک و همهٔ سرورهایش را با زون و اثر انگشت کلید نشان می‌دهد و فقط «افزودن اشتراک» آن را با سرورهایش ذخیره می‌کند و اولین سرور انتخاب می‌شود. می‌توانید چند اشتراک اضافه کنید و هر کدام سرورهای خودش را نگه می‌دارد. افزودن دوبارهٔ همان لینک، اشتراک موجود را تازه می‌کند و نسخهٔ تکراری نمی‌سازد.",
                    "نکته: دامنهٔ تونل (زون) را کوتاه بگیرید؛ هر کوئری DNS نام زون را با خودش می‌برد، پس نام کوتاه‌تر یعنی جای بیشتر برای داده در هر کوئری و کمی سرعت بیشتر.",
                    } },
                new Topic { Id = "servers-manage", Title = "اشتراک‌ها، تست، سریع‌ترین، تعویض خودکار و مدیریت",
                    Body = new[]
                    {
                    "روی کارت هر سرور نام، برچسب کد کشور، زون، تأخیر آخرین تست و وضعیت سلامتش دیده می‌شود و اگر از اشتراک آمده باشد برچسب «اشتراک» دارد. روی کارت بزنید تا همان سرور برای اتصال بعدی انتخاب شود.",
                    "اشتراک‌ها داخل کارت کشویی «اشتراک» بالای کارت‌های سرور هستند؛ آن را باز کنید تا همهٔ لینک‌ها دیده شوند. یک برچسب وضعیت کنار عنوان «اشتراک» نشان می‌دهد روی هم چند سرور دارند (مثلاً «۸ سرور») و هر اشتراک زمان آخرین به‌روزرسانی و «تازه‌سازی»، «ویرایش» و «حذف» خودش را دارد. تازه‌سازی فقط سرورهای همان اشتراک را جایگزین می‌کند؛ سرورهای دستی و اشتراک‌های دیگر دست نمی‌خورند و به‌روزرسانی اشتراکی که از قبل اضافه کرده‌اید تأیید نمی‌خواهد. ویرایش اشتراک، پنجرهٔ افزودن را مستقیم در حالت «اشتراک» باز می‌کند و تغییر لینک به لینک اشتراک دیگر رد می‌شود.",
                    "«به‌روزرسانی خودکار هنگام باز شدن برنامه» هنگام شروع آنبار همهٔ اشتراک‌ها را تازه می‌کند. تازه‌سازی هنگام اتصال هم کار می‌کند: فهرست از راه تونل گرفته می‌شود؛ در حالت VPN جایگزین مستقیم وجود ندارد و در حالت پراکسی فقط اگر گرفتن از تونل نشد، مستقیم از راه HTTPS تلاش می‌شود. وقتی قطع هستید، مستقیم از راه HTTPS گرفته می‌شود و اگر نشد، بعد از اتصال از راه تونل دوباره تلاش می‌شود. فقط لینک‌های HTTPS پذیرفته می‌شوند.",
                    "اگر سروری که به آن وصل هستید بعد از تازه‌سازی هنوز در فهرست باشد، اتصال دست نمی‌خورد. اگر از اشتراک حذف شده باشد، آنبار اول قطع می‌شود و بعد فهرست را جایگزین می‌کند تا تونل بی‌صدا نشکند. حذف اشتراک سرور متصل هم اول اتصال را قطع می‌کند.",
                    "«تست» روی هر کارت همان سرور را از راه یک تونل آزمایشی می‌سنجد و «تست همه» بالای صفحه همهٔ سرورها را می‌سنجد؛ تست دستی فقط تأخیر و سلامت را ثبت می‌کند و هیچ‌وقت انتخاب شما را تغییر نمی‌دهد. «سریع‌ترین» و «تعویض خودکار» کنار هم بالای فهرست، بالای «اشتراک»، هستند و «افزودن» کنارشان است و مستقل از هم کار می‌کنند؛ هر دو تا وقتی خودتان روشنشان نکنید خاموش‌اند.",
                    "اگر «سریع‌ترین» روشن باشد، در هر اتصال دستی اول سرورها سنجیده می‌شوند و سریع‌ترین سرور قابل‌دسترس به کار می‌رود؛ اتصال کمی طولانی‌تر می‌شود. روشن‌کردنش وقتی قطع هستید همان لحظه هم یک بار سریع‌ترین را انتخاب می‌کند. اگر خاموش باشد، آنبار همان سروری را به کار می‌برد که خودتان انتخاب کرده‌اید و خاموش‌کردنش وسط سنجش، انتخاب را لغو می‌کند و سرور انتخابی‌تان دست‌نخورده می‌ماند.",
                    "«تعویض خودکار» وقتی دو سرور یا بیشتر دارید به کار می‌آید، در هر دو حالت VPN و پراکسی. اگر سرور شما حدود ۴۵ ثانیه جواب ندهد ولی اینترنت هنوز باشد، آنبار اول دوباره به همان وصل می‌شود، بعد جلسه را به سرور سالم دیگری می‌برد (سرور انتخابی شما همیشه اول امتحان می‌شود و بازنویسی نمی‌شود؛ بعد سرورهای سالم به ترتیب تأخیر) و سرور ازکارافتاده را مدتی کنار می‌گذارد تا دوباره امتحانش کند. اتصالی که ناموفق باشد به سرور بعدی می‌رود و خاموش‌کردن تعویض خودکار، جابه‌جایی در انتظار را لغو می‌کند. فقط سرور جلسه را که در خانه دیده می‌شود تغییر می‌دهد، نه سروری را که اینجا انتخاب کرده‌اید.",
                    "«ویرایش» نام، زون و کلید عمومی سرور را با همان بررسی‌های افزودن تغییر می‌دهد. «خروجی» کانفیگ را به‌صورت لینک unbar://‎ می‌دهد تا کپی کنید و جای دیگری وارد کنید تا دوستتان در یک قدم اضافه‌اش کند؛ رمز پراکسی محلی هرگز در خروجی نمی‌آید و خروجی QR هم وجود ندارد. لینک خروجی — و به‌خصوص لینک اشتراک که کل اشتراک را تحویل می‌دهد — را فقط با کسانی به اشتراک بگذارید که به آن‌ها اعتماد دارید. «حذف» بعد از تأیید، سرور را برای همیشه پاک می‌کند و قابل برگشت نیست.",
                    } },
            } },
            new TopicGroup { Id = "settings", Title = "تنظیمات", Topics = new[]
            {
                new Topic { Id = "set-connection", Title = "اتصال: حالت، TCP، MTU، سایز جواب DNS و تست شبکه",
                    Body = new[]
                    {
                    "خود حالت اتصال (VPN آبی، پراکسی نارنجی) در نوار کناری انتخاب می‌شود، نه اینجا؛ به «حالت VPN یا پراکسی» در بخش خانه و اتصال نگاه کنید. تنظیمات این بخش از اتصال بعدی اعمال می‌شوند.",
                    "حالت TCP: آنبار معمولاً از راه UDP با ریزالورها صحبت می‌کند. حالت TCP برای هر ریزالور یک مسیر دوم TCP/53 هم باز می‌کند؛ روی شبکه‌هایی که UDP را مسدود یا کند می‌کنند کمک می‌کند، ولی منابع بیشتری مصرف می‌کند. حتی وقتی خاموش است، آنبار برای ریزالورهایی که UDP هیچ‌وقت جواب نمی‌دهد از TCP استفاده می‌کند. اگر اتصال کند است یا مدام ناموفق می‌شود، روشنش کنید.",
                    "MTU بزرگ‌ترین بستهٔ IP داخلی است که رابط VPN می‌پذیرد و فقط در حالت VPN کار می‌کند. گزینهٔ «خودکار» آن را با کارت شبکهٔ شما هماهنگ می‌کند، بین ۱۲۸۰ و ۱۵۰۰، و برای بیشتر کاربران درست است؛ گزینه‌های دستی ۱۲۸۰، ۱۴۰۰ و ۱۵۰۰ هستند. این از سایز جواب DNS جداست که بسته‌های بیرونی DNS را کنترل می‌کند. در حالت «خودکار»، مقدار برای اتصال بعدی از کارت شبکهٔ شما اندازه‌گیری می‌شود؛ تنظیمات آن را فقط وقتی در اتصال زندهٔ VPN در حال استفاده است نشان می‌دهد و وقتی قطع هستید یا در حالت پراکسی هستید چیزی نشان نمی‌دهد.",
                    "سایز جواب DNS حداکثر حجم هر پاسخ DNS است. اندازهٔ بزرگ‌تر سریع‌تر است و اندازهٔ کوچک‌تر روی شبکهٔ ضعیف یا فیلترشده بهتر دوام می‌آورد. «خودکار» (پیش‌فرض) از اندازهٔ امن ۵۱۲ شروع می‌کند، اندازه‌های میانی را بررسی می‌کند و روی بزرگ‌ترین اندازه‌ای می‌ماند که واقعاً عبور می‌کند، تا ۱۲۳۲؛ اندازهٔ بزرگ‌تر فقط وقتی رد می‌شود که به‌روشنی بیشتر از اندازهٔ فعلی لاس داشته باشد، پس شبکه‌های بیشتری به ۱۲۳۲ می‌رسند. ۵۱۲ را فقط روی شبکهٔ خیلی پرخطا به کار ببرید و روی شبکهٔ خوب، ۱۲۳۲ از بزرگ‌ترین اندازه شروع می‌کند و اگر جواب‌های بزرگ گم شوند خودش پایین می‌آید. در حالت «خودکار»، تنظیمات فقط اندازه‌ای را نشان می‌دهد که واقعاً عبور کرده و در استفاده مانده است، هرگز اندازه‌ای را که هنوز در حال آزمایش است، و وقتی تنظیمات باز و وصل هستید تازه می‌شود. اندازه‌ای که تست شبکه ذخیره کرده چیپ جداگانهٔ خودش را دارد.",
                    "«تست شبکه» هم در همین بخش است. قدم‌به‌قدم بررسی می‌کند چه چیزهایی روی شبکه‌ای که الان به آن وصل هستید کار می‌کند: DNS معمولی، رسیدن DNS به سرور شما روی UDP و TCP، و یک دست‌دادن واقعی تونل. چه وصل باشید چه نه کار می‌کند و خودش چیزی را تغییر نمی‌دهد. حالت TCP و دقیقاً همان اندازهٔ جوابی را پیشنهاد می‌دهد که تونل به آن رسید، با پله‌های ۴۸ بایتی از ۵۱۲ تا ۱۲۳۲ که ۱۲۳۲ یعنی «خودکار». دکمهٔ «برای این شبکه استفاده کن» آن تنظیمات را فقط برای همان شبکه ذخیره می‌کند و در هر اتصال روی آن شبکه به کار می‌برد؛ با «فراموش کن» حذف می‌شود و شبکه‌های دیگر تنظیمات عمومی خودشان را نگه می‌دارند. گزارش تست فقط نشانی ریزالورها را دارد، نه نشانی یا کلید سرور شما؛ می‌توانید آن را کپی کنید و برای پشتیبانی بفرستید. پاسخ‌های جستجوی DNS در حافظه نگه داشته می‌شوند؛ اگر تونل لحظه‌ای قطع شود، نام‌هایی که تازه پیدا شده‌اند همچنان جواب می‌گیرند تا برنامه‌ها از کار نیفتند.",
                    } },
                new Topic { Id = "set-resolvers", Title = "ریزالورها و اسکن",
                    Body = new[]
                    {
                    "ریزالورها سرورهای DNS‌ای هستند که ترافیک شما از آن‌ها عبور می‌کند، برای اتصال (در هر دو حالت VPN و پراکسی)، اسکن و تست. حالت «داخلی» از فهرست داخلی ریزالورهای ایرانی و پابلیک آنبار استفاده می‌کند و برای بیشتر کاربران درست است و به خاطر می‌سپارد روی هر شبکه کدام ریزالورها کار کرده‌اند تا اتصال دوباره همان‌جا سریع‌تر شود. در حالت «سفارشی» فقط ریزالورهایی که خودتان وارد می‌کنید به کار می‌روند و حالت «وارد کردن» آن‌ها را با دکمهٔ «انتخاب فایل ‎.txt» از یک فایل ‎.txt‎ با آی‌پی تکی و پورت اختیاری بارگذاری و برایتان تمیز می‌کند (رنج‌هایی مثل ‎0.0.0.0/24‎ پشتیبانی نمی‌شوند و نامعتبر شمرده می‌شوند). حالت «شبکه» فقط از DNSهای همان شبکهٔ وای‌فای یا اترنتی که به آن وصل هستید استفاده می‌کند (IPv4 و IPv6)؛ مثل هر فهرست دیگری اسکن می‌شوند، فقط آن‌هایی که جواب می‌دهند می‌مانند، هر شبکه فهرست ذخیره‌شدهٔ خودش را دارد و حالت «شبکه» هیچ‌وقت به فهرست داخلی برنمی‌گردد. اگر شبکه DNS نداشته باشد، حالت «شبکه» همین را می‌گوید و وصل یا اسکن نمی‌کند. در حالت‌های داخلی، سفارشی و وارد کردن، DNS خود شبکه‌تان دیگر خودکار اضافه نمی‌شود؛ برای استفاده از آن، خودتان در «سفارشی» واردش کنید.",
                    "هر فهرست — داخلی، سفارشی، واردشده و شبکه — مجموعهٔ تأییدشدهٔ خودش را نگه می‌دارد (شبکه برای هر شبکه جدا، تا ۱۶ شبکه)، پس عوض‌کردن فهرست، ریزالورهای ذخیره‌شدهٔ آن‌ها را با هم قاطی نمی‌کند. «سفارشی» و «وارد کردن» هر کدام بعد از اسکن ریزالورهای ذخیره‌شدهٔ خودشان را نگه می‌دارند و مثل «داخلی» اول با بهترین‌هایشان وصل می‌شوند. اسکن یک فهرست تازه (تایپ‌شده یا واردشده) اول ریزالورهای ذخیره‌شدهٔ فهرست قبلی را پاک می‌کند و بعد دقیقاً مثل «داخلی» اسکن می‌کند. «نمایش لیست» زیر فهرست سفارشی یا فایل واردشده، فهرست را همان‌طور که اسکن می‌شود نشان می‌دهد، هر کدام در یک خط؛ «پاک کردن» کنارش فهرست را خالی می‌کند و ریزالورهای ذخیره‌شده‌اش را هم پاک می‌کند. کارت‌های «سفارشی» و «وارد کردن» همچنین نشان می‌دهند فهرست شما چند ریزالور دارد و اگر بخشی از آن به‌عنوان نامعتبر کنار گذاشته شده باشد هشدار می‌دهند.",
                    "اسکن، ریزالورهایی را که روی شبکهٔ شما کار می‌کنند پیدا می‌کند و بهترین‌ها را ذخیره می‌کند؛ آن را از کارت «ریزالورها» در خانه یا از همین بخش اجرا کنید، هر دو یک اسکن‌اند و «توقف» در هر کدام روی همان اثر دارد. چه وصل باشید چه قطع کار می‌کند و برای تأیید ریزالورها از کانفیگ سرور انتخاب‌شده استفاده می‌کند، پس اول باید یک سرور انتخاب شده باشد. وقتی اتصال کند است یا شبکه را عوض کرده‌اید اسکن کنید؛ وگرنه لازم نیست. حین اسکن، دکمه به «توقف» تبدیل می‌شود و توقف هر چه تا آن لحظه پیدا شده نگه می‌دارد. اسکن در سه مرحله کار می‌کند — غربال DNS و RTT، هندشیک Soar و رتبه‌بندی و ذخیرهٔ مسیرهای تأییدشده — و ۹۶ ریزالور برتر از میان آن‌هایی که هندشیک Soar تأییدشان کرده در مجموعهٔ ذخیره‌شده نگه داشته می‌شوند. سه مرحله پیشرفت را با یک شمارنده زیر هر کدام نشان می‌دهند: پاسخ‌دهنده، تأییدشده و ذخیره‌شده. حین اسکن، به جای چیپ‌های UDP و UDP + TCP یک خط «در حال اسکن روی …» دیده می‌شود.",
                    "کنار «اسکن» انتخاب کنید: UDP (پیش‌فرض، آبی) یا UDP + TCP (نارنجی). گزینهٔ UDP + TCP ریزالورهایی را هم نگه می‌دارد که فقط از راه TCP/53 جواب می‌دهند و آن‌هایی را که روی هر دو جواب می‌دهند روی TCP هم بررسی می‌کند، ولی طولانی‌تر می‌شود. بعد از تمام شدن اسکن، کادر ریزالورهای سالم ذخیره‌شده در همهٔ حالت‌ها زیر مرحله‌ها باز می‌ماند؛ کادر پنج ردیف است و ۲۴ تای برتر را فهرست می‌کند و یک خط بقیهٔ مجموعه را می‌شمارد و هر فهرست (داخلی، سفارشی، وارد کردن، شبکه) فقط نتیجهٔ اسکن خودش را نشان می‌دهد و نتیجه بعد از بستن و باز کردن برنامه هم می‌ماند. کنار هر ریزالور ذخیره‌شده دیده می‌شود چطور کار کرده و زمان پاسخش چقدر است: UDP آبی، TCP نارنجی، یا هر دو، و هر ریزالور فقط یک بار فهرست می‌شود، حتی اگر هر دو مسیر را داشته باشد. «کپی همه» کل مجموعهٔ ذخیره‌شده را کپی می‌کند، تا ۹۶ تا. برنامه ریزالورهای سالم را برای هر شبکه و هر فهرست جدا به خاطر می‌سپارد، پس اتصال دوباره روی شبکهٔ آشنا از ریزالورهایی شروع می‌شود که همان‌جا کار کرده‌اند و ریزالورهای فعالی که از کار بیفتند خودکار جایگزین می‌شوند.",
                    } },
                new Topic { Id = "set-psiphon", Title = "سایفون",
                    Body = new[]
                    {
                    "سوییچ سایفون در انتهای ردیف است. با سایفون روشن، ترافیک از «سریع‌ترین» که پیش‌فرض است، یا کشوری که انتخاب می‌کنید بیرون می‌رود. «سریع‌ترین» خنثی است. کشور دستی در فهرست با رنگ تأکید دیده می‌شود. لیست کشورها خودکار به‌روز می‌شود. کشوری که سرور قابل استفاده ندارد پنهان می‌ماند تا وقتی سرور بگیرد؛ اگر کشور انتخابی‌تان از لیست حذف شود، سایفون به «سریع‌ترین» برمی‌گردد. کارت صفحهٔ اصلی آن وقت آی‌پی و کشور خروجی سایفون را نشان می‌دهد. تا سایفون وصل نشود، ترافیک نگه داشته می‌شود و بدون آن بیرون نمی‌رود. خود سایفون فقط از داخل تونل آنبار وصل می‌شود، پس اپراتور همچنان فقط DNS می‌بیند. اتصال دیرتر برقرار می‌شود و سرعت می‌تواند کمتر شود. وقتی خاموش است، آنبار دقیقاً مثل قبل کار می‌کند. سایت‌های ایرانی با آن گزینهٔ روشن همچنان مستقیم باز می‌شوند. سوییچ و کشور در صفحهٔ اصلی هم هستند؛ با «نمایش در صفحهٔ اصلی» در تنظیمات پنهانشان کنید.",
                    } },
                new Topic { Id = "set-routing", Title = "مسیریابی: عبور مستقیم ایران و فهرست عبور",
                    Body = new[]
                    {
                    "باز شدن مستقیم سایت‌های ایرانی (عبور مستقیم ایران) در نصب تازه روشن است و انتخاب قبلی شما تغییر نمی‌کند؛ نصبی که پیش از این پیش‌فرض وجود داشت تا وقتی خودتان روشنش نکنید خاموش می‌ماند. وقتی روشن باشد، دامنه‌های ‎.ir‎، سایت‌های ایرانیِ فهرست‌شده و IPهای ایران در هر دو حالت VPN و پراکسی مستقیم وصل می‌شوند و از تونل نمی‌گذرند، پس بانک و سایت‌های داخلی دیگر معمولاً سریع‌تر باز می‌شوند و تونل ترافیک کمتری حمل می‌کند و یک هشدار نارنجی این بده‌بستان را یادآوری می‌کند. در عوض، آن سایت‌ها و شبکهٔ شما اتصال مستقیم و IP واقعی‌تان را می‌بینند. بیرون از ایران، بعضی سایت‌های ایرانی ممکن است مستقیم باز نشوند؛ اگر اتصال مستقیم در ۵ ثانیه جواب ندهد، آنبار به‌جای آن از تونل استفاده می‌کند. اگر می‌خواهید همه‌چیز از تونل بگذرد یا نمی‌خواهید سایت‌های ایرانی IP واقعی‌تان را ببینند، خاموشش کنید.",
                    "آنبار سایت‌های ایرانی را با دامنه‌های ‎.ir‎، یک فهرست دامنه و بازه‌های IP ایران می‌شناسد و IPهایی را که دامنه‌های ایرانی به آن‌ها می‌رسند موقتاً به خاطر می‌سپارد. فهرست‌های جغرافیایی همراه برنامه نیستند تا برنامه کوچک بماند؛ وقتی این گزینه روشن است و وصل هستید، از راه تونل دانلود می‌شوند، وقتی یک روز از عمرشان بگذرد خودشان تازه می‌شوند (بعد از تلاش ناموفق با کمی مکث) و با «به‌روزرسانی فایل‌های جغرافیایی» هم می‌شود دستی تازه‌شان کرد. تا پیش از اولین دانلود، فقط دامنه‌های ‎.ir‎ مستقیم می‌روند. این بخش و صفحهٔ جزئیات عبور جغرافیایی نسخهٔ فهرست‌ها، شمارش‌ها و تاریخ آخرین به‌روزرسانی را نشان می‌دهند و خطای دانلود با پیامی کوتاه و روشن نمایش داده می‌شود. وقتی وصل هستید، بررسی به‌روزرسانی و دانلود فهرست‌ها از داخل تونل انجام می‌شوند و اگر ناموفق شوند، بیرون از تونل دوباره امتحان نمی‌شوند. عوض‌کردن این سوییچ برای اتصال‌های تازه همان لحظه اعمال می‌شود؛ اتصال‌هایی که از قبل بازند، مسیر قبلی‌شان را تا بسته‌شدن نگه می‌دارند.",
                    "فهرست عبور شخصی شما دامنه‌ها، IPها یا رنج‌های CIDR را نگه می‌دارد که می‌خواهید مستقیم و بیرون از تونل باز شوند، هر کدام در یک خط (حداکثر ۵۱۲). این‌ها همیشه مستقیم وصل می‌شوند و IP واقعی شما برایشان دیده می‌شود. فهرست خالی شروع می‌شود.",
                    } },
                new Topic { Id = "set-protection", Title = "محافظت: kill switch، شبکهٔ محلی و ترافیک مسدود",
                    Body = new[]
                    {
                    "«Kill switch» به‌طور پیش‌فرض روشن است و فقط در حالت VPN کار می‌کند. اگر اتصال بدون اینکه شما قطعش کنید بیفتد، آنبار به‌جای اینکه بگذارد برنامه‌ها بدون محافظت بیرون بروند، همهٔ ترافیک را می‌بندد و خودش به تلاش برای اتصال دوباره ادامه می‌دهد. فقط بعد از اینکه یک بار وصل شده باشید شروع می‌شود، پس اتصال اول ناموفق چیزی را نمی‌بندد. برای برگشت اینترنت معمولی «قطع اتصال» را بزنید. در ویندوز VPN همیشه‌روشن وجود ندارد: اگر از آنبار خارج شوید یا ویندوز را راه‌اندازی مجدد کنید، تا وقتی آنبار را باز نکنید و دوباره وصل نشوید، چیزی نه بسته می‌ماند نه محافظت می‌شود.",
                    "«شبکهٔ محلی مستقیم» چاپگر، اشتراک فایل و دستگاه‌های دیگر شبکهٔ محلی را هنگام اتصال VPN بیرون از تونل در دسترس نگه می‌دارد. فقط وقتی kill switch روشن است اثر دارد و نشت DNS در هر دو حالت بسته است. عبور مستقیم ایران در بخش مسیریابی می‌ماند و در حالت VPN و پراکسی یکسان کار می‌کند.",
                    "ترافیک مسدود است تا اتصال برقرار شود: این پیام نارنجی را در خانه وقتی می‌بینید که kill switch روشن است و اتصال، بدون اینکه شما قطعش کنید، افتاده است. تا وقتی آنبار دوباره وصل شود، هیچ چیزی بیرون از تونل از رایانه خارج نمی‌شود، پس چیزی نشت نمی‌کند. آنبار خودش به تلاش ادامه می‌دهد (و اگر «تعویض خودکار» روشن باشد، اول سرور دیگری را امتحان می‌کند). اگر همین حالا اینترنت معمولی می‌خواهید، «قطع اتصال» را بزنید.",
                    } },
                new Topic { Id = "set-proxy", Title = "پراکسی محلی",
                    Body = new[]
                    {
                    "بخش «پراکسی SOCKS محلی» تنها جای تغییر پورت‌هاست: پورت SOCKS5 (پیش‌فرض ۱۰۸۰) و پورت HTTP در یک خط کنار هم‌اند و برچسب هر کدام سمت چپ فیلدش است. تغییر از اتصال بعدی اعمال می‌شود و خانه نشانی‌های تازه را نشان می‌دهد. در حالت VPN وقتی اشتراک LAN روشن باشد این بخش مهم است: همان پورت‌ها و نام کاربری و رمز به دستگاه‌های دیگر سرویس می‌دهند.",
                    "نام کاربری و رمز پراکسی اینجا هم قابل ویرایش است و دکمهٔ «نمایش» کنار «ذخیره» هست. روی همین دستگاه به‌صورت تصادفی ساخته می‌شوند، با DPAPI نگه داشته می‌شوند، هرگز در خروجی تنظیمات نمی‌آیند و تا وقتی احراز هویت روشن است خالی ذخیره نمی‌شوند. «رمز عبور لازم باشد» احراز هویت را روشن و خاموش می‌کند: خاموش‌کردنش فیلدهای نام کاربری و رمز را خاکستری می‌کند و برنامه‌ها از اتصال بعدی بدون رمز از پراکسی استفاده می‌کنند؛ رمز ذخیره‌شده می‌ماند تا با روشن‌کردن دوباره برگردد.",
                    } },
                new Topic { Id = "set-share", Title = "اشتراک اتصال",
                    Body = new[]
                    {
                    "«اجازهٔ اتصال از شبکهٔ محلی (LAN)» پیش‌فرض خاموش است. وقتی روشن باشد و وصل باشید — در حالت پراکسی یا در حالت VPN — لپ‌تاپ، تلویزیون یا گوشی دیگری روی وای‌فای شما می‌تواند از پراکسی این رایانه استفاده کند و خانه در هر دو حالت کارت «پراکسی محلی» را نشان می‌دهد: تنظیمات نشانی شبکهٔ محلی رایانه، نام کارت شبکه و نشانی کامل SOCKS5 و HTTP را نشان می‌دهد و دکمهٔ کپی برای نشانی دارد و اگر چند کارت شبکه نشانی داشته باشند، همه فهرست می‌شوند. دکمهٔ «QR اتصال دستگاه» کنار نشانی در تنظیمات، یا روی کارت «پراکسی محلی» در خانه، را بزنید تا پنجرهٔ QR اتصال دستگاه باز شود: زبانهٔ تلگرام را در تلگرام و زبانهٔ SOCKS5 را در برنامه‌هایی مثل v2rayNG اسکن کنید، یا از زبانهٔ دستی نشانی، پورت، نام کاربری و رمز را وارد کنید. فقط دستگاه‌های روی وای‌فای یا شبکهٔ کابلی شما به آن می‌رسند. اگر گوشی وصل نشد، آنبار را در فایروال ویندوز برای شبکه‌های خصوصی مجاز کنید.",
                    "رمز را روشن نگه دارید: LAN با احراز هویت خاموش مجاز است، ولی آن‌وقت هر کسی در شبکهٔ محلی شما بدون رمز می‌تواند از پراکسی استفاده کند؛ برنامه در این حالت در تنظیمات و خانه هشدار روشنی نشان می‌دهد. وقتی لازمش ندارید، احراز هویت را روشن یا LAN را خاموش کنید. تغییر LAN و احراز هویت از اتصال بعدی اعمال می‌شود.",
                    } },
                new Topic { Id = "set-bandwidth", Title = "محدودیت پهنای باند",
                    Body = new[]
                    {
                    "محدودیت پهنای باند سرعت آپلود و دانلود از تونل را بر حسب کیلوبایت در ثانیه محدود می‌کند؛ مثلاً برای صرفه‌جویی در حجم. عدد ۰ یعنی بدون محدودیت. عبور مستقیم، فهرست عبور و محدودیت‌ها همان لحظه اعمال می‌شوند، حتی وقتی وصل هستید، و در حالت VPN و پراکسی یکسان کار می‌کنند.",
                    } },
                new Topic { Id = "set-appearance", Title = "ظاهر و زبان",
                    Body = new[]
                    {
                    "زبان پیش‌فرض از ویندوز پیروی می‌کند. اینجا «سیستم»، English یا «فارسی» را انتخاب کنید. کل رابط، از جمله همین راهنما، با آن عوض می‌شود. پوسته چهار حالت دارد: سیستم، روشن، تیره و کنتراست بالا. «کنتراست بالا» همیشه روشن است و پس‌زمینهٔ سفید، متن و دورخط مشکی و آبی لوگو برای کنش‌ها دارد. در تم اصلی، آبی و نارنجی در روشن و تیره فقط رنگ‌های لوگو هستند. آبی یا نارنجی کم‌رنگ و پررنگ وجود ندارد. «سفارشی» رنگ اصلی و تأکید را برای روشن و تیره انتخاب می‌کند. کنتراست بالا رنگ سفارشی را کنار می‌گذارد و حذفش نمی‌کند. سوییچ‌ها در انتهای ردیف هستند. صفحه‌خوان نام، وضعیت، انتخاب‌شده، بازشده، سرتیتر و اعلام وضعیت را می‌خواند. فوکوس صفحه‌کلید دیده می‌شود و Escape فهرست کشور سایفون را می‌بندد و فوکوس را برمی‌گرداند. تغییرات بلافاصله اعمال می‌شوند.",
                    } },
                new Topic { Id = "set-backup", Title = "پشتیبان‌گیری",
                    Body = new[]
                    {
                    "«پشتیبان‌گیری» همهٔ چیزهایی را که در آنبار تنظیم کرده‌اید در یک فایل دلخواه ذخیره می‌کند: سرورها، لینک‌های اشتراک، فهرست‌های ریزالور سفارشی و واردشده، فهرست عبور و تنظیمات، با همان قالب آنبار اندروید، پس بین این دو جابه‌جا می‌شود. فایل را خصوصی نگه دارید، چون کلید سرورها و لینک‌های اشتراک در آن است. «بازگردانی» چنین فایلی را می‌خواند و اول نشان می‌دهد چه چیزهایی در آن است. تنظیمات فعلی با تنظیمات پشتیبان جایگزین می‌شوند؛ سرورها و اشتراک‌ها اضافه می‌شوند و آن‌هایی که از قبل دارید نادیده گرفته می‌شوند. در فایل نیست: رمز پراکسی (این رایانه رمز خودش را نگه می‌دارد)، ریزالورهایی که اسکن پیدا کرده و کدهای هش‌شدهٔ شبکه که زیر آن‌ها ذخیره شده‌اند (بعد از بازگردانی دوباره اسکن کنید)، تنظیماتی که برای یک شبکهٔ خاص ذخیره شده‌اند، لاگ‌ها و سابقه. اگر وصل هستید، بعضی تنظیمات بعد از اتصال دوباره اعمال می‌شوند.",
                    } },
                new Topic { Id = "set-system", Title = "سیستم و عیب‌یابی: سابقه، لاگ، مسیرها و حریم خصوصی",
                    Body = new[]
                    {
                    "سابقهٔ اتصال نشست‌های قبلی شما روی همین دستگاه را فهرست می‌کند: کدام سرور، چه زمانی، چه مدت و با چه حجمی، و تازه‌ترین نشست‌ها را نگه می‌دارد. کارت بالا مجموع این ماه را نشان می‌دهد. حذف سابقه اول تأیید می‌گیرد و پیش‌فرض امن «خیر» است.",
                    "لاگ‌ها: اگر مشکلی پیش بیاید، لاگ به توسعه‌دهنده کمک می‌کند علتش را پیدا کند. لاگ‌های عیب‌یابی پیش‌فرض خاموش‌اند و اندازه‌شان محدود می‌ماند تا فایل لاگ بی‌نهایت بزرگ نشود. «مشاهدهٔ لاگ‌ها» اتصال‌ها، خطاها و کارهایی را که انجام داده‌اید نشان می‌دهد؛ هر خط زمان و سطح دارد — INFO و WARN و ERROR — و شروع و توقف برنامه و هسته، تغییر وضعیت‌های اتصال، مراحل سرویس VPN، اسکن‌ها، تازه‌سازی اشتراک، تست سرورها، تغییر پراکسی سیستمی و خطاها را پوشش می‌دهد. رمز، توکن، لینک اشتراک، کانفیگ سرور و مقصدهای ترافیک هرگز ثبت نمی‌شوند. صفحهٔ لاگ، لاگ زنده را نشان می‌دهد و بعد از راه‌اندازی دوباره هم می‌ماند؛ ۱۰۰۰ خط آخر را نگه می‌دارد و عنوانش نشان می‌دهد چند خط از ۱۰۰۰ را دارد. «کپی» آن را در کلیپ‌بورد می‌گذارد، «خروجی گرفتن» همیشه فایل متنی می‌سازد (حتی اگر هنوز فایل لاگی نباشد؛ سربرگش آن‌وقت می‌گوید لاگ‌گیری روشن است یا نه، فایل لاگ کجا باید باشد و خطای نوشتن چه بوده است) و «پاک کردن» اول تأیید می‌گیرد و پیش‌فرض امن «خیر» است. «کپی» و «خروجی گرفتن» اول پاک‌سازی می‌شوند: لینک‌ها، رمزها و توکن‌ها پیش از خروج از برنامه حذف می‌شوند. برای گزارش مشکل: لاگ‌های عیب‌یابی را روشن کنید، مشکل را دوباره پیش بیاورید، از فایل خروجی بگیرید و برای پشتیبانی بفرستید؛ هیچ رازی در آن نیست. بعدش لاگ‌های عیب‌یابی را خاموش کنید تا منابع کمتری مصرف شود.",
                    "عیب‌یابی مسیرها برای پیدا کردن مشکل است. وقتی وصل هستید، همهٔ ریزالورهای در حال استفاده و وضعیت هر کدام را نشان می‌دهد: سالم، ضعیف، در حال استراحت یا هنوز بررسی‌نشده، همراه با نوع انتقال، سرعت و پاسخ‌های ازدست‌رفته‌اش. «کپی» آن را برای گزارش مشکل در کلیپ‌بورد می‌گذارد.",
                    "حریم خصوصی: آنبار حساب کاربری ندارد و ردیابی نمی‌کند. سرور را خودتان می‌آورید و برنامه هیچ سرور آماده‌ای ندارد، پس نقطهٔ خروجتان دست کس دیگری نیست. وقتی وصل هستید، بررسی به‌روزرسانی خود برنامه و دانلود فایل‌های جغرافیایی از داخل تونل انجام می‌شود و بیرون از تونل دوباره امتحان نمی‌شود، پس آن سایت‌ها IP سرور شما را می‌بینند، نه IP شما را؛ تازه‌سازی اشتراک وقتی وصل هستید از داخل تونل انجام می‌شود (فقط در حالت پراکسی، اگر نشد مستقیم از راه HTTPS می‌گیرد)؛ وقتی قطع هستید مستقیم می‌گیرد و اگر نشد، بعد از اتصال از داخل تونل دوباره امتحان می‌کند. شبکه‌ها فقط با یک کد هش‌شده که روی همین رایانه ساخته می‌شود به خاطر سپرده می‌شوند، هرگز با نام یا نشانی آشکارشان، و آن کدها در فایل پشتیبان نیستند. لاگ‌ها روی همین دستگاه می‌مانند، اندازه‌شان محدود است و هیچ‌وقت آپلود نمی‌شوند. نام کاربری و رمز پراکسی روی همین دستگاه به‌صورت تصادفی ساخته می‌شوند، با DPAPI نگه داشته می‌شوند و هرگز در خروجی تنظیمات یا لاگ نمی‌آیند؛ فقط از راه لینک محلی و بعد از تأیید شما به تلگرام می‌رسند و QR گوشی هم آن‌ها را فقط داخل همان پنجرهٔ تأیید و وقتی LAN روشن است نشان می‌دهد.",
                    } },
            } },
            new TopicGroup { Id = "windows", Title = "ویندوز", Topics = new[]
            {
                new Topic { Id = "tray", Title = "آیکن سینی، بستن و خروج",
                    Body = new[]
                    {
                    "بستن پنجره با دکمهٔ × آنبار را نمی‌بندد: پنجره به سینی سیستم کنار ساعت می‌رود و اتصال روشن می‌ماند. روی آیکن Ub در سینی بزنید تا پنجره برگردد. فقط یک نسخه از آنبار هم‌زمان اجرا می‌شود؛ بازکردن دوباره‌اش همان پنجرهٔ موجود را جلو می‌آورد.",
                    "آیکن سینی وقتی قطع هستید خاکستری است و فقط وقتی اتصال آماده است رنگی می‌شود، پس رنگش همیشه حقیقت اتصال را می‌گوید. با نگه‌داشتن نشانگر روی آن وضعیت دیده می‌شود و اگر «نمایش سرعت روی آیکون تری» در تنظیمات روشن باشد سرعت زندهٔ دانلود و آپلود هم هست و هر ثانیه به‌روز می‌شود؛ خود آیکن هیچ‌وقت عوض نمی‌شود.",
                    "کارت راست‌کلیک سینی وضعیت اتصال را نشان می‌دهد و می‌تواند پنجره را نشان دهد، وصل یا قطع کند، حالت اتصال را عوض کند، تنظیمات یا راهنما را باز کند و خارج شود. زیر «حالت اتصال»، VPN و پراکسی دکمهٔ مستقیم‌اند و حالت فعلی پررنگ است؛ تعویض از آنجا دقیقاً مثل انتخابگر نوار کناری است — هنگام اتصال حالت فعلی را متوقف و حالت دیگر را با همان سرور شروع می‌کند و هنگام وصل‌شدن یا تعویض، گزینه‌ها غیرفعال‌اند و VPN هم وقتی این نسخه سرویس VPN ندارد (نصب فقط برای یک کاربر یا قابل‌حمل) غیرفعال است. اگر تعویض از سینی ناموفق باشد، پنجره باز می‌شود تا خطا را ببینید. «خروج» تنها بستن کامل است: اتصال را متوقف می‌کند و تنظیمات قبلی پراکسی سیستمی ویندوز را برمی‌گرداند.",
                    "«اجرا هنگام ورود به ویندوز» در تنظیمات هنگام ورود شما به ویندوز آنبار را باز می‌کند. اتصال و پراکسی خودکار شروع نمی‌شوند و وصل‌شدن همچنان با خودتان است. سوییچ همیشه وضعیت واقعی ویندوز را نشان می‌دهد و حذف نصب آن را پاک می‌کند. اگر نسخهٔ تازه نصب می‌کنید، اول از سینی از آنبار خارج شوید، چون نصب‌کننده از برنامهٔ در حال اجرا می‌خواهد بسته شود.",
                    } },
                new Topic { Id = "about", Title = "درباره، به‌روزرسانی و نصب",
                    Body = new[]
                    {
                    "صفحهٔ «درباره» نسخهٔ برنامه، نسخهٔ هستهٔ Soar و لینک‌های وب‌سایت، کانال تلگرام و کد منبع را نشان می‌دهد. فونت‌های رابط کاربری داخل خود برنامه قرار دارند — «Inter» برای انگلیسی و ارقام لاتین و «وزیرمتن» برای فارسی — تا بدون نیاز به نصب فونت روی ویندوز درست دیده شوند.",
                    "«بررسی نسخهٔ جدید» فقط بررسی می‌کند: اگر نسخهٔ تازه‌تری باشد، نسخه و لینک دانلود صفحهٔ انتشار را نشان می‌دهد. هیچ چیزی خودکار دانلود یا نصب نمی‌شود.",
                    "بخش حمایت در «درباره» نشانی‌های کمک مالی را با دکمهٔ کپی دارد، برای هر کسی که بخواهد از توسعه حمایت کند؛ متن و نشانی‌های آنجا را می‌شود دستی هم انتخاب و کپی کرد. کپی‌کردن نشانی به‌خودی‌خود چیزی نمی‌فرستد. این از لینک‌های پشتیبانی در پایان همین راهنما جداست که برای سؤال و مشکل‌اند.",
                    "نسخهٔ قابل‌حمل و نصب فقط برای یک کاربر حالت پراکسی را می‌دهند؛ فایل‌های هسته را کنار فایل برنامه نگه دارید، چون رابط کاربری هسته را کنار خودش اجرا می‌کند. حالت VPN به نصب برای همهٔ کاربران در Program Files نیاز دارد که سرویس محدود VPN را یک بار با تأیید مدیر ثبت می‌کند. حذف نصب همه‌چیز را پاک می‌کند: سرویس، قواعد VPN، تنظیمات، سرورها، اشتراک‌ها، تاریخچه و لاگ‌هایتان، پوشه‌های دادهٔ آنبار و ورودی اجرای خودکارتان، بعد از برگرداندن پراکسی سیستمی قبلی ویندوز. اگر پاک‌سازی VPN هنگام نصب یا حذف نصب ناموفق باشد، نصب‌کننده به‌جای متوقف‌شدن پیشنهاد ادامه می‌دهد؛ نصب‌کنندهٔ تازه هم پاک‌سازی را با ابزار خودش دوباره تلاش می‌کند.",
                    } },
                new Topic { Id = "fix", Title = "عیب‌یابی اتصال",
                    Body = new[]
                    {
                    "وصل نمی‌شود؟ مطمئن شوید یک سرور انتخاب شده و زون و کلید عمومی‌اش درست است؛ دکمهٔ «تست» روی کارت سرور بررسی می‌کند از راه تونل آزمایشی جواب می‌دهد یا نه.",
                    "کند است یا قطع‌ووصل می‌شود؟ اسکن ریزالور تازه بگیرید، «سریع‌ترین» را در صفحهٔ سرورها روشن کنید، «تست شبکه» را در تنظیمات ← اتصال اجرا کنید و اگر شبکه‌تان UDP را محدود می‌کند «حالت TCP» را روشن کنید؛ کمک می‌کند، ولی منابع بیشتری مصرف می‌کند.",
                    "یک برنامه یا سایت باز نمی‌شود ولی بقیه کار می‌کنند؟ در حالت پراکسی بررسی کنید خود برنامه از پراکسی استفاده می‌کند یا از پراکسی سیستمی پیروی می‌کند و DNS از روی پراکسی رد می‌شود؛ در فایرفاکس گزینهٔ «Proxy DNS when using SOCKS v5» باید روشن باشد. در حالت VPN بررسی کنید برنامه به UDP عمومی یا QUIC نیاز دارد یا نه؛ تونل DNS آن‌ها را حمل نمی‌کند.",
                    "گوشی نمی‌تواند از پراکسی شبکهٔ محلی استفاده کند؟ بررسی کنید LAN روشن است، گوشی روی همان وای‌فای است، نشانی همان نشانی شبکهٔ محلی در تنظیمات است نه 127.0.0.1، و آنبار در فایروال ویندوز برای شبکه‌های خصوصی مجاز است.",
                    "تنظیماتی مثل پورت، احراز هویت، LAN، حالت TCP، MTU و سایز جواب DNS از اتصال بعدی اعمال می‌شوند؛ بعد از تغییرشان یک بار قطع و وصل کنید. اگر نام کاربری یا رمز را ویرایش کرده‌اید، پیش از «QR اتصال دستگاه» «ذخیره» را بزنید.",
                    "مشکل ماند؟ صفحهٔ لاگ را باز کنید، دوباره امتحان کنید و لاگ را خروجی بگیرید یا گزارش مسیرها را برای پشتیبانی کپی کنید. لاگ زمان و سطح خطا دارد و رمز یا لینک اشتراک در آن نیست.",
                    } },
                new Topic { Id = "keys", Title = "میانبرهای صفحه‌کلید", Body = null, Keys = new[]
                {
                new[] { "F1", "باز کردن همین راهنما." },
                new[] { "Esc", "بستن پنجره‌های بازشونده." },
                new[] { "Tab · Shift + Tab", "حرکت بین دکمه‌ها و فیلدها." },
                new[] { "Enter · Space", "فعال‌کردن دکمهٔ انتخاب‌شده." },
                } },
            } },
        };

        private readonly Dictionary<string, TopicWidgets> _widgets =
            new Dictionary<string, TopicWidgets>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Border> _topicBorders =
            new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TextBlock> _groupHeadings =
            new Dictionary<string, TextBlock>(StringComparer.OrdinalIgnoreCase);
        // Topics the user opened by hand; several may be open at once
        // and all start closed. While searching, matches also open
        // (unless the user closed one during that search); clearing
        // the search restores exactly the hand-opened set.
        private readonly HashSet<string> _openIds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _searchClosedIds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _lastQuery = string.Empty;
        private bool _builtPersian;

        public GuidePage()
        {
            InitializeComponent();
            BuildTopics();
            SearchBox.Text = string.Empty;
            // Topic widgets resolve theme brushes in code once, so a
            // theme swap must rebuild them (open topics + search text
            // survive, same as the language-change rebuild). Brushes
            // set by resource reference (group headings, body text,
            // links) follow theme/custom colours on their own.
            ThemeManager.ThemeChanged += (s, args) => Dispatcher.Invoke(() =>
            {
                BuildTopics();
                SearchBox_TextChanged(this, null);
            });
        }

        public void Refresh()
        {
            TitleText.Text = Strings.Get("help_title");
            A11y.Heading(TitleText);
            A11y.Label(SearchBox, Strings.Get("help_search_ph"));
            SubtitleText.Text = Strings.Get("help_sub");
            SearchLabelText.Text = Strings.Get("help_search_ph");
            QuickStartTitle.Text = Strings.Get("qs_title");
            Step1Title.Text = Strings.Get("qs1_t");
            Step1Body.Text = Strings.Get("qs1_b");
            Step2Title.Text = Strings.Get("qs2_t");
            // Quick start is mode-aware: step 2 names the tag/colour
            // of the selected mode, and step 3 covers both modes
            // (VPN: nothing to set up; Proxy: set the proxy in apps,
            // with the copy button only then).
            bool vpn = AppState.Current != null &&
                AppState.Current.Settings != null &&
                AppState.Current.Settings.IsVpnMode;
            Step2Body.Text = Strings.Get(vpn ? "qs2_b_vpn" : "qs2_b_proxy");
            Step3Title.Text = Strings.Get(vpn ? "qs3_t_vpn" : "qs3_t_proxy");
            Step3Body.Text = Strings.Get(vpn ? "qs3_b_vpn" : "qs3_b_proxy");
            CopyProxyButton.Visibility = vpn ? Visibility.Collapsed : Visibility.Visible;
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
            // language changed (search text + open topics survive:
            // the search re-runs on the new list, the open ids stay).
            if (_builtPersian != Strings.IsPersian)
            {
                BuildTopics();
                SearchBox_TextChanged(this, null);
            }
        }

        // The groups in the effective language (FA when Persian).
        private static TopicGroup[] ActiveGroups()
        {
            return Strings.IsPersian ? GroupsFa : Groups;
        }

        private void BuildTopics()
        {
            TopicsPanel.Children.Clear();
            _widgets.Clear();
            _topicBorders.Clear();
            _groupHeadings.Clear();
            _builtPersian = Strings.IsPersian;
            bool firstGroup = true;
            foreach (var group in ActiveGroups())
            {
                // Android group heading: bold, orange/accent. The
                // accent is the dynamic IconAccentBrush, so a custom
                // accent colour recolours it without a rebuild.
                var heading = new TextBlock
                {
                    Text = group.Title,
                    FontSize = TypeScale.Body,
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(0, firstGroup ? 2 : 14, 0, 6)
                };
                heading.SetResourceReference(TextBlock.ForegroundProperty, "IconAccentBrush");
                TopicsPanel.Children.Add(heading);
                _groupHeadings[group.Id] = heading;
                firstGroup = false;

                foreach (var topic in group.Topics)
                {
                    var border = new Border
                    {
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Margin = new Thickness(0, 0, 0, 6),
                        Padding = new Thickness(0)
                    };
                    border.SetResourceReference(Border.BorderBrushProperty, "OutlineBrush");
                    var stack = new StackPanel();

                    var header = new Button
                    {
                        // Same row style as About/Settings rows:
                        // transparent, hover wash, content stretched
                        // (title at the start edge, chevron at the
                        // end edge, mirrored in RTL).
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
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                    // Android chevron: the same "›" glyph as the
                    // About rows, rotated down when collapsed and up
                    // when expanded. The fixed square cell keeps the
                    // rotated glyph centred; LTR keeps the rotation
                    // direction identical in Persian.
                    var chevronRotate = new RotateTransform(90);
                    var chevron = new TextBlock
                    {
                        Text = "›",
                        FontSize = TypeScale.Heading,
                        Width = 18,
                        Height = 24,
                        TextAlignment = TextAlignment.Center,
                        Margin = new Thickness(8, 0, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FlowDirection = FlowDirection.LeftToRight,
                        RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = chevronRotate
                    };
                    chevron.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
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
                                VerticalAlignment = VerticalAlignment.Center
                            };
                            desc.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                            // Keycap on the shared capsule style:
                            // fixed height, text centred. Consolas
                            // (ascent 1521 / descent 527 per 2048)
                            // puts its cap height ~0.08em above the
                            // line-box centre, so the label is
                            // nudged down 1px (top margin 2 inside a
                            // centred box = 1px shift).
                            var kbd = new Border
                            {
                                Style = (Style)FindResource("Capsule"),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(4),
                                Padding = new Thickness(8, 0, 8, 0),
                                Margin = new Thickness(8, 0, 0, 0)
                            };
                            kbd.SetResourceReference(Border.BorderBrushProperty, "OutlineBrush");
                            kbd.SetResourceReference(Border.BackgroundProperty, "SurfaceVariantBrush");
                            var kbdText = new TextBlock
                            {
                                Style = (Style)FindResource("CapsuleText"),
                                Text = key[0],
                                FontSize = TypeScale.Small,
                                FontWeight = FontWeights.Normal,
                                FontFamily = new FontFamily("Consolas"),
                                FlowDirection = FlowDirection.LeftToRight,
                                Margin = new Thickness(0, 2, 0, 0)
                            };
                            kbdText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                            kbd.Child = kbdText;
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
                                var codeText = new TextBlock
                                {
                                    Text = paragraph.Substring(5),
                                    FontSize = TypeScale.Small,
                                    FontFamily = new FontFamily("Consolas"),
                                    Padding = new Thickness(8, 6, 8, 6),
                                    Margin = new Thickness(0, 4, 0, 4),
                                    FlowDirection = FlowDirection.LeftToRight,
                                    TextAlignment = Strings.IsPersian ? TextAlignment.Right : TextAlignment.Left,
                                    TextWrapping = TextWrapping.Wrap
                                };
                                codeText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                                codeText.SetResourceReference(TextBlock.BackgroundProperty, "SurfaceVariantBrush");
                                body.Children.Add(codeText);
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
                                    Background = Brushes.Transparent,
                                    BorderThickness = new Thickness(0),
                                    Padding = new Thickness(0),
                                    FlowDirection = FlowDirection.LeftToRight,
                                    VerticalContentAlignment = VerticalAlignment.Center,
                                    VerticalAlignment = VerticalAlignment.Center
                                };
                                // Two-layer/custom colours: the link
                                // takes the dynamic icon primary.
                                box.SetResourceReference(Control.ForegroundProperty, "IconPrimaryBrush");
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
                                // Android body text is muted
                                // (onSurfaceVariant).
                                var para = new TextBlock
                                {
                                    Text = paragraph,
                                    FontSize = TypeScale.Body,
                                    TextWrapping = TextWrapping.Wrap,
                                    Margin = new Thickness(0, 4, 0, 4)
                                };
                                para.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                                body.Children.Add(para);
                            }
                        }
                    }

                    stack.Children.Add(header);
                    stack.Children.Add(body);
                    border.Child = stack;
                    TopicsPanel.Children.Add(border);
                    _widgets[topic.Id] = new TopicWidgets
                    {
                        Body = body,
                        Header = header,
                        ChevronRotate = chevronRotate
                    };
                    _topicBorders[topic.Id] = border;
                }
            }
            ApplyTopicStates();
        }

        // One place decides visibility + open state from the current
        // query and the hand-opened set, so search, toggling and
        // rebuilds cannot disagree. Group headings hide when no
        // topic in the group matches.
        private void ApplyTopicStates()
        {
            bool searching = !string.IsNullOrEmpty(_lastQuery);
            int shown = 0;
            foreach (var group in ActiveGroups())
            {
                int groupShown = 0;
                foreach (var topic in group.Topics)
                {
                    Border border;
                    TopicWidgets widgets;
                    if (!_topicBorders.TryGetValue(topic.Id, out border) ||
                        !_widgets.TryGetValue(topic.Id, out widgets))
                        continue;
                    bool match = !searching || TopicMatches(topic, _lastQuery);
                    border.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    bool open = match && (_openIds.Contains(topic.Id) ||
                        (searching && !_searchClosedIds.Contains(topic.Id)));
                    widgets.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                    widgets.ChevronRotate.Angle = open ? -90 : 90;
                    AutomationProperties.SetItemStatus(widgets.Header,
                        Strings.Get(open ? "state_expanded" : "state_collapsed"));
                    if (match) { shown++; groupShown++; }
                }
                TextBlock heading;
                if (_groupHeadings.TryGetValue(group.Id, out heading))
                    heading.Visibility = groupShown > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            NoResultsText.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TopicHeader_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            string id = button != null ? button.Tag as string : null;
            if (id == null) return;
            bool searching = !string.IsNullOrEmpty(_lastQuery);
            bool open = _openIds.Contains(id) ||
                (searching && !_searchClosedIds.Contains(id));
            // Each topic toggles on its own; opening one never
            // closes another.
            if (open)
            {
                _openIds.Remove(id);
                if (searching) _searchClosedIds.Add(id);
            }
            else
            {
                _openIds.Add(id);
                _searchClosedIds.Remove(id);
            }
            ApplyTopicStates();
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
            // Never throw while typing, even if a theme/language
            // rebuild is mid-flight and a widget is not there yet
            // (ApplyTopicStates skips missing widgets).
            string query = NormalizeSearch(SearchBox.Text);
            if (!string.Equals(query, _lastQuery, StringComparison.Ordinal))
                _searchClosedIds.Clear();
            _lastQuery = query;
            ApplyTopicStates();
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
                    Toast.ShowErrorKey("link_open_fail");
                    ClipboardSafe.TryCopy(url, false);
                }
            }
        }
    }
}
