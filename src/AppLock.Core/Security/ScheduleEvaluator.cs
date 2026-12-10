using AppLock.Core.Models;

namespace AppLock.Core.Security;

/// <summary>
/// 验证时段判定（语义：命中时段时密码只需验证一次，有效期延续到时段结束）。
///
/// 注意：判定必须在服务端执行。UI 与 Launcher 都是普通权限用户进程，
/// 任何在客户端做的放行判断都能被绕过。
///
/// 时间取自本机时钟：改系统时间可绕过，属于管理员级操作，
/// 在「防懂技术但非管理员」的威胁模型之外。
/// </summary>
public static class ScheduleEvaluator
{
    /// <summary>当前本地时间是否落在任一时段内。</summary>
    public static bool IsInWindow(IReadOnlyList<TimeWindow>? windows, DateTime now)
        => TryGetWindowEnd(windows, now, out _);

    /// <summary>
    /// 当前时间若落在某时段内，返回该时段的结束时刻（本地时间，右开边界）。
    /// 多个时段重叠时取最晚的结束时刻，保证「一次验证」覆盖到最后一个时段结束。
    /// </summary>
    public static bool TryGetWindowEnd(IReadOnlyList<TimeWindow>? windows, DateTime now, out DateTime end)
    {
        end = default;
        if (windows == null || windows.Count == 0) return false;

        TimeSpan time = now.TimeOfDay;
        DayOfWeek today = now.DayOfWeek;
        DayOfWeek yesterday = now.AddDays(-1).DayOfWeek;
        DateTime? latest = null;

        foreach (var window in windows)
        {
            if (window?.Days == null || window.Days.Count == 0) continue;
            if (!TryParseTime(window.Start, out TimeSpan start) ||
                !TryParseTime(window.End, out TimeSpan finish)) continue;

            DateTime? candidate = null;

            // 起止相同：勾选的星期全天有效，到次日 00:00 结束
            if (start == finish)
            {
                if (window.Days.Contains(today)) candidate = now.Date.AddDays(1);
            }
            else if (start < finish)
            {
                // 同日窗口，左闭右开
                if (window.Days.Contains(today) && time >= start && time < finish)
                    candidate = now.Date + finish;
            }
            else
            {
                // 跨午夜：当天 [start, 24:00) 与次日 [00:00, finish) 都属于该窗口
                if (window.Days.Contains(today) && time >= start)
                    candidate = now.Date.AddDays(1) + finish;
                else if (window.Days.Contains(yesterday) && time < finish)
                    candidate = now.Date + finish;
            }

            if (candidate is { } value && (latest == null || value > latest))
                latest = value;
        }

        if (latest == null) return false;

        end = latest.Value;
        return true;
    }

    /// <summary>
    /// 计算一次密码验证后的解锁有效期。
    ///
    /// · 命中验证时段 → 延续到时段结束（时段内只需验证一次）；
    /// · 否则 → now + TempUnlockMinutes（最小 1 分钟）。
    ///
    /// 全局解锁只认「全局时段」：它作用于所有应用，若用某个应用的自定义时段
    /// 来延长，会把其它应用一起放大到那个时段结束。
    /// 应用级「禁用时段」不延长。返回 <c>fromWindow</c> 供审计日志描述用。
    /// </summary>
    public static (DateTimeOffset Until, bool FromWindow) ResolveUnlockExpiry(
        AppLockConfig config, string appKey, DateTime now)
    {
        int minutes = Math.Max(1, config.TempUnlockMinutes);
        DateTimeOffset until = new DateTimeOffset(now).AddMinutes(minutes);

        var windows = config.TempUnlockGlobal
            ? config.AllowedWindows
            : GetAppWindows(config, appKey);

        if (TryGetWindowEnd(windows, now, out DateTime end))
        {
            var windowUntil = new DateTimeOffset(end);

            // 时段剩余时间可能比「临时解锁时长」还短，取较晚者，避免缩短。
            if (windowUntil > until) return (windowUntil, true);
        }

        return (until, false);
    }

    /// <summary>按 appKey（文件名去扩展名、忽略大小写）找规则的时段策略。</summary>
    private static IReadOnlyList<TimeWindow>? GetAppWindows(AppLockConfig config, string appKey)
    {
        foreach (var app in config.ProtectedApps)
        {
            if (!string.Equals(
                    Path.GetFileNameWithoutExtension(app.FileName),
                    appKey,
                    StringComparison.OrdinalIgnoreCase)) continue;

            return app.ScheduleMode switch
            {
                ScheduleMode.Disabled => null,
                ScheduleMode.Custom => app.AllowedWindows,
                _ => config.AllowedWindows
            };
        }

        return null;
    }

    /// <summary>解析 HH:mm（也接受 H:mm、HH:mm:ss）。</summary>
    public static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeSpan.TryParse(text.Trim(), out TimeSpan parsed)) return false;
        if (parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1)) return false;

        time = parsed;
        return true;
    }

    /// <summary>生成界面摘要，如「工作日 09:00-18:00；周六 10:00-12:00」。</summary>
    public static string Describe(IReadOnlyList<TimeWindow>? windows)
    {
        if (windows == null || windows.Count == 0) return "未设置";

        return string.Join("；", windows
            .Where(w => w != null)
            .Select(w => $"{DescribeDays(w.Days)} {w.Start}-{w.End}"));
    }

    private static string DescribeDays(List<DayOfWeek>? days)
    {
        if (days == null || days.Count == 0) return "（未选星期）";

        // 按周一…周日排序展示
        var ordered = days.Distinct().OrderBy(d => ((int)d + 6) % 7).ToList();

        if (ordered.Count == 7) return "每天";
        if (ordered.Count == 5 &&
            ordered[0] == DayOfWeek.Monday && ordered[4] == DayOfWeek.Friday)
        {
            return "工作日";
        }
        if (ordered.Count == 2 && ordered[0] == DayOfWeek.Saturday && ordered[1] == DayOfWeek.Sunday)
            return "周末";

        string[] names = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
        return string.Join("、", ordered.Select(d => names[((int)d + 6) % 7]));
    }
}
