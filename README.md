# Unbar for Windows

**Unbar 1.0.5 for Windows** — the graphical Windows version of
[Unbar](https://github.com/viahamed/unbar), the DNS-tunnel client based on
[Soar](https://github.com/getlantern/soar), by **Break The Barriers**.
Built for total blackouts, when DNS is the only way out.

Website: [unbar.cc](https://unbar.cc) · Android/iOS:
[viahamed/unbar](https://github.com/viahamed/unbar) · Server:
[viahamed/unbar-server](https://github.com/viahamed/unbar-server)

## Download

Get the latest release from the
[Releases page](https://github.com/viahamed/unbar-windows/releases):

- **`Unbar-Setup-1.0.5.exe`** — one installer for every supported Windows
  and architecture (see below).
- **`unbar-windows-1.0.5.zip`** — portable version; keep all files together
  in one folder, the UI starts the core next to it.

The installer and the app are not code-signed yet, so Windows SmartScreen
may show "Windows protected your PC". Choose **More info → Run anyway**.
SHA-256 checksums are published with each release.

## Supported Windows

- Windows **7 SP1 / 8.1 / 10 / 11** (plain Windows 8 must be upgraded to
  8.1 first).
- **x64, x86 (32-bit) and ARM64** — a single installer contains all three
  cores and the app picks the native one automatically. On ARM64 the UI
  runs under x86 emulation while the core is native ARM64.
- Requires **.NET Framework 4.8** (already present on up-to-date Windows
  10/11; the installer explains and links to Microsoft if it is missing).

The installer asks whether to install only for the current user (default,
no administrator rights) or for all users (`Program Files`, UAC prompt).
Settings and the autostart entry stay per user either way.

## What it is — and is not

Unbar for Windows is **proxy-only**. It exposes a local **SOCKS5** proxy
(`127.0.0.1:1080`) and an **HTTP** proxy (`127.0.0.1:8080`) and can set the
Windows system proxy for apps that use it. There is **no VPN mode and no
kill switch** on Windows; only apps configured to use the proxy are
tunneled. The status tag says "Proxy ready" honestly — never "Protected".

## Features

- DNS tunnel through a large pool of resolvers, with a three-stage
  **resolver scan** that finds working resolvers on your network.
- Servers and **multiple subscriptions** with auto-update; subscription
  refresh goes through the tunnel while connected.
- **Fastest** server selection with real latency probes and optional
  auto-switch.
- **Network test** that checks your connection step by step and suggests
  settings.
- Iran **geo-bypass**: Iranian sites can go direct while the rest is
  tunneled.
- Local proxy with optional username/password (on by default), optional
  **LAN sharing** for other devices on your network, one-click
  **Telegram proxy** setup (including a QR code for your phone).
- Live status cards (speed, latency, streams, resolvers), connection
  history, logs with export.
- Persian and English UI, light and dark themes, full in-app
  **Help & Guide**.
- Tray icon with optional speed tooltip; closing the window keeps the
  proxy running in the tray.
- Update check (check-only; nothing is downloaded automatically).

## Build from source

Go core (sidecar):

```sh
cd core
# amd64/386 must use go-legacy-win7 so they start on Windows 7/8.1:
GOOS=windows GOARCH=amd64 go build -trimpath -o unbar-core.exe ./cmd/unbar-core
GOOS=windows GOARCH=386   go build -trimpath -o unbar-core-386.exe ./cmd/unbar-core
# ARM64 (Windows 10/11 only) uses stock Go:
GOOS=windows GOARCH=arm64 go build -trimpath -o unbar-core-arm64.exe ./cmd/unbar-core
go test ./...
```

WPF UI: open `windows/UnbarWindows/UnbarWindows.csproj` in Visual Studio
(.NET Framework 4.8) and copy the core executables next to the built
`UnbarWindows.exe`. The UI talks to the core over a local HTTP/JSON control
API on `127.0.0.1` with a per-run token; see `windows/control-api.md`.

CI (`.github/workflows/build-windows.yml`) builds the UI, all three cores
and the Inno Setup installer (`installer/unbar.iss`) on every `v*` tag.

## Layout

```
core/                 Go core (DNS tunnel + SOCKS5 + HTTP proxy + control API)
third_party/soar/     Vendored Soar v0.2.6 with Unbar's local patches
windows/UnbarWindows/ C# / .NET Framework 4.8 WPF UI
installer/            Inno Setup script
```

## License

[GPL-3.0](LICENSE), same as the main Unbar repository.

---

# آنبار برای ویندوز

**آنبار 1.0.5 برای ویندوز** — نسخهٔ گرافیکی ویندوزِ
[آنبار](https://github.com/viahamed/unbar)، کلاینت تونل DNS بر پایهٔ
Soar، از **Break The Barriers**. ساخته‌شده برای قطعی کامل اینترنت، وقتی
DNS تنها راه خروج است.

وب‌سایت: [unbar.cc](https://unbar.cc)

## دانلود

آخرین نسخه را از صفحهٔ
[Releases](https://github.com/viahamed/unbar-windows/releases) بگیرید:

- **`Unbar-Setup-1.0.5.exe`** — یک نصب‌کننده برای همهٔ ویندوزها و
  معماری‌های پشتیبانی‌شده.
- **`unbar-windows-1.0.5.zip`** — نسخهٔ قابل‌حمل؛ همهٔ فایل‌ها باید کنار
  هم در یک پوشه بمانند.

نصب‌کننده و برنامه هنوز امضای دیجیتال ندارند، پس ممکن است SmartScreen
ویندوز هشدار نشان دهد؛ از **More info** گزینهٔ **Run anyway** را بزنید.
هش SHA-256 هر نسخه کنار همان نسخه منتشر می‌شود.

## ویندوزهای پشتیبانی‌شده

- ویندوز **7 SP1 / 8.1 / 10 / 11** (ویندوز ۸ معمولی باید اول به ۸.۱
  ارتقا یابد).
- **۶۴بیتی، ۳۲بیتی و ARM64** — یک نصب‌کننده هر سه هسته را دارد و برنامه
  خودش هستهٔ درست را انتخاب می‌کند.
- نیازمند **.NET Framework 4.8** است؛ اگر نباشد نصب‌کننده راهنمایی
  می‌کند و لینک دانلود مایکروسافت را می‌دهد.

هنگام نصب می‌توانید انتخاب کنید فقط برای کاربر فعلی نصب شود (پیش‌فرض،
بدون دسترسی مدیر) یا برای همهٔ کاربران در Program Files (با تأیید UAC).

## آنبار ویندوز چیست و چه نیست

آنبار ویندوز فقط **پراکسی** است: یک پراکسی **SOCKS5** و یک پراکسی
**HTTP** روی سیستم شما می‌سازد و می‌تواند پراکسی سیستم ویندوز را هم
تنظیم کند. روی ویندوز **حالت VPN و kill switch وجود ندارد**؛ فقط
برنامه‌هایی که روی پراکسی تنظیم شده‌اند از تونل رد می‌شوند. برچسب وضعیت
هم صادقانه «Proxy ready» است، نه «محافظت‌شده».

## امکانات

- تونل DNS با مجموعهٔ بزرگی از ریزالورها و **اسکن ریزالور** سه‌مرحله‌ای
  برای پیدا کردن ریزالورهای سالم روی شبکهٔ شما.
- سرورها و **اشتراک‌های متعدد** با به‌روزرسانی خودکار؛ تازه‌سازی اشتراک
  هنگام اتصال از داخل تونل انجام می‌شود.
- انتخاب **سریع‌ترین** سرور با اندازه‌گیری واقعی تأخیر و تعویض خودکار
  اختیاری.
- **تست شبکه** گام‌به‌گام با پیشنهاد تنظیمات مناسب.
- **دور زدن جغرافیایی ایران**: سایت‌های ایرانی می‌توانند مستقیم باز
  شوند و بقیه از تونل رد شوند.
- پراکسی محلی با نام کاربری و رمز اختیاری (پیش‌فرض روشن)، اشتراک روی
  **شبکهٔ محلی (LAN)** و تنظیم **پراکسی تلگرام** با یک کلیک، همراه کد
  QR برای گوشی.
- کارت‌های وضعیت زنده (سرعت، تأخیر، استریم‌ها، ریزالورها)، تاریخچهٔ
  اتصال و لاگ با امکان خروجی گرفتن.
- رابط فارسی و انگلیسی، تم روشن و تیره و **راهنمای کامل** داخل برنامه.
- آیکون تری با نمایش سرعت هنگام نگه‌داشتن نشانگر؛ بستن پنجره پراکسی را
  در تری نگه می‌دارد.
- بررسی به‌روزرسانی (فقط بررسی؛ چیزی خودکار دانلود نمی‌شود).

## لایسنس

[GPL-3.0](LICENSE)، مثل مخزن اصلی آنبار.
