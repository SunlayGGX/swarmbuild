; Swarmbuild installer (Inno Setup 6). Built by build.ps1, which passes /DAppVersion from src\Directory.Build.props.
; Silent helper install:  SwarmbuildSetup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /COMPONENTS=agent /TASKS=agentservice /FARMKEY=<key>
; Silent developer install for the current user only (no admin):  ... /VERYSILENT /CURRENTUSER /FARMKEY=<key>

#define AppName "Swarmbuild"
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppURL "https://sunlayggx.github.io/swarmbuild/"
#define ServiceName "Swarmbuild"
#define FirewallRule "Swarmbuild helper"

[Setup]
AppId={{6F0B8A52-3C1E-4D7B-9A2E-58C4F1D2B7A9}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=SunlayGGX
AppPublisherURL={#AppURL}
AppSupportURL=https://github.com/SunlayGGX/swarmbuild/issues
AppUpdatesURL={#AppURL}
AppCopyright=Copyright (c) 2026 SunlayGGX
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\out\installer
OutputBaseFilename=SwarmbuildSetup-{#AppVersion}
SetupIconFile=..\assets\swarmbuild.ico
UninstallDisplayIcon={app}\SwarmbuildMonitor.exe
UninstallDisplayName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
; Asks "for all users" (admin) or "for me only" (no admin: %LOCALAPPDATA%\Programs, HKCU). Upgrades keep the mode.
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no

[Types]
; The helper needs admin (firewall rule, service): "for me only" installs offer the developer role only.
Name: "full"; Description: "Developer machine that also helps others"; Check: IsAdminInstallMode
Name: "dev"; Description: "Developer machine (starts builds)"
Name: "helper"; Description: "Helper only (compiles for the other machines)"; Check: IsAdminInstallMode
Name: "custom"; Description: "Custom installation"; Flags: iscustom

[Components]
Name: "coordinator"; Description: "Build initiator: compiler wrapper, scheduler and build monitor"; Types: full dev custom
Name: "agent"; Description: "Helper: compiles jobs sent by the other machines of the farm"; Types: full helper custom; Check: IsAdminInstallMode

[Tasks]
Name: "agentservice"; Description: "As a Windows service (starts with Windows, no sign-in needed)"; GroupDescription: "Start the helper:"; Components: agent; Flags: exclusive
Name: "agentlogon"; Description: "When I sign in (runs in the notification area)"; GroupDescription: "Start the helper:"; Components: agent; Flags: exclusive unchecked
Name: "monitorlogon"; Description: "Start the build monitor in the notification area when I sign in"; GroupDescription: "Developer machine:"; Components: coordinator
Name: "addpath"; Description: "Add swarmbuild to the PATH"; GroupDescription: "Developer machine:"; Components: coordinator
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\out\bin\swarmbuild.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\out\bin\swarmbuild.exe.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\out\bin\msbuild\cl.exe"; DestDir: "{app}\msbuild"; Flags: ignoreversion
Source: "..\out\bin\msbuild\cl.exe.config"; DestDir: "{app}\msbuild"; Flags: ignoreversion
Source: "..\out\bin\SwarmbuildMonitor.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\out\bin\SwarmbuildMonitor.exe.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"
Source: "..\README.md"; DestDir: "{app}"

[Icons]
Name: "{group}\Swarmbuild Monitor"; Filename: "{app}\SwarmbuildMonitor.exe"; Comment: "Farm status and build timeline"
Name: "{group}\Swarmbuild website"; Filename: "{#AppURL}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Swarmbuild Monitor"; Filename: "{app}\SwarmbuildMonitor.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Swarmbuild"; ValueData: """{app}\SwarmbuildMonitor.exe"" --tray{code:LogonAgentArg}"; Tasks: monitorlogon or agentlogon; Flags: uninsdeletevalue

[Run]
Filename: "{app}\SwarmbuildMonitor.exe"; Description: "Open the Swarmbuild monitor"; Flags: nowait postinstall skipifsilent runasoriginaluser; Components: coordinator

[UninstallRun]
Filename: "{sys}\net.exe"; Parameters: "stop {#ServiceName}"; Flags: runhidden; RunOnceId: "StopService"; Check: IsAdminInstallMode
Filename: "{sys}\sc.exe"; Parameters: "delete {#ServiceName}"; Flags: runhidden; RunOnceId: "DeleteService"; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#FirewallRule}"""; Flags: runhidden; RunOnceId: "DeleteFirewallRule"; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=all dir=in program=""{app}\swarmbuild.exe"""; Flags: runhidden; RunOnceId: "DeleteFirewallRulesAgent"; Check: IsAdminInstallMode
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=all dir=in program=""{app}\SwarmbuildMonitor.exe"""; Flags: runhidden; RunOnceId: "DeleteFirewallRulesMonitor"; Check: IsAdminInstallMode
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM SwarmbuildMonitor.exe"; Flags: runhidden; RunOnceId: "StopMonitor"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\Swarmbuild"; Check: IsAdminInstallMode
Type: filesandordirs; Name: "{win}\ServiceProfiles\LocalService\AppData\Local\Swarmbuild"; Check: IsAdminInstallMode
Type: filesandordirs; Name: "{localappdata}\Swarmbuild"; Check: not IsAdminInstallMode

[Code]
var
  KeyPage: TInputQueryWizardPage;

// "For all users" writes machine-wide (ProgramData, system PATH); "for me only" writes to the user's profile.
function KeyFile(): string;
begin
  if IsAdminInstallMode then
    Result := ExpandConstant('{commonappdata}\Swarmbuild\farm.key')
  else
    Result := ExpandConstant('{localappdata}\Swarmbuild\farm.key');
end;

function EnvRoot(): Integer;
begin
  if IsAdminInstallMode then
    Result := HKLM
  else
    Result := HKCU;
end;

function EnvKey(): string;
begin
  if IsAdminInstallMode then
    Result := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
  else
    Result := 'Environment';
end;

procedure AddPath(Dir: string);
var
  Paths: string;
begin
  if not RegQueryStringValue(EnvRoot(), EnvKey(), 'Path', Paths) then
    Paths := '';
  if Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Paths) + ';') > 0 then
    exit;
  if (Paths <> '') and (Paths[Length(Paths)] <> ';') then
    Paths := Paths + ';';
  RegWriteExpandStringValue(EnvRoot(), EnvKey(), 'Path', Paths + Dir);
end;

procedure RemovePath(Dir: string);
var
  Paths: string;
  P: Integer;
begin
  if not RegQueryStringValue(EnvRoot(), EnvKey(), 'Path', Paths) then
    exit;
  Paths := ';' + Paths + ';';
  P := Pos(';' + Uppercase(Dir) + ';', Uppercase(Paths));
  if P = 0 then
    exit;
  Delete(Paths, P, Length(Dir) + 1);
  Paths := Copy(Paths, 2, Length(Paths) - 2);
  if Paths = '' then
    RegDeleteValue(EnvRoot(), EnvKey(), 'Path')
  else
    RegWriteExpandStringValue(EnvRoot(), EnvKey(), 'Path', Paths);
end;

function LogonAgentArg(Param: string): string;
begin
  if WizardIsTaskSelected('agentlogon') then
    Result := ' --agent'
  else
    Result := '';
end;

function Run(Exe, Params: string): Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
  Log(Format('%s %s -> %d', [Exe, Params, Result]));
end;

procedure InitializeWizard();
begin
  KeyPage := CreateInputQueryPage(wpSelectTasks, 'Build farm key',
    'The machines of one build farm share a secret key.',
    'Helpers only run compile jobs signed with this key. On the first machine of a farm, leave it empty: Setup creates a new key. ' +
    'On every other machine, paste that key (Swarmbuild Monitor > Copy farm key).');
  KeyPage.Add('&Farm key:', False);
  KeyPage.Values[0] := ExpandConstant('{param:FARMKEY}');
  if not IsAdminInstallMode then
    WizardForm.SelectComponentsLabel.Caption := 'Installing for you only: this computer starts builds on the farm. ' +
      'To also compile for the other machines (helper), uninstall it and install for all users.';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // An upgrade keeps the existing key unless /FARMKEY= is given.
  Result := (PageID = KeyPage.ID) and FileExists(KeyFile()) and (ExpandConstant('{param:FARMKEY}') = '');
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = KeyPage.ID) and (Trim(KeyPage.Values[0]) <> '') and (Length(Trim(KeyPage.Values[0])) < 16) then
  begin
    MsgBox('The farm key must be at least 16 characters long.', mbError, MB_OK);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Free swarmbuild.exe and SwarmbuildMonitor.exe before they are replaced.
  if IsAdminInstallMode then
    Run(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}');
  Run(ExpandConstant('{sys}\taskkill.exe'), '/F /IM SwarmbuildMonitor.exe');
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Key, Exe, Monitor: string;
begin
  if CurStep <> ssPostInstall then
    exit;
  Exe := ExpandConstant('{app}\swarmbuild.exe');
  Monitor := ExpandConstant('{app}\SwarmbuildMonitor.exe');

  ForceDirectories(ExtractFileDir(KeyFile()));
  Key := Trim(KeyPage.Values[0]);
  if Key <> '' then
    SaveStringToFile(KeyFile(), Key, False)
  else if not FileExists(KeyFile()) then
  begin
    if IsAdminInstallMode then
      Run(Exe, 'key --generate')
    else
      Run(Exe, 'key --generate --user');
  end;

  if WizardIsTaskSelected('addpath') then
    AddPath(ExpandConstant('{app}'));

  // Firewall rule and service exist only in "for all users" installs.
  if not IsAdminInstallMode then
    exit;

  // Helpers listen on TCP 31800 on every network profile (a fresh Windows calls its network Public). Remove every inbound
  // rule of our programs first: a dismissed "allow access" prompt leaves Block rules, and Block beats Allow.
  Run(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="{#FirewallRule}"');
  Run(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name=all dir=in program="' + Exe + '"');
  Run(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name=all dir=in program="' + Monitor + '"');
  if WizardIsComponentSelected('agent') then
  begin
    Run(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall add rule name="{#FirewallRule}" dir=in action=allow protocol=TCP localport=31800 profile=any program="' + Exe + '"');
    Run(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall add rule name="{#FirewallRule}" dir=in action=allow protocol=TCP localport=31800 profile=any program="' + Monitor + '"');
  end;

  // Helper as a service: least privilege (LocalService), restarted if it ever stops.
  Run(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}');
  Run(ExpandConstant('{sys}\sc.exe'), 'delete {#ServiceName}');
  if WizardIsComponentSelected('agent') and WizardIsTaskSelected('agentservice') then
  begin
    Run(ExpandConstant('{sys}\sc.exe'), 'create {#ServiceName} binPath= "\"' + Exe + '\" agent --service" start= auto obj= "NT AUTHORITY\LocalService" DisplayName= "Swarmbuild Helper"');
    Run(ExpandConstant('{sys}\sc.exe'), 'description {#ServiceName} "Compiles C/C++ jobs for the machines of the Swarmbuild build farm."');
    Run(ExpandConstant('{sys}\sc.exe'), 'failure {#ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/60000');
    Run(ExpandConstant('{sys}\net.exe'), 'start {#ServiceName}');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RemovePath(ExpandConstant('{app}'));
end;
