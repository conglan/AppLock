# AppLock 开发调试启动脚本
# 用法：.\scripts\dev-run.ps1
#
# 作用：
#   1. 编译全部项目
#   2. 以开发模式启动服务（APPLOCK_DEV_MODE=1，允许 bin 目录的 UI 连接）
#   3. 启动 UI
#
# 停止：关闭 UI 窗口后，在任务管理器结束 AppLock.Service，或运行 .\scripts\dev-stop.ps1

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "=== 1. 编译 ===" -ForegroundColor Cyan
dotnet build --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "编译失败" }
Write-Host "  编译通过" -ForegroundColor Green

Write-Host "`n=== 2. 清理旧进程 ===" -ForegroundColor Cyan
Get-Process AppLock.Service, AppLock.UI -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "  结束旧进程 $($_.ProcessName) (PID $($_.Id))"
    $_ | Stop-Process -Force
}
Start-Sleep -Milliseconds 500

Write-Host "`n=== 3. 启动服务（开发模式）===" -ForegroundColor Cyan
$svcExe = Join-Path $root "src\AppLock.Service\bin\Debug\net8.0-windows\AppLock.Service.exe"
if (-not (Test-Path $svcExe)) { throw "找不到服务程序：$svcExe" }

# 设置开发模式环境变量，允许 bin 目录的 UI 通过 IPC 校验
$env:APPLOCK_DEV_MODE = "1"
$svcProc = Start-Process -FilePath $svcExe -PassThru -WindowStyle Hidden
Write-Host "  服务已启动 (PID $($svcProc.Id))" -ForegroundColor Green

# 等待服务就绪
Write-Host "  等待服务就绪..." -NoNewline
$ready = $false
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 250
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "AppLock_CommandPipe", [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(200)
        $pipe.Dispose()
        $ready = $true
        break
    } catch { }
}
if ($ready) { Write-Host " 就绪" -ForegroundColor Green }
else { Write-Host " 超时（继续）" -ForegroundColor Yellow }

Write-Host "`n=== 4. 启动 UI ===" -ForegroundColor Cyan
$uiExe = Join-Path $root "src\AppLock.UI\bin\Debug\net8.0-windows\AppLock.UI.exe"
if (-not (Test-Path $uiExe)) { throw "找不到 UI 程序：$uiExe" }

Start-Process -FilePath $uiExe
Write-Host "  UI 已启动" -ForegroundColor Green

Write-Host "`n=== 启动完成 ===" -ForegroundColor Green
Write-Host ""
Write-Host "测试步骤：" -ForegroundColor Yellow
Write-Host "  1. 首次启动会要求设置应用锁密码"
Write-Host "  2. 在「受保护应用」页添加要保护的程序（如 notepad.exe）"
Write-Host "  3. 尝试启动该程序，应被拦截并弹出密码框"
Write-Host "  4. 输入密码解锁，程序应正常启动"
Write-Host ""
Write-Host "停止：.\scripts\dev-stop.ps1" -ForegroundColor Gray
