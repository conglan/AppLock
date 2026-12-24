using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AppLock.Core.Apps;
using AppLock.Core.Config;
using AppLock.Core.Ipc;
using AppLock.Core.Logging;
using AppLock.Core.Models;
using AppLock.Core.Security;
using AppLock.Core.SystemIntegration;
using AppLock.Service.Native;
using AppLock.Service.Security;

namespace AppLock.Service;

/// <summary>
/// 应用锁核心服务。运行于 SYSTEM 会话，负责：
/// 1. 轮询进程，命中保护规则则终止并通知 UI 弹密码框
/// 2. 校验 UI 提交的密码（Argon2id + 失败锁定）
/// 3. 维护临时解锁缓存（会话锁定即清空）
/// 4. 通过命名管道接收配置更新（校验客户端身份）
/// </summary>
public sealed class LockerWorker : BackgroundService
{
    private sealed record ApprovedProcess(long StartTicks, string AppKey);

    private readonly ILogger<LockerWorker> _logger;

    // 临时解锁缓存：appKey -> 过期时间
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unlockCache = new(StringComparer.OrdinalIgnoreCase);

    // 已放行的进程（PID + 启动时间，避免 PID 复用误继承）
    private readonly ConcurrentDictionary<int, ApprovedProcess> _approvedPids = new();

    // 已检查过的进程（PID + 启动时间，避免 PID 复用导致漏扫）
    private readonly ConcurrentDictionary<int, long> _scannedPids = new();

    // 正在等待密码输入的 appKey -> 提示过期时间
    private readonly ConcurrentDictionary<string, DateTimeOffset> _activePrompts = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _promptLock = new();

    // 失败锁定策略。配置变更时重建（见 ReloadConfig）
    private volatile AttemptThrottle _throttle = new();
    private readonly SettingsAuthorizationStore _settingsAuth = new();
    private readonly DailyUsageTracker _dailyUsage = new();

    private volatile AppLockConfig _config = new();
    private FileSystemWatcher? _configWatcher;

    // UI 守护：用户主动退出 UI 时置位，避免服务与他抢着拉起；
    // 只有 UI 重新启动并主动报告（UI_STANDBY|0）才解除。
    private volatile bool _uiStandby;
    private DateTime _nextUiGuardCheck = DateTime.MinValue;

    // 最近一次「校验主/退出密码」成功的时间。
    // UI 退出必经密码验证，以此作为「用户主动退出」的可靠判据。
    private long _lastPasswordVerifyTicks;

    public LockerWorker(ILogger<LockerWorker> logger) => _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AppLock 服务启动。");

        string? aclError = ConfigStore.EnforceAcls();
        if (aclError != null)
            _logger.LogWarning("配置目录 ACL 加固失败：{Error}", aclError);
        ReloadConfig();
        SetupConfigWatcher();

        _ = Task.Run(() => WatchSessionLockAsync(stoppingToken), stoppingToken);
        _ = Task.Run(() => WatchProcessesAsync(stoppingToken), stoppingToken);
        _ = Task.Run(() => RunCommandPipeAsync(stoppingToken), stoppingToken);
        _ = Task.Run(() => RunConfigPipeAsync(stoppingToken), stoppingToken);

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _configWatcher?.Dispose();
        _logger.LogInformation("AppLock 服务已停止。");
        return base.StopAsync(cancellationToken);
    }

    // ───────────────────────── 配置 ─────────────────────────

    private void ReloadConfig()
    {
        try
        {
            var result = ConfigStore.TryLoad(out var loaded);

            if (result == ConfigLoadResult.Invalid)
            {
                // 关键：文件存在但签名/内容不可信（写盘与热重载撞在 Replace 间隙、密钥损坏、被篡改）。
                // 此时不能把默认配置当成真配置用：保护会瞬间失效，而且下一次保存
                // 会把默认配置落盘，真配置（应用列表、开关）永久丢失。
                // 做法：保留内存中仍然有效的配置，只报警。
                _logger.LogError("配置文件加载失败（签名或内容不可信），已保留当前配置不覆盖。");
                if (_config.AuditLoggingEnabled)
                    AuditLog.Write("CONFIG_LOAD_FAIL", "-", "配置校验失败，保留内存中的旧配置");
                return;
            }

            _config = loaded;

            // 按配置重建失败锁定策略（阈值/冷却时长可能已变更）。
            // 注意：重建会丢失当前失败计数。为避免「改配置即清零计数」被用来
            // 绕过失败锁定，仅在阈值/冷却参数真正变化时才重建；
            // 参数未变则保留原实例（连同其失败计数与冷却状态）。
            var current = _throttle;
            if (current.MaxAttempts != loaded.MaxFailedAttempts ||
                current.BaseLockoutSeconds != loaded.LockoutSeconds)
            {
                _throttle = new AttemptThrottle(loaded.MaxFailedAttempts, loaded.LockoutSeconds);
            }

            _logger.LogInformation(
                "配置已加载（{Result}）：保护 {Count} 个应用，总开关 {Enabled}，失败阈值 {Max} 次 / 冷却 {Lockout}s。",
                result, loaded.ProtectedApps.Count, loaded.ProtectionEnabled,
                loaded.MaxFailedAttempts, loaded.LockoutSeconds);

            SyncIfeoIfEnabled();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "配置加载失败，保留当前配置。");
        }
    }

    /// <summary>
    /// IFEO 注册持久化在注册表里，但以下情况会与实际不一致：
    ///   - 服务升级/更换安装目录（Launcher 路径变了）
    ///   - 应用列表增删
    ///   - 注册表被手工清理
    /// 启动与配置变更时按需重新注册，保证「零闪烁」始终生效。
    /// </summary>
    private void SyncIfeoIfEnabled()
    {
        try
        {
            var config = _config;

            string launcherPath = Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                "AppLock.Launcher.exe");

            // IFEO 开关已关闭：必须清掉所有 AppLock 注册项。
            // 否则用户关掉开关后，注册表里的旧项仍会让 Launcher 拦截受保护应用
            // （表现为「明明关了 IFEO，启动应用还是要密码」）。
            if (!config.IfeoEnabled)
            {
                var (_, cleaned) = IfeoManager.SyncAll(Array.Empty<string>(), launcherPath);
                if (cleaned > 0)
                    _logger.LogInformation("IFEO 已关闭，清理残留注册 {Count} 项。", cleaned);
                return;
            }

            if (!File.Exists(launcherPath))
            {
                _logger.LogWarning("IFEO 自动同步跳过：找不到 Launcher：{Path}", launcherPath);
                return;
            }

            // 只同步「启用」的应用：停用的应用不应注册 IFEO，
            // 否则用户停用后仍会被 Launcher 拦截并要求输入密码。
            var exeNames = config.ProtectedApps
                .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.FileName))
                .Select(a => a.FileName)
                .ToList();

            // 注意：exeNames 为空时**不能**提前返回。
            // 用户把所有应用都停用后，注册表里的旧项必须被清掉，
            // 否则停用的应用仍会被 Launcher 拦截（这正是「停用后还要密码」的成因之一）。
            // SyncAll 收到空列表时会清理全部 AppLock 注册项。
            var (registered, removed) = IfeoManager.SyncAll(exeNames, launcherPath);
            _logger.LogInformation("IFEO 已同步：{Registered}/{Total} 个注册，清理 {Removed} 个失效项。",
                registered, exeNames.Count, removed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("IFEO 自动同步失败：{Message}", ex.Message);
        }
    }

    private void SetupConfigWatcher()
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.DataDirectory);
            _configWatcher = new FileSystemWatcher(ConfigStore.DataDirectory, Path.GetFileName(ConfigStore.StatePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            void OnChanged(object s, FileSystemEventArgs e)
            {
                Thread.Sleep(300);
                // 只重新加载配置，**不清**解锁状态与已放行进程：
                // 用户只是在改应用列表/开关，正在运行的受保护应用不应因此被重新判定后杀掉。
                ReloadConfig();
            }

            _configWatcher.Changed += OnChanged;
            _configWatcher.Created += OnChanged;
            _configWatcher.Renamed += (s, e) => OnChanged(s, e);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "配置监视器启动失败。");
        }
    }

    /// <summary>
    /// 清空「解锁状态」：密码验证的有效期、等待中的密码框。
    ///
    /// 注意：**不清** _approvedPids / _scannedPids。
    /// 这两个集合记录的是「该进程已被处理过」的事实（已放行 / 已扫描）。
    /// 一旦清掉，下一轮轮询会把正在运行的应用当成新进程重新判定，
    /// 在解锁缓存也被清空的情况下会直接把它杀掉——多进程应用表现为「用着用着突然退出」。
    /// </summary>
    private void ClearUnlockState()
    {
        _unlockCache.Clear();
        _activePrompts.Clear();
        _settingsAuth.RevokeAll();
    }

    // ───────────────────────── 会话锁定监听 ─────────────────────────

    private async Task WatchSessionLockAsync(CancellationToken token)
    {
        bool wasLocked = false;

        while (!token.IsCancellationRequested)
        {
            bool isLocked = SessionLockDetector.IsSessionLocked();

            if (isLocked && !wasLocked)
            {
                _logger.LogInformation("检测到 Windows 会话锁定，清空解锁状态。");
                ClearUnlockState();

                // 注意：这里**不能**调用 _throttle.RecordSuccess()。
                // 会话锁定是用户可主动触发的操作（Win+L），若在此清零失败计数，
                // 攻击者每试 4 次密码就按一次 Win+L 即可无限次尝试，失败锁定形同虚设。
                // 失败计数只在密码验证成功时清零（见 HandleUnlockAsync）。

                if (_config.AuditLoggingEnabled)
                    AuditLog.Write("SESSION_LOCK", "-", "会话锁定，缓存已清空");
            }

            wasLocked = isLocked;
            try { await Task.Delay(1000, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ───────────────────────── 进程监控 ─────────────────────────

    private async Task WatchProcessesAsync(CancellationToken token)
    {
        _logger.LogInformation("进程监控已启动。");

        while (!token.IsCancellationRequested)
        {
            var config = _config;
            var currentPids = new HashSet<int>();

            if (config.ProtectionEnabled && config.ProtectedApps.Count > 0)
            {
                var activeRules = config.ProtectedApps.Where(a => a.Enabled).ToList();
                Process[] processes;
                try { processes = Process.GetProcesses(); }
                catch { processes = Array.Empty<Process>(); }

                foreach (var p in processes)
                {
                    try
                    {
                        currentPids.Add(p.Id);
                        long processStartTicks = GetProcessStartTicks(p);

                        if (processStartTicks > 0)
                        {
                            if (_scannedPids.TryGetValue(p.Id, out long scannedTicks) &&
                                scannedTicks == processStartTicks)
                                continue;

                            if (_approvedPids.TryGetValue(p.Id, out var approved) &&
                                approved.StartTicks == processStartTicks)
                                continue;

                            _scannedPids.TryRemove(p.Id, out _);
                            _approvedPids.TryRemove(p.Id, out _);
                        }

                        // Session 0 为系统服务，跳过
                        if (p.SessionId == 0)
                        {
                            if (processStartTicks > 0)
                                _scannedPids.TryAdd(p.Id, processStartTicks);
                            continue;
                        }

                        string? filePath = TryGetMainModulePath(p) ??
                            NativeProcess.GetImagePath(p.Handle);
                        string procName = p.ProcessName;

                        // 父进程免疫继承（p.Handle 可能抛异常，需单独保护）
                        int parentId = -1;
                        try { parentId = NativeProcess.GetParentProcessId(p.Handle); }
                        catch { }

                        // 已放行进程的子进程自动放行
                        if (parentId > 0 && TryGetApprovedAppKey(parentId, out string? parentKey))
                        {
                            if (processStartTicks > 0)
                            {
                                _approvedPids.TryAdd(
                                    p.Id, new ApprovedProcess(processStartTicks, parentKey));
                                _scannedPids.TryAdd(p.Id, processStartTicks);
                            }
                            continue;
                        }

                        // 受信任父进程白名单（支持 * 通配）。
                        // 注意：必须在规则匹配之前判断，且命中后写入 _approvedPids，
                        // 这样其子进程也能继承放行（例如 svchost 启动的宿主进程再拉起子进程）。
                        if (parentId > 0 && IsTrustedParent(parentId, config))
                        {
                            if (processStartTicks > 0)
                            {
                                _approvedPids.TryAdd(
                                    p.Id, new ApprovedProcess(processStartTicks, "TRUSTED_PARENT"));
                                _scannedPids.TryAdd(p.Id, processStartTicks);
                            }
                            continue;
                        }

                        var matched = activeRules.FirstOrDefault(r => AppMetadataReader.Matches(r, procName, filePath));
                        if (matched == null)
                        {
                            if (processStartTicks > 0)
                                _scannedPids.TryAdd(p.Id, processStartTicks);
                            continue;
                        }

                        _logger.LogInformation("命中保护规则：{Proc}（PID {Pid}）→ {Rule}", procName, p.Id, matched.DisplayName);
                        if (processStartTicks > 0)
                            _scannedPids.TryAdd(p.Id, processStartTicks);
                        HandleMatchedProcess(p, matched, filePath);
                    }
                    catch
                    {
                        // 单个进程访问失败不影响整体
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }

            // 清理已退出进程的缓存
            foreach (int pid in _scannedPids.Keys.ToList())
                if (!currentPids.Contains(pid)) _scannedPids.TryRemove(pid, out _);

            foreach (int pid in _approvedPids.Keys.ToList())
                if (!currentPids.Contains(pid)) _approvedPids.TryRemove(pid, out _);

            UpdateDailyUsage(config);

            int delay = Math.Clamp(config.PollingIntervalMs, 50, 5000);
            EnsureUiRunning();
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 确保 AppLock.UI 常驻（每 5 秒最多检查一次）。
    ///
    /// 为什么需要：拦截完全依赖 UI 弹密码框。用户用任务管理器结束 UI 后，
    /// 受保护应用会被「只杀不放」，保护变成永久锁死。
    /// 这里发现 UI 不在就用服务（SYSTEM）在用户会话中拉起。
    /// 用户通过「退出」正常退出时会先发 UI_STANDBY，不会与服务抢。
    /// </summary>
    private void EnsureUiRunning()
    {
        if (DateTime.UtcNow < _nextUiGuardCheck) return;
        _nextUiGuardCheck = DateTime.UtcNow.AddSeconds(5);

        bool running = false;
        int? activeSessionId = AppLock.Service.Native.UserSessionLauncher.GetActiveConsoleSessionId();
        var processes = Process.GetProcessesByName("AppLock.UI");
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (p.HasExited) continue;

                    if (activeSessionId != null && p.SessionId == activeSessionId.Value)
                    {
                        running = true;
                        continue;
                    }

                    // Session 0 是旧的错误降级进程：用户看不到，还会阻止正确 UI 启动。
                    if (p.SessionId == 0)
                    {
                        _logger.LogWarning(
                            "发现错误的 Session 0 UI（PID {Pid}），正在清理。", p.Id);
                        p.Kill(entireProcessTree: false);
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }

        if (running)
        {
            // 不清除待机标记：只能由 UI 重新启动后主动报告（UI_STANDBY|0）来解除，
            // 否则刚设置待机、UI 还没退完时就会被误清掉。
            return;
        }

        if (_uiStandby) return;

        // 双保险：刚完成过密码验证（退出 UI / 关闭保护），视为用户主动操作。
        // 不依赖 IPC 命令是否送达（退出时进程很快消失，命令可能丢）。
        long verifyTicks = Interlocked.Read(ref _lastPasswordVerifyTicks);
        if (verifyTicks != 0 &&
            DateTime.UtcNow - new DateTime(verifyTicks, DateTimeKind.Utc) < TimeSpan.FromSeconds(90))
        {
            _logger.LogInformation("刚完成密码验证，判定为用户主动退出，暂不拉起 UI。");
            return;
        }

        if (!_config.ProtectionEnabled) return;

        string uiPath = Path.Combine(AppContext.BaseDirectory, "AppLock.UI.exe");
        if (!File.Exists(uiPath)) return;

        var result = AppLock.Service.Native.UserSessionLauncher.Launch(uiPath);
        if (result.Success)
            _logger.LogInformation("检测到 UI 未运行，已自动拉起。");
        else
            _logger.LogDebug("自动拉起 UI 失败：{Error}", result.Error);
    }

    private static string? TryGetMainModulePath(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch { return null; }
    }

    private static long GetProcessStartTicks(Process p)
    {
        try { return p.StartTime.ToUniversalTime().Ticks; }
        catch { return 0; }
    }

    private bool TryGetApprovedAppKey(int processId, out string appKey)
    {
        appKey = string.Empty;
        if (!_approvedPids.TryGetValue(processId, out var approved))
            return false;

        try
        {
            using var process = Process.GetProcessById(processId);
            long currentTicks = GetProcessStartTicks(process);
            if (currentTicks <= 0 || currentTicks != approved.StartTicks)
            {
                _approvedPids.TryRemove(processId, out _);
                return false;
            }

            appKey = approved.AppKey;
            return true;
        }
        catch
        {
            _approvedPids.TryRemove(processId, out _);
            return false;
        }
    }

    private void ApproveProcess(Process process, string appKey)
    {
        long startTicks = GetProcessStartTicks(process);
        if (startTicks > 0)
            _approvedPids.TryAdd(process.Id, new ApprovedProcess(startTicks, appKey));
    }

    /// <summary>
    /// 判断父进程是否在受信任白名单中（支持 * 通配）。
    ///
    /// 注意：这里**不能**把 explorer 列为默认可信。
    /// 用户双击图标启动应用时，父进程就是 explorer，
    /// 若放行 explorer 则所有手动启动的应用都不会被拦截。
    ///
    /// 只放行真正的系统服务宿主进程（它们启动的应用通常是系统行为）。
    /// </summary>
    private static bool IsTrustedParent(int parentId, AppLockConfig config)
    {
        string parentName;
        try
        {
            using var parent = Process.GetProcessById(parentId);
            parentName = parent.ProcessName;
        }
        catch
        {
            return false;
        }

        // 仅系统服务宿主默认放行（不含 explorer / userinit / winlogon）
        string lower = parentName.ToLowerInvariant();
        if (lower is "svchost" or "services" or "taskhostw")
            return true;

        // 用户配置的白名单
        foreach (string pattern in config.TrustedParents)
        {
            if (WildcardMatch(pattern, parentName))
                return true;
        }

        return false;
    }

    /// <summary>通配符匹配（* 匹配任意字符），忽略大小写。</summary>
    private static bool WildcardMatch(string pattern, string target)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(target))
            return false;

        if (!pattern.Contains('*'))
            return target.Equals(pattern, StringComparison.OrdinalIgnoreCase);

        try
        {
            string regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$";

            // 必须设置 MatchTimeout：恶意模式（如 *a*a*a*a*b）会导致灾难性回溯，
            // 拖住服务线程。100ms 足够正常匹配，超时视为不匹配。
            return System.Text.RegularExpressions.Regex.IsMatch(
                target, regex,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string GetAppKey(ProtectedApp rule)
        => Path.GetFileNameWithoutExtension(rule.FileName).ToLowerInvariant();

    private static ProtectedApp? FindRule(AppLockConfig config, string appKey)
        => config.ProtectedApps.FirstOrDefault(a =>
            string.Equals(GetAppKey(a), appKey, StringComparison.OrdinalIgnoreCase));

    private bool IsDailyLimitExceeded(string appKey, DateTimeOffset now)
    {
        var rule = FindRule(_config, appKey);
        if (rule == null || rule.DailyUsageLimitMinutes <= 0)
            return false;

        bool active = _approvedPids.Values.Any(a =>
            string.Equals(a.AppKey, appKey, StringComparison.OrdinalIgnoreCase));
        return _dailyUsage.UpdateAndCheck(
            appKey, active, now, rule.DailyUsageLimitMinutes);
    }

    private void UpdateDailyUsage(AppLockConfig config)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var rule in config.ProtectedApps.Where(a =>
                     a.Enabled && a.DailyUsageLimitMinutes > 0))
        {
            string appKey = GetAppKey(rule);
            bool active = _approvedPids.Values.Any(a =>
                string.Equals(a.AppKey, appKey, StringComparison.OrdinalIgnoreCase));

            bool limitReached = _dailyUsage.UpdateAndCheck(
                appKey, active, now, rule.DailyUsageLimitMinutes);

            if (!limitReached) continue;

            var pids = _approvedPids
                .Where(a => string.Equals(a.Value.AppKey, appKey, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Key)
                .ToList();

            foreach (int pid in pids)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                    _logger.LogInformation(
                        "应用 {App} 达到每日使用时长上限，已终止进程 {Pid}。",
                        appKey, pid);
                }
                catch { }
            }

            if (config.AuditLoggingEnabled)
                AuditLog.Write("USAGE_LIMIT", appKey, "达到每日使用时长上限");
        }
    }

    private void HandleMatchedProcess(Process p, ProtectedApp rule, string? filePath)
    {
        string appKey = Path.GetFileNameWithoutExtension(rule.FileName).ToLowerInvariant();

        // 取配置快照，避免热重载过程中读到不一致状态
        var config = _config;

        if (rule.DailyUsageLimitMinutes > 0 &&
            _dailyUsage.UpdateAndCheck(
                appKey,
                _approvedPids.Values.Any(a =>
                    string.Equals(a.AppKey, appKey, StringComparison.OrdinalIgnoreCase)),
                DateTimeOffset.UtcNow,
                rule.DailyUsageLimitMinutes))
        {
            TryKill(p, appKey, "达到每日使用时长上限");
            if (config.AuditLoggingEnabled)
                AuditLog.Write("USAGE_LIMIT", appKey, "达到每日使用时长上限");
            return;
        }

        // 已临时解锁
        if (_unlockCache.TryGetValue(appKey, out var expiry) && DateTimeOffset.UtcNow < expiry)
        {
            ApproveProcess(p, appKey);
            return;
        }

        // 全局解锁
        if (config.TempUnlockGlobal &&
            _unlockCache.TryGetValue("*", out var globalExpiry) &&
            DateTimeOffset.UtcNow < globalExpiry)
        {
            ApproveProcess(p, appKey);
            return;
        }

        // 规则是在该进程启动之后才添加的：不追溯已运行的实例。
        // 否则用户把正在使用的应用加入保护列表时，会立即被整树杀掉（表现为应用突然退出）。
        // 重启该应用后按正常流程拦截。
        if (StartedBeforeRule(p, rule))
        {
            ApproveProcess(p, appKey);
            _logger.LogInformation("{App} 已在保护规则添加前运行，本次放行（重启后生效）。", appKey);
            return;
        }

        // 时段不放宽启动限制：命中时段仍需首次密码验证，
        // 验证后由 HandleUnlockAsync 把有效期延长到时段结束（见上方的解锁缓存判定）。

        // 已有提示在等待输入 → 直接杀掉，避免重复弹窗
        lock (_promptLock)
        {
            if (_activePrompts.TryGetValue(appKey, out var promptExpiry))
            {
                if (DateTimeOffset.UtcNow < promptExpiry)
                {
                    TryKill(p, appKey, "重复启动，已有密码框等待输入");
                    return;
                }
                _activePrompts.TryRemove(appKey, out _);
            }
        }

        string targetPath = filePath ?? rule.ExecutablePath;
        TryKill(p, appKey, $"命中保护规则：{rule.DisplayName}");

        if (config.AuditLoggingEnabled)
            AuditLog.Write("BLOCKED", appKey, $"路径：{targetPath}");

        TriggerPasswordPrompt(appKey, targetPath);
    }

    /// <summary>进程是否在保护规则加入之前就已启动（不追溯杀已运行实例）。</summary>
    private static bool StartedBeforeRule(Process p, ProtectedApp rule)
    {
        try
        {
            if (rule.AddedAt == default) return false;
            return p.StartTime < rule.AddedAt.LocalDateTime;
        }
        catch
        {
            // 取不到启动时间（权限不足/进程已退出）时按新进程处理
            return false;
        }
    }

    private void TryKill(Process p, string appKey, string reason)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                _logger.LogInformation("已终止 {App}（PID {Pid}）：{Reason}", appKey, p.Id, reason);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("终止进程 {Pid} 失败：{Message}", p.Id, ex.Message);
        }
    }

    private void TriggerPasswordPrompt(string appKey, string targetPath)
    {
        lock (_promptLock)
        {
            _activePrompts[appKey] = DateTimeOffset.UtcNow.AddMinutes(2);
        }

        _ = Task.Run(async () =>
        {
            string message = IpcMessage.Encode(IpcCommands.Trigger, appKey, targetPath);

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", IpcNames.TriggerPipe, PipeDirection.Out, PipeOptions.Asynchronous);
                    await client.ConnectAsync(1500);

                    using var writer = new StreamWriter(client) { AutoFlush = true };
                    await writer.WriteLineAsync(message);

                    _logger.LogInformation("已通知 UI 弹出密码框：{App}", appKey);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("通知 UI 失败（第 {Attempt} 次）：{Message}", attempt, ex.Message);
                    await Task.Delay(500);
                }
            }

            _logger.LogWarning("无法通知 UI，清除 {App} 的提示状态。", appKey);
            lock (_promptLock) { _activePrompts.TryRemove(appKey, out _); }
        });
    }

    // ───────────────────────── 命令管道（UI → 服务） ─────────────────────────

    private async Task RunCommandPipeAsync(CancellationToken token)
    {
        var security = CreatePipeSecurity();

        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    IpcNames.CommandPipe,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    4096, 4096, security);

                await server.WaitForConnectionAsync(token);

                // 关键：校验客户端身份
                var (trusted, exePath, sessionId, clientPid) =
                    PipeClientValidator.Validate(server.SafePipeHandle.DangerousGetHandle());
                if (!trusted)
                {
                    _logger.LogWarning("拒绝不可信的管道客户端：{Path}", exePath);
                    if (_config.AuditLoggingEnabled)
                        AuditLog.Write("IPC_REJECTED", "-", $"不可信客户端：{exePath}");
                    server.Dispose();
                    continue;
                }

                // 所有权转移给处理任务：不能在循环内 using，
                // 否则下一轮迭代会提前 Dispose，导致客户端收到 Pipe is broken。
                var ownedServer = server;
                server = null;
                _ = Task.Run(() => HandleCommandAsync(ownedServer, clientPid, sessionId), token);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _logger.LogError(ex, "命令管道异常。");
                try { await Task.Delay(1000, token); } catch { break; }
            }
        }
    }

    private async Task HandleCommandAsync(
        NamedPipeServerStream server, uint clientPid, string clientSessionId)
    {
        try
        {
            using (server)
            using (var reader = new StreamReader(server))
            using (var writer = new StreamWriter(server) { AutoFlush = true })
            {
                string? raw = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(raw)) return;

                var (command, args) = IpcMessage.Decode(raw);
                _logger.LogInformation("收到 IPC 命令：{Command}", command);

                switch (command)
                {
                    case IpcCommands.Unlock:
                        await HandleUnlockAsync(writer, args);
                        break;

                    case IpcCommands.Cancel:
                        if (args.Length >= 1)
                        {
                            lock (_promptLock) { _activePrompts.TryRemove(args[0], out _); }
                            _logger.LogInformation("用户取消解锁：{App}", args[0]);
                        }
                        break;

                    case IpcCommands.VerifyPassword:
                        // 仅校验密码，不写入解锁缓存。
                        // 用于退出 UI 等敏感操作前的身份确认。
                        await HandleVerifyPasswordAsync(writer, args);
                        break;

                    case IpcCommands.AuthorizeSettings:
                        await HandleAuthorizeSettingsAsync(
                            writer, args, clientPid, clientSessionId);
                        break;

                    case IpcCommands.GetConfig:
                        // UI 以普通权限运行，无法直接读 ProgramData（ACL 限制），
                        // 因此通过 IPC 由服务（SYSTEM）代为读取并返回。
                        await HandleGetConfigAsync(writer);
                        break;

                    case IpcCommands.GetLogs:
                        // 同上：审计日志位于 ProgramData，普通权限读不到。
                        await HandleGetLogsAsync(writer, args);
                        break;

                    case IpcCommands.RequestPrompt:
                        // Launcher（IFEO 预启动）请求认证。
                        // 返回语义：
                        //   SUCCESS  → 已解锁，Launcher 应直接启动目标
                        //   PENDING  → 已触发弹窗，Launcher 应退出等待 UI 启动
                        if (args.Length >= 2)
                        {
                            string appKey = args[0].Trim().ToLowerInvariant();
                            string targetPath = args[1];

                            // 关键：先查解锁缓存（时段内验证过也在其中，其有效期已延续到时段结束）。
                            // 命中则直接放行，否则 IFEO 会陷入「弹窗→认证→启动→再弹窗」死循环。
                            if (IsUnlocked(appKey))
                            {
                                _logger.LogInformation("Launcher 请求认证：{App} 已解锁，直接放行。", appKey);
                                await writer.WriteLineAsync(IpcResponses.Success);
                            }
                            else
                            {
                                _logger.LogInformation("Launcher 请求认证：{App}，触发弹窗。", appKey);
                                TriggerPasswordPrompt(appKey, targetPath);
                                await writer.WriteLineAsync(IpcResponses.Pending);
                            }
                        }
                        else
                        {
                            await writer.WriteLineAsync(IpcResponses.Error);
                        }
                        break;

                    case IpcCommands.SetPassword:
                        await HandleSetPasswordAsync(
                            writer, args, isUninstall: false, clientPid, clientSessionId);
                        break;

                    case IpcCommands.SetUninstallPassword:
                        await HandleSetPasswordAsync(
                            writer, args, isUninstall: true, clientPid, clientSessionId);
                        break;

                    case IpcCommands.SetExitPassword:
                        await HandleSetExitPasswordAsync(writer, args);
                        break;

                    case IpcCommands.SetRecoveryCode:
                        await HandleSetRecoveryCodeAsync(
                            writer, args, clientPid, clientSessionId);
                        break;

                    case IpcCommands.ClearRecoveryCode:
                        await HandleClearRecoveryCodeAsync(
                            writer, args, clientPid, clientSessionId);
                        break;

                    case IpcCommands.RecoverPassword:
                        await HandleRecoverPasswordAsync(writer, args);
                        break;

                    case IpcCommands.SetIfeo:
                        // IFEO 需写 HKLM，必须由服务（SYSTEM）执行
                        await HandleSetIfeoAsync(writer, args, clientPid, clientSessionId);
                        break;

                    case IpcCommands.UninstallService:
                        // 卸载密码由服务端校验
                        await HandleUninstallServiceAsync(
                            writer, args, clientPid, clientSessionId);
                        break;

                    case IpcCommands.LaunchTarget:
                        // 由服务（SYSTEM）启动目标，可摘除/恢复 IFEO Debugger。
                        // UI 与 Launcher 均为普通权限，无法写 HKLM。
                        await HandleLaunchTargetAsync(writer, args);
                        break;

                    case IpcCommands.UiStandby:
                    {
                        // args[0] = "1" 或空：用户主动退出，暂停自动拉起
                        // args[0] = "0"：UI 已启动，恢复自动拉起
                        bool standby = args.Length == 0 || args[0] != "0";
                        _uiStandby = standby;
                        _logger.LogInformation(standby
                            ? "UI 主动退出，暂停自动拉起。"
                            : "UI 已启动，恢复自动拉起。");
                        break;
                    }
                }
            }
        }
        catch (IOException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理命令失败。");
        }
    }

    /// <summary>返回当前配置的 JSON（供普通权限的 UI 读取）。</summary>
    private async Task HandleGetConfigAsync(StreamWriter writer)
    {
        try
        {
            // 返回内存中的当前配置（已解密敏感字段），
            // 但**不返回密码哈希**，避免明文哈希经管道外泄。
            var config = _config;
            var safe = new AppLockConfig
            {
                Version = config.Version,
                PasswordHash = null,               // 不返回哈希
                PasswordConfigured = config.HasPassword,
                TempUnlockMinutes = config.TempUnlockMinutes,
                TempUnlockGlobal = config.TempUnlockGlobal,
                MaxFailedAttempts = config.MaxFailedAttempts,
                LockoutSeconds = config.LockoutSeconds,
                PollingIntervalMs = config.PollingIntervalMs,
                ProtectionEnabled = config.ProtectionEnabled,
                AuditLoggingEnabled = config.AuditLoggingEnabled,
                // 复制应用列表（IconSource 已标记 JsonIgnore，不会序列化）
                ProtectedApps = config.ProtectedApps.Select(a => new ProtectedApp
                {
                    Id = a.Id,
                    DisplayName = a.DisplayName,
                    ExecutablePath = a.ExecutablePath,
                    FileName = a.FileName,
                    Sha256 = a.Sha256,
                    Publisher = a.Publisher,
                    OriginalFileName = a.OriginalFileName,
                    Group = a.Group,
                    DailyUsageLimitMinutes = a.DailyUsageLimitMinutes,
                    Enabled = a.Enabled,
                    ScheduleMode = a.ScheduleMode,
                    AllowedWindows = a.AllowedWindows.Select(w => w.Clone()).ToList(),
                    AddedAt = a.AddedAt
                }).ToList(),
                AllowedWindows = config.AllowedWindows.Select(w => w.Clone()).ToList(),
                TrustedParents = config.TrustedParents.ToList(),   // 深拷贝，避免 UI 侧修改污染服务端内存配置
                UninstallPasswordHash = null,      // 不返回哈希
                UninstallPasswordConfigured = config.HasUninstallPassword,
                ExitPasswordHash = null,           // 不返回哈希
                ExitPasswordConfigured = config.HasExitPassword,
                RecoveryCodeHash = null,           // 不返回哈希
                RecoveryCodeConfigured = config.HasRecoveryCode,
                IfeoEnabled = config.IfeoEnabled,
                UseSecureDesktop = config.UseSecureDesktop,
                HideTrayIcon = config.HideTrayIcon
            };

            // 注意：必须用单行 JSON（WriteIndented=false），
            // 因为管道协议按行（ReadLine）传输，多行 JSON 会被截断。
            var singleLineOptions = new JsonSerializerOptions(ConfigStore.JsonOptions)
            {
                WriteIndented = false
            };
            string json = JsonSerializer.Serialize(safe, singleLineOptions);
            await writer.WriteLineAsync(json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取配置失败。");
            try { await writer.WriteLineAsync(IpcResponses.Error); } catch { }
        }
    }

    /// <summary>
    /// 返回最近的审计日志（JSON 数组，单行）。
    /// UI 是普通权限，读不到 ProgramData\AppLock\audit.log，必须由服务代读。
    /// args[0] = 条数（可选，默认 300，上限 2000）
    /// </summary>
    private async Task HandleGetLogsAsync(StreamWriter writer, string[] args)
    {
        try
        {
            int count = 300;
            if (args.Length >= 1 && int.TryParse(args[0], out int requested))
                count = Math.Clamp(requested, 1, 2000);

            var entries = AuditLog.ReadRecent(count);

            var singleLineOptions = new JsonSerializerOptions(ConfigStore.JsonOptions)
            {
                WriteIndented = false
            };
            string json = JsonSerializer.Serialize(entries, singleLineOptions);
            await writer.WriteLineAsync(json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取审计日志失败。");
            try { await writer.WriteLineAsync(IpcResponses.Error); } catch { }
        }
    }

    /// <summary>
    /// 仅校验主密码，不产生解锁状态。
    /// 用于退出 UI 等敏感操作前的身份确认。
    /// args[0] = base64(密码明文)
    /// 响应：SUCCESS / INVALID / LOCKED_OUT|秒数 / ERROR
    /// </summary>
    private async Task HandleVerifyPasswordAsync(StreamWriter writer, string[] args)
    {
        if (args.Length < 1)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string password = IpcMessage.DecodePassword(args[0]);

        var config = _config;
        var throttle = _throttle;

        // 与解锁共用同一套失败锁定，避免绕过冷却期暴力猜测
        if (throttle.IsLockedOut)
        {
            int remaining = throttle.RemainingLockoutSeconds;
            if (config.AuditLoggingEnabled)
                AuditLog.Write("LOCKED_OUT", "-", $"校验密码处于冷却期，剩余 {remaining}s");
            await writer.WriteLineAsync($"{IpcResponses.LockedOut}|{remaining}");
            return;
        }

        if (!config.HasPassword)
        {
            // 未设置密码时，敏感操作无需验证
            Interlocked.Exchange(ref _lastPasswordVerifyTicks, DateTime.UtcNow.Ticks);
            await writer.WriteLineAsync(IpcResponses.Success);
            return;
        }

        // 优先校验独立退出密码；未设置时回退为主密码
        string? targetHash = config.HasExitPassword ? config.ExitPasswordHash : config.PasswordHash;

        if (!PasswordHasher.Verify(password, targetHash))
        {
            int lockout = throttle.RecordFailure();
            int failedCount = throttle.FailedCount;

            if (config.AuditLoggingEnabled)
                AuditLog.Write("INVALID_PASSWORD", "-", $"校验密码失败，连续 {failedCount} 次");

            await writer.WriteLineAsync(lockout > 0
                ? $"{IpcResponses.LockedOut}|{lockout}"
                : IpcResponses.Invalid);
            return;
        }

        throttle.RecordSuccess();

        // 供 UI 守护判断「用户主动退出」：退出流程必经此校验
        Interlocked.Exchange(ref _lastPasswordVerifyTicks, DateTime.UtcNow.Ticks);

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>验证主密码并签发绑定到当前 UI 进程的设置修改令牌。</summary>
    private async Task HandleAuthorizeSettingsAsync(
        StreamWriter writer, string[] args, uint clientPid, string clientSessionId)
    {
        if (args.Length < 1)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string password = IpcMessage.DecodePassword(args[0]);
        var config = _config;
        var throttle = _throttle;

        if (throttle.IsLockedOut)
        {
            int remaining = throttle.RemainingLockoutSeconds;
            await writer.WriteLineAsync($"{IpcResponses.LockedOut}|{remaining}");
            return;
        }

        // 未设置主密码时保护本身尚未生效，允许修改设置。
        if (!config.HasPassword)
        {
            await writer.WriteLineAsync(
                $"{IpcResponses.Success}|{_settingsAuth.Issue(clientPid, clientSessionId)}");
            return;
        }

        if (!PasswordHasher.Verify(password, config.PasswordHash))
        {
            int lockout = throttle.RecordFailure();
            int failedCount = throttle.FailedCount;

            if (config.AuditLoggingEnabled)
                AuditLog.Write("SETTINGS_AUTH_DENIED", "-", $"设置授权失败，连续 {failedCount} 次");

            await writer.WriteLineAsync(lockout > 0
                ? $"{IpcResponses.LockedOut}|{lockout}"
                : IpcResponses.Invalid);
            return;
        }

        throttle.RecordSuccess();
        string token = _settingsAuth.Issue(clientPid, clientSessionId);

        if (config.AuditLoggingEnabled)
            AuditLog.Write("SETTINGS_AUTH", "-", "设置修改授权成功");

        await writer.WriteLineAsync($"{IpcResponses.Success}|{token}");
    }

    private bool IsSettingsAuthorized(
        string? token, uint clientPid, string clientSessionId)
    {
        // 首次设置密码前没有可保护的凭据，此时允许 UI 完成初始化。
        if (!_config.HasPassword) return true;
        return _settingsAuth.Validate(token, clientPid, clientSessionId);
    }

    /// <summary>判断应用是否处于解锁状态（含全局解锁）。</summary>
    private bool IsUnlocked(string appKey)
    {
        var now = DateTimeOffset.UtcNow;

        if (_unlockCache.TryGetValue(appKey, out var expiry) && now < expiry)
            return true;

        if (_config.TempUnlockGlobal &&
            _unlockCache.TryGetValue("*", out var globalExpiry) && now < globalExpiry)
            return true;

        return false;
    }

    /// <summary>
    /// 设置主密码或卸载密码。
    /// args[0] = base64(新哈希)，args[1] = base64(旧密码明文，用于验证；首次设置时为空)
    /// </summary>
    private async Task HandleSetPasswordAsync(
        StreamWriter writer, string[] args, bool isUninstall,
        uint clientPid, string clientSessionId)
    {
        if (isUninstall)
        {
            if (args.Length < 3)
            {
                await writer.WriteLineAsync(IpcResponses.Error);
                return;
            }

            if (!IsSettingsAuthorized(args[0], clientPid, clientSessionId))
            {
                await writer.WriteLineAsync(IpcResponses.Unauthorized);
                return;
            }

            args = args[1..];
        }

        if (args.Length < 1)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string newHash = IpcMessage.DecodePassword(args[0]);
        string oldPassword = args.Length >= 2 ? IpcMessage.DecodePassword(args[1]) : string.Empty;

        if (string.IsNullOrWhiteSpace(newHash))
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        var config = _config;
        string? existingHash = isUninstall ? config.UninstallPasswordHash : config.PasswordHash;

        // 已有密码时，必须验证旧密码（防止他人直接改密）
        if (!string.IsNullOrEmpty(existingHash))
        {
            if (!PasswordHasher.Verify(oldPassword, existingHash))
            {
                _logger.LogWarning("修改{Kind}密码失败：旧密码不正确。", isUninstall ? "卸载" : "主");
                if (config.AuditLoggingEnabled)
                    AuditLog.Write("PASSWORD_CHANGE_DENIED", "-", isUninstall ? "卸载密码" : "主密码");
                await writer.WriteLineAsync(IpcResponses.Invalid);
                return;
            }
        }

        // 构造新配置（保留其他字段）
        var updated = new AppLockConfig
        {
            Version = config.Version,
            PasswordHash = isUninstall ? config.PasswordHash : newHash,
            PasswordConfigured = isUninstall ? config.PasswordConfigured : true,
            TempUnlockMinutes = config.TempUnlockMinutes,
            TempUnlockGlobal = config.TempUnlockGlobal,
            MaxFailedAttempts = config.MaxFailedAttempts,
            LockoutSeconds = config.LockoutSeconds,
            PollingIntervalMs = config.PollingIntervalMs,
            ProtectionEnabled = config.ProtectionEnabled,
            AuditLoggingEnabled = config.AuditLoggingEnabled,
            ProtectedApps = config.ProtectedApps.ToList(),   // 深拷贝，避免与旧配置共享引用
            AllowedWindows = config.AllowedWindows.ToList(),
            TrustedParents = config.TrustedParents.ToList(),
            UninstallPasswordHash = isUninstall ? newHash : config.UninstallPasswordHash,
            UninstallPasswordConfigured = isUninstall ? true : config.UninstallPasswordConfigured,
            ExitPasswordHash = config.ExitPasswordHash,
            ExitPasswordConfigured = config.ExitPasswordConfigured,
            RecoveryCodeHash = config.RecoveryCodeHash,
            RecoveryCodeConfigured = config.RecoveryCodeConfigured,
            IfeoEnabled = config.IfeoEnabled,
            UseSecureDesktop = config.UseSecureDesktop,
            HideTrayIcon = config.HideTrayIcon
        };

        ConfigStore.Save(updated);
        _config = updated;

        // 主密码变更后解锁状态失效（需要重新验证）；已运行的应用不受影响
        if (!isUninstall)
        {
            ClearUnlockState();
            _settingsAuth.RevokeAll();
        }

        _logger.LogInformation("{Kind}密码已更新。", isUninstall ? "卸载" : "主");
        if (updated.AuditLoggingEnabled)
            AuditLog.Write("PASSWORD_CHANGED", "-", isUninstall ? "卸载密码" : "主密码");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>设置主密码恢复码；恢复码哈希由 UI 生成，明文不会传入服务端。</summary>
    private async Task HandleSetRecoveryCodeAsync(
        StreamWriter writer, string[] args, uint clientPid, string clientSessionId)
    {
        if (args.Length < 2)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        if (!IsSettingsAuthorized(args[0], clientPid, clientSessionId))
        {
            await writer.WriteLineAsync(IpcResponses.Unauthorized);
            return;
        }

        string recoveryHash = IpcMessage.DecodePassword(args[1]);
        if (string.IsNullOrWhiteSpace(recoveryHash))
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        var updated = CloneConfig(_config);
        updated.RecoveryCodeHash = recoveryHash;
        updated.RecoveryCodeConfigured = true;
        ConfigStore.Save(updated);
        _config = updated;

        if (updated.AuditLoggingEnabled)
            AuditLog.Write("RECOVERY_CODE_SET", "-", "主密码恢复码已更新");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>清除主密码恢复码。</summary>
    private async Task HandleClearRecoveryCodeAsync(
        StreamWriter writer, string[] args, uint clientPid, string clientSessionId)
    {
        if (args.Length < 1 ||
            !IsSettingsAuthorized(args[0], clientPid, clientSessionId))
        {
            await writer.WriteLineAsync(IpcResponses.Unauthorized);
            return;
        }

        var updated = CloneConfig(_config);
        updated.RecoveryCodeHash = null;
        updated.RecoveryCodeConfigured = false;
        ConfigStore.Save(updated);
        _config = updated;

        if (updated.AuditLoggingEnabled)
            AuditLog.Write("RECOVERY_CODE_CLEARED", "-", "主密码恢复码已清除");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>使用一次性恢复码重置主密码。成功后恢复码立即失效。</summary>
    private async Task HandleRecoverPasswordAsync(StreamWriter writer, string[] args)
    {
        if (args.Length < 2)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        var config = _config;
        var throttle = _throttle;

        if (throttle.IsLockedOut)
        {
            await writer.WriteLineAsync(
                $"{IpcResponses.LockedOut}|{throttle.RemainingLockoutSeconds}");
            return;
        }

        if (!config.HasRecoveryCode)
        {
            await writer.WriteLineAsync(IpcResponses.Invalid);
            return;
        }

        string recoveryCode = IpcMessage.DecodePassword(args[0]);
        string newHash = IpcMessage.DecodePassword(args[1]);

        if (string.IsNullOrWhiteSpace(newHash) ||
            !PasswordHasher.Verify(recoveryCode, config.RecoveryCodeHash))
        {
            int lockout = throttle.RecordFailure();
            if (config.AuditLoggingEnabled)
                AuditLog.Write("RECOVERY_CODE_DENIED", "-", "恢复码校验失败");

            await writer.WriteLineAsync(lockout > 0
                ? $"{IpcResponses.LockedOut}|{lockout}"
                : IpcResponses.Invalid);
            return;
        }

        var updated = CloneConfig(config);
        updated.PasswordHash = newHash;
        updated.PasswordConfigured = true;
        updated.RecoveryCodeHash = null;
        updated.RecoveryCodeConfigured = false;
        ConfigStore.Save(updated);
        _config = updated;
        _throttle.RecordSuccess();
        ClearUnlockState();

        if (updated.AuditLoggingEnabled)
            AuditLog.Write("PASSWORD_RECOVERED", "-", "使用恢复码重置主密码");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>
    /// 设置或清除独立退出密码。
    /// args[0] = base64(新哈希)，空字符串表示清除（回退为校验主密码）
    /// args[1] = base64(旧密码明文，用于验证)
    ///
    /// 旧密码校验规则：已设退出密码则验退出密码，否则验主密码。
    /// </summary>
    private async Task HandleSetExitPasswordAsync(StreamWriter writer, string[] args)
    {
        if (args.Length < 1)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string newHash = IpcMessage.DecodePassword(args[0]);
        string oldPassword = args.Length >= 2 ? IpcMessage.DecodePassword(args[1]) : string.Empty;

        var config = _config;

        // 旧密码校验：已设退出密码则验退出密码，否则验主密码
        string? guardHash = config.HasExitPassword ? config.ExitPasswordHash : config.PasswordHash;

        if (!string.IsNullOrEmpty(guardHash))
        {
            if (!PasswordHasher.Verify(oldPassword, guardHash))
            {
                _logger.LogWarning("修改退出密码失败：旧密码不正确。");
                if (config.AuditLoggingEnabled)
                    AuditLog.Write("PASSWORD_CHANGE_DENIED", "-", "退出密码");
                await writer.WriteLineAsync(IpcResponses.Invalid);
                return;
            }
        }

        bool clearing = string.IsNullOrWhiteSpace(newHash);

        var updated = CloneConfig(config);
        updated.ExitPasswordHash = clearing ? null : newHash;
        updated.ExitPasswordConfigured = !clearing;

        ConfigStore.Save(updated);
        _config = updated;

        _logger.LogInformation(clearing ? "独立退出密码已清除（回退为主密码）。" : "退出密码已更新。");
        if (updated.AuditLoggingEnabled)
            AuditLog.Write("PASSWORD_CHANGED", "-", clearing ? "退出密码已清除" : "退出密码");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>
    /// 启用/禁用 IFEO 预启动拦截。
    /// IFEO 需写 HKLM，UI（普通权限）无权限，必须由服务（SYSTEM）执行。
    /// args[0] = settings token，args[1] = "1" 启用 / "0" 禁用
    /// </summary>
    private async Task HandleSetIfeoAsync(
        StreamWriter writer, string[] args, uint clientPid, string clientSessionId)
    {
        if (args.Length < 2)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        if (!IsSettingsAuthorized(args[0], clientPid, clientSessionId))
        {
            _logger.LogWarning("拒绝未授权的 IFEO 配置请求。");
            await writer.WriteLineAsync(IpcResponses.Unauthorized);
            return;
        }

        bool enable = args[1] == "1";
        var config = _config;

        // Launcher 路径：优先服务同目录，其次 Program Files
        string launcherPath = Path.Combine(
            Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty,
            "AppLock.Launcher.exe");

        if (enable && !File.Exists(launcherPath))
        {
            _logger.LogWarning("IFEO 启用失败：找不到 Launcher：{Path}", launcherPath);
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        // 只处理「启用」的应用：停用的应用不应注册 IFEO
        var exeNames = config.ProtectedApps
            .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.FileName))
            .Select(a => a.FileName)
            .ToList();

        // 启用 IFEO 但没有任何「启用」的应用时，注册必然为 0 个。
        // 直接返回错误，避免 UI 提示「已为 0 个应用注册」却把开关置为开启。
        if (enable && exeNames.Count == 0)
        {
            _logger.LogWarning("IFEO 启用失败：没有已启用的受保护应用。");
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        try
        {
            if (enable)
            {
                var (registered, _) = IfeoManager.SyncAll(exeNames, launcherPath);
                _logger.LogInformation("IFEO 已为 {Count} 个应用注册。", registered);

                // 一个都没注册成功（如注册表访问被拒），视为失败
                if (registered == 0)
                {
                    _logger.LogWarning("IFEO 注册失败：0 个应用注册成功。");
                    await writer.WriteLineAsync(IpcResponses.Error);
                    return;
                }
            }
            else
            {
                // 关闭 IFEO 时必须清理**全部** AppLock 注册项，而不只是当前启用的应用。
                // 已停用应用可能残留旧注册（历史版本或手工操作留下），
                // 只遍历 exeNames 会把这些项留在注册表里，导致「已关闭 IFEO 仍被拦截」。
                var (_, removed) = IfeoManager.SyncAll(Array.Empty<string>(), launcherPath);
                _logger.LogInformation("IFEO 已取消所有注册（清理 {Removed} 项）。", removed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IFEO 操作失败。");
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        // 只有真正成功后才更新配置
        var updated = CloneConfig(config);
        updated.IfeoEnabled = enable;
        ConfigStore.Save(updated);
        _config = updated;

        if (config.AuditLoggingEnabled)
            AuditLog.Write("IFEO_CHANGED", "-", enable ? "已启用" : "已禁用");

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    /// <summary>
    /// 卸载服务。卸载密码由服务端校验（UI 无权限直接 sc delete）。
    /// args[0] = settings token，args[1] = base64(卸载密码明文)
    /// </summary>
    private async Task HandleUninstallServiceAsync(
        StreamWriter writer, string[] args, uint clientPid, string clientSessionId)
    {
        if (args.Length < 2)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        var config = _config;

        if (!IsSettingsAuthorized(args[0], clientPid, clientSessionId))
        {
            _logger.LogWarning("卸载请求被拒绝：设置授权无效。");
            if (config.AuditLoggingEnabled)
                AuditLog.Write("UNINSTALL_DENIED", "-", "设置授权无效");
            await writer.WriteLineAsync(IpcResponses.Unauthorized);
            return;
        }

        // 若设置了卸载密码，必须验证
        if (config.HasUninstallPassword)
        {
            string password = IpcMessage.DecodePassword(args[1]);

            if (!PasswordHasher.Verify(password, config.UninstallPasswordHash))
            {
                _logger.LogWarning("卸载请求被拒绝：卸载密码不正确。");
                if (config.AuditLoggingEnabled)
                    AuditLog.Write("UNINSTALL_DENIED", "-", "卸载密码不正确");
                await writer.WriteLineAsync(IpcResponses.Invalid);
                return;
            }
        }

        _logger.LogInformation("卸载校验通过，准备卸载服务。");
        if (config.AuditLoggingEnabled)
            AuditLog.Write("UNINSTALL_APPROVED", "-", "卸载校验通过");

        await writer.WriteLineAsync(IpcResponses.Success);

        // 关键：不能在服务进程内直接调用 ServiceInstaller.Uninstall()。
        // 它会执行 `sc stop AppLock`，而当前进程**就是** AppLock 服务，
        // 停止自己会导致后续 `sc delete` 永远执行不到，服务残留无法删除。
        //
        // 正确做法：启动一个独立的、脱离服务生命周期的进程来执行卸载。
        // 用 cmd.exe 延迟 2 秒后依次执行 stop + delete，此时本进程已退出。
        _ = Task.Run(() =>
        {
            try
            {
                string script =
                    $"timeout /t 2 /nobreak >nul & " +
                    $"sc.exe stop {ServiceInstaller.ServiceName} >nul 2>&1 & " +
                    $"timeout /t 2 /nobreak >nul & " +
                    $"sc.exe delete {ServiceInstaller.ServiceName}";

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c {script}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };

                System.Diagnostics.Process.Start(psi);
                _logger.LogInformation("已启动独立卸载进程（延迟执行 stop + delete）。");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "启动卸载进程失败。");
            }
        });
    }

    /// <summary>
    /// 启动目标应用。由服务（SYSTEM）执行：
    ///   1. 若启用 IFEO，临时摘除 Debugger 值（SYSTEM 有 HKLM 写权限）
    ///   2. 用 CreateProcessAsUser 在用户会话启动（避免 Session 0 隔离）
    ///   3. 恢复 Debugger 值
    /// args[0] = targetPath
    /// </summary>
    private async Task HandleLaunchTargetAsync(StreamWriter writer, string[] args)
    {
        if (args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string targetPath = args[0];
        if (!File.Exists(targetPath))
        {
            _logger.LogWarning("启动失败：目标不存在 {Path}", targetPath);
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string exeName = Path.GetFileName(targetPath);
        string? savedDebugger = null;
        bool ifeoRemoved = false;

        try
        {
            // 1. 若启用 IFEO，临时摘除 Debugger（服务是 SYSTEM，有 HKLM 写权限）
            if (_config.IfeoEnabled)
            {
                savedDebugger = IfeoManager.GetDebugger(exeName);
                if (savedDebugger != null)
                {
                    ifeoRemoved = IfeoManager.Unregister(exeName);
                    _logger.LogInformation("已临时摘除 IFEO：{Exe}", exeName);
                }
            }

            // 2. 在用户会话启动
            var result = UserSessionLauncher.Launch(targetPath);

            // 目标程序要求提升权限（清单 requireAdministrator / highestAvailable / autoElevate）：
            // CreateProcessAsUser 用普通用户令牌必然返回 740，只能让 Windows 走 UAC。
            // 由 Launcher 在用户会话里调用 ShellExecuteEx("runas")，服务等待其退出。
            if (!result.Success && result.ElevationRequired)
            {
                _logger.LogInformation(
                    "目标需要管理员权限（错误码 740），改走 UAC 提权：{Path}", targetPath);

                string helperPath = Path.Combine(
                    Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                    "AppLock.Launcher.exe");

                result = UserSessionLauncher.LaunchElevatedViaShell(
                    targetPath, helperPath, TimeSpan.FromSeconds(120));
            }

            if (result.Success)
            {
                _logger.LogInformation("已在用户会话启动：{Path}", targetPath);
                if (_config.AuditLoggingEnabled)
                    AuditLog.Write("LAUNCHED", Path.GetFileNameWithoutExtension(exeName), targetPath);
                await writer.WriteLineAsync(IpcResponses.Success);
            }
            else
            {
                _logger.LogError("启动失败：{Error}", result.Error);
                if (_config.AuditLoggingEnabled)
                    AuditLog.Write("LAUNCH_FAILED", Path.GetFileNameWithoutExtension(exeName), result.Error);
                await writer.WriteLineAsync(IpcResponses.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动目标异常。");
            try { await writer.WriteLineAsync(IpcResponses.Error); } catch { }
        }
        finally
        {
            // 3. 恢复 IFEO Debugger
            if (ifeoRemoved && savedDebugger != null)
            {
                try
                {
                    // Register 返回 false 表示恢复失败（路径失效/注册表被拒）。
                    // 必须区分记录：静默失败会让该应用永久失去零闪烁拦截，
                    // 表现为「下次启动先闪一下窗口再被杀」。
                    if (IfeoManager.Register(exeName, savedDebugger))
                    {
                        _logger.LogInformation("已恢复 IFEO：{Exe}", exeName);
                    }
                    else
                    {
                        _logger.LogError("恢复 IFEO 失败：{Exe}（Debugger={Debugger}）", exeName, savedDebugger);
                        if (_config.AuditLoggingEnabled)
                            AuditLog.Write("IFEO_RESTORE_FAIL", Path.GetFileNameWithoutExtension(exeName), savedDebugger);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "恢复 IFEO 失败：{Exe}", exeName);
                }
            }
        }
    }

    /// <summary>克隆配置（用于修改后保存，避免直接改 _config 引用）。</summary>
    private static AppLockConfig CloneConfig(AppLockConfig source) => new()
    {
        Version = source.Version,
        PasswordHash = source.PasswordHash,
        PasswordConfigured = source.PasswordConfigured,
        TempUnlockMinutes = source.TempUnlockMinutes,
        TempUnlockGlobal = source.TempUnlockGlobal,
        MaxFailedAttempts = source.MaxFailedAttempts,
        LockoutSeconds = source.LockoutSeconds,
        PollingIntervalMs = source.PollingIntervalMs,
        ProtectionEnabled = source.ProtectionEnabled,
        AuditLoggingEnabled = source.AuditLoggingEnabled,
        ProtectedApps = source.ProtectedApps.ToList(),   // 深拷贝，避免与旧配置共享引用
        AllowedWindows = source.AllowedWindows.ToList(),
        TrustedParents = source.TrustedParents.ToList(),
        UninstallPasswordHash = source.UninstallPasswordHash,
        UninstallPasswordConfigured = source.UninstallPasswordConfigured,
        ExitPasswordHash = source.ExitPasswordHash,
        ExitPasswordConfigured = source.ExitPasswordConfigured,
        RecoveryCodeHash = source.RecoveryCodeHash,
        RecoveryCodeConfigured = source.RecoveryCodeConfigured,
        IfeoEnabled = source.IfeoEnabled,
        UseSecureDesktop = source.UseSecureDesktop,
        HideTrayIcon = source.HideTrayIcon
    };

    private async Task HandleUnlockAsync(StreamWriter writer, string[] args)
    {
        if (args.Length < 2)
        {
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        string appKey = args[0].Trim().ToLowerInvariant();
        string password = IpcMessage.DecodePassword(args[1]);

        // 取快照，避免执行过程中配置/策略被替换导致状态不一致
        var config = _config;
        var throttle = _throttle;

        // 冷却检查
        if (throttle.IsLockedOut)
        {
            int remaining = throttle.RemainingLockoutSeconds;
            _logger.LogWarning("密码尝试处于冷却期，剩余 {Seconds} 秒。", remaining);
            if (config.AuditLoggingEnabled)
                AuditLog.Write("LOCKED_OUT", appKey, $"冷却中，剩余 {remaining}s");
            await writer.WriteLineAsync($"{IpcResponses.LockedOut}|{remaining}");
            return;
        }

        if (!config.HasPassword)
        {
            _logger.LogWarning("尚未设置密码，拒绝解锁请求。");
            await writer.WriteLineAsync(IpcResponses.Error);
            return;
        }

        if (!PasswordHasher.Verify(password, config.PasswordHash))
        {
            int lockout = throttle.RecordFailure();
            int failedCount = throttle.FailedCount;
            _logger.LogWarning("密码错误（{App}），连续失败 {Count} 次。", appKey, failedCount);

            if (config.AuditLoggingEnabled)
                AuditLog.Write("INVALID_PASSWORD", appKey, $"连续失败 {failedCount} 次");

            if (lockout > 0)
            {
                _logger.LogWarning("触发冷却 {Seconds} 秒。", lockout);
                await writer.WriteLineAsync($"{IpcResponses.LockedOut}|{lockout}");
            }
            else
            {
                await writer.WriteLineAsync(IpcResponses.Invalid);
            }
            return;
        }

        // 验证成功
        throttle.RecordSuccess();

        var dailyRule = FindRule(config, appKey);
        if (dailyRule?.DailyUsageLimitMinutes > 0 &&
            _dailyUsage.UpdateAndCheck(
                appKey, active: false, DateTimeOffset.UtcNow,
                dailyRule.DailyUsageLimitMinutes))
        {
            if (config.AuditLoggingEnabled)
                AuditLog.Write("USAGE_LIMIT", appKey, "密码正确，但当日使用时长已用完");
            await writer.WriteLineAsync(IpcResponses.LimitReached);
            return;
        }

        // 临时解锁时长：命中验证时段则延续到时段结束（时段内只需验证一次），
        // 否则按配置的分钟数。判定必须在服务端，客户端判定可被绕过。
        var (until, fromWindow) = ScheduleEvaluator.ResolveUnlockExpiry(config, appKey, DateTime.Now);

        string detail = fromWindow
            ? $"时段内验证，有效期至 {until:MM-dd HH:mm}"
            : $"有效期 {Math.Max(1, config.TempUnlockMinutes)} 分钟"
              + (config.TempUnlockGlobal ? "（全局生效）" : "（仅此应用）");

        if (config.TempUnlockGlobal)
            _unlockCache["*"] = until;
        else
            _unlockCache[appKey] = until;

        lock (_promptLock) { _activePrompts.TryRemove(appKey, out _); }

        _logger.LogInformation("解锁成功：{App}，{Detail}。", appKey, detail);
        if (config.AuditLoggingEnabled)
            AuditLog.Write("UNLOCK", appKey, detail);

        await writer.WriteLineAsync(IpcResponses.Success);
    }

    // ───────────────────────── 配置管道（Manager → 服务） ─────────────────────────

    private async Task RunConfigPipeAsync(CancellationToken token)
    {
        var security = CreatePipeSecurity();

        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    IpcNames.ConfigPipe,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    65536, 65536, security);

                await server.WaitForConnectionAsync(token);

                var (trusted, exePath, sessionId, clientPid) =
                    PipeClientValidator.Validate(server.SafePipeHandle.DangerousGetHandle());
                if (!trusted)
                {
                    _logger.LogWarning("拒绝不可信的配置客户端：{Path}", exePath);
                    server.Dispose();
                    continue;
                }

                // 所有权转移给处理任务，避免循环内 using 提前释放
                var ownedServer = server;
                server = null;
                _ = Task.Run(() => HandleConfigUpdateAsync(
                    ownedServer, clientPid, sessionId), token);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _logger.LogError(ex, "配置管道异常。");
                try { await Task.Delay(1000, token); } catch { break; }
            }
        }
    }

    private async Task HandleConfigUpdateAsync(
        NamedPipeServerStream server, uint clientPid, string clientSessionId)
    {
        try
        {
            using (server)
            using (var reader = new StreamReader(server))
            using (var writer = new StreamWriter(server) { AutoFlush = true })
            {
                string? raw = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(raw)) return;

                var (command, args) = IpcMessage.Decode(raw);
                if (command != IpcCommands.UpdateConfig || args.Length < 2)
                {
                    await writer.WriteLineAsync(IpcResponses.Error);
                    return;
                }

                if (!IsSettingsAuthorized(args[0], clientPid, clientSessionId))
                {
                    _logger.LogWarning("拒绝未授权的配置更新请求。");
                    if (_config.AuditLoggingEnabled)
                        AuditLog.Write("CONFIG_UPDATE_DENIED", "-", "设置授权无效");
                    await writer.WriteLineAsync(IpcResponses.Unauthorized);
                    return;
                }

                string json = string.Join('|', args.Skip(1));
                var newConfig = JsonSerializer.Deserialize<AppLockConfig>(json, ConfigStore.JsonOptions);

                if (newConfig == null)
                {
                    await writer.WriteLineAsync(IpcResponses.Error);
                    return;
                }

                // 关键：密码字段为「服务独有」，UPDATE_CONFIG 永不覆盖。
                // UI 通过 GET_CONFIG 拿到的配置里 PasswordHash 恒为 null，
                // 若直接落盘会把主密码抹掉，导致所有应用永久无法解锁。
                // 密码只能通过 SET_PASSWORD / SET_UNINSTALL_PASSWORD 专用命令修改。
                var current = _config;
                newConfig.PasswordHash = current.PasswordHash;
                newConfig.PasswordConfigured = current.PasswordConfigured;
                newConfig.ExitPasswordHash = current.ExitPasswordHash;
                newConfig.ExitPasswordConfigured = current.ExitPasswordConfigured;
                newConfig.RecoveryCodeHash = current.RecoveryCodeHash;
                newConfig.RecoveryCodeConfigured = current.RecoveryCodeConfigured;
                newConfig.UninstallPasswordHash = current.UninstallPasswordHash;
                newConfig.UninstallPasswordConfigured = current.UninstallPasswordConfigured;

                ConfigStore.Save(newConfig);
                _config = newConfig;

                // 配置变更不影响已验证的解锁状态：清空会让正在运行的应用
                // 在下一轮轮询中被当成新进程杀掉（表现为应用突然退出）。

                // 应用列表可能变化：若已启用 IFEO，立即补齐/清理注册项
                SyncIfeoIfEnabled();

                _logger.LogInformation("配置已通过 IPC 更新（密码字段保持不变）。");
                if (_config.AuditLoggingEnabled)
                    AuditLog.Write("CONFIG_UPDATE", "-", $"保护 {newConfig.ProtectedApps.Count} 个应用");

                await writer.WriteLineAsync(IpcResponses.Success);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "配置更新失败。");
        }
    }

    // ───────────────────────── 管道安全 ─────────────────────────

    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();

        // 拒绝网络访问
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));

        // 允许交互式用户（后续由 PipeClientValidator 做二次校验）
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        // SYSTEM 完全控制
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return security;
    }
}
