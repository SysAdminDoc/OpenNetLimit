; Built by scripts\build-release.ps1, which passes the version from Directory.Build.props and the
; release package folder it assembles. Installs per machine because the service needs
; administrator rights to load the WinDivert driver.
#if Ver < EncodeVer(7, 1, 1)
#error Inno Setup 7.1.1 or newer is required. It fixed two flaws in the setups that older ones build.
#endif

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
; FolderRights.iss leaves the folder page out for an update, unless the folder it's in isn't safe.
DisableDirPage=no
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
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
#endif

[CustomMessages]
english.TaskGroupAdditional=Additional options:
english.TaskAddToPath=Add onl CLI to system PATH
english.TaskStartMinimized=Start OpenNetLimit UI minimized at sign-in
english.FolderOpenToOthers=People who aren't administrators can change files in %1.%n%nThe service runs from there with full control of this PC, so anyone who swapped a file could take the PC over. Choose a new or empty folder, and setup locks it. Or choose one that only administrators can change.
english.FolderAboveOpen=%2 can rename or replace folders in %1, a folder above the one you chose.%n%nThe service runs from there with full control of this PC, so anyone who swapped its folder could take the PC over. Choose a folder under Program Files, or one where nobody but administrators can change any folder above it. A new folder straight on a drive works too.
english.FolderNotLocked=Setup couldn't keep people who aren't administrators from changing files in %1. The service would run from there with full control of this PC.%n%nChoose another folder, on a drive formatted with NTFS.
english.DataTitle=Your rules and history
english.DataDescription=They stay on this PC unless you remove them too.
english.DataWhere=Your rules, traffic history and settings are in %1. If you install OpenNetLimit again, it goes on with them.
english.DataRemove=Also remove my rules, history and saved keys
english.DataUninstall=Uninstall
english.DataLeft=Your rules and history couldn't be removed, or not all of them. What's left is in %1. You can delete that folder yourself.
english.DataKeyLeft=Your rules and history are gone. If you saved an API key with onl api-key set or a VirusTotal key with onl virustotal-key set, it may still be on this PC. Only the service can remove it, and only while it runs. No other account can read it.
english.ServiceOfAnother=This PC already has a service named %1, and it runs %2, a file that belongs to another program. Installing would make that service run OpenNetLimit instead, so nothing was changed.%n%nUninstall the other program first, then run setup again.
spanish.TaskGroupAdditional=Opciones adicionales:
spanish.TaskAddToPath=Agregar la CLI onl al PATH del sistema
spanish.TaskStartMinimized=Iniciar OpenNetLimit minimizado al iniciar sesión
spanish.FolderOpenToOthers=Hay usuarios que no son administradores y pueden cambiar archivos en %1.%n%nEl servicio se ejecuta desde ahí con control total de este PC, así que quien cambiara un archivo podría apoderarse del PC. Elige una carpeta nueva o vacía y el instalador la protegerá. O elige una que solo puedan cambiar los administradores.
spanish.FolderAboveOpen=%2 puede cambiar el nombre o reemplazar carpetas en %1, una carpeta por encima de la que elegiste.%n%nEl servicio se ejecuta desde ahí con control total de este PC, así que quien cambiara su carpeta podría apoderarse del PC. Elige una carpeta dentro de Archivos de programa, o una en la que solo los administradores puedan cambiar las carpetas que tiene por encima. También sirve una carpeta nueva directamente en una unidad.
spanish.FolderNotLocked=El instalador no pudo impedir que usuarios que no son administradores cambien archivos en %1. El servicio se ejecutaría desde ahí con control total de este PC.%n%nElige otra carpeta, en una unidad con formato NTFS.
spanish.DataTitle=Tus reglas y tu historial
spanish.DataDescription=Se quedan en este PC si no los eliminas también.
spanish.DataWhere=Tus reglas, el historial de tráfico y la configuración están en %1. Si vuelves a instalar OpenNetLimit, seguirá con ellos.
spanish.DataRemove=Eliminar también mis reglas, el historial y las claves guardadas
spanish.DataUninstall=Desinstalar
spanish.DataLeft=No se pudieron eliminar tus reglas y tu historial, o no del todo. Lo que queda está en %1. Puedes eliminar esa carpeta tú mismo.
spanish.DataKeyLeft=Tus reglas y tu historial se eliminaron. Si guardaste una clave de API con onl api-key set o una clave de VirusTotal con onl virustotal-key set, puede que siga en este PC. Solo el servicio puede eliminarla, y solo mientras se ejecuta. Ninguna otra cuenta puede leerla.
spanish.ServiceOfAnother=Este PC ya tiene un servicio llamado %1 que ejecuta %2, un archivo de otro programa. Instalar haría que ese servicio ejecutara OpenNetLimit en su lugar, así que no se cambió nada.%n%nDesinstala primero el otro programa y luego vuelve a ejecutar el instalador.
chinesesimplified.TaskGroupAdditional=其他选项：
chinesesimplified.TaskAddToPath=将 onl 命令行工具添加到系统 PATH
chinesesimplified.TaskStartMinimized=登录时在托盘中最小化启动 OpenNetLimit
chinesesimplified.FolderOpenToOthers=非管理员用户可以更改 %1 中的文件。%n%n服务会从这个文件夹运行，并完全控制本机，因此替换其中文件的人可能会控制整台电脑。请选择新的或空的文件夹，安装程序会将其锁定；也可以选择只有管理员才能更改的文件夹。
chinesesimplified.FolderAboveOpen=%2 可以重命名或替换 %1 中的文件夹，而它位于你所选文件夹的上层。%n%n服务会从那里运行，并完全控制本机，因此替换服务文件夹的人可能会控制整台电脑。请选择 Program Files 下的文件夹，或上层文件夹都只有管理员才能更改的文件夹。直接在驱动器根目录下新建的文件夹也可以。
chinesesimplified.FolderNotLocked=安装程序无法阻止非管理员用户更改 %1 中的文件，而服务会从这个文件夹运行，并完全控制本机。%n%n请选择 NTFS 格式驱动器上的其他文件夹。
chinesesimplified.DataTitle=你的规则和历史
chinesesimplified.DataDescription=除非你选择一并删除，否则它们会保留在本机。
chinesesimplified.DataWhere=你的规则、流量历史和设置保存在 %1。重新安装 OpenNetLimit 后会继续使用它们。
chinesesimplified.DataRemove=同时删除我的规则、历史和已保存的密钥
chinesesimplified.DataUninstall=卸载
chinesesimplified.DataLeft=你的规则和历史未能删除，或未能全部删除。剩余内容在 %1，你可以自行删除这个文件夹。
chinesesimplified.DataKeyLeft=你的规则和历史已删除。如果你用 onl api-key set 保存过 API 密钥，或用 onl virustotal-key set 保存过 VirusTotal 密钥，它可能仍在本机上。只有服务能删除它，而且要在服务运行时。其他账户都无法读取它。
chinesesimplified.ServiceOfAnother=本机已有名为 %1 的服务，它运行的 %2 属于其他程序。继续安装会让该服务改为运行 OpenNetLimit，因此没有做任何更改。%n%n请先卸载那个程序，然后重新运行安装程序。
korean.TaskGroupAdditional=추가 옵션:
korean.TaskAddToPath=onl 명령줄 도구를 시스템 PATH에 추가
korean.TaskStartMinimized=로그인할 때 OpenNetLimit을 최소화하여 시작
korean.FolderOpenToOthers=관리자가 아닌 사용자가 %1의 파일을 변경할 수 있습니다.%n%n서비스는 이 폴더에서 PC를 완전히 제어할 수 있는 권한으로 실행되므로, 파일을 바꿔치기한 사람이 PC를 장악할 수 있습니다. 새 폴더나 빈 폴더를 선택하면 설치 프로그램이 보호합니다. 또는 관리자만 변경할 수 있는 폴더를 선택하세요.
korean.FolderAboveOpen=%2 계정이 선택한 폴더의 상위 폴더인 %1에서 폴더 이름을 바꾸거나 폴더를 교체할 수 있습니다.%n%n서비스는 이 위치에서 PC를 완전히 제어할 수 있는 권한으로 실행되므로, 서비스 폴더를 바꿔치기한 사람이 PC를 장악할 수 있습니다. Program Files 아래의 폴더나 모든 상위 폴더를 관리자만 변경할 수 있는 폴더를 선택하세요. 드라이브 바로 아래에 만든 새 폴더도 괜찮습니다.
korean.FolderNotLocked=관리자가 아닌 사용자가 %1의 파일을 변경하지 못하게 막을 수 없었습니다. 서비스는 이 폴더에서 PC를 완전히 제어할 수 있는 권한으로 실행됩니다.%n%nNTFS로 포맷된 드라이브의 다른 폴더를 선택하세요.
korean.DataTitle=규칙 및 기록
korean.DataDescription=함께 제거하지 않으면 이 PC에 남습니다.
korean.DataWhere=규칙, 트래픽 기록, 설정은 %1에 있습니다. OpenNetLimit을 다시 설치하면 이어서 사용합니다.
korean.DataRemove=규칙, 기록, 저장된 키도 제거
korean.DataUninstall=제거
korean.DataLeft=규칙과 기록을 전부 또는 일부 제거하지 못했습니다. 남은 항목은 %1에 있으며, 이 폴더는 직접 삭제할 수 있습니다.
korean.DataKeyLeft=규칙과 기록이 제거되었습니다. onl api-key set으로 API 키를, 또는 onl virustotal-key set으로 VirusTotal 키를 저장했다면 이 PC에 아직 남아 있을 수 있습니다. 이 키는 서비스만, 그것도 실행 중일 때만 제거할 수 있습니다. 다른 계정은 읽을 수 없습니다.
korean.ServiceOfAnother=이 PC에는 이미 %1 서비스가 있으며, 이 서비스는 다른 프로그램의 파일인 %2을(를) 실행합니다. 설치하면 이 서비스가 대신 OpenNetLimit을 실행하게 되므로 아무것도 변경하지 않았습니다.%n%n먼저 다른 프로그램을 제거한 다음 설치 프로그램을 다시 실행하세요.

; The last thing the uninstaller says, with where to find what it kept.
[Messages]
english.UninstalledAll=%1 was removed from this PC.%n%nAny rules and history you didn't remove are still in %%ProgramData%%\OpenNetLimit.
english.UninstalledMost=%1 was removed from this PC, except for some files that couldn't be deleted. You can delete those yourself.%n%nAny rules and history you didn't remove are still in %%ProgramData%%\OpenNetLimit.
spanish.UninstalledAll=%1 se desinstaló de este PC.%n%nLas reglas y el historial que no hayas eliminado siguen en %%ProgramData%%\OpenNetLimit.
spanish.UninstalledMost=%1 se desinstaló de este PC, salvo algunos archivos que no se pudieron eliminar. Puedes eliminarlos tú mismo.%n%nLas reglas y el historial que no hayas eliminado siguen en %%ProgramData%%\OpenNetLimit.
chinesesimplified.UninstalledAll=已从本机移除 %1。%n%n你没有删除的规则和历史仍在 %%ProgramData%%\OpenNetLimit 中。
chinesesimplified.UninstalledMost=已从本机移除 %1，但有些文件未能删除，你可以自行删除它们。%n%n你没有删除的规则和历史仍在 %%ProgramData%%\OpenNetLimit 中。
korean.UninstalledAll=이 PC에서 %1 제거를 마쳤습니다.%n%n제거하지 않은 규칙과 기록은 %%ProgramData%%\OpenNetLimit에 남아 있습니다.
korean.UninstalledMost=이 PC에서 %1 제거를 마쳤지만 일부 파일을 삭제하지 못했습니다. 해당 파일은 직접 삭제할 수 있습니다.%n%n제거하지 않은 규칙과 기록은 %%ProgramData%%\OpenNetLimit에 남아 있습니다.

[Tasks]
Name: "addtopath"; Description: "{cm:TaskAddToPath}"; GroupDescription: "{cm:TaskGroupAdditional}"; Flags: unchecked
Name: "startminimized"; Description: "{cm:TaskStartMinimized}"; GroupDescription: "{cm:TaskGroupAdditional}"; Flags: unchecked

[Dirs]
; FolderRights.iss may have made it already, and then it would stay behind when the app is removed.
Name: "{app}"; Flags: uninsalwaysuninstall

[Files]
; The installer registers the service itself, so the ZIP's service scripts stay out, and so does the
; list of files one of them reads.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "Install-Service.ps1,Uninstall-Service.ps1,service-files.txt"; Flags: ignoreversion recursesubdirs createallsubdirs

[UninstallDelete]
; Someone may have run the ZIP's script after setup. The uninstaller removes that service as well.
Type: filesandordirs; Name: "{commonpf}\OpenNetLimit Service"

[Icons]
Name: "{group}\OpenNetLimit"; Filename: "{app}\OpenNetLimit.UI.exe"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,OpenNetLimit}"; Filename: "{uninstallexe}"

[Run]
; The app writes its own start-at-sign-in entry, as the user who started setup. Setup's own HKCU is
; the elevated account's, which with Windows Administrator Protection on is a hidden one whose
; entries never run. Uninstall removes it from every signed-in user (RemoveOwnStartupEntry).
Filename: "{app}\OpenNetLimit.UI.exe"; Parameters: "--register-startup"; Flags: runasoriginaluser runhidden waituntilterminated; Tasks: startminimized
Filename: "{app}\OpenNetLimit.UI.exe"; Description: "{cm:LaunchProgram,OpenNetLimit}"; Flags: nowait postinstall skipifsilent

#include "FolderRights.iss"
#include "UninstallData.iss"
#include "ServiceFile.iss"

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
    Result := ExtractFileDir(ProgramOf(Image));
end;

{ The file the OpenNetLimit service runs, when it belongs to another program. A rewrite registers the
  same name. }
function ForeignServiceFile: String;
var
  Image: String;
begin
  Result := '';
  if RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Services\' + ServiceName, 'ImagePath', Image) then
    Result := ForeignProgram(Image);
end;

{ net stop waits until the service has stopped, so its files and the driver can be replaced. The
  driver is only stopped when its file is one of those. Another program's would refuse every new
  start, this service's too, until that program closes. A service of the same name that another
  program runs is left alone. }
procedure StopEngine(const ServiceIsOurs: Boolean);
begin
  if ServiceIsOurs and ServiceExists then
    RunHidden('net.exe', 'stop ' + ServiceName);
  if DriverIsFrom(ExpandConstant('{app}')) or DriverIsFrom(ExpandConstant('{commonpf}\OpenNetLimit Service'))
    or (ServiceIsOurs and DriverIsFrom(ServiceFolder)) then
    RunHidden('sc.exe', 'stop WinDivert');
end;

{ Runs after the one in FolderRights.iss, and only when that found nothing wrong with the folder.
  Nothing has touched the service yet, so another program's is refused here. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Foreign: String;
begin
  Foreign := ForeignServiceFile;
  if Foreign <> '' then
  begin
    Result := FmtMessage(CustomMessage('ServiceOfAnother'), [ServiceName, Foreign]);
    Exit;
  end;
  StopEngine(True);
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

{ Deletes the start-at-sign-in value under Key when it starts this copy, and leaves anything else. }
procedure RemoveStartupValue(const RootKey: Integer; const Key, ExpectedExe: String);
var
  Existing: String;
begin
  if RegQueryStringValue(RootKey, Key, ServiceName, Existing) then
    if Pos(ExpectedExe, LowerCase(Existing)) > 0 then
      RegDeleteValue(RootKey, Key, ServiceName);
end;

{ The uninstaller's own HKCU, and every signed-in user's: with Windows Administrator Protection on,
  an elevated process runs as a hidden account whose HKCU isn't the user's, and the app wrote the
  entry as the user. }
procedure RemoveOwnStartupEntry;
var
  Users: TArrayOfString;
  ExpectedExe: String;
  I: Integer;
begin
  ExpectedExe := LowerCase(ExpandConstant('{app}\OpenNetLimit.UI.exe'));
  RemoveStartupValue(HKCU, RunKey, ExpectedExe);
  if RegGetSubkeyNames(HKU, '', Users) then
    for I := 0 to GetArrayLength(Users) - 1 do
      RemoveStartupValue(HKU, Users[I] + '\' + RunKey, ExpectedExe);
end;

{ Registers the service, or points an existing one (an earlier install, or one set up with
  Install-Service.ps1 from the ZIP) at this copy, then starts it. Starts with Windows. The files
  that script copied go once the service runs from here, not before, and so does the folder that
  versions up to 1.3.0 kept the service in, with a copy of .NET of its own. }
procedure InstallService;
var
  BinPath: String;
  Registered: Boolean;
begin
  BinPath := '"\"' + ExpandConstant('{app}\OpenNetLimit.Service.exe') + '\""';
  if ServiceExists then
    Registered := RunHidden('sc.exe', 'config ' + ServiceName + ' binPath= ' + BinPath + ' start= auto') = 0
  else
    Registered := RunHidden('sc.exe', 'create ' + ServiceName + ' binPath= ' + BinPath + ' start= auto DisplayName= ' + ServiceName) = 0;
  if Registered and DirExists(ExpandConstant('{commonpf}\OpenNetLimit Service')) then
    if not DelTree(ExpandConstant('{commonpf}\OpenNetLimit Service'), True, True, True) then
      Log('The earlier copy of the service could not be deleted.');
  if Registered and FileExists(ExpandConstant('{app}\service\OpenNetLimit.Service.exe')) then
    if not DelTree(ExpandConstant('{app}\service'), True, True, True) then
      Log('The folder an earlier version kept the service in could not be deleted.');
  RunHidden('sc.exe', 'description ' + ServiceName + ' "Per-application bandwidth control and traffic monitoring."');
  RunHidden('sc.exe', 'failure ' + ServiceName + ' reset= 86400 actions= restart/5000/restart/15000/restart/60000');
  if RunHidden('sc.exe', 'start ' + ServiceName) <> 0 then
    Log('The service did not start. The app shows the reason once it connects.');
end;

{ Restart Manager closes the app before setup replaces its files, and opens it again after, but only
  a copy in setup's own Windows session. A copy in another session stays open, like the one a user
  has open while a deployment tool runs setup as SYSTEM, and its files can't be replaced. A silent
  setup then stops halfway, with the service gone. So anything still open is ended here. }
procedure CloseAppEverywhere;
begin
  RunHidden('taskkill.exe', '/F /IM OpenNetLimit.UI.exe');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    CloseAppEverywhere
  else if CurStep = ssPostInstall then
  begin
    InstallService;
    if WizardIsTaskSelected('addtopath') then
      AddToSystemPath(ExpandConstant('{app}'));
  end;
end;

{ Runs after the one in UninstallData.iss, which needs the service. Rules and history stay unless
  that one was asked to remove them. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Foreign: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    CloseAppEverywhere;
    Foreign := ForeignServiceFile;
    StopEngine(Foreign = '');
    if Foreign = '' then
    begin
      if ServiceExists then
        RunHidden('sc.exe', 'delete ' + ServiceName);
      { The service reserved the REST API's address for itself. }
      RunHidden('netsh.exe', 'http delete urlacl url=http://127.0.0.1:47719/');
      RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\EventLog\Application\' + ServiceName);
    end
    else
      Log('Left the ' + ServiceName + ' service alone. It runs ' + Foreign + ', another program.');
    RemoveFromSystemPath(ExpandConstant('{app}'));
    RemoveOwnStartupEntry;
  end;
end;
