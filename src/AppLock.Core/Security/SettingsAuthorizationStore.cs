using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AppLock.Core.Security;

/// <summary>
/// 设置修改授权。密码验证成功后签发短期令牌，并绑定到客户端进程和会话。
/// </summary>
public sealed class SettingsAuthorizationStore
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _lifetime;
    private readonly TimeProvider _timeProvider;

    public SettingsAuthorizationStore(
        TimeSpan? lifetime = null,
        TimeProvider? timeProvider = null)
    {
        _lifetime = lifetime ?? DefaultLifetime;
        if (_lifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lifetime));

        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>签发绑定到指定进程与会话的令牌。</summary>
    public string Issue(uint processId, string sessionId)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string token = Convert.ToBase64String(bytes);
        DateTimeOffset expiresAt = _timeProvider.GetUtcNow() + _lifetime;

        _entries[token] = new Entry(processId, sessionId ?? string.Empty, expiresAt);
        RemoveExpired();
        return token;
    }

    /// <summary>校验令牌；有效时滑动续期。</summary>
    public bool Validate(string? token, uint processId, string sessionId)
    {
        if (string.IsNullOrEmpty(token)) return false;
        if (!_entries.TryGetValue(token, out var entry)) return false;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (entry.ExpiresAt <= now)
        {
            _entries.TryRemove(token, out _);
            return false;
        }

        if (entry.ProcessId != processId ||
            !string.Equals(entry.SessionId, sessionId ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        _entries[token] = entry with { ExpiresAt = now + _lifetime };
        return true;
    }

    /// <summary>撤销全部令牌，例如主密码变更或服务重启后。</summary>
    public void RevokeAll() => _entries.Clear();

    private void RemoveExpired()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now)
                _entries.TryRemove(pair.Key, out _);
        }
    }

    private sealed record Entry(uint ProcessId, string SessionId, DateTimeOffset ExpiresAt);
}
