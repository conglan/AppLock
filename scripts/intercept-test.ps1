# AppLock 真实拦截测试
# 用法（管理员 PowerShell）：.\scripts\intercept-test.ps1
#
# 流程：
#   1. 编译
#   2. 以控制台方式启动服务（后台）
#   3. 写入测试配置：保护 notepad.exe，密码 Test1234
#   4. 启动 notepad，观察是否被立即终止
#   5. 检查审计日志
#   6. 清理

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Step($m) { Write-Host "`n=== $m ===" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "  [OK] $m" -ForegroundColor Green }
function Bad($m)  { Write-Host "  [FAIL] $m" -ForegroundColor Red; $script:failed++ }

$failed = 0
$dataDir = Join-Path $env:TEMP "AppLock.InterceptTest.$PID"
$env:APPLOCK_DATA_DIR = $dataDir

# ───────── 1. 编译 ─────────
Step "1. 编译"
dotnet build --nologo -v q 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) { Ok "编译通过" } else { Bad "编译失败"; exit 1 }

# ───────── 2. 准备配置 ─────────
Step "2. 写入测试配置（保护 notepad.exe）"
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

# 直接调用一个小工具生成哈希
$hashGen = @"
using AppLock.Core.Security;
Console.Write(PasswordHasher.Hash("Test1234"));
"@
$tmpProj = Join-Path $env:TEMP "hashgen"
New-Item -ItemType Directory -Force -Path $tmpProj | Out-Null
Set-Content -Path (Join-Path $tmpProj "Program.cs") -Value $hashGen -Encoding UTF8
Set-Content -Path (Join-Path $tmpProj "hashgen.csproj") -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$root\src\AppLock.Core\AppLock.Core.csproj" />
  </ItemGroup>
</Project>
"@ -Encoding UTF8

$passwordHash = (dotnet run --project $tmpProj 2>&1 | Select-Object -Last 1).Trim()
if ([string]::IsNullOrWhiteSpace($passwordHash)) { Bad "密码哈希生成失败"; exit 1 }
Ok "密码哈希已生成"

# 用 Core 的 ConfigStore 写配置（保证签名正确）
$configGen = @"
using AppLock.Core.Config;
using AppLock.Core.Models;
var cfg = new AppLockConfig {
    PasswordHash = "$passwordHash",
    PasswordConfigured = true,
    ProtectionEnabled = true,
    AuditLoggingEnabled = true,
    PollingIntervalMs = 100,
    UseSecureDesktop = false
};
cfg.ProtectedApps.Add(new ProtectedApp {
    DisplayName = "记事本",
    FileName = "notepad.exe",
    ExecutablePath = @"C:\Windows\System32\notepad.exe",
    Sha256 = null
});
ConfigStore.Save(cfg);
Console.Write("OK");
"@
Set-Content -Path (Join-Path $tmpProj "Program.cs") -Value $configGen -Encoding UTF8
$result = (dotnet run --project $tmpProj 2>&1 | Select-Object -Last 1).Trim()
if ($result -eq "OK") { Ok "配置已写入（含 HMAC 签名）" } else { Bad "配置写入失败：$result" }

# ───────── 3. 启动服务 ─────────
Step "3. 启动服务（控制台模式）"
$svcExe = Join-Path $root "src\AppLock.Service\bin\Debug\net8.0-windows\AppLock.Service.exe"
if (-not (Test-Path $svcExe)) { Bad "找不到服务程序"; exit 1 }

$svcProc = Start-Process -FilePath $svcExe -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 3

if ($svcProc.HasExited) {
    Bad "服务启动后立即退出（退出码 $($svcProc.ExitCode)）"
} else {
    Ok "服务已启动（PID $($svcProc.Id)）"
}

# 等待服务完成配置加载（避免时序问题导致首次拦截失败）
Write-Host "  等待服务加载配置..." -NoNewline
$configLoaded = $false
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 250
    # 通过尝试连接命令管道判断服务是否就绪
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "AppLock_CommandPipe", [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(200)
        $pipe.Dispose()
        $configLoaded = $true
        break
    } catch { }
}
if ($configLoaded) {
    Write-Host " 就绪" -ForegroundColor Green
} else {
    Write-Host " 超时（继续测试）" -ForegroundColor Yellow
}

# ───────── 4. 拦截测试 ─────────
Step "4. 拦截测试：启动 notepad.exe"
$before = Get-Process notepad -ErrorAction SilentlyContinue
if ($before) { $before | Stop-Process -Force; Start-Sleep -Milliseconds 500 }

$np = Start-Process notepad.exe -PassThru
Start-Sleep -Seconds 2

$after = Get-Process -Id $np.Id -ErrorAction SilentlyContinue
if ($after) {
    Bad "notepad 仍在运行（未被拦截）"
    $after | Stop-Process -Force
} else {
    Ok "notepad 已被拦截并终止"
}

# ───────── 5. 审计日志 ─────────
Step "5. 审计日志"
$logPath = Join-Path $dataDir "audit.log"
if (Test-Path $logPath) {
    $blocked = Get-Content $logPath | Select-String "BLOCKED"
    if ($blocked) {
        Ok "发现 BLOCKED 记录（$($blocked.Count) 条）"
        $blocked | Select-Object -Last 2 | ForEach-Object { Write-Host "    $_" }
    } else {
        Bad "日志中无 BLOCKED 记录"
    }
} else {
    Bad "审计日志未生成"
}

# ───────── 6. 清理 ─────────
Step "6. 清理"
if (-not $svcProc.HasExited) { $svcProc | Stop-Process -Force }
Get-Process notepad -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item -Recurse -Force $tmpProj -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force $dataDir -ErrorAction SilentlyContinue
Ok "已清理"

Write-Host ""
if ($failed -eq 0) {
    Write-Host "=== 拦截测试全部通过 ===" -ForegroundColor Green
} else {
    Write-Host "=== 拦截测试 $failed 项失败 ===" -ForegroundColor Red
    exit 1
}
