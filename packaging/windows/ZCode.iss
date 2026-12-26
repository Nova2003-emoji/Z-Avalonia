; ZCode Avalonia Windows Installer (Inno Setup 6)
; Supports both Full (with bundled SEA agent) and Slim (pure .NET app only) via /DVariant=full|slim.

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

#ifndef Variant
  #define Variant "full"
#endif

#ifndef SourceDir
  #error "SourceDir must be defined via /DSourceDir=..."
#endif

#ifndef OutputDir
  #error "OutputDir must be defined via /DOutputDir=..."
#endif

#ifndef RepoRoot
  #define RepoRoot "..\.."
#endif

#define AppName "ZCode Avalonia"
#define AppPublisher "ZCode GUI Contributors"
#define AppExeName "ZCode.App.exe"
#define AppIdGuid "{{8E7B4A2D-6C91-4F2A-9B3E-5C1D2E3F4A5B}"

[Setup]
AppId={#AppIdGuid}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion} ({#Variant})
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\ZCode Avalonia
DefaultGroupName={#AppName}
AllowNoIcons=yes
LicenseFile={#RepoRoot}\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=ZCode-Avalonia-{#AppVersion}-win-x64-{#Variant}-setup
SetupIconFile={#RepoRoot}\zcode-avalonia\src\ZCode.App\Assets\icon.ico
UninstallDisplayIcon={app}\{#AppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
ChangesAssociations=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "registerdeeplink"; Description: "Register zcode:// deep-link protocol (opt-in; may override official ZCode desktop)"; GroupDescription: "System Integration:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Per-user zcode:// protocol handler (only written when user explicitly selects the opt-in task).
Root: HKCU; Subkey: "Software\Classes\zcode"; ValueType: string; ValueName: ""; ValueData: "URL:ZCode Protocol"; Flags: uninsdeletekey; Tasks: registerdeeplink
Root: HKCU; Subkey: "Software\Classes\zcode"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: registerdeeplink
Root: HKCU; Subkey: "Software\Classes\zcode\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"",0"; Tasks: registerdeeplink
Root: HKCU; Subkey: "Software\Classes\zcode\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""; Tasks: registerdeeplink

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure StopRunningProcesses();
var
  ResultCode: Integer;
begin
  // Ensure background hostd/agent processes do not lock files during upgrade or uninstall.
  Exec('taskkill.exe', '/F /IM ZCode.App.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM zcode-hostd.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM zcode-agent.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningProcesses();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningProcesses();
  end;
end;
