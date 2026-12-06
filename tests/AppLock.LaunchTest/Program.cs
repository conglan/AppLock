// LAUNCH_TARGET 链路验证
// 验证：服务能通过 IPC 启动目标进程（含 IFEO 摘除/恢复）
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using AppLock.Core.Ipc;

Console.WriteLine("=== LAUNCH_TARGET 链路验证 ===");
Console.WriteLine();

// 用 notepad 作为测试目标
string target = @"C:\Windows\System32\notepad.exe";
if (!File.Exists(target))
{
    Console.WriteLine($"[SKIP] 目标不存在：{target}");
    return 1;
}

// 清理可能残留的 notepad
foreach (var p in Process.GetProcessesByName("notepad"))
{
    try { p.Kill(); } catch { }
}
await Task.Delay(500);

Console.WriteLine($"目标：{target}");
Console.WriteLine("发送 LAUNCH_TARGET 请求...");

string response = await LaunchAsync(target);
Console.WriteLine($"服务响应：{response}");

if (response != IpcResponses.Success)
{
    Console.WriteLine("[FAIL] 服务未能启动目标");
    return 1;
}

// 等待进程出现
await Task.Delay(2000);
var procs = Process.GetProcessesByName("notepad");

if (procs.Length == 0)
{
    Console.WriteLine("[FAIL] 目标进程未出现");
    return 1;
}

Console.WriteLine($"[PASS] 目标进程已启动（PID {procs[0].Id}）");
Console.WriteLine($"       会话 ID: {procs[0].SessionId}（应为交互式会话，非 0）");

bool sessionOk = procs[0].SessionId != 0;
Console.WriteLine(sessionOk
    ? "[PASS] 运行在交互式会话（用户可见）"
    : "[FAIL] 运行在 Session 0（用户看不到）");

// 清理
foreach (var p in procs)
{
    try { p.Kill(); } catch { }
}

Console.WriteLine();
Console.WriteLine(sessionOk ? "=== 验证通过 ===" : "=== 验证失败 ===");
return sessionOk ? 0 : 1;

static async Task<string> LaunchAsync(string targetPath)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.LaunchTarget, targetPath));
        return await reader.ReadLineAsync() ?? "NULL";
    }
    catch (Exception ex)
    {
        return $"EXCEPTION: {ex.Message}";
    }
}
