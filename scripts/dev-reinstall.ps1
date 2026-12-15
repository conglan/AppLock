# 用新构建的安装包覆盖安装到 D:\Software\AppLock
# 必须提权运行：需要停止服务并写入安装目录

$ErrorActionPreference = 'Continue'
$root = 'd:\sr01987\024979\Github\AppLock'

# 从安装目录以外的位置运行：安装目录被当前目录占住时，
# RestartManager 会把本进程当成「正在使用待替换文件」而中止安装。
Set-Location $env:TEMP
$setup = Get-ChildItem (Join-Path $root 'installer\output') -Filter 'AppLock-Setup-*.exe' |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $setup) { throw '未找到安装包' }
$dir = 'D:\Software\AppLock'
$log = 'd:\sr01987\024979\Github\AppLock\reinstall.log'

if (-not (Test-Path $setup.FullName)) { throw "安装包不存在：$($setup.FullName)" }

"=== 0. 安装包 ===" | Out-File $log -Encoding utf8
$setup.FullName | Out-File $log -Append -Encoding utf8
"=== 1. 停止服务与进程 ===" | Out-File $log -Append -Encoding utf8
# 新服务名 SecHostSvc；兼容旧版本注册的 AppLock / AppLock.Service
foreach ($svc in @('SecHostSvc', 'AppLock', 'AppLock.Service'))
{
    & sc.exe stop $svc 2>&1 | Out-File $log -Append -Encoding utf8
}
Start-Sleep -Seconds 3
Get-Process AppLock.UI, AppLock.Service, AppLock.Launcher -ErrorAction SilentlyContinue |
    Stop-Process -Force
Start-Sleep -Seconds 2

"=== 2. 覆盖安装 ===" | Out-File $log -Append -Encoding utf8
$argList = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /FORCECLOSEAPPLICATIONS /DIR=`"$dir`" /LOG=`"$dir\install.log`""
$p = Start-Process -FilePath $setup.FullName -ArgumentList $argList -Wait -PassThru
"ExitCode=$($p.ExitCode)" | Out-File $log -Append -Encoding utf8

Start-Sleep -Seconds 2
"=== 3. 状态 ===" | Out-File $log -Append -Encoding utf8
foreach ($svc in @('SecHostSvc', 'AppLock'))
{
    & sc.exe query $svc 2>&1 | Out-File $log -Append -Encoding utf8
}
(Get-Item (Join-Path $dir 'AppLock.UI.dll') -ErrorAction SilentlyContinue).LastWriteTime |
    Out-File $log -Append -Encoding utf8
(Get-Item (Join-Path $dir 'AppLock.Service.exe') -ErrorAction SilentlyContinue).LastWriteTime |
    Out-File $log -Append -Encoding utf8

Write-Host "完成，日志：$log"
