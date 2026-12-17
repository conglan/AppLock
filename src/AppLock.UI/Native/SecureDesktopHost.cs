using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace AppLock.UI.Native;

/// <summary>
/// 安全桌面宿主。在独立桌面 + 原生线程上创建 WPF 窗口，
/// 使密码框与普通桌面完全隔离（截图、输入模拟、Alt+Tab 均无法触及）。
///
/// 关键技术点：
///   .NET 的 Thread 在 Start() 后会隐式创建桌面句柄，
///   此时调用 SetThreadDesktop 会返回 ERROR_BUSY(170)。
///   因此必须使用原生 CreateThread，在线程过程首行绑定桌面。
/// </summary>
public sealed class SecureDesktopHost : IDisposable
{
    private const string DesktopName = "AppLockSecureDesktop";

    /// <summary>安全桌面最长存活时间。超时强制切回，防止永久黑屏。</summary>
    private static readonly TimeSpan MaxSecureDesktopDuration = TimeSpan.FromMinutes(5);

    private IntPtr _desktop;
    private IntPtr _threadHandle;
    private Dispatcher? _dispatcher;
    private Window? _window;
    private bool? _dialogResult;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _closed = new(false);

    // 看门狗：超时后强制切回桌面
    private Timer? _watchdog;
    private IntPtr _originalDesktopForWatchdog;
    private int _desktopRestoreStarted;

    // 保持委托引用，防止 GC 回收导致原生回调崩溃
    private NativeMethods.ThreadProc? _threadProc;

    /// <summary>安全桌面是否可用（部分环境如远程桌面可能失败）。</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>失败原因（诊断用）。</summary>
    public string? FailureReason { get; private set; }

    /// <summary>
    /// 在安全桌面上显示模态窗口。
    /// 若安全桌面创建或绑定失败，自动降级为普通桌面显示。
    ///
    /// 注意：本方法会阻塞调用线程直到窗口关闭，必须在 UI 线程调用。
    /// </summary>
    public bool? ShowDialog(Func<Window> windowFactory)
    {
        _desktop = NativeMethods.CreateDesktop(DesktopName);
        if (_desktop == IntPtr.Zero)
        {
            FailureReason = $"CreateDesktop 失败，错误码 {Marshal.GetLastWin32Error()}";
            return Fallback(windowFactory);
        }

        // 用原生线程创建，确保 SetThreadDesktop 能成功
        _threadProc = _ => RunOnSecureDesktop(windowFactory);

        _threadHandle = NativeMethods.CreateNativeThread(_threadProc);

        if (_threadHandle == IntPtr.Zero)
        {
            FailureReason = $"CreateThread 失败，错误码 {Marshal.GetLastWin32Error()}";
            NativeMethods.Close(_desktop);
            _desktop = IntPtr.Zero;
            return Fallback(windowFactory);
        }

        // 等待窗口创建完成（用消息泵等待，避免阻塞 UI 线程导致死锁）
        if (!WaitWithPumping(_ready, TimeSpan.FromSeconds(10)))
        {
            FailureReason ??= "等待窗口创建超时";
            Dispose();
            return Fallback(windowFactory);
        }

        // 若线程内绑定失败，会设置 IsAvailable = false 并直接降级
        if (!IsAvailable)
        {
            FailureReason ??= "SetThreadDesktop 失败";
            Dispose();
            return Fallback(windowFactory);
        }

        // 关键：必须在切换前保存原桌面句柄。
        // 切换后再调用 OpenInputDesktop 返回的是安全桌面本身，切回将无效（导致黑屏）。
        IntPtr originalDesktop = NativeMethods.OpenInput(0, false, 0x0100);

        // 切换到安全桌面
        if (!NativeMethods.Switch(_desktop))
        {
            // 切换失败（远程桌面等），降级
            FailureReason = $"SwitchDesktop 失败，错误码 {Marshal.GetLastWin32Error()}";
            if (originalDesktop != IntPtr.Zero) NativeMethods.Close(originalDesktop);
            _dispatcher?.InvokeShutdown();
            Dispose();
            return Fallback(windowFactory);
        }

        try
        {
            // 窗口是在 SwitchDesktop 之前创建的，切换后它才可能真正拿到前台。
            // 这里让窗口线程重新激活一次，密码框才能真正接收键盘输入。
            _dispatcher?.BeginInvoke(new Action(() => _window?.Activate()));

            // 启动看门狗：即使主流程卡死，也会在超时后强制切回桌面
            _originalDesktopForWatchdog = originalDesktop;
            _watchdog = new Timer(_ => WatchdogExpired(), null, MaxSecureDesktopDuration, Timeout.InfiniteTimeSpan);

            // 等待窗口关闭。设置最大超时，防止窗口异常导致永久黑屏。
            bool closed = WaitWithPumping(_closed, MaxSecureDesktopDuration);

            if (!closed)
            {
                FailureReason = "密码框超时未关闭，强制切回桌面";
                RequestWindowClose();
                Thread.Sleep(500);
                _dispatcher?.InvokeShutdown();
            }
        }
        finally
        {
            _watchdog?.Dispose();
            _watchdog = null;

            // 无论成功失败，都必须切回原桌面
            SwitchBackTo(originalDesktop);
        }

        // 切回桌面后再启动目标应用，避免应用继承安全桌面（用户看不到）
        if (_dialogResult == true && _window is Views.PasswordPromptWindow prompt && prompt.PendingLaunch)
        {
            LaunchAfterSwitchBack(prompt.TargetPath);
        }

        Dispose();
        return _dialogResult;
    }

    /// <summary>
    /// 在默认桌面上启动目标应用。
    ///
    /// 必须通过 IPC 请求服务（SYSTEM）启动，不能直接 Process.Start：
    ///   1. 若启用 IFEO，直接启动会再次触发 Launcher → 递归弹窗
    ///   2. 摘除 IFEO Debugger 需要写 HKLM，UI 是普通权限，必然失败
    /// </summary>
    private static void LaunchAfterSwitchBack(string targetPath)
    {
        try
        {
            if (!System.IO.File.Exists(targetPath)) return;

            // 不阻塞 UI 线程：服务端会摘除 IFEO → 启动 → 恢复 IFEO
            _ = Services.ServiceClient.LaunchTargetAsync(targetPath);
        }
        catch
        {
            // 启动失败不影响主流程
        }
    }

    /// <summary>
    /// 看门狗超时：**先关窗口再切桌面**。
    ///
    /// 只切桌面不关窗口，会让 UI 卡在 ShowDialog 的模态循环里，
    /// 之后启动受保护应用就不会再弹密码框（已实际复现过）。
    /// 窗口关掉后 _closed 置位，主流程会自己切回桌面；
    /// 3 秒还没关掉才强制切回并结束调度器。
    /// </summary>
    private void WatchdogExpired()
    {
        try
        {
            FailureReason = "密码框超时未关闭，已强制取消";
            RequestWindowClose();

            if (!_closed.Wait(3000))
            {
                SwitchBackTo(_originalDesktopForWatchdog);
                _dispatcher?.InvokeShutdown();
            }
        }
        catch
        {
            // 超时收尾路径，忽略异常
        }
    }

    /// <summary>在窗口自己的线程上请求关闭（Closing 里的限制需走 ForceClose）。</summary>
    private void RequestWindowClose()
    {
        try
        {
            if (_window is Views.PasswordPromptWindow prompt)
                prompt.Dispatcher.BeginInvoke(new Action(prompt.ForceClose));
            else
                _window?.Dispatcher.BeginInvoke(new Action(() => _window?.Close()));
        }
        catch
        {
            // 窗口已释放等情况，忽略
        }
    }

    /// <summary>
    /// 切回原桌面。主流程和看门狗可能同时收尾，但句柄只能关闭一次；
    /// 原桌面切换失败时必须继续尝试 Default，不能直接返回。
    /// </summary>
    private void SwitchBackTo(IntPtr originalDesktop)
    {
        if (Interlocked.Exchange(ref _desktopRestoreStarted, 1) != 0)
            return;

        bool switched = false;
        if (originalDesktop != IntPtr.Zero)
        {
            switched = NativeMethods.Switch(originalDesktop);
            NativeMethods.Close(originalDesktop);
        }

        if (switched) return;

        // 兜底：直接打开 Default 桌面切回
        IntPtr defaultDesk = NativeMethods.OpenDesktopByName("Default");
        if (defaultDesk != IntPtr.Zero)
        {
            NativeMethods.Switch(defaultDesk);
            NativeMethods.Close(defaultDesk);
        }
    }

    /// <summary>
    /// 紧急切回 Default 桌面。用于进程退出/未处理异常时的兜底，
    /// 防止用户被永久困在空白安全桌面（黑屏）。
    /// </summary>
    public static void EmergencySwitchBack()
    {
        try
        {
            IntPtr defaultDesk = NativeMethods.OpenDesktopByName("Default");
            if (defaultDesk != IntPtr.Zero)
            {
                NativeMethods.Switch(defaultDesk);
                NativeMethods.Close(defaultDesk);
            }
        }
        catch
        {
            // 退出路径，忽略异常
        }
    }

    /// <summary>探测：创建桌面（不切换）。返回句柄，失败返回 IntPtr.Zero。</summary>
    public static IntPtr ProbeCreateDesktop() => NativeMethods.CreateDesktop(DesktopName + "Probe");

    /// <summary>探测：关闭桌面句柄。</summary>
    public static void ProbeCloseDesktop(IntPtr handle)
    {
        if (handle != IntPtr.Zero) NativeMethods.Close(handle);
    }

    private bool? Fallback(Func<Window> windowFactory)
    {
        IsAvailable = false;
        var fallback = windowFactory();
        return fallback.ShowDialog();
    }

    /// <summary>
    /// 在 UI 线程上等待事件，同时保持消息泵运转。
    /// </summary>
    private static bool WaitWithPumping(ManualResetEventSlim handle, TimeSpan timeout)
    {
        // 必须在当前（UI）线程捕获 Dispatcher。
        // RegisterWaitForSingleObject 的回调运行在线程池线程上，
        // 在那里调用 Dispatcher.CurrentDispatcher 会创建新的 Dispatcher，导致永远无法结束等待。
        var uiDispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();

        DispatcherTimer? timer = null;
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            timer = new DispatcherTimer(timeout, DispatcherPriority.Background,
                (_, _) => frame.Continue = false, uiDispatcher);
        }

        var registration = ThreadPool.RegisterWaitForSingleObject(
            handle.WaitHandle,
            (_, _) => uiDispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
            null,
            timeout,
            executeOnlyOnce: true);

        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer?.Stop();
            registration.Unregister(null);
        }

        return handle.IsSet;
    }

    /// <summary>原生线程过程：绑定安全桌面 → 创建 WPF 窗口 → 模态循环。</summary>
    private IntPtr RunOnSecureDesktop(Func<Window> windowFactory)
    {
        try
        {
            // 关键 1：原生 CreateThread 创建的线程默认是 MTA，
            // WPF 要求 STA，必须显式初始化 COM 为 STA。
            int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_APARTMENTTHREADED);
            bool comInitialized = hr >= 0;

            try
            {
                // 关键 2：线程过程首行绑定桌面（此时线程尚未创建任何窗口/桌面句柄）
                if (!NativeMethods.BindThread(_desktop))
                {
                    FailureReason = $"SetThreadDesktop 失败，错误码 {Marshal.GetLastWin32Error()}";
                    IsAvailable = false;
                    _ready.Set();
                    _closed.Set();
                    return IntPtr.Zero;
                }

                IsAvailable = true;
                _dispatcher = Dispatcher.CurrentDispatcher;

                _window = windowFactory();
                _window.WindowStartupLocation = WindowStartupLocation.Manual;
                _window.Topmost = true;
                _window.ShowInTaskbar = false;

                _window.Closed += (_, _) =>
                {
                    _dialogResult = _window.DialogResult;
                    _closed.Set();
                };

                // ShowDialog 内部会泵消息，因此 _ready 必须在它之前设置
                _ready.Set();
                _window.ShowDialog();

                // 兜底：若 Closed 事件未触发（异常路径），确保释放等待
                if (!_closed.IsSet)
                {
                    _dialogResult = _window.DialogResult;
                    _closed.Set();
                }
            }
            finally
            {
                if (comInitialized) NativeMethods.CoUninitialize();
            }
        }
        catch (Exception ex)
        {
            FailureReason = $"安全桌面线程异常：{ex.GetType().Name}: {ex.Message}";
            IsAvailable = false;
            _ready.Set();
            _closed.Set();
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _watchdog?.Dispose();
        _watchdog = null;

        if (_threadHandle != IntPtr.Zero)
        {
            NativeMethods.Wait(_threadHandle, 3000);
            NativeMethods.CloseHandleSafe(_threadHandle);
            _threadHandle = IntPtr.Zero;
        }

        if (_desktop != IntPtr.Zero)
        {
            NativeMethods.Close(_desktop);
            _desktop = IntPtr.Zero;
        }

        _ready.Dispose();
        _closed.Dispose();
    }

    private static class NativeMethods
    {
        private const uint GENERIC_ALL = 0x10000000;

        public const uint COINIT_APARTMENTTHREADED = 0x2;

        public delegate IntPtr ThreadProc(IntPtr lpParameter);

        [DllImport("ole32.dll")]
        public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        public static extern void CoUninitialize();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDesktop(
            string lpszDesktop, string? lpszDevice, IntPtr pDevmode,
            int dwFlags, uint dwDesiredAccess, IntPtr lpsa);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenDesktop(
            string lpszDesktop, int dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SwitchDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(int dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateThread(
            IntPtr lpThreadAttributes, uint dwStackSize,
            ThreadProc lpStartAddress, IntPtr lpParameter,
            uint dwCreationFlags, out uint lpThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static IntPtr CreateDesktop(string name)
            => CreateDesktop(name, null, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);

        /// <summary>按名称打开已存在的桌面（用于兜底切回 Default）。</summary>
        public static IntPtr OpenDesktopByName(string name)
            => OpenDesktop(name, 0, false, 0x0100);

        public static bool Switch(IntPtr desk) => SwitchDesktop(desk);
        public static bool Close(IntPtr desk) => CloseDesktop(desk);
        public static bool BindThread(IntPtr desk) => SetThreadDesktop(desk);
        public static IntPtr OpenInput(int f, bool i, uint a) => OpenInputDesktop(f, i, a);
        public static IntPtr CreateNativeThread(ThreadProc p)
            => CreateThread(IntPtr.Zero, 0, p, IntPtr.Zero, 0, out _);
        public static uint Wait(IntPtr h, uint ms) => WaitForSingleObject(h, ms);
        public static bool CloseHandleSafe(IntPtr h) => CloseHandle(h);
    }
}
