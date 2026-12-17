using System.Runtime.InteropServices;
using System.Text;

namespace AppLock.Service.Native;

/// <summary>
/// 在交互式用户会话中启动进程。
///
/// 服务运行在 Session 0（SYSTEM），直接 Process.Start 会让目标进程
/// 也运行在 Session 0，用户看不到窗口。
/// 必须通过 WTSQueryUserToken 取用户令牌 + CreateProcessAsUser 启动。
/// </summary>
internal static class UserSessionLauncher
{
    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NEW_CONSOLE = 0x00000010;

    /// <summary>
    /// 在活动控制台会话中启动进程。
    /// 返回 (成功, 错误信息)。
    ///
    /// 优先用 WTSQueryUserToken + CreateProcessAsUser（需 SYSTEM 权限）。
    /// 若失败（如开发调试时服务以管理员而非 SYSTEM 运行），
    /// 降级为 Process.Start（此时进程运行在服务自身会话）。
    /// </summary>
    public static (bool Success, string Error) Launch(string targetPath, string? arguments = null)
    {
        int? activeSessionId = GetActiveConsoleSessionId();
        if (activeSessionId == null)
            return (false, "无法获取活动控制台会话");

        int sessionId = activeSessionId.Value;
        int currentSessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;

        if (sessionId == currentSessionId)
        {
            // 开发调试时服务本身就在交互会话，直接启动是可见的。
            return LaunchFallback(targetPath, arguments, "服务已在交互会话，使用直接启动");
        }

        if (!WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            // 绝不能降级到 Session 0：用户看不到窗口，服务还会误判 UI 已运行。
            return (false,
                $"WTSQueryUserToken 失败（错误码 {Marshal.GetLastWin32Error()}），拒绝在 Session 0 启动");
        }

        IntPtr envBlock = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out envBlock, userToken, false);

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default"   // 关键：指定交互式桌面
            };

            string commandLine = string.IsNullOrEmpty(arguments)
                ? $"\"{targetPath}\""
                : $"\"{targetPath}\" {arguments}";

            bool ok = CreateProcessAsUser(
                userToken,
                targetPath,
                commandLine,
                IntPtr.Zero, IntPtr.Zero,
                false,
                CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE,
                envBlock,
                Path.GetDirectoryName(targetPath),
                ref si,
                out PROCESS_INFORMATION pi);

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                return (false, $"CreateProcessAsUser 失败（错误码 {err}）");
            }

            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            return (true, string.Empty);
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            CloseHandle(userToken);
        }
    }

    /// <summary>返回活动控制台会话 ID；无活动会话时返回 null。</summary>
    public static int? GetActiveConsoleSessionId()
    {
        int sessionId = WTSGetActiveConsoleSessionId();
        return sessionId == unchecked((int)0xFFFFFFFF) ? null : sessionId;
    }

    /// <summary>降级启动：直接 Process.Start（进程运行在服务自身会话）。</summary>
    private static (bool Success, string Error) LaunchFallback(string targetPath, string? arguments, string reason)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty
            };

            if (!string.IsNullOrEmpty(arguments))
                psi.Arguments = arguments;

            System.Diagnostics.Process.Start(psi);
            return (true, reason);
        }
        catch (Exception ex)
        {
            return (false, $"{reason}；降级启动也失败：{ex.Message}");
        }
    }
}
