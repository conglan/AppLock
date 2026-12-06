using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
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

    public PasswordPromptWindow(string appKey, string targetPath)
    {
        InitializeComponent();

        _appKey = appKey;
        _targetPath = targetPath;

        AppNameText.Text = ResolveDisplayName(targetPath);

        // 在显示前设置尺寸，避免窗口先以默认尺寸闪现
        FitToVirtualScreen();

        Loaded += OnLoaded;
    }

    /// <summary>多显示器适配：覆盖整个虚拟屏幕，居中显示卡片。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadAppIcon();
        PasswordInput.Focus();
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

    private void FitToVirtualScreen()
    {
        // 覆盖所有显示器的虚拟边界
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        // 卡片居中
        if (Content is FrameworkElement root)
        {
            root.HorizontalAlignment = HorizontalAlignment.Center;
            root.VerticalAlignment = VerticalAlignment.Center;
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
            else if (response == IpcResponses.Invalid)
            {
                ShowError("密码不正确，请重试。");
            }
            else
            {
                ShowError("无法连接到 AppLock 服务，请确认服务正在运行。");
            }

            PasswordInput.Password = string.Empty;
            PasswordInput.Focus();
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
                MessageBox.Show(
                    "启动失败：服务未能启动目标程序。\n\n" +
                    "可能原因：\n" +
                    "· 服务未以 SYSTEM 权限运行\n" +
                    "· 目标程序路径无效",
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

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { await ServiceClient.CancelAsync(_appKey); } catch { }
        DialogResult = false;
        Close();
    }
}
