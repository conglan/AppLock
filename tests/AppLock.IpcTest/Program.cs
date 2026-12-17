// IPC 配置读取验证
// 验证普通权限下能否通过 IPC 从服务读取配置
using System.IO.Pipes;
using System.Text;
using AppLock.Core.Ipc;

Console.WriteLine("=== IPC 配置读取验证 ===");
Console.WriteLine($"当前用户: {Environment.UserName}");
Console.WriteLine($"是否管理员: {new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}");
Console.WriteLine();

// 1. 直接读文件（模拟普通权限 UI 的行为）
string configPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AppLock", "config.state");

Console.WriteLine("--- 1. 直接读文件 ---");
Console.WriteLine($"File.Exists: {File.Exists(configPath)}");
try
{
    string content = File.ReadAllText(configPath);
    Console.WriteLine($"读取成功，长度 {content.Length}");
}
catch (Exception ex)
{
    Console.WriteLine($"读取失败: {ex.GetType().Name} - {ex.Message}");
}

// 2. 通过 IPC 读配置
Console.WriteLine();
Console.WriteLine("--- 2. 通过 IPC 读配置 ---");
try
{
    using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
    await client.ConnectAsync(3000);

    using var reader = new StreamReader(client, Encoding.UTF8);
    using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

    await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.GetConfig));
    string? response = await reader.ReadLineAsync();

    if (string.IsNullOrEmpty(response))
    {
        Console.WriteLine("IPC 返回空");
    }
    else if (response == IpcResponses.Error)
    {
        Console.WriteLine("IPC 返回 ERROR");
    }
    else
    {
        Console.WriteLine($"IPC 读取成功，长度 {response.Length}");
        Console.WriteLine($"内容预览: {response[..Math.Min(200, response.Length)]}...");

        // 验证不含密码哈希
        bool leaksHash = response.Contains("PasswordHash\":\"") && !response.Contains("PasswordHash\":null");
        Console.WriteLine($"密码哈希是否泄漏: {(leaksHash ? "是（有问题）" : "否（正确）")}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"IPC 失败: {ex.GetType().Name} - {ex.Message}");
}

Console.WriteLine();
Console.WriteLine("=== 验证完成 ===");
