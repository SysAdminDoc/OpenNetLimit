; Built by scripts\build-release.ps1, which passes the version from Directory.Build.props and the
; release package folder it assembles. Installs per machine because the service needs
; administrator rights to load the WinDivert driver.
#ifndef AppVersion
#error AppVersion is required. Build with scripts\build-release.ps1, or pass /DAppVersion=X.Y.Z
#endif

#ifndef SourceDir
#error SourceDir is required: the release package folder scripts\build-release.ps1 assembles.
#endif

#ifndef OutputDir
#define OutputDir "..\artifacts"
#endif

#ifndef Runtime
#define Runtime "win-x64"
#endif

#if Runtime == "win-arm64"
#define Arch "arm64"
#else
#define Arch "x64os"
#endif

[Setup]
AppId={{235DC51D-963E-435F-87F1-CAC0D50B3534}
AppName=OpenNetLimit
AppVersion={#AppVersion}
AppVerName=OpenNetLimit v{#AppVersion}
AppPublisher=SysAdminDoc
AppPublisherURL=https://github.com/SysAdminDoc/OpenNetLimit
AppSupportURL=https://github.com/SysAdminDoc/OpenNetLimit/issues
AppUpdatesURL=https://github.com/SysAdminDoc/OpenNetLimit/releases
DefaultDirName={autopf}\OpenNetLimit
DefaultGroupName=OpenNetLimit
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=OpenNetLimit-v{#AppVersion}-setup-{#Runtime}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\OpenNetLimit.UI\Assets\OpenNetLimit.ico
PrivilegesRequired=admin
ArchitecturesAllowed={#Arch}
ArchitecturesInstallIn64BitMode={#Arch}
UninstallDisplayIcon={app}\OpenNetLimit.UI.exe
UninstallDisplayName=OpenNetLimit
CloseApplications=yes
ChangesEnvironment=yes
; The optional sign-in autostart task writes to HKCU\...\Run to stay in sync with the tray/Settings
; toggle (StartupRegistration) so standard users can enable or disable it without elevation.
UsedUserAreasWarning=no
VersionInfoVersion={#AppVersion}
VersionInfoCompany=SysAdminDoc
VersionInfoDescription=OpenNetLimit installer
VersionInfoProductName=OpenNetLimit
VersionInfoProductVersion={#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
#endif

[CustomMessages]
english.TaskGroupAdditional=Additional options:
english.TaskAddToPath=Add onl CLI to system PATH
english.TaskStartMinimized=Start OpenNetLimit UI minimized at sign-in
spanish.TaskGroupAdditional=Opciones adicionales:
spanish.TaskAddToPath=Agregar la CLI onl al PATH del sistema
spanish.TaskStartMinimized=Iniciar OpenNetLimit minimizado al iniciar sesión
chinesesimplified.TaskGroupAdditional=其他选项：
chinesesimplified.TaskAddToPath=将 onl 命令行工具添加到系统 PATH
chinesesimplified.TaskStartMinimized=登录时在托盘中最小化启动 OpenNetLimit

[Tasks]
Name: "addtopath"; Description: "{cm:TaskAddToPath}"; GroupDescription: "{cm:TaskGroupAdditional}"; Flags: unchecked
Name: "startminimized"; Description: "{cm:TaskStartMinimized}"; GroupDescription: "{cm:TaskGroupAdditional}"; Flags: unchecked

[Files]
; The installer registers the service itself, so the ZIP's service scripts stay out.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "Install-Service.ps1,Uninstall-Service.ps1"; Flags: ignoreversion recursesubdirs createallsubdirs

[UninstallDelete]
; Someone may have run the ZIP's script after setup. The uninstaller removes that service as well.
Type: filesandordirs; Name: "{commonpf}\OpenNetLimit Service"

[Icons]
Name: "{group}\OpenNetLimit"; Filename: "{app}\OpenNetLimit.UI.exe"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,OpenNetLimit}"; Filename: "{uninstallexe}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "OpenNetLimit"; ValueData: """{app}\OpenNetLimit.UI.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: startminimized

[Run]
Filename: "{app}\OpenNetLimit.UI.exe"; Description: "{cm:LaunchProgram,OpenNetLimit}"; Flags: nowait postinstall skipifsilent

[Code]
const
  ServiceName = 'OpenNetLimit';
  ServiceMissing = 1060;
  EnvironmentKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function RunHidden(const FileName, Params: String): Integer;
var
  ResultCode: Integer;
begin
  if not Exec(ExpandConstant('{sys}\') + FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  Log(Format('%s %s exited with %d', [FileName, Params, ResultCode]));
  Result := ResultCode;
end;

function ServiceExists: Boolean;
begin
  Result := RunHidden('sc.exe', 'query ' + ServiceName) <> ServiceMissing;
end;

{ Whether the loaded WinDivert driver came from this folder. Every WinDivert program shares the one
  driver, and Windows runs it from the files of whichever started it. }
function DriverIsFrom(const Folder: String): Boolean;
var
  Image: String;
begin
  Result := (Folder <> '') and RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Services\WinDivert', 'ImagePath', Image)
    and (Pos(LowerCase(AddBackslash(Folder)), LowerCase(Image)) > 0);
end;

{ Where the service runs from. One set up from a ZIP can be anywhere, and so can its driver. }
function ServiceFolder: String;
var
  Image: String;
begin
  Result := '';
  if RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Services\' + ServiceName, 'ImagePath', Image) then
    Result := ExtractFileDir(RemoveQuotes(Trim(Image)));
end;

{ net stop waits until the service has stopped, so its files and the driver can be replaced. The
  driver is only stopped when its file is one of those. Another program's would refuse every new
  start, this service's too, until that program closes. }
procedure StopEngine;
begin
  if ServiceExists then
    RunHidden('net.exe', 'stop ' + ServiceName);
  if DriverIsFrom(ExpandConstant('{app}')) or DriverIsFrom(ExpandConstant('{commonpf}\OpenNetLimit Service'))
    or DriverIsFrom(ServiceFolder) then
    RunHidden('sc.exe', 'stop WinDivert');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopEngine;
  Result := '';
end;

function NormalizePathEntry(const Value: String): String;
var
  S: String;
begin
  S := Trim(Value);
  if (Length(S) >= 2) and (S[1] = '"') and (S[Length(S)] = '"') then
    S := Trim(Copy(S, 2, Length(S) - 2));
  while (Length(S) > 3) and (S[Length(S)] = '\') do
    Delete(S, Length(S), 1);
  Result := LowerCase(S);
end;

procedure AddToSystemPath(const Dir: String);
var
  OldPath, Remaining, Segment, Target: String;
  SepPos: Integer;
begin
  if not RegQueryStringValue(HKLM, EnvironmentKey, 'Path', OldPath) then
    Exit;
  if OldPath = '' then
    Exit;

  Target := NormalizePathEntry(Dir);
  Remaining := OldPath;
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Segment := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;
    if NormalizePathEntry(Segment) = Target then
      Exit;
  end;

  if OldPath[Length(OldPath)] = ';' then
    OldPath := OldPath + Dir
  else
    OldPath := OldPath + ';' + Dir;

  if not RegWriteExpandStringValue(HKLM, EnvironmentKey, 'Path', OldPath) then
    Log('Failed to append install folder to system PATH.');
end;

procedure RemoveFromSystemPath(const Dir: String);
var
  OldPath, NewPath, Remaining, Segment, Target: String;
  SepPos: Integer;
  Changed: Boolean;
begin
  if not RegQueryStringValue(HKLM, EnvironmentKey, 'Path', OldPath) then
    Exit;
  if OldPath = '' then
    Exit;

  Target := NormalizePathEntry(Dir);
  NewPath := '';
  Remaining := OldPath;
  Changed := False;

  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Segment := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;

    if NormalizePathEntry(Segment) = Target then
      Changed := True
    else if Segment <> '' then
    begin
      if NewPath <> '' then
        NewPath := NewPath + ';';
      NewPath := NewPath + Segment;
    end;
  end;

  if Changed then
  begin
    if not RegWriteExpandStringValue(HKLM, EnvironmentKey, 'Path', NewPath) then
      Log('Failed to remove install folder from system PATH.');
  end;
end;

procedure RemoveOwnStartupEntry;
var
  Existing, ExpectedExe: String;
begin
  if not RegQueryStringValue(HKCU, RunKey, ServiceName, Existing) then
    Exit;
  ExpectedExe := LowerCase(ExpandConstant('{app}\OpenNetLimit.UI.exe'));
  if Pos(ExpectedExe, LowerCase(Existing)) > 0 then
    RegDeleteValue(HKCU, RunKey, ServiceName);
end;

{ Registers the service, or points an existing one (an earlier install, or one set up with
  Install-Service.ps1 from the ZIP) at this copy, then starts it. Starts with Windows. The files
  that script copied go once the service runs from here, not before. }
procedure InstallService;
var
  BinPath: String;
  Registered: Boolean;
begin
  BinPath := '"\"' + ExpandConstant('{app}\service\OpenNetLimit.Service.exe') + '\""';
  if ServiceExists then
    Registered := RunHidden('sc.exe', 'config ' + ServiceName + ' binPath= ' + BinPath + ' start= auto') = 0
  else
    Registered := RunHidden('sc.exe', 'create ' + ServiceName + ' binPath= ' + BinPath + ' start= auto DisplayName= ' + ServiceName) = 0;
  if Registered and DirExists(ExpandConstant('{commonpf}\OpenNetLimit Service')) then
    if not DelTree(ExpandConstant('{commonpf}\OpenNetLimit Service'), True, True, True) then
      Log('The earlier copy of the service could not be deleted.');
  RunHidden('sc.exe', 'description ' + ServiceName + ' "Per-application bandwidth control and traffic monitoring."');
  RunHidden('sc.exe', 'failure ' + ServiceName + ' reset= 86400 actions= restart/5000/restart/15000/restart/60000');
  if RunHidden('sc.exe', 'start ' + ServiceName) <> 0 then
    Log('The service did not start. The app shows the reason once it connects.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallService;
    if WizardIsTaskSelected('addtopath') then
      AddToSystemPath(ExpandConstant('{app}'));
  end;
end;

{ Rules and traffic history in ProgramData stay, as with Uninstall-Service.ps1. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopEngine;
    if ServiceExists then
      RunHidden('sc.exe', 'delete ' + ServiceName);
    RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\EventLog\Application\' + ServiceName);
    RemoveFromSystemPath(ExpandConstant('{app}'));
    RemoveOwnStartupEntry;
  end;
end;
