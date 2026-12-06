# AppLock 开发调试停止脚本
# 用法：.\scripts\dev-stop.ps1

Write-Host "=== 停止 AppLock 进程 ===" -ForegroundColor Cyan

$procs = Get-Process AppLock.Service, AppLock.UI -ErrorAction SilentlyContinue
if ($procs) {
    foreach ($p in $procs) {
        Write-Host "  结束 $($p.ProcessName) (PID $($p.Id))"
        $p | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    Write-Host "已停止" -ForegroundColor Green
} else {
    Write-Host "  没有运行中的 AppLock 进程" -ForegroundColor Yellow
}

# 清理被拦截测试残留的 notepad
Get-Process notepad -ErrorAction SilentlyContinue | Where-Object {
    $_.MainWindowTitle -eq "" -or $_.MainWindowTitle -like "*无标题*"
} | ForEach-Object {
    Write-Host "  清理残留 notepad (PID $($_.Id))"
    $_ | Stop-Process -Force -ErrorAction SilentlyContinue
}
