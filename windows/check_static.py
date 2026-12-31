#!/usr/bin/env python3
"""Static safety checks for the Windows UI (no WPF build needed).

Verifies, against the working tree:
  * every FA string key exists in EN and vice versa, with the same
    {placeholder} set in both languages;
  * every literal Strings key referenced outside the string tables
    exists, and no table key is unreferenced (dead strings);
  * every .xaml / .csproj file is well-formed XML;
  * every Dialogs/*.xaml root is local:DialogWindow, matching the
    code-behind base class (a plain Window root fails WPF compile);
  * the scan Saved count stays capped at the stored pool 96
    (the box lists the best 24) and no
    bottom percent progress bar returns (stage line only);
  * the CheckBox switch template stays the compact 40x24
    track with an 18x18 round thumb (46x28 read oversized/
    oval on a real machine, user QA 2026-12-26);
  * the Servers + button's grid column stays 45px wide
    (40px button + 5px margin; a 40px column clipped its
    right rounded corners square, user QA 2026-12-26);
  * the Subscription header icon stays Android's
    ic_subscription (two server racks + down arrow; the
    invented sync squiggle overflowed its 20px grid and
    rendered clipped, user QA 2026-12-26), the subscription
    Refresh/Edit/Delete row keeps its 8px gaps, and no
    dialog button keeps a zero margin in a button row
    (compact styles carry no margin, so neighbours stuck
    together, user QA 2026-12-26);
  * the colour picker keeps no Window.Resources and no custom
    Slider template/style at all (stock WPF sliders only), and
    the Support heart stays Android's filled accent Favorite
    (opening the picker from either colour circle crashed the
    app and the heart rendered as a broken outline, user QA
    2026-12-26);
  * no DialogWindowStyle resource or reference (it threw
    XamlParseException on first use, WPF dropped the failed
    deferred resource, and every later dialog failed with
    "Cannot find resource named 'DialogWindowStyle'", so no
    dialog opened at all; DialogWindow sets its shell in
    code, beta6 log 2026-12-26);
  * no TextOptions Setter in any style (the bare dotted form
    throws XamlParseException when a dialog first opens and
    the parenthesised form fails to compile with MC4003;
    DialogWindow sets TextOptions in code, log 2026-12-26);
  * no .ShowDialog() outside DialogWindow.ShowSafe/ShowFileSafe
    and MessageDialog.Show (every dialog opens guarded, so a
    dialog failure can never close the app; colour picker and
    Clear logs both did, user QA 2026-12-26);
  * the connection card tints only for a sustained problem
    (Blocked / NotAnswering), never for transitional
    Reconnecting or while busy, and the display-status handler
    reads the tracker's current state instead of a captured
    event value (the card flashed marked, then white, on
    a normal transition, user QA 2026-12-26);
  * LAN endpoints under each adapter (Wi-Fi/Ethernet) stay two
    tidy SOCKS5 | HTTP chips, never one long muted line
    (user QA 2026-12-26);
  * every WarningBox frame hugs its text (start-aligned, never
    stretched across the card; user QA 2026-12-26);
  * Local proxy endpoints stay one narrow panel, two rows with
    the SOCKS5/HTTP label beside its value frame (never two wide
    side-by-side mini-cards with the label above; user QA
    2026-12-26);
  * main/accent colour matrix: outlined actions are main by
    default, accent/neutral variants exist, Built-in resolver
    chip paints main, only TCP/auth/share switches carry
    Tag="accent", and dialog Add/Import/Share confirms stay
    accent while ordinary Message OK stays main (user QA
    2026-12-26: switches/buttons mixed main and accent);
  * installer/uninstaller cleanup failure never hard-blocks:
    both offer to continue, the installer retries cleanup with
    the new tool after install, cleanup stderr is captured into
    Setup's log, and WFP sublayer/provider are deleted in
    separate transactions with only remaining filters fatal
    (cleanup exit 1 blocked install and uninstall outright,
    user QA 2026-12-26);
  * every Compile/Page/ApplicationDefinition/Resource file named in
    UnbarWindows.csproj exists, and every .cs/.xaml file under
    UnbarWindows/ is listed in the project (no orphan sources).

Dynamic keys are safe here because every producer assigns a string
literal (LastErrorKey, Toast.ShowKey, errorKey, ...), which this
script sees as a reference. Exit code 0 = all checks passed.
"""

import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
APP = ROOT / "windows" / "UnbarWindows"
STRING_FILES = [APP / "Strings.cs", APP / "Strings.Parity.cs"]
ENTRY = re.compile(r'\{\s*"([a-z0-9_]+)"\s*,\s*"((?:[^"\\]|\\.)*)"\s*\}')
PLACEHOLDER = re.compile(r"\{([a-z]+)\}")

errors = []


def parse_tables():
    tables = {}
    for path in STRING_FILES:
        text = path.read_text(encoding="utf-8")
        for match in re.finditer(
            r"Dictionary<string, string> (\w+)\s*=", text
        ):
            name = match.group(1)
            rest = text[match.end():]
            nxt = re.search(r"Dictionary<string, string> \w+\s*=", rest)
            segment = rest[: nxt.start()] if nxt else rest
            entries = dict(ENTRY.findall(segment))
            if len(entries) != len(ENTRY.findall(segment)):
                errors.append(f"{path.name}:{name} has duplicate keys")
            tables[name] = entries
    return tables


def main():
    tables = parse_tables()
    fa = dict(tables.get("Fa", {}), **tables.get("FaParity", {}))
    en = dict(tables.get("En", {}), **tables.get("EnParity", {}))
    if set(tables.get("Fa", {})) & set(tables.get("FaParity", {})):
        errors.append("Fa and FaParity overlap")
    if set(tables.get("En", {})) & set(tables.get("EnParity", {})):
        errors.append("En and EnParity overlap")
    for key in sorted(set(fa) ^ set(en)):
        errors.append(f"string key {key!r} missing in one language")
    for key in sorted(set(fa) & set(en)):
        if set(PLACEHOLDER.findall(fa[key])) != set(
            PLACEHOLDER.findall(en[key])
        ):
            errors.append(f"string key {key!r} placeholders differ FA/EN")

    referenced = set()
    sources = [
        p
        for p in (ROOT / "windows").rglob("*")
        if p.suffix in (".cs", ".xaml") and p not in STRING_FILES
    ]
    for path in sources:
        text = path.read_text(encoding="utf-8")
        for key in fa:
            if f'"{key}"' in text:
                referenced.add(key)
        for key in re.findall(r'Strings\.(?:Get|F)\(\s*"([a-z0-9_]+)"', text):
            if key not in fa:
                errors.append(f"{path.relative_to(ROOT)}: unknown key {key!r}")
        for key in re.findall(
            r'Toast\.Show(?:Error)?Key\(\s*"([a-z0-9_]+)"', text
        ):
            if key not in fa:
                errors.append(f"{path.relative_to(ROOT)}: unknown key {key!r}")
    # Accessibility regression guards (1.1.1 Narrator audit):
    # live regions must raise the event, chips must announce
    # selection, Connect must be named.
    all_cs = "\n".join(
        p.read_text(encoding="utf-8") for p in sources if p.suffix == ".cs")
    for needle, why in [
        ("LiveRegionChanged", "live regions silent without the event"),
        ("A11y.Announce(ToastText)", "toast not announced"),
        ("A11y.Name(ConnectButton", "Connect button unnamed"),
        ('"a11y_selected"', "chip selection not announced"),
        ("A11y.Help(ConnectButton", "Connect status help missing"),
        ("FocusSelectedOrFirst", "Psiphon list focus missing"),
        ("A11y.Expanded(PsiphonCountryHeader", "Psiphon expanded state missing"),
        ("A11y.Help(KillSwitchSwitch", "switch help text missing"),
        ("A11y.Name(FingerprintText", "dialog field name missing"),
    ]:
        if needle not in all_cs and needle not in (APP / "Strings.cs").read_text(encoding="utf-8"):
            errors.append(f"a11y guard missing {needle!r}: {why}")

    # Logo-colour guard (Android 1.1.1): in the main theme the
    # only blue is #1A5BAA and the only orange is #F7853A, light
    # and dark alike; no lighter/darker or alpha-tint variants.
    # Custom colours and high contrast are the exceptions, and
    # the Telegram gradient is an external brand mark.
    all_ui = "\n".join(
        p.read_text(encoding="utf-8") for p in sources)
    for banned in ("#6E9FDB", "#F7954A", "DefaultMainLight",
                   "DefaultAccentDark", "AccentTintBrush",
                   "AccentBorderBrush", "TagBlueBg",
                   "#29F7853A", "#73F7853A", "#291A5BAA"):
        if banned.lower() in all_ui.lower():
            errors.append(
                f"logo-colour guard: {banned} is back; main theme "
                "is logo blue/orange only (Android 1.1.1)")
    theme_cs = (APP / "ThemeManager.cs").read_text(encoding="utf-8")
    for needle in ("Color.FromRgb(0x1A, 0x5B, 0xAA)",
                   "Color.FromRgb(0xF7, 0x85, 0x3A)",
                   "Color primary = ColorPalette.DefaultMain;"):
        if needle not in theme_cs:
            errors.append(f"logo-colour guard missing {needle!r}")

    for key in sorted(set(fa) - referenced):
        errors.append(f"dead string key {key!r} (no literal reference)")

    for path in sorted((ROOT / "windows").rglob("*.xaml")) + sorted(
        (ROOT / "windows").rglob("*.csproj")
    ):
        try:
            ET.parse(path)
        except ET.ParseError as exc:
            errors.append(f"{path.relative_to(ROOT)}: bad XML: {exc}")

    for path in sorted((APP / "Dialogs").glob("*.xaml")):
        text = path.read_text(encoding="utf-8")
        if not text.startswith("<local:DialogWindow "):
            errors.append(
                f"{path.relative_to(ROOT)}: root must be local:DialogWindow"
            )
        if 'xmlns:local="clr-namespace:UnbarWindows.Dialogs"' not in text:
            errors.append(f"{path.relative_to(ROOT)}: missing local xmlns")

    for path in sorted(APP.rglob("*.xaml")):
        for prop in re.findall(r'<Setter[^>]*Property="([^"]+)"',
                               path.read_text(encoding="utf-8")):
            if "TextOptions." in prop:
                errors.append(
                    f"{path.relative_to(ROOT)}: Setter Property "
                    f"{prop!r} must not set TextOptions in a "
                    "style (XamlParseException at runtime / "
                    "MC4003 at compile time); DialogWindow "
                    "sets TextOptions in code")

    app_xaml = (APP / "App.xaml").read_text(encoding="utf-8")
    # Track/thumb are siblings in the 40x24 grid (thumb inset
    # symmetric 2px both ends); nesting the thumb in the bordered
    # track made it touch/clip at the end edge (QA 2026-12-26).
    # Labelled switches are full-width rows like Settings/Android:
    # label at the start, switch pushed to the row end (RTL mirrors).
    switch_template = app_xaml.split(
        '<Style TargetType="CheckBox">', 1)[-1].split(
        "</Style>", 1)[0]
    if '<ColumnDefinition Width="*" />' not in switch_template:
        errors.append(
            "App.xaml switch label column must be star so the "
            "switch sits at the row end, not beside the label")
    for needle in ('<ContentPresenter x:Name="Label" Grid.Column="0" '
                   'Margin="0,0,10,0"',
                   '<Grid Grid.Column="1" Width="40" Height="24"',
                   '<Ellipse x:Name="Thumb" Width="18" Height="18"',
                   'Margin="2,0,0,0" Fill="White"',
                   'To="20,0,0,0"'):
        if needle not in app_xaml:
            errors.append(f"App.xaml switch template missing {needle!r}")

    for page, name in (("HomePage.xaml", "CredsSwitch"),
                       ("LogsPage.xaml", "DetailsSwitch"),
                       ("ServersPage.xaml", "SubAutoCheck"),
                       ("GeoPage.xaml", "BypassSwitch")):
        page_text = (APP / "Pages" / page).read_text(
            encoding="utf-8")
        row = page_text.split(f'x:Name="{name}"', 1)[-1].split(
            "/>", 1)[0]
        if "HorizontalAlignment=" in row:
            errors.append(
                f"{page} {name} must stretch full-width so its "
                "switch sits at the row end like Settings")

    warning_box = app_xaml.split(
        '<Style x:Key="WarningBox"', 1)[-1].split("</Style>", 1)[0]
    if ('<Setter Property="HorizontalAlignment" Value="Left" />'
            not in warning_box):
        errors.append(
            "App.xaml WarningBox must stay start-aligned so the "
            "frame hugs its text, not the whole card")

    home_page = (APP / "Pages" / "HomePage.xaml").read_text(
        encoding="utf-8")
    if home_page.count('<ColumnDefinition Width="78" />') != 2:
        errors.append(
            "HomePage.xaml Local proxy lost the fixed "
            "78px label columns (label beside value)")
    if 'SOCKS5 and HTTP on ONE' not in home_page or \
            '<StackPanel Orientation="Horizontal">' not in home_page:
        errors.append(
            "HomePage.xaml Local proxy SOCKS5/HTTP must share one row")
    if 'x:Name="ScanStepper" Width="340"' not in home_page:
        errors.append("HomePage.xaml scan stepper shrank below 340px")
    for needle in ('<Border Grid.Column="1" CornerRadius="8"',
                   'x:Name="SocksAddrBox"',
                   'x:Name="HttpAddrBox"'):
        if needle not in home_page:
            errors.append(f"HomePage.xaml Local proxy missing {needle!r}")

    servers_page = (APP / "Pages" / "ServersPage.xaml").read_text(
        encoding="utf-8"
    )
    for needle in ('<ColumnDefinition Width="45" />',
                   'x:Name="AddButton" Content="+" '
                   'Style="{StaticResource ScanPillButton}" Width="40"'):
        if needle not in servers_page:
            errors.append(f"ServersPage.xaml + button missing {needle!r}")

    for needle in ('M5,3.5 L17,3.5 A2,2 0 0 1 19,5.5',
                   'M17.5,13 L17.5,20.5'):
        if needle not in servers_page:
            errors.append(
                f"ServersPage.xaml subscription icon missing {needle!r}")
    servers_cs = (APP / "Pages" / "ServersPage.xaml.cs").read_text(
        encoding="utf-8")
    for var in ("subEdit", "subDelete"):
        if f"{var}.Margin = new Thickness(8, 0, 0, 0);" not in servers_cs:
            errors.append(f"ServersPage.xaml.cs {var} lost its 8px gap")
    for path in sorted((APP / "Dialogs").glob("*.xaml")):
        text = path.read_text(encoding="utf-8")
        for zero in ('Margin="0"', 'Margin="0,0,0,0"'):
            if zero in text:
                errors.append(
                    f"{path.relative_to(ROOT)}: dialog button row "
                    f"zero margin {zero} sticks buttons together")

    scan_ui = (APP / "ScanUi.cs").read_text(encoding="utf-8")
    if "Math.Min(count, ResolverLists.PoolCap)" not in scan_ui:
        errors.append("ScanUi.Saved must cap at ResolverLists.PoolCap")
    for page in ("Pages/HomePage.xaml", "Pages/SettingsPage.xaml",
                 "Pages/HomePage.xaml.cs", "Pages/SettingsPage.Scan.cs"):
        text = (APP / page).read_text(encoding="utf-8")
        for banned in ("ScanPercentText", "SetScanPercentText",
                       "ScanProgressScale", "SetScanProgressScale"):
            if banned in text:
                errors.append(f"{page}: bottom percent bar {banned} is back")

    home_cs = (APP / "Pages" / "HomePage.xaml.cs").read_text(
        encoding="utf-8")
    if "display.TintsStatusCard()" not in home_cs:
        errors.append(
            "HomePage card tint must use TintsStatusCard "
            "(Reconnecting flashed the card)")
    if "!_connection.IsBusy && display.TintsStatusCard()" not in home_cs:
        errors.append(
            "HomePage card tint must stay off while busy")
    if "_connection.CurrentDisplay : display" not in home_cs:
        errors.append(
            "HomePage display handler must read CurrentDisplay, "
            "not a captured event state")
    if "StatusPill.Visibility = Visibility.Visible" not in home_cs:
        errors.append(
            "HomePage status pill must always stay visible "
            "(Protected tag missing, user QA 2026-12-26)")
    home_xaml = (APP / "Pages" / "HomePage.xaml").read_text(
        encoding="utf-8")
    if 'x:Name="StatusPill"' not in home_xaml or \
            'x:Name="StatusPillText"' not in home_xaml:
        errors.append("HomePage connection card lost its status pill")
    if 'x:Name="ServerStatusPill"' not in home_xaml or \
            "display == DisplayStatus.ProxyReady" not in home_cs or \
            "DisplayStatus.Protected, Strings.IsPersian" not in home_cs:
        errors.append(
            "Proxy mode must show the Protected server-status pill "
            "beside Proxy ready (user QA 2026-12-26)")
    connection_cs = (APP / "ConnectionService.cs").read_text(
        encoding="utf-8")
    if "RefreshDisplayFromLastStatus" not in connection_cs:
        errors.append(
            "VPN verification must refresh the display status "
            "so Protected shows without waiting for a later poll")
    display_cs = (APP / "DisplayStatus.cs").read_text(encoding="utf-8")
    tint_body = display_cs.split("TintsStatusCard", 1)[-1].split("}", 1)[0]
    if "Reconnecting" in tint_body:
        errors.append("TintsStatusCard must exclude Reconnecting")

    picker = (APP / "Dialogs" / "ColorPickerDialog.xaml").read_text(
        encoding="utf-8"
    )
    if "Window.Resources" in picker:
        errors.append("ColorPickerDialog.xaml regained Window.Resources")
    if "ColourSlider" in app_xaml or "ColourSlider" in picker:
        errors.append("colour picker regained the custom ColourSlider")
    if 'TargetType="Slider"' in app_xaml or 'TargetType="Slider"' in picker:
        errors.append("colour picker regained a custom Slider template")
    about_page = (APP / "Pages" / "AboutPage.xaml").read_text(
        encoding="utf-8"
    )
    if 'Data="M12,21.35 L10.55,20.03' not in about_page:
        errors.append("AboutPage.xaml Support heart is not filled Favorite")
    if 'Fill="{DynamicResource IconAccentBrush}"' not in about_page:
        errors.append("AboutPage.xaml Support heart lost accent fill")

    for path in sorted(APP.rglob("*.cs")):
        if path.name in ("DialogWindow.cs", "MessageDialog.xaml.cs"):
            continue
        if ".ShowDialog(" in path.read_text(encoding="utf-8"):
            errors.append(
                f"{path.relative_to(ROOT)}: unguarded ShowDialog; "
                "open dialogs through DialogWindow.ShowSafe")
    dialog_window = (APP / "Dialogs" / "DialogWindow.cs").read_text(
        encoding="utf-8")
    for path in sorted(APP.rglob("*.xaml")):
        if "DialogWindowStyle" in path.read_text(encoding="utf-8"):
            errors.append(
                f"{path.relative_to(ROOT)}: DialogWindowStyle is "
                "back; the dialog shell is set in DialogWindow "
                "code (beta6 log 2026-12-26)")
    for needle in ("ShowSafe<T>", "ShowFileSafe<T>", "dialog_open_fail",
                   "SizeToContent = SizeToContent.Height",
                   "WindowStartupLocation.CenterOwner",
                   "TextOptions.SetTextFormattingMode",
                   "TextOptions.SetTextRenderingMode",
                   "TextOptions.SetTextHintingMode"):
        if needle not in dialog_window:
            errors.append(f"DialogWindow.cs lost its guard {needle!r}")

    for key in ("AccentOutlineButton", "NeutralOutlineButton",
                "CompactAccentOutlineButton",
                "CompactNeutralOutlineButton"):
        if f'x:Key="{key}"' not in app_xaml:
            errors.append(f"App.xaml colour-matrix style {key} missing")
    settings_cs = (APP / "Pages" / "SettingsPage.xaml.cs").read_text(
        encoding="utf-8")
    if "chip == ResModeBuiltinChip" not in settings_cs:
        errors.append("Built-in resolver chip must paint main")
    for needle in ('LanEndpointChip("SOCKS5"', 'LanEndpointChip("HTTP"',
                   "private Border LanEndpointChip"):
        if needle not in settings_cs:
            errors.append(f"Settings LAN endpoint chip missing {needle!r}")
    if '"SOCKS5  " + ip' in settings_cs:
        errors.append(
            "Settings LAN endpoints are back to one long muted line")
    accent_switches = set()
    for path in sorted(APP.rglob("*.xaml")):
        for name in re.findall(
                r'<CheckBox x:Name="(\w+)" Tag="accent"',
                path.read_text(encoding="utf-8")):
            accent_switches.add(name)
    # Android 1.1.0 colour matrix: every switch is main colour,
    # Psiphon included; no accent switch remains.
    if accent_switches:
        errors.append(
            f"accent switches {sorted(accent_switches)} != none "
            "(all switches main, 1.1.0)")
    for rel, name, style in (
            ("Dialogs/AddDialog.xaml", "ConfigOkButton",
             "CompactPrimaryButton"),
            ("Dialogs/ImportDialog.xaml", "OkButton",
             "CompactPrimaryButton"),
            ("Dialogs/ShareProxyDialog.xaml", "CopyButton",
             "CompactPrimaryButton"),
            ("Dialogs/MessageDialog.xaml", "PrimaryButton",
             "CompactBlueButton")):
        text = (APP / rel).read_text(encoding="utf-8")
        if f'x:Name="{name}" Style="{{StaticResource {style}}}"' not in text:
            errors.append(f"{rel} {name} lost colour role {style}")

    iss = (ROOT / "installer" / "unbar.iss").read_text(encoding="utf-8")
    for needle in ("CleanupFailedBeforeInstall",
                   "Continue installing?",
                   "Continue uninstalling?",
                   "Post-install cleanup retry",
                   "unbar-cleanup-output.txt"):
        if needle not in iss:
            errors.append(
                f"installer/unbar.iss lost cleanup escape {needle!r}")
    if "Uninstall stopped and nothing was removed" in iss:
        errors.append(
            "installer/unbar.iss hard-blocks uninstall on cleanup")
    # Uninstall proxy restore must never call ExecAsOriginalUser
    # (Inno forbids it during uninstall, runtime error 53:478) and
    # must stay fail-closed for other users' dirty restore files.
    if "ExecAsOriginalUser(" in iss:
        errors.append(
            "installer/unbar.iss calls ExecAsOriginalUser, which "
            "Inno Setup forbids during uninstall")
    for needle in ("ScanProxyRestoreFiles", "OtherDirty",
                   "proxy-restore.json"):
        if needle not in iss:
            errors.append(
                f"installer/unbar.iss lost fail-closed proxy "
                f"restore guard {needle!r}")
    # Standalone complete uninstaller for every version must stay:
    # proxy restore first (fail-closed for other users), service
    # stop/cleanup/delete, processes, folders, shortcuts, registry.
    uninst = (ROOT / "installer" / "Unbar-Uninstaller.ps1")
    if not uninst.exists():
        errors.append("installer/Unbar-Uninstaller.ps1 is missing")
    else:
        utext = uninst.read_text(encoding="utf-8")
        for needle in ("Restore-CurrentUserProxy", "proxy-restore.json",
                       "UnbarVpnService", "'cleanup'", "Stop-Process",
                       "PendingFileRenameOperations", "HNetCfg.FwPolicy2",
                       "CurrentVersion\\Run", "Unbar.lnk",
                       "AppData\\Roaming\\Unbar", "ProgramData"):
            if needle not in utext:
                errors.append(
                    f"Unbar-Uninstaller.ps1 lost {needle!r}")
    if not (ROOT / "installer" / "Unbar-Uninstaller.bat").exists():
        errors.append("installer/Unbar-Uninstaller.bat is missing")
    wfp = (ROOT / "core" / "cmd" / "unbar-vpn-service"
           / "wfp_windows.go").read_text(encoding="utf-8")
    for needle in ("deleteOneByKey", "fwpNotFound",
                   "WFP filters still present after delete"):
        if needle not in wfp:
            errors.append(f"wfp_windows.go lost cleanup fix {needle!r}")
    if "WFP objects still present after delete" in wfp:
        errors.append(
            "wfp_windows.go fails cleanup on empty sublayer/provider")
    svc = (ROOT / "core" / "cmd" / "unbar-vpn-service"
           / "service_windows.go").read_text(encoding="utf-8")
    for needle in ("waitOurTunAdapterGone(10 * time.Second)",
                   "hev start attempt %d failed (%v); retrying once",
                   "launchHevLocked"):
        if needle not in svc:
            errors.append(
                f"service_windows.go lost first-connect fix {needle!r}")
    net_win = (ROOT / "core" / "cmd" / "unbar-vpn-service"
               / "net_windows.go").read_text(encoding="utf-8")
    if "isOurTunAdapter" not in net_win:
        errors.append(
            "net_windows.go lost any-state stale adapter check")


    # ---- Android 1.1.1 sync invariants ----
    assembly = (APP / "Properties" / "AssemblyInfo.cs").read_text(
        encoding="utf-8")
    if 'AssemblyVersion("1.1.1.0")' not in assembly:
        errors.append("AssemblyInfo version is not 1.1.1.0")
    if '#define MyAppVersion "1.1.1"' not in iss:
        errors.append("installer MyAppVersion is not 1.1.1")
    theme_cs = (APP / "ThemeManager.cs").read_text(encoding="utf-8")
    for needle in ("IsHighContrast", '"high-contrast"', "0xF7, 0x85, 0x3A"):
        if needle not in theme_cs:
            errors.append(f"high-contrast/logo-orange missing {needle!r}")
    strings_cs = (APP / "Strings.cs").read_text(encoding="utf-8")
    for needle in ('"theme_high_contrast"', '"psiphon_auto", "Fastest"',
                   '"psiphon_auto", "سریع‌ترین"'):
        if needle not in strings_cs:
            errors.append(f"1.1.1 string missing {needle!r}")
    settings_xaml = (APP / "Pages" / "SettingsPage.xaml").read_text(
        encoding="utf-8")
    order = [settings_xaml.find(f'x:Name="{name}"') for name in (
        "ConnSection", "ResSection", "PsiphonSection",
        "RoutingSection", "ProtectionSection", "ProxySection",
        "ShareSection", "BandwidthSection", "AppearanceSection",
        "BackupSection", "SystemSection")]
    if -1 in order or order != sorted(order):
        errors.append(
            "Settings section order != Android 1.1.0 order "
            "(Connection, Resolvers, Psiphon, Routing, Protection, "
            "Local proxy, Share, Bandwidth, Appearance, Backup, "
            "System)")
    if 'Tag="accent"' in app_xaml and "CheckBox" in app_xaml.split(
            'Tag="accent"')[0][-2000:]:
        errors.append("App.xaml accent-switch trigger is back")
    if 'x:Key="ScanStopButton" TargetType="Button" BasedOn="{StaticResource ScanPillButton}" />' not in app_xaml:
        errors.append(
            "ScanStopButton must be ScanPillButton unchanged "
            "(Scan/Stop differ only in word, main colour)")
    guide = (APP / "Pages" / "GuidePage.xaml.cs").read_text(
        encoding="utf-8")
    for banned in ("live voice", "Calls in apps", "تماس",
                   "پروکسی"):
        if banned in guide:
            errors.append(f"guide still mentions {banned!r}")
    for tid in ('"psiphon-home"', '"set-psiphon"'):
        if guide.count(f"Id = {tid}") != 2:
            errors.append(f"guide topic {tid} missing in FA or EN")
    set_ids = [m for m in re.findall(
        r'Id = "(set-[\w-]+)"', guide)]
    guide_settings = ["set-connection", "set-resolvers",
                      "set-psiphon", "set-routing",
                      "set-protection", "set-proxy", "set-share",
                      "set-bandwidth", "set-appearance",
                      "set-backup", "set-system"]
    if set_ids != guide_settings * 2:
        errors.append(f"guide settings order wrong: {set_ids}")
    for needle in ("Fastest is neutral", "«سریع‌ترین» خنثی است",
                   "only the logo colours", "فقط رنگ‌های لوگو",
                   "High contrast sets custom colours aside",
                   "کنتراست بالا رنگ سفارشی را کنار می‌گذارد",
                   "Switches sit at the end of their rows",
                   "سوییچ‌ها در انتهای ردیف هستند",
                   "status announcements", "اعلام وضعیت"):
        if needle not in guide:
            errors.append(f"guide 1.1.1 text missing {needle!r}")
    logs_page = (APP / "Pages" / "LogsPage.xaml.cs").read_text(
        encoding="utf-8")
    if "LogScrub.Scrub" not in logs_page:
        errors.append("Logs Copy/Export must scrub (LogScrub)")
    parity = (APP / "Strings.Parity.cs").read_text(encoding="utf-8")
    for needle in ("سایفون · GPL-3.0", "Psiphon · GPL-3.0",
                   "Apache-2.0"):
        if needle not in parity:
            errors.append(f"About chip text missing {needle!r}")
    home_xaml = (APP / "Pages" / "HomePage.xaml").read_text(
        encoding="utf-8")
    for needle in ("PsiphonHomePanel", "PsiphonHomeSwitch",
                   "PsiphonHomePopup"):
        if needle not in home_xaml:
            errors.append(f"Home Psiphon row missing {needle}")
    # Psiphon Fastest is a neutral 8px chip (Android), never
    # accent; a selected manual country stays accent in the list.
    settings_xaml = (APP / "Pages" / "SettingsPage.xaml").read_text(
        encoding="utf-8")
    for xaml, chip in ((home_xaml, "PsiphonHomeCountryChip"),
                       (settings_xaml, "PsiphonCountryChip")):
        if (f'x:Name="{chip}" Background="{{DynamicResource '
                'SurfaceVariantBrush}" CornerRadius="8"') not in xaml:
            errors.append(f"{chip} must be neutral SurfaceVariant, 8px")
    psiphon_ui = (APP / "PsiphonUi.cs").read_text(encoding="utf-8")
    selector = psiphon_ui.split("public static void PaintSelector", 1)[1]
    selector = selector.split("public static void FocusSelectedOrFirst", 1)[0]
    if '"SurfaceVariantBrush"' not in selector or "AccentBrush" in selector:
        errors.append("Psiphon selector/Fastest chip must stay neutral")
    for needle in ('auto ? "SurfaceVariantBrush" : "AccentBrush"',
                   'auto ? "TextBrush" : "OnAccentBrush"',
                   "CornerRadius = new CornerRadius(8)"):
        if needle not in psiphon_ui:
            errors.append(f"Psiphon list chip colour guard missing {needle!r}")
    models = (APP / "Models.cs").read_text(encoding="utf-8")
    if "PsiphonShowOnHomeEffective" not in models:
        errors.append("Psiphon Show on Home setting missing")

    # In-app logos must stay native WPF vectors, never raster
    # PNGs that pixelate under Windows display scaling.
    app_xaml = (APP / "App.xaml").read_text(encoding="utf-8")
    for key in ("SidebarLogoLockup", "TrayLogoLockup", "AboutLogoLockup", "BtbLogo"):
        if f'x:Key="{key}"' not in app_xaml:
            errors.append(f"vector logo style {key} missing")
    # Sidebar/main logo is two-layer and custom-following; About
    # and BTB are fixed logo blue/orange. BrandBlue/BrandOrange
    # themselves follow custom colours, so fixed artwork must
    # never reference them.
    import re as _re
    def _logo_style(key):
        m = _re.search(rf'<Style x:Key="{key}".*?</Style>',
                       app_xaml, _re.S)
        return m.group(0) if m else ""
    for logo_key in ("SidebarLogoLockup", "TrayLogoLockup"):
        logo = _logo_style(logo_key)
        for needle in ("{DynamicResource IconPrimaryBrush}",
                       "{DynamicResource IconAccentBrush}"):
            if needle not in logo:
                errors.append(f"{logo_key} lost two-layer fill {needle}")
    for key in ("AboutLogoLockup", "BtbLogo"):
        style = _logo_style(key)
        for needle in ("{StaticResource LogoBlueBrush}",
                       "{StaticResource LogoOrangeBrush}"):
            if needle not in style:
                errors.append(f"{key} lost fixed logo fill {needle}")
        if "BrandBlue" in style or "BrandOrange" in style:
            errors.append(f"{key} must not follow custom colours")
    for needle in ('x:Key="LogoBlueBrush" Color="#1A5BAA"',
                   'x:Key="LogoOrangeBrush" Color="#F7853A"'):
        if needle not in app_xaml:
            errors.append(f"fixed logo brush missing {needle}")
    # Letter counters (the holes in b/a) are inner subpaths. WPF
    # defaults to EvenOdd, but keep F0 explicit so no renderer can
    # fill the counters with a Nonzero interpretation.
    for key in ("SidebarLogoLockup", "TrayLogoLockup", "AboutLogoLockup", "BtbLogo"):
        style = _logo_style(key)
        datas = _re.findall(r'<Path [^>]*Data="([^"]*)"', style)
        if not datas or any(not d.startswith("F0 ") for d in datas):
            errors.append(f"{key} logo paths must start with F0 (EvenOdd)")
    for counter in ("ZM353 377Q317 377", "ZM327 377Q291 377"):
        if app_xaml.count(counter) != 3:
            errors.append(f"logo b/a counter subpath missing: {counter}")
    for path in sorted(APP.rglob("*")):
        if path.suffix in (".xaml", ".cs", ".csproj"):
            text = path.read_text(encoding="utf-8")
            for banned in ("lockup-light.png", "lockup-dark.png",
                           "lockup-primary-mask.png",
                           "lockup-accent-mask.png",
                           "lockup-muted-mask.png", "Assets/btb.png",
                           "Assets\\btb.png"):
                if banned in text:
                    errors.append(
                        f"{path.relative_to(APP)} still uses raster "
                        f"logo {banned}")
    # Tray/taskbar/installer icons need a frame for every common
    # Windows scale, including 20/40/96 (125/250% and large).
    import struct as _struct
    for icon in ("unbar.ico", "unbar-grey.ico"):
        data = (APP / "Assets" / icon).read_bytes()
        count = _struct.unpack_from("<H", data, 4)[0]
        frames = set()
        for i in range(count):
            w = data[6 + 16 * i] or 256
            frames.add(w)
        if frames != {16, 20, 24, 32, 40, 48, 64, 96, 128, 256}:
            errors.append(f"{icon} frames wrong: {sorted(frames)}")

    # Tray menu model 1: WPF status card, never the dry WinForms
    # ContextMenuStrip; direct VPN/Proxy buttons, keyboard close.
    main_cs = (APP / "MainWindow.xaml.cs").read_text(encoding="utf-8")
    tray_xaml = (APP / "TrayMenuWindow.xaml").read_text(encoding="utf-8")
    tray_cs = (APP / "TrayMenuWindow.xaml.cs").read_text(encoding="utf-8")
    if "ContextMenuStrip" in main_cs or "ToolStripMenuItem" in main_cs:
        errors.append("tray menu must stay the WPF model-1 card")
    for needle in ("TrayLogoLockup", "StatusText", "VpnButton", "ProxyButton",
                   "SettingsButton", "GuideButton", "ExitButton"):
        if needle not in tray_xaml:
            errors.append(f"tray model-1 card missing {needle}")
    for needle in ("Key.Escape", "A11y.Selected", "tray_connected"):
        if needle not in tray_cs and needle not in main_cs:
            errors.append(f"tray model-1 behaviour missing {needle}")

    csproj = APP / "UnbarWindows.csproj"
    tree = ET.parse(csproj)
    ns = {"msb": "http://schemas.microsoft.com/developer/msbuild/2003"}
    listed = set()
    for tag in ("Compile", "Page", "ApplicationDefinition", "Resource"):
        for element in tree.getroot().findall(f".//msb:{tag}", ns):
            include = element.get("Include")
            if not include:
                continue
            listed.add(include.replace("\\", "/"))
            if not (APP / include.replace("\\", "/")).exists():
                errors.append(f"csproj lists missing file {include}")
    for path in sorted(APP.rglob("*")):
        if path.suffix in (".cs", ".xaml"):
            relative = path.relative_to(APP).as_posix()
            if relative not in listed:
                errors.append(f"{relative} is not listed in the csproj")

    if errors:
        for error in errors:
            print("FAIL", error)
        print(f"check_static: {len(errors)} failure(s)")
        return 1
    print(
        f"check_static: OK ({len(fa)} string keys, "
        f"{len(referenced)} referenced)"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
