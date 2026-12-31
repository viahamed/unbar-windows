# Unbar for Windows

**Unbar 1.1.1 for Windows** — the graphical Windows version of
[Unbar](https://github.com/viahamed/unbar), the DNS-tunnel client based on
[Soar](https://github.com/getlantern/soar), by **Break The Barriers**.
Built for total blackouts, when DNS is the only way out.

> **Unbar 1.1.1 for Windows is the final public release.** It brings
> the Windows app in line with Android 1.1.1, including Psiphon
> inside the Unbar tunnel, with full VPN mode (all-users
> installation) beside the local Proxy mode.
> The interface uses embedded Inter for English/Latin text and digits
> and embedded Vazirmatn for Persian/Arabic script.
> SHA-256 checksums are in the release notes and in
> `SHA256SUMS-1.1.1.txt` on the release page.

Website: [unbar.cc](https://unbar.cc) · Android:
[viahamed/unbar](https://github.com/viahamed/unbar) · iOS:
[viahamed/unbar-ios](https://github.com/viahamed/unbar-ios) · Linux dashboard:
[viahamed/Unbar-dashboard](https://github.com/viahamed/Unbar-dashboard) · Server:
[viahamed/unbar-server](https://github.com/viahamed/unbar-server)

## Download

Get **Unbar 1.1.1** from the
[release page](https://github.com/viahamed/unbar-windows/releases/tag/v1.1.1):

- [**`Unbar-Setup-1.1.1.exe`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/Unbar-Setup-1.1.1.exe)
  — one installer for every supported Windows and architecture (see
  below). Choose the all-users installation for VPN mode; a per-user
  installation stays Proxy-only.
- [**`unbar-windows-1.1.1.zip`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/unbar-windows-1.1.1.zip)
  — portable Proxy-only version; keep all files together in one folder,
  the UI starts the core next to it.
- [**`SHA256SUMS-1.1.1.txt`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/SHA256SUMS-1.1.1.txt)
  — SHA-256 checksums for both files.

Sizes and SHA-256: `Unbar-Setup-1.1.1.exe` 22,516,046 bytes,
`79499cfab58282227a0faa955d42d5c8205172ea07618677fe3f3671dd6393c6`;
`unbar-windows-1.1.1.zip` 35,320,675 bytes,
`af56973c2a0142de151dbe99c6867398ff2ac1df713310a76f3f4080a42b5291`.

The installer and the app are not code-signed yet, so Windows SmartScreen
may show "Windows protected your PC". Choose **More info → Run anyway**.
(The bundled `wintun.dll` is the exception: it is the official signed
build from WireGuard LLC, shipped unmodified.)

## Supported Windows

- Windows **7 SP1 / 8.1 / 10 / 11** (plain Windows 8 must be upgraded to
  8.1 first).
- **x64, x86 (32-bit) and ARM64** — a single installer contains all three
  cores, VPN services and VPN bridges, and the app picks the native ones
  automatically. On ARM64 the UI runs under x86 emulation while the core
  and service are native ARM64.
- Requires **.NET Framework 4.8** (already present on up-to-date Windows
  10/11; the installer explains and links to Microsoft if it is missing).

## Install modes and VPN availability

The installer asks whether to install only for the current user (default,
no administrator rights) or for all users (`Program Files`, UAC prompt).
An upgrade keeps the mode of the existing installation. Settings and the
autostart entry stay per user either way.

- **All-users install in Program Files** registers the limited
  **Unbar VPN Service** (`UnbarVpnService`, LocalSystem, automatic
  start). This is what makes **VPN mode** available. The UI itself still
  runs without administrator rights and does not ask for UAC on every
  connect; the service only creates the Wintun adapter, routes, DNS and
  kill-switch rules when the UI asks over its named pipe.
- **Per-user install and the portable zip are Proxy-only.** The service
  files are present in the folder but are never registered or started,
  so VPN mode stays unavailable until an all-users Program Files install
  provides the service. The same applies to an all-users install into a
  custom folder outside Program Files: a system service must not run
  from a folder standard users can write to, so the installer warns and
  registers nothing.
- Uninstalling an all-users copy stops the service, clears its
  kill-switch rules, routes and DNS changes, and deletes the service.
  Uninstalling removes everything: settings, servers, subscriptions,
  history, logs, the Unbar data folders and the autostart entry,
  after restoring the previous Windows system proxy.
- If an old or broken copy will not uninstall, use the standalone
  complete uninstaller in
  [`installer/Unbar-Uninstaller.bat`](installer/Unbar-Uninstaller.bat)
  (with `Unbar-Uninstaller.ps1` beside it). It works for every
  version: it restores the system proxy, stops and deletes the
  service and all Unbar processes, then removes install and data
  folders for every user, shortcuts, autostart and Apps & features
  registry entries and firewall rules — only Unbar's own files.

## Connection modes: VPN and Proxy

Choose the mode in the sidebar or from the tray menu (VPN blue, Proxy
orange, like Android). The two
modes are never active together; switching while connected stops the
current mode and starts the other with the same server, and if switching
fails Unbar stays disconnected rather than silently falling back to a
direct connection.

- **VPN mode** sends the computer's TCP traffic and DNS through the
  tunnel, including apps that have no SOCKS5 or HTTP setting. IPv4 and
  IPv6 are both captured (dual-stack); if the server has no IPv6 exit,
  IPv6 stays blocked inside the tunnel and apps fall back to IPv4
  instead of leaking directly. The status tag says "Protected" only
  after the tunnel is authenticated and the Wintun adapter, routes, DNS
  and kill switch have been verified.
  - **Kill switch**: if the tunnel or service fails, Windows Filtering
    Platform rules keep traffic from leaking outside the tunnel until
    you disconnect or reconnect.
  - **Local network direct**: printers, file shares and other LAN
    devices can stay reachable outside the tunnel; this is shown
    clearly in Settings, because LAN traffic is not tunneled.
- **Proxy mode** exposes a local **SOCKS5** proxy (`127.0.0.1:1080`) and
  an **HTTP** proxy (`127.0.0.1:8080`) and can set the Windows system
  proxy for apps that use it. Only apps configured to use the proxy are
  tunneled; "Protected" means the tunnel to the server is
  authenticated and answering, and "Proxy ready" beside it means
  the local proxy is answering.

Iran **geo-bypass** and the custom bypass list behave the same in both
modes: those destinations go direct (your real IP is visible to them)
while the rest is tunneled.

**Honest limit:** the DNS tunnel carries TCP and DNS. General UDP is
not carried, so most games and QUIC/HTTP3 do not work
through the tunnel in either mode; other UDP is blocked so apps can
fall back to TCP where they support it.

## Features

- DNS tunnel through a large pool of resolvers, with a three-stage
  **resolver scan** that finds working resolvers on your network.
- Servers and **multiple subscriptions** with auto-update; subscription
  refresh goes through the tunnel while connected. Inside **Add**,
  servers can also be added **manually** with an optional name, the
  zone and the server public key (Base64, exactly 32 bytes; the
  fingerprint is shown for checking and a duplicate zone+key is
  rejected), with a connection
  test.
- **Fastest** (off by default) tests every server on every manual
  connect and uses the fastest reachable one; turning it off while it
  measures cancels the pick. **Auto switch** (off by default) moves
  the session to another healthy server after about 45 seconds
  without a signed answer, without changing your selected server.
- **Network test** that checks your connection step by step and suggests
  settings.
- Iran **geo-bypass** plus a custom bypass list, identical in VPN and
  Proxy modes; optional download/upload bandwidth caps for tunneled
  traffic.
- Local proxy with optional username/password (on by default), optional
  **LAN sharing** for other devices on your network (in Proxy mode and
  in VPN mode), with a **Device connection QR** window whose Telegram,
  SOCKS5 and Manual tabs set up the other device.
- Live status cards (speed, latency, streams, resolvers), connection
  history, logs with export.
- Persian and English UI, light and dark themes, full in-app
  **Help & Guide**.
- Tray icon with optional speed tooltip; closing the window keeps the
  connection running in the tray.
- Update check (check-only; nothing is downloaded automatically).

## New in 1.1.1

1.1.1 is an accessibility update, in line with Android 1.1.1:

- Full Narrator support: buttons, switches and cards are read out
  with their names and states, and connection, scan and error
  changes are announced.
- A fourth theme, **High contrast**: a light theme with white
  surfaces, black text and outlined cards, for easier reading.
  Custom colours are set aside while it is on.
- Psiphon's default exit is now called **Fastest**, and the blue
  and orange are exactly the logo colours in both themes.
- The sidebar turns see-through while you scroll and comes back a
  moment after you stop.
- Uninstall no longer fails with a runtime error, and it stops
  safely instead of removing Unbar while another Windows user's
  system proxy still points at it.
- The Soar core is updated to **v0.2.7**. The tray menu is now a
  status card with the two-layer logo and direct VPN/Proxy choice,
  every Unbar and Break The Barriers logo is vector-sharp, switches
  sit at the end of their row like Android, and the guide follows
  the app order.

## New in 1.1.0

This version brings the Windows app to Android 1.1.0 parity:

- **Psiphon inside Unbar**, off by default: traffic exits from Auto
  (fastest), the default, or the country you pick, chained inside
  the Unbar tunnel, so your operator still sees only DNS. The
  country list updates automatically; a country with no usable
  server is hidden until it gets one, and a chosen country that
  disappears returns to Auto. Until Psiphon connects, traffic is
  held and does not go out without it, and the Home card shows
  Psiphon's exit IP and country only once it is connected. The
  switch and country also sit on Home; hide them with Show on Home
  in Settings.
- Settings follow the Android order: Connection, Resolvers,
  Psiphon, Routing, Protection, Local proxy, Share connection,
  Bandwidth, Appearance/language, Backup, System/diagnostics. The
  guide follows the same order.
- The resolver scan keeps the best **96** verified resolvers in the
  saved pool (the box lists the best 24 and counts the rest), and
  the saved box stays open after a scan in every mode.
- Log Copy and Export are **scrubbed**: links, passwords and tokens
  are removed before anything leaves the app.
- Colour and press feedback match Android 1.1.0: every switch uses
  the main colour, manual choices use the accent, Scan and Stop
  differ only in their word, chips are 8px rectangles, dialogs are
  compact, and chips, switches and buttons spring on press.

## New in 1.0.8

This release brings the Windows app to Android 1.0.8 parity:

- Connect uses the resolver settings (Built-in / Custom / Import, and a
  new **Network** mode that uses only the current network's DNS) in VPN
  and Proxy mode alike, and hands the saved resolver pools to the core.
- Geo bypass, the custom bypass list, bandwidth caps and diagnostic
  logging apply **live**, without reconnecting.
- **Fastest** and **Auto switch** are independent and both off on a new
  install (existing settings keep their values); with Auto switch on, a
  connect that fails also moves on to the next saved server.
- Iran geo bypass is **on by default on a new install**, like Android;
  an existing install keeps it off until you turn it on. Diagnostic logs
  are off by default.
- Android-format **backup and restore**, "Add this server / subscription?"
  confirmation with key fingerprints, **custom colours**, DNS answer size
  Auto / 512 / 1232, Auto MTU, usage counted from every DNS byte, and a
  three-step scan progress on Home.
- Subscriptions sit in one collapsible card and refresh through the
  tunnel (no direct fallback in VPN mode); the scan saves only the best
  24 verified resolvers, and Streams shows the active count out of 256.
- In Proxy mode, "Protected" beside "Proxy ready" shows the server
  tunnel is authenticated and answering. Uninstalling removes
  everything (settings, servers, subscriptions, history, logs and data
  folders) after restoring the previous Windows system proxy.

## Build from source

Go core and VPN service (sidecars):

```sh
cd core
# amd64/386 must use go-legacy-win7 so they start on Windows 7/8.1:
GOOS=windows GOARCH=amd64 go build -trimpath -o unbar-core.exe ./cmd/unbar-core
GOOS=windows GOARCH=amd64 go build -trimpath -o unbar-vpn-service.exe ./cmd/unbar-vpn-service
GOOS=windows GOARCH=386   go build -trimpath -o unbar-core-386.exe ./cmd/unbar-core
GOOS=windows GOARCH=386   go build -trimpath -o unbar-vpn-service-386.exe ./cmd/unbar-vpn-service
# ARM64 (Windows 10/11 only) uses stock Go:
GOOS=windows GOARCH=arm64 go build -trimpath -o unbar-core-arm64.exe ./cmd/unbar-core
GOOS=windows GOARCH=arm64 go build -trimpath -o unbar-vpn-service-arm64.exe ./cmd/unbar-vpn-service
go test ./...
```

WPF UI: open `windows/UnbarWindows/UnbarWindows.csproj` in Visual Studio
(.NET Framework 4.8) and copy the core executables next to the built
`UnbarWindows.exe`. The UI talks to the core over a local HTTP/JSON control
API on `127.0.0.1` with a per-run token; see `windows/control-api.md`.
VPN mode additionally needs `hev-socks5-tunnel.exe` and `wintun.dll` for
your architecture under `vpn\amd64`, `vpn\386` or `vpn\arm64`, and the
service registered from a Program Files install (see above).

CI (`.github/workflows/build-windows.yml`) builds the UI, all three cores
and services, hev-socks5-tunnel 2.21.0 from its pinned, hash-verified
source (MSVC + Clang + GNU make, like upstream), the official signed
Wintun 0.14.1 DLLs (hash- and signature-verified, unmodified), the
portable zip and the Inno Setup installer (`installer/unbar.iss`) on
every `v*` tag. Third-party versions, hashes and licenses are recorded
in [`third_party/NOTICES.md`](https://github.com/viahamed/unbar-windows/blob/v1.1.1/third_party/NOTICES.md) and shipped in the package's `licenses/`
folder.

## Layout

```
core/                 Go core (DNS tunnel + SOCKS5 + HTTP proxy + control API)
core/cmd/unbar-vpn-service/  Limited VPN service (Wintun, routes, DNS, kill switch)
third_party/soar/     Vendored Soar v0.2.7 with Unbar's local patches
third_party/NOTICES.md  hev / Wintun / Inter / Vazirmatn versions, hashes, licenses
windows/UnbarWindows/ C# / .NET Framework 4.8 WPF UI
installer/            Inno Setup script
```

## License

[GPL-3.0](LICENSE), same as the main Unbar repository. "Unbar" and
"Break The Barriers" names and logos are trademarks of Break The Barriers.
Bundled
third-party components keep their own licenses; see
[`third_party/NOTICES.md`](https://github.com/viahamed/unbar-windows/blob/v1.1.1/third_party/NOTICES.md).

---

# آنبار برای ویندوز

**آنبار 1.1.1 برای ویندوز** — نسخهٔ گرافیکی ویندوزِ
[آنبار](https://github.com/viahamed/unbar)، کلاینت تونل DNS بر پایهٔ
Soar، از **Break The Barriers**. ساخته‌شده برای قطعی کامل اینترنت، وقتی
DNS تنها راه خروج است.

> **آنبار 1.1.1 برای ویندوز نسخهٔ نهایی و عمومی است.** برنامهٔ ویندوز
> هم‌سطح اندروید 1.1.1 شده، با سایفون داخل تونل آنبار و حالت VPN
> کامل (با نصب برای همهٔ کاربران) کنار حالت پراکسی محلی.
> هش‌های SHA-256 در توضیحات انتشار و فایل `SHA256SUMS-1.1.1.txt`
> در صفحهٔ انتشار آمده‌اند.

وب‌سایت: [unbar.cc](https://unbar.cc)

## دانلود

**آنبار 1.1.1** را از
[صفحهٔ انتشار](https://github.com/viahamed/unbar-windows/releases/tag/v1.1.1)
بگیرید:

- [**`Unbar-Setup-1.1.1.exe`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/Unbar-Setup-1.1.1.exe)
  — یک نصب‌کننده برای همهٔ ویندوزها و معماری‌های پشتیبانی‌شده. برای
  حالت VPN نصب برای همهٔ کاربران را انتخاب کنید؛ نصب فقط برای یک
  کاربر فقط پراکسی است.
- [**`unbar-windows-1.1.1.zip`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/unbar-windows-1.1.1.zip)
  — نسخهٔ قابل‌حمل و فقط پراکسی؛ همهٔ فایل‌ها باید کنار هم در یک
  پوشه بمانند.
- [**`SHA256SUMS-1.1.1.txt`**](https://github.com/viahamed/unbar-windows/releases/download/v1.1.1/SHA256SUMS-1.1.1.txt)
  — هش SHA-256 هر دو فایل.

حجم و SHA-256: ‏`Unbar-Setup-1.1.1.exe` ‏22,516,046 بایت،
`79499cfab58282227a0faa955d42d5c8205172ea07618677fe3f3671dd6393c6`؛
`unbar-windows-1.1.1.zip` ‏35,320,675 بایت،
`af56973c2a0142de151dbe99c6867398ff2ac1df713310a76f3f4080a42b5291`.

نصب‌کننده و برنامه هنوز امضای دیجیتال ندارند، پس ممکن است SmartScreen
ویندوز هشدار نشان دهد؛ از **More info** گزینهٔ **Run anyway** را بزنید.
(تنها استثنا `wintun.dll` همراه برنامه است که نسخهٔ رسمی امضاشدهٔ
WireGuard LLC است و بدون تغییر عرضه می‌شود.)

## ویندوزهای پشتیبانی‌شده

- ویندوز **7 SP1 / 8.1 / 10 / 11** (ویندوز ۸ معمولی باید اول به ۸.۱
  ارتقا یابد).
- **۶۴بیتی، ۳۲بیتی و ARM64** — یک نصب‌کننده هر سه هسته، سرویس VPN و پل
  VPN را دارد و برنامه خودش نسخهٔ درست را انتخاب می‌کند.
- نیازمند **.NET Framework 4.8** است؛ اگر نباشد نصب‌کننده راهنمایی
  می‌کند و لینک دانلود مایکروسافت را می‌دهد.

## حالت نصب و دسترسی به VPN

هنگام نصب می‌توانید انتخاب کنید فقط برای کاربر فعلی نصب شود (پیش‌فرض،
بدون دسترسی مدیر) یا برای همهٔ کاربران در Program Files (با تأیید UAC).
ارتقا حالت نصب موجود را حفظ می‌کند. تنظیمات و اجرای خودکار در هر دو
حالت برای هر کاربر جداست.

- **نصب برای همهٔ کاربران در Program Files** سرویس محدود
  **Unbar VPN Service** را ثبت می‌کند؛ همین سرویس است که **حالت VPN** را
  ممکن می‌کند. خود رابط کاربری بدون دسترسی مدیر اجرا می‌شود و در هر
  اتصال UAC نمی‌خواهد؛ سرویس فقط وقتی رابط کاربری از راه named pipe
  بخواهد، آداپتور Wintun، مسیرها، DNS و قواعد kill switch را می‌سازد.
- **نصب فقط برای یک کاربر و نسخهٔ قابل‌حمل فقط پراکسی‌اند.** فایل‌های
  سرویس در پوشه هستند ولی هرگز ثبت یا اجرا نمی‌شوند، پس حالت VPN تا
  وقتی نصب برای همهٔ کاربران در Program Files سرویس را فراهم نکند
  در دسترس نیست. همین حکم برای نصب برای همهٔ کاربران در پوشه‌ای بیرون
  از Program Files هم هست: سرویس سیستمی نباید از پوشه‌ای اجرا شود که
  کاربران عادی می‌توانند در آن بنویسند، پس نصب‌کننده هشدار می‌دهد و
  چیزی ثبت نمی‌کند.
- حذف نصب نسخهٔ همهٔ کاربران، سرویس را متوقف می‌کند، قواعد kill
  switch، مسیرها و تغییرهای DNS را پاک می‌کند و سرویس را حذف می‌کند.
  حذف نصب همه‌چیز را پاک می‌کند: تنظیمات، سرورها، اشتراک‌ها، تاریخچه،
  لاگ‌ها، پوشه‌های دادهٔ آنبار و ورودی اجرای خودکار، بعد از برگرداندن
  پراکسی سیستمی قبلی ویندوز.
- اگر نسخهٔ قدیمی یا خرابی حذف نصب نمی‌شود، از حذف‌کنندهٔ کامل مستقل
  در [`installer/Unbar-Uninstaller.bat`](installer/Unbar-Uninstaller.bat)
  استفاده کنید (`Unbar-Uninstaller.ps1` باید کنارش باشد). برای همهٔ
  نسخه‌ها کار می‌کند: پراکسی سیستمی را برمی‌گرداند، سرویس و همهٔ
  فرایندهای آنبار را متوقف و حذف می‌کند و بعد پوشه‌های نصب و دادهٔ
  همهٔ کاربران، میانبرها، ورودی اجرای خودکار و Apps & features و
  قواعد فایروال را پاک می‌کند؛ فقط فایل‌های خود آنبار.

## حالت‌های اتصال: VPN و پراکسی

حالت را در نوار کناری یا منوی تری انتخاب کنید (VPN آبی، پراکسی نارنجی،
مثل اندروید). دو
حالت هرگز هم‌زمان فعال نیستند؛ تعویض حالت هنگام اتصال، حالت فعلی را
متوقف و حالت دیگر را با همان سرور شروع می‌کند و اگر تعویض ناموفق باشد
آنبار قطع می‌ماند و بی‌صدا به اتصال مستقیم برنمی‌گردد.

- **حالت VPN** ترافیک TCP و DNS رایانه را از تونل رد می‌کند، از جمله
  برنامه‌هایی که تنظیم SOCKS5 یا HTTP ندارند. IPv4 و IPv6 هر دو گرفته
  می‌شوند؛ اگر سرور خروجی IPv6 نداشته باشد، IPv6 داخل تونل بسته
  می‌ماند و برنامه‌ها به IPv4 برمی‌گردند و مستقیم نشت نمی‌کنند. برچسب
  وضعیت فقط بعد از احراز تونل و بررسی آداپتور Wintun، مسیرها، DNS و
  kill switch «محافظت‌شده» می‌گوید.
  - **Kill switch**: اگر تونل یا سرویس خراب شود، قواعد Windows
    Filtering Platform نمی‌گذارند ترافیک بیرون از تونل نشت کند تا
    وقتی قطع کنید یا دوباره وصل شوید.
  - **شبکهٔ محلی مستقیم**: چاپگر، اشتراک فایل و دستگاه‌های دیگر شبکهٔ
    محلی می‌توانند بیرون از تونل در دسترس بمانند؛ این در تنظیمات روشن
    نشان داده می‌شود، چون ترافیک شبکهٔ محلی از تونل نمی‌گذرد.
- **حالت پراکسی** یک پراکسی **SOCKS5** و یک پراکسی **HTTP** روی سیستم
  شما می‌سازد و می‌تواند پراکسی سیستم ویندوز را هم تنظیم کند. فقط
  برنامه‌هایی که روی پراکسی تنظیم شده‌اند از تونل رد می‌شوند؛
  «محافظت‌شده» یعنی تونل تا سرور احراز شده و جواب می‌دهد و «پراکسی
  آماده» کنار آن یعنی پراکسی محلی جواب می‌دهد.

**عبور مستقیم ایران** و فهرست عبور سفارشی در هر دو حالت یکسان کار
می‌کنند: آن مقصدها مستقیم می‌روند (IP واقعی شما برایشان دیده می‌شود)
و بقیه از تونل می‌گذرند.

**محدودیت صادقانه:** تونل DNS، TCP و DNS را حمل می‌کند. UDP عمومی حمل
نمی‌شود، پس بیشتر بازی‌ها و QUIC/HTTP3 در هیچ‌کدام از دو
حالت از تونل کار نمی‌کنند؛ UDP دیگر بسته می‌شود تا برنامه‌ها در صورت
پشتیبانی به TCP برگردند.

## امکانات

- تونل DNS با مجموعهٔ بزرگی از ریزالورها و **اسکن ریزالور** سه‌مرحله‌ای
  برای پیدا کردن ریزالورهای سالم روی شبکهٔ شما.
- سرورها و **اشتراک‌های متعدد** با به‌روزرسانی خودکار؛ تازه‌سازی اشتراک
  هنگام اتصال از داخل تونل انجام می‌شود. سرور را می‌توان **دستی** هم
  افزود: نام اختیاری، زون و کلید عمومی سرور (Base64 دقیقاً ۳۲ بایتی؛
  اثر انگشت برای بررسی نشان داده می‌شود و زون و کلید تکراری رد
  می‌شود)، همراه تست اتصال.
- **Fastest** در هر اتصال دستی همهٔ سرورها را تازه می‌سنجد و
  سریع‌ترین سرور در دسترس را انتخاب می‌کند؛ خاموش‌کردنش وسط سنجش
  انتخاب را لغو می‌کند. **Auto-switch** هنگام سکوت سرور فقط سرور
  نشست جاری را عوض می‌کند و سرور انتخابی شما را تغییر نمی‌دهد.
- **تست شبکه** گام‌به‌گام با پیشنهاد تنظیمات مناسب.
- **دور زدن جغرافیایی ایران** و فهرست عبور سفارشی، یکسان در حالت VPN و
  پراکسی؛ سقف اختیاری سرعت دانلود و آپلود برای ترافیک تونل.
- پراکسی محلی با نام کاربری و رمز اختیاری (پیش‌فرض روشن)، اشتراک روی
  **شبکهٔ محلی (LAN)** (در حالت پراکسی و VPN) و پنجرهٔ **QR اتصال دستگاه** با
  زبانه‌های تلگرام، SOCKS5 و دستی برای تنظیم دستگاه دیگر.
- کارت‌های وضعیت زنده (سرعت، تأخیر، استریم‌ها، ریزالورها)، تاریخچهٔ
  اتصال و لاگ با امکان خروجی گرفتن.
- رابط فارسی و انگلیسی، تم روشن و تیره و **راهنمای کامل** داخل برنامه.
- آیکون تری با نمایش سرعت هنگام نگه‌داشتن نشانگر؛ بستن پنجره اتصال را
  در تری نگه می‌دارد.
- بررسی به‌روزرسانی (فقط بررسی؛ چیزی خودکار دانلود نمی‌شود).

## تازه‌های 1.1.1

۱٫۱٫۱ یک به‌روزرسانی دسترس‌پذیری است، هم‌سطح اندروید 1.1.1:

- پشتیبانی کامل Narrator: دکمه‌ها، سوییچ‌ها و کارت‌ها با نام و
  وضعیتشان خوانده می‌شوند و تغییر اتصال، اسکن و خطا اعلام می‌شود.
- پوستهٔ چهارم، **کنتراست بالا**: پوسته‌ای روشن با سطح سفید، متن
  مشکی و کارت‌های دورخط‌دار تا خواندن آسان‌تر شود. رنگ‌های
  سفارشی در این پوسته کنار گذاشته می‌شوند.
- خروجی پیش‌فرض سایفون حالا **سریع‌ترین** نام دارد و آبی و
  نارنجی در هر دو پوسته دقیقاً رنگ‌های لوگو هستند.
- نوار کناری هنگام اسکرول نیمه‌شفاف می‌شود و کمی بعد از توقف
  دوباره کامل برمی‌گردد.
- حذف نصب دیگر با خطای runtime متوقف نمی‌شود و اگر پراکسی سیستمی
  کاربر دیگری هنوز به آنبار اشاره کند، امن متوقف می‌شود و چیزی را
  حذف نمی‌کند.
- هستهٔ Soar به **v0.2.7** به‌روز شد. منوی تری حالا کارت وضعیت با
  لوگوی دولایه و انتخاب مستقیم VPN/پراکسی است، همهٔ لوگوهای آنبار و
  Break The Barriers برداری و تیزند، سوییچ‌ها مثل اندروید در انتهای
  ردیف‌اند و راهنما به ترتیب خود برنامه است.

## تازه‌های 1.1.0

این نسخه برنامهٔ ویندوز را هم‌سطح اندروید 1.1.0 می‌کند:

- **سایفون داخل آنبار**، پیش‌فرض خاموش: ترافیک از خودکار
  (سریع‌ترین) که پیش‌فرض است، یا کشوری که انتخاب می‌کنید بیرون
  می‌رود و خود سایفون فقط از داخل تونل آنبار وصل می‌شود، پس
  اپراتور همچنان فقط DNS می‌بیند. لیست کشورها خودکار به‌روز
  می‌شود؛ کشوری که سرور قابل استفاده ندارد پنهان می‌ماند تا وقتی
  سرور بگیرد و اگر کشور انتخابی از لیست حذف شود، سایفون به خودکار
  برمی‌گردد. تا سایفون وصل نشود، ترافیک نگه داشته می‌شود و بدون
  آن بیرون نمی‌رود و کارت صفحهٔ اصلی آی‌پی و کشور خروجی سایفون را
  فقط بعد از اتصالش نشان می‌دهد. سوییچ و کشور در صفحهٔ اصلی هم
  هستند؛ با «نمایش در صفحهٔ اصلی» در تنظیمات پنهانشان کنید.
- تنظیمات به ترتیب اندروید است: اتصال، ریزالورها، سایفون،
  مسیریابی، محافظت، پراکسی محلی، اشتراک اتصال، پهنای باند، ظاهر و
  زبان، پشتیبان‌گیری، سیستم و عیب‌یابی. راهنما هم همین ترتیب را
  دارد.
- اسکن ریزالور بهترین **۹۶** ریزالور تأییدشده را در مجموعهٔ
  ذخیره‌شده نگه می‌دارد (کادر ۲۴ تای برتر را فهرست می‌کند و بقیه
  را می‌شمارد) و کادر ذخیره‌شده بعد از اسکن در همهٔ حالت‌ها باز
  می‌ماند.
- «کپی» و «خروجی گرفتن» لاگ **پاک‌سازی** می‌شوند: لینک‌ها، رمزها و
  توکن‌ها پیش از خروج از برنامه حذف می‌شوند.
- رنگ‌ها و بازخورد فشردن هم‌سطح اندروید 1.1.0 است: همهٔ سوییچ‌ها
  رنگ اصلی‌اند، انتخاب‌های دستی رنگ تأکیدند، «اسکن» و «توقف» فقط
  در واژه فرق دارند، چیپ‌ها مستطیل ۸ پیکسلی‌اند، پنجره‌ها جمع‌وجورند
  و چیپ‌ها، سوییچ‌ها و دکمه‌ها هنگام فشردن فنری کوچک می‌شوند.

## تازه‌های 1.0.8

این نسخه برنامهٔ ویندوز را هم‌سطح اندروید 1.0.8 می‌کند:

- اتصال، در هر دو حالت VPN و پراکسی، از تنظیمات ریزالور استفاده می‌کند
  (داخلی / سفارشی / واردشده و حالت تازهٔ **شبکه** که فقط DNSهای شبکهٔ
  فعلی را به کار می‌برد) و مجموعه‌های ذخیره‌شده را به هسته می‌دهد.
- عبور جغرافیایی، فهرست عبور سفارشی، سقف پهنای باند و لاگ عیب‌یابی
  **بدون اتصال دوباره** اعمال می‌شوند.
- **سریع‌ترین** و **تعویض خودکار** مستقل‌اند و در نصب تازه هر دو
  خاموش‌اند (تنظیمات موجود حفظ می‌شوند)؛ با تعویض خودکار، اتصالی که
  ناموفق باشد هم به سرور ذخیره‌شدهٔ بعدی می‌رود.
- عبور مستقیم ایران مثل اندروید **در نصب تازه پیش‌فرض روشن** است؛ نصب
  موجود تا وقتی خودتان روشنش نکنید خاموش می‌ماند. لاگ عیب‌یابی پیش‌فرض
  خاموش است.
- **پشتیبان‌گیری و بازیابی** با قالب اندروید، تأیید «این سرور / اشتراک
  اضافه شود؟» با اثر انگشت کلید، **رنگ‌های سفارشی**، اندازهٔ پاسخ DNS
  خودکار / ۵۱۲ / ۱۲۳۲، MTU خودکار، شمارش مصرف از همهٔ بایت‌های DNS و
  پیشرفت سه‌مرحله‌ای اسکن در خانه.
- اشتراک‌ها داخل یک کارت کشویی‌اند و از راه تونل تازه می‌شوند (در VPN
  جایگزین مستقیم ندارند)؛ اسکن فقط بهترین ۲۴ ریزالور تأییدشده را ذخیره
  می‌کند و Streams شمار فعال از 256 را نشان می‌دهد.
- در حالت پراکسی، «محافظت‌شده» کنار «پراکسی آماده» وضعیت سرور را نشان
  می‌دهد. حذف نصب همه‌چیز را پاک می‌کند (تنظیمات، سرورها، اشتراک‌ها،
  تاریخچه، لاگ‌ها و پوشه‌های داده) بعد از برگرداندن پراکسی سیستمی قبلی
  ویندوز.

## لایسنس

[GPL-3.0](LICENSE)، مثل مخزن اصلی آنبار. نام‌ها و لوگوی «آنبار» و
«Break The Barriers» علامت تجاری‌اند. اجزای شخص ثالث همراه برنامه
لایسنس خودشان را دارند؛ ببینید `third_party/NOTICES.md`.
