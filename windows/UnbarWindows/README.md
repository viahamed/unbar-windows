# Unbar for Windows — WPF test build (Phase B, step 1)

**Status: written, NOT compiled.** This Linux VM has no .NET toolchain
(no `dotnet`, `mono`, `csc`, or `msbuild`), so WPF / .NET Framework 4.8
cannot be compiled or run here. The C# below is written and reviewed, not
built. The first real compile and run must happen on Windows — see
"How to build on Windows" below.

## What this is

The small WPF test build from review-doc step 6: a minimal 1000×650 window
that proves the sidecar lifecycle before any full UI is written. It is NOT
the full app (no servers screen, no settings, no guide, no DPAPI storage,
no real icon, light theme only).

It does:
- Spawns `unbar-core.exe` as a child process with a random 256-bit token
  passed via stdin (never on the command line), reads the `READY` line for
  the ephemeral control port, and talks to the control API
  (`windows/control-api.md`) with a Bearer token.
- Assigns the core to a Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`)
  so the core dies when the UI dies. The core-side parent-PID watchdog is
  the second layer.
- Connect/Disconnect via the control API, a 1 s status poll, and the honest
  F1 status pill (`DisplayStatus.cs`, a faithful port of Android
  `DisplayStatus.kt` — same thresholds, same hysteresis).
- A system-proxy button (WinINet, HTTP/HTTPS → 127.0.0.1:8080, local
  bypass) with dirty-flag restore on exit and on crash (S11).
- Single-instance mutex; closing the window hides to the tray (proxy stays
  on); real exit is only from the tray menu.
- A server-link box (paste an `unbar://` link) and per-run random proxy
  credentials (in memory only — the full UI will DPAPI-store the
  user-chosen pair, decision 13).

## How to build on Windows

Prerequisites: Windows 7 SP1 / 8.1 / 10 / 11, .NET Framework 4.8
(preinstalled on 10/11; installable on 7 SP1 / 8.1), Visual Studio 2019+
(with the ".NET desktop development" workload) or MSBuild.

1. Copy `unbar-core.exe` (amd64 or x86, built from `core/cmd/unbar-core`
   with go-legacy-win7) next to the built `UnbarWindows.exe`.
2. Open `UnbarWindows.csproj` in Visual Studio and press F5, or from a
   Developer Command Prompt:
   `msbuild UnbarWindows.csproj /p:Configuration=Release`
3. Run `UnbarWindows.exe`. Paste an `unbar://` link, press Connect, and
   check: the pill goes to "Proxy ready", the stats tick, and the SOCKS
   (127.0.0.1:1080) + HTTP (127.0.0.1:8080) proxies serve traffic.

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
- [ ] Close the window: it hides to the tray and the proxy stays on.
      Exit from the tray menu: proxy restored, core stopped.
- [ ] Chrome/Edge ask for the proxy password on every launch; Firefox can
      save it (decision 13 — record the result in the Guide).

## Known gaps (full-UI work, not this build)

- No DPAPI storage: proxy credentials are random per run, in memory only.
- No servers screen / subscription fetch / settings / guide / About.
- Light theme only; no dark theme; placeholder tray icon
  (`SystemIcons.Application`); no real Ub icon.
- No update check (decision 16: check-only in v1, with a real check).
- No installer (Inno Setup 7) and no SHA-256 publishing yet.
- The `M8`/`M9`/`L5`/`L12`/`L2`/`L11` core items from the specialist
  review are still open in the shared core.

## Files

- `UnbarWindows.csproj`, `App.xaml(.cs)`, `MainWindow.xaml(.cs)`
- `CoreProcess.cs` — sidecar spawn, token via stdin, Job Object, READY line.
- `ControlApiClient.cs` — control API client (Bearer token, /v1/*).
- `DisplayStatus.cs` — F1 honest-status tracker (port of DisplayStatus.kt).
- `SystemProxy.cs` — WinINet system proxy (LAN + RAS entries).
- `ProxyRestoreStore.cs` — dirty-flag proxy restore (S11).
- `ServerLink.cs` — unbar:// link parser (mirrors the Go test harness).
