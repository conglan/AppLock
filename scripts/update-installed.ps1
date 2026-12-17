# 将当前 Release 发布文件更新到现有安装目录。
# 适用于修复已安装版本，不修改 ProgramData 中的用户配置。
param(
    [string]$SourceRoot = "",
    [string]$TargetDir = "D:\Software\AppLock",
    [string]$ServiceName = "SecHostSvc"
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    $SourceRoot = Join-Path (Split-Path -Parent $PSScriptRoot) "publish"
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "需要管理员权限。请从管理员 PowerShell 运行本脚本。"
}

$serviceDir = Join-Path $SourceRoot "service"
$uiDir = Join-Path $SourceRoot "ui"
$launcherDir = Join-Path $SourceRoot "launcher"

foreach ($dir in @($serviceDir, $uiDir, $launcherDir, $TargetDir)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        throw "目录不存在：$dir"
    }
}

Write-Host "停止服务与旧进程..."
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service -and $service.Status -ne "Stopped") {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(20))
}

Get-Process AppLock.UI, AppLock.Service, AppLock.Launcher -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800

$backupDir = "${TargetDir}.backup.$(Get-Date -Format 'yyyyMMdd-HHmmss')"
Write-Host "备份当前安装到 $backupDir ..."
Copy-Item -LiteralPath $TargetDir -Destination $backupDir -Recurse -Force

Write-Host "复制新版文件到 $TargetDir ..."
foreach ($dir in @($serviceDir, $uiDir, $launcherDir)) {
    Copy-Item -Path (Join-Path $dir "*") -Destination $TargetDir -Recurse -Force
}

Write-Host "启动服务..."
Start-Service -Name $ServiceName
$service = Get-Service -Name $ServiceName
$service.WaitForStatus("Running", [TimeSpan]::FromSeconds(20))

$serviceExe = Join-Path $TargetDir "AppLock.Service.exe"
$uiExe = Join-Path $TargetDir "AppLock.UI.exe"
$serviceVersion = (Get-Item -LiteralPath $serviceExe).VersionInfo.FileVersion
$uiVersion = (Get-Item -LiteralPath $uiExe).VersionInfo.FileVersion

Write-Host "等待服务在交互会话启动 UI..."
$interactiveUi = $null
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Milliseconds 500
    $interactiveUi = Get-Process AppLock.UI -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -ne 0 } |
        Select-Object -First 1
    if ($interactiveUi) { break }
}

if (-not $interactiveUi) {
    Write-Warning "服务尚未自动启动交互会话 UI，正在通过资源管理器启动一次。"
    Start-Process explorer.exe -ArgumentList "`"$uiExe`""
    Start-Sleep -Seconds 2
    $interactiveUi = Get-Process AppLock.UI -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -ne 0 } |
        Select-Object -First 1
}

if (-not $interactiveUi) {
    throw "更新完成，但未检测到交互会话中的 AppLock.UI。请注销后重新登录。"
}

Write-Host "更新完成：Service $serviceVersion / UI $uiVersion / UI PID $($interactiveUi.Id) Session $($interactiveUi.SessionId)"
