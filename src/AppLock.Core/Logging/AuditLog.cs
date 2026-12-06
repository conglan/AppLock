using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AppLock.Core.Logging;

/// <summary>审计日志条目。</summary>
public sealed class AuditEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Event { get; set; } = string.Empty;
    public string AppKey { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

/// <summary>
/// 审计日志。写入 ProgramData\AppLock\audit.log（JSON Lines，每行一条）。
/// 超过 2MB 时自动轮转。
/// </summary>
public static class AuditLog
{
    private const long MaxSizeBytes = 2 * 1024 * 1024;
    private static readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AppLock", "audit.log");

    /// <summary>最近一次写入失败的原因（null 表示上次写入成功）。</summary>
    public static string? LastError { get; private set; }

    /// <summary>累计写入失败次数。</summary>
    public static long FailureCount => Interlocked.Read(ref _failureCount);

    private static long _failureCount;

    public static void Write(string @event, string appKey, string detail)
    {
        try
        {
            lock (_lock)
            {
                string dir = Path.GetDirectoryName(LogPath)!;
                Directory.CreateDirectory(dir);

                RotateIfNeeded();

                var entry = new AuditEntry { Event = @event, AppKey = appKey, Detail = detail };
                File.AppendAllText(LogPath, JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine);

                LastError = null;
            }
        }
        catch (Exception ex)
        {
            // 日志失败不应影响主流程，但必须可观测：
            // 记录失败原因与计数，供 UI 展示；同时尝试写入 Windows 事件日志作为兜底。
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            Interlocked.Increment(ref _failureCount);

            TryWriteEventLog(@event, appKey, detail, ex);
        }
    }

    /// <summary>文件日志失败时，降级写入 Windows 应用程序事件日志。</summary>
    private static void TryWriteEventLog(string @event, string appKey, string detail, Exception ex)
    {
        try
        {
            const string source = "AppLock";
            const string logName = "Application";

            if (!System.Diagnostics.EventLog.SourceExists(source))
            {
                // 创建事件源需要管理员权限；失败则静默跳过
                System.Diagnostics.EventLog.CreateEventSource(source, logName);
            }

            using var eventLog = new System.Diagnostics.EventLog(logName) { Source = source };
            eventLog.WriteEntry(
                $"审计日志写入失败：{ex.Message}\n事件={@event} 应用={appKey} 详情={detail}",
                System.Diagnostics.EventLogEntryType.Warning);
        }
        catch
        {
            // 事件日志也不可用（无权限），只能依赖 LastError / FailureCount
        }
    }

    /// <summary>读取最近 N 条日志（倒序）。</summary>
    public static IReadOnlyList<AuditEntry> ReadRecent(int count = 200)
    {
        try
        {
            if (!File.Exists(LogPath)) return Array.Empty<AuditEntry>();

            var lines = File.ReadAllLines(LogPath);
            var result = new List<AuditEntry>(Math.Min(count, lines.Length));

            for (int i = lines.Length - 1; i >= 0 && result.Count < count; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<AuditEntry>(lines[i], JsonOptions);
                    if (entry != null) result.Add(entry);
                }
                catch
                {
                    // 跳过损坏行
                }
            }

            return result;
        }
        catch
        {
            return Array.Empty<AuditEntry>();
        }
    }

    private static void RotateIfNeeded()
    {
        var info = new FileInfo(LogPath);
        if (!info.Exists || info.Length < MaxSizeBytes) return;

        string backup = LogPath + ".1";
        if (File.Exists(backup)) File.Delete(backup);
        File.Move(LogPath, backup);
    }
}
