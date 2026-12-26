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
  AppDir: String;
  EscapedDir: String;
  PsScript: String;
  ResultCode: Integer;
begin
  AppDir := ExpandConstant('{app}');
  if (AppDir = '') or (not DirExists(AppDir)) then
    Exit;

  // Escape single quotes for PowerShell literal string.
  EscapedDir := AppDir;
  StringChangeEx(EscapedDir, '''', '''''', True);

  // Stop ONLY processes whose executable lives inside this specific install directory
  // (plus their descendant processes), requesting graceful window close first.
  // Always exclude the current PowerShell process, its entire ancestor chain (including
  // {app}\unins000.exe and setup.exe), and unins*.exe so uninstall/upgrade never kills itself.
  // Never kills unrelated ZCode installations or official ZCode's zcode-agent.exe.
  PsScript :=
    '$root = [System.IO.Path]::GetFullPath(''' + EscapedDir + ''').TrimEnd(''\'') + ''\''; ' +
    '$all = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue); ' +
    '$byId = @{}; ' +
    'foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }; ' +
    '$excluded = New-Object System.Collections.Generic.HashSet[int]; ' +
    '$cur = [int]$PID; ' +
    'while ($cur -gt 0 -and $excluded.Add($cur)) { ' +
    '  if ($byId.ContainsKey($cur)) { $cur = [int]$byId[$cur].ParentProcessId } else { break } ' +
    '}; ' +
    '$roots = @($all | Where-Object { ' +
    '  -not $excluded.Contains([int]$_.ProcessId) -and ' +
    '  $_.ExecutablePath -and ' +
    '  $_.ExecutablePath.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase) -and ' +
    '  ([System.IO.Path]::GetFileName($_.ExecutablePath) -notlike ''unins*.exe'') ' +
    '}); ' +
    'if ($roots.Count -eq 0) { exit 0 }; ' +
    '$targets = New-Object System.Collections.Generic.HashSet[int]; ' +
    '$queue = New-Object System.Collections.Generic.Queue[int]; ' +
    'foreach ($p in $roots) { if ($targets.Add([int]$p.ProcessId)) { $queue.Enqueue([int]$p.ProcessId) } }; ' +
    'while ($queue.Count -gt 0) { ' +
    '  $id = $queue.Dequeue(); ' +
    '  foreach ($c in $all) { ' +
    '    $cid = [int]$c.ProcessId; ' +
    '    if ([int]$c.ParentProcessId -eq $id -and -not $excluded.Contains($cid) -and $targets.Add($cid)) { $queue.Enqueue($cid) } ' +
    '  } ' +
    '}; ' +
    'foreach ($id in $targets) { ' +
    '  $proc = Get-Process -Id $id -ErrorAction SilentlyContinue; ' +
    '  if ($proc -and $proc.MainWindowHandle -ne 0) { try { $proc.CloseMainWindow() | Out-Null } catch {} } ' +
    '}; ' +
    '$deadline = (Get-Date).AddSeconds(3); ' +
    'while ((Get-Date) -lt $deadline) { ' +
    '  $alive = @($targets | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }); ' +
    '  if ($alive.Count -eq 0) { exit 0 }; ' +
    '  Start-Sleep -Milliseconds 150 ' +
    '}; ' +
    'foreach ($id in $targets) { ' +
    '  Stop-Process -Id $id -Force -ErrorAction SilentlyContinue ' +
    '}';

  Exec('powershell.exe', '-NoProfile -NonInteractive -WindowStyle Hidden -Command "' + PsScript + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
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
