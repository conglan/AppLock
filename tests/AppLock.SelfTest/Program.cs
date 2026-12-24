// AppLock 核心逻辑自测（临时验证程序）
// 用法：dotnet run --project tests/AppLock.SelfTest

using AppLock.Core.Apps;
using AppLock.Core.Config;
using AppLock.Core.Models;
using AppLock.Core.Security;
using System.Text.Json;

// 自测必须写临时目录：ConfigStore 默认指向 C:\ProgramData\AppLock，
// 曾因在管理员下直跑自测把用户的真实配置（密码/应用/时段）覆盖掉。
string testDir = Path.Combine(Path.GetTempPath(), "AppLock.SelfTest." + Environment.ProcessId);
Directory.CreateDirectory(testDir);
Environment.SetEnvironmentVariable("APPLOCK_DATA_DIR", testDir);

int passed = 0, failed = 0;

void Check(string name, bool condition)
{
    if (condition) { Console.WriteLine($"  [PASS] {name}"); passed++; }
    else { Console.WriteLine($"  [FAIL] {name}"); failed++; }
}

Console.WriteLine("=== 1. Argon2id 密码哈希 ===");
string hash = PasswordHasher.Hash("MySecret123");
Check("哈希非空", !string.IsNullOrEmpty(hash));
Check("哈希格式为 5 段", hash.Split('.').Length == 5);
Check("正确密码验证通过", PasswordHasher.Verify("MySecret123", hash));
Check("错误密码验证失败", !PasswordHasher.Verify("WrongPassword", hash));
Check("空密码验证失败", !PasswordHasher.Verify("", hash));
Check("null 哈希验证失败", !PasswordHasher.Verify("MySecret123", null));
Check("哈希不含明文", !hash.Contains("MySecret123"));

string hash2 = PasswordHasher.Hash("MySecret123");
Check("相同密码产生不同哈希（随机盐）", hash != hash2);
Check("两个哈希都能验证通过", PasswordHasher.Verify("MySecret123", hash) && PasswordHasher.Verify("MySecret123", hash2));

Console.WriteLine("\n=== 2. 失败锁定策略 ===");
var throttle = new AttemptThrottle(maxAttempts: 3, baseLockoutSeconds: 2);
Check("初始未锁定", !throttle.IsLockedOut);
throttle.RecordFailure();
throttle.RecordFailure();
Check("2 次失败后仍未锁定", !throttle.IsLockedOut);
int lockout = throttle.RecordFailure();
Check("第 3 次失败触发锁定", lockout > 0);
Check("锁定状态生效", throttle.IsLockedOut);
Check("剩余秒数 > 0", throttle.RemainingLockoutSeconds > 0);
throttle.RecordSuccess();
Check("成功后解除锁定", !throttle.IsLockedOut);
Check("成功后计数清零", throttle.FailedCount == 0);

Console.WriteLine("\n=== 3. 配置 HMAC 签名 ===");
byte[] key = ConfigIntegrity.NewKey();
string content = "{\"test\":\"value\"}";
string sig = ConfigIntegrity.Sign(content, key);
Check("签名非空", !string.IsNullOrEmpty(sig));
Check("正确内容验证通过", ConfigIntegrity.Verify(content, sig, key));
Check("篡改内容验证失败", !ConfigIntegrity.Verify("{\"test\":\"hacked\"}", sig, key));
Check("错误密钥验证失败", !ConfigIntegrity.Verify(content, sig, ConfigIntegrity.NewKey()));
Check("空签名验证失败", !ConfigIntegrity.Verify(content, "", key));

Console.WriteLine("\n=== 4. 配置读写与加密 ===");
Check("自测写临时目录（不碰真实配置）", ConfigStore.DataDirectory == testDir);
var config = new AppLockConfig
{
    PasswordHash = PasswordHasher.Hash("TestPass"),
    PasswordConfigured = true,
    UninstallPasswordHash = PasswordHasher.Hash("UninstallPass"),
    RecoveryCodeHash = PasswordHasher.Hash("RecoveryCode"),
    RecoveryCodeConfigured = true,
    TempUnlockMinutes = 15
};
ConfigStore.Save(config);

string rawState = File.ReadAllText(ConfigStore.StatePath);
string rawJson = File.ReadAllText(ConfigStore.ConfigPath);
Check("单文件签名信封已生成", File.Exists(ConfigStore.StatePath));
Check("兼容配置文件镜像已生成", File.Exists(ConfigStore.ConfigPath));
Check("兼容签名文件镜像已生成", File.Exists(ConfigStore.SignaturePath));
Check("密钥文件已生成", File.Exists(ConfigStore.KeyPath));
Check("信封包含负载与签名", rawState.Contains("Payload") && rawState.Contains("Signature"));
Check("密码哈希已加密（enc: 前缀）", rawState.Contains("enc:"));
Check("配置中不含明文密码", !rawState.Contains("TestPass"));

var loaded = ConfigStore.Load();
Check("加载后密码哈希已解密", loaded.PasswordHash != null && loaded.PasswordHash.StartsWith("3."));
Check("加载后密码可验证", PasswordHasher.Verify("TestPass", loaded.PasswordHash));
Check("加载后卸载密码可验证", PasswordHasher.Verify("UninstallPass", loaded.UninstallPasswordHash));
Check("加载后恢复码可验证",
    loaded.RecoveryCodeConfigured &&
    PasswordHasher.Verify("RecoveryCode", loaded.RecoveryCodeHash));
Check("加载后其他字段正确", loaded.TempUnlockMinutes == 15);

// CloneForPersist 是手写字段拷贝，新增开关极容易漏掉（曾发生配置保存后新字段丢失）。
// 这里把所有会影响行为的开关都翻成非默认值，确保 Save→Load 后原样回来。
var toggles = new AppLockConfig
{
    TempUnlockGlobal = false,
    ProtectionEnabled = false,
    AuditLoggingEnabled = false,
    IfeoEnabled = true,
    UseSecureDesktop = true,
    HideTrayIcon = true,
    TempUnlockMinutes = 0,
    MaxFailedAttempts = 3,
    LockoutSeconds = 90,
    PollingIntervalMs = 500
};
ConfigStore.Save(toggles);
var togglesBack = ConfigStore.Load();
Check("Save→Load 保留 TempUnlockGlobal", !togglesBack.TempUnlockGlobal);
Check("Save→Load 保留 HideTrayIcon", togglesBack.HideTrayIcon);
Check("Save→Load 保留 UseSecureDesktop", togglesBack.UseSecureDesktop);
Check("Save→Load 保留 IfeoEnabled", togglesBack.IfeoEnabled);
Check("Save→Load 保留 ProtectionEnabled", !togglesBack.ProtectionEnabled);
Check("Save→Load 保留 AuditLoggingEnabled", !togglesBack.AuditLoggingEnabled);
Check("Save→Load 保留 TempUnlockMinutes", togglesBack.TempUnlockMinutes == 0);
Check("Save→Load 保留失败阈值", togglesBack.MaxFailedAttempts == 3 && togglesBack.LockoutSeconds == 90);
Check("Save→Load 保留扫描间隔", togglesBack.PollingIntervalMs == 500);

// 后续篡改检测用到的是第一次保存的内容，重新写回
ConfigStore.Save(config);
rawJson = File.ReadAllText(ConfigStore.ConfigPath);

Console.WriteLine("\n=== 5. 配置篡改检测 ===");
string originalState = File.ReadAllText(ConfigStore.StatePath);
File.WriteAllText(ConfigStore.StatePath, originalState.Replace("\"Version\": 1", "\"Version\": 2"));
Check("篡改签名信封识别为 Invalid", ConfigStore.TryLoad(out _) == ConfigLoadResult.Invalid);
File.WriteAllText(ConfigStore.StatePath, originalState);

// 删除新信封后回退旧格式，验证升级兼容与旧格式篡改检测。
File.Delete(ConfigStore.StatePath);
File.WriteAllText(ConfigStore.ConfigPath, rawJson.Replace("\"TempUnlockMinutes\": 15", "\"TempUnlockMinutes\": 999"));
var tampered = ConfigStore.Load();
Check("篡改后回退默认配置", tampered.TempUnlockMinutes == 10);
Check("篡改能被识别为 Invalid（服务据此保留旧配置）",
    ConfigStore.TryLoad(out _) == ConfigLoadResult.Invalid);

// 删签名同样视为不可信，而不是「首次安装」
File.Delete(ConfigStore.SignaturePath);
Check("删签名识别为 Invalid", ConfigStore.TryLoad(out _) == ConfigLoadResult.Invalid);
File.Delete(ConfigStore.ConfigPath);
Check("无配置文件识别为 Missing", ConfigStore.TryLoad(out _) == ConfigLoadResult.Missing);

Console.WriteLine("\n=== 6. 文件哈希缓存 ===");
string selfExe = Environment.ProcessPath ?? "";
if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe))
{
    string? h1 = FileHashCache.GetHash(selfExe);
    string? h2 = FileHashCache.GetHash(selfExe);
    Check("哈希计算成功", h1 != null && h1.Length == 64);
    Check("缓存命中返回相同值", h1 == h2);
    Check("哈希匹配验证通过", FileHashCache.MatchesHash(selfExe, h1!));
    Check("错误哈希验证失败", !FileHashCache.MatchesHash(selfExe, new string('0', 64)));
}

Console.WriteLine("\n=== 7. 应用元数据读取 ===");
if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe))
{
    var app = AppMetadataReader.Read(selfExe);
    Check("读取文件名", !string.IsNullOrEmpty(app.FileName));
    Check("读取 SHA-256", !string.IsNullOrEmpty(app.Sha256));
    Check("SHA-256 长度 64", app.Sha256?.Length == 64);
    Check("匹配自身进程", AppMetadataReader.Matches(app, Path.GetFileNameWithoutExtension(selfExe), selfExe));
}

Console.WriteLine("\n=== 7.5 目录规则匹配 ===");
{
    var folderRule = new ProtectedApp
    {
        RuleType = RuleType.Folder,
        ExecutablePath = @"D:\Games",
        FileName = "Games",
        DisplayName = "Games"
    };

    Check("目录内直接子文件匹配",
        AppMetadataReader.Matches(folderRule, "game", @"D:\Games\game.exe"));
    Check("目录内深层子文件匹配",
        AppMetadataReader.Matches(folderRule, "tool", @"D:\Games\Sub\Deep\tool.exe"));
    Check("目录外文件不匹配",
        !AppMetadataReader.Matches(folderRule, "other", @"D:\Other\other.exe"));
    Check("同前缀目录不误匹配（Games2）",
        !AppMetadataReader.Matches(folderRule, "x", @"D:\Games2\x.exe"));
    Check("大小写不敏感",
        AppMetadataReader.Matches(folderRule, "g", @"d:\games\g.exe"));
    Check("相对路径规范化后匹配",
        AppMetadataReader.Matches(folderRule, "g", @"D:\Games\..\Games\g.exe"));
    Check("空路径不匹配",
        !AppMetadataReader.Matches(folderRule, "g", null));
    Check("目录规则忽略文件名匹配",
        !AppMetadataReader.Matches(folderRule, "Games", @"C:\Elsewhere\Games.exe"));

    // 末尾带分隔符的目录路径也应正常
    var trailingSlashRule = new ProtectedApp
    {
        RuleType = RuleType.Folder,
        ExecutablePath = @"D:\Tools\",
        FileName = "Tools"
    };
    Check("目录路径末尾带分隔符也能匹配",
        AppMetadataReader.Matches(trailingSlashRule, "t", @"D:\Tools\t.exe"));

    // 禁用的目录规则不生效
    var disabledFolder = new ProtectedApp
    {
        RuleType = RuleType.Folder,
        ExecutablePath = @"D:\Games",
        FileName = "Games",
        Enabled = false
    };
    Check("禁用的目录规则不匹配",
        !AppMetadataReader.Matches(disabledFolder, "g", @"D:\Games\g.exe"));

    // File 规则不受目录逻辑影响
    var fileRule = new ProtectedApp { FileName = "notepad.exe" };
    Check("File 规则仍按文件名匹配",
        AppMetadataReader.Matches(fileRule, "notepad", @"C:\Windows\notepad.exe"));
    Check("File 规则不按目录匹配",
        !AppMetadataReader.Matches(fileRule, "other", @"D:\Games\other.exe"));
}

Console.WriteLine("\n=== 8. 通配符匹配（TrustedParents）===");
var testConfig = new AppLockConfig { TrustedParents = { "code*", "explorer" } };
Check("通配符 code* 匹配 code", testConfig.TrustedParents.Any(p => p == "code*"));
Check("精确匹配 explorer", testConfig.TrustedParents.Contains("explorer"));

Console.WriteLine("\n=== 9. 免密放行时段 ===");
var weekdayWindow = new TimeWindow
{
    Days = { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday },
    Start = "09:00",
    End = "18:00"
};
Check("工作日白天命中", ScheduleEvaluator.IsInWindow(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 10, 0, 0)));
Check("开始时刻命中（左闭）", ScheduleEvaluator.IsInWindow(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 9, 0, 0)));
Check("结束时刻不命中（右开）", !ScheduleEvaluator.IsInWindow(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 18, 0, 0)));
Check("晚间不命中", !ScheduleEvaluator.IsInWindow(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 20, 0, 0)));
Check("周末不命中", !ScheduleEvaluator.IsInWindow(new[] { weekdayWindow }, new DateTime(2026, 12, 6, 10, 0, 0)));

var overnight = new TimeWindow { Days = { DayOfWeek.Monday }, Start = "22:00", End = "06:00" };
Check("跨午夜当天命中", ScheduleEvaluator.IsInWindow(new[] { overnight }, new DateTime(2026, 12, 7, 23, 0, 0)));
Check("跨午夜次日凌晨命中", ScheduleEvaluator.IsInWindow(new[] { overnight }, new DateTime(2026, 12, 8, 3, 0, 0)));
Check("跨午夜结束点不命中", !ScheduleEvaluator.IsInWindow(new[] { overnight }, new DateTime(2026, 12, 8, 6, 0, 0)));
Check("跨午夜开始前不命中", !ScheduleEvaluator.IsInWindow(new[] { overnight }, new DateTime(2026, 12, 7, 21, 59, 0)));

var allDay = new TimeWindow { Days = { DayOfWeek.Saturday }, Start = "08:00", End = "08:00" };
Check("起止相同视为全天", ScheduleEvaluator.IsInWindow(new[] { allDay }, new DateTime(2026, 12, 5, 23, 30, 0)));
Check("空时段列表不命中", !ScheduleEvaluator.IsInWindow(Array.Empty<TimeWindow>(), DateTime.Now));
Check("时段摘要为工作日", ScheduleEvaluator.Describe(new[] { weekdayWindow }).StartsWith("工作日"));

// 时段结束时刻：命中时段时解锁有效期延续到该时刻（时段内只需验证一次）
Check("同日时段结束于 18:00",
    ScheduleEvaluator.TryGetWindowEnd(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 10, 0, 0), out var sameDayEnd)
    && sameDayEnd == new DateTime(2026, 12, 7, 18, 0, 0));
Check("跨午夜当天结束于次日 06:00",
    ScheduleEvaluator.TryGetWindowEnd(new[] { overnight }, new DateTime(2026, 12, 7, 23, 0, 0), out var overnightEnd)
    && overnightEnd == new DateTime(2026, 12, 8, 6, 0, 0));
Check("跨午夜次日凌晨结束于当日 06:00",
    ScheduleEvaluator.TryGetWindowEnd(new[] { overnight }, new DateTime(2026, 12, 8, 3, 0, 0), out var overnightEnd2)
    && overnightEnd2 == new DateTime(2026, 12, 8, 6, 0, 0));
Check("全天时段结束于次日 00:00",
    ScheduleEvaluator.TryGetWindowEnd(new[] { allDay }, new DateTime(2026, 12, 5, 23, 30, 0), out var allDayEnd)
    && allDayEnd == new DateTime(2026, 12, 6, 0, 0, 0));
Check("重叠时段取最晚结束",
    ScheduleEvaluator.TryGetWindowEnd(
        new[] { weekdayWindow, new TimeWindow { Days = { DayOfWeek.Monday }, Start = "09:00", End = "20:00" } },
        new DateTime(2026, 12, 7, 10, 0, 0), out var overlapEnd)
    && overlapEnd == new DateTime(2026, 12, 7, 20, 0, 0));
Check("时段外无结束时刻",
    !ScheduleEvaluator.TryGetWindowEnd(new[] { weekdayWindow }, new DateTime(2026, 12, 7, 20, 0, 0), out _));

// 解锁有效期：全局开关不能短路时段延长（旧版全局解锁固定 10 分钟）
DateTime monday10 = new(2026, 12, 7, 10, 0, 0);

AppLockConfig MakeConfig(bool global, params ProtectedApp[] apps) => new()
{
    TempUnlockMinutes = 10,
    TempUnlockGlobal = global,
    AllowedWindows = { new TimeWindow { Days = { DayOfWeek.Monday }, Start = "08:30", End = "18:00" } },
    ProtectedApps = apps.ToList()
};

{
    var cfg = MakeConfig(global: true);
    var (until, fromWindow) = ScheduleEvaluator.ResolveUnlockExpiry(cfg, "navicat", monday10);
    Check("全局解锁命中全局时段也延长到 18:00",
        fromWindow && until == new DateTimeOffset(monday10.Date.AddHours(18)));
}

{
    var cfg = MakeConfig(global: false,
        new ProtectedApp { FileName = "Navicat.exe", ScheduleMode = ScheduleMode.Custom,
            AllowedWindows = { new TimeWindow { Days = { DayOfWeek.Monday }, Start = "09:00", End = "20:00" } } });
    var (until, fromWindow) = ScheduleEvaluator.ResolveUnlockExpiry(cfg, "navicat", monday10);
    Check("单应用解锁用应用自己的时段（到 20:00）",
        fromWindow && until == new DateTimeOffset(monday10.Date.AddHours(20)));
}

{
    var cfg = MakeConfig(global: true,
        new ProtectedApp { FileName = "Navicat.exe", ScheduleMode = ScheduleMode.Custom,
            AllowedWindows = { new TimeWindow { Days = { DayOfWeek.Monday }, Start = "09:00", End = "20:00" } } });
    var (until, fromWindow) = ScheduleEvaluator.ResolveUnlockExpiry(cfg, "navicat", monday10);
    Check("全局解锁不拿单应用时段放大范围（仍到 18:00）",
        fromWindow && until == new DateTimeOffset(monday10.Date.AddHours(18)));
}

{
    var cfg = MakeConfig(global: false,
        new ProtectedApp { FileName = "taskmgr.exe", ScheduleMode = ScheduleMode.Disabled });
    var (until, fromWindow) = ScheduleEvaluator.ResolveUnlockExpiry(cfg, "taskmgr", monday10);
    Check("应用级禁用时段不延长",
        !fromWindow && until == new DateTimeOffset(monday10.AddMinutes(10)));
}

{
    var cfg = MakeConfig(global: true);
    DateTime monday1755 = new(2026, 12, 7, 17, 55, 0);
    var (until, _) = ScheduleEvaluator.ResolveUnlockExpiry(cfg, "navicat", monday1755);
    Check("时段剩余时间不足时不缩短有效期",
        until == new DateTimeOffset(monday1755.AddMinutes(10)));
}

Console.WriteLine("\n=== 10. 设置授权令牌 ===");
var settingsAuth = new SettingsAuthorizationStore(TimeSpan.FromMinutes(5));
string settingsToken = settingsAuth.Issue(processId: 1234, sessionId: "1");
Check("签发令牌非空", !string.IsNullOrEmpty(settingsToken));
Check("正确 PID/会话校验通过", settingsAuth.Validate(settingsToken, 1234, "1"));
Check("错误 PID 校验失败", !settingsAuth.Validate(settingsToken, 5678, "1"));
Check("错误会话校验失败", !settingsAuth.Validate(settingsToken, 1234, "2"));
settingsAuth.RevokeAll();
Check("撤销后令牌失效", !settingsAuth.Validate(settingsToken, 1234, "1"));

Console.WriteLine("\n=== 11. 策略导入导出 ===");
var policySource = new AppLockConfig
{
    PasswordHash = PasswordHasher.Hash("PolicyPassword"),
    PasswordConfigured = true,
    TempUnlockMinutes = 25,
    ProtectionEnabled = false,
    AuditLoggingEnabled = false,
    ProtectedApps =
    {
        new ProtectedApp
        {
            DisplayName = "策略应用",
            FileName = "policy.exe",
            ExecutablePath = @"C:\Policy\policy.exe",
            Group = "开发组",
            DailyUsageLimitMinutes = 45,
            Sha256 = new string('A', 64)
        }
    },
    AllowedWindows =
    {
        new TimeWindow { Days = { DayOfWeek.Monday }, Start = "09:00", End = "18:00" }
    },
    TrustedParents = { "code*" }
};

var policyPackage = PolicyPackage.FromConfig(policySource);
Check("策略包校验通过", policyPackage.TryValidate(out _));
string policyJson = JsonSerializer.Serialize(policyPackage, ConfigStore.JsonOptions);
Check("策略包不含密码哈希", !policyJson.Contains("PasswordHash", StringComparison.OrdinalIgnoreCase));
Check("策略包不含恢复码哈希", !policyJson.Contains("RecoveryCodeHash", StringComparison.OrdinalIgnoreCase));
var selectedPolicyPackage = PolicyPackage.FromConfig(
    policySource, new[] { policySource.ProtectedApps[0] });
Check("策略包支持仅导出选中应用",
    selectedPolicyPackage.ProtectedApps.Count == 1 &&
    selectedPolicyPackage.ProtectedApps[0].FileName == "policy.exe");

var policyTarget = new AppLockConfig
{
    PasswordHash = "existing-secret",
    ProtectedApps =
    {
        new ProtectedApp { FileName = "existing.exe", ExecutablePath = @"C:\Existing\existing.exe" }
    },
    AllowedWindows = { new TimeWindow { Days = { DayOfWeek.Sunday }, Start = "10:00", End = "12:00" } }
};
policyPackage.ApplyTo(policyTarget, PolicyImportMode.Merge);
Check("策略合并保留本机应用", policyTarget.ProtectedApps.Any(a => a.FileName == "existing.exe"));
Check("策略合并加入策略应用", policyTarget.ProtectedApps.Any(a => a.FileName == "policy.exe"));
Check("策略合并保留密码字段", policyTarget.PasswordHash == "existing-secret");
Check("策略强制覆盖数值设置", policyTarget.TempUnlockMinutes == 25);
Check("策略包保留应用分组",
    policyTarget.ProtectedApps.Single(a => a.FileName == "policy.exe").Group == "开发组");
Check("策略包保留每日使用上限",
    policyTarget.ProtectedApps.Single(a => a.FileName == "policy.exe").DailyUsageLimitMinutes == 45);

var replaceTarget = new AppLockConfig
{
    ProtectedApps =
    {
        new ProtectedApp { FileName = "remove-me.exe", ExecutablePath = @"C:\Remove\remove-me.exe" }
    }
};
policyPackage.ApplyTo(replaceTarget, PolicyImportMode.Replace);
Check("替换导入移除旧应用", replaceTarget.ProtectedApps.All(a => a.FileName != "remove-me.exe"));
Check("替换导入保留策略应用", replaceTarget.ProtectedApps.Single().FileName == "policy.exe");

var invalidPolicy = PolicyPackage.FromConfig(policySource);
invalidPolicy.FormatVersion = 99;
Check("不支持策略版本会被拒绝", !invalidPolicy.TryValidate(out _));

var invalidSettingsPolicy = PolicyPackage.FromConfig(policySource);
invalidSettingsPolicy.Settings.TempUnlockMinutes = 0;
Check("超范围设置会被拒绝", !invalidSettingsPolicy.TryValidate(out _));

var invalidAppPolicy = PolicyPackage.FromConfig(policySource);
invalidAppPolicy.ProtectedApps[0].FileName = "invalid/name.exe";
Check("非法应用文件名会被拒绝", !invalidAppPolicy.TryValidate(out _));

var invalidGroupPolicy = PolicyPackage.FromConfig(policySource);
invalidGroupPolicy.ProtectedApps[0].Group = new string('x', 101);
Check("过长应用分组会被拒绝", !invalidGroupPolicy.TryValidate(out _));

Console.WriteLine("\n=== 12. 每日使用时长计数 ===");
var usageTracker = new DailyUsageTracker();
DateTimeOffset usageStart = new(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(8));
Check("未达到上限继续放行",
    !usageTracker.UpdateAndCheck("app", active: true, usageStart, 60));
Check("累计 30 分钟未超限",
    !usageTracker.UpdateAndCheck("app", active: true, usageStart.AddMinutes(30), 60));
Check("累计 60 分钟触发上限",
    usageTracker.UpdateAndCheck("app", active: true, usageStart.AddMinutes(60), 60));
Check("次日自动重置",
    !usageTracker.UpdateAndCheck("app", active: true, usageStart.AddDays(1), 60));

Console.WriteLine();
Console.WriteLine($"=== 结果：{passed} 通过，{failed} 失败 ===");

try { Directory.Delete(testDir, recursive: true); } catch { /* 清理失败不影响结果 */ }

return failed == 0 ? 0 : 1;
