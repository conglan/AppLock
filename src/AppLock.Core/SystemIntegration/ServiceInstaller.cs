using System.Diagnostics;
using System.ServiceProcess;

namespace AppLock.Core.SystemIntegration;

/// <summary>
/// Windows 服务安装/卸载/控制。所有操作需要管理员权限。
/// </summary>
public static class ServiceInstaller
{
    // 服务名/显示名使用中性命名：避免在 services.msc 与任务管理器里一眼认出来，
    // 降低「随手找到 AppLock 并停止」的可能性。
    public const string ServiceName = "SecHostSvc";
    private const string DisplayName = "Security Host Service";
    private const string Description = "维护系统安全组件的运行状态。";

    /// <summary>
    /// 历史版本用过的服务名。升级时必须一并清理：
    /// 旧服务会继续运行、重复拦截，并抢占同一条命名管道。
    /// </summary>
    private static readonly string[] LegacyServiceNames = { "AppLock", "AppLock.Service" };

    /// <summary>服务是否已安装。</summary>
    public static bool IsInstalled() => ServiceExists(ServiceName);

    private static bool ServiceExists(string name)
    {
        try
        {
            return ServiceController.GetServices()
                .Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>服务是否正在运行。</summary>
    public static bool IsRunning()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            return controller.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 安装服务。返回 (成功, 消息)。
    ///
    /// 幂等：若服务已存在（如覆盖安装/升级），先停止并删除再重新创建，
    /// 避免安装包因「服务已安装」而中断。
    /// </summary>
    public static (bool Success, string Message) Install(string serviceExePath)
    {
        if (!File.Exists(serviceExePath))
            return (false, $"找不到服务程序：{serviceExePath}");

        if (IsInstalled())
        {
            // 覆盖安装：先清理旧服务
            RunSc($"stop {ServiceName}");
            Thread.Sleep(1200);
            RunSc($"delete {ServiceName}");
            Thread.Sleep(800);

            if (IsInstalled())
                return (false, $"旧服务无法删除，请手动执行 sc.exe delete {ServiceName} 后重试。");
        }

        // 清理历史服务名：旧版本注册的 AppLock 若不删除，会继续运行并抢占管道
        foreach (string legacy in LegacyServiceNames)
        {
            if (!ServiceExists(legacy)) continue;
            RunSc($"stop {legacy}");
            Thread.Sleep(800);
            RunSc($"delete {legacy}");
            Thread.Sleep(400);
        }

        var (ok, output) = RunSc(
            $"create {ServiceName} binPath= \"{serviceExePath}\" start= auto DisplayName= \"{DisplayName}\"");
        if (!ok) return (false, $"创建服务失败：{output}");

        RunSc($"description {ServiceName} \"{Description}\"");

        // 崩溃自动重启：5s / 10s / 30s
        RunSc($"failure {ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000");

        // 禁止普通用户停止/删除服务
        RunSc($"sdset {ServiceName} \"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)\"");

        var (startOk, startOutput) = RunSc($"start {ServiceName}");
        if (!startOk) return (false, $"服务已安装但启动失败：{startOutput}");

        return (true, "服务安装并启动成功。");
    }

    /// <summary>卸载服务。返回 (成功, 消息)。</summary>
    public static (bool Success, string Message) Uninstall()
    {
        if (!IsInstalled())
            return (false, "服务未安装。");

        RunSc($"stop {ServiceName}");
        Thread.Sleep(1500);

        var (ok, output) = RunSc($"delete {ServiceName}");
        return ok ? (true, "服务已卸载。") : (false, $"卸载失败：{output}");
    }

    /// <summary>启动服务。</summary>
    public static (bool Success, string Message) Start()
    {
        if (!IsInstalled()) return (false, "服务未安装。");
        var (ok, output) = RunSc($"start {ServiceName}");
        return ok ? (true, "服务已启动。") : (false, output);
    }

    /// <summary>停止服务。</summary>
    public static (bool Success, string Message) Stop()
    {
        if (!IsInstalled()) return (false, "服务未安装。");
        var (ok, output) = RunSc($"stop {ServiceName}");
        return ok ? (true, "服务已停止。") : (false, output);
    }

    private static (bool Success, string Output) RunSc(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null) return (false, "无法启动 sc.exe");

            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(15000);

            return (process.ExitCode == 0, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
