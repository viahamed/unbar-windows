#define MyAppName "Unbar"
#define MyAppVersion "1.1.1"
#define MyAppPublisher "Break The Barriers"
#define MyAppExeName "UnbarWindows.exe"
#define MyServiceName "UnbarVpnService"
#define MyServiceDisplayName "Unbar VPN Service"

; Unbar 1.1.1 installer. This script only builds an installer;
; it does not publish anything.
[Setup]
AppId={{0B420930-F8DE-4940-851A-A9E95B5B357A}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={code:GetDefaultDirName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
; Let the user choose at startup: install only for me (the default
; above: %LOCALAPPDATA%\Programs\Unbar, no administrator rights) or
; for all users (Program Files, UAC elevation). Allowing the dialog
; also allows the /CURRENTUSER and /ALLUSERS command-line switches.
; UsePreviousPrivileges (explicit, though it is the default) makes an
; upgrade reuse the mode of the existing installation instead of
; asking again, so an existing per-user install stays per-user and an
; existing all-users install stays all-users.
;
; VPN mode needs the limited UnbarVpnService (LocalSystem, named pipe
; UnbarVpnService-v1). Only an all-users install into the native
; Program Files folder registers it: a LocalSystem service must never
; point at a user-writable directory. A per-user install, a portable
; copy, and an all-users install into a custom folder outside Program
; Files are Proxy-only; the [Code] section warns about the last case
; and never registers the service there. The service is registered
; with automatic start (not demand, not delayed): the unelevated UI
; cannot start a demand-start service, and a delayed start would
; leave VPN unavailable for minutes after boot, while the idle
; service only listens on its named pipe and creates no tunnel,
; routes, DNS changes or firewall rules until the UI asks.
;
; Deliberately no ArchitecturesInstallIn64BitMode: previous builds
; installed in 32-bit install mode, and changing that would make
; Setup treat an upgrade as a different, side-by-side application.
; GetDefaultDirName below still targets the native Program Files
; folder for an all-users install on 64-bit Windows, and the [Code]
; section selects the native-architecture service executable
; (amd64 / 386 / arm64) explicitly.
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousPrivileges=yes
UsePreviousAppDir=yes
; One installer for every architecture and Windows 7 SP1 through 11:
; x86, x64 and ARM64 all run this 32-bit setup (ARM64 under emulation)
; and all three cores, services and VPN bridges are installed; the
; app and this script pick the native ones. Plain Windows 8 is not
; blocked here so the .NET check below can explain that 8.1 is
; required instead of failing silently.
ArchitecturesAllowed=x86compatible x64compatible arm64
MinVersion=6.1sp1
; The app holds this exact single-instance mutex for its whole lifetime
; (App.xaml.cs). Setup and Uninstall check it at startup and will not
; proceed until the user exits Unbar from the tray, so an old tray
; instance cannot keep running and shadow the newly installed build,
; and a live VPN session is disconnected by the user before files are
; replaced. The Local\ namespace matches the app's mutex in the same
; Windows session. An all-users install run from a different session
; cannot see another session's mutex; CloseApplications is a second
; layer for a process that starts after the mutex check or otherwise
; locks one of the executables. The app does not call
; RegisterApplicationRestart, so do not claim Restart Manager can
; relaunch it; the user starts the new build explicitly after setup.
; The VPN service itself is stopped (and its WFP/routes/DNS cleaned
; up) in PrepareToInstall / InitializeUninstall below, before any
; service or bridge file is overwritten or deleted.
AppMutex=Local\UnbarWindows
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
OutputDir=..\dist-installer
OutputBaseFilename=Unbar-Setup-1.1.1
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\windows\UnbarWindows\Assets\unbar.ico
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion=1.1.1.0
VersionInfoProductVersion=1.1.1.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=Unbar for Windows installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: checkedonce

[Files]
; Service executables first: PrepareToInstall extracts the native
; one with ExtractTemporaryFile to run the NEW cleanup tool when
; upgrading over an existing all-users install, so a broken
; installed cleanup binary cannot block the upgrade. Under solid
; compression, extracting a file near the top avoids decompressing
; everything listed above it first.
Source: "..\dist\unbar-vpn-service.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-vpn-service-386.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-vpn-service-arm64.exe"; DestDir: "{app}"; Flags: ignoreversion
; The same payload is installed in both modes (as in the portable
; zip). In a per-user install the service/bridge files are present
; but never registered or started, and VPN stays unavailable until
; an all-users Program Files install provides the service.
Source: "..\dist\UnbarWindows.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core-386.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core-arm64.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\vpn\amd64\hev-socks5-tunnel.exe"; DestDir: "{app}\vpn\amd64"; Flags: ignoreversion
Source: "..\dist\vpn\amd64\wintun.dll"; DestDir: "{app}\vpn\amd64"; Flags: ignoreversion
Source: "..\dist\vpn\386\hev-socks5-tunnel.exe"; DestDir: "{app}\vpn\386"; Flags: ignoreversion
Source: "..\dist\vpn\386\wintun.dll"; DestDir: "{app}\vpn\386"; Flags: ignoreversion
Source: "..\dist\vpn\arm64\hev-socks5-tunnel.exe"; DestDir: "{app}\vpn\arm64"; Flags: ignoreversion
Source: "..\dist\vpn\arm64\wintun.dll"; DestDir: "{app}\vpn\arm64"; Flags: ignoreversion
Source: "..\dist\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Unbar"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\Unbar"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
; Finish-page checkbox (checked by default; the user can uncheck it).
; AppMutex above has already required any running instance to exit, so
; launching here starts the newly installed build. runascurrentuser
; keeps it unelevated even after an all-users install, and skipifsilent means
; a silent install never launches the app.
Filename: "{app}\{#MyAppExeName}"; Description: "Run Unbar"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent runascurrentuser

[Code]
const
  DotNet48MinimumRelease = 528040;
  DotNet48DownloadUrl = 'https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48';
  ServiceName = '{#MyServiceName}';
  ServiceDisplayName = '{#MyServiceDisplayName}';

var
  { Set when pre-install cleanup failed and the user chose to
    continue anyway; CurStepChanged retries cleanup with the
    newly installed tool before registering the service. }
  CleanupFailedBeforeInstall: Boolean;

function GetDefaultDirName(Param: string): string;
begin
  if IsAdminInstallMode then
  begin
    if IsWin64 then
      Result := ExpandConstant('{commonpf64}\Unbar')
    else
      Result := ExpandConstant('{commonpf}\Unbar');
  end
  else
    Result := ExpandConstant('{localappdata}\Programs\Unbar');
end;

function IsDotNetFramework48Installed: Boolean;
var
  Release: Cardinal;
begin
  Result := False;

  if IsWin64 then
  begin
    if RegQueryDWordValue(HKLM64,
      'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full',
      'Release', Release) then
      Result := Release >= DotNet48MinimumRelease;
  end
  else
  begin
    if RegQueryDWordValue(HKLM,
      'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full',
      'Release', Release) then
      Result := Release >= DotNet48MinimumRelease;
  end;
end;

function InitializeSetup: Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;

  if not IsDotNetFramework48Installed then
  begin
    if not WizardSilent then
    begin
      if MsgBox(
        'Unbar requires Microsoft .NET Framework 4.8, which is not installed on this computer. ' +
        'It runs on Windows 7 SP1, 8.1, 10 and 11 (plain Windows 8 must be upgraded to 8.1 first).' +
        Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Download .NET Framework 4.8 from Microsoft:' + Chr(13) + Chr(10) +
        DotNet48DownloadUrl + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Open the download page now?',
        mbError, MB_YESNO) = IDYES then
      begin
        ShellExec('open', DotNet48DownloadUrl, '', '', SW_SHOWNORMAL,
          ewNoWait, ErrorCode);
      end;
    end;

    Result := False;
  end;
end;

{ --- VPN service helpers -------------------------------------------
  All service control goes through the fixed system sc.exe with fixed
  arguments; the only variable part is the quoted, native-architecture
  service path under Program Files. Every exit code is checked and
  logged. sc.exe output is captured through a redirect into Setup's
  own temp folder only where the service state or configured binary
  path must be read. }

function ScExePath: string;
begin
  { The sys constant is System32 (SysWOW64 for this 32-bit setup on 64-bit
    Windows, including ARM64 emulation); both contain sc.exe, which
    can manage services of any architecture. }
  Result := ExpandConstant('{sys}\sc.exe');
end;

function NativeServiceExeName: string;
begin
  if IsArm64 then
    Result := 'unbar-vpn-service-arm64.exe'
  else if IsWin64 then
    Result := 'unbar-vpn-service.exe'
  else
    Result := 'unbar-vpn-service-386.exe';
end;

function NativeProgramFilesDir: string;
begin
  if IsWin64 then
    Result := ExpandConstant('{commonpf64}')
  else
    Result := ExpandConstant('{commonpf}');
end;

function IsPathUnderDir(Path: string; Dir: string): Boolean;
var
  P, D: string;
begin
  P := Lowercase(AddBackslash(Path));
  D := Lowercase(AddBackslash(Dir));
  Result := Pos(D, P) = 1;
end;

function IsUnderNativeProgramFiles(Path: string): Boolean;
begin
  Result := IsPathUnderDir(Path, NativeProgramFilesDir);
end;

function RunSc(Params: string; var ResultCode: Integer): Boolean;
begin
  ResultCode := -1;
  Result := Exec(ScExePath, Params, '', SW_HIDE,
    ewWaitUntilTerminated, ResultCode);
  if Result then
    Log('sc.exe ' + Params + ' -> exit ' + IntToStr(ResultCode))
  else
    Log('sc.exe ' + Params + ' -> could not start');
end;

function RunScCapture(Params: string; var Output: string;
  var ResultCode: Integer): Boolean;
var
  OutFile, CmdParams: string;
  RawOutput: AnsiString;
begin
  Output := '';
  ResultCode := -1;
  OutFile := ExpandConstant('{tmp}\unbar-sc-output.txt');
  DeleteFile(OutFile);
  CmdParams := '/C ""' + ScExePath + '" ' + Params +
    ' > "' + OutFile + '" 2>&1"';
  Result := Exec(ExpandConstant('{cmd}'), CmdParams, '', SW_HIDE,
    ewWaitUntilTerminated, ResultCode);
  if Result then
  begin
    Log('sc.exe ' + Params + ' -> exit ' + IntToStr(ResultCode));
    if LoadStringFromFile(OutFile, RawOutput) then
      Output := RawOutput;
    DeleteFile(OutFile);
  end
  else
    Log('sc.exe ' + Params + ' -> could not start');
end;

{ Returns True when the query itself worked. Exists=False with
  Result=True means sc.exe reported 1060 (service does not exist).
  State is RUNNING / STOPPED / START_PENDING / STOP_PENDING / ''. }
function QueryService(var Exists: Boolean; var State: string): Boolean;
var
  Output, Upper: string;
  ResultCode: Integer;
begin
  Exists := False;
  State := '';
  Result := RunScCapture('query ' + ServiceName, Output, ResultCode);
  if not Result then
    Exit;
  if ResultCode = 1060 then
  begin
    Result := True;
    Exit;
  end;
  if ResultCode <> 0 then
  begin
    Result := False;
    Exit;
  end;
  Exists := True;
  Upper := Uppercase(Output);
  if Pos('STOP_PENDING', Upper) > 0 then
    State := 'STOP_PENDING'
  else if Pos('START_PENDING', Upper) > 0 then
    State := 'START_PENDING'
  else if Pos('RUNNING', Upper) > 0 then
    State := 'RUNNING'
  else if Pos('STOPPED', Upper) > 0 then
    State := 'STOPPED';
  Result := True;
end;

function WaitForServiceState(TargetState: string;
  TimeoutSeconds: Integer): Boolean;
var
  Exists: Boolean;
  State: string;
  I: Integer;
begin
  Result := False;
  for I := 1 to TimeoutSeconds * 2 do
  begin
    if QueryService(Exists, State) and Exists and
      (State = TargetState) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(500);
  end;
  if QueryService(Exists, State) and Exists and
    (State = TargetState) then
    Result := True;
end;

function WaitForServiceGone(TimeoutSeconds: Integer): Boolean;
var
  Exists: Boolean;
  State: string;
  I: Integer;
begin
  Result := False;
  for I := 1 to TimeoutSeconds * 2 do
  begin
    if QueryService(Exists, State) and (not Exists) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(500);
  end;
end;

{ Stop the service if it exists and wait until it is really stopped,
  so no service/bridge file is locked and no tunnel is live while
  files are replaced or deleted. }
function StopServiceAndWait(var ErrorText: string): Boolean;
var
  Exists: Boolean;
  State: string;
  ResultCode: Integer;
begin
  Result := True;
  ErrorText := '';
  if not QueryService(Exists, State) then
  begin
    ErrorText := 'Could not query the ' + ServiceDisplayName + '.';
    Result := False;
    Exit;
  end;
  if not Exists then
    Exit;
  if State = 'STOPPED' then
    Exit;
  if not RunSc('stop ' + ServiceName, ResultCode) then
  begin
    ErrorText := 'Could not run sc.exe to stop the ' +
      ServiceDisplayName + '.';
    Result := False;
    Exit;
  end;
  { 0 = stop requested, 1062 = already stopped. Anything else is
    only fatal if the service does not reach STOPPED below. }
  if not WaitForServiceState('STOPPED', 30) then
  begin
    ErrorText := 'The ' + ServiceDisplayName +
      ' did not stop within 30 seconds (sc.exe exit ' +
      IntToStr(ResultCode) + ').';
    Result := False;
  end;
end;

{ Stop the service and keep it stopped: clear its failure-restart
  actions and set it disabled first, so a crash-looping service
  (for example one that panics at startup) cannot restart itself
  in the middle of cleanup, file replacement or uninstall. An
  upgrade re-registers it as automatic in CurStepChanged; an
  uninstall deletes it. }
function QuiesceServiceAndWait(var ErrorText: string): Boolean;
var
  Exists: Boolean;
  State: string;
  ResultCode: Integer;
begin
  Result := True;
  ErrorText := '';
  if not QueryService(Exists, State) then
  begin
    ErrorText := 'Could not query the ' + ServiceDisplayName + '.';
    Result := False;
    Exit;
  end;
  if not Exists then
    Exit;
  { Best effort: even if these two fail, the stop below is what
    matters most, and cleanup retries cover a restart race. }
  RunSc('failure ' + ServiceName + ' reset= 0 actions= ""', ResultCode);
  RunSc('config ' + ServiceName + ' start= disabled', ResultCode);
  Result := StopServiceAndWait(ErrorText);
end;

{ The binary path the service is currently registered with, from
  "sc.exe qc". Empty when it cannot be read or parsed. }
function RegisteredServiceExePath: string;
var
  Output, Rest: string;
  ResultCode, P, Q: Integer;
begin
  Result := '';
  if not RunScCapture('qc ' + ServiceName, Output, ResultCode) then
    Exit;
  if ResultCode <> 0 then
    Exit;
  P := Pos('BINARY_PATH_NAME', Uppercase(Output));
  if P = 0 then
    Exit;
  Rest := Copy(Output, P, Length(Output));
  P := Pos(':', Rest);
  if P = 0 then
    Exit;
  Rest := Trim(Copy(Rest, P + 1, Length(Rest)));
  if (Length(Rest) > 0) and (Rest[1] = '"') then
  begin
    Q := Pos('"', Copy(Rest, 2, Length(Rest)));
    if Q > 0 then
      Result := Copy(Rest, 2, Q - 1);
  end
  else
  begin
    P := Pos('.exe', Lowercase(Rest));
    if P > 0 then
      Result := Copy(Rest, 1, P + 3);
  end;
end;

{ Pick the executable whose "cleanup" command may be run elevated:
  the native service exe in the app folder, or the exe the service is
  registered with -- but only when it lives under the native Program
  Files folder. An exe in a user-writable folder is never executed
  with administrator rights, whatever the service registration says.
  Empty result means no trustworthy cleanup tool was found. }
function FindCleanupExe(AppDir: string): string;
var
  Candidate: string;
begin
  Result := '';
  Candidate := AddBackslash(AppDir) + NativeServiceExeName;
  if FileExists(Candidate) and IsUnderNativeProgramFiles(Candidate) then
  begin
    Result := Candidate;
    Exit;
  end;
  Candidate := RegisteredServiceExePath;
  if (Candidate <> '') and FileExists(Candidate) and
    IsUnderNativeProgramFiles(Candidate) then
    Result := Candidate;
end;

{ Run one cleanup executable (with the installed folder as its
  argument, so a bundled copy extracted to the temp folder still knows where
  the installed hev bridge lives), retrying briefly: BFE can be
  busy for a moment while the service stops. Its stderr is
  captured into Setup's log: a bare "exit 1" with the reason
  thrown away is what made the 2026-12-26 install/uninstall
  block undiagnosable from the user's screenshots. }
function RunCleanupExe(CleanupExe: string; InstallDir: string;
  var ErrorText: string): Boolean;
var
  Attempt, ResultCode: Integer;
  OutFile, CmdParams, Output: string;
  RawOutput: AnsiString;
begin
  Result := False;
  ErrorText := '';
  OutFile := ExpandConstant('{tmp}\unbar-cleanup-output.txt');
  for Attempt := 1 to 3 do
  begin
    DeleteFile(OutFile);
    CmdParams := '/C ""' + CleanupExe + '" cleanup "' + InstallDir +
      '" > "' + OutFile + '" 2>&1"';
    if not Exec(ExpandConstant('{cmd}'), CmdParams, '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      ErrorText := 'Could not run "' + CleanupExe + ' cleanup".';
      Exit;
    end;
    Output := '';
    if LoadStringFromFile(OutFile, RawOutput) then
      Output := Trim(RawOutput);
    DeleteFile(OutFile);
    Log('"' + CleanupExe + '" cleanup (attempt ' +
      IntToStr(Attempt) + ') -> exit ' + IntToStr(ResultCode) +
      '; output: ' + Output);
    if ResultCode = 0 then
    begin
      Result := True;
      ErrorText := '';
      Exit;
    end;
    ErrorText := '"' + CleanupExe + ' cleanup" failed with exit ' +
      IntToStr(ResultCode) + '.';
    if Attempt < 3 then
      Sleep(750);
  end;
end;

{ The cleanup executable bundled in this setup, extracted to
  the temp folder. Empty when extraction is not possible (for example in
  the uninstaller, which carries no payload). }
function BundledCleanupExe: string;
var
  Candidate: string;
begin
  Result := '';
  Candidate := ExpandConstant('{tmp}\') + NativeServiceExeName;
  try
    ExtractTemporaryFile(NativeServiceExeName);
  except
    Log('Could not extract bundled cleanup tool: ' +
      GetExceptionMessage);
    Exit;
  end;
  if FileExists(Candidate) then
    Result := Candidate;
end;

{ Remove the kill-switch WFP rules, routes and DNS. This must
  happen before the service is stopped for good, replaced or
  deleted; otherwise a held kill switch would keep blocking
  traffic with nothing left to clear it.

  On upgrade (AllowBundled) the NEW cleanup tool bundled in this
  setup runs first: the installed copy may be exactly what is
  broken (a startup panic in beta1/beta2 made every cleanup exit
  with code 2 and blocked both uninstall and upgrade). The
  installed Program Files copy is the fallback. On uninstall
  there is no payload to extract, so only the installed copy
  runs -- which is the fixed one once this version is installed. }
function RunServiceCleanup(AppDir: string; AllowBundled: Boolean;
  var ErrorText: string): Boolean;
var
  InstalledExe, BundledExe, InstallDir: string;
begin
  Result := True;
  ErrorText := '';
  InstalledExe := FindCleanupExe(AppDir);
  if InstalledExe <> '' then
    InstallDir := ExtractFileDir(InstalledExe)
  else
    InstallDir := AppDir;
  if AllowBundled then
  begin
    BundledExe := BundledCleanupExe;
    if (BundledExe <> '') and
      RunCleanupExe(BundledExe, InstallDir, ErrorText) then
      Exit;
    if BundledExe <> '' then
      Log('Bundled cleanup failed (' + ErrorText +
        '); trying the installed copy.');
  end;
  if InstalledExe = '' then
  begin
    if ErrorText <> '' then
    begin
      { The bundled tool ran and failed; that is a real failure,
        not a missing tool. }
      Result := False;
      Exit;
    end;
    Log('No Program Files cleanup executable found for ' +
      ServiceName + '; skipping cleanup.');
    ErrorText := 'nocleanup';
    Exit;
  end;
  Result := RunCleanupExe(InstalledExe, InstallDir, ErrorText);
end;

function DeleteServiceAndWait(var ErrorText: string): Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  ErrorText := '';
  if not RunSc('delete ' + ServiceName, ResultCode) then
  begin
    ErrorText := 'Could not run sc.exe to delete the ' +
      ServiceDisplayName + '.';
    Result := False;
    Exit;
  end;
  { 0 = deleted, 1060 = already gone, 1072 = marked for deletion
    (completes when the last handle closes). }
  if (ResultCode <> 0) and (ResultCode <> 1060) and
    (ResultCode <> 1072) then
  begin
    ErrorText := 'Deleting the ' + ServiceDisplayName +
      ' failed (sc.exe exit ' + IntToStr(ResultCode) + ').';
    Result := False;
    Exit;
  end;
  if not WaitForServiceGone(15) then
    Log(ServiceName + ' is marked for deletion but still visible; ' +
      'continuing.');
end;

{ Register or repair the service and start it. Automatic start, not
  demand or delayed: see the [Setup] comment. Failure actions restart
  it so a crash does not silently drop the kill switch. }
function RegisterAndStartService(AppDir: string;
  var ErrorText: string): Boolean;
var
  Exists: Boolean;
  State, ExePath, BinPathParam: string;
  ResultCode: Integer;
begin
  Result := False;
  ErrorText := '';
  ExePath := AddBackslash(AppDir) + NativeServiceExeName;
  if not FileExists(ExePath) then
  begin
    ErrorText := 'The VPN service executable is missing: ' + ExePath;
    Exit;
  end;
  if not QueryService(Exists, State) then
  begin
    ErrorText := 'Could not query the ' + ServiceDisplayName + '.';
    Exit;
  end;
  { sc.exe needs a space after each "option=" and the binary path
    itself quoted, because Program Files contains spaces. }
  BinPathParam := 'binPath= "\"' + ExePath + '\"" start= auto ' +
    'obj= LocalSystem DisplayName= "' + ServiceDisplayName + '"';
  if Exists then
  begin
    if not RunSc('config ' + ServiceName + ' ' + BinPathParam,
      ResultCode) or (ResultCode <> 0) then
    begin
      ErrorText := 'Repairing the ' + ServiceDisplayName +
        ' registration failed (sc.exe exit ' +
        IntToStr(ResultCode) + ').';
      Exit;
    end;
  end
  else
  begin
    if not RunSc('create ' + ServiceName + ' ' + BinPathParam,
      ResultCode) or (ResultCode <> 0) then
    begin
      ErrorText := 'Registering the ' + ServiceDisplayName +
        ' failed (sc.exe exit ' + IntToStr(ResultCode) + ').';
      Exit;
    end;
  end;
  if not RunSc('description ' + ServiceName +
    ' "Limited Unbar VPN service. Creates the Wintun adapter, routes, ' +
    'DNS and kill-switch rules for Unbar VPN mode on request from the ' +
    'Unbar app."', ResultCode) or (ResultCode <> 0) then
  begin
    ErrorText := 'Setting the ' + ServiceDisplayName +
      ' description failed (sc.exe exit ' + IntToStr(ResultCode) + ').';
    Exit;
  end;
  if not RunSc('failure ' + ServiceName +
    ' reset= 86400 actions= restart/5000/restart/5000/restart/30000',
    ResultCode) or (ResultCode <> 0) then
  begin
    ErrorText := 'Setting the ' + ServiceDisplayName +
      ' failure actions failed (sc.exe exit ' +
      IntToStr(ResultCode) + ').';
    Exit;
  end;
  if not RunSc('failureflag ' + ServiceName + ' 1', ResultCode) or
    (ResultCode <> 0) then
  begin
    ErrorText := 'Setting the ' + ServiceDisplayName +
      ' failure flag failed (sc.exe exit ' + IntToStr(ResultCode) + ').';
    Exit;
  end;
  if not RunSc('start ' + ServiceName, ResultCode) then
  begin
    ErrorText := 'Could not run sc.exe to start the ' +
      ServiceDisplayName + '.';
    Exit;
  end;
  { 0 = start requested, 1056 = already running. }
  if (ResultCode <> 0) and (ResultCode <> 1056) then
  begin
    ErrorText := 'Starting the ' + ServiceDisplayName +
      ' failed (sc.exe exit ' + IntToStr(ResultCode) + ').';
    Exit;
  end;
  if not WaitForServiceState('RUNNING', 30) then
  begin
    ErrorText := 'The ' + ServiceDisplayName +
      ' did not reach the running state within 30 seconds.';
    Exit;
  end;
  Result := True;
end;

procedure WarnProxyOnlyNoService(AppDir: string);
begin
  Log('All-users install outside Program Files (' + AppDir +
    '): VPN service not registered, Proxy mode only.');
  if not WizardSilent then
    MsgBox(
      'Unbar was installed for all users, but not into Program Files:' +
      Chr(13) + Chr(10) + AppDir + Chr(13) + Chr(10) + Chr(13) +
      Chr(10) +
      'The VPN service is only registered for a Program Files ' +
      'installation, because a system service must not run from a ' +
      'folder that standard users can write to. This copy provides ' +
      'Proxy mode only. To use VPN mode, run the installer again, ' +
      'choose "for all users" and keep the Program Files folder.',
      mbInformation, MB_OK);
end;

{ Before any file is copied: make the existing service safe to
  replace, and refuse mode switches that would strand it. Returning a
  non-empty string aborts Setup with that message, before anything
  has been overwritten. }
function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  Exists: Boolean;
  State, ErrorText, AppDir: string;
begin
  Result := '';
  NeedsRestart := False;
  AppDir := WizardDirValue;

  if not QueryService(Exists, State) then
  begin
    if IsAdminInstallMode then
    begin
      Result := 'Could not query the ' + ServiceDisplayName +
        '. Setup cannot safely replace it, so nothing was changed. ' +
        'Restart Windows and run the installer again.';
      Exit;
    end;
    { A per-user install cannot manage the service anyway; if the
      query is refused, log it and continue Proxy-only. }
    Log('Could not query ' + ServiceName +
      ' in per-user mode; continuing without touching it.');
    Exists := False;
  end;

  if not IsAdminInstallMode then
  begin
    if Exists then
      Result :=
        'An all-users Unbar installation with the VPN service ' +
        'already exists on this computer. Installing only for the ' +
        'current user would leave that service and its VPN rules ' +
        'behind with no matching app, so Setup stopped and changed ' +
        'nothing.' + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Run the installer again and choose "for all users" to ' +
        'upgrade the existing installation, or uninstall the ' +
        'all-users copy first.';
    Exit;
  end;

  { All-users mode from here. A previous per-user folder reused as
    the install folder would put an all-users install (and possibly
    the service) inside a user profile; refuse with instructions
    instead of silently producing a broken, Proxy-only install. }
  if Pos('\appdata\local\programs\', Lowercase(AddBackslash(AppDir))) > 0 then
  begin
    Result :=
      'The selected folder is the previous per-user installation ' +
      'folder:' + Chr(13) + Chr(10) + AppDir + Chr(13) + Chr(10) +
      Chr(13) + Chr(10) +
      'An all-users installation cannot go there. Run the installer ' +
      'again, choose "for all users" and select the Program Files ' +
      'folder (' + NativeProgramFilesDir + '\Unbar). Nothing was ' +
      'changed.';
    Exit;
  end;

  if Exists then
  begin
    { Upgrade/repair of an all-users install, possibly while the
      kill switch is held: stop the service and clear its WFP
      rules, routes and DNS first. Replacing the service files
      while persistent block rules remain could strand the user
      with blocked traffic and no working cleanup tool. }
    if not QuiesceServiceAndWait(ErrorText) then
    begin
      Result := ErrorText + ' Setup stopped before changing any ' +
        'files. Restart Windows and run the installer again.';
      Exit;
    end;
    if not RunServiceCleanup(AppDir, True, ErrorText) then
    begin
      { Cleanup failure must not block the upgrade forever: the
        installed cleanup tool itself may be the broken part, and
        aborting here left the user unable to install or
        uninstall at all (exit 1, user QA 2026-12-26). The
        service is already stopped and disabled above, so files
        can be replaced safely; CurStepChanged retries cleanup
        with the newly installed tool before the service is
        registered again. Only the user can still stop here. }
      Log('Pre-install cleanup failed (' + ErrorText +
        '); offering to continue the upgrade anyway.');
      if not WizardSilent then
      begin
        if MsgBox(
          ErrorText + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
          'Setup can continue anyway: the VPN service is stopped, ' +
          'the new files will replace the old ones, and cleanup ' +
          'will be retried with the new version before the service ' +
          'starts again. If kill-switch rules still remain after ' +
          'that, traffic may stay blocked until you connect and ' +
          'disconnect in Unbar or restart Windows.' +
          Chr(13) + Chr(10) + Chr(13) + Chr(10) +
          'Continue installing?',
          mbConfirmation, MB_YESNO) <> IDYES then
        begin
          Result := ErrorText + ' Setup stopped before changing ' +
            'any files, so the existing cleanup tool is still ' +
            'in place.';
          Exit;
        end;
      end;
      CleanupFailedBeforeInstall := True;
      ErrorText := '';
    end;
    if ErrorText = 'nocleanup' then
      Log('Continuing install without service cleanup; the ' +
        'repaired service is expected to clear stale VPN rules.');
    if not IsUnderNativeProgramFiles(AppDir) then
    begin
      { Moving to a custom folder: the service must not keep
        pointing at the old Program Files copy, and must not be
        re-registered from a user-writable folder. It was stopped
        and cleaned up above; delete it now. }
      if not DeleteServiceAndWait(ErrorText) then
      begin
        Result := ErrorText + ' Setup stopped before changing any ' +
          'files.';
        Exit;
      end;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorText, AppDir: string;
begin
  if CurStep <> ssPostInstall then
    Exit;
  AppDir := ExpandConstant('{app}');
  if not IsAdminInstallMode then
  begin
    Log('Per-user install: VPN service not registered, Proxy mode only.');
    Exit;
  end;
  if not IsUnderNativeProgramFiles(AppDir) then
  begin
    WarnProxyOnlyNoService(AppDir);
    Exit;
  end;
  if CleanupFailedBeforeInstall then
  begin
    { The pre-install cleanup failed and the user continued:
      retry now with the newly installed cleanup tool, while the
      service is still stopped and disabled, before registering
      it again. A second failure only warns; the install itself
      is already complete and must not be reported as failed. }
    CleanupFailedBeforeInstall := False;
    if RunServiceCleanup(AppDir, False, ErrorText) then
      Log('Post-install cleanup retry succeeded.')
    else
    begin
      Log('Post-install cleanup retry failed: ' + ErrorText);
      if not WizardSilent then
        MsgBox(
          'Unbar was installed, but clearing the old VPN rules ' +
          'failed again:' + Chr(13) + Chr(10) + ErrorText +
          Chr(13) + Chr(10) + Chr(13) + Chr(10) +
          'If traffic stays blocked, open Unbar, connect and ' +
          'disconnect once, or restart Windows.',
          mbError, MB_OK);
    end;
  end;
  if not RegisterAndStartService(AppDir, ErrorText) then
  begin
    Log('VPN service registration failed: ' + ErrorText);
    if not WizardSilent then
      MsgBox(
        ErrorText + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Unbar itself was installed and Proxy mode works, but VPN ' +
        'mode is unavailable until the service is registered. Run ' +
        'the installer again as administrator to repair it.',
        mbError, MB_OK);
  end
  else
    Log(ServiceName + ' registered (automatic start) and running.');
end;

{ Uninstall removes everything (user decision 2026-12-26): the
  system proxy is restored first, then (all-users) the service is
  stopped, its WFP rules/routes/DNS cleared and the service
  deleted, and finally every Unbar data folder is deleted in
  CurUninstallStepChanged -- settings, servers, subscriptions,
  history, usage, logs and the proxy-restore file included.
  Returning False aborts before anything is removed. A per-user
  uninstall cannot delete a service owned by an all-users
  installation (not elevated); it still restores the proxy and
  deletes this user's data. }

{ Restore the previous system proxy without ExecAsOriginalUser:
  Inno Setup forbids that function during uninstall (runtime error
  53:478), and plain Exec from an elevated all-users uninstaller
  would restore the administrator's WinINet settings, not the
  original user's -- a false success that could leave the original
  user pointing at a removed Unbar. So:
  - per-user / unelevated uninstall runs the app's restore mode as
    the same user and checks its exit code;
  - elevated all-users uninstall first scans every real user
    profile's proxy-restore.json. Only if no profile is dirty may
    uninstall proceed. If only the current (elevated) user's file
    is dirty, the restore mode runs for that user and the scan is
    repeated. A dirty or unreadable file in any other profile, or
    a profile list that cannot be read, stops the uninstall before
    anything is removed (fail-closed); that user must sign in,
    disconnect in Unbar and turn off "Set system proxy" first. }
function ProxyRestoreFileDirty(const Path: string;
  var Dirty: Boolean): Boolean;
var
  Content: AnsiString;
  Text: string;
begin
  Dirty := False;
  Result := True;
  if not FileExists(Path) then
    Exit;
  if not LoadStringFromFile(Path, Content) then
  begin
    Log('Proxy-restore file unreadable: ' + Path);
    Result := False;
    Exit;
  end;
  Text := Lowercase(String(Content));
  Dirty := (Pos('"dirty":true', Text) > 0) or
    (Pos('"dirty": true', Text) > 0);
end;

function ScanProxyRestoreFiles(var CurrentDirty: Boolean;
  var OtherDirty: Boolean): Boolean;
var
  RootKey, I: Integer;
  Sids: TArrayOfString;
  Sid, ProfilePath, RestorePath, CurrentPath: string;
  Dirty: Boolean;
begin
  Result := False;
  CurrentDirty := False;
  OtherDirty := False;
  CurrentPath := Lowercase(ExpandConstant(
    '{userappdata}\Unbar\proxy-restore.json'));
  if IsWin64 then
    RootKey := HKLM64
  else
    RootKey := HKLM;
  if not RegGetSubkeyNames(RootKey,
    'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList',
    Sids) then
  begin
    Log('Could not enumerate user profiles for proxy restore.');
    Exit;
  end;
  for I := 0 to GetArrayLength(Sids) - 1 do
  begin
    Sid := Sids[I];
    { Real user accounts only; skip system profiles and .bak
      copies of a profile key. }
    if (Pos('S-1-5-21-', Sid) <> 1) or
       (Pos('.bak', Lowercase(Sid)) > 0) then
      Continue;
    if not RegQueryStringValue(RootKey,
      'SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\' +
      Sid, 'ProfileImagePath', ProfilePath) then
    begin
      Log('Could not read profile path for ' + Sid);
      Exit;
    end;
    StringChangeEx(ProfilePath, '%SystemDrive%',
      ExtractFileDrive(ExpandConstant('{win}')), True);
    StringChangeEx(ProfilePath, '%SystemRoot%',
      ExpandConstant('{win}'), True);
    if not DirExists(ProfilePath) then
      Continue;
    RestorePath := ProfilePath +
      '\AppData\Roaming\Unbar\proxy-restore.json';
    if not ProxyRestoreFileDirty(RestorePath, Dirty) then
      Exit;
    if Dirty then
    begin
      Log('Dirty proxy-restore file: ' + RestorePath);
      if Lowercase(RestorePath) = CurrentPath then
        CurrentDirty := True
      else
        OtherDirty := True;
    end;
  end;
  { The current user's file may live outside the enumerated
    profiles (redirected roaming); check it directly too. }
  if not ProxyRestoreFileDirty(CurrentPath, Dirty) then
    Exit;
  if Dirty then
    CurrentDirty := True;
  Result := True;
end;

function RunProxyRestoreMode: Boolean;
var
  ExePath: string;
  ResultCode: Integer;
begin
  Result := False;
  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  if not FileExists(ExePath) then
  begin
    Log('Unbar exe missing; cannot restore the system proxy.');
    Exit;
  end;
  if not Exec(ExePath, '--restore-system-proxy',
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated,
    ResultCode) then
  begin
    Log('Could not run the system-proxy restore.');
    Exit;
  end;
  Log('System-proxy restore exit ' + IntToStr(ResultCode));
  Result := ResultCode = 0;
end;

function RestoreSystemProxy: Boolean;
var
  CurrentDirty, OtherDirty: Boolean;
begin
  Result := False;
  if (not IsAdminInstallMode) or (not IsAdmin) then
  begin
    { Same user as the app data: restore directly, then prove
      this user's restore file is no longer dirty. }
    if not RunProxyRestoreMode then
      Exit;
    if not ProxyRestoreFileDirty(ExpandConstant(
      '{userappdata}\Unbar\proxy-restore.json'),
      CurrentDirty) then
      Exit;
    Result := not CurrentDirty;
    Exit;
  end;
  if not ScanProxyRestoreFiles(CurrentDirty, OtherDirty) then
    Exit;
  if OtherDirty then
  begin
    Log('Another user still has a dirty proxy-restore file; ' +
      'uninstall stopped before removing anything.');
    Exit;
  end;
  if CurrentDirty then
  begin
    if not RunProxyRestoreMode then
      Exit;
    if not ScanProxyRestoreFiles(CurrentDirty, OtherDirty) then
      Exit;
    if CurrentDirty or OtherDirty then
      Exit;
  end;
  Result := True;
end;
function InitializeUninstall: Boolean;
var
  Exists: Boolean;
  State, ErrorText, AppDir: string;
begin
  Result := True;
  AppDir := ExpandConstant('{app}');
  if not RestoreSystemProxy then
  begin
    if not UninstallSilent then
      MsgBox(
        'Unbar could not restore the previous system proxy ' +
        'settings for every Windows user, so uninstall stopped ' +
        'and nothing was removed. Sign in as the user who used ' +
        'Unbar, open Unbar, disconnect, turn off "Set system ' +
        'proxy", exit from the tray and uninstall again.',
        mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if not IsAdminInstallMode then
  begin
    Log('Per-user uninstall: leaving ' + ServiceName + ' untouched.');
    Exit;
  end;
  if not QueryService(Exists, State) then
  begin
    if not UninstallSilent then
      MsgBox(
        'Could not query the ' + ServiceDisplayName + '. Uninstall ' +
        'stopped so the VPN cleanup tool stays in place. Restart ' +
        'Windows and uninstall again.',
        mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if not Exists then
    Exit;
  if not QuiesceServiceAndWait(ErrorText) then
  begin
    if not UninstallSilent then
      MsgBox(ErrorText + ' Uninstall stopped; nothing was removed.',
        mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if not RunServiceCleanup(AppDir, False, ErrorText) then
  begin
    { Same escape as the installer: a cleanup tool that always
      exits 1 must not make Unbar impossible to uninstall
      (user QA 2026-12-26). Warn plainly and let the user
      choose; continuing still deletes the service and every
      Unbar folder below. }
    Log('Uninstall cleanup failed (' + ErrorText +
      '); offering to continue the uninstall anyway.');
    if not UninstallSilent then
    begin
      if MsgBox(
        ErrorText + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Uninstall can continue anyway and will remove the ' +
        'service and all Unbar files and data. If kill-switch ' +
        'rules still remain, traffic may stay blocked afterwards; ' +
        'restarting Windows, or installing a newer Unbar build ' +
        'and uninstalling that, can clear them.' +
        Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        'Continue uninstalling?',
        mbConfirmation, MB_YESNO) <> IDYES then
      begin
        Result := False;
        Exit;
      end;
    end;
    ErrorText := '';
  end;
  if ErrorText = 'nocleanup' then
  begin
    Log('Uninstalling without service cleanup; WFP rules may remain.');
    if not UninstallSilent then
      MsgBox(
        'The VPN cleanup tool was not found in Program Files, so ' +
        'kill-switch rules, routes or DNS changes could not be ' +
        'cleared automatically. The service will still be removed. ' +
        'If traffic stays blocked afterwards, restart Windows.',
        mbInformation, MB_OK);
  end;
  if not DeleteServiceAndWait(ErrorText) then
  begin
    if not UninstallSilent then
      MsgBox(ErrorText + ' Uninstall stopped; nothing was removed.',
        mbError, MB_OK);
    Result := False;
    Exit;
  end;
  Log(ServiceName + ' stopped, cleaned up and deleted.');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { Delete everything Unbar left behind (user decision
      2026-12-26): autostart entry, this user's roaming and
      local data (settings, servers, subscriptions, history,
      usage, logs, proxy-restore file), the ProgramData VPN
      folder (journal and hev config; needs the elevated
      all-users uninstaller, silently skipped per-user), and
      any files left in the install folder. Other Windows
      users' own %APPDATA%\Unbar folders are theirs and are
      not touched. }
    RegDeleteValue(HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Run', 'Unbar');
    DelTree(ExpandConstant('{userappdata}\Unbar'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\Unbar'), True, True, True);
    DelTree(ExpandConstant('{commonappdata}\Unbar'), True, True, True);
    DelTree(ExpandConstant('{app}'), True, True, True);
    Log('All Unbar data folders deleted.');
  end;
end;
