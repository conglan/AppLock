// 主密码保护验证
// 验证：通过 UPDATE_CONFIG 保存配置后，主密码不会被抹除
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AppLock.Core.Config;
using AppLock.Core.Ipc;
using AppLock.Core.Models;
using AppLock.Core.Security;

Console.WriteLine("=== 主密码保护验证 ===");
Console.WriteLine();

// 1. 通过 SET_PASSWORD 设置初始密码（走服务，确保服务内存与磁盘一致）
string initialHash = PasswordHasher.Hash("InitialPass123");
string setResponse = await SetPasswordAsync(initialHash, string.Empty);
Console.WriteLine($"1. SET_PASSWORD 响应：{setResponse}");

if (setResponse != IpcResponses.Success)
{
    Console.WriteLine("   [FAIL] 设置密码失败（服务未运行？）");
    return 1;
}

// 2. 模拟 UI 行为：GET_CONFIG 拿到配置（PasswordHash 应为 null）
string? json = await GetConfigAsync();
if (json == null)
{
    Console.WriteLine("   [FAIL] GET_CONFIG 失败");
    return 1;
}

var uiConfig = JsonSerializer.Deserialize<AppLockConfig>(json, ConfigStore.JsonOptions)!;
Console.WriteLine($"2. GET_CONFIG 返回：PasswordHash={(uiConfig.PasswordHash == null ? "null（正确）" : "非空（有问题）")}");
Console.WriteLine($"   PasswordConfigured={uiConfig.PasswordConfigured}（UI 应读此字段判断是否已设密码）");
Console.WriteLine($"   HasPassword={uiConfig.HasPassword}（由哈希推导，UI 拿不到哈希时恒为 false）");

if (!uiConfig.PasswordConfigured)
{
    Console.WriteLine("   [FAIL] PasswordConfigured 为 false，UI 会误判为未设密码");
    return 1;
}

// 3. 模拟 UI 修改设置（加一个应用）后推送
uiConfig.ProtectedApps.Add(new ProtectedApp
{
    DisplayName = "测试应用",
    FileName = "test.exe",
    ExecutablePath = @"C:\test.exe"
});

string pushJson = JsonSerializer.Serialize(uiConfig, new JsonSerializerOptions(ConfigStore.JsonOptions) { WriteIndented = false });
string response = await UpdateConfigAsync(pushJson);
Console.WriteLine($"3. UPDATE_CONFIG 响应：{response}");

// 4. 验证磁盘上的密码是否还在
var afterSave = ConfigStore.Load();
bool passwordIntact = !string.IsNullOrEmpty(afterSave.PasswordHash)
                      && PasswordHasher.Verify("InitialPass123", afterSave.PasswordHash);

Console.WriteLine($"4. 保存后密码状态：");
Console.WriteLine($"   PasswordHash 非空: {!string.IsNullOrEmpty(afterSave.PasswordHash)}");
Console.WriteLine($"   旧密码仍可验证: {passwordIntact}");
Console.WriteLine($"   PasswordConfigured: {afterSave.PasswordConfigured}");
Console.WriteLine($"   应用数量: {afterSave.ProtectedApps.Count}");

// 5. 验证卸载密码标志位
Console.WriteLine();
Console.WriteLine("5. 卸载密码标志位验证：");
string uninstallHash = PasswordHasher.Hash("UninstallPass456");
string setUninstallResp = await SetUninstallPasswordAsync(uninstallHash, string.Empty);
Console.WriteLine($"   SET_UNINSTALL_PASSWORD 响应：{setUninstallResp}");

string? json2 = await GetConfigAsync();
var uiConfig2 = JsonSerializer.Deserialize<AppLockConfig>(json2!, ConfigStore.JsonOptions)!;
Console.WriteLine($"   GET_CONFIG 返回 UninstallPasswordConfigured={uiConfig2.UninstallPasswordConfigured}");
Console.WriteLine($"   GET_CONFIG 返回 UninstallPasswordHash={(uiConfig2.UninstallPasswordHash == null ? "null（正确）" : "非空（有问题）")}");

bool uninstallFlagOk = uiConfig2.UninstallPasswordConfigured && uiConfig2.UninstallPasswordHash == null;

Console.WriteLine();
if (passwordIntact && afterSave.ProtectedApps.Count == 1 && afterSave.PasswordConfigured && uninstallFlagOk)
{
    Console.WriteLine("=== [PASS] 主密码未被抹除，标志位正确，配置正常保存 ===");
    return 0;
}
else
{
    Console.WriteLine("=== [FAIL] 存在异常 ===");
    return 1;
}

static async Task<string> SetPasswordAsync(string hash, string oldPassword)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.SetPassword,
            IpcMessage.EncodePassword(hash), IpcMessage.EncodePassword(oldPassword)));
        return await reader.ReadLineAsync() ?? "NULL";
    }
    catch (Exception ex) { return $"EXCEPTION: {ex.Message}"; }
}

static async Task<string> SetUninstallPasswordAsync(string hash, string oldPassword)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.SetUninstallPassword,
            IpcMessage.EncodePassword(hash), IpcMessage.EncodePassword(oldPassword)));
        return await reader.ReadLineAsync() ?? "NULL";
    }
    catch (Exception ex) { return $"EXCEPTION: {ex.Message}"; }
}

static async Task<string?> GetConfigAsync()
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.GetConfig));
        return await reader.ReadLineAsync();
    }
    catch { return null; }
}

static async Task<string> UpdateConfigAsync(string json)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.ConfigPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.UpdateConfig, json));
        return await reader.ReadLineAsync() ?? "NULL";
    }
    catch (Exception ex) { return $"EXCEPTION: {ex.Message}"; }
}
