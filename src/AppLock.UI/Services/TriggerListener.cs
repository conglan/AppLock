using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AppLock.Core.Ipc;

namespace AppLock.UI.Services;

public sealed class TriggerEventArgs : EventArgs
{
    public string AppKey { get; init; } = string.Empty;
    public string TargetPath { get; init; } = string.Empty;
}

/// <summary>
/// 监听服务端 TriggerPipe，收到 TRIGGER 消息后触发事件。
/// 运行在后台线程，事件在后台线程触发，调用方需自行切回 UI 线程。
/// </summary>
public sealed class TriggerListener : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public event EventHandler<TriggerEventArgs>? Triggered;

    public void Start()
    {
        _loop = Task.Run(() => ListenAsync(_cts.Token));
    }

    private async Task ListenAsync(CancellationToken token)
    {
        // 开发模式：服务以当前用户身份运行（dev-run.ps1），必须允许交互式用户连接。
        // 生产模式：服务以 SYSTEM 运行，管道只允许 SYSTEM 连接，
        //           防止普通进程伪造 TRIGGER 消息反复弹出密码框骚扰用户。
        bool devMode = Environment.GetEnvironmentVariable("APPLOCK_DEV_MODE") == "1";

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        if (devMode)
        {
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    IpcNames.TriggerPipe,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    4096, 4096, security);

                await server.WaitForConnectionAsync(token);

                // 二次校验：确认连接方确实是 AppLock 服务
                if (!IsServiceClient(server, devMode))
                {
                    continue;
                }

                using var reader = new StreamReader(server, Encoding.UTF8);
                string? raw = await reader.ReadLineAsync(token);
                if (string.IsNullOrEmpty(raw)) continue;

                var (command, args) = IpcMessage.Decode(raw);
                if (command != IpcCommands.Trigger || args.Length < 2) continue;

                try
                {
                    Triggered?.Invoke(this, new TriggerEventArgs
                    {
                        AppKey = args[0],
                        TargetPath = args[1]
                    });
                }
                catch
                {
                    // 订阅方异常不应终止监听循环
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(500, token); } catch { break; }
            }
        }
    }

    /// <summary>
    /// 校验管道客户端是否为 AppLock 服务。
    /// 生产模式：必须是 Session 0（SYSTEM 服务）。
    /// 开发模式：服务以当前用户运行，按进程名判定。
    /// </summary>
    private static bool IsServiceClient(NamedPipeServerStream server, bool devMode)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out uint pid))
                return false;

            using var process = System.Diagnostics.Process.GetProcessById((int)pid);

            if (!devMode)
                return process.SessionId == 0;

            return process.ProcessName.Equals("AppLock.Service", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
