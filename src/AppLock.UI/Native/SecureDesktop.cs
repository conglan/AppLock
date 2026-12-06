using System.Runtime.InteropServices;

namespace AppLock.UI.Native;

/// <summary>
/// 安全桌面相关 Win32 API。
/// 安全桌面是独立于用户桌面的桌面对象，其上没有 shell，
/// 因此 Alt+Tab、Win 键、截图工具、输入模拟都无法触及。
/// </summary>
internal static class SecureDesktop
{
    private const uint DESKTOP_CREATEWINDOW = 0x0002;
    private const uint DESKTOP_ENUMERATE = 0x0040;
    private const uint DESKTOP_WRITEOBJECTS = 0x0080;
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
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
    internal static extern IntPtr OpenInputDesktop(int dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(
        IntPtr hObj, int nIndex, System.Text.StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    /// <summary>创建安全桌面。失败返回 IntPtr.Zero。</summary>
    public static IntPtr Create(string name)
    {
        return CreateDesktop(name, null, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);
    }

    /// <summary>切换到指定桌面。</summary>
    public static bool Switch(IntPtr desktop) => SwitchDesktop(desktop);

    /// <summary>关闭桌面句柄。</summary>
    public static void Close(IntPtr desktop)
    {
        if (desktop != IntPtr.Zero) CloseDesktop(desktop);
    }

    /// <summary>将当前线程绑定到指定桌面（必须在创建窗口前调用）。</summary>
    public static bool BindThread(IntPtr desktop) => SetThreadDesktop(desktop);

    /// <summary>获取当前输入桌面的名称（用于判断是否被切走）。</summary>
    public static string? GetInputDesktopName()
    {
        IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_SWITCHDESKTOP | DESKTOP_READOBJECTS);
        if (hDesk == IntPtr.Zero) return null;

        try
        {
            var sb = new System.Text.StringBuilder(256);
            if (GetUserObjectInformation(hDesk, UOI_NAME, sb, sb.Capacity * 2, out _))
                return sb.ToString();
            return null;
        }
        finally
        {
            CloseDesktop(hDesk);
        }
    }

    /// <summary>获取当前线程所在桌面名称。</summary>
    public static string? GetCurrentThreadDesktopName()
    {
        IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
        if (hDesk == IntPtr.Zero) return null;

        var sb = new System.Text.StringBuilder(256);
        return GetUserObjectInformation(hDesk, UOI_NAME, sb, sb.Capacity * 2, out _)
            ? sb.ToString()
            : null;
    }
}
