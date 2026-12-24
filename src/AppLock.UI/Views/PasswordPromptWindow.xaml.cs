using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AppLock.Core.Ipc;
using AppLock.UI.Services;

namespace AppLock.UI.Views;

public partial class PasswordPromptWindow
{
    private readonly string _appKey;
    private readonly string _targetPath;
    private bool _busy;
    private bool _pendingLaunch;

    /// <summary>密码验证通过后是否需要启动目标应用（由宿主在切回桌面后执行）。</summary>
    public bool PendingLaunch => _pendingLaunch;

    /// <summary>目标应用路径。</summary>
    public string TargetPath => _targetPath;

    private bool _windowPositioned;

    // 只有「解锁」成功与「取消」两条路径允许关闭窗口
    private bool _allowClose;

    public PasswordPromptWindow(string appKey, string targetPath)
    {
        InitializeComponent();

        _appKey = appKey;
        _targetPath = targetPath;

        AppNameText.Text = ResolveDisplayName(targetPath);

        // 显示前先粗略落位（固定尺寸可直接算），避免第一帧闪在屏幕角落
        PositionWindowRoughly();

        Loaded += OnLoaded;

        // 安全桌面下窗口首次激活可能晚于 Loaded，激活时再补一次焦点
        Activated += (_, _) => Native.WindowFocus.FocusInput(this, PasswordInput);

        // 精确位置放到布局完成后：Loaded 时 HWND 尺寸/位置可能还没稳定
        ContentRendered += OnContentRendered;

        // 标题栏已经没有 X，但 Alt+F4 / 系统菜单仍能关；统一拦截
        Closing += OnClosing;
    }

    /// <summary>只允许按钮关闭：Esc=取消，Alt+F4 / 系统菜单一律忽略。</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    /// <summary>加载图标并聚焦密码框。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadAppIcon();
        Native.WindowFocus.FocusInput(this, PasswordInput);
    }

    private void OnContentRendered(object? sender, EventArgs e)
    {
        if (_windowPositioned) return;
        _windowPositioned = true;
        PositionOnTargetMonitor();
    }

    /// <summary>显示目标应用的真实图标；失败则保留锁图标。</summary>
    private void LoadAppIcon()
    {
        try
        {
            using var icon = Services.IconFactory.ExtractAppIcon(_targetPath);
            if (icon == null) return;

            var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

            AppIconImage.Source = bitmap;
            AppIconImage.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 提取失败时保留默认锁图标
        }
    }

    /// <summary>
    /// 显示前粗略落位（DIP）：固定尺寸下可直接相减，避免第一帧闪在屏幕角落。
    /// 精确位置由 ContentRendered 里的 <see cref="PositionOnTargetMonitor"/> 用物理像素修正。
    /// </summary>
    private void PositionWindowRoughly()
    {
        var target = Native.DisplayHelper.GetPromptTargetWorkArea();
        var dpi = VisualTreeHelper.GetDpi(this);
    
        Left = target.CenterX / dpi.DpiScaleX - Width / 2;
        Top = target.CenterY / dpi.DpiScaleY - Height / 2;
    }
    
    /// <summary>
    /// 把窗口居中到「鼠标所在的那块屏」（单屏居中，不跨屏幕接缝）。
    ///
    /// 移动的是窗口本身，不再铺满虚拟屏，因此不需要
    /// 把卡片从虚拟屏坐标换算回窗口内部坐标（那正是之前偏出 1300px 的根源）。
    /// </summary>
    private void PositionOnTargetMonitor()
    {
        try
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
    
            var target = Native.DisplayHelper.GetPromptTargetWorkArea(out string source);
            var dpi = VisualTreeHelper.GetDpi(this);
    
            int w = (int)Math.Round(ActualWidth * dpi.DpiScaleX);
            int h = (int)Math.Round(ActualHeight * dpi.DpiScaleY);
            if (w <= 0 || h <= 0) return;
    
            int x = target.CenterX - w / 2;
            int y = target.CenterY - h / 2;
    
            // 钳制在目标屏工作区内（屏幕比窗口小时不至于被顶出去）
            x = Math.Clamp(x, target.Left, Math.Max(target.Left, target.Right - w));
            y = Math.Clamp(y, target.Top, Math.Max(target.Top, target.Bottom - h));
    
            Native.DisplayHelper.MoveWindow(hwnd, x, y, w, h);
    
            LogPromptDiagnostics(target, source, dpi, x, y, w, h, hwnd);
        }
        catch
        {
            // 定位失败就保留窗口中心位置（PositionWindowRoughly 的结果）
        }
    }
    
    /// <summary>
    /// 定位诊断：记下目标屏、窗口实际矩形与 DPI，写到
    /// %LOCALAPPDATA%\AppLock\prompt-debug.log（超过 256 KB 自动轮转）。
    /// </summary>
    private void LogPromptDiagnostics(
        Native.DisplayHelper.WorkArea target, string source,
        DpiScale dpi, int x, int y, int w, int h, IntPtr hwnd)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppLock");
            Directory.CreateDirectory(dir);
    
            string path = Path.Combine(dir, "prompt-debug.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024)
            {
                info.Delete();
            }
    
            Native.DisplayHelper.TryGetWindowScreenRect(hwnd, out var winRect);
    
            string line =
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} source={source} " +
                $"target=({target.Left},{target.Top},{target.Right},{target.Bottom}) " +
                $"requested=({x},{y},{w}x{h}) " +
                $"actual=({winRect.Left},{winRect.Top},{winRect.Right},{winRect.Bottom}) " +
                $"dpi={dpi.DpiScaleX:F2}";
    
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch
        {
            // 诊断写入失败不影响功能
        }
    }

    private static string ResolveDisplayName(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription))
                    return info.FileDescription;
                if (!string.IsNullOrWhiteSpace(info.ProductName))
                    return info.ProductName;
            }
        }
        catch { }

        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// 兜底：窗口已被激活、但键盘焦点还没落到输入框时（安全桌面首次激活偶发），
    /// 直接把敲进来的字符塞进密码框，避免「必须先点一下输入框才能打字」。
    /// </summary>
    private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (PasswordInput.IsKeyboardFocused) return;
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;

        Native.WindowFocus.FocusInput(this, PasswordInput);
        PasswordInput.Password += e.Text;
        PasswordInput.CaretIndex = PasswordInput.Password.Length;
        e.Handled = true;
    }

    /// <summary>兜底：焦点不在输入框时也响应回车 / ESC / 退格。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (PasswordInput.IsKeyboardFocused) return;

        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                _ = SubmitAsync();
                break;

            case Key.Escape:
                e.Handled = true;
                Cancel_Click(sender, e);
                break;

            case Key.Back:
                if (PasswordInput.Password.Length > 0)
                    PasswordInput.Password = PasswordInput.Password[..^1];
                e.Handled = true;
                break;
        }
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SubmitAsync();
        }
        else if (e.Key == Key.Escape)
        {
            // ESC 关闭密码框（等同取消）
            e.Handled = true;
            Cancel_Click(sender, e);
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => _ = SubmitAsync();

    private async Task SubmitAsync()
    {
        if (_busy) return;

        string password = PasswordInput.Password;
        if (string.IsNullOrEmpty(password))
        {
            ShowError("请输入密码。");
            return;
        }

        _busy = true;
        ConfirmButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;

        try
        {
            string response = await ServiceClient.UnlockAsync(_appKey, password);

            if (response == IpcResponses.Success)
            {
                // 注意：本窗口可能运行在安全桌面线程上。
                // 启动目标由服务（SYSTEM）完成，UI 只发请求。
                _pendingLaunch = true;

                // 先恢复控件状态再关闭：Close() 之后控件可能已被释放，
                // finally 中再访问 ConfirmButton 会抛 ObjectDisposedException。
                _busy = false;
                ConfirmButton.IsEnabled = true;

                _allowClose = true;
                DialogResult = true;
                Close();
                return;
            }

            if (response.StartsWith(IpcResponses.LockedOut, StringComparison.Ordinal))
            {
                string[] parts = response.Split('|');
                string seconds = parts.Length > 1 ? parts[1] : "60";
                ShowError($"尝试次数过多，请等待 {seconds} 秒后重试。");
            }
            else if (response == IpcResponses.LimitReached)
            {
                ShowError("该应用今日使用时长已用完，请明天再试。");
            }
            else if (response == IpcResponses.Invalid)
            {
                ShowError("密码不正确，请重试。");
            }
            else
            {
                ShowError("无法连接到 AppLock 服务，请确认服务正在运行。");
            }

            PasswordInput.Password = string.Empty;
            Native.WindowFocus.FocusInput(this, PasswordInput);
        }
        finally
        {
            _busy = false;
            ConfirmButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 请求服务启动目标应用。
    /// 服务（SYSTEM）负责摘除/恢复 IFEO 并在用户会话启动。
    /// UI 是普通权限，无法写 HKLM，因此不能自己启动。
    /// </summary>
    private async Task LaunchTargetAsync()
    {
        try
        {
            if (!File.Exists(_targetPath))
            {
                MessageBox.Show($"目标程序不存在：\n{_targetPath}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string response = await ServiceClient.LaunchTargetAsync(_targetPath);

            if (response != IpcResponses.Success)
            {
                // 服务端已把真实原因写入审计日志（LAUNCH_FAILED），
                // 这里只给可操作的结论，不再罗列「服务未以 SYSTEM 运行」这类
                // 与实际失败无关的猜测——那会把用户引向错误方向。
                MessageBox.Show(
                    "启动失败：服务未能启动目标程序。\n\n" +
                    "常见原因：\n" +
                    "· 目标程序需要管理员权限，但 UAC 被取消\n" +
                    "· 目标程序已被删除或路径失效\n" +
                    "· 服务未运行\n\n" +
                    "详细信息见「审计日志」中的 LAUNCH_FAILED 记录。",
                    "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法启动应用：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>供宿主在切回默认桌面后调用。</summary>
    public Task LaunchTargetPublicAsync() => LaunchTargetAsync();

    /// <summary>
    /// 强制关闭弹窗（超时看门狗专用）。
    ///
    /// 为什么必须有它：<see cref="OnClosing"/> 里默认禁止关闭（只允许按钮关闭），
    /// 看门狗只切桌面不关窗口会把 UI 永远卡在 ShowDialog 的模态循环里，
    /// 之后启动受保护应用就不会再弹密码框了。
    /// 语义与「取消」一致，可从任意线程调用。
    /// </summary>
    public void ForceClose()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ForceClose));
            return;
        }

        if (_allowClose) return;   // 已在关闭流程中

        try { _ = ServiceClient.CancelAsync(_appKey); } catch { }

        _allowClose = true;

        try
        {
            // 模态打开时这一步就会关窗；非模态打开会抛异常，忽略后走 Close()
            DialogResult = false;
        }
        catch
        {
            // 忽略：下面 Close() 兜底
        }

        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { await ServiceClient.CancelAsync(_appKey); } catch { }
        _allowClose = true;
        DialogResult = false;
        Close();
    }
}
