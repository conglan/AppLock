using System.IO;
using System.IO.Pipes;
using System.Text;

namespace AppLock.UI.Services;

/// <summary>
/// 单实例守卫。使用命名管道实现：第一个实例监听，后续实例发信号后退出。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _pipeName;
    private readonly Mutex _mutex;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public bool IsFirstInstance { get; }

    public SingleInstanceGuard(string name)
    {
        _pipeName = name + ".Pipe";

        try
        {
            _mutex = new Mutex(initiallyOwned: true, name, out bool createdNew);
            IsFirstInstance = createdNew;
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例异常退出，本实例接管
            _mutex = new Mutex(initiallyOwned: true, name, out _);
            IsFirstInstance = true;
        }
    }

    /// <summary>通知已运行的实例（把窗口唤到前台）。</summary>
    public void SignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(1000);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("SHOW");
        }
        catch
        {
            // 对方未响应，忽略
        }
    }

    /// <summary>开始监听后续实例的信号。</summary>
    public void StartListening(Action onSignal)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(token);

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? msg = await reader.ReadLineAsync(token);
                    if (msg == "SHOW") onSignal();
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }   // CTS 已释放（退出中），静默退出循环
                catch
                {
                    try { await Task.Delay(300, token); } catch { break; }
                }
            }
        }, token);
    }

    public void Dispose()
    {
        // 幂等：App.ExitApplication 与 App.OnExit 会各调用一次 Dispose，
        // 重复 Cancel 已释放的 CancellationTokenSource 会抛 ObjectDisposedException。
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }

        try { _cts?.Dispose(); }
        catch (ObjectDisposedException) { }

        try { _mutex.ReleaseMutex(); } catch { }
        try { _mutex.Dispose(); } catch { }
    }
}
