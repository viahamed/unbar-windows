# Unbar for Windows

**Unbar 1.0.6 for Windows** — the graphical Windows version of
[Unbar](https://github.com/viahamed/unbar), the DNS-tunnel client based on
[Soar](https://github.com/getlantern/soar), by **Break The Barriers**.
Built for total blackouts, when DNS is the only way out.

> **1.0.6-beta2 is a draft prerelease for testing, not the final
> release.** The latest published release is still 1.0.5. Beta asset
> names and SHA-256 checksums are listed only in the draft prerelease
> notes; final 1.0.6 checksums are **TBD** and will be published with
> the final release.

Website: [unbar.cc](https://unbar.cc) · Android/iOS:
[viahamed/unbar](https://github.com/viahamed/unbar) · Server:
[viahamed/unbar-server](https://github.com/viahamed/unbar-server)

## Download

Get the latest published release from the
[Releases page](https://github.com/viahamed/unbar-windows/releases).
The 1.0.6-beta2 draft prerelease provides distinctly named test assets
(`Unbar-Setup-1.0.6-beta2.exe` and `unbar-windows-1.0.6-beta2.zip`).
When final 1.0.6 is published it will provide:

- **`Unbar-Setup-1.0.6.exe`** — one installer for every supported Windows
  and architecture (see below). Final SHA-256: TBD.
- **`unbar-windows-1.0.6.zip`** — portable version; keep all files
  together in one folder, the UI starts the core next to it.
  Final SHA-256: TBD.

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
  Your settings and servers under `%APPDATA%\Unbar` are kept.

## Connection modes: VPN and Proxy

Choose the mode on Home (VPN blue, Proxy orange, like Android). The two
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
  tunneled; the status tag says "Proxy ready" honestly — never
  "Protected".

Iran **geo-bypass** and the custom bypass list behave the same in both
modes: those destinations go direct (your real IP is visible to them)
while the rest is tunneled.

**Honest limit:** the DNS tunnel carries TCP and DNS. General UDP is
not carried, so live voice calls, most games and QUIC/HTTP3 do not work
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
  measures cancels the pick. **Auto-switch** (on by default) moves
  the session to another healthy server after about 45 seconds
  without a signed answer, without changing your selected server.
- **Network test** that checks your connection step by step and suggests
  settings.
- Iran **geo-bypass** plus a custom bypass list, identical in VPN and
  Proxy modes; optional download/upload bandwidth caps for tunneled
  traffic.
- Local proxy with optional username/password (on by default), optional
  **LAN sharing** for other devices on your network, one-click
  **Telegram proxy** setup (including a QR code for your phone).
- Live status cards (speed, latency, streams, resolvers), connection
  history, logs with export.
- Persian and English UI, light and dark themes, full in-app
  **Help & Guide**.
- Tray icon with optional speed tooltip; closing the window keeps the
  connection running in the tray.
- Update check (check-only; nothing is downloaded automatically).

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
in `third_party/NOTICES.md` and shipped in the package's `licenses/`
folder.

## Layout

```
core/                 Go core (DNS tunnel + SOCKS5 + HTTP proxy + control API)
core/cmd/unbar-vpn-service/  Limited VPN service (Wintun, routes, DNS, kill switch)
third_party/soar/     Vendored Soar v0.2.6 with Unbar's local patches
third_party/NOTICES.md  hev-socks5-tunnel / Wintun versions, hashes, licenses
windows/UnbarWindows/ C# / .NET Framework 4.8 WPF UI
installer/            Inno Setup script
```

## License

[GPL-3.0](LICENSE), same as the main Unbar repository. Bundled
third-party components keep their own licenses; see
`third_party/NOTICES.md`.

---

# آنبار برای ویندوز

**آنبار 1.0.6 برای ویندوز** — نسخهٔ گرافیکی ویندوزِ
[آنبار](https://github.com/viahamed/unbar)، کلاینت تونل DNS بر پایهٔ
Soar، از **Break The Barriers**. ساخته‌شده برای قطعی کامل اینترنت، وقتی
DNS تنها راه خروج است.

> **نسخهٔ 1.0.6-beta2 یک پیش‌انتشار draft برای تست است و نسخهٔ نهایی
> نیست.** آخرین نسخهٔ منتشرشده هنوز 1.0.5 است. نام فایل‌ها و هش
> SHA-256 نسخهٔ بتا فقط در توضیحات همان draft آمده است؛ هش نسخهٔ نهایی
> 1.0.6 هنوز **TBD** است و همراه انتشار نهایی اعلام می‌شود.

وب‌سایت: [unbar.cc](https://unbar.cc)

## دانلود

آخرین نسخهٔ منتشرشده را از صفحهٔ
[Releases](https://github.com/viahamed/unbar-windows/releases) بگیرید.
پیش‌انتشار draft نسخهٔ 1.0.6-beta2 فایل‌های تستی با نام جدا دارد
(`Unbar-Setup-1.0.6-beta2.exe` و `unbar-windows-1.0.6-beta2.zip`).
وقتی نسخهٔ نهایی 1.0.6 منتشر شود، این فایل‌ها را خواهد داشت:

- **`Unbar-Setup-1.0.6.exe`** — یک نصب‌کننده برای همهٔ ویندوزها و
  معماری‌های پشتیبانی‌شده. هش نهایی SHA-256: TBD
- **`unbar-windows-1.0.6.zip`** — نسخهٔ قابل‌حمل؛ همهٔ فایل‌ها باید کنار
  هم در یک پوشه بمانند. هش نهایی SHA-256: TBD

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
  تنظیمات و سرورهایتان در `%APPDATA%\Unbar` می‌مانند.

## حالت‌های اتصال: VPN و پراکسی

حالت را در خانه انتخاب کنید (VPN آبی، پراکسی نارنجی، مثل اندروید). دو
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
  برنامه‌هایی که روی پراکسی تنظیم شده‌اند از تونل رد می‌شوند؛ برچسب
  وضعیت هم صادقانه «Proxy ready» است، نه «محافظت‌شده».

**عبور مستقیم ایران** و فهرست عبور سفارشی در هر دو حالت یکسان کار
می‌کنند: آن مقصدها مستقیم می‌روند (IP واقعی شما برایشان دیده می‌شود)
و بقیه از تونل می‌گذرند.

**محدودیت صادقانه:** تونل DNS، TCP و DNS را حمل می‌کند. UDP عمومی حمل
نمی‌شود، پس تماس زنده، بیشتر بازی‌ها و QUIC/HTTP3 در هیچ‌کدام از دو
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
- انتخاب **سریع‌ترین** سرور با اندازه‌گیری واقعی تأخیر و تعویض خودکار
  اختیاری.
- **تست شبکه** گام‌به‌گام با پیشنهاد تنظیمات مناسب.
- **دور زدن جغرافیایی ایران** و فهرست عبور سفارشی، یکسان در حالت VPN و
  پراکسی؛ سقف اختیاری سرعت دانلود و آپلود برای ترافیک تونل.
- پراکسی محلی با نام کاربری و رمز اختیاری (پیش‌فرض روشن)، اشتراک روی
  **شبکهٔ محلی (LAN)** و تنظیم **پراکسی تلگرام** با یک کلیک، همراه کد
  QR برای گوشی.
- کارت‌های وضعیت زنده (سرعت، تأخیر، استریم‌ها، ریزالورها)، تاریخچهٔ
  اتصال و لاگ با امکان خروجی گرفتن.
- رابط فارسی و انگلیسی، تم روشن و تیره و **راهنمای کامل** داخل برنامه.
- آیکون تری با نمایش سرعت هنگام نگه‌داشتن نشانگر؛ بستن پنجره اتصال را
  در تری نگه می‌دارد.
- بررسی به‌روزرسانی (فقط بررسی؛ چیزی خودکار دانلود نمی‌شود).

## لایسنس

[GPL-3.0](LICENSE)، مثل مخزن اصلی آنبار. اجزای شخص ثالث همراه برنامه
لایسنس خودشان را دارند؛ ببینید `third_party/NOTICES.md`.
