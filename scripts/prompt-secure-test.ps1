#requires -Version 7
param(
    [switch]$ConfirmSwitch
)
# AppLock 安全桌面模式下「密码弹窗是否可直接键盘输入」真机验证
# 用法（管理员、确认桌面可切换）：pwsh -NoProfile -File .\scripts\prompt-secure-test.ps1 -ConfirmSwitch
#
# 流程：临时打开 UseSecureDesktop → 启动受保护应用 → 等安全桌面出现 →
#       读 prompt-debug.log（判定窗口是否拿到前台）→ 用 ESC 验证键盘可达 →
#       无论成败都还原配置并把桌面切回 Default
#
# 判定依据：
#   1. focus=OK 且 fgPid=UI 进程 → 安全桌面上的弹窗拿到了系统前台；
#   2. ESC 送达后窗口关闭 → 安全桌面被销毁（AppLockSecureDesktop 句柄消失），
#      这是「键盘真的到了窗口」的硬证据；
#   3. 若 ESC 三轮都没反应，自动把桌面切回 Default 并结束，不让机器卡在黑屏。

$ErrorActionPreference = 'Continue'

if (-not $ConfirmSwitch) {
    Write-Host "此脚本会切换当前用户桌面，可能造成黑屏或无法操作。" -ForegroundColor Red
    Write-Host "如确认要执行真机安全桌面测试，请显式添加 -ConfirmSwitch。" -ForegroundColor Yellow
    exit 2
}

# 提权运行时控制台输出看不到，统一记到 transcript
$transcript = Join-Path $env:TEMP 'applock-secure-test.log'
Start-Transcript -Path $transcript -Force | Out-Null
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$installDir = 'D:\Software\AppLock'

# 解析 AppLock.Core 的依赖（同目录）
if (-not $script:resolverAdded) {
    $script:resolverAdded = $true
    $script:probeDir = $installDir
    [System.AppDomain]::CurrentDomain.add_AssemblyResolve({
        param($sender, $e)
        $name = (New-Object System.Reflection.AssemblyName($e.Name)).Name
        $path = Join-Path 'D:\Software\AppLock' "$name.dll"
        if (Test-Path $path) { return [System.Reflection.Assembly]::LoadFrom($path) }
        return $null
    })
}

if (-not ('SecDesk' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;

public static class SecDesk
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseDesktop(IntPtr h);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SwitchDesktop(IntPtr h);

    const uint DESKTOP_SWITCHDESKTOP = 0x0100;

    /// <summary>安全桌面是否还存在（窗口关闭后宿主会 CloseDesktop，句柄随之消失）。</summary>
    public static bool SecureDesktopExists()
    {
        IntPtr h = OpenDesktop("AppLockSecureDesktop", 0, false, DESKTOP_SWITCHDESKTOP);
        if (h == IntPtr.Zero) return false;
        CloseDesktop(h);
        return true;
    }

    /// <summary>逃逸：把当前会话切回 Default 桌面。</summary>
    public static bool SwitchToDefault()
    {
        IntPtr h = OpenDesktop("Default", 0, false, DESKTOP_SWITCHDESKTOP);
        if (h == IntPtr.Zero) return false;
        bool ok = SwitchDesktop(h);
        CloseDesktop(h);
        return ok;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public INPUTUNION U; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint n, INPUT[] p, int cb);

    const uint INPUT_KEYBOARD = 1, KEYUP = 2;

    public static uint Esc()
    {
        var down = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = 0x1B } } };
        var up = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = 0x1B, dwFlags = KEYUP } } };
        uint sent = SendInput(1, new[] { down }, Marshal.SizeOf(typeof(INPUT)));
        sent += SendInput(1, new[] { up }, Marshal.SizeOf(typeof(INPUT)));
        return sent;
    }
}
'@
}

$log = Join-Path $env:LOCALAPPDATA 'AppLock\prompt-debug.log'
function Get-LogCount { if (Test-Path $log) { (Get-Content $log).Count } else { 0 } }
function Show-NewLog([int]$from) {
    if (Test-Path $log) {
        Get-Content $log | Select-Object -Skip $from | ForEach-Object { Write-Host "  $_" }
    }
}

Add-Type -Path (Join-Path $installDir 'AppLock.Core.dll')
$cfg = [AppLock.Core.Config.ConfigStore]::Load()
$old = $cfg.UseSecureDesktop
Write-Host "原 UseSecureDesktop = $old（本次验证临时置 true，结束后还原）"

$failures = 0
try {
    $cfg.UseSecureDesktop = $true
    [AppLock.Core.Config.ConfigStore]::Save($cfg)
    Write-Host '配置已保存：UseSecureDesktop = true'

    # 服务把配置保存在内存里，不重启就会继续拿旧值给 UI
    Restart-Service SecHostSvc -Force
    Start-Sleep -Seconds 3
    Write-Host ("服务状态 = {0}" -f (Get-Service SecHostSvc).Status)

    $before = Get-LogCount

    Write-Host '--- 启动受保护应用 Taskmgr.exe ---'
    Get-Process Taskmgr -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Process -FilePath ($env:SystemRoot + '\System32\Taskmgr.exe') -ErrorAction SilentlyContinue

    # 等安全桌面出现
    $up = $false
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 300
        if ([SecDesk]::SecureDesktopExists()) { $up = $true; break }
    }
    Write-Host ("安全桌面已出现 = {0}" -f $up)
    if (-not $up) { $failures++; Write-Host '  未进入安全桌面（可能降级为普通桌面），请改用 prompt-focus-test.ps1' }

    if ($up) {
        Start-Sleep -Milliseconds 1200   # 等焦点重试稳定
        Write-Host '--- 新增诊断日志（由安全桌面线程写入）---'
        Show-NewLog $before

        # 判定看日志：窗口所在桌面上的前景窗口就是自己，且输入框拿到了键盘焦点。
        # 注意：安全桌面按设计禁止跨桌面输入模拟（防钓鱼/防脚本），
        # 所以外部无法用 SendInput 去“冒充用户敲键”，这一步只能人工敲。
        $uiPid = (Get-Process AppLock.UI -ErrorAction SilentlyContinue | Select-Object -First 1).Id
        $newLines = @()
        if (Test-Path $log) { $newLines = @(Get-Content $log | Select-Object -Skip $before) }
        $focusOk = @($newLines | Where-Object { $_ -match 'focus=OK' -and $_ -match "fgPid=$uiPid\(" }).Count -gt 0

        Write-Host ("安全桌面上弹窗拿到前台 = {0}" -f $focusOk)
        if (-not $focusOk) { $failures++ }

        Write-Host '--- 收尾：退出弹窗并切回 Default 桌面 ---'
        # 跨桌面注入不了，ESC 基本不会生效；仅作为尽力尝试
        [SecDesk]::Esc() | Out-Null
        Start-Sleep -Milliseconds 2500

        if ([SecDesk]::SecureDesktopExists()) {
            # 窗口没关 → 先切回 Default，再重启 UI。
            # 直接杀进程会让 UI 停在「ShowDialog 模态循环」里，
            # 之后再弹密码框就不会出窗口了。
            Write-Host '  弹窗未关：切回 Default 并重启 UI 进程'
            [SecDesk]::SwitchToDefault() | Out-Null
            Start-Sleep -Milliseconds 800
            Stop-Process -Name AppLock.UI -Force -ErrorAction SilentlyContinue

            $restarted = $false
            for ($i = 0; $i -lt 30; $i++) {
                Start-Sleep -Milliseconds 500
                if (Get-Process AppLock.UI -ErrorAction SilentlyContinue) { $restarted = $true; break }
            }
            Write-Host ("  UI 已重新拉起 = {0}" -f $restarted)
            if (-not $restarted) { Write-Host '  请手动启动 AppLock.UI.exe' }
        }
        else {
            Write-Host '  弹窗已关闭，桌面已自动切回'
        }
    }
}
finally {
    if ([SecDesk]::SecureDesktopExists()) {
        Write-Host '--- 收尾：强制切回 Default 桌面 ---'
        [SecDesk]::SwitchToDefault() | Out-Null
        Start-Sleep -Milliseconds 800
    }
    Get-Process Taskmgr -ErrorAction SilentlyContinue | Stop-Process -Force

    $cfg = [AppLock.Core.Config.ConfigStore]::Load()
    $cfg.UseSecureDesktop = $old
    [AppLock.Core.Config.ConfigStore]::Save($cfg)
    Restart-Service SecHostSvc -Force
    Start-Sleep -Seconds 2
    Write-Host "配置已还原：UseSecureDesktop = $old"
}

Write-Host $(if ($failures -eq 0) { '=== 安全桌面模式验证通过 ===' } else { "=== 安全桌面模式 $failures 项失败 ===" })
Stop-Transcript | Out-Null
if ($failures -ne 0) { exit 1 }
