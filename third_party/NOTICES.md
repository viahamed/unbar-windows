# Third-party notices — Unbar for Windows 1.0.6

Unbar for Windows 1.0.6 is the final public release. This file records exactly which
third-party components the Windows build packages, where they come
from, and under which licenses. CI copies the full license texts
into `dist/licenses/`; the installer and the portable zip ship that
folder as `licenses/`.

## hev-socks5-tunnel 2.21.0 (tun2socks bridge, `vpn/<arch>/hev-socks5-tunnel.exe`)

- Upstream: https://github.com/heiher/hev-socks5-tunnel
- Pinned release: tag `2.21.0`, commit
  `74a76b9eca60f34b72f333f8664d353a0c9adf20`.
- Source archive used by CI:
  `hev-socks5-tunnel-2.21.0.tar.xz` from the official GitHub release,
  SHA-256
  `c44024187f71ddcda046e719aae4176db53838601c0b76e92457046ef56c59fc`
  (the digest published by GitHub for that release asset; CI verifies
  it on every run, including after a cache restore, and checks the
  archive's `.rev-id` against the pinned commit). The archive contains
  the pinned submodules:
  - `src/core` — heiher/hev-socks5-core
    `d9c3901151692cd890f4a441f84d7c9cdb84540a`
  - `third-part/hev-task-system` — heiher/hev-task-system
    `9d9ecaeda89b063111def23cce37c4737a5c177d`
  - `third-part/lwip` — heiher/lwip
    `8115cd6150ab32500db3d4d8bd8ad7ec6648534c`
  - `third-part/yaml` — heiher/yaml
    `0c82efd10dc67b9e7f159d2c7f5d1dc3c1b5bc11`
- Built from that source in CI with MSVC + Clang + GNU make for x64,
  x86 and arm64, mirroring upstream's own Windows CI jobs. Official
  Windows zips exist for 2.21.0
  (`hev-socks5-tunnel-win-x64.zip` SHA-256
  `cd29efd53b03948e234bf94cd111e11e3504156e6b1f8c5d575c15dfbbc5bf5e`,
  `hev-socks5-tunnel-win-x86.zip` SHA-256
  `39b134a164469d638ead6055d5314c9eba7ee706a1f5f147b16e3f839f0eaf4c`,
  `hev-socks5-tunnel-win-arm64.zip` SHA-256
  `0a88dd5672037058bc6b31b34f6e862294fe05b8de9c5de79f25e32f7b3c5413`),
  but the executable inside is not Authenticode-signed, so Unbar does
  not ship a downloaded executable; it builds the pinned source.
- Licenses (full texts in `licenses/`):
  - hev-socks5-tunnel, hev-socks5-core, hev-task-system and yaml:
    MIT, Copyright (c) 2022 hev
    (`hev-socks5-tunnel-LICENSE.txt`, `hev-socks5-core-LICENSE.txt`,
    `hev-task-system-LICENSE.txt`, `yaml-LICENSE.txt`).
  - lwIP: BSD-3-Clause style license, Copyright (c) 2001, 2002
    Swedish Institute of Computer Science (`lwip-LICENSE.txt`).

## Wintun 0.14.1 (TUN driver library, `vpn/<arch>/wintun.dll`)

- Upstream: https://www.wintun.net/ (WireGuard LLC).
- Archive used by CI: `wintun-0.14.1.zip` from
  https://www.wintun.net/builds/wintun-0.14.1.zip, SHA-256
  `07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51`,
  the digest published on https://www.wintun.net/ (CI verifies it on
  every run, including after a cache restore).
- Only the official signed DLLs are used, unmodified: `bin/amd64`,
  `bin/x86` and `bin/arm64` from the archive, installed as
  `vpn/amd64/wintun.dll`, `vpn/386/wintun.dll` and
  `vpn/arm64/wintun.dll`. CI additionally verifies each DLL's
  Authenticode signature is Valid and signed by WireGuard LLC, and
  that its PE machine type matches the target architecture. The
  wintun.dll copies vendored inside the hev source tree are not used.
- License: the Wintun prebuilt-binaries license in the archive
  (`licenses/Wintun-LICENSE.txt`). It allows distributing the
  unmodified DLL alongside software that uses it only via the
  permitted `wintun.h` API; it does not allow modifying, reselling or
  separately redistributing the DLL. The Wintun source itself is
  GPL-2.0, but the signed prebuilt DLLs are distributed under that
  separate license, which is the one that applies here.

## Inter 4.1 (embedded English/Latin interface font)

- Upstream: https://github.com/rsms/inter (release v4.1,
  `Inter-4.1.zip`, SHA-256
  `9883fdd4a49d4fb66bd8177ba6625ef9a64aa45899767dde3d36aa425756b11e`).
- The app embeds the unmodified static Regular, Medium, SemiBold,
  Bold and ExtraBold faces from the release's `extras/ttf/` folder
  (`windows/UnbarWindows/Assets/Fonts/`) for English/Latin text and
  Latin digits in the UI, dialogs and tray menu.
- License: SIL Open Font License 1.1, Copyright (c) 2016 The Inter
  Project Authors. Full text: `third_party/inter/OFL.txt` in the
  repository and `licenses/Inter-OFL.txt` in the package.

## Vazirmatn 33.003 (embedded Persian/Arabic interface font)

- Upstream: https://github.com/rastikerdar/vazirmatn
- The app embeds static Regular, Medium, SemiBold, Bold and
  ExtraBold faces (`windows/UnbarWindows/Assets/Fonts/`) for
  Persian/Arabic script in the UI, dialogs and tray menu (WPF falls
  through from Inter, which has no Arabic glyphs), with Segoe UI /
  Tahoma only as glyph fallbacks. The static faces were generated
  from the upstream 33.003 variable font at weights 400-800.
- License: SIL Open Font License 1.1, Copyright 2015 The Vazirmatn
  Project Authors. Full text: `third_party/vazirmatn/OFL.txt` in the
  repository and `licenses/Vazirmatn-OFL.txt` in the package.

## Psiphon tunnel-core (optional second tunnel, Go module)

- Go module dependency
  `github.com/Psiphon-Labs/psiphon-tunnel-core` (pinned in
  `core/go.mod`), plus the vendored patched DTLS fork it pins at
  `third_party/psiphon-dtls/` (see its `README.md`).
- Source: https://github.com/Psiphon-Labs/psiphon-tunnel-core
- License: GNU General Public License v3.0 (GPL-3.0); full text in
  `licenses/Psiphon-GPL-3.0.txt` in the package. The vendored DTLS
  fork is MIT (Pion community, with Psiphon modifications);
  `licenses/psiphon-dtls-LICENSE.txt`.

## Soar v0.2.6 (DNS tunnel core, vendored)

- Vendored with Unbar's local patches in `third_party/soar/`; see
  `third_party/soar/README.md` and `third_party/soar/LICENSE`.

## Unbar itself

- GPL-3.0; see `licenses/Unbar-LICENSE.txt` in the package and
  `LICENSE` in the repository root.
