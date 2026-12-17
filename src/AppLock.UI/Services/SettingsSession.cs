using System.Windows;
using AppLock.Core.Ipc;
using AppLock.UI.Views;

namespace AppLock.UI.Services;

/// <summary>UI 进程内保存服务签发的设置修改令牌。</summary>
public static class SettingsSession
{
    private static string? _token;

    public static bool IsAuthorized => !string.IsNullOrEmpty(_token);

    public static string Token => _token ?? string.Empty;

    public static void Clear() => _token = null;

    public static async Task<bool> EnsureAuthorizedAsync(Window? owner = null)
    {
        if (IsAuthorized) return true;

        var dialog = new VerifyPasswordWindow("请输入应用锁密码以修改设置");
        if (owner != null && owner.IsLoaded) dialog.Owner = owner;

        if (dialog.ShowDialog() != true) return false;

        string response = await ServiceClient.AuthorizeSettingsAsync(dialog.Password);
        if (response.StartsWith(IpcResponses.Success + "|", StringComparison.Ordinal))
        {
            _token = response[(IpcResponses.Success.Length + 1)..];
            return !string.IsNullOrEmpty(_token);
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
            MessageBox.Show("密码不正确，无法修改设置。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("无法连接到 AppLock 服务，设置未修改。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return false;
    }
}
