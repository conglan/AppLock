# AppLock 使用指南

> 面向最终用户与开发者。安装、配置、日常使用、故障排查。

---

## 一、这是什么

给指定的 Windows 应用加一道**独立的密码锁**。

打开受保护的应用（如微信、游戏、浏览器）时，会先弹出密码框，
输入正确密码才放行。Windows 登录密码只能保护"进入系统"这一道门，
AppLock 保护的是"打开某个应用"这一道门。

**能防住**：家人/室友/同事用你的电脑打开特定应用。
**防不住**：持有本地管理员权限的人（用户态方案无法做到，见文末「安全边界」）。

---

## 二、快速开始（开发者 / 从源码运行）

### 2.1 环境要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11（x64） |
| .NET SDK | 8.0 或更高 |
| 权限 | 安装服务需要管理员权限 |

### 2.2 编译

```powershell
cd E:\Github\AppLock
dotnet build
```

预期输出：`10 个项目，0 错误 0 警告`。

### 2.3 开发调试（推荐先跑这个）

```powershell
.\scripts\dev-run.ps1
```

这个脚本会：
1. 编译全部项目
2. 以**开发模式**启动服务（设置 `APPLOCK_DEV_MODE=1`，允许 bin 目录的 UI 连接）
3. 启动 UI

停止：

```powershell
.\scripts\dev-stop.ps1
```

> ⚠️ 开发模式下服务以**当前用户身份**运行（不是 SYSTEM），
> 因此「安装服务」等需要管理员权限的功能不可用，但拦截/密码/配置功能完全可用。

### 2.4 手动运行（分两个终端）

```powershell
# 终端 1：服务（开发模式）
$env:APPLOCK_DEV_MODE = "1"
dotnet run --project src/AppLock.Service

# 终端 2：UI
dotnet run --project src/AppLock.UI
```

---

## 三、正式安装（打包成安装包）

### 3.1 一键构建（推荐）

```powershell
.\installer\build-setup.ps1
```

脚本会自动：
1. 发布三个项目到 `publish\`
2. 定位 `ISCC.exe`（系统安装的 Inno Setup，或 NuGet 包 `Tools.InnoSetup`）
3. 编译安装包

输出：`installer\output\AppLock-Setup-1.0.0.exe`（约 4.3 MB）

> 若系统未安装 Inno Setup，脚本会自动通过 NuGet 获取编译器，无需手动下载。

### 3.2 手动构建

```powershell
# 1. 生成发布文件
.\installer\publish.ps1

# 2. 编译安装包（需先安装 Inno Setup 6/7）
iscc installer\AppLock.iss
```

### 3.3 安装

双击 `AppLock-Setup-1.0.0.exe`，按向导完成。安装程序会自动：
- 复制文件到 `C:\Program Files\AppLock\`
- 创建并启动 Windows 服务 `AppLock`（SYSTEM 权限，Session 0）
- 创建开始菜单快捷方式

可选任务：
- **开机自动启动 AppLock**：登录后自动启动 UI（推荐勾选）
- **启用预启动拦截（IFEO）**：零闪烁拦截（默认不勾选，见 5.3）

### 3.4 卸载

控制面板 → 程序 → 卸载 AppLock。

- 若设置了卸载密码，会要求输入密码（真实 Argon2id 校验）
- 服务会被停止并删除
- 程序目录会被清理
- **配置目录 `C:\ProgramData\AppLock` 会保留**（含密码哈希，避免误删）
  如需彻底清除，手动删除该目录

### 3.5 安装包实测结果

```
安装：ExitCode 0，服务状态 Running，StartName LocalSystem，SessionId 0
拦截：notepad.exe 被拦截，审计日志记录 BLOCKED
UI：正常启动，无 IPC_REJECTED
卸载：服务已删除，程序目录已清理，配置目录保留
```

---

## 三之二、绿色版（免安装）

不想装服务、只想快速试用时用绿色版。

### 打包

```powershell
# 框架依赖版（约 9 MB，目标机器需装 .NET 8 Desktop Runtime）
.\installer\publish-portable.ps1

# 自包含版（约 150 MB，无需装 .NET）
.\installer\publish-portable.ps1 -SelfContained
```

输出：`dist\AppLock-Portable\`

### 使用

1. 把整个 `dist\AppLock-Portable` 目录复制到目标机器任意位置
2. 双击 **`启动.bat`**（会弹 UAC，点「是」）
3. 首次启动设置密码，然后添加受保护应用
4. 停止：双击 **`停止.bat`**

### 绿色版与安装版的区别

| 项目 | 安装版 | 绿色版 |
|---|---|---|
| 安装方式 | Inno Setup 安装包 | 解压即用 |
| 服务 | 注册为 Windows 服务（SYSTEM，Session 0） | 以管理员身份后台运行（Session 1） |
| 开机自启 | 安装时勾选 | 手动把 `启动.bat` 快捷方式放入 `shell:startup` |
| 配置位置 | `C:\ProgramData\AppLock` | **相同**（两者共用配置） |
| 卸载 | 控制面板卸载 | 删除目录 + 删除 `C:\ProgramData\AppLock` |
| 防绕过强度 | 较强（服务在 Session 0，普通用户无法停止） | 较弱（服务是管理员进程，可被任务管理器结束） |

> ⚠️ 绿色版的服务以**管理员身份**运行在用户会话中，
> 因此「系统集成」页的「安装服务」按钮不需要使用。
> 若追求更强的防绕过能力，请使用安装版。

### 绿色版验证结果（实测）

```
服务启动：Session 1，41.8 MB
UI 启动：正常，标题「AppLock · 应用锁」
IPC 连通：UI 连接被接受（无 IPC_REJECTED）
拦截测试：notepad.exe 被拦截，审计日志记录 BLOCKED
非法客户端：IPC_REJECTED（安全校验生效）
```

---

## 四、日常使用

### 4.1 首次启动：设置密码

第一次打开 AppLock 会强制要求设置密码。

- 密码至少 6 位
- 使用 Argon2id（64MB 内存 / 3 轮 / 4 并行）加盐哈希存储，**无法还原**
- **忘记密码无法找回**，只能重装（且需要卸载密码）

### 4.2 添加受保护应用

1. 打开 AppLock（托盘图标或开始菜单）
2. 左侧「受保护应用」→ 点击「添加应用」
3. 选择一个或多个 `.exe`
4. 自动保存

添加时会记录：
- **SHA-256 文件哈希**（防改名 + 防篡改）
- **原始文件名**（防改名）
- 显示名称、图标

### 4.3 使用受保护应用

1. 双击受保护应用
2. 应用被立即终止，弹出全屏密码框
3. 输入密码
4. 验证通过 → 应用自动启动
5. 在「临时解锁时长」内（默认 10 分钟）再次打开不再询问

### 4.4 各页面说明

| 页面 | 作用 |
|---|---|
| **受保护应用** | 添加/移除应用，查看保护状态 |
| **安全设置** | 临时解锁时长、失败锁定阈值、扫描间隔、受信任父进程、审计日志开关 |
| **系统集成** | 安装/卸载服务、开机自启、托盘隐藏、IFEO、卸载密码、退出密码、安全桌面 |
| **审计日志** | 查看 BLOCKED / UNLOCK / INVALID_PASSWORD 等事件 |
| **关于** | 版本与说明 |

### 4.5 托盘图标

关闭主窗口后程序仍在托盘运行（密码框需要它）。

- 左键单击：打开设置
- 右键 → 退出：**需要输入密码**（防止他人随意退出导致受保护应用无法解锁）

> ⚠️ 退出 UI 后，受保护应用被拦截时无人弹密码框，**你自己也会被锁死**。
> 因此退出必须验证密码。

**退出用哪个密码？**

| 情况 | 退出时验证 |
|---|---|
| 未设置独立退出密码（默认） | 应用锁**主密码** |
| 已设置独立退出密码 | **退出密码**（与主密码无关） |

设置位置：「系统集成」页 → 「退出保护」卡片。
- 「设置退出密码」：新建独立退出密码
- 「清除（用主密码）」：删除独立退出密码，回退为主密码

### 4.6 隐藏托盘图标

「系统集成」页 → 「托盘图标」→ 开启「隐藏托盘图标」。

**作用**：他人无法通过托盘菜单发现或操作 AppLock。

| 项目 | 隐藏后 |
|---|---|
| 托盘图标 | 不显示 |
| 托盘右键菜单 | 不可用（含「退出」） |
| 密码框功能 | **完全不受影响** |
| 打开设置 | 仍可通过开始菜单/桌面快捷方式 |
| 退出程序 | 只能通过任务管理器结束进程 |

> 适合「不想让别人知道电脑上装了应用锁」的场景。
> 若需要随时退出，建议保持托盘可见。

---

## 五、关键设置说明

### 5.1 临时解锁

| 设置 | 说明 |
|---|---|
| 临时解锁时长 | 解锁后 N 分钟内不再询问（默认 10 分钟，最小 1 分钟） |
| 临时解锁对所有应用生效 | 开启：解锁一次，所有受保护应用都放行<br>关闭：只放行刚解锁的那个应用 |

> 解锁状态**只存在服务内存**，服务重启或 Win+L 锁屏即失效。

### 5.2 失败锁定

| 设置 | 说明 |
|---|---|
| 连续失败阈值 | 默认 5 次 |
| 基础冷却时长 | 默认 60 秒 |

冷却时长按轮次指数增长：60s → 120s → 240s → … 上限 1 小时。

> 失败计数**只在密码正确时清零**。Win+L 锁屏、改配置都不会清零。

### 5.3 IFEO 预启动拦截（可选）

**作用**：在应用启动**之前**就拦截，完全无闪烁。

**代价**：
- 需要写 `HKLM` 注册表（由服务以 SYSTEM 权限执行）
- IFEO 按**文件名**匹配，改名即可绕过 → 仍需服务轮询兜底
- 每次启动受保护应用都会先运行 `AppLock.Launcher.exe`

**建议**：追求体验时开启；只求安全时保持关闭（轮询已足够）。

### 5.4 安全桌面（高级，默认关闭）

**作用**：在独立桌面上显示密码框，阻断截图工具与输入模拟。

**风险**：
- 会接管整个屏幕
- 远程桌面、多显示器、部分显卡驱动下可能异常
- 极端情况导致黑屏

**黑屏自救**：
1. `Ctrl + Alt + Del` → `Esc`
2. `Win + Ctrl + Shift + B`（重启显卡驱动）
3. `Ctrl + Shift + Esc` → 文件 → 运行新任务 → `explorer.exe`

**建议**：普通全屏遮罩已能防住绝大多数场景，非必要不开启。

### 5.5 受信任父进程

某些应用由系统服务（如 `svchost`）启动，属于正常系统行为。
默认放行 `svchost` / `services` / `taskhostw`。

> ⚠️ **不要添加 `explorer`**。用户双击图标启动应用时父进程就是 explorer，
> 放行它等于关闭全部保护。
>
> ⚠️ **不要填 `*`**。这会让所有父进程启动的应用都被放行，等同于关闭保护。

### 5.6 卸载密码

设置后，卸载 AppLock 需要输入该密码（安装包卸载与 UI 卸载都会校验）。

### 5.7 退出密码（可选）

默认情况下，托盘「退出」验证**主密码**。若希望退出密码与应用密码不同，
可在「系统集成」页 → 「退出保护」中设置独立退出密码。

| 密码 | 用途 | 默认 |
|---|---|---|
| 主密码 | 打开受保护应用 | 必填 |
| 退出密码 | 托盘「退出」 | 可选，默认用主密码 |
| 卸载密码 | 卸载程序 | 可选 |

**旧密码校验规则**（设置/修改退出密码时）：
- 已设退出密码 → 验证当前退出密码
- 未设退出密码 → 验证主密码

> 三个密码相互独立，均使用 Argon2id 哈希存储，忘记均无法找回。

---

## 六、故障排查

### 6.1 UI 显示「未连接到服务」

服务未安装或未运行。

```powershell
# 检查服务状态
Get-Service AppLock

# 启动服务（管理员）
sc.exe start AppLock
```

或在 UI 的「系统集成」页点击「安装服务」。

### 6.2 点击「安装服务」没反应 / 提示权限不足

UI 是普通权限，安装服务需要管理员权限，会弹出 UAC 提示。
若 UAC 被取消，会提示「操作已取消（需要管理员权限）」。

也可以手动以管理员身份运行：

```powershell
# 管理员 PowerShell
cd "C:\Program Files\AppLock"
.\AppLock.Service.exe --install-service
```

### 6.3 受保护应用没被拦截

按顺序检查：

1. **总开关是否开启**（左侧「启用保护」）
2. **应用是否在列表中且状态为「启用」**
3. **父进程是否被误放行**（检查「受信任父进程」是否含 `explorer` 或 `*`）
4. **服务是否运行**（`Get-Service AppLock`）
5. **查看审计日志**是否有 `BLOCKED` 记录

### 6.4 输入正确密码仍无法启动应用

检查审计日志是否有 `UNLOCK` 记录。

- 有 `UNLOCK` 但应用没起来 → 服务启动目标失败（查看 Windows 事件日志）
- 无 `UNLOCK` → 密码框提交失败（服务未运行 / IPC 被拒）

### 6.5 服务无法卸载 / 提示「服务已安装」

旧版本卸载逻辑有缺陷（服务停止自己导致 `sc delete` 未执行）。
手动清理：

```powershell
# 管理员 PowerShell
sc.exe stop AppLock
sc.exe delete AppLock
```

### 6.6 忘记密码

**无法找回**（Argon2id 单向哈希）。

恢复步骤（需要管理员权限）：

```powershell
# 1. 停止并删除服务
sc.exe stop AppLock
sc.exe delete AppLock

# 2. 删除配置目录（会清空所有设置与密码）
Remove-Item -Recurse -Force "$env:ProgramData\AppLock"

# 3. 重新安装
```

> 若设置了卸载密码且已忘记，同样需要上述手动步骤（安装包卸载会被密码拦住）。

---

## 七、测试与验证

```powershell
# 核心逻辑自测（41 项断言，无需管理员）
dotnet run --project tests/AppLock.SelfTest

# 环境检查
.\scripts\e2e-test.ps1

# 端到端拦截测试（需管理员，会临时改写配置）
.\scripts\intercept-test.ps1

# IPC 配置读写验证
dotnet run --project tests/AppLock.IpcTest

# 主密码保护验证
dotnet run --project tests/AppLock.PasswordGuardTest

# 服务启动目标进程验证
dotnet run --project tests/AppLock.LaunchTest

# 安全桌面 API 探测（干跑，不切换桌面）
dotnet run --project tests/AppLock.DesktopProbe

# 安全桌面完整流程（真实切换桌面，有黑屏风险）
dotnet run --project tests/AppLock.SecureDesktopTest -- --switch
```

---

## 八、安全边界（诚实说明）

| 绕过方式 | 能否防住 | 说明 |
|---|---|---|
| 改名 / 换路径 | ✅ | SHA-256 哈希 + 原始文件名匹配 |
| 改版本信息 | ✅ | SHA-256 哈希匹配 |
| 杀 UI 进程 | ✅ | 进程由服务终止，杀 UI 不放行 |
| 伪造 UI 连管道 | ✅ | 客户端 exe 路径 + 会话校验 |
| 篡改配置文件 | ✅ | HMAC-SHA256 签名 + DPAPI 加密 |
| 暴力猜密码 | ✅ | Argon2id + 指数退避锁定 |
| 截图 / 输入模拟 | ✅ | 安全桌面隔离（需手动开启） |
| 停止服务 | ⚠️ | 需管理员权限 |
| **本地管理员账户** | ❌ | 可改注册表、卸载服务、调试进程 |
| 安全模式启动 | ❌ | 服务不启动 |
| PE / 离线挂载磁盘 | ❌ | 需 BitLocker |

> **结论**：这是「防懂技术但非管理员」的工具。
> 若对方持有管理员账户，任何用户态方案都无效。
>
> **建议配套**：日常账户降权 + 独立管理员账户 + BitLocker。

---

## 九、文件位置

| 内容 | 路径 |
|---|---|
| 程序文件 | `C:\Program Files\AppLock\` |
| 配置（含密码哈希） | `C:\ProgramData\AppLock\config.json` |
| 配置签名 | `C:\ProgramData\AppLock\config.sig` |
| 签名密钥（DPAPI 保护） | `C:\ProgramData\AppLock\config.key` |
| 审计日志 | `C:\ProgramData\AppLock\audit.log` |
| 开机自启注册表 | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |
| IFEO 注册表 | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\<exe>` |

> `C:\ProgramData\AppLock` 的 ACL 仅允许 SYSTEM 与 Administrators 访问，
> 普通用户无法读取或修改（这也是 UI 必须通过 IPC 读写配置的原因）。
