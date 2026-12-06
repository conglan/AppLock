using System.Windows;
using System.Windows.Threading;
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

    /// <summary>是否正在退出（用于让主窗口的 Closing 拦截放行）。</summary>
    public static bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 单实例：第二个实例只负责把已运行的窗口唤到前台
        _guard = new SingleInstanceGuard("AppLock.UI.SingleInstance");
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

        CreateTrayIcon();

        // 后台常驻监听服务发来的解锁请求
        _listener = new TriggerListener();
        _listener.Triggered += OnTriggered;
        _listener.Start();

        _guard.StartListening(ShowMainWindow);

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    /// <summary>创建托盘图标。关闭主窗口后仍可通过托盘重新打开。</summary>
    private void CreateTrayIcon()
    {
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
        exitItem.Click += (_, _) => ExitApplication();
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

    private void ExitApplication()
    {
        IsExiting = true;
        _trayIcon?.Dispose();
        _listener?.Dispose();
        _guard?.Dispose();
        Shutdown();
    }

    private void OnTriggered(object? sender, TriggerEventArgs e)
    {
        // 用 BeginInvoke 异步派发，避免阻塞 TriggerListener 的后台线程。
        // 安全桌面 ShowDialog 会长时间阻塞 UI 线程，若用 Invoke 会卡住监听循环。
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            // 串行化：多个应用同时触发时，若并发弹出多个密码框，
            // 安全桌面模式下会创建多个安全桌面互相冲突（黑屏/卡死）。
            // 用信号量保证同一时刻只有一个密码框。
            if (!await _promptGate.WaitAsync(0))
            {
                // 已有密码框在显示，忽略本次触发（服务端会因 _activePrompts 杀掉重复进程）
                return;
            }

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
            catch (Exception ex)
            {
                // 密码框异常不应导致 UI 崩溃
                MessageBox.Show($"显示密码框失败：\n{ex.Message}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _promptGate.Release();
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
        MessageBox.Show($"发生未处理的错误：\n{e.Exception.Message}", "AppLock",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _listener?.Dispose();
        _guard?.Dispose();
        base.OnExit(e);
    }
}
