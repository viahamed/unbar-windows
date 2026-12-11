#define MyAppName "Unbar"
#define MyAppVersion "1.0.5-beta1"
#define MyAppPublisher "Break The Barriers"
#define MyAppExeName "UnbarWindows.exe"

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
; asking again, so an existing per-user install stays per-user.
; Deliberately no ArchitecturesInstallIn64BitMode: previous builds
; installed in 32-bit install mode, and changing that would make
; Setup treat an upgrade as a different, side-by-side application.
; GetDefaultDirName below still targets the native Program Files
; folder for an all-users install on 64-bit Windows.
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousPrivileges=yes
; One installer for every architecture and Windows 7 SP1 through 11:
; x86, x64 and ARM64 all run this 32-bit setup (ARM64 under emulation)
; and all three cores are installed; the app picks the native one.
; Plain Windows 8 is not blocked here so the .NET check below can
; explain that 8.1 is required instead of failing silently.
ArchitecturesAllowed=x86compatible x64compatible arm64
MinVersion=6.1sp1
; The app holds this exact single-instance mutex for its whole lifetime
; (App.xaml.cs). Setup and Uninstall check it at startup and will not
; proceed until the user exits Unbar from the tray, so an old tray
; instance cannot keep running and shadow the newly installed build.
; The Local\ namespace matches the app's mutex in the same Windows
; session. An all-users install run from a different session cannot
; see another session's mutex; CloseApplications is a second
; layer for a process that starts after the mutex check or otherwise
; locks one of the executables. The app does not call
; RegisterApplicationRestart, so do not claim Restart Manager can
; relaunch it; the user starts the new build explicitly after setup.
AppMutex=Local\UnbarWindows
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
OutputDir=..\dist-installer
OutputBaseFilename=Unbar-Setup-1.0.5-beta1
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\windows\UnbarWindows\Assets\unbar.ico
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExeName}
VersionInfoVersion=1.0.5.1
VersionInfoProductVersion=1.0.5.1
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=Unbar for Windows installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: checkedonce

[Files]
Source: "..\dist\UnbarWindows.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core-386.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\unbar-core-arm64.exe"; DestDir: "{app}"; Flags: ignoreversion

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

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { The app owns this value through its Autostart setting. Remove it on
      uninstall so Windows does not keep trying to start a deleted app.
      User settings under %APPDATA%\Unbar are intentionally left in place. }
    RegDeleteValue(HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Run', 'Unbar');
  end;
end;
