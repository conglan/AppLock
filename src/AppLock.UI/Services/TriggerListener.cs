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
    private bool _disposed;

    public event EventHandler<TriggerEventArgs>? Triggered;

    public void Start()
    {
        _loop = Task.Run(() => ListenAsync(_cts.Token));
    }

    private async Task ListenAsync(CancellationToken token)
    {
        // 管道 ACL：
        //   安装版：服务以 SYSTEM 运行，只允许 SYSTEM 连接，防止普通进程伪造 TRIGGER。
        //   绿色版：服务以管理员身份运行在用户会话，必须允许 Administrators 连接。
        // 两种情况下都由 IsServiceClient 做二次校验（进程名 + 同目录/Session 0）。
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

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
                if (!IsServiceClient(server))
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
            catch (ObjectDisposedException) { break; }   // CTS 已释放（退出中），静默退出循环
            catch
            {
                try { await Task.Delay(500, token); } catch { break; }
            }
        }
    }

    /// <summary>
    /// 校验管道客户端是否为 AppLock 服务。
    ///
    /// 判定依据（任一满足即可）：
    ///   1. 客户端 exe 与 UI 位于**同一目录**（安装版与绿色版都满足）
    ///   2. 客户端运行在 Session 0（安装版的服务）
    ///
    /// 不再强制要求 Session 0：绿色版不安装服务，服务以管理员身份运行在
    /// 用户会话（Session 1），若只认 Session 0 会导致密码框永远不弹出。
    /// </summary>
    private static bool IsServiceClient(NamedPipeServerStream server)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out uint pid))
                return false;

            using var process = System.Diagnostics.Process.GetProcessById((int)pid);

            // 1. 进程名必须是 AppLock.Service
            if (!process.ProcessName.Equals("AppLock.Service", StringComparison.OrdinalIgnoreCase))
                return false;

            // 2. 安装版：服务在 Session 0
            if (process.SessionId == 0)
                return true;

            // 3. 绿色版：服务与 UI 同目录
            string? clientPath = TryGetProcessPath(process);
            string? uiDir = Path.GetDirectoryName(Environment.ProcessPath);

            if (!string.IsNullOrEmpty(clientPath) && !string.IsNullOrEmpty(uiDir))
            {
                string? clientDir = Path.GetDirectoryName(clientPath);
                if (string.Equals(clientDir, uiDir, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>获取进程的可执行文件完整路径。</summary>
    private static string? TryGetProcessPath(System.Diagnostics.Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            // 跨会话/权限不足时无法读取，返回 null
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    public void Dispose()
    {
        // 幂等：App.ExitApplication 与 App.OnExit 会各调用一次 Dispose，
        // 若重复 Cancel/Dispose 已释放的 CancellationTokenSource 会抛
        // ObjectDisposedException（"The CancellationTokenSource has been disposed"）。
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }

        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }

        try { _cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }
}
