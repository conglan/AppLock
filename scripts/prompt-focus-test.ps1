#requires -Version 7
# AppLock 密码弹窗「是否可直接键盘输入」真实环境实测
# 用法：pwsh -NoProfile -File .\scripts\prompt-focus-test.ps1
# 流程：启动受保护应用 → 弹窗出现 → 检查系统前台窗口 → 模拟键盘输入 → 看占位符是否消失 → ESC 取消

$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

if (-not ('Kbd' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;

public static class Kbd
{
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public INPUTUNION U; }

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] p, int cb);

    const uint INPUT_KEYBOARD = 1, KEYUP = 2, UNICODE = 4;

    public static uint Text(string s)
    {
        uint sent = 0;
        foreach (char c in s)
        {
            var down = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wScan = c, dwFlags = UNICODE } } };
            var up = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wScan = c, dwFlags = UNICODE | KEYUP } } };
            sent += SendInput(1, new[] { down }, Marshal.SizeOf(typeof(INPUT)));
            sent += SendInput(1, new[] { up }, Marshal.SizeOf(typeof(INPUT)));
            Thread.Sleep(40);
        }
        return sent;
    }

    public static uint Vk(ushort vk)
    {
        var down = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk } } };
        var up = new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYUP } } };
        uint sent = SendInput(1, new[] { down }, Marshal.SizeOf(typeof(INPUT)));
        sent += SendInput(1, new[] { up }, Marshal.SizeOf(typeof(INPUT)));
        return sent;
    }

    public static int ForegroundPid()
    {
        uint pid;
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        return (int)pid;
    }
}
'@
}

function Get-PromptTexts([int]$procId) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId)
    $win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
    if (-not $win) { return @() }
    $all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.Condition]::TrueCondition)
    return @($all) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique
}

$ui = Get-Process AppLock.UI -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $ui) { Write-Host 'UI 未运行，放弃'; return }
$uiPid = $ui.Id
Write-Host "UI PID = $uiPid"

$log = Join-Path $env:LOCALAPPDATA 'AppLock\prompt-debug.log'
$before = 0
if (Test-Path $log) { $before = (Get-Content $log).Count }

Write-Host '--- 启动受保护应用 Taskmgr.exe（预期被拦截并弹窗） ---'
$tm = $env:SystemRoot + '\System32\Taskmgr.exe'
Get-Process Taskmgr -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Process -FilePath $tm -ErrorAction SilentlyContinue
Start-Sleep -Seconds 4

$fgPid = [Kbd]::ForegroundPid()
Write-Host ("前台进程 PID = {0}（AppLock.UI 的是 {1}）-> {2}" -f $fgPid, $uiPid,
    $(if ($fgPid -eq $uiPid) { '弹窗在前台 OK' } else { '弹窗不在前台 FAIL' }))

if (Test-Path $log) {
    Write-Host '--- 新增诊断日志 ---'
    Get-Content $log | Select-Object -Skip $before
}

$texts = Get-PromptTexts $uiPid
Write-Host ('--- 弹窗文本 --- ' + (($texts | Select-Object -First 10) -join ' | '))
$promptOpen = @($texts | Where-Object { $_ -like '*受密码保护*' }).Count -gt 0
Write-Host ("弹窗已出现 = {0}" -f $promptOpen)

if ($fgPid -eq $uiPid -and $promptOpen) {
    Write-Host '--- 模拟键盘输入 abc + 回车（全程未点击任何控件）---'
    $sent = [Kbd]::Text('abc')
    Start-Sleep -Milliseconds 300
    [Kbd]::Vk(0x0D) | Out-Null      # Enter
    Write-Host "SendInput 发送事件数 = $sent"
    Start-Sleep -Milliseconds 1500

    # 密码错误时窗口会显示「密码不正确，请重试。」——
    # 它出现就证明：字符进了密码框，回车也被窗口收到。
    $texts2 = Get-PromptTexts $uiPid
    $wrongPwd = @($texts2 | Where-Object { $_ -like '*密码不正确*' -or $_ -like '*尝试次数过多*' }).Count -gt 0
    Write-Host ('--- 回车后文本 --- ' + (($texts2 | Select-Object -First 10) -join ' | '))
    Write-Host $(if ($wrongPwd) { '结论：弹窗后不点鼠标也能直接输入，键盘已送达密码框 OK' } else { '结论：键盘输入没有送达密码框 FAIL' })

    Write-Host '--- 发送 ESC 取消 ---'
    [Kbd]::Vk(0x1B) | Out-Null
    Start-Sleep -Milliseconds 1500
    $texts3 = Get-PromptTexts $uiPid
    $stillOpen = @($texts3 | Where-Object { $_ -like '*受密码保护*' }).Count -gt 0
    Write-Host ("ESC 后弹窗仍开 = {0}" -f $stillOpen)
}
else {
    Write-Host '弹窗不在前台或没出现，跳过模拟输入（避免把字打进别的程序）'
}

Get-Process Taskmgr -ErrorAction SilentlyContinue | Stop-Process -Force
Write-Host '--- 完成 ---'
