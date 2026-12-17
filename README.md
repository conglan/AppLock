# AppLock · Windows 应用锁

为指定应用程序增加独立的二次认证：打开受保护应用时需输入"应用锁密码"，验证通过才放行。

## 文档

- [使用指南（USAGE.md）](docs/USAGE.md) — 安装、配置、日常使用、故障排查
- [项目计划（PLAN.md）](docs/PLAN.md) — 需求、架构、技术要点、里程碑、安全边界
- [安全改造记录（SECURITY.md）](docs/SECURITY.md) — 相对参考项目的安全加固说明

## 技术栈

C# / .NET 8 · WPF + WPF-UI（Fluent / Mica）· Windows 服务（SYSTEM）· 命名管道 IPC · Argon2id

## 项目结构

```
AppLock/
├─ AppLock.slnx
├─ .gitignore
├─ docs/
│  ├─ USAGE.md             # 使用指南（安装/配置/故障排查）
│  ├─ PLAN.md              # 项目计划（含实现与设计差异说明）
│  └─ SECURITY.md          # 安全改造记录
├─ src/
│  ├─ AppLock.Core/        # 共享库：配置、密码、IPC 协议、元数据匹配、日志
│  ├─ AppLock.Service/     # Windows 服务：进程监控、IPC 服务端、失败锁定
│  ├─ AppLock.UI/          # WPF：设置界面、密码提示框
│  └─ AppLock.Launcher/    # IFEO 预启动入口（可选）
├─ tests/
│  ├─ AppLock.SelfTest/        # 核心逻辑自测（全部断言）
│  ├─ AppLock.IpcTest/         # IPC 配置读写验证
│  ├─ AppLock.DesktopProbe/    # 安全桌面 API 探测
│  └─ AppLock.SecureDesktopTest/ # 安全桌面完整流程
├─ scripts/
│  ├─ dev-run.ps1          # 开发调试启动（含 APPLOCK_DEV_MODE）
│  ├─ dev-stop.ps1         # 停止调试进程
│  ├─ intercept-test.ps1   # 端到端拦截测试
│  ├─ e2e-test.ps1         # 环境检查
│  └─ clean-git-cache.ps1  # 清理 Git 索引中的 bin/obj
└─ installer/              # Inno Setup 安装脚本
```

## 快速开始

```powershell
# 编译
dotnet build

# 运行 UI（调试模式，服务需另行启动）
dotnet run --project src/AppLock.UI

# 以控制台方式运行服务（调试）
dotnet run --project src/AppLock.Service
```

### 安装为 Windows 服务（需管理员）

```powershell
# 服务名使用中性命名（SecHostSvc / Security Host Service），避免在 services.msc 和任务管理器里被一眼认出
sc.exe create SecHostSvc binPath= "C:\Program Files\AppLock\AppLock.Service.exe" start= auto DisplayName= "Security Host Service"
sc.exe description SecHostSvc "维护系统安全组件的运行状态。"
sc.exe failure SecHostSvc reset= 86400 actions= restart/5000/restart/10000/restart/30000
sc.exe start SecHostSvc
```

## 当前状态

### 全部功能已完成

| 模块 | 功能 |
|---|---|
| **拦截** | 进程轮询、SHA-256 哈希匹配、元数据匹配、父进程白名单、进程树终止 |
| **密码** | Argon2id（64MB/3轮/4并行）、随机盐、固定时间比较、失败锁定指数退避 |
| **IPC** | 客户端 exe 路径校验、设置授权令牌、管道 ACL、密码 Base64 传输 |
| **配置** | 单文件签名信封、HMAC-SHA256、DPAPI 内容加密、目录 ACL、篡改检测 |
| **策略包** | 全部或选中应用/时段/设置 JSON 导入导出，导入前显示覆盖预览，不包含密码与解密状态 |
| **应用组织** | 搜索、自定义分组、分组筛选、批量启用/停用/移除，分组随策略包导入导出 |
| **应用时段** | 应用级自定义维护窗口，工作日/每天/周末快捷预设 |
| **使用限制** | 按应用设置每日累计运行上限，达到后当天锁定 |
| **部署检查** | 系统、会话、权限、服务、IPC 和安全桌面兼容性检查，支持生成无密码诊断包 |
| **版本更新** | 检查 GitHub Release 并打开发布页，不自动下载或执行安装包 |
| **密码恢复** | 可选一次性恢复码，恢复后自动失效，不写入策略包 |
| **会话** | Win+L 自动清空缓存、临时解锁（全局/单应用） |
| **UI** | 五页设置界面、居中密码框（跟随鼠标所在屏）、真实应用图标、托盘常驻、首次强制设密 |
| **系统集成** | 服务安装/卸载、开机自启、IFEO 自动注册、卸载密码 |
| **增强** | 多显示器适配、自定义托盘图标、安全桌面隔离（默认关闭，需手动开启） |
| **交付** | Inno Setup 安装包脚本、一键发布脚本 |
| **测试** | 核心自测、UI 冒烟、安全桌面验证已通过 |

### 验证结果

```
编译：5 个项目，0 错误 0 警告
自测：全部断言通过
UI 冒烟：全部通过
安全桌面：真实切换与恢复通过
端到端：notepad.exe 实测被拦截并终止，审计日志记录 BLOCKED
安全桌面：实测可用（CreateDesktop + 原生 STA 线程 + 真实密码框）
运行：UI 实测可启动，配置加密与签名已验证
```

### 未实现（超出用户态能力）

- 代码签名（需 EV 证书）
- TOTP 双因素（需求未提出）
- 防管理员绕过（用户态方案无法做到）

> 详细完成度见 [PLAN.md 第 7 节](docs/PLAN.md#7-里程碑计划)。

## 打包发布

### 发布到 GitHub Releases（推荐）

仓库已配置流水线 [.github/workflows/release.yml](.github/workflows/release.yml)，推一个 tag 即自动构建并创建 Release：

```powershell
git tag v1.0.0
git push origin v1.0.0
```

流水线会在 `windows-latest` 上依次执行：核心逻辑自测 → 发布三个项目 → 编译 Inno Setup 安装包 → 打包自包含绿色版 → 生成 SHA256 校验和 → 创建 Release 并上传附件。

也可以在 GitHub 页面手动触发：**Actions → Release → Run workflow**，填写版本号（如 `1.2.0`），可勾选「创建为草稿」。

每次 Release 包含：

| 文件 | 说明 |
|---|---|
| `AppLock-Setup-<版本>.exe` | 安装版（框架依赖，目标机器需 .NET 8 Desktop Runtime） |
| `AppLock-<版本>-portable-x64.zip` | 绿色版（自包含运行时，解压即用） |
| `SHA256SUMS.txt` | 两个附件的 SHA-256 校验和 |

版本号格式：`v1.2.3`（正式）或 `v1.2.3-rc.1`（含 `-` 会自动标记为预发布）。版本号会通过 `iscc /DAppVersion=` 传给 `AppLock.iss`，无需手改脚本。

### 本地手工打包

```powershell
# 1. 生成发布文件（框架依赖）
.\installer\publish.ps1

# 2. 用 Inno Setup 编译安装包
iscc installer\AppLock.iss

# 或者一键：发布 + 定位 ISCC + 编译安装包
.\installer\build-setup.ps1 -Version 1.0.0

# 绿色版（加 -SelfContained 内置 .NET 运行时）
.\installer\publish-portable.ps1 -SelfContained
```

## 测试

```powershell
# 核心逻辑自测（全部断言）
dotnet run --project tests/AppLock.SelfTest

# UI 冒烟测试（CI 模式，不依赖前台窗口权限）
dotnet run --project tests/AppLock.UiSmokeTest -- --ci

# 端到端拦截测试（需管理员权限）
.\scripts\intercept-test.ps1

# 安全桌面 API 探测
dotnet run --project tests/AppLock.DesktopProbe

# 安全桌面完整流程（真实显示密码框）
dotnet run --project tests/AppLock.SecureDesktopTest

# 环境检查
.\scripts\e2e-test.ps1
```

## 安全边界

本工具防护"懂技术但**非管理员**"的用户。持有本地管理员权限者可绕过任何用户态方案。
建议配套：日常账户降权 + 独立管理员账户 + BitLocker。

## 致谢

架构参考 [osmanonurkoc/SecureAppLocker](https://github.com/osmanonurkoc/SecureAppLocker)（MIT License），
密码学、IPC 鉴权、失败锁定等安全层已重写。
