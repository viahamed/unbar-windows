# Unbar for Windows — WPF app (1.0.6)

**Status: final 1.0.6.** This Linux VM has no .NET toolchain
(no `dotnet`, `mono`, `csc`, or `msbuild`), so WPF / .NET Framework 4.8
is compiled in GitHub Actions on Windows and must still be exercised on
real Windows for UI/runtime behaviour — see "How to build on Windows"
below.

## What this is

The Unbar for Windows 1.0.6 app: a 1000×650 WPF window
(.NET Framework 4.8, C# 7.3, no NuGet) that drives `unbar-core.exe`
(the Go sidecar, `core/cmd/unbar-core`) as a child process and exposes
two connection modes selected in the sidebar under the logo
("Connection mode"): **VPN** (blue; full-device hev-socks5-tunnel /
Wintun through the limited all-users `UnbarVpnService`, kill switch
and LAN-direct in Settings → VPN, dual-stack IPv4+IPv6, honest
"Protected" tag only after the service verifies adapter/routes/DNS)
and **Proxy** (orange; local SOCKS5 + HTTP, honest "Proxy ready"
tag, never "Protected"). Per-user and portable copies have no
service and stay Proxy-only. Closing the window hides to the
system tray (proxy stays on); real exit is only from the tray menu.

Fonts: embedded Inter 4.1 for English/Latin text and Latin digits and
embedded Vazirmatn 33.003 for Persian/Arabic script (both
Regular/Medium/SemiBold/Bold/ExtraBold, SIL OFL 1.1), including
dialogs and the tray menu; Segoe UI/Tahoma are glyph fallbacks only,
and monospace address/log fields keep Consolas.

Pages (sidebar): **Home** (status bar, proxy card, stat cards, resolver
scan, system-proxy + Telegram-proxy buttons), **Servers** (add/import/
subscription, Fastest + Auto-switch, test, edit, delete, export),
**Settings** (proxy, connection, resolvers, routing, appearance/system/
diagnostics, plus Network test, Logs, Paths and History sub-pages),
**Guide** (search, quick start, 21 help topics, support links) and
**About** (blue hero card with version chips, links, collapsible donate
card with copyable USDT/TON addresses, honest VPN/Proxy note, update
check).

It does:

- Spawns `unbar-core.exe` as a child process with a random 256-bit token
  passed via stdin (never on the command line), reads the `READY` line
  for the ephemeral control port, and talks to the control API
  (`windows/control-api.md`) with a Bearer token on all 9 `/v1/`
  endpoints. The core is assigned to a Job Object
  (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) so it dies when the UI dies;
  the core-side parent-PID watchdog is the second layer.
- Connect/Disconnect via the control API, a 1 s status poll, and the
  honest status pill (`DisplayStatus.cs`, a faithful port of Android
  `DisplayStatus.kt` — same thresholds, same hysteresis).
- A system-proxy button (WinINet, HTTP/HTTPS → 127.0.0.1:8080, local
  bypass) with dirty-flag restore on exit and on crash (S11).
- Single-instance mutex; close-to-tray (proxy stays on).
- Per-install random proxy username + password (DPAPI-stored, never
  empty, never in a link or an export) with an on/off toggle
  (Settings → Local proxy; off runs both proxies without
  authentication and keeps the stored credentials for re-enabling);
  ports SOCKS 1080 / HTTP 8080,
  both changeable, applied from the next connection.
- Server links (`unbar://`, JSON) and subscriptions (HTTPS only);
  resolver scan (built-in 2,462-resolver pool, per-network memory,
  UDP+TCP); Network test (new in 1.0.5); Iran geo bypass (off by
  default, broader in 1.0.5); update check that only checks
  (`UpdateChecker.cs` — never downloads or installs).
- Full Guide + About pages (see `Pages/GuidePage.xaml(.cs)` and
  `Pages/AboutPage.xaml(.cs)`): the Guide reproduces the preview
  Space's 21 help topics in the same order, in Persian or English; the
  About page matches Android's About page — blue hero card (72×72 icon
  tiles with a 1×44 divider between them, the real Break The Barriers
  logo image in its tile, wordmark, "by Break The Barriers", the full
  Android slogan as the tagline in Persian or English, App v1.0.6 / Soar core v0.2.6 /
  GPL-3.0 chips), links card (Website, Telegram channel, Source code),
  a donation card collapsed by default with the full USDT (BEP20) and
  TON addresses in monospace with copy buttons, the honest VPN/Proxy
  note, and the check-only update check. There is no "What's new" card
  (removed by design, WPF-only — the preview Space keeps its own).
- Dark theme (System / Light / Dark, stored in settings): the dark
  palette follows the preview Space's dark tokens; applied at startup
  from the stored setting and live from the theme chips in Settings →
  Appearance; "system" follows Windows (AppsUseLightTheme) and
  re-checks when Windows changes theme. Brand blue/orange are the
  same in both themes; light stays the default.
- Full Persian/English localization (`Strings.cs`, 535 keys per
  language, from the preview Space's FA/EN table): every page, dialog
  and tray-menu label switches with the language; the language chips
  in Settings → Appearance apply immediately (pages re-render via
  `AppState.SettingsChanged`); default is the system language
  (Persian when Windows UI is fa, else English). Server names, zones,
  resolver addresses and other user data are never translated. The
  Persian status-tag labels stay exactly as in `DisplayStatus.cs`.
  The core-crash dialog is localized too (`core_died_title` /
  `core_died_body`); only the reason text from the core stays
  English.
- History recording lives in `AppState` (`HistoryRecorder.cs`), not in
  the History page: it starts at app start, so a session is recorded
  even if Settings/History was never opened. `history.json` keeps the
  same format and old files load unchanged.
- Network test and Geo update call the core endpoints
  (`POST /v1/nettest/start`, `GET /v1/nettest`, `POST /v1/nettest/stop`,
  `POST /v1/geo/refresh`, `GET /v1/geo`) as the primary path; the
  UI-driven probes (network test) and the honest "no endpoint" message
  (geo) are fallback only, for a core too old to have the endpoints.
- "Allow connections from LAN" is real: the connect request sends
  `"lan"` (from Settings), and the core binds SOCKS + HTTP to
  `0.0.0.0` instead of `127.0.0.1` (`POST /v1/connect` `lan` flag;
  see `windows/control-api.md`). The proxy password gates every
  connection while auth is on; with auth off the proxy is open to
  the whole local network, and the Settings LAN note warns strongly
  about it in orange (LAN without credentials and without an
  explicit auth-off is still refused by the core). UDP
  ASSOCIATE binds the address each client reached us on. The toggle
  applies on the next connect; the note under it says so honestly,
  including the password protection and the one-time Windows Firewall
  prompt. `/v1/status` reports `lan` / `bindHost` / `auth`.
- Autostart is real: `AutostartManager.cs` creates/removes the
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Unbar` entry
  pointing at this exe. The Settings toggle always shows the entry's
  real state (read from the registry on load) — if the entry was
  removed outside the app, the toggle shows OFF and the stored
  preference is corrected. No entry is created for an exe in the temp
  folder, and a failed registry write snaps the toggle back with a
  failure note instead of lying about startup.
- Home shows Android's five-segment quality bar (lit count from the
  0–100 score: >=80→5, >=60→4, >=40→3, >=20→2, else 1; "—" when
  disconnected), the score mirrored from Android's formula over
  `/v1/stats` pathStats (loss, RTT, redundancy, EMA 0.3); stat values
  are a large bold number + a small unit, like Android. All buttons
  are full pills (blue/orange filled, white text; outline pill with
  theme text), including the Connect button. The scan card is titled
  "Resolvers" and its button is "Scan". No shield icon and no
  "protected" claim anywhere; countries are shown as a plain code tag
  like (DE), never a flag.

## How to build on Windows

Prerequisites: Windows 10/11 (or Windows 7 SP1 + KB4474419 +
KB3125574, or 8.1), .NET Framework 4.8 (preinstalled on 10/11;
installable on 7 SP1 / 8.1), Visual Studio 2019+ (with the
".NET desktop development" workload) or MSBuild.

1. Build the core first (from the repo root, with go-legacy-win7
   1.27.4-1):
   `go build -o unbar-core.exe ./core/cmd/unbar-core`
   (386: `GOARCH=386 go build -o unbar-core-386.exe ./core/cmd/unbar-core`;
   ARM64 with stock Go: `GOOS=windows GOARCH=arm64 go build -o unbar-core-arm64.exe ./core/cmd/unbar-core`)
2. Copy the core exes (amd64, x86 and ARM64) next to the built
   `UnbarWindows.exe`.
3. Open `UnbarWindows.csproj` in Visual Studio and press F5, or from a
   Developer Command Prompt:
   `msbuild UnbarWindows.csproj /p:Configuration=Release`
4. Run `UnbarWindows.exe`. Paste an `unbar://` link on the Servers
   page, press Connect, and check: the pill goes to "Proxy ready",
   the stats tick, and the SOCKS (127.0.0.1:1080) + HTTP
   (127.0.0.1:8080) proxies serve traffic.

## How to run

- `UnbarWindows.exe` + `unbar-core.exe` side by side in one folder.
  No installer yet (Inno Setup 7 is planned, not built).
- First run generates the random proxy username + password
  (DPAPI-stored under `%APPDATA%\Unbar`); servers and settings live
  in the same folder (`servers.json`, `settings.json`).
- The app starts with no server — add your own (the one you installed
  with unbar-server) before connecting.

## Test checklist (real Windows — not done in this VM)

- [ ] Builds in Visual Studio / MSBuild on Windows 10/11 (and on 7 SP1
      if the toolchain is available there).
- [ ] Core spawns, READY line is read, `/v1/version` answers.
- [ ] Connect with a real link: pill → Proxy ready, stats tick.
- [ ] Kill the core process by hand: the UI shows a clear error AND the
      system proxy is restored (not silently left pointing at a dead port).
- [ ] Kill the UI process by hand: the core dies too (Job Object).
- [ ] Set the system proxy, then kill the UI process: the next run
      restores the previous proxy setting before doing anything.
- [ ] Change the proxy manually in Windows Settings, then kill the UI:
      the next run must NOT overwrite the manual setting (exact-match rule).
- [ ] Run on Windows 7 SP1 (KB4474419, KB3125574) and 8.1: core starts,
      window opens, connect works.
- [ ] Run on ARM64 Windows 10/11: the native ARM64 core is selected,
      window opens, connect works.
- [ ] Close the window: it hides to the tray and the proxy stays on.
      Exit from the tray menu: proxy restored, core stopped.
- [ ] Chrome/Edge ask for the proxy password on every launch; Firefox can
      save it (decision 13 — record the result in the Guide).
- [ ] Guide page: search filters the 18 topics; each topic expands and
      collapses; quick-start buttons navigate (Add server → Servers,
      Go to Home → Home, Copy proxy address copies
      `socks5://127.0.0.1:<port>`); support links copy, never open.
- [ ] About page: hero chips show App v1.0.6 and the live Soar core
      version ("Soar core v0.2.6" while the core has not started); the
      three link rows open unbar.cc / t.me/Unbarapp /
      github.com/viahamed/unbar-windows in the browser; Check for
      updates reports the real latest release honestly (up to date /
      newer / error); Donate expands and both Copy buttons copy the
      exact USDT / TON addresses (the copy button shows a check
      briefly); no "What's new" card is present.
- [ ] Theme: switch System / Light / Dark in Settings → Appearance and
      every page (including dialogs and the tray menu) follows
      immediately; restart keeps the choice; "system" follows a Windows
      theme change.
- [ ] Language: switch English / فارسی in Settings → Appearance and
      every label (pages, dialogs, tray menu) switches immediately;
      restart keeps the choice; with no choice stored the UI follows
      the Windows UI language.
- [ ] History: connect, quit the app without ever opening Settings,
      reopen — the session is in History.
- [ ] Network test: with the new core it runs through
      `/v1/nettest` (progress steps + verdict + suggestion); with an
      old core it falls back to the built-in probes and says so.
- [ ] Geo update: with the new core it reports the real version,
      date and ranges/domains counts (or "already the latest" only
      when the version is unchanged); with an old core it says the
      endpoint is missing.
- [ ] LAN: turn "Allow connections from LAN" on, connect, and from
      another device on the same network use the proxy at
      `<this PC's LAN IP>:1080` (SOCKS) / `:8080` (HTTP) with the
      proxy username/password — it works; without credentials it is
      refused; turn it off and reconnect and only this PC can use
      it. Windows Firewall asks once on first LAN connect.
- [ ] Auth toggle: turn "Require a username and password for the
      proxy" off in Settings → Local proxy and connect — the
      username/password fields are greyed out, SOCKS works with no
      auth and HTTP answers without a 407, and the stored
      credentials are still there when the toggle is turned back
      on. With LAN on and auth off, connect and confirm the strong
      orange warning is shown, and another device on the network
      can use the proxy without credentials.
- [ ] Autostart: turn it on and check
      `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Unbar`
      points at the exe; turn it off and the value is gone; delete
      the value in regedit and reopen Settings — the toggle shows OFF.
- [ ] Core crash: kill `unbar-core.exe` by hand while connected —
      the system proxy is restored and the crash dialog appears in
      the UI language (Persian when the UI is Persian).
- [ ] Settings → Network test, Logs, Paths, History sub-pages open and
      work (they live inside the Settings page host).

## Known gaps

- Not compiled in this Linux VM (no .NET toolchain here); the first
  real compile is the top item on the checklist above.
- Placeholder tray icon (`SystemIcons.Application`); no real Ub icon.
- No installer (Inno Setup 7) and no SHA-256 publishing yet.
- The `M8`/`M9`/`L5`/`L12`/`L2`/`L11` core items from the specialist
  review are still open in the shared core.

## Files

- `UnbarWindows.csproj`, `App.xaml(.cs)`, `MainWindow.xaml(.cs)`
- `AppState.cs` — single source of truth (servers, settings, selected
  server, connection); `Models.cs` — `AppSettings` / `StoredServer`.
- `CoreProcess.cs` — sidecar spawn, token via stdin, Job Object, READY line.
- `ControlApiClient.cs` — control API client (Bearer token, /v1/*).
- `ConnectionService.cs` — connect/disconnect, polling, core lifecycle.
- `DisplayStatus.cs` — F1 honest-status tracker (port of DisplayStatus.kt).
- `ThemeManager.cs` — light/dark palettes, system-theme detection.
- `Strings.cs` — FA/EN string table (535 keys/language) + `FaNum`.
- `AutostartManager.cs` — HKCU Run startup entry (real state).
- `HistoryRecorder.cs` — session recording owned by `AppState`.
- `SystemProxy.cs` — WinINet system proxy (LAN + RAS entries).
- `ProxyRestoreStore.cs` — dirty-flag proxy restore (S11).
- `ServerLink.cs` — unbar:// link parser (mirrors the Go test harness).
- `UpdateChecker.cs` — check-only update check (never downloads).
- `Pages/HomePage.xaml(.cs)`, `Pages/ServersPage.xaml(.cs)`,
  `Pages/SettingsPage.xaml(.cs)` (+ `NetworkTestPage`, `LogsPage`,
  `PathsPage`, `HistoryPage`, `GeoPage` sub-pages),
  `Pages/GuidePage.xaml(.cs)`, `Pages/AboutPage.xaml(.cs)`.
