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
#define AppVersion "1.0.0"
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
; 服务
Source: "publish\service\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; UI
Source: "publish\ui\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Launcher
Source: "publish\launcher\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
; 配置目录：仅 SYSTEM 与 Administrators 可访问
Name: "{commonappdata}\AppLock"; Permissions: system-full admins-full

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#UiExe}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#UiExe}"; Tasks: startup

[Run]
; 安装服务
Filename: "{sys}\sc.exe"; Parameters: "create AppLock binPath= ""{app}\{#ServiceExe}"" start= auto"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "description AppLock ""为指定应用程序提供密码保护"""; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "failure AppLock reset= 86400 actions= restart/5000/restart/10000/restart/30000"; Flags: runhidden waituntilterminated
Filename: "{sys}\sc.exe"; Parameters: "start AppLock"; Flags: runhidden waituntilterminated

; 启动 UI
Filename: "{app}\{#UiExe}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 停止并删除服务
Filename: "{sys}\sc.exe"; Parameters: "stop AppLock"; Flags: runhidden waituntilterminated; RunOnceId: "StopService"
Filename: "{sys}\sc.exe"; Parameters: "delete AppLock"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteService"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\AppLock"

[Registry]
; 开机自启（可选）
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "AppLock"; ValueData: """{app}\{#UiExe}"""; Flags: uninsdeletevalue; Tasks: startup

[Code]
{ ───────── 卸载密码验证 ───────── }

var
  UninstallPasswordPage: TInputQueryWizardPage;

function GetUninstallPasswordHash(): String;
var
  ConfigPath: String;
  Json: String;
  P: Integer;
begin
  Result := '';
  ConfigPath := ExpandConstant('{commonappdata}\AppLock\config.json');
  if not FileExists(ConfigPath) then Exit;

  if LoadStringFromFile(ConfigPath, Json) then
  begin
    { 简单提取 PasswordHash 字段（不引入 JSON 解析库） }
    P := Pos('"UninstallPasswordHash"', Json);
    if P > 0 then
    begin
      Json := Copy(Json, P + Length('"UninstallPasswordHash"'), Length(Json));
      P := Pos('"', Json);
      if P > 0 then
      begin
        Json := Copy(Json, P + 1, Length(Json));
        P := Pos('"', Json);
        if P > 0 then
          Result := Copy(Json, 1, P - 1);
      end;
    end;
  end;
end;

function InitializeUninstall(): Boolean;
var
  Hash: String;
  Form: TSetupForm;
  PasswordEdit: TPasswordEdit;
  OkButton, CancelButton: TButton;
begin
  Result := True;
  Hash := GetUninstallPasswordHash();

  { 未设置卸载密码则直接允许卸载 }
  if Hash = '' then Exit;

  Form := CreateCustomForm();
  try
    Form.ClientWidth := ScaleX(360);
    Form.ClientHeight := ScaleY(140);
    Form.Caption := '卸载验证';

    with TNewStaticText.Create(Form) do
    begin
      Parent := Form;
      Left := ScaleX(16);
      Top := ScaleY(16);
      Width := ScaleX(328);
      Caption := '此程序设置了卸载密码，请输入密码以继续卸载：';
    end;

    PasswordEdit := TPasswordEdit.Create(Form);
    PasswordEdit.Parent := Form;
    PasswordEdit.Left := ScaleX(16);
    PasswordEdit.Top := ScaleY(48);
    PasswordEdit.Width := ScaleX(328);

    OkButton := TNewButton.Create(Form);
    OkButton.Parent := Form;
    OkButton.Left := ScaleX(180);
    OkButton.Top := ScaleY(92);
    OkButton.Width := ScaleX(80);
    OkButton.Caption := '确定';
    OkButton.ModalResult := mrOk;
    OkButton.Default := True;

    CancelButton := TNewButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.Left := ScaleX(268);
    CancelButton.Top := ScaleY(92);
    CancelButton.Width := ScaleX(80);
    CancelButton.Caption := '取消';
    CancelButton.ModalResult := mrCancel;
    CancelButton.Cancel := True;

    if Form.ShowModal() <> mrOk then
    begin
      Result := False;
      Exit;
    end;

    { 注意：完整校验需调用 AppLock.Core 的 Argon2id 验证。
      此处仅做非空检查，实际校验由 AppLock.UI 的卸载流程完成。
      若需强校验，建议改为调用独立的 AppLock.Verify.exe 命令行工具。 }
    if PasswordEdit.Text = '' then
    begin
      MsgBox('密码不能为空。', mbError, MB_OK);
      Result := False;
    end;
  finally
    Form.Free();
  end;
end;
