# Unbar for Windows

Graphical Windows version of [Unbar](https://github.com/viahamed/unbar), the DNS-tunnel VPN client based on [Soar](https://github.com/getlantern/soar).

**Proxy-only / SOCKS-only. No VPN mode on any version.** Windows has no system tunnel, so there is no kill switch — this is an inherent limitation of proxy mode, not a bug. The app exposes a local SOCKS5 proxy (`127.0.0.1:1080`) and an HTTP proxy (`127.0.0.1:8080`) with a shared per-install password, and can set the Windows system proxy (WinINet) for apps that use it.

- Windows 7 SP1 / 8.1 / 10 / 11, x64 + x86 + ARM64, one installer
  for all of them. Plain Windows 8 cannot run it: .NET Framework 4.8
  needs 8.1 or later. The amd64/386 cores are built with
  go-legacy-win7 so they start on 7 / 8.1 (CI downloads the pinned
  toolchain and verifies its checksum); the ARM64 core (Windows
  10/11 only) is built with stock Go. The WPF UI has no native
  ARM64 build and runs under x86 emulation there, while the core
  itself is native ARM64; the app selects the right core by the
  native processor architecture.
- The installer asks whether to install only for the current user
  (default, `%LOCALAPPDATA%\Programs\Unbar`, no administrator
  rights) or for all users (`Program Files`, UAC elevation).
  Upgrades reuse the existing installation's mode; settings and
  the autostart entry stay per user either way.
- Same blue (`#1A5BAA`) and orange (`#F7853A`) scheme as the Android app, Help & Guide included.
- Window 1000×650.

**Status: work in progress. Beta 1 (1.0.5-beta1) is a draft release, not yet published.**

## Layout

```
core/                 Go core (DNS tunnel + SOCKS + HTTP proxy + control API)
  cmd/unbar-core/     Sidecar main — unbar-core.exe
third_party/soar/     Vendored Soar v0.2.6 with Unbar's local patches
windows/
  UnbarWindows/       C# / .NET Framework 4.8 WPF UI (test build)
  control-api.md      Control API design (UI ↔ sidecar)
```

The Go core is synced from `viahamed/unbar` final **1.0.5**: Soar v0.2.6, 32 public resolvers (2,462 Iranian + 32 public), NS-query removal, upload-stall and delayed-ACK fixes. The Windows adaptations (tunstack stub, HTTP proxy, control API) live in `core/` on top of it.

## Build — Go sidecar

The sidecar needs the legacy Go toolchain for Windows 7 support:

```sh
# from core/
~/workspace/toolchains/go-legacy-win7/bin/go build ./...
GOOS=windows GOARCH=amd64 ~/workspace/toolchains/go-legacy-win7/bin/go build -o unbar-core.exe ./cmd/unbar-core
GOOS=windows GOARCH=386  ~/workspace/toolchains/go-legacy-win7/bin/go build -o unbar-core-386.exe ./cmd/unbar-core
# ARM64 (Windows 10/11 only) uses stock Go:
GOOS=windows GOARCH=arm64 go build -o unbar-core-arm64.exe ./cmd/unbar-core
```

Tests:

```sh
cd core && ~/workspace/toolchains/go-legacy-win7/bin/go test ./...
```

The UI talks to the sidecar over a local HTTP/JSON control API (`127.0.0.1`, ephemeral port, 256-bit per-run token passed via stdin, never on the command line). See `windows/control-api.md` for the endpoints.

## Build — WPF UI

Open `windows/UnbarWindows/UnbarWindows.csproj` in Visual Studio (or build with MSBuild), targeting **.NET Framework 4.8**. Copy the core exes (`unbar-core.exe`, `unbar-core-386.exe`, `unbar-core-arm64.exe`) next to the built UI exe. See `windows/UnbarWindows/README.md` for the real-Windows test checklist.

The WPF UI is written but **not compiled in this Linux environment** (no .NET toolchain here); it needs a real Windows machine to build and run.

## Design decisions

The full design (23 decisions, 0 open questions) is in the review document in the `unbar` repo (`unbar-windows-review.docx`, rev 7) and the specialist review (`final-specialist-review.md`). Key points:

- One `unbar-core.exe` sidecar on `127.0.0.1`, spawned by the UI (Job Object + parent-PID watchdog, single-instance mutex, orphan-core kill).
- SOCKS + HTTP proxy behind a shared user-chosen persistent password (random default on first run, never empty, DPAPI-stored).
- System proxy auto-on/off with dirty-flag restore (a crash never leaves the user's proxy changed).
- Close minimizes to tray (proxy stays up). QR codes are out. Resolver scan reuses Android's logic and the 2,462-resolver pool.
