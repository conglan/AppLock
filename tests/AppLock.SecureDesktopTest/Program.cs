// 安全桌面测试
//
// ⚠️ 危险操作警告：本程序会切换桌面，屏幕会短暂黑屏（无任务栏、无壁纸）。
//    默认只做「不切换」的干跑测试；必须显式加 --switch 参数才会真正切换桌面。
//
// 用法：
//   dotnet run --project tests/AppLock.SecureDesktopTest              # 干跑（安全）
//   dotnet run --project tests/AppLock.SecureDesktopTest -- --switch  # 真实切换（会黑屏 3 秒）
//
// 若黑屏后未自动恢复，按 Ctrl+Alt+Del 再按 Esc 即可切回。

using System.Windows;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool doSwitch = args.Contains("--switch", StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("=== 安全桌面测试 ===");
        Console.WriteLine($"模式: {(doSwitch ? "真实切换（会黑屏 3 秒）" : "干跑（不切换桌面）")}");
        Console.WriteLine();

        if (!doSwitch)
        {
            Console.WriteLine("未指定 --switch，仅验证 API 可用性，不切换桌面。");
            Console.WriteLine("如需真实测试，请加参数：-- --switch");
            Console.WriteLine();

            // 只验证 CreateDesktop / SetThreadDesktop 是否可用，不 SwitchDesktop
            bool ok = ProbeWithoutSwitching();
            Console.WriteLine(ok ? "=== API 可用 ===" : "=== API 不可用 ===");
            return ok ? 0 : 1;
        }

        // 真实切换模式：注册退出兜底，确保异常时也能切回
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppLock.UI.Native.SecureDesktopHost.EmergencySwitchBack();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => AppLock.UI.Native.SecureDesktopHost.EmergencySwitchBack();

        var host = new AppLock.UI.Native.SecureDesktopHost();

        bool? result = host.ShowDialog(() =>
        {
            var window = new AppLock.UI.Views.PasswordPromptWindow(
                "notepad",
                @"C:\Windows\System32\notepad.exe");

            // 3 秒后自动取消
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                window.DialogResult = false;
                window.Close();
            };
            window.Loaded += (_, _) => timer.Start();

            return window;
        });

        Console.WriteLine($"安全桌面可用: {host.IsAvailable}");
        Console.WriteLine($"失败原因: {host.FailureReason ?? "（无）"}");
        Console.WriteLine($"结果: {result}");

        return host.IsAvailable ? 0 : 1;
    }

    /// <summary>只验证 API，不切换桌面（安全）。</summary>
    private static bool ProbeWithoutSwitching()
    {
        try
        {
            IntPtr desk = AppLock.UI.Native.SecureDesktopHost.ProbeCreateDesktop();
            if (desk == IntPtr.Zero)
            {
                Console.WriteLine("CreateDesktop 失败");
                return false;
            }

            AppLock.UI.Native.SecureDesktopHost.ProbeCloseDesktop(desk);
            Console.WriteLine("CreateDesktop / CloseDesktop 正常");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"探测异常：{ex.Message}");
            return false;
        }
    }
}
