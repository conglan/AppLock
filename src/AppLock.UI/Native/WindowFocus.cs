using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AppLock.UI.Native;

/// <summary>
/// 让密码弹窗一出现就能直接打字，不需要先用鼠标点一下输入框。
///
/// 症状：输入框里有闪烁光标，但敲键盘没反应；点一下输入框就好了。
/// 原因：WPF 的 <see cref="Keyboard.FocusedElement"/> 和 <see cref="Window.IsActive"/>
///   都会在「窗口并未真正成为系统前台窗口」时为真（光标照闪、光标照动），
///   而键盘输入由操作系统按**系统前台窗口**投递 —— 窗口没拿到前台，按键就全丢了。
///   弹窗由后台进程（AppLock.UI）拉起，它不是「最后输入者」，
///   Windows 的前台锁（SPI_GETFOREGROUNDLOCKTIMEOUT）默认会拒绝它抢前台。
///   点一下输入框 = 产生一次用户输入 = 窗口合法取得前台，于是又能打字了。
///
/// 因此判据必须是 <c>GetForegroundWindow() == 本窗口句柄</c>，
/// 而不是 IsActive / Keyboard.FocusedElement。
/// </summary>
public static class WindowFocus
{
    private const int RetryIntervalMs = 120;

    /// <summary>重试次数：约 6 秒，覆盖前台锁过期、桌面切换等场景。</summary>
    private const int MaxAttempts = 50;

    private const uint SPI_GETFOREGROUNDLOCKTIMEOUT = 0x2000;
    private const uint SPI_SETFOREGROUNDLOCKTIMEOUT = 0x2001;
    private const uint SPIF_SENDCHANGE = 0x2;

    /// <summary>
    /// 把键盘焦点稳稳放到 <paramref name="target"/> 上，并确保窗口真的成为系统前台窗口。
    /// 重复调用是安全的：已满足条件时立即返回。
    /// </summary>
    public static void FocusInput(Window window, IInputElement target)
    {
        int attempts = 0;
        bool logged = false;
        DispatcherTimer? timer = null;

        void TryFocus()
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;

            // 唯一的成功判据：系统前台窗口就是我们 + 输入框有键盘焦点
            if (hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd &&
                ReferenceEquals(Keyboard.FocusedElement, target))
            {
                timer?.Stop();
                if (!logged && attempts > 0) LogResult("OK", attempts);
                logged = true;
                return;
            }

            if (attempts++ >= MaxAttempts)
            {
                timer?.Stop();
                if (!logged) LogResult("FAILED", attempts);
                logged = true;
                return;
            }

            try
            {
                // 先把窗口推到前台，再设焦点：顺序反了焦点会被系统重置
                if (hwnd != IntPtr.Zero && GetForegroundWindow() != hwnd)
                {
                    window.Activate();
                    if (GetForegroundWindow() != hwnd) ForceForeground(window, hwnd);
                }

                if (target is UIElement element)
                {
                    element.Focus();
                    Keyboard.Focus(element);
                }
                else
                {
                    Keyboard.Focus(target);
                }
            }
            catch
            {
                // 抢前台失败不算错误：窗口还有 PreviewTextInput 兜底
            }
        }

        timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(RetryIntervalMs), DispatcherPriority.Input,
            (_, _) => TryFocus(), window.Dispatcher);

        // 第一次立刻试，之后由计时器补
        window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(TryFocus));
        timer.Start();

        // 窗口关闭后别让计时器继续跑
        window.Closed += (_, _) => timer?.Stop();
    }

    /// <summary>
    /// 强行把窗口推到前台，逐级加重：
    ///   1. SetForegroundWindow
    ///   2. 临时把前台锁超时设为 0 再 SetForegroundWindow（后台进程抢前台被拒的常见解法）
    ///   3. SwitchToThisWindow（不受前台锁限制）
    ///   4. AttachThreadInput 附着到当前前台线程后再抢（经典做法）
    /// </summary>
    private static void ForceForeground(Window window, IntPtr hwnd)
    {
        if (SetForegroundWindow(hwnd)) return;
        if (GetForegroundWindow() == hwnd) return;

        // 前台锁默认 200000ms：本进程不是「最后输入者」时后台抢前台会被拒绝。
        // 临时置 0 让系统放行，用完立刻还原，避免影响其它程序的正常前台行为。
        bool changed = SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, out uint saved, 0);
        if (changed) SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, IntPtr.Zero, SPIF_SENDCHANGE);

        try
        {
            if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd) return;

            // 不受前台锁限制：直接把窗口切成前台
            SwitchToThisWindow(hwnd, true);
            if (GetForegroundWindow() == hwnd) return;

            IntPtr foreground = GetForegroundWindow();
            uint foregroundThread = foreground != IntPtr.Zero
                ? GetWindowThreadProcessId(foreground, out _)
                : 0;
            uint currentThread = GetCurrentThreadId();

            bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                            AttachThreadInput(currentThread, foregroundThread, true);
            try
            {
                SetForegroundWindow(hwnd);
                SetActiveWindow(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
        finally
        {
            if (changed) SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, (IntPtr)saved, SPIF_SENDCHANGE);
        }
    }

    /// <summary>
    /// 窗口当前是否为**系统前台窗口**。
    /// 注意：<see cref="Window.IsActive"/> 为真不代表键盘输入会送进来
    /// （它只说明收到过 WM_ACTIVATE），只有这里为真时按键才会到达窗口。
    /// </summary>
    public static bool IsForeground(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// 每次弹窗写一行诊断到 %LOCALAPPDATA%\AppLock\prompt-debug.log：
    /// 前台窗口到底是谁，直接决定「输入进不去」该往哪个方向修。
    /// </summary>
    private static void LogResult(string state, int attempts)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppLock");
            Directory.CreateDirectory(dir);

            IntPtr foreground = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(foreground, out pid);
            string foregroundName;
            try { foregroundName = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; }
            catch { foregroundName = "?"; }

            File.AppendAllText(Path.Combine(dir, "prompt-debug.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} focus={state} attempts={attempts} " +
                $"fgPid={pid}({foregroundName}) ownPid={Environment.ProcessId} " +
                $"lockTimeout={ReadLockTimeout()}{Environment.NewLine}");
        }
        catch
        {
            // 诊断写入失败不影响功能
        }
    }

    private static uint ReadLockTimeout()
    {
        try
        {
            return SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, out uint value, 0) ? value : 0;
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out uint pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
