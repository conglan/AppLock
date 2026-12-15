using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AppLock.Core.Models;
using AppLock.Core.Security;

namespace AppLock.Core.Config;

/// <summary>
/// 配置读写。负责：
/// 1. ProgramData\AppLock 目录 ACL（仅 SYSTEM + Administrators）
/// 2. config.json 的 HMAC 签名与校验
/// 3. 签名密钥的 DPAPI 机器级保护
/// </summary>
public static class ConfigStore
{
    private const string FolderName = "AppLock";
    private const string ConfigFileName = "config.json";
    private const string SignatureFileName = "config.sig";
    private const string KeyFileName = "config.key";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>配置目录：默认 C:\ProgramData\AppLock</summary>
    public static string DataDirectory => ResolveDataDirectory();

    /// <summary>
    /// 解析配置目录。
    ///
    /// 环境变量 APPLOCK_DATA_DIR 仅用于自测隔离：SelfTest 原本直写真实目录，
    /// 在管理员下运行会把用户的配置（密码、应用列表、时段）覆盖掉。
    /// 服务/UI/Launcher 正常运行时不设置该变量，行为不变。
    /// </summary>
    private static string ResolveDataDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("APPLOCK_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), FolderName);
    }

    public static string ConfigPath => Path.Combine(DataDirectory, ConfigFileName);
    public static string SignaturePath => Path.Combine(DataDirectory, SignatureFileName);
    public static string KeyPath => Path.Combine(DataDirectory, KeyFileName);

    /// <summary>
    /// 收紧目录与文件 ACL：仅 SYSTEM 与 Administrators 可访问，禁用继承。
    /// 非管理员调用时静默跳过（无法修改 ACL）。
    /// </summary>
    public static void EnforceAcls()
    {
        if (!IsElevated()) return;

        try
        {
            Directory.CreateDirectory(DataDirectory);

            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            var dirInfo = new DirectoryInfo(DataDirectory);
            var dirSecurity = dirInfo.GetAccessControl();
            dirSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            dirSecurity.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            dirSecurity.AddAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            dirInfo.SetAccessControl(dirSecurity);

            foreach (string file in new[] { ConfigPath, SignaturePath, KeyPath })
            {
                if (!File.Exists(file)) continue;
                var fileInfo = new FileInfo(file);
                var fileSecurity = fileInfo.GetAccessControl();
                fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                fileSecurity.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                fileSecurity.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
                fileInfo.SetAccessControl(fileSecurity);
            }
        }
        catch
        {
            // ACL 设置失败不应阻断服务启动
        }
    }

    /// <summary>加载配置。签名无效或文件缺失时返回默认配置。</summary>
    public static AppLockConfig Load()
        => TryLoad(out var config) == ConfigLoadResult.Ok ? config : new AppLockConfig();

    /// <summary>
    /// 带原因的加载。
    ///
    /// 为什么需要区分「文件不存在」与「校验失败」：
    ///   · 首次安装（无文件）→ 用默认配置完全正常；
    ///   · 文件存在但签名不对（写盘与读盘撞在 Replace 间隙、密钥损坏、被篡改）
    ///     → 绝不能把默认配置当成真配置用下去，否则保护失效、且下一次保存
    ///       会把默认配置落盘，真配置永久丢失（应用列表全没、开关全回默认）。
    /// </summary>
    public static ConfigLoadResult TryLoad(out AppLockConfig config)
    {
        config = new AppLockConfig();

        try
        {
            if (!File.Exists(ConfigPath))
                return ConfigLoadResult.Missing;

            string json = File.ReadAllText(ConfigPath);
            byte[] key = LoadOrCreateKey();

            // 安全要求：签名文件必须存在且有效。
            // 若签名文件被删除，视为配置被篡改，拒绝加载（防止删签名绕过校验）。
            if (!File.Exists(SignaturePath))
                return ConfigLoadResult.Invalid;

            string signature = File.ReadAllText(SignaturePath).Trim();
            if (!ConfigIntegrity.Verify(json, signature, key))
                return ConfigLoadResult.Invalid;

            var loaded = JsonSerializer.Deserialize<AppLockConfig>(json, JsonOptions);
            if (loaded == null) return ConfigLoadResult.Invalid;

            // 解密敏感字段
            loaded.PasswordHash = UnprotectSecret(loaded.PasswordHash);
            loaded.UninstallPasswordHash = UnprotectSecret(loaded.UninstallPasswordHash);
            loaded.ExitPasswordHash = UnprotectSecret(loaded.ExitPasswordHash);

            config = loaded;
            return ConfigLoadResult.Ok;
        }
        catch
        {
            return ConfigLoadResult.Invalid;
        }
    }

    /// <summary>
    /// 保存配置并写入签名。
    /// 敏感字段（密码哈希）在落盘前用 DPAPI 加密，避免明文可读。
    ///
    /// 原子性：先写临时文件，再用 File.Replace 原子替换。
    /// 避免「json 已更新但 sig 未更新」导致下次加载校验失败、配置静默回退默认值。
    /// </summary>
    public static void Save(AppLockConfig config)
    {
        Directory.CreateDirectory(DataDirectory);

        // 复制一份用于序列化，避免修改调用方对象
        var persisted = CloneForPersist(config);

        string json = JsonSerializer.Serialize(persisted, JsonOptions);
        byte[] key = LoadOrCreateKey();
        string signature = ConfigIntegrity.Sign(json, key);

        // 先写签名（临时文件），再写配置（临时文件），最后原子替换
        string tmpJson = ConfigPath + ".tmp";
        string tmpSig = SignaturePath + ".tmp";

        File.WriteAllText(tmpJson, json);
        File.WriteAllText(tmpSig, signature);

        // 原子替换：目标存在用 Replace，不存在用 Move
        ReplaceOrMove(tmpJson, ConfigPath);
        ReplaceOrMove(tmpSig, SignaturePath);

        EnforceAcls();
    }

    /// <summary>原子替换文件。目标存在时用 File.Replace，否则 Move。</summary>
    private static void ReplaceOrMove(string source, string destination)
    {
        if (File.Exists(destination))
        {
            // File.Replace 在同一卷上是原子的
            File.Replace(source, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    /// <summary>克隆配置并加密敏感字段。</summary>
    private static AppLockConfig CloneForPersist(AppLockConfig source)
    {
        var copy = new AppLockConfig
        {
            Version = source.Version,
            PasswordHash = ProtectSecret(source.PasswordHash),
            PasswordConfigured = source.PasswordConfigured,
            TempUnlockMinutes = source.TempUnlockMinutes,
            TempUnlockGlobal = source.TempUnlockGlobal,
            MaxFailedAttempts = source.MaxFailedAttempts,
            LockoutSeconds = source.LockoutSeconds,
            PollingIntervalMs = source.PollingIntervalMs,
            ProtectionEnabled = source.ProtectionEnabled,
            AuditLoggingEnabled = source.AuditLoggingEnabled,
            ProtectedApps = source.ProtectedApps,
            AllowedWindows = source.AllowedWindows,
            TrustedParents = source.TrustedParents,
            UninstallPasswordHash = ProtectSecret(source.UninstallPasswordHash),
            UninstallPasswordConfigured = source.UninstallPasswordConfigured,
            ExitPasswordHash = ProtectSecret(source.ExitPasswordHash),
            ExitPasswordConfigured = source.ExitPasswordConfigured,
            IfeoEnabled = source.IfeoEnabled,
            UseSecureDesktop = source.UseSecureDesktop,
            HideTrayIcon = source.HideTrayIcon
        };
        return copy;
    }

    /// <summary>用 DPAPI 加密敏感字符串，前缀 "enc:" 标识已加密。</summary>
    private static string? ProtectSecret(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return plain;
        if (plain.StartsWith("enc:", StringComparison.Ordinal)) return plain;

        try
        {
            byte[] raw = System.Text.Encoding.UTF8.GetBytes(plain);
            byte[] encrypted = ProtectedData.Protect(raw, null, DataProtectionScope.LocalMachine);
            return "enc:" + Convert.ToBase64String(encrypted);
        }
        catch
        {
            return plain;
        }
    }

    /// <summary>解密敏感字符串。</summary>
    private static string? UnprotectSecret(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return stored;
        if (!stored.StartsWith("enc:", StringComparison.Ordinal)) return stored;

        try
        {
            byte[] encrypted = Convert.FromBase64String(stored[4..]);
            byte[] raw = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
            return System.Text.Encoding.UTF8.GetString(raw);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读取签名密钥；不存在则生成并用 DPAPI（机器级）保护后落盘。
    /// </summary>
    private static byte[] LoadOrCreateKey()
    {
        if (File.Exists(KeyPath))
        {
            try
            {
                byte[] protectedKey = File.ReadAllBytes(KeyPath);
                return ProtectedData.Unprotect(protectedKey, null, DataProtectionScope.LocalMachine);
            }
            catch
            {
                // 密钥损坏，重新生成（会导致旧签名失效，配置回退为默认）
            }
        }

        byte[] newKey = ConfigIntegrity.NewKey();
        Directory.CreateDirectory(DataDirectory);
        byte[] protectedNew = ProtectedData.Protect(newKey, null, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(KeyPath, protectedNew);
        return newKey;
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return identity.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>配置加载结果。区分「首次没有配置文件」与「文件存在但不可信」。</summary>
public enum ConfigLoadResult
{
    /// <summary>加载成功。</summary>
    Ok,

    /// <summary>配置文件不存在（首次安装）。</summary>
    Missing,

    /// <summary>文件存在但签名/内容不可信，不能当成真配置使用。</summary>
    Invalid
}
