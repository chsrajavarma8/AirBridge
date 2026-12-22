; AirBridge installer (Inno Setup 6). Build with Installer\build-installer.ps1, which publishes the app first.
; Produces Installer\Output\AirBridge-Setup.exe

#ifndef AppVersion
  #define AppVersion "1.1.1"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#define AppName "AirBridge"
#define AppExe "AirBridge.exe"
#define AppPublisher "Chekuri Satyanarayana Raja Varma"
#define AppUrl "https://github.com/chsrajavarma8/AirBridge"
#define AppGuid "{5E0B7C64-3A51-4C2E-9C1B-8A2D4F7E1B90}"

[Setup]
AppId={{5E0B7C64-3A51-4C2E-9C1B-8A2D4F7E1B90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
AppCopyright=Copyright (C) 2026 {#AppPublisher}
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoCopyright=Copyright (C) 2026 {#AppPublisher}
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup
LicenseFile=..\LICENSE
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Always installed for all users (Program Files), which needs administrator rights once. That is also
; what lets Setup add the firewall rule (private networks and the local subnet only) and remove it on uninstall.
; An older per-user copy ("install for me only") is removed first; see RemovePerUserCopy.
PrivilegesRequired=admin
; Setup deliberately reads the per-user Installed-apps entry of an old copy and writes the optional startup
; entry in HKCU (for the account that runs Setup, which is who launches AirBridge).
UsedUserAreasWarning=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=Output
OutputBaseFilename=AirBridge-Setup
SetupIconFile=..\AirBridge.Desktop\Assets\AirBridge.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Code signing is optional: build-installer.ps1 passes /Sabsign=... only when a certificate is configured
; (AIRBRIDGE_SIGN_PFX or AIRBRIDGE_SIGN_THUMBPRINT). No certificate is stored in the repository.
#ifdef Sign
SignTool=absign
SignedUninstaller=yes
#endif
; No AppMutex: Setup would then refuse before [Code] runs. PrepareToInstall and InitializeUninstall
; ask a running AirBridge to exit cleanly ("--exit") and refuse only if it is still running.
CloseApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start AirBridge when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked
Name: "firewall"; Description: "Allow AirBridge through Windows Firewall (private networks and your local subnet only)"; GroupDescription: "Network:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; The single startup entry, identical to the one the app's own "Launch at login" setting writes.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AirBridge"; ValueData: """{app}\{#AppExe}"" --minimized"; Tasks: startup

[Run]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""AirBridge"""; Flags: runhidden; Tasks: firewall
; Program-specific, Private profile only, and only from the local subnet. Never Public. The delete above
; prevents duplicates when reinstalling or upgrading.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""AirBridge"" description=""AirBridge local file sharing (private networks, local subnet only)"" dir=in action=allow protocol=TCP program=""{app}\{#AppExe}"" profile=private remoteip=localsubnet enable=yes"; Flags: runhidden; StatusMsg: "Adding firewall rule..."; Tasks: firewall
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function AirBridgeRunning(): Boolean;
begin
  Result := CheckForMutexes('AirBridge.Running');
end;

{ Ask a running AirBridge to exit cleanly ("AirBridge.exe --exit") and wait for it. }
procedure ExitRunningAirBridge(const Exe: String);
var
  Code, Waited: Integer;
begin
  if not AirBridgeRunning() then Exit;
  if FileExists(Exe) then
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Waited := 0;
  while AirBridgeRunning() and (Waited < 15000) do
  begin
    Sleep(250);
    Waited := Waited + 250;
  end;
end;

{ Earlier versions could be installed "for me only" (in the user's profile). Setup now always installs for
  all users, so a per-user copy is uninstalled quietly first: one AirBridge, one Installed apps entry.
  Settings and paired devices live in the user's own data folder and are kept (a quiet uninstall never
  deletes them). The old uninstaller also removes its startup entry and its firewall rule. }
function RemovePerUserCopy(): String;
var
  Key, Uninstaller, Dir: String;
  Code: Integer;
begin
  Result := '';
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppGuid}_is1';
  if not RegQueryStringValue(HKCU, Key, 'UninstallString', Uninstaller) then Exit;
  Uninstaller := RemoveQuotes(Uninstaller);
  RegQueryStringValue(HKCU, Key, 'InstallLocation', Dir);
  Log('Removing the per-user copy: ' + Uninstaller);
  ExitRunningAirBridge(AddBackslash(Dir) + '{#AppExe}');
  if FileExists(Uninstaller) then
    Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code);
  { The uninstaller finishes in a helper process; wait until its entry is gone. }
  Code := 0;
  while RegKeyExists(HKCU, Key) and (Code < 60) do
  begin
    Sleep(500);
    Code := Code + 1;
  end;
  if RegKeyExists(HKCU, Key) then
    Result := 'An earlier AirBridge installed only for your account could not be removed. Uninstall it from Settings > Apps, then run Setup again.';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := RemovePerUserCopy();
  if Result <> '' then Exit;
  ExitRunningAirBridge(ExpandConstant('{app}\{#AppExe}'));
  if AirBridgeRunning() then
    Result := 'AirBridge is still running. Exit it from its notification-area icon and run Setup again.';
end;

function InitializeUninstall(): Boolean;
begin
  ExitRunningAirBridge(ExpandConstant('{app}\{#AppExe}'));
  Result := True;
  if AirBridgeRunning() then
  begin
    MsgBox('AirBridge is still running. Exit it from its notification-area icon, then uninstall again.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure RemoveFirewallRule();
var
  Code: Integer;
begin
  { "show" works without administrator rights; remove only when a rule exists. }
  if Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall show rule name="AirBridge"', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
  begin
    if IsAdmin() then
      Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="AirBridge"', '', SW_HIDE, ewWaitUntilTerminated, Code)
    else
      { One UAC prompt; declining it leaves the (harmless, program-specific) rule in place. }
      ShellExec('runas', ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="AirBridge"', '', SW_HIDE, ewWaitUntilTerminated, Code);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { The startup entry, whether written by Setup or by the app's own setting. }
    RegDeleteValue(HKCU, RunKey, 'AirBridge');
    RemoveFirewallRule();
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\AirBridge');
    if DirExists(DataDir) and not UninstallSilent() then
      if MsgBox('Also delete AirBridge''s settings, paired devices and logs?' + #13#10#13#10 + DataDir + #13#10#13#10 +
                'Files you received are not affected.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        { Only what AirBridge itself creates; anything else (for example received files, if the
          download folder was pointed here) is kept, and then the folder is left in place. }
        DeleteFile(DataDir + '\settings.json');
        DeleteFile(DataDir + '\settings.json.tmp');
        DeleteFile(DataDir + '\sessions.json');
        DeleteFile(DataDir + '\sessions.json.tmp');
        DeleteFile(DataDir + '\https-certificate.bin');
        DelTree(DataDir + '\logs', True, True, True);
        RemoveDir(DataDir);
      end;
  end;
end;
