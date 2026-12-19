#ifndef ProductVersion
  #error ProductVersion is required
#endif
#ifndef PayloadDir
  #error PayloadDir must point to a clean self-contained publish directory
#endif
#ifndef ReleaseOutput
  #error ReleaseOutput is required
#endif
#ifndef BuildNumber
  #error BuildNumber is required
#endif
#ifndef InstallerName
  #error InstallerName is required
#endif
#ifndef VCRedist
  #error VCRedist must point to the verified Microsoft x64 redistributable
#endif

[Setup]
AppId={{41485CB6-B2A3-4A39-A2EB-D3B8A15C70B4}
AppName=蔚蓝助手
AppVersion={#ProductVersion}
AppVerName=蔚蓝助手 v{#ProductVersion}
AppPublisher=AzurAssistant
VersionInfoVersion=1.0.8.0
VersionInfoDescription=蔚蓝助手完整安装包（支持应用内更新）
DefaultDirName={autopf}\AzurAssistant
DefaultGroupName=蔚蓝助手
DisableProgramGroupPage=yes
DisableDirPage=auto
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
AppMutex=Local\AzurAssistant.DesktopInstance
SetupMutex=AzurAssistant.Setup
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes
UninstallDisplayIcon={app}\AzurAssistant.exe
SetupIconFile={#PayloadDir}\assets\branding\app.ico
OutputDir={#ReleaseOutput}
OutputBaseFilename={#InstallerName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
Uninstallable=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked

[Files]
Source: "{#VCRedist}"; DestName: "vc_redist.x64.exe"; Flags: dontcopy noencryption
#include RuntimeCheckFiles
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "\payload-files.txt,\routes\*,\logs\*,\combat-templates\*,\cloudgame-data\*,\update-packages\*,\settings.json,\commissions.json,\weekly-progress.json,\update-state.json"; Flags: ignoreversion overwritereadonly recursesubdirs createallsubdirs

Source: "{#PayloadDir}\payload-files.txt"; DestDir: "{app}"; Flags: ignoreversion overwritereadonly; AfterInstall: CheckInstalledProgram

[InstallDelete]
Type: files; Name: "{app}\assets\routes\夏露露村测试.json"
Type: files; Name: "{app}\assets\routes\【内置】夏露露村采集测试-816f2d3b.json"

[Messages]
ErrorRenamingTemp=无法在目标目录替换文件。请关闭仍在使用该目录的程序，确认目录允许修改后重试。安装日志位于 %%TEMP%% 的 Setup Log 文件中。%n

[Icons]
Name: "{group}\蔚蓝助手"; Filename: "{app}\{code:SelectedHost}"; WorkingDir: "{app}"
Name: "{autodesktop}\蔚蓝助手"; Filename: "{app}\{code:SelectedHost}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{code:SelectedHost}"; Parameters: "--skip-startup-actions"; Description: "启动蔚蓝助手"; Flags: shellexec nowait postinstall skipifsilent; Check: CanStart
Filename: "{app}\{code:SelectedHost}"; Parameters: "--skip-startup-actions"; WorkingDir: "{app}"; Flags: nowait postinstall runascurrentuser skipifnotsilent; Check: RestartAfterInstall

[UninstallDelete]
Type: files; Name: "{app}\first-launch-notice.pending"
Type: files; Name: "{app}\enable-update-check.pending"

[Code]

const
  LoginKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  LoginName = 'AzurAssistant';
  SYNCHRONIZE = $00100000;
  WAIT_OBJECT_0 = 0;
  DesktopRuntimeUrl = 'https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0';
type
  TProbeStartup = record
    Size: LongWord;
    Reserved, Desktop, Title: THandle;
    X, Y, XSize, YSize, XChars, YChars, Attributes, Flags: LongWord;
    ShowWindow, ReservedSize: Word;
    ReservedData, StdInput, StdOutput, StdError: THandle;
  end;
  TProbeProcess = record
    Process, Thread: THandle;
    Pid, Tid: LongWord;
  end;
function CreateProbeProcess(Application: String; CommandLine, ProcessAttributes, ThreadAttributes: THandle;
  InheritHandles: Boolean; Flags: LongWord; Environment: THandle; Directory: String;
  var Startup: TProbeStartup; var Info: TProbeProcess): Boolean;
  external 'CreateProcessW@kernel32.dll stdcall';
function GetExitCodeProcess(Handle: THandle; var Code: LongWord): Boolean;
  external 'GetExitCodeProcess@kernel32.dll stdcall';
function TerminateProcess(Handle: THandle; Code: LongWord): Boolean;
  external 'TerminateProcess@kernel32.dll stdcall';
function OpenProcess(Access: LongWord; Inherit: Boolean; Pid: LongWord): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

var
  OldFiles, NewFiles: TArrayOfString;
  WasInstalled, RuntimeFilesReady, UseCompatHost: Boolean;
  PreviousDir, OriginalTarget, ApprovedTarget: String;
  Enrolled, SetupCompleted, GuardFailed: Boolean;

function SelectedHost(Param: String): String;
begin
  if UseCompatHost then Result := 'AzurAssistant-compat.exe'
  else Result := 'AzurAssistant.exe';
end;

function LoginCommand(Dir: String; Compat: Boolean): String;
begin
  Result := '"' + AddBackslash(Dir) + 'AzurAssistant-Login.exe" ';
  if Compat then Result := Result + '--compat'
  else Result := Result + '--standard';
end;

function OwnLoginCommand(Value, Dir: String): Boolean;
begin
  Result := (Dir <> '') and ((CompareText(Value, LoginCommand(Dir, False)) = 0) or
    (CompareText(Value, LoginCommand(Dir, True)) = 0));
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'AssistantDirectory', ExpandConstant('{app}'));
end;

procedure RemoveLegacyLogin(Dir: String);
var Value: String;
begin
  if RegQueryStringValue(HKCU, LoginKey, LoginName, Value) and OwnLoginCommand(Value, Dir) then
    if not RegDeleteValue(HKCU, LoginKey, LoginName) then Log('未能删除旧版蔚蓝助手登录项。');
end;

function IsAssistantLogin(Name, Source, Command, Arguments, WorkDir, Dir: String): Boolean;
begin
  Result := (Pos('AzurAssistant-Login-S-1-', Name) = 1) and
    (Source = 'AzurAssistant.41485CB6-B2A3-4A39-A2EB-D3B8A15C70B4.Login') and (Arguments = '') and
    (CompareText(RemoveBackslashUnlessRoot(WorkDir), RemoveBackslashUnlessRoot(Dir)) = 0) and
    ((CompareText(Command, AddBackslash(Dir) + 'AzurAssistant.exe') = 0) or
     (CompareText(Command, AddBackslash(Dir) + 'AzurAssistant-compat.exe') = 0));
end;

procedure RemoveLoginTasks(Dir: String);
var
  Service, Folder, Tasks, Task, Definition, Actions, Action: Variant;
  Name: String;
  I: Integer;
begin
  try
    Service := CreateOleObject('Schedule.Service');
    Service.Connect();
    Folder := Service.GetFolder('\');
    Tasks := Folder.GetTasks(0);
    for I := Tasks.Count downto 1 do begin
      try
        Task := Tasks.Item(I);
        Name := Task.Name;
        if Pos('AzurAssistant-Login-S-1-', Name) = 1 then begin
          Definition := Task.Definition;
          Actions := Definition.Actions;
          if Actions.Count = 1 then begin
            Action := Actions.Item(1);
            if IsAssistantLogin(Name, Definition.RegistrationInfo.Source, Action.Path, Action.Arguments,
              Action.WorkingDirectory, Dir) then Folder.DeleteTask(Name, 0);
          end;
        end;
      except
        Log('检查登录任务失败：' + GetExceptionMessage());
      end;
    end;
  except
    Log('无法清理登录任务：' + GetExceptionMessage());
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usUninstall then exit;
  RemoveLegacyLogin(ExpandConstant('{app}'));
  RemoveLoginTasks(ExpandConstant('{app}'));
end;

function IsOnlineUpdate(): Boolean;
begin
  Result := WizardSilent() and (ExpandConstant('{param:FROMUPDATE|0}') = '1');
end;

function LoginRepair(): Boolean;
begin
  Result := WizardSilent() and (ExpandConstant('{param:LOGINREPAIR|0}') = '1');
end;

function RestartAfterInstall(): Boolean;
begin
  Result := not GuardFailed and (IsOnlineUpdate() or LoginRepair());
end;

procedure ExtractGuard();
begin
  if RuntimeFilesReady then exit;
  ExtractTemporaryFiles('{tmp}\runtime-check\*');
  RuntimeFilesReady := True;
end;

function RunGuardAt(Operation, Target: String): Integer;
var
  Probe, Args, Dir: String;
  Code: Integer;
begin
  Result := -1;
  Dir := ExpandConstant('{tmp}\runtime-check');
  if UseCompatHost then Probe := 'RuntimeCheck-compat.exe' else Probe := 'RuntimeCheck.exe';
  ExtractGuard();
  Args := Operation + ' "' + RemoveBackslashUnlessRoot(Target) + '" "' + ExpandConstant('{srcexe}') + '"';
  if Exec(AddBackslash(Dir) + Probe, Args, Dir, SW_HIDE, ewWaitUntilTerminated, Code) then Result := Code;
  Log(Format('安装目录检查 %s，结果 %d', [Operation, Result]));
end;

function RunGuard(Operation: String): Integer;
begin
  Result := RunGuardAt(Operation, ExpandConstant('{app}'));
end;

{ Choose the directory before Setup freezes its destination and builds its file list. }
function NextButtonClick(CurPageID: Integer): Boolean;
var
  Code: Integer;
  Suggested: String;
  Suggestions: TArrayOfString;
begin
  Result := True;
  if not IsAdminInstallMode() then exit;
  if LoginRepair() or ((CurPageID <> wpSelectDir) and (CurPageID <> wpSelectTasks) and
     (CurPageID <> wpReady)) then exit;
  if CompareText(ApprovedTarget, WizardDirValue()) = 0 then exit;
  OriginalTarget := WizardDirValue();
  if IsOnlineUpdate() and not FileExists(AddBackslash(OriginalTarget) + 'AzurAssistant.exe') then exit;
  Code := RunGuardAt('inspect', OriginalTarget);
  Result := False;
  if Code = 3 then begin
    if not LoadStringsFromFile(ExpandConstant('{tmp}\runtime-check\suggested.txt'), Suggestions) or
       (GetArrayLength(Suggestions) <> 1) then begin
      MsgBox('未能读取建议的安全目录。', mbError, MB_OK);
      exit;
    end;
    Suggested := Suggestions[0];
    if MsgBox('原目录无法安全存放自动启动的程序。是否改用以下新目录？' + #13#10 +
        Suggested + #13#10 + '个人数据将保留，原目录权限不会改变。', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then begin
      Log('用户取消变更目录。');
      exit;
    end;
    WizardForm.DirEdit.Text := Suggested;
  end;
  ApprovedTarget := WizardDirValue();
  Result := True;
end;

function PrepareProgramDirectory(): String;
begin
  Result := '';
  if not IsAdminInstallMode() then begin
    if LoginRepair() then Result := '修复开机自启动需要使用当前管理员账户。';
    exit;
  end;
  if LoginRepair() then begin
    if (CompareText(ExpandConstant('{app}'), ExpandConstant('{param:DIR|}')) <> 0) or
       (RunGuard('repair') <> 0) then Result := '修复授权、安装包或目标目录已改变，未启用开机自启动。';
    exit;
  end;
  if (ApprovedTarget <> '') and (CompareText(ExpandConstant('{app}'), ApprovedTarget) <> 0) then begin
    Result := '安装目录已改变，请重新确认。';
    exit;
  end;
  if RunGuard('prepare') <> 0 then Result := '程序目录检查失败，请确认磁盘类型、目录权限、路径与现有安装文件。';
end;

function PrepareLoginRepair(): String;
begin
  Result := '';
  if not LoginRepair() then exit;
  try
    { Finish registration before Setup commits shortcuts and previous-install metadata. }
    if (ExtractTemporaryFiles('{app}\*') = 0) or
       (not FileExists(ExpandConstant('{tmp}\{{app}\AzurAssistant.exe'))) then begin
      Result := '未能解压已校验的修复文件。';
      exit;
    end;
    Enrolled := RunGuard('enroll') = 0;
    if not Enrolled then Result := '无法确认当前账户的登录任务。请检查任务计划程序及其他副本的开机自启动设置。';
  except
    Result := '未能准备开机自启动修复。' + GetExceptionMessage();
  end;
end;

procedure CheckInstalledProgram();
begin
  if not IsAdminInstallMode() then exit;
  GuardFailed := RunGuard('verify') <> 0;
  if GuardFailed then begin
    RemoveLoginTasks(ExpandConstant('{app}'));
    MsgBox('安装后的文件或目录权限未通过复检，程序不会自动启动。请检查安装目录。', mbError, MB_OK);
  end;
end;

function CanStart(): Boolean;
begin
  Result := not GuardFailed;
end;

function GetCustomSetupExitCode(): Integer;
begin
  if GuardFailed then Result := 9 else Result := 0;
end;

procedure DeinitializeSetup();
begin
  if Enrolled and not SetupCompleted then
    if RunGuard('undo') <> 0 then Log('登录项回滚失败，请检查当前账户的登录任务。');
end;

function InitializeSetup(): Boolean;
var
  Pid: Integer;
  Handle: THandle;
  WaitResult: LongWord;
begin
  Result := False;
  Pid := StrToIntDef(ExpandConstant('{param:WAITPID|0}'), 0);
  if RestartAfterInstall() and ((Pid <= 0) or (ExpandConstant('{param:DIR|}') = '')) then begin
    MsgBox('缺少当前助手的安装目录或进程。请在助手中重新发起更新。', mbError, MB_OK);
    exit;
  end;
  if Pid > 0 then begin
    Handle := OpenProcess(SYNCHRONIZE, False, Pid);
    if Handle <> 0 then begin
      WaitResult := WaitForSingleObject(Handle, 30000);
      CloseHandle(Handle);
      if WaitResult <> WAIT_OBJECT_0 then begin
        MsgBox('旧助手仍未退出，请关闭蔚蓝助手后重新运行安装包。', mbError, MB_OK);
        exit;
      end;
    end;
  end;
  Result := True;
end;

function RuntimeIssues(): String;
var
  Names: TArrayOfString;
  I: Integer;
  Version: Int64;
  Issue: String;
begin
  Names := ['msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll'];
  Result := '';
  for I := 0 to GetArrayLength(Names) - 1 do begin
    Issue := '';
    if not GetPackedVersion(ExpandConstant('{sys}\') + Names[I], Version) then
      Issue := Names[I] + ' 缺失或无法读取'
    else if ComparePackedVersion(Version, PackVersionComponents(14, 44, 0, 0)) < 0 then
      Issue := Names[I] + ' 当前 ' + VersionToStr(Version) + '，需要 14.44 或更高';
    if Issue <> '' then begin
      if Result <> '' then Result := Result + '；';
      Result := Result + Issue;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var Issues: String;
begin
  Result := MemoDirInfo + NewLine + NewLine + '运行环境：已内置 .NET 桌面运行时。';
  Issues := RuntimeIssues();
  if Issues = '' then Result := Result + NewLine + 'Visual C++ x64 运行库检查通过。'
  else Result := Result + NewLine + '安装时将补齐 Visual C++ x64 运行库：' + Issues + '。';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

function DirectoryIssue(): String;
var
  Dir, Source, First, Second: String;
  Created: Boolean;
begin
  Dir := ExpandConstant('{app}');
  if (CompareText(RemoveBackslashUnlessRoot(Dir), ExpandConstant('{localappdata}\AzurAssistant')) = 0) and
     not FileExists(AddBackslash(Dir) + 'AzurAssistant.exe') then begin
    Result := '该目录用于保存个人设置和路线，请选择其他程序安装目录。';
    exit;
  end;
  Result := '无法在安装目录创建、重命名或删除文件：' + Dir + '。请确认目标目录可修改。';
  Created := not DirExists(Dir);
  if Created and not ForceDirectories(Dir) then exit;
  try
    Source := ExpandConstant('{tmp}\directory-probe.tmp');
    if not SaveStringToFile(Source, '1', False) then begin
      Result := '无法写入安装临时目录：' + ExpandConstant('{tmp}');
      exit;
    end;
    First := GenerateUniqueName(Dir, '.tmp');
    if not CopyFile(Source, First, True) then exit;
    try
      Second := GenerateUniqueName(Dir, '.tmp');
      if not RenameFile(First, Second) then exit;
      First := Second;
      if DeleteFile(First) then Result := '';
    finally
      if FileExists(First) then DeleteFile(First);
    end;
  finally
    if Created then RemoveDir(Dir);
  end;
end;

function CheckDesktopRuntime(ExeName: String): String;
var
  Dir: String;
  Startup: TProbeStartup;
  Info: TProbeProcess;
  Code, WaitResult: LongWord;
begin
  Result := '';
  Dir := ExpandConstant('{tmp}\runtime-check');
  ExtractGuard();
  Startup.Size := SizeOf(Startup);
  { CREATE_NO_WINDOW keeps the console probe invisible. }
  if not CreateProbeProcess(Dir + '\' + ExeName, 0, 0, 0, False, $08000000, 0, Dir, Startup, Info) then begin
    Code := DLLGetLastError;
    Result := Format('检测程序未能启动（%d，%s）。', [Code, SysErrorMessage(Code)]);
    exit;
  end;
  CloseHandle(Info.Thread);
  try
    WaitResult := WaitForSingleObject(Info.Process, 10000);
    if WaitResult = WAIT_OBJECT_0 then begin
      if not GetExitCodeProcess(Info.Process, Code) then Result := '无法读取检测结果。'
      else if Code <> 0 then Result := Format('桌面运行时初始化失败（0x%.8x）。', [Code]
);
    end else begin
      TerminateProcess(Info.Process, 1);
      if WaitResult = 258 then Result := '等待桌面运行时启动超过 10 秒。'
      else Result := '无法确认检测程序已完成。';
    end;
  finally
    CloseHandle(Info.Process);
  end;
end;

function TestDesktopHost(Probe, Host: String): String;
begin
  try
    Result := CheckDesktopRuntime(Probe);
  except
    Result := '未能完成桌面运行时检测：' + GetExceptionMessage();
  end;
  if Result = '' then Log('.NET 10 桌面运行时启动检测通过：' + Host)
  else Log('.NET 10 桌面运行时启动检测失败：' + Host + '；' + Result);
end;

function SelectDesktopHost(): String;
var
  StandardIssue, CompatIssue, Issue: String;
  ErrorCode: Integer;
  Windows: TWindowsVersion;
begin
  Result := '';
  UseCompatHost := False;
  StandardIssue := TestDesktopHost('RuntimeCheck.exe', 'AzurAssistant.exe');
  if StandardIssue = '' then begin
    Log('选用普通启动入口 AzurAssistant.exe；无需检测兼容入口。');
    exit;
  end;
  CompatIssue := TestDesktopHost('RuntimeCheck-compat.exe', 'AzurAssistant-compat.exe');
  if CompatIssue = '' then begin
    UseCompatHost := True;
    Log('选用兼容启动入口 AzurAssistant-compat.exe。');
    exit;
  end;
  Issue := '普通入口：' + StandardIssue + #13#10 + '兼容入口：' + CompatIssue;
  GetWindowsVersionEx(Windows);
  if (Windows.Major < 10) or ((Windows.Major = 10) and (Windows.Build < 19041)) then
    Issue := Issue + #13#10 + '当前 Windows 低于助手支持的 Windows 10 2004。';
  Log('.NET 10 兼容性提示：' + Issue);
  if RestartAfterInstall() then begin
    Result := '两个启动入口均未通过运行检查。' + #13#10 + Issue;
    exit;
  end;
  Log('两个入口均未通过；继续安装时使用默认入口 AzurAssistant.exe。');
  if WizardSilent() then exit;
  if TaskDialogMsgBox('蔚蓝助手在这台电脑上可能无法运行', Issue + #13#10#13#10 +
    '安装包已自带 .NET 10 桌面运行时。你可以继续安装，也可以前往微软查看 Windows x64 桌面运行时下载。' + #13#10 +
    DesktopRuntimeUrl, mbInformation, MB_OKCANCEL, ['前往微软下载', '继续安装'], 0) = IDOK then
    if not ShellExecAsOriginalUser('open', DesktopRuntimeUrl, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode) then
      Log(Format('无法打开微软下载页（%d）。', [ErrorCode]));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Issues: String;
begin
  if IsOnlineUpdate() and not FileExists(AddBackslash(OriginalTarget) + 'AzurAssistant.exe') then begin
    Result := '未在目标目录找到要更新的蔚蓝助手：' + ExpandConstant('{app}');
    Log(Result);
    exit;
  end;
  Issues := RuntimeIssues();
  if Issues = '' then Log('Visual C++ x64 运行库检查通过。')
  else if not IsAdminInstallMode() then
    Result := '请使用管理员权限安装包内的 Visual C++ x64 运行库。'
  else begin
    Log('Visual C++ x64 运行库需要补齐：' + Issues);
    try
      ExtractTemporaryFile('vc_redist.x64.exe');
      if not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code) then
        Result := 'Visual C++ x64 安装程序无法启动，错误码 ' + IntToStr(Code) + '。'
      else if (Code = 3010) or (Code = 1641) then begin
        NeedsRestart := True;
        Result := 'Visual C++ x64 要求重启 Windows，请重启后再次运行安装包。';
      end
      else if ((Code <> 0) and (Code <> 1638)) or (RuntimeIssues() <> '') then
        Result := 'Visual C++ x64 修复后未通过检查，安装程序返回 ' + IntToStr(Code) + '。';
    except
      Result := '无法解压包内的 Visual C++ x64 运行库：' + GetExceptionMessage();
    end;
  end;
  if Result = '' then Result := SelectDesktopHost()
  else Result := Result + #13#10 + '检测到：' + Issues;
  if Result = '' then Result := PrepareProgramDirectory();
  if Result = '' then Result := DirectoryIssue();
  if Result = '' then Result := PrepareLoginRepair();
  if Result <> '' then begin
    Result := Result + #13#10 + '安装日志：' + ExpandConstant('{log}');
    Log(Result);
  end;
end;

function ManagedPath(Path: String): Boolean;
var
  Extension, Dir: String;
begin
  Path := Lowercase(Path);
  Result := False;
  if (Path = '') or (Pos('..', Path) > 0) or (Pos(':', Path) > 0) or (Path[1] = '\') or (Pos('/', Path) > 0) then exit;
  if (Pos('assets\', Path) = 1) or (Pos('models\', Path) = 1) or (Pos('licenses\', Path) = 1) then Result := True
  else if Pos('\', Path) = 0 then begin
    Extension := ExtractFileExt(Path);
    Result := (Extension = '.dll') or (Extension = '.pdb') or (Path = 'azurassistant.exe') or (Path = 'azurassistant-compat.exe') or
      (Path = 'azurassistant-login.exe') or
      (Path = 'release.json') or (Path = 'update-source.json') or (Path = 'readme.txt') or (Path = 'license') or
      (Path = 'azurassistant.deps.json') or (Path = 'azurassistant.runtimeconfig.json');
  end
  else begin
    Dir := ExtractFileDir(Path);
    Result := (Pos('|' + Dir + '|', '|cs|de|es|fr|it|ja|ko|pl|pt-br|ru|tr|zh-hans|zh-hant|') > 0)
      and PathEndsWith(Path, '.resources.dll', True);
  end;
end;

function InNewFiles(Path: String): Boolean;
var I: Integer;
begin
  Result := False;
  for I := 0 to GetArrayLength(NewFiles) - 1 do
    if CompareText(Path, NewFiles[I]) = 0 then begin Result := True; exit; end;
end;

function IsOrdinaryInstallPath(RelativePath: String): Boolean;
var
  Root, Path: String;
  Entry: TFindRec;
begin
  Result := False;
  Root := ExpandConstant('{app}');
  repeat
    if RelativePath = '' then Path := Root
    else Path := AddBackslash(Root) + RelativePath;
    if not FindFirst(Path, Entry) then exit;
    try
      if (Entry.Attributes and $400) <> 0 then exit;
    finally
      FindClose(Entry);
    end;
    if RelativePath = '' then break;
    RelativePath := ExtractFileDir(RelativePath);
  until False;
  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var I: Integer;
begin
  if CurStep = ssDone then SetupCompleted := not GuardFailed;
  if CurStep = ssInstall then begin
    PreviousDir := GetPreviousData('AssistantDirectory', '');
    WasInstalled := FileExists(ExpandConstant('{app}\AzurAssistant.exe')) or FileExists(ExpandConstant('{app}\payload-files.txt'));
    LoadStringsFromFile(ExpandConstant('{app}\payload-files.txt'), OldFiles);
  end;
  if CurStep = ssPostInstall then begin
    if GuardFailed then exit;
    if (OriginalTarget <> '') and (CompareText(OriginalTarget, ExpandConstant('{app}')) <> 0) and
       (CompareText(OriginalTarget, PreviousDir) = 0) then
      RemoveLoginTasks(OriginalTarget);
    RemoveLegacyLogin(ExpandConstant('{app}'));
    if (PreviousDir <> '') and (CompareText(PreviousDir, ExpandConstant('{app}')) <> 0) then begin
      RemoveLegacyLogin(PreviousDir);
      if not DirExists(PreviousDir) then RemoveLoginTasks(PreviousDir);
    end;
    if not WasInstalled and not LoginRepair() and
       ((CompareText(OriginalTarget, ExpandConstant('{app}')) = 0) or (OriginalTarget = '') or
        not FileExists(AddBackslash(OriginalTarget) + 'payload-files.txt') or
        FileExists(AddBackslash(OriginalTarget) + 'first-launch-notice.pending')) then
      if not SaveStringToFile(ExpandConstant('{app}\first-launch-notice.pending'), '1', False) then
        Log('无法保存首次启动使用说明标记');
    if not LoadStringsFromFile(ExpandConstant('{app}\payload-files.txt'), NewFiles) or (GetArrayLength(NewFiles) = 0) then begin
      Log('新程序文件清单无法读取，保留旧文件。');
      exit;
    end;
    for I := 0 to GetArrayLength(OldFiles) - 1 do
      if ManagedPath(OldFiles[I]) and not InNewFiles(OldFiles[I]) and IsOrdinaryInstallPath(OldFiles[I]) then
        if not DeleteFile(ExpandConstant('{app}\') + OldFiles[I]) then
          Log('无法移除旧程序文件：' + OldFiles[I]);
  end;
end;
