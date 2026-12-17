using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace AppLock.UI.Views;

public partial class RecoveryPasswordWindow
{
    private bool _allowClose;

    public string RecoveryCode { get; private set; } = string.Empty;
    public string NewPassword { get; private set; } = string.Empty;

    public RecoveryPasswordWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => RecoveryCodeInput.Focus();
        Closing += OnClosing;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    private void Input_KeyDown(object sender, KeyEventArgs e)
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
        string recoveryCode = RecoveryCodeInput.Text.Trim();
        string newPassword = NewPasswordInput.Password;
        string confirm = ConfirmPasswordInput.Password;

        if (string.IsNullOrWhiteSpace(recoveryCode))
        {
            ShowError("请输入恢复码。");
            return;
        }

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

        RecoveryCode = recoveryCode;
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
