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

  关键：必须在 InitializeUninstall 里验证，不能放在
  InitializeUninstallProgressForm —— 后者在「进度窗体」显示时才调用，
  此时向导页早已走完，CreateInputQueryPage 创建的页面永远不会显示，
  密码校验形同虚设（任何人都能直接卸载）。 }

function HasUninstallPassword(): Boolean;
var
  ServiceExe: String;
  ResultCode: Integer;
begin
  Result := False;
  ServiceExe := ExpandConstant('{app}\{#ServiceExe}');
  if not FileExists(ServiceExe) then Exit;

  { 退出码：0 = 已设置卸载密码，1 = 未设置，2 = 读取失败/配置不可信
    失败关闭：2 必须按「已设置密码」处理，否则篡改 config.state 让校验失败，
    就能跳过密码框直接卸载。 }
  if Exec(ServiceExe, '--has-uninstall-password', '', SW_HIDE,
          ewWaitUntilTerminated, ResultCode) then
    Result := (ResultCode <> 1);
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

{ 卸载入口：先验证密码，失败则直接中止卸载。
  静默卸载（/SILENT、/VERYSILENT）无法交互输入密码，一律拒绝，
  否则「静默卸载」就成了绕过密码的后门。 }
function InitializeUninstall(): Boolean;
var
  Form: TSetupForm;
  PasswordEdit: TPasswordEdit;
  OkButton, CancelButton: TButton;
  PromptLabel: TLabel;
begin
  Result := True;

  { 未设置卸载密码：允许卸载 }
  if not HasUninstallPassword() then Exit;

  { 静默卸载无法输入密码，直接拒绝 }
  if UninstallSilent() then
  begin
    MsgBox('此程序设置了卸载密码，无法静默卸载。', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  { 用原生窗体收集密码：卸载向导页在 InitializeUninstall 阶段尚未创建，
    因此这里自建一个最小对话框，而不是 CreateInputQueryPage。
    注意：CreateCustomForm 自 6.6.0 起要求宽高作为参数传入，
    且会自动缩放，不能再对宽高调用 ScaleX/ScaleY。 }
  Form := CreateCustomForm(360, 140, False, False);
  try
    Form.Caption := '卸载验证 - AppLock';
    Form.Position := poScreenCenter;

    PromptLabel := TLabel.Create(Form);
    PromptLabel.Parent := Form;
    PromptLabel.Left := ScaleX(16);
    PromptLabel.Top := ScaleY(16);
    PromptLabel.Width := ScaleX(328);
    PromptLabel.Caption := '此程序设置了卸载密码，请输入密码以继续卸载：';

    PasswordEdit := TPasswordEdit.Create(Form);
    PasswordEdit.Parent := Form;
    PasswordEdit.Left := ScaleX(16);
    PasswordEdit.Top := ScaleY(48);
    PasswordEdit.Width := ScaleX(328);

    OkButton := TButton.Create(Form);
    OkButton.Parent := Form;
    OkButton.Caption := '确定';
    OkButton.Left := ScaleX(184);
    OkButton.Top := ScaleY(92);
    OkButton.Width := ScaleX(75);
    OkButton.Default := True;
    OkButton.ModalResult := mrOk;

    CancelButton := TButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.Caption := '取消';
    CancelButton.Left := ScaleX(269);
    CancelButton.Top := ScaleY(92);
    CancelButton.Width := ScaleX(75);
    CancelButton.Cancel := True;
    CancelButton.ModalResult := mrCancel;

    { 循环直到密码正确或用户取消 }
    while True do
    begin
      PasswordEdit.Text := '';
      if Form.ShowModal() <> mrOk then
      begin
        Result := False;
        Exit;
      end;

      if VerifyUninstallPassword(PasswordEdit.Text) then
        Exit;

      MsgBox('卸载密码不正确。', mbError, MB_OK);
    end;
  finally
    Form.Free();
  end;
end;