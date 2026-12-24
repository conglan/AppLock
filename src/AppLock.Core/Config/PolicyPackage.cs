using System.Globalization;
using AppLock.Core.Models;

namespace AppLock.Core.Config;

/// <summary>策略导入方式。</summary>
public enum PolicyImportMode
{
    Merge = 0,
    Replace = 1
}

/// <summary>
/// 可导入导出的策略包。只包含非敏感策略，不包含任何密码哈希或解锁状态。
/// </summary>
public sealed class PolicyPackage
{
    public const int CurrentFormatVersion = 1;
    public const string ProductName = "AppLock";

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Product { get; set; } = ProductName;
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
    public string? ExportedFrom { get; set; }
    public PolicySettings Settings { get; set; } = new();
    public List<ProtectedApp> ProtectedApps { get; set; } = new();
    public List<TimeWindow> AllowedWindows { get; set; } = new();
    public List<string> TrustedParents { get; set; } = new();

    public static PolicyPackage FromConfig(
        AppLockConfig config, IEnumerable<ProtectedApp>? apps = null)
    {
        IEnumerable<ProtectedApp>? rawApps = apps ?? config.ProtectedApps;
        var sourceApps = (rawApps ?? Enumerable.Empty<ProtectedApp>())
            .Where(a => a != null)
            .Select(a => a.Clone())
            .ToList();

        return new PolicyPackage
    {
        FormatVersion = CurrentFormatVersion,
        Product = ProductName,
        ExportedAt = DateTimeOffset.Now,
        ExportedFrom = Environment.MachineName,
        Settings = new PolicySettings
        {
            TempUnlockMinutes = config.TempUnlockMinutes,
            TempUnlockGlobal = config.TempUnlockGlobal,
            MaxFailedAttempts = config.MaxFailedAttempts,
            LockoutSeconds = config.LockoutSeconds,
            PollingIntervalMs = config.PollingIntervalMs,
            ProtectionEnabled = config.ProtectionEnabled,
            AuditLoggingEnabled = config.AuditLoggingEnabled,
            IfeoEnabled = config.IfeoEnabled,
            UseSecureDesktop = config.UseSecureDesktop,
            HideTrayIcon = config.HideTrayIcon
        },
        ProtectedApps = sourceApps,
        AllowedWindows = (config.AllowedWindows ?? new List<TimeWindow>())
            .Where(w => w != null)
            .Select(w => w.Clone())
            .ToList(),
        TrustedParents = (config.TrustedParents ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
    };
    }

    /// <summary>校验策略包。错误信息面向用户可读。</summary>
    public bool TryValidate(out string error)
    {
        error = string.Empty;

        if (FormatVersion != CurrentFormatVersion)
            return Fail($"不支持策略格式版本：{FormatVersion}", out error);

        if (!string.Equals(Product, ProductName, StringComparison.Ordinal))
            return Fail("不是 AppLock 策略包。", out error);

        if (Settings == null)
            return Fail("策略包缺少设置。", out error);

        if (ProtectedApps == null || AllowedWindows == null || TrustedParents == null)
            return Fail("策略包内容不完整。", out error);

        if (ProtectedApps.Count > 5000)
            return Fail("受保护应用数量超过上限。", out error);

        if (AllowedWindows.Count > 2000)
            return Fail("全局时段数量超过上限。", out error);

        if (TrustedParents.Count > 1000)
            return Fail("受信任父进程数量超过上限。", out error);

        if (Settings.TempUnlockMinutes is < 1 or > 1440 ||
            Settings.MaxFailedAttempts is < 1 or > 20 ||
            Settings.LockoutSeconds is < 10 or > 3600 ||
            Settings.PollingIntervalMs is < 50 or > 5000)
        {
            return Fail("策略包中的数值设置超出允许范围。", out error);
        }

        foreach (var app in ProtectedApps)
        {
            if (app == null)
                return Fail("受保护应用列表包含空条目。", out error);

            if (app.RuleType == RuleType.Folder)
            {
                // 目录规则：FileName 是目录名，不要求 .exe 后缀
                if (string.IsNullOrWhiteSpace(app.FileName) ||
                    app.FileName.Length > 260 ||
                    app.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    return Fail($"无效的目录名称：{app.FileName}", out error);
                }

                if (string.IsNullOrWhiteSpace(app.ExecutablePath) ||
                    app.ExecutablePath.Length > 1024)
                {
                    return Fail($"目录路径无效：{app.FileName}", out error);
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(app.FileName) ||
                    app.FileName.Length > 260 ||
                    !app.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    app.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    return Fail($"无效的应用文件名：{app.FileName}", out error);
                }
            }

            if ((app.DisplayName?.Length ?? 0) > 200 ||
                (app.ExecutablePath?.Length ?? 0) > 1024)
            {
                return Fail($"应用信息过长：{app.FileName}", out error);
            }

            if ((app.Group?.Length ?? 0) > 100 ||
                (app.Group?.Contains('\r') ?? false) ||
                (app.Group?.Contains('\n') ?? false))
            {
                return Fail($"应用分组名称无效：{app.FileName}", out error);
            }

            if (app.DailyUsageLimitMinutes is < 0 or > 1440)
                return Fail($"每日使用时长上限无效：{app.FileName}", out error);

            if (!IsValidSha256(app.Sha256))
                return Fail($"应用哈希格式无效：{app.FileName}", out error);

            if (!ValidateWindows(app.AllowedWindows, out error))
                return false;
        }

        if (!ValidateWindows(AllowedWindows, out error))
            return false;

        if (TrustedParents.Any(p =>
                string.IsNullOrWhiteSpace(p) ||
                p.Length > 200 ||
                p.Contains('\r') ||
                p.Contains('\n')))
        {
            return Fail("受信任父进程列表包含无效条目。", out error);
        }

        if ((ExportedFrom?.Length ?? 0) > 260)
            return Fail("导出机器名称过长。", out error);

        return true;
    }

    /// <summary>将策略应用到目标配置，调用方负责保留密码字段并原子保存。</summary>
    public void ApplyTo(AppLockConfig target, PolicyImportMode mode)
    {
        target.TempUnlockMinutes = Settings.TempUnlockMinutes;
        target.TempUnlockGlobal = Settings.TempUnlockGlobal;
        target.MaxFailedAttempts = Settings.MaxFailedAttempts;
        target.LockoutSeconds = Settings.LockoutSeconds;
        target.PollingIntervalMs = Settings.PollingIntervalMs;
        target.ProtectionEnabled = Settings.ProtectionEnabled;
        target.AuditLoggingEnabled = Settings.AuditLoggingEnabled;
        target.IfeoEnabled = Settings.IfeoEnabled;
        target.UseSecureDesktop = Settings.UseSecureDesktop;
        target.HideTrayIcon = Settings.HideTrayIcon;

        target.ProtectedApps = mode == PolicyImportMode.Replace
            ? CloneApps(ProtectedApps)
            : MergeApps(target.ProtectedApps, ProtectedApps);

        target.AllowedWindows = mode == PolicyImportMode.Replace
            ? AllowedWindows.Select(w => w.Clone()).ToList()
            : MergeWindows(target.AllowedWindows, AllowedWindows);

        target.TrustedParents = mode == PolicyImportMode.Replace
            ? TrustedParents.ToList()
            : MergeStrings(target.TrustedParents, TrustedParents);
    }

    private static List<ProtectedApp> CloneApps(IEnumerable<ProtectedApp> apps)
    {
        var result = apps.Select(a => a.Clone()).ToList();
        EnsureUniqueIds(result);
        return result;
    }

    private static List<ProtectedApp> MergeApps(
        IEnumerable<ProtectedApp>? existing, IEnumerable<ProtectedApp> incoming)
    {
        var result = (existing ?? Array.Empty<ProtectedApp>())
            .Where(a => a != null)
            .Select(a => a.Clone())
            .ToList();

        foreach (var source in incoming)
        {
            var app = source.Clone();
            int index = result.FindIndex(a =>
                (!string.IsNullOrWhiteSpace(app.Id) &&
                 string.Equals(a.Id, app.Id, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(a.FileName, app.FileName, StringComparison.OrdinalIgnoreCase));

            if (index >= 0) result[index] = app;
            else result.Add(app);
        }

        EnsureUniqueIds(result);
        return result;
    }

    private static void EnsureUniqueIds(List<ProtectedApp> apps)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (string.IsNullOrWhiteSpace(app.Id) || !ids.Add(app.Id))
            {
                app.Id = Guid.NewGuid().ToString("N");
                ids.Add(app.Id);
            }
        }
    }

    private static List<TimeWindow> MergeWindows(
        IEnumerable<TimeWindow>? existing, IEnumerable<TimeWindow> incoming)
    {
        var result = (existing ?? Array.Empty<TimeWindow>())
            .Where(w => w != null)
            .Select(w => w.Clone())
            .ToList();
        var keys = result.Select(WindowKey).ToHashSet(StringComparer.Ordinal);

        foreach (var window in incoming)
        {
            string key = WindowKey(window);
            if (keys.Add(key)) result.Add(window.Clone());
        }

        return result;
    }

    private static List<string> MergeStrings(
        IEnumerable<string>? existing, IEnumerable<string> incoming)
    {
        var result = (existing ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        var keys = result.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string value in incoming)
        {
            if (keys.Add(value)) result.Add(value);
        }

        return result;
    }

    private static string WindowKey(TimeWindow window)
        => string.Join(',', window.Days.OrderBy(d => d)) + "|" + window.Start + "|" + window.End;

    private static bool ValidateWindows(List<TimeWindow>? windows, out string error)
    {
        error = string.Empty;
        if (windows == null)
            return Fail("时段列表为空或格式错误。", out error);

        foreach (var window in windows)
        {
            if (window == null)
                return Fail("时段列表包含空条目。", out error);

            if (window.Days == null || window.Days.Count == 0 ||
                window.Days.Any(d => !Enum.IsDefined(typeof(DayOfWeek), d)))
            {
                return Fail("时段包含无效星期。", out error);
            }

            if (!IsValidTime(window.Start, out _) || !IsValidTime(window.End, out _))
                return Fail("时段必须使用 HH:mm 格式。", out error);
        }

        return true;
    }

    private static bool IsValidTime(string? value, out int minutes)
    {
        minutes = 0;
        if (!DateTime.TryParseExact(
                value, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            return false;

        minutes = parsed.Hour * 60 + parsed.Minute;
        return true;
    }

    private static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        return value.Length == 64 && value.All(Uri.IsHexDigit);
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }
}

/// <summary>策略包中的非敏感全局设置。</summary>
public sealed class PolicySettings
{
    public int TempUnlockMinutes { get; set; } = 10;
    public bool TempUnlockGlobal { get; set; } = true;
    public int MaxFailedAttempts { get; set; } = 5;
    public int LockoutSeconds { get; set; } = 60;
    public int PollingIntervalMs { get; set; } = 300;
    public bool ProtectionEnabled { get; set; } = true;
    public bool AuditLoggingEnabled { get; set; } = true;
    public bool IfeoEnabled { get; set; }
    public bool UseSecureDesktop { get; set; }
    public bool HideTrayIcon { get; set; }
}
