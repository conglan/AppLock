using System.IO;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Threading;
using AppLock.Core.Ipc;
using AppLock.UI.Services;
using Hardcodet.Wpf.TaskbarNotification;

namespace AppLock.UI;

public partial class App : Application
{
    private SingleInstanceGuard? _guard;
    private TriggerListener? _listener;
    private TaskbarIcon? _trayIcon;

    /// <summary>密码框串行化信号量：同一时刻只允许一个密码框（安全桌面不可并发）。</summary>
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _pendingPromptKeys =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否正在退出（用于让主窗口的 Closing 拦截放行）。</summary>
    public static bool IsExiting { get; private set; }

    /// <summary>是否处于本地布局预览模式（不连接服务）。</summary>
    public static bool IsPreviewMode { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        IsPreviewMode = e.Args.Any(a =>
            string.Equals(a, "--preview", StringComparison.OrdinalIgnoreCase));

        // 单实例：第二个实例只负责把已运行的窗口唤到前台
        _guard = new SingleInstanceGuard(
            IsPreviewMode ? "AppLock.UI.Preview" : "AppLock.UI.SingleInstance");
        if (!_guard.IsFirstInstance)
        {
            _guard.SignalExistingInstance();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        // 兜底：进程退出时若仍停留在安全桌面，强制切回 Default
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Native.SecureDesktopHost.EmergencySwitchBack();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Native.SecureDesktopHost.EmergencySwitchBack();

        // 托盘图标不在这里无条件创建：先读「隐藏托盘图标」配置再决定，
        // 否则先建再隐藏的间隙里会出现图标，读取失败时还会一直留在托盘。

        if (IsPreviewMode)
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            var preview = new MainWindow();
            MainWindow = preview;
            preview.Show();
            return;
        }

        // 通知服务：UI 已启动，恢复「UI 缺失自动拉起」的守护。
        // 不阻塞启动（服务未运行时自然失败，不影响 UI）。
        _ = Services.ServiceClient.SetUiStandbyAsync(false);

        // 后台常驻监听服务发来的解锁请求
        _listener = new TriggerListener();
        _listener.Triggered += OnTriggered;
        _listener.Start();

        _guard.StartListening(ShowMainWindow);

        var main = new MainWindow();
        MainWindow = main;
        main.Show();

        // 应用「隐藏托盘图标」配置（异步读取，不阻塞启动）
        _ = ApplyTrayVisibilityAsync();
    }

    /// <summary>
    /// 读取「隐藏托盘图标」配置并应用。
    ///
    /// 必须重试：UI 往往比服务先起来（开机自启 / 服务被弹框占用），
    /// 第一次 GET_CONFIG 会因为管道未就绪而失败。旧实现把失败当成
    /// 「显示托盘」处理且不再重试，于是隐藏设置时灵时不灵。
    /// </summary>
    private async Task ApplyTrayVisibilityAsync()
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var config = await GetConfigAsync();
            if (config != null)
            {
                SetTrayIconVisible(!config.HideTrayIcon);
                return;
            }

            await Task.Delay(attempt == 0 ? 500 : 1500);
        }

        // 长时间拿不到配置：保持默认（显示托盘），否则用户彻底没有入口
        SetTrayIconVisible(true);
    }

    /// <summary>
    /// 设置托盘图标是否可见。
    ///
    /// 隐藏用 Dispose 彻底移除，而不是只改 Visibility：
    /// TaskbarIcon 在 Explorer 重启后会重新添加图标，只靠 Visibility
    /// 会出现「藏一阵又冒出来」。
    /// </summary>
    public void SetTrayIconVisible(bool visible)
    {
        Dispatcher.Invoke(() =>
        {
            if (!visible)
            {
                _trayIcon?.Dispose();
                _trayIcon = null;
                return;
            }

            if (_trayIcon != null) return;
            CreateTrayIcon();
        });
    }

    /// <summary>创建托盘图标。关闭主窗口后仍可通过托盘重新打开。</summary>
    private void CreateTrayIcon()
    {
        if (_trayIcon != null) return;

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "AppLock · 应用锁",
            Icon = Services.IconFactory.CreateTrayIcon()
        };

        var menu = new System.Windows.Controls.ContextMenu();

        var openItem = new System.Windows.Controls.MenuItem { Header = "打开设置" };
        openItem.Click += (_, _) => ShowMainWindow();
        menu.Items.Add(openItem);

        menu.Items.Add(new System.Windows.Controls.Separator());

        var exitItem = new System.Windows.Controls.MenuItem { Header = "退出" };
        exitItem.Click += async (_, _) => await ExitApplicationAsync();
        menu.Items.Add(exitItem);

        _trayIcon.ContextMenu = menu;
        _trayIcon.TrayLeftMouseUp += (_, _) => ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (MainWindow is MainWindow mw)
            {
                // 窗口隐藏期间已释放界面资源，Show() 会触发 IsVisibleChanged
                // 重新加载数据（见 MainWindow.OnIsVisibleChanged）。
                mw.Show();
                mw.WindowState = WindowState.Normal;
                mw.Activate();
            }
            else
            {
                var main = new MainWindow();
                MainWindow = main;
                main.Show();
            }
        });
    }

    /// <summary>
    /// 退出 UI 前必须验证密码。
    ///
    /// 为什么需要验证：
    ///   1. 退出 UI 后，受保护应用被拦截时无人弹密码框 → 用户自己也被锁死
    ///   2. 否则任何人都能反复退出 UI 骚扰用户（拒绝服务）
    ///
    /// 注意：退出 UI **不会**绕过保护（服务在 Session 0 独立运行），
    /// 但会让保护变成「只拦不放」，所以必须验证。
    ///
    /// 入口：托盘菜单「退出」与系统集成页的「退出 AppLock 界面」。
    /// </summary>
    public async Task ExitApplicationAsync()
    {
        // 未设置主密码时无需验证（此时保护本身也不生效）
        var config = await GetConfigAsync();
        if (config == null || !config.PasswordConfigured)
        {
            ExitApplication();
            return;
        }

        // 提示文案随是否设置独立退出密码变化
        string prompt = config.ExitPasswordConfigured
            ? "退出 AppLock 需要验证退出密码"
            : "退出 AppLock 需要验证应用锁密码";

        var verify = new Views.VerifyPasswordWindow(prompt);
        if (verify.ShowDialog() != true)
            return;

        string response = await Services.ServiceClient.VerifyPasswordAsync(verify.Password);

        if (response == IpcResponses.Success)
        {
            ExitApplication();
            return;
        }

        if (response.StartsWith(IpcResponses.LockedOut, StringComparison.Ordinal))
        {
            string[] parts = response.Split('|');
            string seconds = parts.Length > 1 ? parts[1] : "60";
            MessageBox.Show($"尝试次数过多，请等待 {seconds} 秒后重试。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("密码不正确，已取消退出。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("无法连接到 AppLock 服务，已取消退出。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>通过 IPC 读取配置（失败返回 null）。</summary>
    private static async Task<AppLock.Core.Models.AppLockConfig?> GetConfigAsync()
    {
        try
        {
            string? json = await Services.ServiceClient.GetConfigAsync();
            if (string.IsNullOrEmpty(json)) return null;

            return System.Text.Json.JsonSerializer.Deserialize<AppLock.Core.Models.AppLockConfig>(
                json, AppLock.Core.Config.ConfigStore.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void ExitApplication()
    {
        // 只置标志并 Shutdown；资源释放统一由 OnExit 负责，
        // 避免 ExitApplication 与 OnExit 各释放一次导致
        // ObjectDisposedException（CancellationTokenSource has been disposed）。
        IsExiting = true;

        // 通知服务：这是用户通过密码验证后的主动退出，不要自动拉起 UI。
        // 最多等 1.5 秒，避免服务无响应时卡住退出流程。
        try { Services.ServiceClient.SetUiStandbyAsync(true).Wait(TimeSpan.FromSeconds(1.5)); } catch { }

        Shutdown();
    }

    private void OnTriggered(object? sender, TriggerEventArgs e)
    {
        // 用 BeginInvoke 异步派发，避免阻塞 TriggerListener 的后台线程。
        // 安全桌面 ShowDialog 会长时间阻塞 UI 线程，若用 Invoke 会卡住监听循环。
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!_pendingPromptKeys.TryAdd(e.AppKey, 0))
                return;

            try
            {
                // 串行化：多个应用同时触发时排队，不能静默丢弃后来者。
                await _promptGate.WaitAsync();
                try
                {
                    // 关键：必须通过 IPC 读配置。
                    // UI 是普通权限，ConfigStore.Load() 读 ProgramData 会被 ACL 拒绝，
                    // 静默返回默认值（UseSecureDesktop=false），导致安全桌面功能整体失效。
                    bool useSecureDesktop = await ReadUseSecureDesktopAsync();

                    if (useSecureDesktop)
                    {
                        // 在独立安全桌面上显示密码框，阻断截图与输入模拟
                        using var host = new Native.SecureDesktopHost();
                        host.ShowDialog(() => new Views.PasswordPromptWindow(e.AppKey, e.TargetPath));
                    }
                    else
                    {
                        var prompt = new Views.PasswordPromptWindow(e.AppKey, e.TargetPath);
                        bool? ok = prompt.ShowDialog();

                        // 非安全桌面模式下，由这里负责请求服务启动目标应用
                        if (ok == true && prompt.PendingLaunch)
                            await prompt.LaunchTargetPublicAsync();
                    }
                }
                finally
                {
                    _promptGate.Release();
                }
            }
            catch (Exception ex)
            {
                // 密码框异常不应导致 UI 崩溃
                MessageBox.Show($"显示密码框失败：\n{ex.Message}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _pendingPromptKeys.TryRemove(e.AppKey, out _);
            }
        }));
    }

    /// <summary>通过 IPC 读取 UseSecureDesktop 配置（UI 无权限直接读 ProgramData）。</summary>
    private static async Task<bool> ReadUseSecureDesktopAsync()
    {
        try
        {
            string? json = await Services.ServiceClient.GetConfigAsync();
            if (string.IsNullOrEmpty(json)) return false;

            var config = System.Text.Json.JsonSerializer.Deserialize<AppLock.Core.Models.AppLockConfig>(
                json, AppLock.Core.Config.ConfigStore.JsonOptions);

            return config?.UseSecureDesktop ?? false;
        }
        catch
        {
            return false;
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 弹窗只给结论，完整堆栈落盘：这类异常多半来自 WPF/第三方样式，
        // 没有堆栈根本无从下手（例如 "defaultDestinationValue" 那次）。
        string? logPath = WriteCrashLog(e.Exception);

        MessageBox.Show(
            logPath == null
                ? $"发生未处理的错误：\n{e.Exception.Message}"
                : $"发生未处理的错误：\n{e.Exception.Message}\n\n详细信息已写入：\n{logPath}",
            "AppLock", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>
    /// 把未处理异常的完整堆栈追加到 %TEMP%\AppLock-ui-crash.log。
    /// UI 以普通权限运行，写不了 ProgramData，只能落在用户临时目录。
    /// </summary>
    private static string? WriteCrashLog(Exception exception)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "AppLock-ui-crash.log");
            File.AppendAllText(path,
                $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ====\n{exception}\n\n");
            return path;
        }
        catch
        {
            return null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _listener?.Dispose();
        _guard?.Dispose();
        base.OnExit(e);
    }
}
