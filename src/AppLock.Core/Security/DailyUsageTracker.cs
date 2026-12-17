namespace AppLock.Core.Security;

/// <summary>
/// 进程运行时长计数器。状态只存内存，按本地日期自动重置。
/// </summary>
public sealed class DailyUsageTracker
{
    private sealed class State
    {
        public DateOnly Date { get; set; }
        public TimeSpan Used { get; set; }
        public DateTimeOffset? ActiveSince { get; set; }
    }

    private readonly Dictionary<string, State> _states =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>
    /// 更新运行状态并返回是否已达到当日限制。
    /// </summary>
    public bool UpdateAndCheck(
        string appKey, bool active, DateTimeOffset now, int limitMinutes)
    {
        if (string.IsNullOrWhiteSpace(appKey) || limitMinutes <= 0)
            return false;

        lock (_lock)
        {
            DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
            if (!_states.TryGetValue(appKey, out var state))
            {
                state = new State { Date = today };
                _states[appKey] = state;
            }

            if (state.Date != today)
            {
                state.Date = today;
                state.Used = TimeSpan.Zero;
                state.ActiveSince = null;
            }

            TimeSpan limit = TimeSpan.FromMinutes(limitMinutes);
            if (state.Used >= limit)
            {
                state.Used = limit;
                state.ActiveSince = null;
                return true;
            }

            if (active)
            {
                if (state.ActiveSince is { } activeSince)
                    state.Used += now - activeSince;
                state.ActiveSince = now;
            }
            else if (state.ActiveSince is { } activeSince)
            {
                state.Used += now - activeSince;
                state.ActiveSince = null;
            }

            if (state.Used >= limit)
            {
                state.Used = limit;
                state.ActiveSince = null;
                return true;
            }

            return false;
        }
    }

    public TimeSpan GetUsed(string appKey, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(appKey, out var state))
                return TimeSpan.Zero;

            if (state.Date != DateOnly.FromDateTime(now.LocalDateTime))
                return TimeSpan.Zero;

            return state.ActiveSince is { } activeSince
                ? state.Used + (now - activeSince)
                : state.Used;
        }
    }

    public void Reset() => _states.Clear();
}
