<#
.SYNOPSIS
  Standalone complete uninstaller for Unbar for Windows (all versions).

.DESCRIPTION
  Removes every Unbar installation on this computer, including broken
  or half-removed ones whose built-in uninstaller no longer runs:

    1. Restores the previous system proxy for the current user
       (fail-closed: if another user's proxy still points at Unbar,
       removal stops before anything is deleted, unless -Force).
    2. Stops and deletes the UnbarVpnService service and runs its
       cleanup (WFP kill-switch rules, routes, DNS, journal).
    3. Stops Unbar processes (UI, core, VPN bridge, service).
    4. Deletes install folders (all-users and per-user, every
       profile), %APPDATA%\Unbar, %LOCALAPPDATA%\Unbar and
       %ProgramData%\Unbar for every user profile.
    5. Deletes Desktop / Start-menu shortcuts, the autostart (Run)
       entry, the Apps & features (Uninstall) registry entries and
       Windows Firewall rules created for Unbar executables.

  Only paths and registry entries that belong to Unbar are touched:
  an install folder is deleted only if it contains Unbar files
  (UnbarWindows.exe, unbar-core*.exe, unins000.exe, ...), and data
  folders are the fixed "...\Unbar" folders. Nothing else is removed.

  Run it from anywhere (Desktop, Downloads, USB). It asks for
  administrator rights only when an all-users install or the VPN
  service is present. A log is written next to the script when
  possible, otherwise to %TEMP%.

.PARAMETER Force
  Continue even if another user's system proxy could not be
  restored, or the VPN cleanup tool fails. That user's proxy may
  keep pointing at a removed Unbar until they fix it manually.

.PARAMETER Yes
  Do not ask for confirmation.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Unbar-Uninstaller.ps1
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$Force,
    [switch]$Yes,
    # Internal: set on the elevated re-launch after the current
    # user's proxy has already been restored unelevated.
    [switch]$ElevatedPhase
)

$ErrorActionPreference = 'Continue'
$AppId = '{0B420930-F8DE-4940-851A-A9E95B5B357A}'
$ServiceName = 'UnbarVpnService'
$ProcessNames = @('UnbarWindows', 'unbar-core', 'unbar-core-386',
    'unbar-core-arm64', 'unbar-vpn-service', 'unbar-vpn-service-386',
    'unbar-vpn-service-arm64', 'hev-socks5-tunnel')
$script:Failures = @()

function Write-Log([string]$Message) {
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Write-Host $line
    try { Add-Content -LiteralPath $script:LogPath -Value $line -Encoding UTF8 } catch { }
}
function Add-Failure([string]$Message) {
    $script:Failures += $Message
    Write-Log "FAILED: $Message"
}
function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}
function Get-Profiles {
    # Every real user profile from ProfileList (S-1-5-21-*), plus the
    # current user's profile even if it is not listed there.
    $profiles = @()
    $key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList'
    foreach ($sid in (Get-ChildItem $key -ErrorAction SilentlyContinue)) {
        if ($sid.PSChildName -notmatch '^S-1-5-21-' -or
            $sid.PSChildName -match '\.bak$') { continue }
        $path = (Get-ItemProperty $sid.PSPath -ErrorAction SilentlyContinue).ProfileImagePath
        if (-not $path) { continue }
        $path = [Environment]::ExpandEnvironmentVariables($path)
        if (Test-Path -LiteralPath $path) {
            $profiles += [pscustomobject]@{ Sid = $sid.PSChildName; Path = $path }
        }
    }
    $mine = $env:USERPROFILE
    if ($mine -and -not ($profiles | Where-Object {
            $_.Path -ieq $mine })) {
        $profiles += [pscustomobject]@{ Sid = $null; Path = $mine }
    }
    return $profiles
}
function Get-InstallDirs {
    $dirs = @()
    # Registered installs (both registry views, machine and user).
    foreach ($root in @(
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
            'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall',
            'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
            'HKCU:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
        foreach ($sub in (Get-ChildItem $root -ErrorAction SilentlyContinue)) {
            $p = Get-ItemProperty $sub.PSPath -ErrorAction SilentlyContinue
            if ($sub.PSChildName -ieq "$AppId`_is1" -or
                ($p.DisplayName -match '^Unbar( |$)' -and
                 $p.Publisher -match 'Break The Barriers')) {
                if ($p.InstallLocation) { $dirs += $p.InstallLocation.TrimEnd('\') }
                elseif ($p.UninstallString -match '^"([^"]+)\\unins\d+\.exe"') {
                    $dirs += $Matches[1]
                }
            }
        }
    }
    # Default locations of every version, even if registration is gone.
    foreach ($base in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if ($base) { $dirs += (Join-Path $base 'Unbar') }
    }
    foreach ($profile in Get-Profiles) {
        $dirs += (Join-Path $profile.Path 'AppData\Local\Programs\Unbar')
    }
    # Keep only folders that really hold Unbar files.
    $found = @()
    foreach ($dir in ($dirs | Select-Object -Unique)) {
        if (-not $dir -or $dir.Length -lt 4) { continue }
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        $marker = Get-ChildItem -LiteralPath $dir -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^(UnbarWindows|unbar-core|unbar-vpn-service|unins\d+)\.exe$' } |
            Select-Object -First 1
        if ($marker) { $found += $dir }
        else { Write-Log "Skipping $dir (no Unbar files inside)." }
    }
    return $found
}
function Test-ProxyDirty([string]$RestoreFile) {
    if (-not (Test-Path -LiteralPath $RestoreFile)) { return $false }
    try {
        # Regex, not ConvertFrom-Json: Windows 7 ships PowerShell 2.
        $text = [IO.File]::ReadAllText($RestoreFile)
        return $text -match '"dirty"\s*:\s*true'
    } catch {
        # Unreadable counts as dirty: never guess a proxy is safe.
        return $true
    }
}
function Restore-CurrentUserProxy($InstallDirs) {
    $file = Join-Path $env:APPDATA 'Unbar\proxy-restore.json'
    if (-not (Test-ProxyDirty $file)) {
        Write-Log 'System proxy: nothing to restore for the current user.'
        return $true
    }
    foreach ($dir in $InstallDirs) {
        $exe = Join-Path $dir 'UnbarWindows.exe'
        if (-not (Test-Path -LiteralPath $exe)) { continue }
        Write-Log "Restoring the previous system proxy via $exe ..."
        $proc = Start-Process -FilePath $exe -ArgumentList '--restore-system-proxy' `
            -WorkingDirectory $dir -WindowStyle Hidden -Wait -PassThru
        if ($proc.ExitCode -eq 0 -and -not (Test-ProxyDirty $file)) {
            Write-Log 'System proxy restored.'
            return $true
        }
        Write-Log "Proxy restore exit $($proc.ExitCode); trying the next install."
    }
    # No working app left: if the current WinINet proxy is still the
    # one Unbar applied, turn the proxy off (the previous setting is
    # unrecoverable without the app, but a dead proxy is worse).
    try {
        $text = [IO.File]::ReadAllText($file)
        $applied = $null
        if ($text -match '"applied"\s*:\s*\{[^}]*"proxyServer"\s*:\s*"([^"]*)"') {
            $applied = $Matches[1]
        }
        $inet = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
        $current = (Get-ItemProperty $inet -ErrorAction SilentlyContinue).ProxyServer
        if ($applied -and $current -ieq $applied) {
            Set-ItemProperty $inet -Name ProxyEnable -Value 0
            Write-Log 'System proxy was still pointing at Unbar; switched it off.'
            return $true
        }
        Write-Log 'System proxy no longer matches what Unbar set; left alone.'
        return $true
    } catch {
        Add-Failure "could not restore the system proxy ($($_.Exception.Message))"
        return $false
    }
}
function Remove-Tree([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    if (-not $PSCmdlet.ShouldProcess($Path, 'Delete folder')) { return }
    # Clear read-only attributes that can block deletion.
    Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue |
        ForEach-Object { try { $_.Attributes = 'Normal' } catch { } }
    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $Path) {
        # Locked file: schedule deletion at next reboot.
        $pending = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
        $entries = @()
        try {
            $entries = @((Get-ItemProperty $pending -ErrorAction Stop).PendingFileRenameOperations)
        } catch { }
        Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue |
            Sort-Object { $_.FullName.Length } -Descending |
            ForEach-Object { $entries += "\??\$($_.FullName)"; $entries += '' }
        $entries += "\??\$Path"; $entries += ''
        try {
            New-ItemProperty $pending -Name PendingFileRenameOperations `
                -PropertyType MultiString -Value $entries -Force | Out-Null
            Write-Log "Some files in $Path are locked; they will be deleted on restart."
        } catch {
            Add-Failure "could not delete $Path"
        }
    } else {
        Write-Log "Deleted $Path"
    }
}

# ---- log file -------------------------------------------------------
$scriptDir = $PSScriptRoot
if (-not $scriptDir) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$script:LogPath = Join-Path $scriptDir 'Unbar-Uninstaller.log'
try { Add-Content -LiteralPath $script:LogPath -Value '' -ErrorAction Stop }
catch { $script:LogPath = Join-Path $env:TEMP 'Unbar-Uninstaller.log' }

Write-Log 'Unbar complete uninstaller (all versions) starting.'
$installDirs = @(Get-InstallDirs)
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$profiles = @(Get-Profiles)
Write-Log ("Install folders found: {0}" -f ($installDirs -join '; '))
Write-Log ("VPN service present: {0}" -f [bool]$service)

if (-not $Yes -and -not $ElevatedPhase) {
    Write-Host ''
    Write-Host 'This removes Unbar completely: service, processes, files,'
    Write-Host 'settings, servers, subscriptions, shortcuts and registry entries.'
    $answer = Read-Host 'Continue? [y/N]'
    if ($answer -notmatch '^[yY]') { Write-Log 'Cancelled by user.'; exit 2 }
}

# ---- 1. current user's proxy, unelevated ----------------------------
if (-not $ElevatedPhase) {
    if (-not (Restore-CurrentUserProxy $installDirs) -and -not $Force) {
        Write-Log 'Stopped before removing anything (proxy restore failed).'
        exit 1
    }
}

# ---- elevate when an all-users install / service needs it -----------
$needsAdmin = [bool]$service -or ($installDirs | Where-Object {
        $_ -like "$env:ProgramFiles*" -or
        (${env:ProgramFiles(x86)} -and $_ -like "${env:ProgramFiles(x86)}*") })
if ($needsAdmin -and -not (Test-Admin)) {
    Write-Log 'Administrator rights are needed; re-launching elevated...'
    $self = $PSCommandPath
    if (-not $self) { $self = $MyInvocation.MyCommand.Path }
    $args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        "`"$self`"", '-Yes', '-ElevatedPhase')
    if ($Force) { $args += '-Force' }
    if ($WhatIfPreference) { $args += '-WhatIf' }
    try {
        $proc = Start-Process powershell.exe -ArgumentList $args -Verb RunAs -Wait -PassThru
        exit $proc.ExitCode
    } catch {
        Write-Log 'Elevation was declined; nothing was removed.'
        exit 1
    }
}

# ---- 2. other users' proxies: fail-closed ---------------------------
foreach ($profile in $profiles) {
    if ($profile.Path -ieq $env:USERPROFILE) { continue }
    $file = Join-Path $profile.Path 'AppData\Roaming\Unbar\proxy-restore.json'
    if (Test-ProxyDirty $file) {
        if ($Force) {
            Write-Log "WARNING: $($profile.Path) still has a dirty proxy; continuing (-Force)."
        } else {
            Write-Log "Stopped: the user of $($profile.Path) still has a system proxy pointing at Unbar."
            Write-Log 'Sign in as that user, disconnect in Unbar, turn off "Set system proxy",'
            Write-Log 'exit from the tray, then run this uninstaller again (or use -Force).'
            exit 1
        }
    }
}

# ---- 3. stop service, run its cleanup, delete it --------------------
if ($service) {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop and delete service')) {
        # Disable first so nothing restarts it mid-removal.
        & "$env:SystemRoot\System32\sc.exe" config $ServiceName start= disabled | Out-Null
        if ($service.Status -ne 'Stopped') {
            Write-Log "Stopping $ServiceName ..."
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            try { $service.WaitForStatus('Stopped', '00:00:30') } catch { }
        }
        # WFP rules / routes / DNS / journal cleanup via the
        # installed service executable (native architecture first).
        $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' }
                elseif ([Environment]::Is64BitOperatingSystem) { '' } else { '-386' }
        $cleanupOk = $false
        foreach ($dir in $installDirs) {
            foreach ($name in @("unbar-vpn-service$arch.exe",
                    'unbar-vpn-service.exe', 'unbar-vpn-service-arm64.exe',
                    'unbar-vpn-service-386.exe')) {
                $exe = Join-Path $dir $name
                if (-not (Test-Path -LiteralPath $exe)) { continue }
                Write-Log "Running VPN cleanup: $exe cleanup"
                $proc = Start-Process -FilePath $exe `
                    -ArgumentList @('cleanup', "`"$dir`"") `
                    -WindowStyle Hidden -Wait -PassThru
                if ($proc.ExitCode -eq 0) { $cleanupOk = $true; break }
                Write-Log "Cleanup exit $($proc.ExitCode); trying another copy."
            }
            if ($cleanupOk) { break }
        }
        if (-not $cleanupOk) {
            if ($Force) {
                Write-Log 'WARNING: VPN cleanup failed; continuing (-Force). Restart Windows afterwards.'
            } else {
                Add-Failure 'VPN cleanup (WFP/routes/DNS) failed; service left in place'
                Write-Log 'Restart Windows and run this uninstaller again, or use -Force.'
                exit 1
            }
        }
        & "$env:SystemRoot\System32\sc.exe" delete $ServiceName | Out-Null
        Start-Sleep -Seconds 1
        if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
            Add-Failure "service $ServiceName could not be deleted"
        } else {
            Write-Log "Service $ServiceName deleted."
        }
    }
}

# ---- 4. stop every Unbar process ------------------------------------
foreach ($name in $ProcessNames) {
    Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        # hev-socks5-tunnel is a generic name: only kill it when it
        # runs from an Unbar install folder.
        if ($name -eq 'hev-socks5-tunnel') {
            $path = $null
            try { $path = $_.Path } catch { }
            if (-not $path -or -not ($installDirs | Where-Object {
                    $path -like "$_\*" })) { return }
        }
        if ($PSCmdlet.ShouldProcess("$name (PID $($_.Id))", 'Stop process')) {
            Write-Log "Stopping $name (PID $($_.Id))..."
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
Start-Sleep -Seconds 1

# ---- 5. firewall rules for Unbar executables ------------------------
try {
    $fw = New-Object -ComObject HNetCfg.FwPolicy2
    foreach ($rule in @($fw.Rules)) {
        $app = $rule.ApplicationName
        if ($app -and ($installDirs | Where-Object { $app -like "$_\*" })) {
            if ($PSCmdlet.ShouldProcess($rule.Name, 'Delete firewall rule')) {
                $fw.Rules.Remove($rule.Name)
                Write-Log "Deleted firewall rule '$($rule.Name)' ($app)."
            }
        }
    }
} catch {
    Write-Log "Firewall rule cleanup skipped: $($_.Exception.Message)"
}

# ---- 6. registry: autostart + Apps & features entries ---------------
$runKeys = @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
             'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run',
             'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run')
foreach ($sid in (Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue)) {
    if ($sid.PSChildName -match '^S-1-5-21-') {
        $runKeys += "Registry::HKEY_USERS\$($sid.PSChildName)\Software\Microsoft\Windows\CurrentVersion\Run"
    }
}
foreach ($key in $runKeys) {
    $value = (Get-ItemProperty $key -ErrorAction SilentlyContinue).Unbar
    if ($value -and $PSCmdlet.ShouldProcess("$key\Unbar", 'Delete autostart entry')) {
        Remove-ItemProperty $key -Name Unbar -ErrorAction SilentlyContinue
        Write-Log "Deleted autostart entry $key\Unbar."
    }
}
foreach ($root in @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKCU:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
    foreach ($sub in (Get-ChildItem $root -ErrorAction SilentlyContinue)) {
        $p = Get-ItemProperty $sub.PSPath -ErrorAction SilentlyContinue
        if ($sub.PSChildName -ieq "$AppId`_is1" -or
            ($p.DisplayName -match '^Unbar( |$)' -and
             $p.Publisher -match 'Break The Barriers')) {
            if ($PSCmdlet.ShouldProcess($sub.PSPath, 'Delete uninstall entry')) {
                Remove-Item $sub.PSPath -Recurse -Force -ErrorAction SilentlyContinue
                Write-Log "Deleted registry entry $($sub.PSPath)."
            }
        }
    }
}
# Leftover service registration if sc.exe delete was not enough.
$svcKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
if ((Test-Path $svcKey) -and -not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    if ($PSCmdlet.ShouldProcess($svcKey, 'Delete leftover service key')) {
        Remove-Item $svcKey -Recurse -Force -ErrorAction SilentlyContinue
        Write-Log "Deleted leftover service registry key."
    }
}

# ---- 7. shortcuts ----------------------------------------------------
$shortcutDirs = @(
    (Join-Path $env:PUBLIC 'Desktop'),
    (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'),
    (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Unbar'))
foreach ($profile in $profiles) {
    $shortcutDirs += (Join-Path $profile.Path 'Desktop')
    $shortcutDirs += (Join-Path $profile.Path 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs')
    $shortcutDirs += (Join-Path $profile.Path 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Unbar')
    $shortcutDirs += (Join-Path $profile.Path 'AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar')
}
$shell = New-Object -ComObject WScript.Shell
foreach ($dir in ($shortcutDirs | Select-Object -Unique)) {
    if (-not (Test-Path -LiteralPath $dir)) { continue }
    foreach ($lnk in (Get-ChildItem -LiteralPath $dir -Filter '*.lnk' -ErrorAction SilentlyContinue)) {
        $target = $null
        try { $target = $shell.CreateShortcut($lnk.FullName).TargetPath } catch { }
        $isUnbar = ($lnk.Name -ieq 'Unbar.lnk') -or
            ($target -and ($installDirs | Where-Object { $target -like "$_\*" }))
        if ($isUnbar -and $PSCmdlet.ShouldProcess($lnk.FullName, 'Delete shortcut')) {
            Remove-Item -LiteralPath $lnk.FullName -Force -ErrorAction SilentlyContinue
            Write-Log "Deleted shortcut $($lnk.FullName)."
        }
    }
    if ((Split-Path $dir -Leaf) -ieq 'Unbar' -and
        -not (Get-ChildItem -LiteralPath $dir -Force -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue
    }
}

# ---- 8. files and data folders --------------------------------------
foreach ($dir in $installDirs) { Remove-Tree $dir }
foreach ($profile in $profiles) {
    Remove-Tree (Join-Path $profile.Path 'AppData\Roaming\Unbar')
    Remove-Tree (Join-Path $profile.Path 'AppData\Local\Unbar')
    Remove-Tree (Join-Path $profile.Path 'AppData\Local\Programs\Unbar')
}
Remove-Tree (Join-Path $env:ProgramData 'Unbar')
Remove-Tree (Join-Path $env:APPDATA 'Unbar')
Remove-Tree (Join-Path $env:LOCALAPPDATA 'Unbar')

# ---- report ----------------------------------------------------------
if ($script:Failures.Count -gt 0) {
    Write-Log ("Finished with {0} failure(s): {1}" -f
        $script:Failures.Count, ($script:Failures -join '; '))
    Write-Log "Log: $script:LogPath"
    exit 1
}
Write-Log 'Unbar was removed completely. Restart Windows to clear any locked files.'
Write-Log "Log: $script:LogPath"
exit 0
