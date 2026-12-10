using System.IO;
using System.Reflection;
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
    private static int Main()
    {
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
                Run();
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

    private static void Run()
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
    }
}
