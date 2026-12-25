; CrossSpace Inno Setup 6 Installer Script
; Produces a self-contained Windows x64 installer with zero external .NET runtime prerequisite.

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\artifacts\publish-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

#define MyAppName "CrossSpace"
#define MyAppPublisher "Devang Kachhadiya"
#define MyAppURL "https://github.com/devangkachhadiya98/crossspace"
#define MyAppExeName "CrossSpace.exe"
#define MyAppMutexName "Local\CrossSpace_SingleInstance_v1"

[Setup]
AppId={{9C5F4D3B-7A8E-4B2C-8F94-5D7E3B21E6A0}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=auto
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=CrossSpace-Setup-{#MyAppVersion}
SetupIconFile=..\src\CrossSpace.App\Assets\crossspace.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex={#MyAppMutexName}
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no
ChangesEnvironment=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startupicon"; Description: "Launch CrossSpace automatically when signing in to Windows"; GroupDescription: "Windows Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\crossspace.ico"; Comment: "Offline-first hardware telemetry, cooling studio, and thermal stress suite"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\crossspace.ico"; Tasks: desktopicon; Comment: "Launch CrossSpace"

[Registry]
; Optional per-user startup entry (unchecked by default during installation; launches with --minimized)
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "CrossSpace"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startupicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
function IsWebView2Installed(): Boolean;
var
  Ver: string;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0'));
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if (not IsWebView2Installed()) and (not WizardSilent()) then
  begin
    MsgBox(
      'Microsoft Edge WebView2 Runtime was not detected in the Windows registry.'#13#10#13#10 +
      'Windows 11 includes WebView2 out of the box. On Windows 10, if the dashboard shows a runtime notice, install the Evergreen WebView2 Runtime from Microsoft after setup completes.',
      mbInformation, MB_OK);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExePath: string;
  ResultCode: Integer;
begin
  Result := '';
  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(ExePath) then
  begin
    Exec(ExePath, '--stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(800);
  end;
end;

function InitializeUninstall(): Boolean;
var
  ExePath: string;
  ResultCode: Integer;
begin
  Result := True;
  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(ExePath) then
  begin
    Exec(ExePath, '--stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(800);
  end;
end;

procedure RemoveScheduledTaskBestEffort(TaskName: string; SchtasksPath: string);
var
  QueryCode: Integer;
  DeleteCode: Integer;
begin
  if not Exec(SchtasksPath, '/Query /TN "' + TaskName + '"', '', SW_HIDE, ewWaitUntilTerminated, QueryCode) or (QueryCode <> 0) then
    Exit;

  Exec(SchtasksPath, '/Delete /TN "' + TaskName + '" /F', '', SW_HIDE, ewWaitUntilTerminated, DeleteCode);
  if (DeleteCode <> 0) and (not UninstallSilent()) then
  begin
    ShellExec('runas', SchtasksPath, '/Delete /TN "' + TaskName + '" /F', '', SW_HIDE, ewWaitUntilTerminated, DeleteCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  UserDataDir: string;
  SchtasksPath: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'CrossSpace');
    SchtasksPath := ExpandConstant('{sys}\schtasks.exe');
    RemoveScheduledTaskBestEffort('CrossSpace_Autostart', SchtasksPath);
    RemoveScheduledTaskBestEffort('CrossSpace_Launcher', SchtasksPath);

    UserDataDir := ExpandConstant('{localappdata}\CrossSpace');
    if DirExists(UserDataDir) and (not UninstallSilent()) then
    begin
      if MsgBox(
        'Do you want to delete your saved CrossSpace telemetry database, logs, and settings?'#13#10#13#10 +
        UserDataDir,
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(UserDataDir, True, True, True);
      end;
    end;
  end;
end;
