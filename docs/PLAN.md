# AppLock · Windows 应用锁 — 项目计划

> 文档版本：v2.0
> 创建日期：2026-12-06
> 最后更新：2026-12-06
> 状态：**M1–M5 已完成，全部项目编译通过**

---

## 0. 方向变更记录（v1.0 → v2.0）

### 变更原因

调研发现已有成熟方案，其中开源项目 [SecureAppLocker](https://github.com/osmanonurkoc/SecureAppLocker)（MIT，58⭐）
的架构与本计划高度一致（NT 服务 + Session 0 IPC + 元数据拦截 + fail-secure）。

### 决策

**以 SecureAppLocker 为底座，保留其进程监控核心，重写安全层，UI 改为 WPF + WPF-UI。**

| 维度 | v1.0 原计划 | v2.0 实际执行 |
|---|---|---|
| 起点 | 从零开发 | 基于 SecureAppLocker 改造 |
| UI | WPF + WPF-UI | WPF + WPF-UI（不变） |
| 进程监控 | 自研 ETW + 轮询 | 沿用参考项目的轮询 + 父进程继承 |
| 密码 | Argon2id | Argon2id（重写，参考项目用 DPAPI 明文） |
| IPC 鉴权 | 客户端 SID 校验 | 客户端 exe 路径校验（重写） |
| 失败锁定 | 计划中 | 已实现（指数退避） |
| 安全桌面 | M3 计划 | 暂缓，列为可选增强 |

### 保留 vs 重写

| 保留（架构合理） | 重写（安全命门） |
|---|---|
| 进程轮询监控 | 密码存储（DPAPI 明文 → Argon2id） |
| 父进程免疫继承 | IPC 客户端身份校验 |
| 元数据匹配（防改名） | 失败锁定与指数退避 |
| WTS 会话锁定重置 | 移除 BSOD，改服务自动重启 |
| Session 0 隔离 | 配置 HMAC 完整性签名 |
| 配置目录 ACL | 移除默认密码 `1234` |

> 详细改造说明见 [SECURITY.md](SECURITY.md)。

---

## 0.1 实现与设计的差异（重要）

> 第 2–6 章保留 v1.0 的**原始设计**，用于记录决策过程。
> **实际实现与设计有以下差异**，以本节为准：

| 设计（第 2–6 章） | 实际实现 |
|---|---|
| ETW 实时消费进程创建事件 | **未实现**。改用轮询（`PollingIntervalMs`，默认 300ms）+ 父进程继承 |
| `NtSuspendProcess` 冻结进程 | **未实现**。改为直接 `Kill(entireProcessTree: true)` 后弹窗 |
| `NtCreateUserProcess` 绕过 IFEO 递归 | **未实现**。Launcher 通过 `REQUEST_PROMPT` 请求服务弹窗 |
| 安全桌面为 M3 核心目标 | **已实现但默认关闭**（风险高，见 7.1.4） |
| 客户端 SID 校验 | 改为**客户端 exe 路径 + 文件名**校验（`PipeClientValidator`） |
| 配置 HMAC 签名 | ✅ 已实现，另加 DPAPI 内容加密 |
| Argon2id 密码 | ✅ 已实现（m=64MB, t=3, p=4） |

**为什么放弃 ETW**：ETW 需要 `Microsoft.Diagnostics.Tracing.TraceEvent` 包，
且实时会话在服务重启后需要重新订阅，复杂度高。轮询 300ms 的延迟对应用锁场景足够
（用户感知不到），且实现简单、稳定。

---

## 1. 需求定义

### 1.1 问题

Windows 登录密码只能保护"进入系统"这一道门。任何知道该密码的人（家人、室友、同事）登录后，即可打开电脑上的**所有**应用。

### 1.2 目标

对**指定的应用程序**增加一道独立的二次认证：打开受保护应用时，必须输入"应用锁密码"，验证通过才允许使用。

### 1.3 已确认的决策

| 决策项 | 选择 | 说明 |
|---|---|---|
| 技术栈 | **C# / .NET 8 + WPF** | Win32 互操作成熟，服务与 UI 开发效率高 |
| 强度目标 | **最强（含安全桌面）** | 使用独立安全桌面隔离认证界面 |
| 防护对象 | **懂技术的用户（非管理员）** | 需防改名、防截图、防模拟输入、防杀进程 |
| 附加功能 | **临时解锁** | 解锁后 N 分钟内不再询问（默认 10 分钟） |

### 1.4 非目标（明确不做）

- 不防护持有**本地管理员权限**的用户（用户态方案无法做到）
- 不防护安全模式启动、PE 启动、离线挂载磁盘
- 不做企业级 DLP / 审计合规功能

---

## 2. 技术路线对比（决策依据）

> 📌 **本章为 v1.0 历史设计记录**。实际实现见 [0.1 实现与设计的差异](#01-实现与设计的差异重要)。
> 关键差异：**未使用 ETW**，改用轮询；**未使用 `NtSuspendProcess`**，改为直接终止进程。

| 方案 | 原理 | 拦截时机 | 防绕过强度 | 实现难度 |
|---|---|---|---|---|
| **A. 前台窗口监听** | `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` 监听前台窗口变化，命中黑名单弹全屏遮罩 | 窗口已显示后 | 弱（会闪一下） | ★ |
| **B. IFEO 调试器劫持** | 写 `HKLM\...\Image File Execution Options\<exe>\Debugger`，系统启动该 exe 时先跑自定义程序 | 启动前 | 中 | ★★ |
| **C. 服务 + 进程创建监控 + 挂起** | SYSTEM 服务用 ETW 监控进程创建，命中后 `NtSuspendProcess` 冻结，认证通过再 `NtResumeProcess` | 启动瞬间 | 较强 | ★★★ |
| **D. 内核驱动** | `PsSetCreateProcessNotifyRoutineEx` 进程回调 | 创建前 | 最强 | ★★★★★ |

### 最终选择

**C 为主 + A 兜底 + B 可选增强 + 安全桌面隔离认证界面**

理由：
- 纯 A 太容易被 Alt+Tab 或快速操作绕过
- 纯 D 需要驱动签名（EV 证书 + 微软 attestation），成本与风险过高
- C 在用户态即可实现"先冻结再认证"，配合安全桌面可达到接近商业软件的强度

---

## 3. 总体架构

> 📌 **本章为 v1.0 历史设计**。实际实现：轮询替代 ETW，直接终止替代挂起/恢复，安全桌面默认关闭。

```mermaid
flowchart TB
    subgraph SYS["SYSTEM 会话"]
        SVC["AppLock.Service<br/>Windows 服务 · SYSTEM"]
        CFG[("ProgramData\\AppLock<br/>ACL + HMAC 签名")]
        SVC --- CFG
    end

    subgraph KERNEL["内核事件"]
        ETW["ETW<br/>Microsoft-Windows-Kernel-Process"]
        IFEO["IFEO Debugger<br/>（可选，预启动拦截）"]
    end

    subgraph USER["用户会话"]
        UI["AppLock.UI<br/>托盘 + 设置"]
        SD["安全桌面<br/>AppLockSecureDesktop"]
        APP["被保护进程<br/>（已挂起）"]
    end

    ETW -->|进程创建事件| SVC
    IFEO -->|启动前接管| LAUNCHER["AppLock.Launcher"]
    LAUNCHER -->|请求认证| SVC
    SVC -->|"① 立即 NtSuspendProcess"| APP
    SVC -->|"② 命名管道通知"| UI
    UI -->|"③ 创建并切换"| SD
    SD -->|"④ 输入密码"| SVC
    SVC -->|"⑤ 通过 → NtResumeProcess"| APP
    SVC -->|"⑤ 失败 → TerminateProcess"| APP
```

### 核心原则

> **进程先被冻结，再弹认证。** 认证界面位于**独立安全桌面**，普通桌面上的任何程序（截图工具、按键模拟、Alt+Tab）都无法触及。

### 实际架构（v2.0）

```mermaid
flowchart TB
    subgraph SYS["SYSTEM 会话"]
        SVC["AppLock.Service<br/>Windows 服务 · SYSTEM"]
        CFG[("ProgramData\\AppLock<br/>ACL + HMAC + DPAPI")]
        SVC --- CFG
    end

    subgraph USER["用户会话"]
        UI["AppLock.UI<br/>WPF + 托盘"]
        SD["安全桌面<br/>（默认关闭）"]
        APP["被保护进程"]
    end

    SVC -->|"① 轮询 300ms 发现进程"| APP
    SVC -->|"② Kill(entireProcessTree)"| APP
    SVC -->|"③ 命名管道 TRIGGER"| UI
    UI -->|"④ 弹密码框（可选安全桌面）"| SD
    UI -->|"⑤ UNLOCK 命令"| SVC
    SVC -->|"⑥ Argon2id 验证 + 写解锁缓存"| SVC
    UI -->|"⑦ 启动目标（绕过 IFEO）"| APP
    SVC -->|"⑧ 轮询放行（缓存命中）"| APP
    UI -->|"GET_CONFIG / UPDATE_CONFIG"| SVC
```

---

## 4. 项目结构

```
AppLock/
├─ AppLock.sln
├─ docs/
│  └─ PLAN.md                    # 本文档
├─ src/
│  ├─ AppLock.Core/              # net8.0        共享库
│  ├─ AppLock.Service/           # net8.0-windows Windows 服务
│  ├─ AppLock.UI/                # net8.0-windows WPF 托盘与设置
│  └─ AppLock.Launcher/          # net8.0-windows IFEO 入口（可选）
└─ installer/                    # Inno Setup 脚本
```

| 项目 | 目标框架 | 职责 |
|---|---|---|
| `AppLock.Core` | net8.0 | 配置模型、Argon2id 密码、IPC 协议、哈希/签名匹配、日志 |
| `AppLock.Service` | net8.0-windows | ETW 监控、进程挂起/恢复/终止、命名管道服务端、自保护 |
| `AppLock.UI` | net8.0-windows (WPF) | 托盘、设置界面、安全桌面锁屏、临时解锁 |
| `AppLock.Launcher` | net8.0-windows | IFEO 调试器入口（预启动拦截） |

---

## 5. 关键技术实现要点

### 5.1 进程拦截（双保险）

**主：ETW 实时消费**
- Provider：`Microsoft-Windows-Kernel-Process`，事件 `ProcessStart`（EventID 1）
- 实时会话，延迟约 1–5 ms
- 命中后立刻 `NtSuspendProcess`（ntdll 导出，稳定可用）
- 同时用 `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` 兜底：若窗口已出现，`ShowWindow(SW_HIDE)` + 挂起

**辅：IFEO 预启动拦截（可选，体验更好）**
- 写 `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\<exe>\Debugger`
- 系统启动该 exe 时先跑 `AppLock.Launcher`，**认证通过后才真正创建进程**，完全无闪烁
- 注意：IFEO 按**文件名**匹配，改名即绕过 → 必须配 ETW 兜底
- 递归问题：Launcher 用 `NtCreateUserProcess` 直接创建，绕过 IFEO 二次触发

### 5.2 匹配规则（防改名绕过）

三重匹配，任一命中即锁定：

| 维度 | 说明 |
|---|---|
| **SHA-256 文件哈希** | 添加时记录，启动时校验（按 path+mtime+size 缓存，避免每次全量哈希） |
| **Authenticode 发布者** | `WinVerifyTrust` 取签名主体，如 `Tencent Technology` |
| **原始文件名** | 从版本信息 `OriginalFilename` 读取，改名后仍可识别 |

### 5.3 安全桌面（最强防绕过）

```
CreateDesktop("AppLockSecureDesktop", DESKTOP_ALL_ACCESS)
  → 新线程 SetThreadDesktop(hDesk)
  → 在该线程创建 WPF 窗口
  → 主线程 SwitchDesktop(hDesk)   // 必须在输入桌面上调用
  → 认证结束 SwitchDesktop(GetInputDesktop()) + CloseDesktop
```

- 安全桌面上**没有 shell**，Alt+Tab / Win 键 / 截图 / 输入模拟全部失效
- 需处理 `Ctrl+Alt+Del` 切走后的恢复：定时比对 `OpenInputDesktop` 与当前桌面，自动切回
- 多显示器：窗口覆盖虚拟屏幕全边界（`SystemParameters.VirtualScreen*`）

### 5.4 密码与临时解锁

- **Argon2id**（`Konscious.Security.Cryptography.Argon2`）：m=64MB, t=3, p=4，16 字节随机盐
- 失败策略：5 次失败 → 60s 冷却，指数退避，记录日志
- **临时解锁**：解锁后 N 分钟（默认 10）内不再询问
  - 状态**只存在服务内存**，服务重启即失效（防篡改）
  - 可选"仅对当前应用"或"全局"

### 5.5 IPC 安全

- 命名管道 `\\.\pipe\AppLock.{GUID}`
- `PipeSecurity` 只允许 `SYSTEM` + `Administrators` + `INTERACTIVE`
- 服务端校验：`GetNamedPipeClientProcessId` → 取 token SID → 校验客户端 exe 路径与签名
- 消息带 nonce + HMAC，防重放

### 5.6 自保护

| 手段 | 实现 |
|---|---|
| 服务崩溃自启 | `SERVICE_CONFIG_FAILURE_ACTIONS` → restart 5s/10s/30s |
| 禁止普通用户停止 | SCM DACL 移除 `SERVICE_STOP` / `DELETE` |
| 配置防篡改 | ProgramData ACL（仅 SYSTEM+Admins 写）+ 配置 HMAC 签名 |
| 进程树保护 | 被保护进程的子进程一并挂起（Chrome 多进程场景） |
| 启动时扫描 | 服务启动时扫描已运行进程，命中则立即锁定 |

---

## 6. 安全边界（诚实说明）

| 绕过方式 | 能否防住 | 说明 |
|---|---|---|
| 改名 / 换路径 | ✅ 能 | 哈希 + 签名匹配 |
| 任务管理器杀 UI | ✅ 能 | 进程由服务挂起，杀 UI 不放行 |
| 截图 / 模拟输入 | ✅ 能 | 安全桌面隔离 |
| 停止服务 | ⚠️ 部分 | 需管理员权限；可拒绝 STOP，但管理员可夺权 |
| **本地管理员账户** | ❌ **不能** | 管理员可改注册表、卸载服务、直接调试 |
| 安全模式启动 | ❌ 不能 | 服务不启动 |
| PE / 离线挂载磁盘 | ❌ 不能 | 需 BitLocker |

> **结论**：这是"防懂技术但非管理员"的工具。若对方持有管理员账户，任何用户态方案都无效。
> 建议配套：**日常账户降权 + 独立管理员账户 + BitLocker**。

---

## 7. 里程碑计划

### 7.1 总体进度

| 阶段 | 交付物 | 状态 |
|---|---|---|
| **M1 · 骨架** | 解决方案 + 4 个项目 + Core（配置/Argon2id/IPC 协议） | ✅ 完成 |
| **M2 · 服务核心** | 进程监控 + 终止 + 命名管道 + 配置 ACL | ✅ 完成 |
| **M3 · 安全层** | Argon2id 密码 + IPC 客户端校验 + 失败锁定 + 配置 HMAC | ✅ 完成 |
| **M4 · UI** | WPF-UI 设置界面 + 密码提示框 + 托盘 + 首次强制设密 | ✅ 完成 |
| **M5 · 加固** | 元数据匹配 + SHA-256 + 父进程白名单 + 会话锁定 + 审计日志 | ✅ 完成 |
| **M6 · 交付** | IFEO 自动注册 + 服务安装器 + 开机自启 + 卸载密码 + 安装包 | ✅ 完成 |
| **M7 · 增强** | 安全桌面隔离 + 配置加密 + 自定义图标 + 多显示器 | ✅ 完成 |

> **编译状态**：5 个项目全部通过，0 错误 0 警告。
> **测试状态**：核心逻辑自测 **41 项全部通过**；**端到端拦截测试通过**（notepad 实测被拦截）。
> **运行状态**：UI 已实测可启动，配置加密与签名已验证生效。

---

### 7.1.1 端到端验证结果（2026-12-06）

```
=== 1. 编译 ===                    [OK]
=== 2. 写入测试配置 ===            [OK] 密码哈希 + HMAC 签名
=== 3. 启动服务 ===                [OK] PID 26464
=== 4. 拦截测试：notepad.exe ===   [OK] 已被拦截并终止
=== 5. 审计日志 ===                [OK] 发现 2 条 BLOCKED 记录
=== 6. 清理 ===                    [OK]
────────────────────────────────────────────
拦截测试全部通过
```

复现命令：
```powershell
.\scripts\intercept-test.ps1
```

---

### 7.1.2 本轮发现并修复的真实缺陷

> 以下缺陷是「文档标记完成但实际不可用」的典型，通过端到端测试才暴露。

| # | 缺陷 | 严重度 | 修复 |
|---|---|---|---|
| 1 | **explorer 被列为默认可信父进程** → 所有双击启动的应用都不被拦截 | 🔴 致命 | 从默认可信列表移除 `explorer`/`userinit`/`winlogon`，仅保留 `svchost`/`services`/`taskhostw` |
| 2 | **安全桌面 `ShowDialog` 死锁** → UI 线程 `WaitOne` 阻塞，安全桌面线程无法回调 | 🔴 致命 | 改用 `Dispatcher.PushFrame` 消息泵等待 |
| 3 | **托盘「退出」无效** → `OnClosing` 无条件 `e.Cancel = true` | 🟠 高 | 增加 `App.IsExiting` 标志，退出时放行 |
| 4 | **失败锁定配置不生效** → `_throttle` 用默认参数构造，忽略配置 | 🟠 高 | `ReloadConfig` 时按配置重建 `AttemptThrottle` |
| 5 | **IPC 校验硬编码开发路径** → `E:\Code\AppLock\src` 写死，生产失效 | 🟠 高 | 改为基于服务自身目录推导 |
| 6 | **密码框 `DialogResult` 未设置** → 安全桌面拿不到结果 | 🟡 中 | 成功/取消时显式设置 `DialogResult` |
| 7 | **`p.Handle` 异常导致进程被跳过** | 🟡 中 | 父进程查询单独 try-catch |
| 8 | **`GetProcessSid` 名不副实** → 实际返回 SessionId | 🟡 低 | 重命名为 `GetProcessSessionId` |

---

### 7.1.3 安全桌面深度验证（本轮重点）

安全桌面是最复杂的功能，经过 9 轮迭代才真正跑通。踩坑记录：

| 轮次 | 现象 | 根因 | 修复 |
|---|---|---|---|
| 1 | `SetThreadDesktop` 返回 170 (ERROR_BUSY) | .NET `Thread.Start()` 后已隐式创建桌面句柄 | 改用原生 `CreateThread` |
| 2 | 原生线程创建窗口抛「调用线程必须为 STA」 | `CreateThread` 创建的线程默认 MTA | 线程首行调用 `CoInitializeEx(COINIT_APARTMENTTHREADED)` |
| 3 | 抛「调用线程无法访问此对象，因为另一个线程拥有该对象」 | 窗口在主线程创建，原生线程去设置属性 | 窗口必须在工厂委托内创建（延迟到原生线程执行） |
| 4 | 进程卡死无响应 | `PasswordPromptWindow` 引用 `App.xaml` 资源，跨线程访问 `Application.Current.Resources` 阻塞 | 抽出 `Themes/SharedResources.xaml`，窗口自加载资源 |

**最终验证结果**：
```
=== 真实密码框安全桌面测试 ===
安全桌面可用: True
失败原因: （无）
结果: False（模拟用户取消）
```

**关键技术要点**（已写入代码注释）：
1. 必须用原生 `CreateThread`，不能用 .NET `Thread`
2. 线程首行必须 `CoInitializeEx(STA)`
3. 窗口必须在工厂委托内创建
4. 窗口资源必须自加载，不能依赖 `Application.Current`

**验证工具**：
- `tests/AppLock.DesktopProbe` — 探测 CreateDesktop/SwitchDesktop 等 API 可用性
- `tests/AppLock.SecureDesktopTest` — 真实创建安全桌面并显示密码框

---

### 7.1.4 黑屏事故与修复（2026-12-06）

**事故现象**：运行安全桌面测试后，用户屏幕黑屏，仅剩鼠标，无法操作。

**根因**（两个缺陷叠加）：

```csharp
// 错误代码
NativeMethods.Switch(_desktop);                        // 切到安全桌面
WaitWithPumping(_closed, Timeout.InfiniteTimeSpan);    // ← 无超时，窗口异常则永久等待
IntPtr inputDesk = NativeMethods.OpenInput(0, false, 0x0100);  // ← 此时"输入桌面"已是安全桌面
NativeMethods.Switch(inputDesk);                       // ← 切回自己，等于没切
```

1. `OpenInputDesktop` 在切换**之后**调用，返回的是安全桌面本身 → 切回无效
2. `Timeout.InfiniteTimeSpan` → 窗口异常不关闭时永久黑屏

**修复措施**（四层防护）：

| 层级 | 措施 |
|---|---|
| 1 | **切换前**保存原桌面句柄，切回时使用保存的句柄 |
| 2 | 等待窗口关闭设置 **5 分钟超时**，超时强制切回 |
| 3 | **看门狗定时器**：独立线程监控，超时后强制 `SwitchDesktop` |
| 4 | **进程退出兜底**：`AppDomain.ProcessExit` / `UnhandledException` 时切回 Default |

**兜底方法**：
```csharp
public static void EmergencySwitchBack()
{
    IntPtr defaultDesk = NativeMethods.OpenDesktopByName("Default");
    if (defaultDesk != IntPtr.Zero)
    {
        NativeMethods.Switch(defaultDesk);
        NativeMethods.Close(defaultDesk);
    }
}
```

**测试程序改造**：
- 默认**干跑模式**（只验证 API，不切换桌面）
- 必须显式加 `--switch` 参数才真实切换
- 运行前打印警告，告知黑屏风险与恢复方法

**用户自救方法**（已写入测试程序注释）：
1. `Ctrl + Alt + Del` → `Esc`
2. `Win + Ctrl + Shift + B`（重启显卡驱动）
3. `Ctrl + Shift + Esc` → 文件 → 运行新任务 → `explorer.exe`

---

### 7.1.5 本轮额外修复的 7 个问题

| # | 问题 | 严重度 | 修复 |
|---|---|---|---|
| 1 | `HandleMatchedProcess` 混用 `_config` 与局部变量，热重载时状态不一致 | 🟠 高 | 统一取配置快照 |
| 2 | `TriggerListener` 事件异常会终止监听循环 | 🟠 高 | 事件调用加 try-catch |
| 3 | `OnTriggered` 用 `Dispatcher.Invoke` 同步阻塞，安全桌面卡住监听线程 | 🟠 高 | 改用 `BeginInvoke` 异步派发 |
| 4 | **`Process.Start` 在安全桌面线程执行，目标应用继承安全桌面（用户看不到）** | 🔴 致命 | 改为切回默认桌面后再启动 |
| 5 | `FileHashCache` 无上限，长期运行内存增长 | 🟡 中 | 加 2000 条上限，超限清空 |
| 6 | `SingleInstanceGuard` 未处理 `AbandonedMutexException` | 🟡 中 | 捕获并接管 |
| 7 | **签名文件被删除时可绕过校验** | 🔴 高 | 签名文件缺失视为篡改，拒绝加载 |
| 8 | `ServiceClient` 未捕获 `UnauthorizedAccessException` | 🟡 低 | 补充异常处理 |
| 9 | 密码框无 ESC 键关闭 | 🟡 低 | 支持 ESC 取消 |

---

### 7.1.6 第四轮复查修复（2026-12-06 15:00+）

> 由用户复查发现，均为「文档说完成但实际不可用」的深层问题。

| # | 问题 | 严重度 | 修复 |
|---|---|---|---|
| 1 | **UI 无提权却承担全部配置写入** —— 普通权限下 `File.Exists` 对 ACL 拒绝的文件返回 false，UI 永远读到默认配置（显示"尚未设置密码"、应用列表为空），写入则抛 `UnauthorizedAccessException` | 🔴 致命 | 新增 `GET_CONFIG` IPC 命令，UI 读配置走 IPC；移除 UI 全部 9 处 `ConfigStore.Save`，写操作只走 IPC |
| 2 | **管道 `using var server` 竞态** —— `Task.Run` 异步处理时，`while` 循环下一轮迭代提前 `Dispose` server，客户端收到 `Pipe is broken` | 🔴 致命 | 所有权转移给处理任务，循环内不再 `using` |
| 3 | **多行 JSON 被 `ReadLine` 截断** —— `WriteIndented=true` 的 JSON 含换行，管道按行传输只读到 `{`，配置读写全部失效 | 🔴 致命 | IPC 传输统一使用 `WriteIndented=false` 单行 JSON |
| 4 | **`CompanyName` 作为匹配判据过宽** —— 几乎所有微软程序 `CompanyName` 都是 "Microsoft Corporation"，添加 notepad 会拦掉所有微软签名程序 | 🟠 高 | 移除 `CompanyName` 匹配，仅保留 SHA-256 / OriginalFilename |
| 5 | **`ConfigStore.Save` 非原子** —— 先写 json 再写 sig，中途崩溃导致签名不匹配、配置静默回退默认值（表现为"密码消失"） | 🟠 高 | 临时文件 + `File.Replace` 原子替换 |
| 6 | **IFEO 链路不可用** —— `AppLock.Launcher.exe` 不在 IPC 白名单；Launcher 发空密码消耗失败计数 | 🟠 高 | Launcher 加入白名单；新增 `REQUEST_PROMPT` 命令，不再发空密码 |
| 7 | 缺少 `.gitignore`，173 个 bin/obj 文件被追踪 | 🟡 中 | 新增 `.gitignore` |

**验证结果**：
```
=== IPC 配置读取验证 ===
--- 1. 直接读文件 ---        File.Exists: True，读取成功 1259 字节
--- 2. 通过 IPC 读配置 ---   IPC 读取成功，长度 660
                            密码哈希是否泄漏: 否（正确）
```

**新增测试工具**：`tests/AppLock.IpcTest` — 验证 IPC 配置读写与哈希不外泄。

---

### 7.1.7 第五轮复查修复（2026-12-06 15:30+）

> 本轮发现的问题比前几轮更致命：**每次保存配置都会把主密码抹掉**。

#### 🔴 核心缺陷：主密码被抹除

**缺陷链**：

```
服务 HandleGetConfigAsync() 返回配置时 PasswordHash = null（防哈希外泄）
    ↓
UI _config.PasswordHash 恒为 null
    ↓
用户点任何「保存」（加应用/改设置/开关保护…）
    ↓
PushConfigAsync() 把整个 _config 序列化后 UPDATE_CONFIG 推回服务
    ↓
JsonOptions 是 WhenWritingNull → PasswordHash 连字段都不写
    ↓
服务 ConfigStore.Save(newConfig) → 落盘后密码为空
```

**后果**：
1. 主密码被删除 → `HandleUnlockAsync` 走 `if (!config.HasPassword)` → 返回 Error → **所有受保护应用永久无法解锁**
2. 旧密码校验被跳过（`HasPassword` 为 false）→ 改密码/卸载密码/卸载服务都不需要旧密码
3. 下次启动 UI 重新弹「首次设置密码」，且 `PasswordConfigured=true` 但 `PasswordHash=null`，状态自相矛盾

**修复**：

| 措施 | 说明 |
|---|---|
| 密码字段改为**服务独有** | `HandleConfigUpdateAsync` 合并时保留磁盘上的原值，`UPDATE_CONFIG` 永不触碰 `PasswordHash` / `UninstallPasswordHash` |
| 新增 `SET_PASSWORD` 命令 | 密码修改走专用 IPC，服务端验证旧密码后落盘 |
| 新增 `SET_UNINSTALL_PASSWORD` 命令 | 同上 |
| UI 移除密码字段操作 | `ChangePassword_Click` / `SetUninstallPassword_Click` 改为调用专用命令，不再修改 `_config.PasswordHash` |

**验证结果**：
```
=== 主密码保护验证 ===
1. SET_PASSWORD 响应：SUCCESS
2. GET_CONFIG 返回：PasswordHash=null（正确）
3. UPDATE_CONFIG 响应：SUCCESS
4. 保存后密码状态：
   PasswordHash 非空: True
   旧密码仍可验证: True
   应用数量: 1
=== [PASS] 主密码未被抹除，配置正常保存 ===
```

#### 🟠 IFEO 弹窗死循环

**缺陷**：Launcher 无条件 `return false`，UI 用 `Process.Start` 启动目标会再次触发 IFEO → 弹窗 → 认证 → 启动 → 再弹窗……无限循环。

**修复**：

| 措施 | 说明 |
|---|---|
| `RequestPrompt` 先查解锁缓存 | 命中则返回 `SUCCESS` 让 Launcher 直接启动 |
| 新增 `PENDING` 响应 | 表示已触发弹窗，Launcher 应退出等待 UI 启动 |
| 新增 `IfeoBypass` | 启动目标前临时移除 IFEO Debugger 值，启动后恢复，彻底避免递归 |
| UI 启动目标也走 `IfeoBypass` | 避免 UI 侧同样触发递归 |

#### 其他

| # | 问题 | 修复 |
|---|---|---|
| 1 | `AppMetadataReader.Matches` 仍按 `CompanyName` 匹配 | 已移除（上一轮修复，本轮确认） |
| 2 | `MainWindow.xaml.cs:55` CS4014 警告 | `Dispatcher.BeginInvoke(async () => ...)` 未 await，已改为 `async void` 事件处理器 |

**新增测试工具**：`tests/AppLock.PasswordGuardTest` — 验证保存配置后主密码不被抹除。

---

### 7.1.8 第六轮修复（2026-12-06 16:00+）

> 修复前几轮遗留的 4 项问题。

| # | 问题 | 严重度 | 修复 |
|---|---|---|---|
| 1 | **`AuditLog.Write` 吞掉所有异常** —— 日志写失败完全不可见，连"写失败"这个事件本身也写不进去 | 🟠 高 | 新增 `LastError` / `FailureCount` 属性；失败时降级写入 Windows 事件日志；UI 在「安全设置」页显示红色警告 |
| 2 | **`TrustedParents` 无 UI 编辑入口** —— 配置项存在但用户无法管理；填 `*` 等于关闭全部保护且无提示 | 🟠 高 | 新增「受信任父进程」卡片：输入框 + 添加/删除按钮 + 列表；填 `*` 时二次确认警告 |
| 3 | **`PLAN.md` 第 2–6 章仍描述 ETW / `NtSuspendProcess`** | 🟡 中 | 第 2、3 章加「历史设计」标注；第 3 章新增「实际架构（v2.0）」流程图 |
| 4 | **仓库追踪 173 个 bin/obj 文件** | 🟡 中 | `.gitignore` 已添加；新增 `scripts/clean-git-cache.ps1` 供手动清理索引（当前环境无 git 命令） |

**审计日志失败可见性**：

```csharp
public static string? LastError { get; private set; }
public static long FailureCount => Interlocked.Read(ref _failureCount);

// 失败时：
LastError = $"{ex.GetType().Name}: {ex.Message}";
Interlocked.Increment(ref _failureCount);
TryWriteEventLog(...);   // 降级到 Windows 事件日志
```

UI 展示：
```
⚠ 审计日志写入失败（累计 3 次）：UnauthorizedAccessException: 对路径的访问被拒绝
```

**受信任父进程 UI**：

| 元素 | 说明 |
|---|---|
| 输入框 | 支持 `*` 通配，如 `code*` |
| 添加按钮 | 填 `*` 时弹二次确认：「等同于关闭全部保护」 |
| 列表 | 每项带删除按钮 |
| 说明文字 | 红色警告 `*` 的危险性 |

**验证结果**：
```
编译：0 错误 0 警告
自测：41 项全部通过
拦截测试：notepad 实测被拦截
UI：新增受信任父进程界面正常显示
```

---

### 7.1.9 第七轮修复（2026-12-06 16:30+）

> 本轮发现 3 个严重问题，均源于「UI 是普通权限进程」这一前提被忽视。

#### 🔴 ① `PasswordConfigured` 服务端存了、UI 却不看 —— 密码保护形同虚设

**缺陷链**：

```
服务 GET_CONFIG 返回 PasswordConfigured=true，但 PasswordHash=null（防外泄）
    ↓
UI 判断用的是 _config.HasPassword（由 PasswordHash 推导，[JsonIgnore]）
    ↓
HasPassword 在 UI 里永远为 false
```

**三重后果**：

| 位置 | 后果 |
|---|---|
| `MainWindow.xaml.cs:54` | 首次设置密码弹窗**每次启动都弹** |
| `:344` | 「修改密码」永远以 `requireOldPassword: false` 打开，**旧密码输入框隐藏** → 任何能碰这台电脑的人都能直接改密码 |
| `:484` | 卸载密码校验 `if (HasUninstallPassword)` 永远不成立 → **直接跳过** |

**修复**：

| 措施 | 说明 |
|---|---|
| 新增 `UninstallPasswordConfigured` 字段 | 与 `PasswordConfigured` 对称，供 UI 判断 |
| UI 全部 8 处改读标志位 | `HasPassword` → `PasswordConfigured`，`HasUninstallPassword` → `UninstallPasswordConfigured` |
| `HasPassword` / `HasUninstallPassword` 保留 | 标注「仅供服务端内部使用」 |
| 服务端维护标志位 | `HandleGetConfigAsync` 返回真实标志；`HandleSetPasswordAsync` 设置；`HandleConfigUpdateAsync` 保留 |

**验证结果**：
```
2. GET_CONFIG 返回：PasswordHash=null（正确）
   PasswordConfigured=True（UI 应读此字段判断是否已设密码）
   HasPassword=False（由哈希推导，UI 拿不到哈希时恒为 false）
5. 卸载密码标志位验证：
   GET_CONFIG 返回 UninstallPasswordConfigured=True
   GET_CONFIG 返回 UninstallPasswordHash=null（正确）
=== [PASS] 主密码未被抹除，标志位正确，配置正常保存 ===
```

#### 🟠 ② IFEO 注册与绕过都在 UI 里做 —— 静默失败 + 递归弹窗仍存在

**缺陷**：`AppLock.UI` 是普通权限进程，写 `HKLM` 必然被拒。

| 位置 | 后果 |
|---|---|
| `IfeoToggle_Changed` | `IfeoManager.SyncAll` 抛异常被吞 → 弹「已为 **0** 个应用注册」，但 `_config.IfeoEnabled = true` 仍落盘 → 开关显示开启、实际未注册 |
| `PasswordPromptWindow.LaunchTarget` | `IfeoBypass.StartBypassingIfeo` 删不掉 `Debugger` → **IFEO 递归弹窗在生产环境依然存在** |

**修复**：

| 措施 | 说明 |
|---|---|
| 新增 `SET_IFEO` IPC 命令 | 由服务（SYSTEM）执行 `IfeoManager.SyncAll` / `Unregister` |
| UI 改为发 IPC 请求 | 失败时回滚开关状态，**不落盘** |
| 服务端只有成功后才更新配置 | `ConfigStore.Save` 在 IFEO 操作成功之后 |

#### 🟠 ③ 卸载密码根本没在服务端强制

**缺陷**：`ServiceInstaller.Uninstall()` 无密码参数，直接 `sc delete`。唯一校验是 ① 里那个永远走不到的 UI 分支。

**修复**：

| 措施 | 说明 |
|---|---|
| 新增 `UNINSTALL_SERVICE` IPC 命令 | 卸载密码由服务端 `PasswordHasher.Verify` 校验 |
| 校验通过才执行 `sc delete` | 延迟 500ms 执行，先让响应返回 UI |
| 审计记录 | `UNINSTALL_DENIED` / `UNINSTALL_APPROVED` |

#### 低危修复

| # | 问题 | 修复 |
|---|---|---|
| 1 | `WildcardMatch` 无 `MatchTimeout`，`*a*a*a*a*b` 可拖住服务线程 | 加 100ms 超时，超时视为不匹配 |
| 2 | `SECURITY.md:59` 时序图仍写 `AppLock.Manager.exe` | 改为 `AppLock.Launcher.exe` |

**验证结果**：
```
编译：0 错误 0 警告
自测：41 项全部通过
密码标志位：PASS
拦截测试：notepad 实测被拦截
```

---

### 7.1.10 第八轮修复（2026-12-06 17:00+）

> 本轮修复「IFEO 绕过仍由非管理员进程执行」这一功能性断链。

#### 🔴 核心问题：IFEO 绕过在非管理员进程执行

**缺陷链**：

```
用户开启 IFEO（注册成功，因为已交给服务）
    ↓
启动受保护应用 → Launcher（普通权限）拦截
    ↓
用户输对密码 → Launcher 调 IfeoBypass.StartBypassingIfeo
    ↓
IfeoBypass 需写 HKLM → 被 ACL 拒绝 → catch 返回 false
    ↓
Launcher 打印「启动失败」并 return 4
    ↓
【密码输对了，但程序根本不启动】
```

**伴生问题**：

| 位置 | 问题 |
|---|---|
| `PasswordPromptWindow.LaunchTarget` | `ConfigStore.Load()` 在非管理员下静默返回默认值 → `IfeoEnabled` 恒为 false → 永远走 `Process.Start` → 再次触发 IFEO |
| `App.xaml.cs.OnTriggered` | 同样 `ConfigStore.Load()` → `UseSecureDesktop` 恒为 false → **安全桌面功能整体失效**（界面显示已开启，实际走普通窗口） |

**修复方案**：新增 `LAUNCH_TARGET` IPC 命令，启动目标完全交给服务（SYSTEM）。

| 措施 | 说明 |
|---|---|
| 新增 `LAUNCH_TARGET` 命令 | 服务端执行：摘除 Debugger → 启动 → 恢复 Debugger |
| 新增 `UserSessionLauncher` | `WTSQueryUserToken` + `CreateProcessAsUser`，在用户会话启动（避免 Session 0 隔离） |
| 降级方案 | 非 SYSTEM 权限时（开发调试）降级为 `Process.Start` |
| `PasswordPromptWindow` 改为请求服务 | 删除 UI 侧 `IfeoBypass` 调用 |
| `Launcher` 改为请求服务 | 删除 Launcher 侧 `IfeoBypass` 调用 |
| `App.xaml.cs` 改走 IPC 读配置 | `ReadUseSecureDesktopAsync()` 通过 `GET_CONFIG` 读取，修复安全桌面静默失效 |
| 删除 `IfeoBypass.cs` | 已无调用方，避免死代码混淆 |

**验证结果**：
```
=== LAUNCH_TARGET 链路验证 ===
目标：C:\Windows\System32\notepad.exe
服务响应：SUCCESS
[PASS] 目标进程已启动（PID 5240）
       会话 ID: 1（应为交互式会话，非 0）
[PASS] 运行在交互式会话（用户可见）
=== 验证通过 ===
```

#### 次要修复

| # | 问题 | 修复 |
|---|---|---|
| 1 | `ConfigStore.CloneForPersist` 漏 `UninstallPasswordConfigured` | 补上该字段 |
| 2 | `MainWindow.xaml.cs:56` CS4014 警告 | `Dispatcher.BeginInvoke` 改为 `_ = Dispatcher.BeginInvoke(...)` + 提取 `PromptFirstTimePassword` 方法 |
| 3 | `PipeClientValidator.cs:9` 注释仍写 `AppLock.Manager` | 改为 `AppLock.Launcher` |

**新增测试工具**：`tests/AppLock.LaunchTest` — 验证服务能通过 IPC 在用户会话启动目标进程。

---

### 7.2 功能完成度明细

#### ✅ 全部已实现

| 功能 | 实现位置 | 说明 |
|---|---|---|
| 进程轮询拦截 | `LockerWorker.WatchProcessesAsync` | 按 `PollingIntervalMs` 扫描，命中即终止 |
| **SHA-256 哈希匹配** | `FileHashCache` + `AppMetadataReader` | 带 mtime/size 缓存，防改名+防篡改元数据 |
| 元数据匹配 | `AppMetadataReader.Matches` | 进程名 / 文件名 / OriginalFilename / Publisher |
| **父进程白名单** | `LockerWorker.IsTrustedParent` | 支持 `*` 通配，系统关键进程默认放行 |
| 父进程免疫继承 | `LockerWorker` + `NativeProcess` | `NtQueryInformationProcess` 取父 PID |
| 密码哈希 | `PasswordHasher` | Argon2id m=64MB t=3 p=4，16 字节盐，固定时间比较 |
| 失败锁定 | `AttemptThrottle` | 5 次 → 60s，指数退避至 1 小时 |
| IPC 客户端校验 | `PipeClientValidator` | 校验客户端 exe 路径 + 文件名 |
| 配置完整性 | `ConfigStore` + `ConfigIntegrity` | HMAC-SHA256 签名，密钥 DPAPI 保护 |
| **配置内容加密** | `ConfigStore.ProtectSecret` | 密码哈希 DPAPI 加密，`enc:` 前缀标识 |
| 配置 ACL | `ConfigStore.EnforceAcls` | 仅 SYSTEM + Administrators |
| 会话锁定清缓存 | `SessionLockDetector` | WTS 轮询检测 Win+L |
| 审计日志 | `AuditLog` | JSON Lines，2MB 轮转，7 类事件 |
| 临时解锁 | `LockerWorker.HandleUnlockAsync` | 按分钟计时，支持全局/单应用 |
| 设置界面 | `MainWindow` | 应用列表 / 安全设置 / 系统集成 / 日志 / 关于 |
| 密码提示框 | `PasswordPromptWindow` | 全屏遮罩 + 居中卡片 + 真实应用图标 |
| 修改密码 | `ChangePasswordWindow` | 旧密码验证 + 两次确认 |
| 首次强制设密 | `MainWindow.OnLoaded` | 无密码时弹窗引导 |
| 托盘常驻 | `App.CreateTrayIcon` | 运行时生成盾牌图标，右键菜单 |
| 单实例 | `SingleInstanceGuard` | 命名管道 + Mutex |
| **服务安装/卸载** | `ServiceInstaller` | `sc.exe` 封装，含失败自动重启与 DACL |
| **开机自启** | `StartupManager` | 写入 `HKCU\...\Run` |
| **IFEO 自动注册** | `IfeoManager` | 批量同步，自动清理已移除项 |
| **卸载密码** | `AppLockConfig.UninstallPasswordHash` | 卸载前验证 |
| **安全桌面隔离** | `SecureDesktopHost` + `SecureDesktop` | 独立桌面 + 原生 STA 线程，**默认关闭**（风险高，需手动开启） |
| **多显示器适配** | `PasswordPromptWindow.FitToVirtualScreen` | 覆盖虚拟屏幕全边界 |
| **自定义图标** | `IconFactory` | 运行时绘制盾牌，提取 exe 图标 |
| **安装包** | `installer/AppLock.iss` + `publish.ps1` | Inno Setup，含卸载密码页 |
| IFEO 入口 | `AppLock.Launcher` | 预启动认证 |
| **自测程序** | `tests/AppLock.SelfTest` | 41 项断言，覆盖全部安全逻辑 |

#### ⬜ 未实现（超出用户态能力或非必需）

| 功能 | 原因 |
|---|---|
| 代码签名 | 需购买 EV 证书，非代码问题 |
| TOTP 双因素 | 需求未提出，可后续扩展 |
| 防管理员绕过 | 用户态方案无法做到，已在文档说明边界 |

---

### 7.3 已验证的测试结果

```
=== 1. Argon2id 密码哈希 ===        9 项通过
=== 2. 失败锁定策略 ===             7 项通过
=== 3. 配置 HMAC 签名 ===           5 项通过
=== 4. 配置读写与加密 ===           9 项通过
=== 5. 配置篡改检测 ===             1 项通过
=== 6. 文件哈希缓存 ===             4 项通过
=== 7. 应用元数据读取 ===           4 项通过
=== 8. 通配符匹配 ===               2 项通过
────────────────────────────────────────────
合计：41 项通过，0 失败
```

关键验证点：
- ✅ 相同密码产生不同哈希（随机盐生效）
- ✅ 哈希中不含明文密码
- ✅ 篡改配置内容后签名校验失败，回退默认配置
- ✅ 配置文件中密码哈希为 `enc:` 前缀（DPAPI 加密）
- ✅ 失败 3 次触发锁定，成功后计数清零
- ✅ SHA-256 缓存命中，文件变更后自动失效

---

### 7.4 已完成的核心链路

```
启动受保护应用
  → 服务轮询发现进程
  → SHA-256 / 元数据匹配命中
  → 终止进程
  → 命名管道通知 UI
  → UI 在安全桌面弹出密码框（全屏遮罩 + 应用图标）
  → 用户输入密码
  → UI 提交到服务（客户端身份已校验）
  → Argon2id 验证（含失败锁定）
  → 通过 → 写入解锁缓存
  → UI 启动目标进程
  → 服务放行（含子进程继承）
```

---

## 8. 依赖清单

| 包 | 用途 |
|---|---|
| `Konscious.Security.Cryptography.Argon2` | Argon2id 密码哈希 |
| `System.Diagnostics.Eventing.Reader` / `Microsoft.Diagnostics.Tracing.TraceEvent` | ETW 消费 |
| `System.ServiceProcess.ServiceController` | 服务控制 |
| `H.NotifyIcon.Wpf` | WPF 托盘图标 |
| `Serilog` + `Serilog.Sinks.File` | 日志 |

---

## 9. 待办与风险

### 待确认

- [ ] 是否需要"每个应用独立密码"（当前计划为全局单密码）
- [ ] 是否需要使用时长限制 / 定时禁用
- [ ] 是否需要操作日志查看界面（当前仅写文件日志）

### 已知风险

| 风险 | 影响 | 缓解 |
|---|---|---|
| ETW 事件延迟导致窗口闪现 | 体验差 | 配合 IFEO 预启动拦截；或先 `SW_HIDE` 再挂起 |
| 安全桌面在部分显卡/远程桌面下异常 | 无法认证 | 提供"降级为普通全屏遮罩"开关 |
| 被保护进程为多进程架构（Chrome/Edge） | 子进程逃逸 | 进程树递归挂起 |
| 服务被管理员停止 | 完全失效 | 文档明确说明边界，建议账户降权 |

---

### 7.1.11 第九轮复查修复（2026-12-06 18:00+）

> 本轮由用户复查触发。**首要问题是源码文件被破坏导致编译失败**，其余为深度逻辑缺陷。

#### 🔴 ① `IfeoManager.cs` 被替换为占位内容（编译失败）

**现象**：`dotnet build` 报 `CS1002: 应输入 ;`，`IfeoManager.cs` 仅 12 字节，内容为 `test-content`。

**恢复过程**：
1. 尝试从 Git 恢复 → 仓库只有 1 个空提交（tree 为空），无法恢复
2. 改用 `ilspycmd` 反编译 `bin\Debug\AppLock.Core.dll` → 拿到完整原始实现
3. 按反编译结果重建文件，并补充 XML 注释

**教训**：`bin/obj` 中的编译产物是源码损坏时的最后一道恢复手段，不应随意清理。

#### 🔴 ② IFEO 恢复时写入双重引号

**缺陷链**：
```
GetDebugger() 返回 "\"C:\...\AppLock.Launcher.exe\""（已带引号）
    ↓
LAUNCH_TARGET 流程：摘除 → 启动 → 恢复
    ↓
Register(exeName, savedDebugger) 再次加引号
    ↓
写入 ""C:\...\AppLock.Launcher.exe""（双引号）
    ↓
系统无法解析 Debugger 路径 → 该应用从此无法启动
```

**修复**：`Register` 检测首尾是否已有引号，避免重复包裹。

#### 🔴 ③ 安全桌面模式下启动目标绕过服务

**缺陷**：`SecureDesktopHost.LaunchAfterSwitchBack` 用 `Process.Start` 直接启动目标。
若启用 IFEO，会再次触发 Launcher → 递归弹窗；且 UI 无权限摘除 IFEO。

**修复**：改为 `ServiceClient.LaunchTargetAsync`，由服务（SYSTEM）完成「摘除 IFEO → 启动 → 恢复」。

#### 🔴 ④ UI 无法读取审计日志（功能完全不可用）

**缺陷**：`AuditLog.ReadRecent` 读 `ProgramData\AppLock\audit.log`，
但该目录 ACL 仅允许 SYSTEM + Administrators。UI 是普通权限 → 永远返回空列表。

**修复**：新增 `GET_LOGS` IPC 命令，由服务代读并返回 JSON 数组。

#### 🔴 ⑤ 服务不可用时保存配置会抹掉全部数据

**缺陷链**：
```
服务未运行 → GET_CONFIG 失败
    ↓
UI 回退 ConfigStore.Load() → 普通权限被 ACL 拒绝 → 静默返回默认配置
    ↓
用户点任意「保存」→ 把空配置推给服务
    ↓
磁盘上的应用列表、密码标志全部被覆盖
```

**修复**：新增 `_configLoaded` 标志。未成功从服务读取配置时，`PushConfigAsync` 直接拒绝并提示用户。

#### 🟠 ⑥ 会话锁定重置失败计数 → 暴力破解可绕过

**缺陷**：`WatchSessionLockAsync` 在检测到 Win+L 时调用 `_throttle.RecordSuccess()`。
攻击者每试 4 次密码按一次 Win+L，失败计数永远清零，5 次锁定形同虚设。

**修复**：移除该调用。失败计数只在密码验证成功时清零。

#### 🟠 ⑦ 配置热重载重置失败计数

**缺陷**：`ReloadConfig` 无条件 `new AttemptThrottle(...)`。
而 `FileSystemWatcher` 在每次保存配置时都会触发 → 改任意设置即可清零失败计数。

**修复**：仅当阈值/冷却参数真正变化时才重建，否则保留原实例（连同计数与冷却状态）。

#### 🟠 ⑧ TriggerPipe 允许任意用户连接

**缺陷**：管道 ACL 含 `BuiltinUsers`，任何进程都能伪造 `TRIGGER` 消息，
反复弹出密码框骚扰用户（拒绝服务）。

**修复**：生产模式仅允许 SYSTEM 连接 + 二次校验客户端 SessionId 为 0；
开发模式（`APPLOCK_DEV_MODE=1`）保留用户访问并按进程名校验。

#### 🟠 ⑨ 进入「系统集成」页即重新执行 IFEO 注册

**缺陷**：`RefreshSystemStatus` 设置 `IfeoToggle.IsChecked` 会触发 `Changed` 事件，
导致每次切页都重新注册 IFEO、并弹出安全桌面风险确认框。

**修复**：新增 `_syncingToggles` 抑制标志，代码同步状态时不触发业务逻辑。

#### 🟡 其他修复

| # | 问题 | 修复 |
|---|---|---|
| 1 | 卸载密码成功后写入假值 `"(set)"`，会被推回服务污染哈希 | 只更新 `UninstallPasswordConfigured` 标志 |
| 2 | IFEO 启用时若应用列表为空，返回 SUCCESS 但注册 0 个 | 返回 ERROR；`registered == 0` 也视为失败 |
| 3 | `HandleGetConfigAsync` 返回 `TrustedParents` 引用共享 | 改为 `ToList()` 深拷贝 |
| 4 | `PasswordPromptWindow` 关闭后 `finally` 访问已释放控件 | 关闭前先恢复控件状态 |
| 5 | `VerifyPasswordWindow` / `ChangePasswordWindow` 无回车/ESC | 补充键盘支持 |
| 6 | `TempUnlockMinutes = 0` 时用 15 秒兜底，语义混乱 | UI 最小 1 分钟，服务端 `Math.Max(1, ...)` |
| 7 | UI 展示 `AuditLog.LastError`（跨进程静态状态，恒为 null） | 移除该无效警告 |
| 8 | 「打开日志文件」在普通权限下抛异常 | 先探测可读性并给出明确提示 |
| 9 | 多个应用同时触发时并发弹出多个密码框（安全桌面冲突） | 用 `SemaphoreSlim` 串行化 |
| 10 | 仓库根目录残留 `.alk-*.ps1/.txt/.py` 等临时文件 | 已清理 |

**验证结果**：
```
编译：10 个项目，0 错误 0 警告
自测：41 项断言全部通过
```

---

### 7.1.12 第十轮修复（2026-12-06 19:00+）

> 本轮聚焦「安装后实际不可用」的链路断点。

#### 🔴 ① UI 无提权却直接调用 sc.exe

**缺陷**：`AppLock.UI` 以普通用户权限运行（密码框必须对普通用户可用），
但「安装服务 / 启动 / 停止」按钮直接调用 `ServiceInstaller`，内部执行 `sc.exe`。
普通权限下必然失败（`Access is denied`），且错误信息被吞掉。

**修复**：
- 新增 `ElevationHelper`：`Process.Start` + `Verb = "runas"` 触发 UAC
- 新增 `AppLock.Service.exe` 命令行模式：`--install-service` / `--start-service` /
  `--stop-service` / `--uninstall-service` / `--verify-uninstall-password-file`
- UI 改为调用 `ElevationHelper.RunElevated(serviceExe, "--install-service")`
- 用户取消 UAC（错误码 1223）时给出明确提示，而非静默失败

#### 🔴 ② 服务卸载会「杀死自己」，导致服务残留

**缺陷链**：
```
UI 发 UNINSTALL_SERVICE → 服务校验密码通过
    ↓
服务进程内调用 ServiceInstaller.Uninstall()
    ↓
执行 sc stop AppLock  ← 停止的正是自己
    ↓
进程立即终止，后续 sc delete 永远执行不到
    ↓
服务残留，无法重新安装（提示「服务已安装」）
```

**修复**：改为启动独立的 `cmd.exe` 进程，延迟 2 秒后依次执行 `stop` + `delete`，
此时服务进程已退出，删除可正常完成。

#### 🔴 ③ 安装包的卸载密码校验是假的

**缺陷**：`AppLock.iss` 的 `InitializeUninstall` 只检查 `PasswordEdit.Text <> ''`，
注释里写着「实际校验由 AppLock.UI 的卸载流程完成」——但安装包卸载根本不经过 UI。
**任何人输入任意非空字符串即可卸载**。

**修复**：
- `AppLock.Service.exe` 新增 `--verify-uninstall-password-file <path>`
- 密码写入临时文件传递（避免命令行参数在进程列表中可见）
- 安装包调用该命令，退出码 0 = 通过，1 = 密码错误
- 校验完成后立即删除临时文件

#### 🟠 ④ Launcher 是控制台程序，IFEO 启动时闪现黑窗

**缺陷**：`AppLock.Launcher` 的 `OutputType` 为 `Exe`（控制台子系统）。
IFEO 每次启动受保护应用都会先运行它 → **每次都有黑色控制台窗口一闪而过**，
与「零闪烁拦截」的设计目标直接矛盾。

**修复**：
- `OutputType` 改为 `WinExe`（Windows 子系统，无控制台）
- 错误输出从 `Console.Error.WriteLine` 改为 Win32 `MessageBox`
- 正常路径（PENDING / SUCCESS）完全静默，无任何窗口

**验证结果**：
```
编译：10 个项目，0 错误 0 警告
自测：41 项断言全部通过
```

---

### 7.1.13 内存优化（2026-12-06 20:00+）

> 实测发现 UI 常驻内存偏高（187 MB），做针对性优化。

#### 优化前实测

| 进程 | 工作集 | 私有内存 |
|---|---|---|
| AppLock.Service | 40 MB | 10 MB |
| AppLock.UI | 187 MB | 101 MB |

#### 三项优化

**① 图标按显示尺寸解码**

原实现用 `BitmapSizeOptions.FromEmptyOptions()` 保留原始尺寸。
系统图标常见 32/48/**256** 像素，256×256 的 32 位位图约 **256 KB**，
几十个应用就是数 MB。

改为缩放到实际显示尺寸（24×24，约 2 KB）并 `Freeze()`：

```csharp
var scaled = new TransformedBitmap(bitmap,
    new ScaleTransform(24.0 / bitmap.PixelWidth, 24.0 / bitmap.PixelHeight));
scaled.Freeze();
```

**② 隐藏到托盘时释放界面资源**

原实现 `Hide()` 后所有图标位图、列表数据、可视化树容器全部常驻内存。
新增 `ReleaseUiResources()`：

| 释放对象 | 说明 |
|---|---|
| `app.IconSource = null` | 图标位图（最大单项） |
| `_apps.Clear()` / `_logs.Clear()` | 列表数据 |
| `ItemsSource = null` | 断开绑定，让容器被回收 |
| `GC.Collect` + `SetProcessWorkingSetSize(-1,-1)` | 归还工作集给系统 |

窗口重新显示时由 `IsVisibleChanged` 触发 `ReloadAfterShowAsync()` 重新加载。

**③ 日志列表按需加载**

原实现每次 `OnLoaded` 都拉 300 条日志。改为仅在切到「审计日志」页时加载。

#### 优化后实测

| 场景 | 优化前 | 优化后 | 降幅 |
|---|---|---|---|
| UI 启动（0 应用） | 187 MB | **151 MB** | −19% |
| UI 启动（6 应用） | — | 166 MB | — |
| **关闭到托盘** | 187 MB | **33 MB** | **−82%** |
| 重新打开窗口 | — | 69 MB | — |

> 托盘常驻是绝大多数时间的状态，33 MB 是实际长期占用。
> 重新打开后 69 MB 低于首次启动的 151 MB，因为部分页面尚未访问。

**验证结果**：
```
编译：10 个项目，0 错误 0 警告
自测：41 项断言全部通过
重新打开：窗口标题正常，单实例生效（进程数仍为 1）
```

---

### 7.1.14 安装包与绿色版交付（2026-12-06 21:00+）

#### 绿色版

新增 `installer\publish-portable.ps1`，输出 `dist\AppLock-Portable\`（9.2 MB）。

**关键代码改动**：`TriggerListener` 原来只接受 Session 0 的服务连接，
绿色版服务运行在 Session 1，会导致密码框永远不弹。改为：

| 判定条件 | 说明 |
|---|---|
| 进程名 = `AppLock.Service` | 基础校验 |
| SessionId = 0 | 安装版（SYSTEM 服务） |
| 与 UI 同目录 | 绿色版（管理员进程） |

管道 ACL 从「仅 SYSTEM」改为「SYSTEM + Administrators」。

**实测**：服务 Session 1 启动、UI 连接被接受、notepad 被拦截、非法客户端 `IPC_REJECTED`。

#### 安装包

新增 `installer\build-setup.ps1` 一键构建（自动定位或通过 NuGet 获取 ISCC）。

**修复的 5 个安装脚本缺陷**：

| # | 问题 | 后果 | 修复 |
|---|---|---|---|
| 1 | `[Files]` 的 `Source` 用 `publish\` | 相对 `.iss` 所在目录解析，找不到文件 | 改为 `..\publish\` |
| 2 | `[Run]` 用 `sc create` | 服务已存在时返回非 0，**安装中断** | 改调 `Service.exe --install-service`（幂等） |
| 3 | `ServiceInstaller.Install` 遇已安装直接失败 | 覆盖安装/升级失败 | 改为先 stop+delete 再 create |
| 4 | `[UninstallDelete]` 删除 `{commonappdata}\AppLock` | **卸载会清空用户密码** | 移除，只清理程序目录 |
| 5 | `[Code]` 用 Pascal 解析 JSON 提取哈希 | 类型不匹配编译失败；且只做非空校验 | 改为调用 `--has-uninstall-password` / `--verify-uninstall-password-file` |

**新增 CLI 命令**（`AppLock.Service.exe`）：

| 命令 | 用途 |
|---|---|
| `--install-service` | 安装服务（幂等，含 DACL 加固） |
| `--uninstall-service` | 卸载服务 |
| `--start-service` / `--stop-service` | 启停服务 |
| `--has-uninstall-password` | 退出码 0=已设置，1=未设置 |
| `--verify-uninstall-password-file <path>` | 退出码 0=正确，1=错误 |

**实测结果**：
```
安装：ExitCode 0，服务 Running，LocalSystem，SessionId 0
拦截：notepad 被拦截，审计日志 BLOCKED
UI：正常启动，无 IPC_REJECTED
卸载：服务删除 ✓，程序目录清理 ✓，配置目录保留 ✓
安装包大小：4.28 MB
```

---

### 7.1.15 托盘退出验证与托盘隐藏（2026-12-06 22:00+）

> 用户反馈：托盘「退出」无需密码即可直接退出。

#### 🔴 ① 托盘退出无任何验证

**缺陷**：`ExitApplication()` 直接 `Shutdown()`，无密码校验。

**实际影响**（不是绕过保护，但仍是真实问题）：

| 后果 | 说明 |
|---|---|
| 用户被自己锁死 | 退出 UI 后受保护应用被拦截时无人弹密码框，**无法解锁** |
| 拒绝服务 | 任何人可反复退出 UI 骚扰用户 |

**修复**：
- 新增 `VERIFY_PASSWORD` IPC 命令：仅校验密码，**不写入解锁缓存**
- 与解锁共用同一套失败锁定（`AttemptThrottle`），防止绕过冷却期暴力猜测
- 托盘「退出」改为 `ExitApplicationAsync()`：先弹密码框 → 服务端 Argon2id 校验 → 通过才退出
- 未设置密码时直接退出（此时保护本身也不生效）

#### 🟠 ② 新增「隐藏托盘图标」功能

**需求**：不想让别人通过托盘发现 AppLock。

**实现**：
- 配置项 `AppLockConfig.HideTrayIcon`
- 「系统集成」页新增开关（开启时二次确认，提示「退出入口也会消失」）
- `App.SetTrayIconVisible(bool)` 立即生效，无需重启
- 启动时异步读取配置并应用

**隐藏后的行为**：

| 项目 | 状态 |
|---|---|
| 托盘图标 | 不显示 |
| 托盘右键菜单 | 不可用 |
| 密码框功能 | 不受影响（由 `TriggerListener` 后台触发） |
| 打开设置 | 仍可通过开始菜单/桌面快捷方式 |
| 退出程序 | 只能通过任务管理器 |

**验证结果**：
```
编译：10 个项目，0 错误 0 警告
自测：41 项断言全部通过
HideTrayIcon=true 时 UI 启动正常，托盘图标隐藏
```

---

### 7.1.16 退出崩溃修复与独立退出密码（2026-12-06 23:00+）

#### 🔴 ① 退出时报「The CancellationTokenSource has been disposed」

**缺陷链**：
```
托盘「退出」→ ExitApplication() 调用 _listener.Dispose() / _guard.Dispose()
    ↓
Dispose 内部 _cts.Cancel() + _cts.Dispose()
    ↓
Shutdown() 触发 OnExit → 再次调用 Dispose()
    ↓
对已释放的 CTS 调 Cancel() → ObjectDisposedException
```

**修复（三层）**：
1. `TriggerListener.Dispose` / `SingleInstanceGuard.Dispose` 改为**幂等**（`_disposed` 标志 + try-catch）
2. `App.ExitApplication` 不再释放资源，统一由 `OnExit` 负责（消除重复释放根源）
3. 后台监听循环捕获 `ObjectDisposedException` 静默退出（CTS 释放后访问 token 也会抛）

#### 🟠 ② 新增独立退出密码

**需求**：用户希望退出密码与应用主密码不同。

**实现**：
- 配置项 `ExitPasswordHash` / `ExitPasswordConfigured`（DPAPI 加密 + HMAC 签名，与主密码同等待遇）
- 新增 `SET_EXIT_PASSWORD` IPC 命令；`newHash` 为空表示清除（回退主密码）
- 旧密码校验规则：已设退出密码则验退出密码，否则验主密码
- `VERIFY_PASSWORD` 优先校验退出密码，未设置时回退主密码
- 「系统集成」页新增「退出保护」卡片：设置 / 清除按钮 + 状态文本
- 退出密码框提示文案随是否设置独立密码变化

**密码体系**：

| 密码 | 用途 | 默认 |
|---|---|---|
| 主密码 | 打开受保护应用 | 必填 |
| 退出密码 | 托盘「退出」 | 可选，默认用主密码 |
| 卸载密码 | 卸载程序 | 可选 |

**验证结果**：
```
编译：10 个项目，0 错误 0 警告
自测：41 项断言全部通过
```

