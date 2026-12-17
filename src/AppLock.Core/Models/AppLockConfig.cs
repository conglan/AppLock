namespace AppLock.Core.Models;

/// <summary>
/// 全局配置。权威数据保存在 ProgramData\AppLock\config.state 签名信封中，
/// 并生成 config.json / config.sig 兼容镜像。
/// </summary>
public sealed class AppLockConfig
{
    public int Version { get; set; } = 1;

    /// <summary>Argon2id 密码哈希（格式见 PasswordHasher）。</summary>
    public string? PasswordHash { get; set; }

    /// <summary>是否已完成首次密码设置。</summary>
    public bool PasswordConfigured { get; set; }

    /// <summary>临时解锁时长（分钟）。最小 1 分钟。</summary>
    public int TempUnlockMinutes { get; set; } = 10;

    /// <summary>临时解锁是否对所有应用生效（false 则仅对刚解锁的应用）。</summary>
    public bool TempUnlockGlobal { get; set; } = true;

    /// <summary>连续失败多少次后进入冷却。</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>基础冷却时长（秒），后续按轮次指数增长。</summary>
    public int LockoutSeconds { get; set; } = 60;

    /// <summary>进程扫描间隔（毫秒）。</summary>
    public int PollingIntervalMs { get; set; } = 300;

    /// <summary>总开关：关闭后所有保护暂停。</summary>
    public bool ProtectionEnabled { get; set; } = true;

    /// <summary>是否写入审计日志。</summary>
    public bool AuditLoggingEnabled { get; set; } = true;

    /// <summary>受保护应用列表。</summary>
    public List<ProtectedApp> ProtectedApps { get; set; } = new();

    /// <summary>
    /// 全局免密放行时段（如工作日 09:00-18:00 直接放行）。
    /// 为空表示未启用；判定在服务端完成。
    /// </summary>
    public List<TimeWindow> AllowedWindows { get; set; } = new();

    /// <summary>受信任的父进程名（小写，支持 * 通配）。</summary>
    public List<string> TrustedParents { get; set; } = new();

    /// <summary>卸载密码哈希（Argon2id）。为空表示未设置，卸载无需密码。</summary>
    public string? UninstallPasswordHash { get; set; }

    /// <summary>
    /// 退出密码哈希（Argon2id）。
    /// 为空表示未设置独立退出密码，退出 AppLock 时回退为校验主密码。
    /// </summary>
    public string? ExitPasswordHash { get; set; }

    /// <summary>主密码恢复码哈希。可选，成功恢复后立即清除。</summary>
    public string? RecoveryCodeHash { get; set; }

    /// <summary>是否已设置恢复码。</summary>
    public bool RecoveryCodeConfigured { get; set; }

    /// <summary>
    /// 是否已设置独立退出密码。
    /// UI 通过 GET_CONFIG 拿不到哈希（服务端置 null），因此必须读此标志位。
    /// </summary>
    public bool ExitPasswordConfigured { get; set; }

    /// <summary>
    /// 是否已设置卸载密码。
    /// 注意：UI 通过 GET_CONFIG 拿不到哈希（服务端置 null），
    /// 因此 UI 必须读这个标志位，而不是从 UninstallPasswordHash 推导。
    /// </summary>
    public bool UninstallPasswordConfigured { get; set; }

    /// <summary>是否启用 IFEO 预启动拦截（需管理员权限注册）。</summary>
    public bool IfeoEnabled { get; set; }

    /// <summary>
    /// 是否在安全桌面上显示密码框（防截图/输入模拟）。
    /// 默认关闭：安全桌面会接管整个屏幕，在远程桌面/多显示器/部分显卡驱动下行为不可预测，
    /// 异常时可能导致黑屏。普通全屏遮罩已能防住绝大多数场景，需要时再手动开启。
    /// </summary>
    public bool UseSecureDesktop { get; set; } = false;

    /// <summary>
    /// 是否隐藏托盘图标。
    ///
    /// 用途：防止他人通过托盘菜单发现并操作 AppLock。
    /// 隐藏后：
    ///   · 托盘图标不显示，右键菜单不可用
    ///   · 仍可通过开始菜单/桌面快捷方式打开设置
    ///   · 密码框功能完全不受影响（由后台监听触发）
    ///
    /// 注意：隐藏托盘后「退出」入口也随之消失，只能通过任务管理器结束进程。
    /// </summary>
    public bool HideTrayIcon { get; set; } = false;

    /// <summary>
    /// 是否已设置过主密码。
    /// 注意：UI 通过 GET_CONFIG 拿不到哈希（服务端置 null），
    /// 因此 UI 必须读 PasswordConfigured，而不是从 PasswordHash 推导。
    /// 本属性仅供服务端进程内部使用。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPassword => !string.IsNullOrEmpty(PasswordHash);

    /// <summary>是否已设置卸载密码（服务端内部使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasUninstallPassword => !string.IsNullOrEmpty(UninstallPasswordHash);

    /// <summary>是否已设置独立退出密码（服务端内部使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasExitPassword => !string.IsNullOrEmpty(ExitPasswordHash);

    /// <summary>是否已设置恢复码（服务端内部使用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRecoveryCode => !string.IsNullOrEmpty(RecoveryCodeHash);
}
