using System.Diagnostics;
using System.Security.Principal;

namespace AppLock.UI.Services;

/// <summary>
/// 提权辅助。
///
/// AppLock.UI 以**普通用户权限**运行（密码框必须对普通用户可用），
/// 但「安装服务 / 启动 / 停止 / 卸载服务」需要管理员权限（sc.exe）。
/// 因此这些操作必须通过 UAC 提权执行，而不是直接调用。
/// </summary>
public static class ElevationHelper
{
    /// <summary>当前进程是否已提权。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 以管理员身份运行 sc.exe。
    /// 返回 (是否成功, 输出/错误信息)。用户取消 UAC 时返回 false。
    /// </summary>
    public static (bool Success, string Message) RunScElevated(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = arguments,
                UseShellExecute = true,      // 必须为 true 才能触发 UAC
                Verb = "runas",              // 请求管理员权限
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var process = Process.Start(psi);
            if (process == null)
                return (false, "无法启动 sc.exe");

            process.WaitForExit(30000);
            return (process.ExitCode == 0, process.ExitCode == 0 ? "操作成功" : $"sc.exe 退出码 {process.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED，用户取消了 UAC 提示
            return (false, "操作已取消（需要管理员权限）。");
        }
        catch (Exception ex)
        {
            return (false, $"提权执行失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 以管理员身份运行指定程序（用于安装服务等需要多步操作的场景）。
    /// </summary>
    public static (bool Success, string Message) RunElevated(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            };

            using var process = Process.Start(psi);
            if (process == null)
                return (false, $"无法启动 {fileName}");

            process.WaitForExit(60000);
            return (process.ExitCode == 0, process.ExitCode == 0 ? "操作成功" : $"退出码 {process.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "操作已取消（需要管理员权限）。");
        }
        catch (Exception ex)
        {
            return (false, $"提权执行失败：{ex.Message}");
        }
    }
}
