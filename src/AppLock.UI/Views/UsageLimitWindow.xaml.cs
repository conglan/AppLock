using System.ComponentModel;
using System.Windows;

namespace AppLock.UI.Views;

public partial class UsageLimitWindow
{
    private bool _allowClose;

    public int LimitMinutes { get; private set; }

    public UsageLimitWindow(int initialMinutes)
    {
        InitializeComponent();
        LimitInput.Value = Math.Clamp(initialMinutes, 0, 1440);
        Closing += OnClosing;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        LimitMinutes = Math.Clamp((int)(LimitInput.Value ?? 0), 0, 1440);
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
