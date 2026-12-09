using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace AppLock.UI.Views;

public partial class ChangePasswordWindow
{
    public string OldPassword { get; private set; } = string.Empty;
    public string NewPassword { get; private set; } = string.Empty;

    private bool _positioned;

    // 只有「确认修改」与「取消」两条路径允许关闭窗口
    private bool _allowClose;

    public ChangePasswordWindow(bool requireOldPassword)
    {
        InitializeComponent();

        if (!requireOldPassword)
            OldPasswordPanel.Visibility = Visibility.Collapsed;

        // 居中到鼠标所在的那块屏。
        // 不用 CenterOwner：主窗口可能已隐藏到托盘，此时 WPF 会退化成屏幕左上角。
        Native.DisplayHelper.PositionWindowRoughly(this);

        Loaded += (_, _) =>
        {
            if (requireOldPassword) OldPasswordInput.Focus();
            else NewPasswordInput.Focus();
        };
        ContentRendered += (_, _) =>
        {
            if (_positioned) return;
            _positioned = true;
            Native.DisplayHelper.CenterWindowOnTargetMonitor(this);
        };

        // 标题栏已经没有 X，但 Alt+F4 / 系统菜单仍能关；统一拦截
        Closing += OnClosing;
    }

    /// <summary>只允许按钮关闭：Esc=取消，Alt+F4 / 系统菜单一律忽略。</summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    /// <summary>回车确认，ESC 取消。</summary>
    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Confirm_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel_Click(sender, e);
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        string newPassword = NewPasswordInput.Password;
        string confirm = ConfirmPasswordInput.Password;

        if (newPassword.Length < 6)
        {
            ShowError("新密码至少需要 6 位。");
            return;
        }

        if (newPassword != confirm)
        {
            ShowError("两次输入的新密码不一致。");
            return;
        }

        OldPassword = OldPasswordInput.Password;
        NewPassword = newPassword;
        _allowClose = true;
        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        DialogResult = false;
        Close();
    }
}
