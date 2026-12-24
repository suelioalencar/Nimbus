; Nimbus installer (Inno Setup 6). Built by windows\installer\build-installer.ps1 / the GitHub release workflow.
;   ISCC.exe /DAppVersion=1.0.0 /DSourceDir=..\dist\publish Nimbus.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppVersionNumeric
  ; The numeric part only (1.6.7 for 1.6.7-rc1): Windows file versions cannot carry a suffix.
  #define AppVersionNumeric AppVersion
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish"
#endif

[Setup]
AppId={{51EFECD2-A985-4E7B-A90C-ABD2243F8E7B}
AppName=Nimbus
AppVersion={#AppVersion}
AppVerName=Nimbus {#AppVersion}
AppPublisher=Nimbus
VersionInfoVersion={#AppVersionNumeric}
VersionInfoCompany=Guru Swarupa
VersionInfoDescription=Nimbus Setup
VersionInfoProductName=Nimbus
; Per-user install: no administrator rights needed for Nimbus itself.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Nimbus\app
DisableDirPage=yes
DisableProgramGroupPage=yes
DefaultGroupName=Nimbus
UninstallDisplayName=Nimbus
UninstallDisplayIcon={app}\Nimbus.exe
SetupIconFile=..\src\Nimbus\Nimbus.ico
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=Nimbus-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
MinVersion=10.0.19041

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startup";    Description: "Start Nimbus as soon as I sign in (highest priority)"; GroupDescription: "Startup:"
Name: "terminal";   Description: "macOS-style Terminal: Windows Terminal with Command Prompt as the default, translucent look"; GroupDescription: "Terminal and Linux commands:"
Name: "linuxtools"; Description: "Linux commands in Command Prompt (ls, grep, cat, touch, sed, awk, ...) - installs Git for Windows if needed"; GroupDescription: "Terminal and Linux commands:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "configure.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\Nimbus\Nimbus.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\Nimbus"; Filename: "{app}\Nimbus.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Nimbus.ico"; Comment: "macOS-style menu bar, Dock, search and Control Center"

[Run]
Filename: "powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\configure.ps1"" -InstallDir ""{app}""{code:ConfigureArgs}"; \
  StatusMsg: "Setting up Terminal, Linux commands and start-up..."; Flags: runhidden waituntilterminated
; An automatic update (Nimbus itself starts the installer with /restart=1) brings Nimbus back up when it is done.
Filename: "{app}\Nimbus.exe"; Flags: nowait; Check: RestartAfterUpdate
; Starts Nimbus at the end of the setup, also when it runs with /VERYSILENT (no skipifsilent).
Filename: "{app}\Nimbus.exe"; Description: "Start Nimbus now"; Flags: nowait postinstall; Check: not RestartAfterUpdate

[UninstallRun]
Filename: "powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\configure.ps1"" -InstallDir ""{app}"" -Uninstall"; \
  RunOnceId: "NimbusConfigureUninstall"; Flags: runhidden waituntilterminated

[Code]
function RestartAfterUpdate: Boolean;
begin
  Result := ExpandConstant('{param:restart|0}') = '1';
end;

function ConfigureArgs(Param: String): String;
begin
  Result := '';
  if not WizardIsTaskSelected('startup')    then Result := Result + ' -NoAutoStart';
  if not WizardIsTaskSelected('terminal')   then Result := Result + ' -SkipTerminal';
  if not WizardIsTaskSelected('linuxtools') then Result := Result + ' -SkipLinuxTools';
end;

// The PearUI this app used to be (a different AppId, so Windows sees it as another program): it is uninstalled before Nimbus goes in.
const
  OldPearUIUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B1F6D2E-4C1A-4E7B-9A63-5E0C2D4F8A11}_is1';

function OldPearUIUninstallString(var RootKey: Integer): String;
begin
  Result := '';
  RootKey := HKEY_CURRENT_USER;
  if RegQueryStringValue(HKEY_CURRENT_USER, OldPearUIUninstallKey, 'UninstallString', Result) then Exit;
  RootKey := HKEY_LOCAL_MACHINE;
  if RegQueryStringValue(HKEY_LOCAL_MACHINE, OldPearUIUninstallKey, 'UninstallString', Result) then Exit;
  Result := '';
end;

procedure AskToQuit(const ExePath: String);
var
  ResultCode: Integer;
begin
  if FileExists(ExePath) then
    Exec(ExePath, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Stops PearUI, Nimbus and SnowAir (politely first, then by force) so their files can be replaced.
procedure CloseRunningApps;
var
  ResultCode: Integer;
  SnowAirWindow: HWND;
begin
  AskToQuit(ExpandConstant('{app}\Nimbus.exe'));
  AskToQuit(ExpandConstant('{localappdata}\PearUI\app\PearUI.exe'));
  SnowAirWindow := FindWindowByClassName('SnowAirInstance');
  if SnowAirWindow <> 0 then PostMessage(SnowAirWindow, $800C, 0, 0);   // SnowAir's own quit message (WM_APP + 12)
  Sleep(2500);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM Nimbus.exe /IM PearUI.exe /IM SnowAir-Lite.exe /IM SnowAir.exe /IM qlite.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
end;

// Runs the old PearUI uninstaller silently and waits for it to finish (the uninstaller hands over to a copy of itself, so the
// registry entry it removes at the end is what tells us it is done).
procedure UninstallOldPearUI;
var
  Uninstaller: String;
  RootKey, ResultCode, Waited: Integer;
begin
  Uninstaller := RemoveQuotes(OldPearUIUninstallString(RootKey));
  if Uninstaller = '' then Exit;
  if FileExists(Uninstaller) then
  begin
    Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Waited := 0;
    while (Waited < 90000) and RegKeyExists(RootKey, OldPearUIUninstallKey) do
    begin
      Sleep(500);
      Waited := Waited + 500;
    end;
  end;
end;

// Before copying files: close what is running, and take the old PearUI away if it is installed.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  CloseRunningApps;
  UninstallOldPearUI;
end;
