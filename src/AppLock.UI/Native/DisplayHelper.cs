using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace AppLock.UI.Native;

/// <summary>
/// 显示器定位辅助。
///
/// 双屏场景下，密码框等对话框必须完整地落在**一块**屏幕内（不能跨接缝）。
/// 因此这里先确定「用户刚才操作的那块屏」，再把窗口居中到该屏。
///
/// 判定顺序：鼠标所在显示器 → 前台窗口所在显示器 → 主显示器。
/// </summary>
internal static class DisplayHelper
{
    private const int MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MONITOR_DEFAULTTONEAREST = 2;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>显示器工作区（物理像素，已排除任务栏）。</summary>
    public readonly record struct WorkArea(int Left, int Top, int Right, int Bottom)
    {
        public int CenterX => Left + (Right - Left) / 2;
        public int CenterY => Top + (Bottom - Top) / 2;
    }

    /// <summary>
    /// 取密码框应居中的显示器工作区。
    /// </summary>
    public static WorkArea GetPromptTargetWorkArea() => GetPromptTargetWorkArea(out _);

    /// <summary>
    /// 取密码框应居中的显示器工作区。
    /// <paramref name="source"/> 返回命中的判定依据（用于调试定位）。
    /// </summary>
    public static WorkArea GetPromptTargetWorkArea(out string source)
    {
        // 1. 鼠标所在显示器：最能反映「用户刚才在哪块屏操作」
        //    （双击启动应用时鼠标就在那块屏；前台窗口可能是另一块屏的 explorer，会带偏）
        if (GetCursorPos(out POINT cursor))
        {
            IntPtr monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
            if (TryGetWorkArea(monitor, out WorkArea area))
            {
                source = $"cursor({cursor.X},{cursor.Y})";
                return area;
            }
        }

        // 2. 前台窗口所在显示器：键盘启动、鼠标不在目标屏时使用
        IntPtr foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && IsForeignWindow(foreground) &&
            GetWindowRect(foreground, out RECT foregroundRect))
        {
            IntPtr monitor = MonitorFromRect(ref foregroundRect, MONITOR_DEFAULTTONEAREST);
            if (TryGetWorkArea(monitor, out WorkArea area))
            {
                GetWindowThreadProcessId(foreground, out uint pid);
                source = $"foreground(pid={pid}, rect={foregroundRect.Left},{foregroundRect.Top},{foregroundRect.Right},{foregroundRect.Bottom})";
                return area;
            }
        }

        // 3. 主显示器
        IntPtr primary = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
        if (TryGetWorkArea(primary, out WorkArea primaryArea))
        {
            source = "primary";
            return primaryArea;
        }

        // 4. 兜底：整个虚拟屏幕（等同于旧行为）
        source = "virtual-screen";
        return new WorkArea(
            (int)SystemParameters.VirtualScreenLeft,
            (int)SystemParameters.VirtualScreenTop,
            (int)(SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth),
            (int)(SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight));
    }

    /// <summary>
    /// 取窗口矩形的物理像素坐标（Win32 GetWindowRect）。
    /// 比 WPF 的 PointToScreen 可靠：后者在窗口刚显示、HWND 尚未完成定位时会返回旧值。
    /// </summary>
    public static bool TryGetWindowScreenRect(IntPtr hwnd, out WorkArea rect)
    {
        rect = default;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out RECT r)) return false;
        rect = new WorkArea(r.Left, r.Top, r.Right, r.Bottom);
        return true;
    }

    /// <summary>取客户区左上角的屏幕物理坐标（Win32 ClientToScreen）。</summary>
    public static bool TryGetClientOrigin(IntPtr hwnd, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (hwnd == IntPtr.Zero) return false;

        var pt = new POINT();
        if (!ClientToScreen(hwnd, ref pt)) return false;
        x = pt.X;
        y = pt.Y;
        return true;
    }

    /// <summary>取全局鼠标位置（物理像素）。</summary>
    public static bool TryGetCursorPosition(out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!GetCursorPos(out POINT pt)) return false;
        x = pt.X;
        y = pt.Y;
        return true;
    }

    /// <summary>
    /// 把窗口强制铺满整个虚拟屏幕（物理像素）。
    ///
    /// 为什么需要：WPF 设置 Left/Top/Width/Height 后，在多屏 + 无边框窗口的组合下，
    /// 窗口实际位置可能与属性值不一致（实测卡片因此偏了 1300+ px）。
    /// 直接调 SetWindowPos 以物理像素重定位，可绕过 WPF 的 DIP 换算。
    /// </summary>
    public static void FitWindowToVirtualScreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0) return;

        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 粗略定位（DIP）：在窗口 Show 前调用，避免第一帧闪在屏幕角落。
    /// 固定尺寸的对话框直接用 Width/Height 计算即可。
    /// </summary>
    public static void PositionWindowRoughly(Window window)
    {
        var target = GetPromptTargetWorkArea();
        var dpi = VisualTreeHelper.GetDpi(window);

        window.Left = target.CenterX / dpi.DpiScaleX - window.Width / 2;
        window.Top = target.CenterY / dpi.DpiScaleY - window.Height / 2;
    }

    /// <summary>
    /// 精确定位（Win32 物理像素）：在 ContentRendered 后调用，
    /// 把窗口居中到鼠标所在的那块屏（单屏居中，不跨屏幕接缝）。
    /// </summary>
    public static void CenterWindowOnTargetMonitor(Window window)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var target = GetPromptTargetWorkArea(out _);
        var dpi = VisualTreeHelper.GetDpi(window);

        int w = (int)Math.Round(window.ActualWidth * dpi.DpiScaleX);
        int h = (int)Math.Round(window.ActualHeight * dpi.DpiScaleY);
        if (w <= 0 || h <= 0) return;

        int x = Math.Clamp(target.CenterX - w / 2, target.Left, Math.Max(target.Left, target.Right - w));
        int y = Math.Clamp(target.CenterY - h / 2, target.Top, Math.Max(target.Top, target.Bottom - h));

        MoveWindow(hwnd, x, y, w, h);
    }

    /// <summary>
    /// 把窗口摆到指定物理像素矩形（不改样式，不激活）。
    /// 直接走 Win32：多屏下 WPF 的 Left/Top（DIP）在非主屏可能被错误换算。
    /// </summary>
    public static void MoveWindow(IntPtr hwnd, int x, int y, int width, int height)
    {
        if (hwnd == IntPtr.Zero) return;

        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>是否为其它进程的窗口（避免把 AppLock 自己的窗口当成定位依据）。</summary>
    private static bool IsForeignWindow(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 && pid != (uint)Environment.ProcessId;
    }

    private static bool TryGetWorkArea(IntPtr monitor, out WorkArea area)
    {
        area = default;
        if (monitor == IntPtr.Zero) return false;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;

        area = new WorkArea(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr MonitorFromPoint(POINT pt, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
