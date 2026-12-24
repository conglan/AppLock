using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using AppLock.Core.Ipc;
using AppLock.Core.SystemIntegration;

// AppLock.Launcher —— IFEO 预启动入口（可选组件）
//
// 用途：注册为受保护 exe 的 IFEO Debugger 后，系统启动该 exe 时会先运行本程序。
// 本程序向服务请求认证，认证通过后再真正启动目标进程，实现「零闪烁」拦截。
//
// 注册示例（需管理员）：
//   reg add "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\WeChat.exe" /v Debugger /t REG_SZ /d "\"C:\Program Files\AppLock\AppLock.Launcher.exe\"" /f
//
// 注意：IFEO 按文件名匹配，改名即可绕过，因此必须配合服务的进程轮询兜底。
//
// 本程序为 WinExe（无控制台），避免 IFEO 启动时闪现黑窗；
// 错误信息通过 MessageBox 呈现。

const uint ASFW_ANY = 0xFFFFFFFF;

const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
const uint SEE_MASK_NOASYNC = 0x00000100;
const int SW_SHOWNORMAL = 1;

// ───────────────────────── 提权代理模式 ─────────────────────────
// 服务（SYSTEM）无法用 CreateProcessAsUser 启动清单要求提升权限的目标
// （requireAdministrator / highestAvailable / autoElevate，错误码 740）。
// 此时服务会在用户会话里启动本程序并传入 --shell-launch <目标路径>，
// 由本程序调用 ShellExecuteEx("runas") 让 Windows 弹出 UAC。
//
// 退出码：0 = 已启动；1223 = 用户取消 UAC；其他 = 失败。
// 本模式不弹自己的 MessageBox，错误由服务端统一提示。
if (args.Length >= 2 && args[0] == "--shell-launch")
{
    return ShellLaunch(args[1]);
}

if (args.Length == 0)
{
    ShowError("用法：AppLock.Launcher.exe <目标程序路径> [参数...]");
    return 2;
}

string targetPath = args[0];
string[] targetArgs = args.Skip(1).ToArray();

if (!File.Exists(targetPath))
{
    ShowError($"找不到目标程序：{targetPath}");
    return 3;
}

string appKey = Path.GetFileNameWithoutExtension(targetPath).ToLowerInvariant();

// 本进程由资源管理器（当时的前台进程）创建，因此拥有「设置前台窗口」的权限。
// 密码框是由另一个后台进程（AppLock.UI）弹出的，它自己抢不到前台，
// 键盘输入就会丢给前台窗口 —— 表现就是「有光标但打不进字」。
// 这里把前台权限敞给所有进程，UI 就能合法把弹窗拿到前台。
AllowSetForegroundWindow(ASFW_ANY);

// 请求服务认证。返回：
//   SUCCESS → 已解锁，直接启动目标
//   PENDING → 已触发弹窗，退出等待 UI 启动（避免 IFEO 递归）
//   其他    → 拒绝
var (approved, pending) = await RequestApprovalAsync(appKey, targetPath);

if (pending)
{
    // 服务已弹出密码框，UI 认证通过后会自行启动目标。
    // 也可能服务稍后才通知 UI，这里再敞一次前台权限再退出。
    AllowSetForegroundWindow(ASFW_ANY);
    return 0;
}

if (!approved)
{
    ShowError("认证未通过，已取消启动。");
    return 1;
}

// 已解锁：请求服务（SYSTEM）启动目标。
// Launcher 是普通权限，无法写 HKLM 摘除 IFEO Debugger，
// 自己启动会再次触发 IFEO 形成死循环。
string launchResponse = await RequestLaunchAsync(targetPath);

if (launchResponse == IpcResponses.Success)
    return 0;

ShowError("启动失败：服务未能启动目标程序。");
return 4;

static void ShowError(string message)
{
    try
    {
        // 用 Win32 MessageBox（本程序为 WinExe，无控制台，也不引用 WPF）
        NativeMessageBox(IntPtr.Zero, message, "AppLock", 0x00000030 /* MB_ICONWARNING */);
    }
    catch
    {
        // 无交互桌面时忽略
    }
}

/// <summary>
/// 提权代理：用 ShellExecuteEx("runas") 启动目标，让 Windows 弹出 UAC。
/// 只负责「把目标交给系统启动」，不等待目标进程退出。
/// </summary>
static int ShellLaunch(string targetPath)
{
    if (!File.Exists(targetPath))
        return 2;

    var sei = new SHELLEXECUTEINFO
    {
        cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
        // NOCLOSEPROCESS：拿到进程句柄以确认启动成功
        // NOASYNC：调用返回时启动动作已完成（否则 UAC 结果拿不到）
        fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
        lpVerb = "runas",
        lpFile = targetPath,
        lpDirectory = Path.GetDirectoryName(targetPath),
        nShow = SW_SHOWNORMAL
    };

    if (!ShellExecuteEx(ref sei))
    {
        int err = Marshal.GetLastWin32Error();
        // 1223 = ERROR_CANCELLED，用户点了「否」
        return err == 1223 ? 1223 : 3;
    }

    if (sei.hProcess != IntPtr.Zero)
        CloseHandle(sei.hProcess);

    return 0;
}

static async Task<string> RequestLaunchAsync(string targetPath)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);

        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.LaunchTarget, targetPath));
        return await reader.ReadLineAsync() ?? IpcResponses.Error;
    }
    catch
    {
        return IpcResponses.Error;
    }
}

static async Task<(bool Approved, bool Pending)> RequestApprovalAsync(string appKey, string targetPath)
{
    try
    {
        using var client = new NamedPipeClientStream(".", IpcNames.CommandPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);

        using var reader = new StreamReader(client, Encoding.UTF8);
        using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };

        await writer.WriteLineAsync(IpcMessage.Encode(IpcCommands.RequestPrompt, appKey, targetPath));
        string? response = await reader.ReadLineAsync();

        return response switch
        {
            IpcResponses.Success => (true, false),   // 已解锁，直接启动
            IpcResponses.Pending => (false, true),   // 已弹窗，退出等待
            _ => (false, false)
        };
    }
    catch
    {
        return (false, false);
    }
}

[DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool CloseHandle(IntPtr hObject);

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int NativeMessageBox(IntPtr hWnd, string text, string caption, uint type);

[DllImport("user32.dll")]
static extern bool AllowSetForegroundWindow(uint dwProcessId);

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct SHELLEXECUTEINFO
{
    public int cbSize;
    public uint fMask;
    public IntPtr hwnd;
    public string? lpVerb;
    public string? lpFile;
    public string? lpParameters;
    public string? lpDirectory;
    public int nShow;
    public IntPtr hInstApp;
    public IntPtr lpIDList;
    public string? lpClass;
    public IntPtr hkeyClass;
    public uint dwHotKey;
    public IntPtr hIcon;
    public IntPtr hProcess;
}
