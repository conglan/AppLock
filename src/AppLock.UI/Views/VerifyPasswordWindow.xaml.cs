using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace AppLock.UI.Views;

public partial class VerifyPasswordWindow
{
    public string Password { get; private set; } = string.Empty;

    private bool _positioned;

    // 只有「确认」与「取消」两条路径允许关闭窗口
    private bool _allowClose;

    public VerifyPasswordWindow(string prompt)
    {
        InitializeComponent();
        PromptText.Text = prompt;

        // 居中到鼠标所在的那块屏。
        // 不用 CenterOwner：主窗口可能已隐藏到托盘，此时 WPF 会退化成屏幕左上角。
        Native.DisplayHelper.PositionWindowRoughly(this);

        Loaded += (_, _) => Native.WindowFocus.FocusInput(this, PasswordInput);

        // 激活晚于 Loaded 时（安全桌面/主窗口已隐藏到托盘）再补一次焦点
        Activated += (_, _) => Native.WindowFocus.FocusInput(this, PasswordInput);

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

    /// <summary>
    /// 兜底：窗口已激活但焦点还没落到输入框时，
    /// 直接把敲进来的字符塞进密码框，避免「必须先点一下输入框」。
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
                Confirm_Click(sender, e);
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
        Password = PasswordInput.Password;
        _allowClose = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        DialogResult = false;
        Close();
    }
}
