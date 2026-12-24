namespace AppLock.Core.Models;

/// <summary>保护规则类型。</summary>
public enum RuleType
{
    /// <summary>单个可执行文件（按文件名 / 哈希 / 原始文件名匹配）。</summary>
    File = 0,

    /// <summary>整个目录（该目录下任意 exe 启动都需验证）。</summary>
    Folder = 1
}

/// <summary>
/// 一个受保护的应用条目。匹配时按 哈希 / 发布者 / 原始文件名 三重校验。
/// </summary>
public sealed class ProtectedApp
{
    /// <summary>稳定唯一标识（GUID，无连字符）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 规则类型：File = 单个 exe；Folder = 整个目录。
    /// 旧配置没有此字段，反序列化后为 File（默认值），保持向后兼容。
    /// </summary>
    public RuleType RuleType { get; set; } = RuleType.File;

    /// <summary>界面显示名称，默认取文件版本信息中的产品名。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 添加时的完整路径。
    /// File 模式为 exe 路径；Folder 模式为目录路径。
    /// </summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// 可执行文件名，如 WeChat.exe。
    /// Folder 模式下为目录名（仅用于显示与去重）。
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>SHA-256 文件哈希（大写十六进制）。</summary>
    public string? Sha256 { get; set; }

    /// <summary>Authenticode 签名主体，如 Tencent Technology。</summary>
    public string? Publisher { get; set; }

    /// <summary>版本信息中的原始文件名，改名后仍可识别。</summary>
    public string? OriginalFileName { get; set; }

    /// <summary>用户自定义分组名称；空字符串表示未分组。</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>每日使用时长上限（分钟）；0 表示不限制。</summary>
    public int DailyUsageLimitMinutes { get; set; }

    /// <summary>是否启用保护。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>列表状态显示文本。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusText => Enabled ? "启用" : "停用";

    /// <summary>列表中的规则类型显示文本。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string RuleTypeText => RuleType == RuleType.Folder ? "文件夹" : "应用";

    /// <summary>列表中的每日上限显示文本。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UsageLimitText =>
        DailyUsageLimitMinutes > 0 ? $"{DailyUsageLimitMinutes} 分钟" : "不限";

    /// <summary>
    /// 「放行时段」策略：默认继承全局；可单独关闭（如任务管理器始终保持要密码）。
    /// </summary>
    public ScheduleMode ScheduleMode { get; set; } = ScheduleMode.Inherit;

    /// <summary>自定义放行时段（ScheduleMode = Custom 时生效）。</summary>
    public List<TimeWindow> AllowedWindows { get; set; } = new();

    /// <summary>添加时间。</summary>
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>界面显示用的图标（不持久化，运行时由 UI 层填充）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public object? IconSource { get; set; }

    public ProtectedApp Clone() => new()
    {
        Id = Id,
        RuleType = RuleType,
        DisplayName = DisplayName,
        ExecutablePath = ExecutablePath,
        FileName = FileName,
        Sha256 = Sha256,
        Publisher = Publisher,
        OriginalFileName = OriginalFileName,
        Group = Group,
        DailyUsageLimitMinutes = DailyUsageLimitMinutes,
        Enabled = Enabled,
        ScheduleMode = ScheduleMode,
        AllowedWindows = AllowedWindows?.Select(w => w.Clone()).ToList() ?? new List<TimeWindow>(),
        AddedAt = AddedAt
    };
}
