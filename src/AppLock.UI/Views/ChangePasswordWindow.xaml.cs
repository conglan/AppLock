using System.Windows;
using System.Windows.Input;

namespace AppLock.UI.Views;

public partial class ChangePasswordWindow
{
    public string OldPassword { get; private set; } = string.Empty;
    public string NewPassword { get; private set; } = string.Empty;

    public ChangePasswordWindow(bool requireOldPassword)
    {
        InitializeComponent();

        if (!requireOldPassword)
            OldPasswordPanel.Visibility = Visibility.Collapsed;

        Loaded += (_, _) =>
        {
            if (requireOldPassword) OldPasswordInput.Focus();
            else NewPasswordInput.Focus();
        };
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
        DialogResult = false;
        Close();
    }
}
