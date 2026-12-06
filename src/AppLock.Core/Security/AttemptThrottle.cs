namespace AppLock.Core.Security;

/// <summary>
/// 密码尝试失败锁定策略。状态仅存于内存，服务重启即清零（防篡改）。
/// 线程安全。
/// </summary>
public sealed class AttemptThrottle
{
    private readonly object _lock = new();
    private readonly int _maxAttempts;
    private readonly int _baseLockoutSeconds;

    private int _failedCount;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    public AttemptThrottle(int maxAttempts = 5, int baseLockoutSeconds = 60)
    {
        _maxAttempts = Math.Max(1, maxAttempts);
        _baseLockoutSeconds = Math.Max(1, baseLockoutSeconds);
    }

    /// <summary>失败阈值（连续失败多少次进入冷却）。</summary>
    public int MaxAttempts => _maxAttempts;

    /// <summary>基础冷却秒数。</summary>
    public int BaseLockoutSeconds => _baseLockoutSeconds;

    /// <summary>当前是否处于冷却期。</summary>
    public bool IsLockedOut
    {
        get
        {
            lock (_lock)
            {
                return DateTimeOffset.UtcNow < _lockedUntil;
            }
        }
    }

    /// <summary>剩余冷却秒数（未锁定时为 0）。</summary>
    public int RemainingLockoutSeconds
    {
        get
        {
            lock (_lock)
            {
                var remaining = _lockedUntil - DateTimeOffset.UtcNow;
                return remaining > TimeSpan.Zero ? (int)Math.Ceiling(remaining.TotalSeconds) : 0;
            }
        }
    }

    /// <summary>当前连续失败次数。</summary>
    public int FailedCount
    {
        get { lock (_lock) return _failedCount; }
    }

    /// <summary>
    /// 记录一次失败。达到阈值后进入冷却，冷却时长按失败轮次指数增长。
    /// 返回本次触发的冷却秒数（未触发则为 0）。
    /// </summary>
    public int RecordFailure()
    {
        lock (_lock)
        {
            _failedCount++;

            if (_failedCount < _maxAttempts)
                return 0;

            // 每满一轮阈值，冷却时长翻倍：60s, 120s, 240s ... 上限 1 小时
            int round = _failedCount / _maxAttempts;
            double seconds = _baseLockoutSeconds * Math.Pow(2, Math.Min(round - 1, 6));
            seconds = Math.Min(seconds, 3600);

            _lockedUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
            return (int)seconds;
        }
    }

    /// <summary>验证成功后重置计数。</summary>
    public void RecordSuccess()
    {
        lock (_lock)
        {
            _failedCount = 0;
            _lockedUntil = DateTimeOffset.MinValue;
        }
    }
}
