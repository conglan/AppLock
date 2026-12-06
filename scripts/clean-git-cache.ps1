# 清理 Git 仓库中已追踪的构建产物
#
# 背景：仓库早期提交把 bin/obj 也纳入了版本控制（173 个文件）。
# .gitignore 已添加，但已追踪的文件不会自动取消追踪，需要手动执行本脚本。
#
# 用法（需已安装 Git）：
#   .\scripts\clean-git-cache.ps1
#
# 注意：本脚本只从 Git 索引中移除文件，**不会删除磁盘上的实际文件**。

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "=== 检查 Git 可用性 ===" -ForegroundColor Cyan
$git = Get-Command git -ErrorAction SilentlyContinue
if (-not $git) {
    Write-Host "未找到 git 命令。请先安装 Git 并确保在 PATH 中。" -ForegroundColor Red
    Write-Host "下载：https://git-scm.com/download/win" -ForegroundColor Yellow
    exit 1
}
Write-Host "  git: $($git.Source)" -ForegroundColor Green

Write-Host "`n=== 当前追踪的构建产物 ===" -ForegroundColor Cyan
$tracked = git ls-files | Select-String -Pattern '(^|/)(bin|obj)/'
if (-not $tracked) {
    Write-Host "  没有追踪的 bin/obj 文件，无需清理。" -ForegroundColor Green
    exit 0
}
Write-Host "  共 $($tracked.Count) 个文件" -ForegroundColor Yellow
$tracked | Select-Object -First 10 | ForEach-Object { Write-Host "    $_" }
if ($tracked.Count -gt 10) { Write-Host "    ...（共 $($tracked.Count) 个）" }

Write-Host "`n=== 从索引中移除（保留磁盘文件）===" -ForegroundColor Cyan
git rm -r --cached --quiet --ignore-unmatch (git ls-files | Select-String -Pattern '(^|/)(bin|obj)/' | ForEach-Object { $_.Line })
if ($LASTEXITCODE -ne 0) { throw "git rm 失败" }
Write-Host "  已移除" -ForegroundColor Green

Write-Host "`n=== 验证 ===" -ForegroundColor Cyan
$remaining = git ls-files | Select-String -Pattern '(^|/)(bin|obj)/'
if ($remaining) {
    Write-Host "  仍有 $($remaining.Count) 个文件被追踪" -ForegroundColor Red
} else {
    Write-Host "  已无 bin/obj 被追踪" -ForegroundColor Green
}

Write-Host "`n=== 下一步 ===" -ForegroundColor Yellow
Write-Host "  1. 检查变更：git status"
Write-Host "  2. 提交：git commit -m ""chore: 移除构建产物的版本追踪"""
Write-Host ""
Write-Host "  磁盘上的 bin/obj 文件未被删除，构建不受影响。" -ForegroundColor Gray
