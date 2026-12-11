using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace UnbarWindows.Pages
{
    // Full Guide / Help page (1.0.5): a search box that filters the topic
    // list as you type, a three-step quick start, the topic list from the
    // preview Space's HELP_TOPICS (same 18 topics, same order, same short
    // bodies — English), each expanding/collapsing on click, and a support
    // section with About-style link rows. The bodies are honest about Windows:
    // proxy-only, no VPN mode, no kill switch, no "Protected" claim, the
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

        // Same 18 topics, same order as HELP_TOPICS in the preview Space.
        private static readonly Topic[] Topics = new[]
        {
            new Topic { Id = "home", Title = "Home: the status bar & connecting", Body = new[]
            {
                "The status bar at the top of Home shows whether the tunnel is up and which server you are on; the Connect / Disconnect button in the same bar connects or disconnects. If no server is configured, add your own server first — the app ships with none.",
                "While connected, the bar shows the server's name, its IP address, and its country code tag. The country is looked up from the server's IP, so it tells you where your traffic exits.",
                "The “Proxy mode” badge next to the bar is a reminder that the Windows edition is proxy-only, with no VPN mode: only apps where you set the proxy send their traffic through the tunnel."
            } },
            new Topic { Id = "proxy", Title = "The local proxy card (SOCKS5 & HTTP)", Body = new[]
            {
                "The SOCKS5 row is the main proxy address: socks5://127.0.0.1:1080. The Copy button copies that plain address, with no username or password. The proxy listens only on this device (localhost). You can change the port in the box beside the row; the change applies from the next connection, and the copied address is always built from the currently saved port.",
                "The HTTP row is the http://127.0.0.1:8080 proxy, for apps that take an HTTP proxy; its Copy button copies that plain address the same way. Its port can be changed too. The Windows system proxy uses this same HTTP address.",
                "The “Set system proxy” button sits directly below this card, outside it: pressing it sets the Windows HTTP and HTTPS proxy to 127.0.0.1:8080, with local addresses excepted, so browsers and apps that follow the system settings go through the tunnel. While the system proxy is set, the same button becomes “Restore system proxy”, and pressing it brings back the previous Windows settings. Pressing Connect also sets the system proxy automatically, and Disconnect or exiting the app restores it automatically — the button always shows the current state. To its right sits the “Set Telegram proxy” button: pressing it asks for confirmation, then opens Telegram with the standard proxy link (127.0.0.1, the currently saved port, username and password) so Telegram can add and enable the proxy; the link goes only to the Telegram app on this device. The confirmation also shows a QR code of the same proxy with this computer's LAN address, so a phone on the same Wi-Fi can scan it and add the proxy there; the QR appears only while LAN is on in Settings.",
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
                "On the Servers page, the Add button gives you two ways in: Import config (paste an unbar:// link or JSON), and Subscription to add a subscription link.",
                "You can add several subscriptions; each one is listed on the Servers page with its own Refresh, Edit and Delete, and only HTTPS links are accepted.",
                "Before confirming any new server, check its details and key fingerprint. A new server is never activated automatically — choosing it is always up to you.",
                "Adding by hand: enter the server name, zone, and the server's public key. Without a server, you cannot connect. Tip: keep the tunnel domain (zone) short — every DNS query carries the zone name, so a shorter name leaves more room for data in each query.",
                "Importing: instead of typing the details, paste an unbar:// link or a JSON config; a confirmation shows the server name, zone and key fingerprint — check them, then confirm. The server is added but never activated: select it yourself. The Windows edition has no QR scanning; import and export work with links only."
            } },
            new Topic { Id = "servers", Title = "Server cards: selecting, testing & managing", Body = new[]
            {
                "Each server card shows the name, country code tag, zone, the latest latency test and a health state, plus a Subscription badge for servers that came from a subscription. Click the card body to select it; the connection uses that server.",
                "The Test button on a card measures how fast that server responds, and Test all at the top of the page measures every server. The page also has the two new 1.0.5 switches: Fastest (off by default) tests your servers on every connect and uses the fastest one — turning it on also picks the fastest once, right away; Auto-switch (on by default) reconnects or moves to the fastest other healthy server when the connected server sends no signed answer for about 45 seconds, and a failed server rests for a while — it needs two or more servers.",
                "The Edit button changes the name, zone and public key. The Delete button removes the server for good; it cannot be undone.",
                "The Export button gives the server's config as an unbar:// link to copy and import elsewhere; the local proxy password never appears in it. The Windows edition has no QR export.",
                "Subscriptions are added from the Add button and listed above the server cards, each with Refresh, Edit and Delete; only HTTPS links are accepted. Refreshing a subscription replaces only its own servers, while servers you added by hand and other subscriptions are left untouched. The “Auto-update when the app opens” switch lives in the subscription card."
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
                "“Run when I sign in to Windows” opens Unbar when you sign in to Windows. The connection and proxy do not start automatically; you still connect yourself."
            } },
            new Topic { Id = "set-conn", Title = "Settings: connection", Body = new[]
            {
                "TCP mode — adds a TCP/53 path for every resolver next to UDP. It helps when UDP is blocked, but uses more resources. When off, TCP is used only where UDP fails. It applies on the next connect.",
                "DNS answer size — the maximum size of each DNS answer (default Auto). Auto probes up to 1232 bytes and picks the best value; the manual choices 512, 752 and 992 cap it lower (the tunnel works in 48-byte steps). With Auto on and connected, a line under the chips shows how many bytes Auto is using right now. Change it only if you have a problem; a change applies on the next connect.",
                "Tunnel MTU — the size of each tunnel packet; Auto measures your network interface and a line under the chips shows the value it set; it is best for most networks. The Network test lives in this section too, and suggests the best TCP mode and answer size for your current network.",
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
                "Diagnostic logs — on by default and size-bounded; they stay only on this device, are never uploaded, and passwords, subscription links, and traffic destinations are not recorded in them. The log page shows timestamped connection events, errors and warnings, with Copy, Export and Clear buttons.",
                "Path troubleshooting — shows the resolver paths the tunnel uses, with their state, transport (UDP/TCP) and response time. The “Copy for support” button puts the whole report on the clipboard to send to support; tap any path to copy that resolver in full IP:53 form, or use “Copy all” for every resolver at once.",
                "Connection history — previous sessions on this device, with the server name, time, duration and data used.",
                "Check for a new version — it only checks and gives a download link; the app never updates itself automatically."
            } },
            new Topic { Id = "nettest", Title = "Network test", Body = new[]
            {
                "In Settings, under Connection, the Network test checks each resolver step by step to see what gets through on the current network: plain DNS, DNS reaching your server over UDP and TCP, and a real tunnel handshake. It works whether or not you are connected, and it changes nothing.",
                "The test suggests a TCP mode and the exact answer size the tunnel reached (48-byte steps from 512 to 1232 — for example 1088, where 1232 means Auto), not rounded down to 512, 752 or 992. “Use for this network” saves those settings for that network only and applies them on every connect there (up to 16 networks); Forget removes them, and other networks keep your global settings.",
                "The test report lists resolver addresses only, never your server's address or key, so you can copy it and send it to support.",
                "Note: DNS-tunnel traffic can be recognised as a tunnel; Unbar does not hide that fact."
            } },
            new Topic { Id = "geo", Title = "Iran geo bypass & the geo files", Body = new[]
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
                "Unbar has no account and no tracking. Logs are on by default and size-bounded, stay only on this device, are never uploaded, and passwords, subscription links, and traffic destinations are not recorded in them.",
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

        // The same 18 topics, same order, in Persian — copied
        // verbatim from the preview Space's HELP_TOPICS (the fa
        // titles / bodies). BuildTopics picks TopicsFa when the
        // effective language is Persian, Topics otherwise. The
        // bodies are the preview's own Persian text; the English
        // array above stays the source for the English UI.
        private static readonly Topic[] TopicsFa = new[]
        {
            new Topic { Id = "home", Title = "صفحهٔ خانه: نوار وضعیت و اتصال",
                Body = new[]
                {
                    "نوار وضعیت بالای صفحهٔ خانه نشان می‌دهد تونل وصل است یا نه و روی کدام سرور هستید؛ با دکمهٔ «اتصال / قطع اتصال» در همان نوار وصل یا قطع می‌شوید. اگر سروری پیکربندی نشده باشد، اول سرور خودتان را اضافه کنید — برنامه بدون سرور آماده عرضه می‌شود.",
                    "موقع وصل بودن، نوار نام سرور، IP سرور و برچسب کد کشورش را نشان می‌دهد. کشور از روی IP سرور پیدا می‌شود، پس می‌گوید ترافیک شما از کجا خارج می‌شود.",
                    "برچسب «حالت پروکسی» کنار نوار یادآوری می‌کند که نسخهٔ ویندوز فقط پروکسی است و حالت VPN ندارد: فقط ترافیک برنامه‌هایی از تونل می‌گذرد که پروکسی در آن‌ها تنظیم شده باشد.",
                } },
            new Topic { Id = "proxy", Title = "کارت پروکسی محلی (SOCKS5 و HTTP)",
                Body = new[]
                {
                    "ردیف SOCKS5 نشانی پروکسی اصلی است: socks5://127.0.0.1:1080. دکمهٔ «کپی» همین نشانی ساده را کپی می‌کند، بدون نام کاربری و رمز. پروکسی فقط روی همین دستگاه (localhost) گوش می‌دهد. پورت را می‌توانید از کادر کنار ردیف عوض کنید؛ تغییر از اتصال بعدی اعمال می‌شود و نشانی کپی‌شده همیشه با پورت ذخیره‌شدهٔ فعلی ساخته می‌شود.",
                    "ردیف HTTP پروکسی http://127.0.0.1:8080 است، برای برنامه‌هایی که پروکسی HTTP می‌گیرند؛ دکمهٔ «کپی» آن هم همین نشانی ساده را کپی می‌کند. پورت آن هم قابل تغییر است. پروکسی سیستمی ویندوز هم از همین نشانی HTTP استفاده می‌کند.",
                    "دکمهٔ «تنظیم پروکسی سیستمی» درست زیر این کارت است، بیرون از کارت: با زدن آن، پروکسی HTTP و HTTPS ویندوز روی 127.0.0.1:8080 گذاشته می‌شود و نشانی‌های محلی استثنا می‌شوند تا مرورگرها و برنامه‌هایی که از تنظیمات سیستم استفاده می‌کنند از تونل بگذرند. وقتی پروکسی سیستمی تنظیم است، همین دکمه «بازگردانی پروکسی سیستمی» می‌شود و با زدن آن تنظیمات قبلی ویندوز برمی‌گردد. با زدن «اتصال» هم پروکسی سیستمی خودکار تنظیم می‌شود و با «قطع اتصال» یا خروج از برنامه خودکار برمی‌گردد؛ دکمه همیشه وضعیت فعلی را نشان می‌دهد. سمت راست آن دکمهٔ «تنظیم پروکسی تلگرام» است: با زدن آن، بعد از تأیید شما تلگرام با لینک استاندارد پراکسی (نشانی 127.0.0.1، پورت و نام کاربری و رمز ذخیره‌شدهٔ فعلی) باز می‌شود تا پراکسی را اضافه و فعال کنید؛ لینک فقط به برنامهٔ تلگرام روی همین دستگاه داده می‌شود. در همان پنجرهٔ تأیید، کد QR همین پراکسی با نشانی شبکهٔ محلی این رایانه هم هست تا گوشی روی همان وای‌فای آن را اسکن و پراکسی را اضافه کند؛ QR فقط وقتی LAN در تنظیمات روشن است دیده می‌شود.",
                    "نام کاربری و رمز بالای کارت برای هر دو پروکسی یکی است و از ۱٫۰٫۵ پشت کلید «نمایش نام کاربری و رمز پروکسی» هستند: فقط وقتی کلید روشن است دیده می‌شوند و با خاموش‌کردنش جمع می‌شوند. هنگام نصب به‌صورت تصادفی ساخته شده‌اند و روی هر دستگاه متفاوت‌اند. هر دو را می‌توانید عوض کنید؛ دکمهٔ «ذخیره» وقتی چیزی تغییر کرده باشد آبی و فعال است و بعد از ذخیره خاکستری و غیرفعال می‌شود. هیچ‌کدام نمی‌توانند خالی بمانند و با DPAPI فقط روی همین دستگاه نگه داشته می‌شوند.",
                } },
            new Topic { Id = "stats", Title = "کارت‌های آمار اتصال",
                Body = new[]
                {
                    "دانلود و آپلود — سرعت زنده روی سیم، همان‌طور که واقعاً از تونل رد می‌شود.",
                    "تأخیر — زمان رفت‌وبرگشت تا سرور است که از داخل تونل اندازه‌گیری می‌شود. کمتر بهتر است؛ زیر ۲۰۰ میلی‌ثانیه سریع حس می‌شود.",
                    "ریزالورهای فعال — چند ریزالور در حال حاضر ترافیک را حمل می‌کنند. خراب‌ها خودکار جایگزین می‌شوند و نیازی به اسکن دوباره نیست.",
                    "کیفیت اتصال — امتیازی از ۰ تا ۱۰۰ بر اساس سلامت مسیرها، تأخیر و لاس. کارت همان امتیاز را با پنج نوار نشان می‌دهد: هرچه نوار روشن بیشتر، اتصال بهتر.",
                    "مجموع نشست — این نشست چقدر داده جابه‌جا کرده است، ارسال و دریافت با هم. با قطع و وصل دوباره صفر نمی‌شود.",
                    "زمان اتصال — نشست فعلی چقدر وصل بوده است. با هر بار وصل شدن دوباره از اول شروع می‌شود.",
                    "استریم‌ها — تونل در حال حاضر چند استریم را حمل می‌کند. استریم بیشتر معمولاً یعنی برنامه یا دانلود فعال بیشتر.",
                    "امروز و این ماه — تونل امروز چقدر داده جابه‌جا کرده است؛ شمارندهٔ امروز نیمه‌شب صفر می‌شود و مجموع همین ماه هم کنارش نشان داده می‌شود.",
                } },
            new Topic { Id = "add", Title = "افزودن سرور",
                Body = new[]
                {
                    "آنبار هیچ سرور آماده‌ای ندارد؛ برای اتصال باید سرور خودتان را داشته باشید — همان سروری که با unbar-server روی سرور مجازی‌تان نصب کرده‌اید.",
                    "از صفحهٔ «سرورها» و دکمهٔ «افزودن» دو راه دارید: «ورودی تنظیمات» برای چسباندن لینک unbar://‎ یا کانفیگ JSON، و «اشتراک» برای افزودن لینک اشتراک.",
                    "می‌توانید چند اشتراک اضافه کنید؛ هر کدام در صفحهٔ سرورها با تازه‌سازی، ویرایش و حذف خودش فهرست می‌شود و فقط لینک‌های HTTPS پذیرفته می‌شوند.",
                    "قبل از تأیید هر سرور تازه، مشخصات و «اثر انگشت کلید» را بررسی کنید. سرور تازه هرگز خودکار فعال نمی‌شود؛ انتخابش همیشه با شماست.",
                    "افزودن دستی: نام سرور، zone و کلید عمومی سرور را وارد کنید. بدون سرور نمی‌توانید وصل شوید. نکته: دامنهٔ تونل (zone) را کوتاه بگیرید — هر کوئری DNS نام zone را با خودش می‌برد، پس نام کوتاه‌تر یعنی جای بیشتر برای داده در هر کوئری.",
                    "ایمپورت: به‌جای وارد کردن دستی، لینک unbar://‎ یا کانفیگ JSON را بچسبانید؛ پنجرهٔ تأیید نام سرور، zone و اثر انگشت کلید را نشان می‌دهد — آن‌ها را بررسی کنید و بعد تأیید کنید. سرور اضافه می‌شود ولی هرگز خودکار فعال نمی‌شود: خودتان انتخابش کنید. نسخهٔ ویندوز اسکن QR ندارد؛ ورودی و خروجی فقط با لینک است.",
                } },
            new Topic { Id = "servers", Title = "کارت‌های سرور: انتخاب، تست و مدیریت",
                Body = new[]
                {
                    "روی کارت هر سرور نام، برچسب کد کشور، zone، تأخیر آخرین تست و وضعیت سلامتش دیده می‌شود و اگر از اشتراک آمده باشد برچسب «اشتراک» دارد. روی بدنهٔ کارت بزنید تا انتخاب شود؛ اتصال روی همان سرور برقرار می‌شود.",
                    "دکمهٔ تست روی هر کارت سرعت پاسخ همان سرور را می‌سنجد و «تست همه» بالای صفحه همهٔ سرورها را می‌سنجد. بالای صفحه دو کلید تازهٔ ۱٫۰٫۵ هم هست: «سریع‌ترین» (پیش‌فرض خاموش) در هر اتصال سرورها را می‌سنجد و سریع‌ترین را به کار می‌برد و روشن‌کردنش همان لحظه هم یک بار سریع‌ترین را انتخاب می‌کند؛ «تعویض خودکار» (پیش‌فرض روشن) اگر سرور متصل حدود ۴۵ ثانیه هیچ جواب امضاشده‌ای نفرستد، دوباره وصل می‌شود یا به سریع‌ترین سرور سالم دیگر می‌رود و سرور ازکارافتاده مدتی کنار گذاشته می‌شود — به دو سرور یا بیشتر نیاز دارد.",
                    "دکمهٔ ویرایش نام، zone و کلید عمومی را تغییر می‌دهد. دکمهٔ حذف سرور را برای همیشه پاک می‌کند و قابل برگشت نیست.",
                    "دکمهٔ خروجی، کانفیگ سرور را به‌صورت یک لینک unbar://‎ می‌دهد تا کپی کنید و جای دیگری وارد کنید؛ رمز پروکسی محلی هرگز در خروجی نمی‌آید. در نسخهٔ ویندوز خروجی QR وجود ندارد.",
                    "اشتراک‌ها از دکمهٔ «افزودن» اضافه و بالای کارت‌های سرور فهرست می‌شوند و هر کدام تازه‌سازی، ویرایش و حذف خودش را دارد؛ فقط لینک‌های HTTPS پذیرفته می‌شوند. تازه‌سازی هر اشتراک فقط سرورهای خودش را جایگزین می‌کند و سرورهای دستی و اشتراک‌های دیگر دست نمی‌خورند. گزینهٔ «به‌روزرسانی خودکار هنگام باز شدن برنامه» هم در کارت اشتراک است.",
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
            new Topic { Id = "connect", Title = "اتصال و تنظیم پروکسی در برنامه‌ها",
                Body = new[]
                {
                    "در صفحهٔ «خانه» سرور را انتخاب کنید و «اتصال» را بزنید. وقتی نوار وضعیت آبی شد و برچسب «پروکسی آماده» آمد، تونل برقرار است و IP خروجی سرور نمایش داده می‌شود. نسخهٔ ویندوز «محافظت‌شده» نشان نمی‌دهد، چون حالت VPN ندارد: فقط برنامه‌هایی که پروکسی در آن‌ها تنظیم شده از تونل می‌گذرند. هنگام اتصال هم هیچ ترافیک مستقیمی بیرون نمی‌رود.",
                    "نسخهٔ ویندوز حالت VPN ندارد: یک پروکسی SOCKS5 محلی می‌سازد (پیش‌فرض 127.0.0.1:1080) و فقط ترافیک برنامه‌هایی از تونل می‌گذرد که این پروکسی در آن‌ها تنظیم شده باشد. دکمهٔ «کپی» کنار نشانی پروکسی، لینک کامل را با نام کاربری و رمز داخل خودش برایتان کپی می‌کند.",
                    "کنار SOCKS، یک پروکسی HTTP هم روی 127.0.0.1:8080 هست (هر دو پورت قابل تغییرند) که با همان نام کاربری و رمز SOCKS کار می‌کند؛ این نام کاربری و رمز هنگام نصب به‌صورت تصادفی ساخته شده‌اند و روی هر دستگاه متفاوت‌اند، ولی می‌توانید در کارت پروکسی صفحهٔ خانه یا در تنظیمات عوضشان کنید و ذخیره کنید.",
                    "با زدن «اتصال»، پروکسی HTTP و HTTPS ویندوز خودکار روی 127.0.0.1:8080 گذاشته می‌شود و شبکهٔ محلی استثنا می‌شود تا مرورگرها و بیشتر برنامه‌ها از تونل استفاده کنند. دکمهٔ «تنظیم پروکسی سیستمی» زیر کارت پروکسی محلی در صفحهٔ خانه هم همین کار را دستی انجام می‌دهد و وقتی پروکسی سیستمی تنظیم است، به «بازگردانی پروکسی سیستمی» تبدیل می‌شود. با «قطع اتصال»، خروج از برنامه یا کرش، تنظیمات قبلی پروکسی ویندوز خودکار برمی‌گردد تا اینترنت‌تان قطع نماند.",
                    "بستن پنجره با دکمهٔ × برنامه را نمی‌بندد: پنجره به سینی سیستم (کنار ساعت) می‌رود و پروکسی روشن می‌ماند. خروج کامل فقط از منوی راست‌کلیک آیکون Ub در سینی سیستم است.",
                    "فایرفاکس: از Settings به General و بخش Network Settings بروید، Settings را بزنید و Manual proxy configuration را انتخاب کنید؛ در SOCKS Host بنویسید 127.0.0.1 و پورت 1080، گزینهٔ SOCKS v5 و «Proxy DNS when using SOCKS v5» را فعال کنید تا DNS هم از تونل بگذرد.",
                    "کروم و اج تنظیم SOCKS جداگانه ندارند؛ آن‌ها را با این پرچم اجرا کنید یا از یک افزونهٔ مدیریت پروکسی استفاده کنید:",
                    "code:--proxy-server=socks5://127.0.0.1:1080",
                    "تلگرام دسکتاپ و خیلی از برنامه‌ها در تنظیمات اتصالشان SOCKS5 می‌گیرند؛ همان نشانی 127.0.0.1 و پورت 1080 را وارد کنید.",
                } },
            new Topic { Id = "scan", Title = "اسکن ریزالورها",
                Body = new[]
                {
                    "تونل DNS از ریزالورهای عمومی شبکه می‌گذرد و کیفیت اتصال به آن‌ها بستگی دارد. اسکن در سه مرحله — غربال DNS و RTT، هندشیک Soar و ذخیرهٔ مسیرهای تأییدشده — سالم‌ترین ریزالورها را برای شبکهٔ فعلی‌تان پیدا می‌کند.",
                    "هر وقت شبکه عوض شد (وای‌فای یا اینترنت تازه) یا اتصال کند شد، از کارت «اسکن ریزالورها» در صفحهٔ خانه یک اسکن تازه بگیرید. برنامه ریزالورهای سالم هر شبکه را جدا به خاطر می‌سپارد.",
                    "حالت پیش‌فرض، فهرست داخلی ۲٬۴۶۲ ریزالور است. در تنظیمات می‌توانید فهرست دلخواه بدهید یا فایل IP وارد کنید و انتخاب کنید اسکن فقط روی UDP باشد یا UDP+TCP.",
                    "«اسکن روی» در تنظیمات نوع انتقال را تعیین می‌کند: UDP (پیش‌فرض) یا UDP + TCP که ریزالورهایی را هم نگه می‌دارد که فقط از راه TCP/53 جواب می‌دهند — اسکن طولانی‌تر می‌شود. کنار هر ریزالور ذخیره‌شده برچسب انتقالی که با آن تأیید شده دیده می‌شود: UDP، TCP یا UDP·TCP؛ هر ریزالور فقط یک بار فهرست می‌شود، حتی اگر هر دو مسیر را داشته باشد.",
                    "در حالت سفارشی و «وارد کردن»، کارت اسکن نشان می‌دهد لیست شما چند ریزالور می‌دهد. ریزالورهای فعال هم خودکار مدیریت می‌شوند: آن‌هایی که از کار بیفتند جایگزین می‌شوند و نیازی به اسکن دوباره نیست.",
                    "ریزالورهای سالم قابل کپی‌اند، مثل اندروید: بعد از کامل‌شدن اسکن، فهرست ریزالورهای سالم زیر کارت اسکن می‌آید؛ روی هر ریزالور یا دکمهٔ کپی کنارش بزنید تا همان یکی به‌صورت کامل (IP:53) کپی شود و دکمهٔ «کپی همه» همهٔ ریزالورهای سالم را یکجا (هر کدام در یک خط) کپی می‌کند. همین فهرست در تنظیمات، در «ریزالورهای ذخیره‌شدهٔ این شبکه» هم هست.",
                } },
            new Topic { Id = "set-proxy", Title = "تنظیمات: پروکسی محلی",
                Body = new[]
                {
                    "پورت SOCKS و پورت HTTP همان پورت‌های کارت پروکسی صفحهٔ خانه‌اند و از هر دو جا قابل تغییرند؛ تغییر از اتصال بعدی اعمال می‌شود.",
                    "نام کاربری و رمز پروکسی اینجا هم قابل ویرایش است: هنگام نصب به‌صورت تصادفی ساخته شده‌اند، روی هر دستگاه متفاوت‌اند، با DPAPI نگه داشته می‌شوند و هرگز در خروجی تنظیمات نمی‌آیند. خالی هم ذخیره نمی‌شوند.",
                    "«اجازهٔ اتصال از شبکهٔ محلی (LAN)» پیش‌فرض خاموش است؛ روشن باشد، دستگاه‌های دیگر شبکهٔ شما هم می‌توانند از پروکسی استفاده کنند.",
                    "«اجرا هنگام ورود به ویندوز» هنگام ورود شما به ویندوز آنبار را باز می‌کند. اتصال و پراکسی خودکار شروع نمی‌شوند و وصل‌شدن همچنان با خودتان است.",
                } },
            new Topic { Id = "set-conn", Title = "تنظیمات: اتصال",
                Body = new[]
                {
                    "حالت TCP — برای هر ریزالور، کنار UDP یک مسیر TCP/53 هم اضافه می‌کند. وقتی UDP مسدود است کمک می‌کند، ولی منابع بیشتری مصرف می‌کند. در حالت خاموش، TCP فقط جایی به کار می‌رود که UDP جواب ندهد. از اتصال بعدی اعمال می‌شود.",
                    "اندازهٔ پاسخ DNS — حداکثر حجم هر پاسخ DNS است (پیش‌فرض خودکار). خودکار تا ۱۲۳۲ بایت را امتحان می‌کند و بهترین مقدار را انتخاب می‌کند؛ گزینه‌های دستی ۵۱۲، ۷۵۲ و ۹۹۲ سقف را پایین‌تر می‌گذارند (تونل با پله‌های ۴۸ بایتی کار می‌کند). وقتی روی «خودکار» است و وصل هستید، زیر گزینه‌ها نوشته می‌شود خودکار همین الآن چند بایت استفاده می‌کند. فقط در صورت مشکل آن را تغییر دهید؛ تغییر با اتصال بعدی اعمال می‌شود.",
                    "MTU تونل — اندازهٔ هر بستهٔ تونل است؛ «خودکار» کارت شبکه را اندازه می‌گیرد و مقداری را که تنظیم کرده زیر گزینه‌ها نشان می‌دهد؛ برای بیشتر شبکه‌ها بهترین است. «تست شبکه» هم در همین بخش است و برای شبکهٔ فعلی‌تان بهترین حالت TCP و اندازهٔ جواب را پیشنهاد می‌دهد.",
                    "پاسخ‌های جستجوی DNS در حافظه نگه داشته می‌شوند؛ اگر تونل لحظه‌ای قطع شود، نام‌هایی که در یک روز گذشته پیدا شده‌اند همچنان جواب می‌گیرند تا برنامه‌ها از کار نیفتند.",
                } },
            new Topic { Id = "set-res", Title = "تنظیمات: ریزالورها",
                Body = new[]
                {
                    "ریزالورها سرورهای DNS هستند که تونل از آن‌ها استفاده می‌کند. حالت «داخلی» از لیست داخلی ریزالورهای ایرانی استفاده می‌کند؛ در حالت «سفارشی» فقط ریزالورهایی که خودتان وارد کرده‌اید به کار می‌روند؛ حالت «وارد کردن» فقط از لیستی استفاده می‌کند که از یک فایل ‎.txt‎ بارگذاری شده است (آی‌پی تکی و رنج، مثل ‎0.0.0.0/24‎؛ خودکار تمیز و مرتب می‌شود).",
                    "حالت داخلی ریزالورهای سالم را برای هر شبکه جداگانه به خاطر می‌سپارد، پس اتصال دوباره روی شبکهٔ آشنا از ریزالورهایی شروع می‌شود که همان‌جا کار کرده‌اند. در ۱٫۰٫۵ هر فهرست — داخلی، سفارشی و واردشده — مجموعهٔ تأییدشدهٔ خودش را نگه می‌دارد و در همان جعبهٔ «ریزالورهای ذخیره‌شده» نشان داده می‌شود؛ اسکن UDP+TCP ریزالورهایی را که روی هر دو جواب دادند روی TCP هم بررسی می‌کند.",
                    "فهرست «ریزالورهای ذخیره‌شده برای این شبکه» ریزالورهای تأییدشدهٔ شبکهٔ فعلی را با برچسب انتقالشان (UDP، TCP یا UDP·TCP) و زمان پاسخ نشان می‌دهد. دکمهٔ اسکن این بخش هم همان اسکن سه‌مرحله‌ای کارت صفحهٔ خانه را همان‌جا اجرا می‌کند. روی هر ریزالور بزنید تا به‌صورت کامل (IP:53) کپی شود و با دکمهٔ «کپی همه» کل فهرست یکجا در کلیپ‌بورد می‌رود — همان‌طور که در اندروید است.",
                } },
            new Topic { Id = "set-routing", Title = "تنظیمات: مسیریابی و پهنای باند",
                Body = new[]
                {
                    "عبور مستقیم ایران (سایت‌ها و IPهای ایران) — به‌طور پیش‌فرض خاموش است. دامنه‌ها و IPهای ایرانی و سایت‌های ایرانی بیرون از ‎.ir‎ را مستقیم وصل می‌کند و از تونل رد نمی‌کند تا سایت‌های داخلی سریع‌تر باز شوند. اگر اتصال مستقیم در ۵ ثانیه جواب ندهد، به تونل برمی‌گردد. IP واقعی شما برای آن سایت‌ها دیده می‌شود. فهرست‌ها همراه برنامه نیستند: بعد از اولین اتصال از راه تونل دانلود می‌شوند و نسخه و آخرین به‌روزرسانی‌شان در همین بخش دیده می‌شود.",
                    "لیست عبور سفارشی — دامنه یا IPهایی که می‌خواهید از تونل رد نشوند را اینجا بنویسید؛ هر کدام در یک خط. این‌ها همیشه مستقیم وصل می‌شوند.",
                    "محدودیت پهنای باند — حداکثر سرعت آپلود و دانلود تونل را بر حسب KB/s محدود می‌کند. صفر یعنی بدون محدودیت.",
                } },
            new Topic { Id = "set-system", Title = "تنظیمات: ظاهر، سیستم و عیب‌یابی",
                Body = new[]
                {
                    "زبان — زبان پیش‌فرض، زبان سیستم است: اگر ویندوز فارسی باشد فارسی، وگرنه انگلیسی؛ هر وقت خواستید از همین‌جا عوضش کنید. پوسته هم سه حالت دارد: سیستم، روشن و تیره.",
                    "«نمایش سرعت در نوار وظیفه» سرعت زندهٔ تونل را کنار ساعت ویندوز نشان می‌دهد.",
                    "لاگ‌های عیب‌یابی — پیش‌فرض روشن‌اند و اندازه‌شان محدود می‌ماند؛ فقط روی همین دستگاه می‌مانند و هیچ‌وقت آپلود نمی‌شوند؛ رمز، لینک اشتراک و مقصدهای ترافیک هم در آن‌ها ثبت نمی‌شود. صفحهٔ لاگ رویدادهای اتصال، خطاها و هشدارها را با زمان نشان می‌دهد و دکمه‌های کپی، خروجی و پاک‌کردن دارد.",
                    "عیب‌یابی مسیرها — مسیرهای ریزالوری را که تونل استفاده می‌کند با وضعیت، نوع انتقال (UDP/TCP) و زمان پاسخ نشان می‌دهد. دکمهٔ «کپی برای پشتیبانی» کل گزارش را در کلیپ‌بورد می‌گذارد تا برای پشتیبانی بفرستید؛ روی هر مسیر بزنید تا همان ریزالور به‌صورت کامل (IP:53) کپی شود و «کپی همه» همهٔ ریزالورها را یکجا کپی می‌کند.",
                    "سابقهٔ اتصال — نشست‌های قبلی روی همین دستگاه، با نام سرور، زمان، مدت و حجم مصرفی.",
                    "بررسی نسخهٔ جدید — فقط بررسی می‌کند و لینک دانلود می‌دهد؛ برنامه خودش را خودکار به‌روز نمی‌کند.",
                } },
            new Topic { Id = "nettest", Title = "تست شبکه",
                Body = new[]
                {
                    "در تنظیمات، زیر بخش «اتصال»، «تست شبکه» قدم‌به‌قدم برای هر ریزالور بررسی می‌کند که روی شبکهٔ فعلی چه چیزی عبور می‌کند: DNS ساده، رسیدن DNS به سرور شما روی UDP و TCP، و یک دست‌دادن واقعی تونل. چه وصل باشید چه نه کار می‌کند و چیزی را تغییر نمی‌دهد.",
                    "تست، حالت TCP و دقیقاً همان اندازهٔ جوابی را پیشنهاد می‌دهد که تونل به آن رسید (پله‌های ۴۸ بایتی از ۵۱۲ تا ۱۲۳۲؛ مثلاً ۱۰۸۸، و ۱۲۳۲ یعنی «خودکار»)، نه گرد‌شده به ۵۱۲، ۷۵۲ یا ۹۹۲. دکمهٔ «برای این شبکه استفاده کن» آن تنظیمات را فقط برای همان شبکه ذخیره می‌کند و در هر اتصال روی آن شبکه به کار می‌برد (حداکثر ۱۶ شبکه)؛ با «فراموش کن» حذف می‌شود و شبکه‌های دیگر تنظیمات عمومی خودشان را نگه می‌دارند.",
                    "گزارش تست فقط نشانی ریزالورها را دارد، نه نشانی یا کلید سرور شما؛ می‌توانید آن را کپی کنید و برای پشتیبانی بفرستید.",
                    "توجه: ترافیک تونل DNS را می‌توان به‌عنوان تونل شناخت؛ آنبار این واقعیت را پنهان نمی‌کند.",
                } },
            new Topic { Id = "geo", Title = "عبور مستقیم ایران و فایل‌های جغرافیایی",
                Body = new[]
                {
                    "در ۱٫۰٫۵ عبور مستقیم ایران گسترده‌تر شد: رنج‌های IP تازه و فهرست بزرگی از سایت‌های ایرانی بیرون از ‎.ir‎ هم مستقیم وصل می‌شوند. عنوان گزینه حالا «عبور مستقیم ایران (سایت‌ها و IPهای ایران)» است و همچنان به‌صورت پیش‌فرض خاموش است.",
                    "این فهرست‌ها داخل برنامه نیستند تا برنامه کوچک بماند: پس از اولین اتصال، یک بار از داخل تونل دانلود می‌شوند و بعد فقط وقتی دکمهٔ «به‌روزرسانی فایل‌های جغرافیایی» را در تنظیمات ← مسیریابی بزنید. همان بخش نسخهٔ فهرست‌ها و تاریخ آخرین به‌روزرسانی را نشان می‌دهد و خطای دانلود با پیامی کوتاه و روشن نمایش داده می‌شود.",
                    "وقتی وصل هستید، بررسی به‌روزرسانی و دانلود فهرست‌ها از داخل تونل انجام می‌شوند و اگر ناموفق شوند، بیرون از تونل دوباره امتحان نمی‌شوند.",
                } },
            new Topic { Id = "fix", Title = "عیب‌یابی اتصال",
                Body = new[]
                {
                    "وصل نمی‌شود؟ اول مطمئن شوید یک سرور انتخاب شده و zone و کلید عمومی‌اش درست است؛ دکمهٔ «تست» روی کارت سرور، در دسترس بودنش را بررسی می‌کند.",
                    "کند است یا قطع‌ووصل می‌شود؟ اسکن تازه بگیرید، کلید «سریع‌ترین» را در صفحهٔ سرورها روشن کنید، از «تست شبکه» در تنظیمات ← اتصال ببینید روی این شبکه چه چیزی عبور می‌کند و اگر شبکه‌تان UDP را می‌بندد، «حالت TCP» را در تنظیمات روشن کنید؛ کمک می‌کند، ولی منابع بیشتری مصرف می‌کند.",
                    "سایتی باز نمی‌شود ولی بقیه کار می‌کنند؟ در برنامهٔ مقصد مطمئن شوید پروکسی SOCKS5 تنظیم است و DNS از روی پروکسی رد می‌شود؛ در فایرفاکس گزینهٔ «Proxy DNS when using SOCKS v5» باید روشن باشد.",
                    "تنظیماتی مثل پورت و اندازهٔ جواب DNS از اتصال بعدی اعمال می‌شوند؛ بعد از تغییرشان یک بار قطع و وصل کنید.",
                    "مشکل ماند؟ در تنظیمات «لاگ‌های عیب‌یابی» را روشن کنید، دوباره امتحان کنید و از بخش «عیب‌یابی مسیرها» گزارش را برای پشتیبانی کپی کنید.",
                } },
            new Topic { Id = "privacy", Title = "حریم خصوصی و امنیت",
                Body = new[]
                {
                    "آنبار حساب کاربری ندارد و ردیابی نمی‌کند. لاگ‌ها به‌طور پیش‌فرض روشن‌اند و اندازه‌شان محدود می‌ماند، فقط روی همین دستگاه می‌مانند، هیچ‌وقت آپلود نمی‌شوند و رمز، لینک اشتراک و مقصدهای ترافیک در آن‌ها ثبت نمی‌شود.",
                    "نام کاربری و رمز پروکسی هنگام نصب به‌صورت تصادفی ساخته می‌شوند و روی هر دستگاه متفاوت‌اند؛ با DPAPI روی همین دستگاه نگه داشته می‌شوند و هرگز در خروجی تنظیمات نمی‌آیند.",
                    "«اجازهٔ اتصال از شبکهٔ محلی (LAN)» پیش‌فرض خاموش است؛ فقط وقتی روشنش کنید که می‌خواهید دستگاه‌های دیگر شبکه‌تان هم از پروکسی شما استفاده کنند.",
                    "«عبور مستقیم ایران» هم پیش‌فرض خاموش است؛ روشن باشد، دامنه‌های ‎.ir‎ و بازه‌های IP ایران مستقیم وصل می‌شوند و IP واقعی شما برای آن‌ها دیده می‌شود.",
                } },
            new Topic { Id = "keys", Title = "میانبرهای صفحه‌کلید",
                Keys = new[]
                {
                    new[] { "F1", "باز کردن همین راهنما" },
                    new[] { "Esc", "بستن پنجره‌های بازشونده" },
                    new[] { "Tab · Shift + Tab", "حرکت بین دکمه‌ها و فیلدها" },
                    new[] { "Enter · Space", "فعال‌کردن دکمهٔ انتخاب‌شده" },
                } },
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
                            Padding = new Thickness(8, 1, 8, 3),
                            Margin = new Thickness(8, 0, 0, 0),
                            Background = (Brush)FindResource("SurfaceVariantBrush")
                        };
                        kbd.Child = new TextBlock
                        {
                            Text = key[0],
                            FontSize = 12,
                            FontFamily = new FontFamily("Consolas"),
                            Foreground = (Brush)FindResource("TextBrush"),
                            FlowDirection = FlowDirection.LeftToRight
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
                                FontSize = 13,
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
            Clipboard.SetText("socks5://127.0.0.1:" + AppState.Current.Settings.SocksPort);
        }

        // Topic-body link rows keep their Copy button (only the
        // bottom support section uses About-style link rows).
        private void CopyLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string url)
            {
                Clipboard.SetText(url);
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
                    // Opening a browser must never crash the page; the
                    // address stays visible in the row subtitle.
                }
            }
        }
    }
}
