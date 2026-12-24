using AppLock.Core.Config;
using AppLock.Core.Security;
using AppLock.Core.SystemIntegration;
using AppLock.Service;
using AppLock.Service.Security;
using Microsoft.Extensions.Hosting.WindowsServices;

// ───────────────────────── 命令行模式 ─────────────────────────
// 供 AppLock.UI（普通权限）与安装包（管理员）提权调用。
// Service.exe 的清单声明了 requireAdministrator，因此由普通进程启动时会触发 UAC。
if (args.Length > 0 && args[0].StartsWith("--", StringComparison.Ordinal))
{
    return RunCli(args);
}

var builder = Host.CreateApplicationBuilder(args);

// 支持以 Windows 服务方式运行，也支持控制台调试
builder.Services.AddWindowsService(options =>
{
    // 与 sc create 注册的服务名保持一致（中性命名，见 ServiceInstaller）
    options.ServiceName = ServiceInstaller.ServiceName;
});

builder.Services.AddHostedService<LockerWorker>();

var host = builder.Build();

// 服务进程自保：给进程加 Deny ACE，任务管理器直接结束会返回「拒绝访问」。
// 仅在真正的服务模式下启用；控制台调试不保护，方便随时结束。
if (WindowsServiceHelpers.IsWindowsService())
{
    ProcessProtection.Protect();
}

host.Run();
return 0;

// ───────────────────────── CLI 实现 ─────────────────────────

static int RunCli(string[] args)
{
    switch (args[0])
    {
        case "--install-service":
        {
            string exePath = Environment.ProcessPath ?? string.Empty;
            var (ok, message) = ServiceInstaller.Install(exePath);
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }

        case "--uninstall-service":
        {
            // 注意：本进程是独立启动的 CLI 进程（不是服务进程本身），
            // 因此可以安全地 stop + delete。
            var (ok, message) = ServiceInstaller.Uninstall();
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }

        case "--start-service":
        {
            var (ok, message) = ServiceInstaller.Start();
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }

        case "--stop-service":
        {
            var (ok, message) = ServiceInstaller.Stop();
            Console.WriteLine(message);
            return ok ? 0 : 1;
        }

        // 安装包卸载前校验卸载密码。
        // 密码通过临时文件传入，避免命令行参数在进程列表中可见。
        // 退出码：0 = 通过（或未设置密码），1 = 密码错误，2 = 参数/读取错误
        case "--verify-uninstall-password-file":
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("缺少密码文件路径。");
                return 2;
            }

            string password;
            try
            {
                password = File.ReadAllText(args[1], System.Text.Encoding.UTF8).Trim();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"读取密码文件失败：{ex.Message}");
                return 2;
            }

            // 必须用 TryLoad 区分「未设置密码」与「配置不可信」。
            // ConfigStore.Load() 在校验失败时返回默认配置（HasUninstallPassword=false），
            // 直接用它会让「篡改/损坏 config.state」变成绕过卸载密码的后门。
            var loadResult = ConfigStore.TryLoad(out var config);
            if (loadResult == ConfigLoadResult.Invalid)
            {
                Console.Error.WriteLine("配置校验失败，拒绝卸载。");
                return 2;
            }

            // 未设置卸载密码 → 允许卸载
            if (!config.HasUninstallPassword)
                return 0;

            return PasswordHasher.Verify(password, config.UninstallPasswordHash) ? 0 : 1;
        }

        // 供安装包判断是否需要弹出卸载密码框。
        // 退出码：0 = 已设置卸载密码，1 = 未设置，2 = 读取失败/配置不可信
        case "--has-uninstall-password":
        {
            try
            {
                // 配置不可信时按「已设置密码」处理（返回 2），
                // 让安装包弹出密码框而不是直接放行卸载。
                var loadResult = ConfigStore.TryLoad(out var config);
                if (loadResult == ConfigLoadResult.Invalid)
                    return 2;

                return config.HasUninstallPassword ? 0 : 1;
            }
            catch
            {
                return 2;
            }
        }

        default:
            Console.Error.WriteLine($"未知参数：{args[0]}");
            return 2;
    }
}
