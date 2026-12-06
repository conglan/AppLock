using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace AppLock.Core.Apps;

/// <summary>
/// 文件 SHA-256 哈希缓存。
/// 以「路径 + 最后写入时间 + 文件大小」为键，避免每次扫描都全量哈希。
/// 文件被替换（mtime/size 变化）时自动失效。
/// </summary>
public static class FileHashCache
{
    private sealed record Entry(string Key, string Hash);

    private static readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>缓存条目上限，防止长期运行内存无限增长。</summary>
    private const int MaxEntries = 2000;

    /// <summary>获取文件哈希（大写十六进制）。失败返回 null。</summary>
    public static string? GetHash(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return null;

            string key = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";

            if (_cache.TryGetValue(filePath, out var cached) && cached.Key == key)
                return cached.Hash;

            string hash = ComputeSha256(filePath);

            // 超过上限时清空（简单策略，避免复杂 LRU）
            if (_cache.Count >= MaxEntries) _cache.Clear();

            _cache[filePath] = new Entry(key, hash);
            return hash;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>比较文件哈希是否与期望值一致（忽略大小写）。</summary>
    public static bool MatchesHash(string filePath, string expectedHash)
    {
        if (string.IsNullOrWhiteSpace(expectedHash)) return false;

        string? actual = GetHash(filePath);
        return actual != null && actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>清理缓存（配置变更时调用）。</summary>
    public static void Clear() => _cache.Clear();

    private static string ComputeSha256(string filePath)
    {
        using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            81920, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}
