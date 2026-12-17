using System.IO;
using System.IO.Pipes;
using System.Text;
using AppLock.Core.Ipc;

namespace AppLock.UI.Services;

/// <summary>与服务通信的客户端。</summary>
public static class ServiceClient
{
    /// <summary>提交密码解锁。返回服务端响应字符串。</summary>
    public static async Task<string> UnlockAsync(string appKey, string password, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.Unlock, appKey, IpcMessage.EncodePassword(password)),
            token);
    }

    /// <summary>取消解锁（关闭密码框）。</summary>
    public static async Task CancelAsync(string appKey, CancellationToken token = default)
    {
        await SendCommandAsync(IpcMessage.Encode(IpcCommands.Cancel, appKey), token);
    }

    /// <summary>
    /// 仅校验主密码，不产生解锁状态。
    /// 用于「退出 UI」「关闭保护」等敏感操作前的身份确认。
    /// 返回 SUCCESS / INVALID / LOCKED_OUT|秒数 / ERROR。
    /// </summary>
    public static async Task<string> VerifyPasswordAsync(string password, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.VerifyPassword, IpcMessage.EncodePassword(password)),
            token);
    }

    /// <summary>验证主密码并获取设置修改令牌。</summary>
    public static async Task<string> AuthorizeSettingsAsync(string password, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.AuthorizeSettings, IpcMessage.EncodePassword(password)),
            token);
    }

    /// <summary>推送配置到服务。</summary>
    public static async Task<string> UpdateConfigAsync(
        string authorizationToken, string json, CancellationToken token = default)
    {
        using var client = new NamedPipeClientStream(".", IpcNames.ConfigPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000, token);

        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

        await writer.WriteLineAsync(IpcMessage.Encode(
            IpcCommands.UpdateConfig, authorizationToken, json));
        return await reader.ReadLineAsync(token) ?? IpcResponses.Error;
    }

    /// <summary>
    /// 通过 IPC 读取配置（UI 以普通权限运行，无法直接读 ProgramData）。
    /// 返回 JSON 字符串；失败返回 null。
    /// </summary>
    public static async Task<string?> GetConfigAsync(CancellationToken token = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000, token);

            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.GetConfig));
            string? response = await reader.ReadLineAsync(token);

            if (string.IsNullOrEmpty(response) || response == IpcResponses.Error)
                return null;

            return response;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 通过 IPC 读取审计日志（UI 以普通权限运行，无法直接读 ProgramData）。
    /// 返回 JSON 数组字符串；失败返回 null。
    /// </summary>
    public static async Task<string?> GetLogsAsync(int count = 300, CancellationToken token = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000, token);

            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.GetLogs, count.ToString()));
            string? response = await reader.ReadLineAsync(token);

            if (string.IsNullOrEmpty(response) || response == IpcResponses.Error)
                return null;

            return response;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 设置主密码。newHash 为 Argon2id 哈希，oldPassword 用于验证旧密码（首次设置为空）。
    /// </summary>
    public static async Task<string> SetPasswordAsync(string newHash, string oldPassword, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.SetPassword,
                IpcMessage.EncodePassword(newHash),
                IpcMessage.EncodePassword(oldPassword)),
            token);
    }

    /// <summary>设置卸载密码。</summary>
    public static async Task<string> SetUninstallPasswordAsync(
        string authorizationToken, string newHash, string oldPassword, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.SetUninstallPassword,
                authorizationToken,
                IpcMessage.EncodePassword(newHash),
                IpcMessage.EncodePassword(oldPassword)),
            token);
    }

    /// <summary>
    /// 设置独立退出密码。newHash 为空表示清除（回退为校验主密码）。
    /// oldPassword 校验规则：已设退出密码则验退出密码，否则验主密码。
    /// </summary>
    public static async Task<string> SetExitPasswordAsync(string newHash, string oldPassword, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.SetExitPassword,
                IpcMessage.EncodePassword(newHash),
                IpcMessage.EncodePassword(oldPassword)),
            token);
    }

    public static async Task<string> SetRecoveryCodeAsync(
        string authorizationToken, string recoveryHash, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(
                IpcCommands.SetRecoveryCode,
                authorizationToken,
                IpcMessage.EncodePassword(recoveryHash)),
            token);
    }

    public static async Task<string> ClearRecoveryCodeAsync(
        string authorizationToken, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.ClearRecoveryCode, authorizationToken),
            token);
    }

    public static async Task<string> RecoverPasswordAsync(
        string recoveryCode, string newHash, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(
                IpcCommands.RecoverPassword,
                IpcMessage.EncodePassword(recoveryCode),
                IpcMessage.EncodePassword(newHash)),
            token);
    }

    /// <summary>启用/禁用 IFEO（由服务以 SYSTEM 权限执行）。</summary>
    public static async Task<string> SetIfeoAsync(
        bool enable, string authorizationToken, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.SetIfeo, authorizationToken, enable ? "1" : "0"),
            token);
    }

    /// <summary>请求卸载服务（卸载密码由服务端校验）。</summary>
    public static async Task<string> UninstallServiceAsync(
        string authorizationToken, string password, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(
                IpcCommands.UninstallService,
                authorizationToken,
                IpcMessage.EncodePassword(password)),
            token);
    }

    /// <summary>
    /// 请求服务启动目标应用。
    /// 服务（SYSTEM）负责摘除/恢复 IFEO 并在用户会话启动。
    /// </summary>
    public static async Task<string> LaunchTargetAsync(string targetPath, CancellationToken token = default)
    {
        return await SendCommandAsync(
            IpcMessage.Encode(IpcCommands.LaunchTarget, targetPath),
            token);
    }

    /// <summary>
    /// 告知服务 UI 的守护状态：
    ///   standby=true  → 用户主动退出，不要自动拉起（参数 1）
    ///   standby=false → UI 已启动，恢复自动拉起（参数 0）
    /// </summary>
    public static async Task SetUiStandbyAsync(bool standby, CancellationToken token = default)
    {
        try
        {
            await SendCommandAsync(
                IpcMessage.Encode(IpcCommands.UiStandby, standby ? "1" : "0"),
                token);
        }
        catch
        {
            // 服务不可用时忽略：不影响 UI 自身启停
        }
    }

    private static async Task<string> SendCommandAsync(string message, CancellationToken token)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000, token);

            using var reader = new StreamReader(client, Encoding.UTF8);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

            await writer.WriteLineAsync(message);
            return await reader.ReadLineAsync(token) ?? IpcResponses.Error;
        }
        catch (TimeoutException)
        {
            return IpcResponses.Error;
        }
        catch (IOException)
        {
            return IpcResponses.Error;
        }
        catch (UnauthorizedAccessException)
        {
            // 管道 ACL 拒绝（客户端不在受信任目录）
            return IpcResponses.Error;
        }
        catch (OperationCanceledException)
        {
            return IpcResponses.Error;
        }
    }
}
