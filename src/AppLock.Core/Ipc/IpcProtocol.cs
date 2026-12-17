namespace AppLock.Core.Ipc;

/// <summary>命名管道名称常量。</summary>
public static class IpcNames
{
    /// <summary>服务 → UI：通知弹出密码框。</summary>
    public const string TriggerPipe = "AppLock_TriggerPipe";

    /// <summary>UI → 服务：提交密码、取消等命令。</summary>
    public const string CommandPipe = "AppLock_CommandPipe";

    /// <summary>Manager → 服务：更新配置。</summary>
    public const string ConfigPipe = "AppLock_ConfigPipe";
}

/// <summary>命令字。</summary>
public static class IpcCommands
{
    /// <summary>UI 请求解锁：UNLOCK|appKey|password</summary>
    public const string Unlock = "UNLOCK";

    /// <summary>UI 取消解锁：CANCEL|appKey</summary>
    public const string Cancel = "CANCEL";

    /// <summary>
    /// 校验主密码（不产生解锁状态）：VERIFY_PASSWORD|base64(password)
    /// 用于退出 UI 等敏感操作前的身份确认。
    /// 响应：SUCCESS / INVALID / LOCKED_OUT|秒数
    /// </summary>
    public const string VerifyPassword = "VERIFY_PASSWORD";

    /// <summary>
    /// 验证主密码并签发设置修改令牌：AUTHORIZE_SETTINGS|base64(password)
    /// 响应：SUCCESS|token / INVALID / LOCKED_OUT|秒数
    /// </summary>
    public const string AuthorizeSettings = "AUTHORIZE_SETTINGS";

    /// <summary>Manager 更新配置：UPDATE_CONFIG|json</summary>
    public const string UpdateConfig = "UPDATE_CONFIG";

    /// <summary>UI 读取配置：GET_CONFIG（服务返回 json）</summary>
    public const string GetConfig = "GET_CONFIG";

    /// <summary>
    /// UI 读取审计日志：GET_LOGS|count
    /// UI 是普通权限，读 ProgramData\AppLock\audit.log 会被 ACL 拒绝，
    /// 必须由服务（SYSTEM）代为读取。
    /// </summary>
    public const string GetLogs = "GET_LOGS";

    /// <summary>
    /// 设置主密码：SET_PASSWORD|base64(newHash)|base64(oldPasswordForVerify)
    /// 密码字段为服务独有，UPDATE_CONFIG 永不触碰。
    /// </summary>
    public const string SetPassword = "SET_PASSWORD";

    /// <summary>
    /// 设置卸载密码：SET_UNINSTALL_PASSWORD|settingsToken|base64(newHash)|base64(oldPasswordForVerify)
    /// </summary>
    public const string SetUninstallPassword = "SET_UNINSTALL_PASSWORD";

    /// <summary>
    /// 设置退出密码：SET_EXIT_PASSWORD|base64(newHash)|base64(oldPasswordForVerify)
    /// newHash 为空表示清除独立退出密码（回退为校验主密码）。
    /// 旧密码校验规则：已设退出密码则验退出密码，否则验主密码。
    /// </summary>
    public const string SetExitPassword = "SET_EXIT_PASSWORD";

    /// <summary>设置主密码恢复码：SET_RECOVERY_CODE|settingsToken|base64(recoveryHash)</summary>
    public const string SetRecoveryCode = "SET_RECOVERY_CODE";

    /// <summary>清除主密码恢复码：CLEAR_RECOVERY_CODE|settingsToken</summary>
    public const string ClearRecoveryCode = "CLEAR_RECOVERY_CODE";

    /// <summary>使用一次性恢复码重置主密码：RECOVER_PASSWORD|base64(recoveryCode)|base64(newHash)</summary>
    public const string RecoverPassword = "RECOVER_PASSWORD";

    /// <summary>Launcher 请求弹窗认证：REQUEST_PROMPT|appKey|targetPath</summary>
    public const string RequestPrompt = "REQUEST_PROMPT";

    /// <summary>
    /// 启用/禁用 IFEO：SET_IFEO|token|1或0
    /// IFEO 需写 HKLM，必须由服务（SYSTEM）执行，UI 无权限。
    /// </summary>
    public const string SetIfeo = "SET_IFEO";

    /// <summary>
    /// 卸载服务：UNINSTALL_SERVICE|settingsToken|base64(卸载密码)
    /// 卸载密码由服务端校验，UI 无权限直接 sc delete。
    /// </summary>
    public const string UninstallService = "UNINSTALL_SERVICE";

    /// <summary>
    /// 启动目标应用：LAUNCH_TARGET|targetPath
    /// 由服务（SYSTEM）执行，可摘除/恢复 IFEO Debugger。
    /// UI 与 Launcher 均为普通权限，无法写 HKLM。
    /// </summary>
    public const string LaunchTarget = "LAUNCH_TARGET";

    /// <summary>服务通知 UI：TRIGGER|appKey|targetPath</summary>
    public const string Trigger = "TRIGGER";

    /// <summary>
    /// UI 主动退出：UI_STANDBY
    /// 用户已通过退出密码验证，服务不应自动拉起 UI；
    /// 用户从开始菜单再次启动 UI 后，守护检测到进程会自动恢复。
    /// </summary>
    public const string UiStandby = "UI_STANDBY";
}

/// <summary>响应字。</summary>
public static class IpcResponses
{
    public const string Success = "SUCCESS";
    public const string Invalid = "INVALID";
    public const string LockedOut = "LOCKED_OUT";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string LimitReached = "LIMIT_REACHED";
    public const string Error = "ERROR";

    /// <summary>已触发弹窗，调用方应退出等待（用于 IFEO 避免递归）。</summary>
    public const string Pending = "PENDING";
}

/// <summary>
/// 管道消息编解码。使用 '|' 分隔，密码中若含 '|' 会被截断，
/// 因此密码在传输前需 Base64 编码。
/// </summary>
public static class IpcMessage
{
    public static string Encode(string command, params string[] args)
        => string.Join('|', new[] { command }.Concat(args));

    public static (string Command, string[] Args) Decode(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return (string.Empty, Array.Empty<string>());
        string[] parts = raw.Split('|');
        return (parts[0], parts.Skip(1).ToArray());
    }

    /// <summary>密码传输编码（避免分隔符冲突）。</summary>
    public static string EncodePassword(string password)
        => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(password));

    public static string DecodePassword(string encoded)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }
}
