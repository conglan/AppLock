using Microsoft.Win32;

namespace AppLock.Core.SystemIntegration;

/// <summary>
/// IFEO（Image File Execution Options）预启动拦截管理。
///
/// 原理：在 HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\&lt;exe&gt;
/// 下写入 Debugger 值，系统启动该 exe 时会先运行 Debugger 指定的程序（AppLock.Launcher）。
///
/// 注意：
/// 1. IFEO 按**文件名**匹配，改名即可绕过 → 必须配合服务的进程轮询兜底。
/// 2. 写 HKLM 需要管理员权限，因此只能由服务（SYSTEM）调用。
/// </summary>
public static class IfeoManager
{
    private const string IfeoRoot =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

    /// <summary>
    /// 为指定 exe 注册 IFEO Debugger。
    /// </summary>
    /// <param name="exeFileName">exe 文件名（含扩展名，如 notepad.exe）</param>
    /// <param name="launcherPath">AppLock.Launcher.exe 的完整路径</param>
    /// <returns>是否成功</returns>
    public static bool Register(string exeFileName, string launcherPath)
    {
        try
        {
            if (!File.Exists(launcherPath))
                return false;

            using var key = Registry.LocalMachine.CreateSubKey(
                $@"{IfeoRoot}\{exeFileName}", writable: true);

            if (key == null)
                return false;

            // Debugger 值必须带引号，否则路径含空格时会被截断。
            // 注意：GetDebugger 返回的值本身已带引号，若调用方把该值原样传回
            // （如 LAUNCH_TARGET 的「摘除→启动→恢复」流程），这里必须避免重复加引号，
            // 否则会写成 ""C:\...\AppLock.Launcher.exe""，导致系统无法启动目标程序。
            string value = launcherPath;
            if (!(value.StartsWith('"') && value.EndsWith('"')))
                value = $"\"{value}\"";

            key.SetValue("Debugger", value, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 移除指定 exe 的 IFEO Debugger 值。
    /// 键不存在时视为成功（幂等）。
    /// </summary>
    public static bool Unregister(string exeFileName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"{IfeoRoot}\{exeFileName}", writable: true);

            if (key == null)
                return true;

            if (key.GetValue("Debugger") != null)
                key.DeleteValue("Debugger", throwOnMissingValue: false);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>判断指定 exe 是否已注册 IFEO Debugger。</summary>
    public static bool IsRegistered(string exeFileName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"{IfeoRoot}\{exeFileName}", writable: false);

            return key?.GetValue("Debugger") is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取指定 exe 当前的 Debugger 值（未注册返回 null）。</summary>
    public static string? GetDebugger(string exeFileName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"{IfeoRoot}\{exeFileName}", writable: false);

            return key?.GetValue("Debugger") as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 批量同步：为列表中的 exe 注册 IFEO，并清理已不在列表中的 AppLock 注册项。
    /// </summary>
    /// <returns>(注册成功数, 清理数)</returns>
    public static (int Registered, int Removed) SyncAll(IEnumerable<string> exeFileNames, string launcherPath)
    {
        int registered = 0;
        int removed = 0;

        var wanted = new HashSet<string>(exeFileNames, StringComparer.OrdinalIgnoreCase);

        foreach (string name in wanted)
        {
            if (Register(name, launcherPath))
                registered++;
        }

        // 清理：遍历 IFEO 下所有子键，Debugger 指向 AppLock.Launcher 但已不在保护列表中的，移除
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(IfeoRoot, writable: false);
            if (root != null)
            {
                foreach (string subKeyName in root.GetSubKeyNames())
                {
                    if (wanted.Contains(subKeyName))
                        continue;

                    using var sub = root.OpenSubKey(subKeyName, writable: false);
                    if (sub?.GetValue("Debugger") is string debugger &&
                        debugger.Contains("AppLock.Launcher", StringComparison.OrdinalIgnoreCase) &&
                        Unregister(subKeyName))
                    {
                        removed++;
                    }
                }
            }
        }
        catch
        {
            // 清理失败不影响注册结果
        }

        return (registered, removed);
    }
}
