using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace AppLock.UI.Views;

public partial class GroupEditorWindow
{
    private bool _allowClose;

    public string GroupName { get; private set; } = string.Empty;

    public GroupEditorWindow(string initialGroup)
    {
        InitializeComponent();
        GroupInput.Text = initialGroup;

        Loaded += (_, _) => GroupInput.Focus();
        Closing += OnClosing;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    private void GroupInput_KeyDown(object sender, KeyEventArgs e)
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
        string value = GroupInput.Text.Trim();
        if (value.Length > 100 || value.Contains('\r') || value.Contains('\n'))
        {
            ErrorText.Text = "分组名称不能超过 100 个字符，也不能包含换行。";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        GroupName = value;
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
