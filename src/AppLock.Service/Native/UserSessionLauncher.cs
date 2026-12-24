using System.Diagnostics;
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
    /// <summary>
    /// ERROR_ELEVATION_REQUIRED。目标程序清单声明了 requireAdministrator /
    /// highestAvailable / autoElevate 时，用普通用户令牌 CreateProcessAsUser
    /// 必然返回此错误，必须改走 UAC 提权。
    /// </summary>
    public const int ErrorElevationRequired = 740;

    /// <summary>启动结果。Win32Error 为 0 表示成功或非 Win32 失败。</summary>
    public readonly record struct LaunchResult(bool Success, int Win32Error, string Error)
    {
        public bool ElevationRequired => Win32Error == ErrorElevationRequired;
    }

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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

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
    private const uint WaitTimeout = 0x00000102;

    /// <summary>
    /// 在活动控制台会话中启动进程。
    /// 返回 (成功, 错误信息)。
    ///
    /// 优先用 WTSQueryUserToken + CreateProcessAsUser（需 SYSTEM 权限）。
    /// 若失败（如开发调试时服务以管理员而非 SYSTEM 运行），
    /// 降级为 Process.Start（此时进程运行在服务自身会话）。
    /// </summary>
    public static LaunchResult Launch(string targetPath, string? arguments = null)
    {
        int? activeSessionId = GetActiveConsoleSessionId();
        if (activeSessionId == null)
            return new LaunchResult(false, 0, "无法获取活动控制台会话");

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
            int err = Marshal.GetLastWin32Error();
            return new LaunchResult(false, err,
                $"WTSQueryUserToken 失败（错误码 {err}），拒绝在 Session 0 启动");
        }

        IntPtr envBlock = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out envBlock, userToken, false);

            var (ok, err, pi) = CreateProcessInSession(userToken, targetPath, arguments, envBlock);
            if (!ok)
                return new LaunchResult(false, err, $"CreateProcessAsUser 失败（错误码 {err}）");

            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            return new LaunchResult(true, 0, string.Empty);
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            CloseHandle(userToken);
        }
    }

    /// <summary>
    /// 目标程序要求提升权限时的启动路径。
    ///
    /// CreateProcessAsUser 无法满足清单里的 requireAdministrator / highestAvailable，
    /// 只能让 Windows 自己走 UAC：在用户会话里启动提权代理（AppLock.Launcher.exe），
    /// 由代理调用 ShellExecuteEx("runas")。
    ///
    /// 本方法会等待代理退出（即用户对 UAC 作出选择、目标进程已创建）后才返回，
    /// 调用方必须在此期间保持 IFEO 摘除状态，否则目标会再次命中 IFEO 形成递归。
    /// </summary>
    public static LaunchResult LaunchElevatedViaShell(
        string targetPath, string helperPath, TimeSpan timeout)
    {
        if (!File.Exists(helperPath))
            return new LaunchResult(false, 0, $"找不到提权代理：{helperPath}");

        int? activeSessionId = GetActiveConsoleSessionId();
        if (activeSessionId == null)
            return new LaunchResult(false, 0, "无法获取活动控制台会话");

        int sessionId = activeSessionId.Value;
        if (sessionId == System.Diagnostics.Process.GetCurrentProcess().SessionId)
            return new LaunchResult(false, 0, "服务已在交互会话，无需提权代理");

        if (!WTSQueryUserToken(sessionId, out IntPtr userToken))
        {
            int err = Marshal.GetLastWin32Error();
            return new LaunchResult(false, err, $"WTSQueryUserToken 失败（错误码 {err}）");
        }

        IntPtr envBlock = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out envBlock, userToken, false);

            string arguments = $"--shell-launch \"{targetPath}\"";
            var (ok, err, pi) = CreateProcessInSession(userToken, helperPath, arguments, envBlock);
            if (!ok)
                return new LaunchResult(false, err, $"启动提权代理失败（错误码 {err}）");

            try
            {
                uint waitMs = (uint)Math.Clamp(timeout.TotalMilliseconds, 1000, 300000);
                if (WaitForSingleObject(pi.hProcess, waitMs) == WaitTimeout)
                    return new LaunchResult(false, 0, "等待管理员确认超时");

                GetExitCodeProcess(pi.hProcess, out uint exitCode);
                return exitCode switch
                {
                    0 => new LaunchResult(true, 0, string.Empty),
                    // 代理用 1223 表示用户取消了 UAC
                    1223 => new LaunchResult(false, 0, "已取消启动（目标程序需要管理员权限）"),
                    _ => new LaunchResult(false, 0, $"提权代理启动失败（退出码 {exitCode}）")
                };
            }
            finally
            {
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
            }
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

    private static (bool Ok, int Error, PROCESS_INFORMATION Info) CreateProcessInSession(
        IntPtr token, string exePath, string? arguments, IntPtr envBlock)
    {
        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = @"winsta0\default"   // 关键：指定交互式桌面
        };

        string commandLine = string.IsNullOrEmpty(arguments)
            ? $"\"{exePath}\""
            : $"\"{exePath}\" {arguments}";

        bool ok = CreateProcessAsUser(
            token,
            exePath,
            commandLine,
            IntPtr.Zero, IntPtr.Zero,
            false,
            CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE,
            envBlock,
            Path.GetDirectoryName(exePath),
            ref si,
            out PROCESS_INFORMATION pi);

        return ok
            ? (true, 0, pi)
            : (false, Marshal.GetLastWin32Error(), default);
    }

    /// <summary>降级启动：直接 Process.Start（进程运行在服务自身会话）。</summary>
    private static LaunchResult LaunchFallback(string targetPath, string? arguments, string reason)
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
            return new LaunchResult(true, 0, reason);
        }
        catch (Exception ex)
        {
            return new LaunchResult(false, 0, $"{reason}；降级启动也失败：{ex.Message}");
        }
    }
}
