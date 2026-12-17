// 安全桌面能力探测（独立验证程序）
// 用法：dotnet run --project tests/AppLock.DesktopProbe
// 默认只创建、绑定和关闭桌面，**绝不切换当前用户桌面**。
// 真实切换必须显式加：-- --switch
//
// 验证：
//   1. CreateDesktop 是否成功
//   2. SetThreadDesktop 是否成功
//   3. SwitchDesktop 是否成功（仅在显式 --switch 时执行）
//   4. OpenInputDesktop 是否可获取
//   5. 桌面名称是否正确

using System.Runtime.InteropServices;
using System.Text;

int passed = 0, failed = 0;
bool allowSwitch = args.Contains("--switch", StringComparer.OrdinalIgnoreCase);

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { Console.WriteLine($"  [PASS] {name}"); passed++; }
    else { Console.WriteLine($"  [FAIL] {name}{(detail != null ? $" — {detail}" : "")}"); failed++; }
}

Console.WriteLine("=== 安全桌面能力探测 ===");
Console.WriteLine($"  进程会话 ID: {System.Diagnostics.Process.GetCurrentProcess().SessionId}");
Console.WriteLine($"  是否交互式: {Environment.UserInteractive}");
Console.WriteLine();

// 1. 当前桌面名称
string? currentDesktop = Native.GetCurrentThreadDesktopName();
Check("获取当前线程桌面名称", !string.IsNullOrEmpty(currentDesktop), currentDesktop);
Console.WriteLine($"    当前桌面: {currentDesktop}");

// 2. 输入桌面名称
string? inputDesktop = Native.GetInputDesktopName();
Check("获取输入桌面名称", !string.IsNullOrEmpty(inputDesktop), inputDesktop);
Console.WriteLine($"    输入桌面: {inputDesktop}");

// 3. 创建安全桌面
IntPtr desk = Native.CreateDesktop("AppLockProbeDesktop");
Check("CreateDesktop 成功", desk != IntPtr.Zero,
    desk == IntPtr.Zero ? $"Win32 错误码 {Marshal.GetLastWin32Error()}" : null);

if (desk != IntPtr.Zero)
{
    // 4. 绑定线程到新桌面
    // 问题：.NET Thread 在 Start() 后会隐式创建桌面句柄，导致 SetThreadDesktop 返回 ERROR_BUSY(170)。
    // 方案 A：.NET Thread 内首行调用（测试是否可行）
    // 方案 B：原生 CreateThread（线程过程首行调用）
    bool boundA = false, boundB = false;
    int errA = 0, errB = 0;

    // 方案 A
    var tA = new Thread(() =>
    {
        boundA = Native.BindThread(desk);
        errA = Marshal.GetLastWin32Error();
    });
    tA.SetApartmentState(ApartmentState.STA);
    tA.Start();
    tA.Join(3000);

    // 方案 B：原生 CreateThread
    IntPtr hThread = Native.CreateThread(IntPtr.Zero, 0,
        _ =>
        {
            boundB = Native.BindThread(desk);
            errB = Marshal.GetLastWin32Error();
            return IntPtr.Zero;
        }, IntPtr.Zero, 0, out _);

    if (hThread != IntPtr.Zero)
    {
        Native.WaitForSingleObject(hThread, 3000);
        Native.CloseHandle(hThread);
    }

    Console.WriteLine($"    方案 A（.NET Thread）: {(boundA ? "成功" : $"失败，错误码 {errA}")}");
    Console.WriteLine($"    方案 B（CreateThread）: {(boundB ? "成功" : $"失败，错误码 {errB}")}");

    Check("SetThreadDesktop 至少一种方案成功", boundA || boundB);

    // 5. 切换桌面：默认跳过，避免把用户会话切到无 shell 的桌面。
    if (!allowSwitch)
    {
        Console.WriteLine("    [SKIP] 未指定 --switch，未执行 SwitchDesktop。");
    }
    else
    {
        bool switched = Native.Switch(desk);
        Check("SwitchDesktop 成功", switched,
            switched ? null : $"Win32 错误码 {Marshal.GetLastWin32Error()}");

        if (switched)
        {
            // 立即切回输入桌面
            IntPtr back = Native.OpenInput(0, false, 0x0100);
            if (back != IntPtr.Zero)
            {
                Native.Switch(back);
                Native.Close(back);
                Console.WriteLine("    已切回原桌面");
            }
        }
    }

    // 6. 关闭桌面
    bool closed = Native.Close(desk);
    Check("CloseDesktop 成功", closed);
}

Console.WriteLine();
Console.WriteLine($"=== 结果：{passed} 通过，{failed} 失败 ===");

if (failed > 0)
{
    Console.WriteLine();
    Console.WriteLine("提示：");
    Console.WriteLine("  - 若 SwitchDesktop 失败，可能是远程桌面会话或非交互式环境");
    Console.WriteLine("  - 若 CreateDesktop 失败，检查是否有桌面权限");
    Console.WriteLine("  - 安全桌面不可用时，AppLock 会自动降级为普通窗口");
}

return failed == 0 ? 0 : 1;

internal static class Native
{
    private const uint GENERIC_ALL = 0x10000000;
    private const int UOI_NAME = 2;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktop(
        string lpszDesktop, string? lpszDevice, IntPtr pDevmode,
        int dwFlags, uint dwDesiredAccess, IntPtr lpsa);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(int dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(
        IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateThread(
        IntPtr lpThreadAttributes, uint dwStackSize,
        ThreadProc lpStartAddress, IntPtr lpParameter,
        uint dwCreationFlags, out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    public delegate IntPtr ThreadProc(IntPtr lpParameter);

    public static IntPtr CreateDesktop(string name)
        => CreateDesktop(name, null, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);

    public static bool Switch(IntPtr desk) => SwitchDesktop(desk);
    public static bool Close(IntPtr desk) => CloseDesktop(desk);
    public static bool BindThread(IntPtr desk) => SetThreadDesktop(desk);
    public static IntPtr OpenInput(int f, bool i, uint a) => OpenInputDesktop(f, i, a);

    public static string? GetInputDesktopName()
    {
        IntPtr h = OpenInputDesktop(0, false, 0x0100 | 0x0001);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(256);
            return GetUserObjectInformation(h, UOI_NAME, sb, sb.Capacity * 2, out _) ? sb.ToString() : null;
        }
        finally { CloseDesktop(h); }
    }

    public static string? GetCurrentThreadDesktopName()
    {
        IntPtr h = GetThreadDesktop(GetCurrentThreadId());
        if (h == IntPtr.Zero) return null;
        var sb = new StringBuilder(256);
        return GetUserObjectInformation(h, UOI_NAME, sb, sb.Capacity * 2, out _) ? sb.ToString() : null;
    }
}
