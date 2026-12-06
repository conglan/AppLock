# AppLock 绿色版打包脚本
#
# 用法：
#   .\installer\publish-portable.ps1
#   .\installer\publish-portable.ps1 -SelfContained   # 打包 .NET 运行时（无需装 .NET）
#
# 输出：dist\AppLock-Portable\  —— 整个目录可直接复制到任意位置运行
#
# 绿色版特点：
#   - 无需安装，解压即用
#   - 服务以管理员身份运行（不注册为 Windows 服务）
#   - 配置仍写入 ProgramData\AppLock（需要管理员权限，与安装版一致）
#   - 卸载 = 删除目录 + 删除 ProgramData\AppLock

param(
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$outDir = Join-Path $root "dist\AppLock-Portable"

Write-Host "=== 1. 清理旧输出 ===" -ForegroundColor Cyan
if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$commonArgs = @(
    "-c", "Release",
    "-r", "win-x64",
    "-p:PublishSingleFile=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false"
)

if ($SelfContained) {
    $commonArgs += "--self-contained", "true"
    Write-Host "  模式：自包含（含 .NET 运行时，约 150 MB）" -ForegroundColor Yellow
} else {
    $commonArgs += "--self-contained", "false"
    Write-Host "  模式：框架依赖（需目标机器已装 .NET 8 Desktop Runtime，约 5 MB）" -ForegroundColor Yellow
}

# 三个项目发布到同一个目录，保证 IPC 白名单的「同目录」判定成立
Write-Host "`n=== 2. 发布 Service ===" -ForegroundColor Cyan
dotnet publish src/AppLock.Service -o $outDir @commonArgs
if ($LASTEXITCODE -ne 0) { throw "Service 发布失败" }

Write-Host "`n=== 3. 发布 UI ===" -ForegroundColor Cyan
dotnet publish src/AppLock.UI -o $outDir @commonArgs
if ($LASTEXITCODE -ne 0) { throw "UI 发布失败" }

Write-Host "`n=== 4. 发布 Launcher ===" -ForegroundColor Cyan
dotnet publish src/AppLock.Launcher -o $outDir @commonArgs
if ($LASTEXITCODE -ne 0) { throw "Launcher 发布失败" }

# ───────── 5. 清理不需要的文件 ─────────
Write-Host "`n=== 5. 清理冗余文件 ===" -ForegroundColor Cyan
$removePatterns = @("*.pdb", "*.xml", "appsettings.Development.json", "*.deps.json.bak")
foreach ($pattern in $removePatterns) {
    Get-ChildItem -Path $outDir -Filter $pattern -File -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item $_.FullName -Force }
}

# ───────── 6. 生成启动脚本 ─────────
Write-Host "`n=== 6. 生成启动脚本 ===" -ForegroundColor Cyan

$startScript = @'
@echo off
chcp 65001 >nul
title AppLock 绿色版启动器

set "DIR=%~dp0"
cd /d "%DIR%"

echo ============================================
echo   AppLock 绿色版
echo ============================================
echo.

rem ── 检查管理员权限 ──
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo [提示] 需要管理员权限，正在请求提权...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo [1/3] 启动后台服务...
taskkill /F /IM AppLock.Service.exe >nul 2>&1
start "" /B "%DIR%AppLock.Service.exe"
timeout /t 2 /nobreak >nul

rem 等待服务管道就绪
set /a tries=0
:waitloop
set /a tries+=1
if %tries% gtr 20 goto ready
timeout /t 1 /nobreak >nul
tasklist /FI "IMAGENAME eq AppLock.Service.exe" 2>nul | find /I "AppLock.Service.exe" >nul
if %errorLevel% neq 0 (
    echo [错误] 服务启动失败。
    pause
    exit /b 1
)
goto waitloop

:ready
echo [2/3] 服务已就绪

echo [3/3] 启动界面...
start "" "%DIR%AppLock.UI.exe"

echo.
echo ============================================
echo   启动完成
echo ============================================
echo.
echo   托盘图标在任务栏右下角
echo   关闭窗口后程序仍在后台运行
echo.
echo   停止：运行「停止.bat」
echo.
timeout /t 3 /nobreak >nul
exit /b 0
'@

$stopScript = @'
@echo off
chcp 65001 >nul
title AppLock 绿色版 - 停止

echo ============================================
echo   停止 AppLock
echo ============================================
echo.

net session >nul 2>&1
if %errorLevel% neq 0 (
    echo [提示] 需要管理员权限，正在请求提权...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo 结束 UI...
taskkill /F /IM AppLock.UI.exe >nul 2>&1
if %errorLevel% equ 0 (echo   UI 已结束) else (echo   UI 未运行)

echo 结束服务...
taskkill /F /IM AppLock.Service.exe >nul 2>&1
if %errorLevel% equ 0 (echo   服务已结束) else (echo   服务未运行)

echo.
echo 已停止。
timeout /t 2 /nobreak >nul
exit /b 0
'@

$readmeScript = @'
AppLock 绿色版
==============

【快速开始】
  1. 双击「启动.bat」（会弹出 UAC，点「是」）
  2. 首次启动会要求设置应用锁密码
  3. 在「受保护应用」页添加要保护的程序
  4. 关闭窗口后程序仍在托盘运行

【停止】
  双击「停止.bat」

【完全卸载】
  1. 运行「停止.bat」
  2. 删除本目录
  3. 删除 C:\ProgramData\AppLock（需管理员权限）

【注意】
  · 绿色版不注册 Windows 服务，服务以管理员身份在后台运行
  · 因此「系统集成」页的「安装服务」按钮在绿色版中不需要使用
  · 开机自启：把「启动.bat」的快捷方式放到
    shell:startup 目录（Win+R 输入 shell:startup 打开）
  · 配置位置：C:\ProgramData\AppLock（与安装版共用）
    若同时装过安装版，两者会共用同一份配置

【系统要求】
'@

if ($SelfContained) {
    $readmeScript += "  Windows 10/11 x64（已内置 .NET 运行时，无需额外安装）`r`n"
} else {
    $readmeScript += "  Windows 10/11 x64`r`n  需要 .NET 8 Desktop Runtime：https://dotnet.microsoft.com/download/dotnet/8.0`r`n"
}

$readmeScript += @'

【安全边界】
  本工具防护「懂技术但非管理员」的用户。
  持有本地管理员权限者可绕过任何用户态方案。
  建议配套：日常账户降级 + 独立管理员账户 + BitLocker。
'@

# 用 UTF-8 with BOM 写入，避免 cmd 中文乱码
$utf8Bom = New-Object System.Text.UTF8Encoding($true)

[System.IO.File]::WriteAllText((Join-Path $outDir "启动.bat"), $startScript, $utf8Bom)
[System.IO.File]::WriteAllText((Join-Path $outDir "停止.bat"), $stopScript, $utf8Bom)
[System.IO.File]::WriteAllText((Join-Path $outDir "使用说明.txt"), $readmeScript, $utf8Bom)

# ───────── 7. 汇总 ─────────
Write-Host "`n=== 打包完成 ===" -ForegroundColor Green
Write-Host "输出目录：$outDir" -ForegroundColor Green

$size = (Get-ChildItem $outDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host "总大小：$([math]::Round($size / 1MB, 1)) MB" -ForegroundColor Green

Write-Host "`n文件清单：" -ForegroundColor Cyan
Get-ChildItem $outDir -File | Sort-Object Name |
    ForEach-Object { Write-Host ("  {0,-40} {1,10:N0} KB" -f $_.Name, ($_.Length / 1KB)) }

Write-Host "`n下一步：" -ForegroundColor Yellow
Write-Host "  1. 把整个 dist\AppLock-Portable 目录复制到目标机器"
Write-Host "  2. 双击「启动.bat」"