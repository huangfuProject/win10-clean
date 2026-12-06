; Win10 Clean 安装包脚本
; 编译前先发布两个自包含目录（见 README“从源码构建”一节），再执行：
;   "%LOCALAPPDATA%\Programs\Inno Setup 7\ISCC.exe" installer\Win10Clean.iss
; 产物：artifacts\installer\Win10Clean-Setup-<版本>.exe

#define AppName "Win10 Clean"
#define AppVersion "0.1.0"
#define AppExe "Win10Clean.App.exe"
#define ServiceName "Win10Clean.Service"
#define ServiceExe "Win10Clean.Service.exe"

[Setup]
; 固定不变的 AppId：升级安装靠它识别为同一个程序；花括号要写成两个。
AppId={{318d2017-1dba-43a8-8aaa-c0bad03932ea
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} 安装程序
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
; 安装向导、控制面板里的程序图标与卸载列表图标都改用同一个图标。
SetupIconFile=app.ico

; 注册系统服务必须提权；安装包按 64 位模式写入 {app}\service。
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; 安装前让占用文件的界面进程退出（服务由下面的代码单独停止）。
CloseApplications=yes
RestartApplications=no

OutputDir=..\artifacts\installer
OutputBaseFilename=Win10Clean-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
; Inno Setup 7 自带简体中文语言包；第一种语言是安装向导的默认语言。
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
; 两种语言共用这些中文提示（程序本身只面向中文用户）。
ServiceInstallFailed=后台服务注册失败（sc 返回 %1）。%n程序仍然可用，但系统级的扫描和清理不可用。
ServiceStartFailed=后台服务已注册，但启动失败（sc 返回 %1）。%n重启电脑后再试，或检查事件查看器里的应用日志。

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\artifacts\publish\App\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\artifacts\publish\Service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; 安装程序是提权运行的，界面要以原来的普通用户身份启动，所以用 runasoriginaluser。
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
; 隔离区里是用户已经“删除”、等待过期清除的文件，卸载时一并清掉。
Type: filesandordirs; Name: "{commonappdata}\Win10Clean"

[Code]
const
  ServiceName = '{#ServiceName}';
  ServiceNotExists = 1060;

{ 调用 sc.exe，返回它的退出码；连 sc.exe 都没能启动时返回 -1。 }
function RunSc(const Params: String): Integer;
var
  ResultCode: Integer;
begin
  if Exec(ExpandConstant('{sys}\sc.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := ResultCode
  else
    Result := -1;
end;

procedure StopAndDeleteService();
begin
  RunSc('stop "' + ServiceName + '"');
  RunSc('delete "' + ServiceName + '"');
end;

{ 复制文件之前先停掉正在运行的服务，否则服务程序被占用，新版本写不进去。 }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  RunSc('stop "' + ServiceName + '"');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ServicePath: String;
  CreateCode: Integer;
  StartCode: Integer;
begin
  if CurStep <> ssPostInstall then
    Exit;

  { 先删再建：升级安装时旧的二进制路径作废。 }
  StopAndDeleteService();
  ServicePath := ExpandConstant('{app}\service\{#ServiceExe}');

  { binPath 的值本身带引号，安装路径里有空格时服务管理器也能正确解析。 }
  CreateCode := RunSc('create "' + ServiceName + '" binPath= ' + #34 + '\' + #34 + ServicePath + '\' + #34 + #34 +
    ' start= auto');
  if CreateCode <> 0 then
  begin
    SuppressibleMsgBox(FmtMessage(ExpandConstant('{cm:ServiceInstallFailed}'), [IntToStr(CreateCode)]), mbError, MB_OK, IDOK);
    Exit;
  end;

  { 崩溃后 5 秒自动重启，连续失败的计数一天后归零。 }
  RunSc('failure "' + ServiceName + '" reset= 86400 actions= restart/5000/restart/5000/restart/5000');

  StartCode := RunSc('start "' + ServiceName + '"');
  if StartCode <> 0 then
    SuppressibleMsgBox(FmtMessage(ExpandConstant('{cm:ServiceStartFailed}'), [IntToStr(StartCode)]), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopAndDeleteService();
end;
