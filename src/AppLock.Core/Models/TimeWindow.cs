namespace AppLock.Core.Models;

/// <summary>
/// 免密放行时段：命中的星期 + 起止时间。
/// 结束时间早于开始时间时按跨午夜处理（如 22:00-06:00）。
/// </summary>
public sealed class TimeWindow
{
    /// <summary>生效的星期（JSON 中序列化为 Monday / Tuesday …）。</summary>
    public List<DayOfWeek> Days { get; set; } = new();

    /// <summary>开始时间，24 小时制 HH:mm。</summary>
    public string Start { get; set; } = "09:00";

    /// <summary>
    /// 结束时间，24 小时制 HH:mm（不含）。
    /// 与开始时间相同时表示勾选的星期全天放行。
    /// </summary>
    public string End { get; set; } = "18:00";

    public TimeWindow Clone() => new()
    {
        Days = Days?.ToList() ?? new List<DayOfWeek>(),
        Start = Start,
        End = End
    };
}

/// <summary>受保护应用对「放行时段」的策略。</summary>
public enum ScheduleMode
{
    /// <summary>继承全局放行时段。</summary>
    Inherit = 0,

    /// <summary>忽略放行时段，始终需要密码（例外应用，如任务管理器）。</summary>
    Disabled = 1,

    /// <summary>使用应用自己的放行时段。</summary>
    Custom = 2
}
