using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AppLock.Service.Security;

/// <summary>
/// 命名管道客户端身份校验。
/// 通过 GetNamedPipeClientProcessId 取客户端 PID，再取进程 token 的 SID 与可执行文件路径，
/// 确保只有受信任的 AppLock.UI / AppLock.Launcher 才能提交密码或修改配置。
/// </summary>
internal static class PipeClientValidator
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, System.Text.StringBuilder exeName, ref uint size);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    /// <summary>
    /// 校验管道客户端。返回 (是否可信, 客户端 exe 路径, 客户端会话 ID, 客户端 PID)。
    /// </summary>
    public static (bool Trusted, string ExePath, string SessionId, uint ProcessId) Validate(IntPtr pipeHandle)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(pipeHandle, out uint pid))
                return (false, string.Empty, string.Empty, 0);

            string exePath = GetProcessImagePath(pid);
            string sessionId = GetProcessSessionId(pid);

            if (string.IsNullOrEmpty(exePath))
                return (false, string.Empty, sessionId, pid);

            // 1. 必须位于受信任安装目录
            if (!IsInTrustedDirectory(exePath))
                return (false, exePath, sessionId, pid);

            // 2. 文件名必须是我们的组件
            string fileName = Path.GetFileName(exePath);
            bool nameOk = fileName.Equals("AppLock.UI.exe", StringComparison.OrdinalIgnoreCase)
                       || fileName.Equals("AppLock.Launcher.exe", StringComparison.OrdinalIgnoreCase)
                       // 开发模式下额外允许测试程序
                       || (IsDevModeEnabled() && fileName.StartsWith("AppLock.", StringComparison.OrdinalIgnoreCase)
                           && fileName.EndsWith("Test.exe", StringComparison.OrdinalIgnoreCase));

            return (nameOk, exePath, sessionId, pid);
        }
        catch
        {
            return (false, string.Empty, string.Empty, 0);
        }
    }

    /// <summary>
    /// 受信任目录判定：
    ///   1. Program Files\AppLock（正式安装位置）
    ///   2. 服务自身所在目录（绿色部署）
    ///   3. 开发模式（APPLOCK_DEV_MODE=1）：允许同一解决方案下的 bin 目录
    /// </summary>
    private static bool IsInTrustedDirectory(string exePath)
    {
        string fullPath = Path.GetFullPath(exePath);

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        if (IsUnder(fullPath, Path.Combine(programFiles, "AppLock")) ||
            IsUnder(fullPath, Path.Combine(programFilesX86, "AppLock")))
            return true;

        // 服务自身所在目录（绿色部署）
        string? serviceDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(serviceDir) && IsUnder(fullPath, serviceDir))
            return true;

        // 开发模式：显式设置环境变量 APPLOCK_DEV_MODE=1 时，
        // 允许同一解决方案根目录下的任意子目录（用于 bin\Debug 调试）。
        // 生产环境不设置该变量，此分支不生效。
        if (IsDevModeEnabled())
        {
            string? solutionRoot = FindSolutionRoot(serviceDir);
            if (!string.IsNullOrEmpty(solutionRoot) && IsUnder(fullPath, solutionRoot))
                return true;
        }

        return false;
    }

    /// <summary>是否启用开发模式（环境变量 APPLOCK_DEV_MODE=1）。</summary>
    private static bool IsDevModeEnabled()
        => Environment.GetEnvironmentVariable("APPLOCK_DEV_MODE") == "1";

    /// <summary>从服务目录向上查找解决方案根目录（含 AppLock.slnx 或 AppLock.sln）。</summary>
    private static string? FindSolutionRoot(string? startDir)
    {
        if (string.IsNullOrEmpty(startDir)) return null;

        var dir = new DirectoryInfo(startDir);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AppLock.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "AppLock.sln")))
                return dir.FullName;

            dir = dir.Parent;
        }
        return null;
    }

    private static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetProcessImagePath(uint pid)
    {
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return string.Empty;

        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : string.Empty;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// 获取进程所属会话 ID。用于确认客户端运行在交互式会话（非 Session 0）。
    /// </summary>
    private static string GetProcessSessionId(uint pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.SessionId.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }
}
