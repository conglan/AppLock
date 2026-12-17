using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using AppLock.Core.Models;
using AppLock.UI.Views;

namespace AppLock.UiSmokeTest;

/// <summary>
/// UI 冒烟测试：「验证时段」窗口的增行 / 删行流程。
///
/// 为什么必须有它：删除行会让行容器离开可视树，若窗口内重复合并了 WPF-UI 的
/// 资源字典，样式重新解析时 WPF-UI 的样式动画会抛
/// ArgumentNullException("defaultDestinationValue")，用户侧看到的是
/// 「发生未处理的错误」弹窗（1.1.2 的真实故障）。Core 层自测碰不到 WPF 视觉树。
///
/// 退出码：0 = 通过，1 = 失败。
/// </summary>
internal static class Program
{
    /// <summary>与 App.xaml 一致的全局资源（问题正是窗口里又合并了一份这些字典）。</summary>
    private const string AppResourcesXaml = """
        <ResourceDictionary
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
            xmlns:ui="http://schemas.lepo.co/wpfui/2022/xaml">
            <ResourceDictionary.MergedDictionaries>
                <ui:ThemesDictionary Theme="Dark" />
                <ui:ControlsDictionary />
                <ResourceDictionary Source="/AppLock.UI;component/Themes/SharedResources.xaml" />
            </ResourceDictionary.MergedDictionaries>
        </ResourceDictionary>
        """;

    private static readonly List<string> Failures = new();

    [STAThread]
    private static int Main(string[] args)
    {
        bool nonInteractive = args.Contains("--ci", StringComparer.OrdinalIgnoreCase);

        // XamlReader 只能解析已加载程序集里的类型
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Wpf.Ui.dll"));

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = (ResourceDictionary)XamlReader.Parse(AppResourcesXaml);

        // 未处理异常同样是失败：1.1.2 的故障就是在这里被捕获后弹窗提示的
        app.DispatcherUnhandledException += (_, e) =>
        {
            Failures.Add($"未处理异常 {e.Exception.GetType().Name}：{e.Exception.Message}");
            e.Handled = true;
        };

        app.Startup += (_, _) =>
        {
            try
            {
                Run(nonInteractive);
            }
            catch (Exception ex)
            {
                Failures.Add("用例崩溃：" + ex);
            }
            finally
            {
                app.Shutdown();
            }
        };

        app.Run();

        foreach (string failure in Failures)
            Console.WriteLine("[失败] " + failure);

        Console.WriteLine(Failures.Count == 0
            ? "UI 冒烟测试：全部通过"
            : $"UI 冒烟测试：{Failures.Count} 项失败");

        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Check(string name, bool condition)
    {
        Console.WriteLine((condition ? "[通过] " : "[失败] ") + name);
        if (!condition) Failures.Add(name);
    }

    /// <summary>空转消息循环，让布局/渲染/样式解析都真正跑一遍。</summary>
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(milliseconds), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private static void Run(bool nonInteractive)
    {
        var initial = new List<TimeWindow>
        {
            new()
            {
                Days = new List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday },
                Start = "09:00",
                End = "18:00"
            },
            new()
            {
                Days = new List<DayOfWeek> { DayOfWeek.Saturday },
                Start = "10:00",
                End = "12:00"
            }
        };

        var editor = new ScheduleEditorWindow(initial);
        editor.Show();
        Pump(500);

        Check("初始显示 2 行", editor.Rows.Count == 2);

        try
        {
            editor.Rows.RemoveAt(0);   // 1.1.2 在这行抛 ArgumentNullException
            Pump(250);
            Check("删除一行后剩 1 行", editor.Rows.Count == 1);
        }
        catch (Exception ex)
        {
            Failures.Add($"删除行抛异常 {ex.GetType().Name}：{ex.Message}");
        }

        try
        {
            while (editor.Rows.Count > 0) editor.Rows.RemoveAt(0);
            Pump(250);
            Check("可以删空", editor.Rows.Count == 0);

            editor.Rows.Add(TimeRow.Weekdays());
            Pump(250);
            Check("删空后还能再加行", editor.Rows.Count == 1);
        }
        catch (Exception ex)
        {
            Failures.Add($"删空/再加行抛异常 {ex.GetType().Name}：{ex.Message}");
        }

        editor.Close();

        if (!nonInteractive) CheckFocusHelper();
        CheckVersionText();
        if (!nonInteractive) CheckPromptTyping();
        CheckPromptForceClose();
    }

    /// <summary>
    /// 看门狗超时必须能把弹窗关掉。
    ///
    /// PasswordPromptWindow 的 Closing 默认禁止关闭（只允许按钮关闭），
    /// 所以超时路径只能走 ForceClose；若只把桌面切回来不关窗口，
    /// UI 会永远卡在 ShowDialog 的模态循环里，之后就再也不弹密码框了
    /// （安全桌面验证时已实际复现）。
    /// </summary>
    private static void CheckPromptForceClose()
    {
        var prompt = new PasswordPromptWindow("notepad", @"C:\Windows\System32\notepad.exe");
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(300), DispatcherPriority.Background,
            (_, _) => prompt.ForceClose(), Dispatcher.CurrentDispatcher);

        timer.Start();
        bool? result = prompt.ShowDialog();
        timer.Stop();

        Check("超时强制关闭：模态弹窗返回取消且不被 Closing 拦住",
            result == false && !prompt.IsVisible);
    }

    /// <summary>
    /// 真场景模拟：密码弹窗由**后台进程**弹出（本进程），弹之前先让别的窗口占着前台，
    /// 然后不点鼠标，直接模拟键盘输入 —— 字必须进得了密码框。
    ///
    /// 这正是用户报的缺陷：弹窗带着光标出现，但敲键盘没反应，点一下才好。
    /// 根因是窗口没成为**系统前台窗口**（IsActive 为真不等于按键会送进来），
    /// 所以这里同时断言「窗口拿到前台」与「模拟输入的字确实进了密码框」。
    /// 只断言控件 Focused 是拦不住这个缺陷的（那时 Focused 已为 true）。
    /// </summary>
    private static void CheckPromptTyping()
    {
        // 先让记事本占住前台，充当「用户刚点的那个应用」
        Process? distractor = null;
        try
        {
            distractor = Process.Start("notepad.exe");
        }
        catch
        {
            // 记事本起不来也不影响用例：此时前台是别的窗口
        }
        Pump(800);

        // 与 Launcher 一样先放开前台窗口权限，避免测试进程被 Windows 前台锁拦截。
        AllowSetForegroundWindow(0xFFFFFFFF);

        var prompt = new PasswordPromptWindow("notepad", @"C:\Windows\System32\notepad.exe");
        prompt.Show();

        // WindowFocus 最多重试约 6 秒：Windows 前台锁、桌面切换和现有托盘进程
        // 都可能让第一次 Activate 延迟成功，不能用一个固定短等待制造偶发失败。
        for (int i = 0; i < 60 && !AppLock.UI.Native.WindowFocus.IsForeground(prompt); i++)
            Pump(120);

        bool foreground = AppLock.UI.Native.WindowFocus.IsForeground(prompt);
        if (!foreground && IsNonInteractiveForeground())
        {
            Console.WriteLine("[跳过] 当前 Windows 会话已锁屏或无交互桌面，无法验证前台输入");
            prompt.ForceClose();
            Pump(100);
            if (distractor is { HasExited: false }) distractor.Kill();
            return;
        }

        Check("密码弹窗能拿到系统前台窗口", foreground);

        // 前台不是我们就别模拟输入了：字会落到别的程序里（比如记事本）
        if (foreground)
        {
            var box = prompt.FindName("PasswordInput") as Wpf.Ui.Controls.PasswordBox;
            Console.WriteLine(
                $"  诊断: focused={System.Windows.Input.Keyboard.FocusedElement?.GetType().Name} " +
                $"boxFocused={box?.IsKeyboardFocused} active={prompt.IsActive} size={Marshal.SizeOf<INPUT>()}");

            uint sent = SendUnicode("x7q");
            Pump(400);

            Console.WriteLine($"  诊断: SendInput 成功发送 {sent} 个事件，Password=\"{box?.Password}\"");
            Check("弹窗后不点鼠标，键盘输入直接进密码框", box?.Password == "x7q");
        }

        // 非模态窗口不能直接设置 DialogResult，统一走 ForceClose 清理。
        prompt.ForceClose();
        Pump(100);

        if (distractor is { HasExited: false }) distractor.Kill();
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x2;
    private const uint KEYEVENTF_UNICODE = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        // 必须是最大的那个成员：x64 上 sizeof(INPUT) 必须是 40，
        // 否则 SendInput 直接返回 0（ERROR_INVALID_PARAMETER），什么都发不出去。
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static bool IsNonInteractiveForeground()
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return true;

        GetWindowThreadProcessId(foreground, out uint pid);
        if (pid == 0) return true;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("LockApp", StringComparison.OrdinalIgnoreCase)
                || process.ProcessName.Equals("LogonUI", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>逐字符模拟键盘（Unicode 方式），与真人敲键走同一条投递路径。返回成功发送的事件数。</summary>
    private static uint SendUnicode(string text)
    {
        uint sent = 0;
        foreach (char c in text)
        {
            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } }
                },
                new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
                    }
                }
            };

            sent += SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            Thread.Sleep(40);
        }

        return sent;
    }

    /// <summary>
    /// 主窗口必须显示版本号（左侧导航常驻 + 「关于」页）。
    ///
    /// 版本取程序集信息版本，由 installer\publish.ps1 用 -p:Version 注入；
    /// 写死占位符或 build 时漏注入，这里会直接暴露。
    /// </summary>
    private static void CheckVersionText()
    {
        var main = new AppLock.UI.MainWindow();

        static string? Text(Window w, string name)
            => (w.FindName(name) as System.Windows.Controls.TextBlock)?.Text;

        string? nav = Text(main, "NavVersionText");
        string? about = Text(main, "VersionText");

        Check("左侧导航显示版本号", nav is not null && nav.StartsWith("版本 ") && !nav.Contains('—'));
        Check("关于页显示版本号", about is not null && about.StartsWith("版本 ") && !about.Contains('—'));
    }

    /// <summary>
    /// 密码弹窗「出现就能直接输入」依赖 WindowFocus 把窗口真正推到前台并聚焦输入框。
    ///
    /// 只看控件有没有焦点不够：窗口未被激活时 WPF 的 Keyboard.FocusedElement 也会
    /// 等于输入框（光标照闪），但系统仍把按键投递给别的前台窗口，于是敲键盘无反应。
    /// </summary>
    private static void CheckFocusHelper()
    {
        var host = new Window { Width = 300, Height = 160, Title = "focus-probe" };
        var box = new System.Windows.Controls.PasswordBox();
        host.Content = box;

        host.Show();
        AppLock.UI.Native.WindowFocus.FocusInput(host, box);
        Pump(400);

        Check("WindowFocus 能把键盘焦点落到输入框",
            ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, box)
            && host.IsActive);

        host.Close();
        Pump(100);
    }
}
