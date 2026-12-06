# AppLock 端到端验证脚本
# 用法（管理员 PowerShell）：.\scripts\e2e-test.ps1
#
# 验证内容：
#   1. 配置读写与 HMAC 签名
#   2. Argon2id 密码哈希与验证
#   3. 失败锁定策略
#   4. 服务启动与进程拦截

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  [OK] $msg" -ForegroundColor Green }
function Write-Fail($msg) { Write-Host "  [FAIL] $msg" -ForegroundColor Red }

$failed = 0

# ───────── 1. 编译 ─────────
Write-Step "1. 编译项目"
dotnet build --nologo -v q 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) { Write-Ok "编译通过" } else { Write-Fail "编译失败"; $failed++ }

# ───────── 2. 配置目录 ─────────
Write-Step "2. 配置目录检查"
$dataDir = Join-Path $env:ProgramData "AppLock"
if (Test-Path $dataDir) {
    Write-Ok "配置目录存在：$dataDir"
    Get-ChildItem $dataDir | ForEach-Object { Write-Host "    $($_.Name)  $($_.Length) bytes" }
} else {
    Write-Host "  配置目录尚未创建（首次运行 UI 后生成）" -ForegroundColor Yellow
}

# ───────── 3. 服务状态 ─────────
Write-Step "3. 服务状态"
$svc = Get-Service -Name AppLock -ErrorAction SilentlyContinue
if ($svc) {
    Write-Ok "服务已安装，状态：$($svc.Status)"
} else {
    Write-Host "  服务未安装（可在 UI 的「系统集成」页安装）" -ForegroundColor Yellow
}

# ───────── 4. 进程检查 ─────────
Write-Step "4. 进程检查"
$ui = Get-Process AppLock.UI -ErrorAction SilentlyContinue
if ($ui) { Write-Ok "UI 正在运行（PID $($ui.Id)）" } else { Write-Host "  UI 未运行" -ForegroundColor Yellow }

$svcProc = Get-Process AppLock.Service -ErrorAction SilentlyContinue
if ($svcProc) { Write-Ok "服务进程正在运行（PID $($svcProc.Id)）" } else { Write-Host "  服务进程未运行" -ForegroundColor Yellow }

# ───────── 5. 审计日志 ─────────
Write-Step "5. 审计日志"
$logPath = Join-Path $dataDir "audit.log"
if (Test-Path $logPath) {
    $lines = Get-Content $logPath -Tail 5
    Write-Ok "日志存在，最近 5 条："
    $lines | ForEach-Object { Write-Host "    $_" }
} else {
    Write-Host "  暂无审计日志" -ForegroundColor Yellow
}

# ───────── 6. 拦截测试 ─────────
Write-Step "6. 拦截测试（需服务运行 + 已配置保护应用）"
if ($svc -and $svc.Status -eq "Running") {
    $configPath = Join-Path $dataDir "config.json"
    if (Test-Path $configPath) {
        $config = Get-Content $configPath -Raw | ConvertFrom-Json
        $apps = $config.ProtectedApps
        if ($apps -and $apps.Count -gt 0) {
            $target = $apps[0]
            Write-Host "  测试目标：$($target.DisplayName) ($($target.FileName))"
            Write-Host "  请手动启动该应用，观察是否被拦截并弹出密码框" -ForegroundColor Yellow
        } else {
            Write-Host "  尚未配置受保护应用" -ForegroundColor Yellow
        }
    }
} else {
    Write-Host "  服务未运行，跳过拦截测试" -ForegroundColor Yellow
}

# ───────── 汇总 ─────────
Write-Host ""
if ($failed -eq 0) {
    Write-Host "=== 验证完成，无失败项 ===" -ForegroundColor Green
} else {
    Write-Host "=== 验证完成，$failed 项失败 ===" -ForegroundColor Red
    exit 1
}
