; AppLock 安装脚本（Inno Setup 6）
;
; 编译方式：
;   1. 安装 Inno Setup 6：https://jrsoftware.org/isdl.php
;   2. 先执行 dotnet publish 生成发布文件（见下方 PublishDir）
;   3. 用 Inno Setup Compiler 打开本文件，按 F9 编译
;
; 发布命令示例：
;   dotnet publish src/AppLock.Service -c Release -r win-x64 --self-contained false -o publish/service
;   dotnet publish src/AppLock.UI      -c Release -r win-x64 --self-contained false -o publish/ui
;   dotnet publish src/AppLock.Launcher -c Release -r win-x64 --self-contained false -o publish/launcher

#define AppName "AppLock"
; 版本号可由命令行覆盖：iscc /DAppVersion=1.2.0 installer\AppLock.iss
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppPublisher "AppLock"
#define ServiceExe "AppLock.Service.exe"
#define UiExe "AppLock.UI.exe"
#define LauncherExe "AppLock.Launcher.exe"

[Setup]
AppId={{8F3A2C71-4B5D-4E9A-9C1F-7D2E5A8B3C60}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
OutputDir=output
OutputBaseFilename=AppLock-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#UiExe}
DisableProgramGroupPage=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "startup"; Description: "开机自动启动 AppLock"; GroupDescription: "附加选项:"
Name: "ifeo"; Description: "启用预启动拦截（IFEO，零闪烁）"; GroupDescription: "附加选项:"; Flags: unchecked

[Files]
; 注意：Source 路径相对于本 .iss 文件所在目录（installer\），
; 而 publish.ps1 输出到仓库根目录的 publish\，因此需要 ..\ 前缀。
; 服务
Source: "..\publish\service\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; UI
Source: "..\publish\ui\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Launcher
Source: "..\publish\launcher\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
; 配置目录：仅 SYSTEM 与 Administrators 可访问
Name: "{commonappdata}\AppLock"; Permissions: system-full admins-full

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#UiExe}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#UiExe}"; Tasks: startup

[Run]
; 安装服务。
; 注意：不使用 sc.exe 直接创建，而是调用 Service.exe 的 CLI 模式，
; 因为 CLI 内部会处理「服务已存在」的情况，并额外做 DACL 加固
; （移除普通用户的 STOP/DELETE 权限）。
; 若用 sc create 且服务已存在，会返回非 0 导致安装中断。
Filename: "{app}\{#ServiceExe}"; Parameters: "--install-service"; \
    StatusMsg: "正在安装后台服务..."; Flags: runhidden waituntilterminated

; 启动 UI
Filename: "{app}\{#UiExe}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 停止并删除服务。
; 同样走 CLI，避免服务进程内自杀导致 delete 未执行的问题。
Filename: "{app}\{#ServiceExe}"; Parameters: "--uninstall-service"; \
    StatusMsg: "正在卸载后台服务..."; Flags: runhidden waituntilterminated; RunOnceId: "UninstallService"

[UninstallDelete]
; 只删除程序目录下的残留文件。
; **不删除** {commonappdata}\AppLock —— 那里是用户配置（含密码哈希），
; 卸载程序不应擅自清空。若用户要彻底清除，需手动删除。
Type: filesandordirs; Name: "{app}\*.log"

[Registry]
; 开机自启（可选）
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "AppLock"; ValueData: """{app}\{#UiExe}"""; Flags: uninsdeletevalue; Tasks: startup


[Code]
{ ───────── 卸载密码验证 ─────────
  校验逻辑全部交给 AppLock.Service.exe 的 CLI 模式，
  安装脚本只负责收集密码并传递结果。
  使用 TInputQueryWizardPage（Inno Setup 各版本稳定支持）。 }

var
  UninstallPasswordPage: TInputQueryWizardPage;

function HasUninstallPassword(): Boolean;
var
  ServiceExe: String;
  ResultCode: Integer;
begin
  Result := False;
  ServiceExe := ExpandConstant('{app}\{#ServiceExe}');
  if not FileExists(ServiceExe) then Exit;

  { 退出码：0 = 已设置卸载密码，1 = 未设置，2 = 读取失败 }
  if Exec(ServiceExe, '--has-uninstall-password', '', SW_HIDE,
          ewWaitUntilTerminated, ResultCode) then
    Result := (ResultCode = 0);
end;

function VerifyUninstallPassword(const Password: String): Boolean;
var
  ServiceExe: String;
  TempFile: String;
  ResultCode: Integer;
begin
  Result := False;
  ServiceExe := ExpandConstant('{app}\{#ServiceExe}');
  if not FileExists(ServiceExe) then Exit;

  { 密码写入临时文件传递，避免在进程命令行中暴露 }
  TempFile := ExpandConstant('{tmp}\applock_uninstall_pwd.txt');
  if not SaveStringToFile(TempFile, Password, False) then Exit;

  try
    { 退出码：0 = 密码正确，1 = 密码错误，2 = 读取失败 }
    if Exec(ServiceExe, '--verify-uninstall-password-file "' + TempFile + '"',
            '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Result := (ResultCode = 0);
  finally
    DeleteFile(TempFile);
  end;
end;

procedure InitializeUninstallProgressForm();
begin
  { 未设置卸载密码则跳过验证 }
  if not HasUninstallPassword() then Exit;

  UninstallPasswordPage := CreateInputQueryPage(wpWelcome,
    '卸载验证', '此程序设置了卸载密码',
    '请输入卸载密码以继续卸载。');
  UninstallPasswordPage.Add('密码：', True);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if Assigned(UninstallPasswordPage) and (CurPageID = UninstallPasswordPage.ID) then
  begin
    if UninstallPasswordPage.Values[0] = '' then
    begin
      MsgBox('密码不能为空。', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if not VerifyUninstallPassword(UninstallPasswordPage.Values[0]) then
    begin
      MsgBox('卸载密码不正确。', mbError, MB_OK);
      Result := False;
    end;
  end;
end;