# AppLock 发布脚本
# 用法：.\installer\publish.ps1 [-Version 1.1.7]
#
# 生成 publish/ 目录下的三个程序，供 Inno Setup 打包使用。
# -Version 会注入到程序集，使「应用内显示的版本号」与安装包一致。

param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "=== 清理旧输出 ===" -ForegroundColor Cyan
if (Test-Path "publish") { Remove-Item -Recurse -Force "publish" }

$commonArgs = @(
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "false",
    "-p:PublishSingleFile=false"
)

if ($Version) {
    Write-Host "  程序集版本：$Version" -ForegroundColor Green
    $commonArgs += "-p:Version=$Version"
}

Write-Host "=== 发布 Service ===" -ForegroundColor Cyan
dotnet publish src/AppLock.Service -o publish/service @commonArgs
if ($LASTEXITCODE -ne 0) { throw "Service 发布失败" }

Write-Host "=== 发布 UI ===" -ForegroundColor Cyan
dotnet publish src/AppLock.UI -o publish/ui @commonArgs
if ($LASTEXITCODE -ne 0) { throw "UI 发布失败" }

Write-Host "=== 发布 Launcher ===" -ForegroundColor Cyan
dotnet publish src/AppLock.Launcher -o publish/launcher @commonArgs
if ($LASTEXITCODE -ne 0) { throw "Launcher 发布失败" }

Write-Host ""
Write-Host "=== 发布完成 ===" -ForegroundColor Green
Write-Host "输出目录：$root\publish"
Write-Host ""
Write-Host "下一步：用 Inno Setup 编译 installer\AppLock.iss" -ForegroundColor Yellow
Write-Host "  或执行：iscc installer\AppLock.iss"
