using System.Collections.ObjectModel;
using System.Windows;
using AppLock.Core.Models;
using AppLock.Core.Security;

namespace AppLock.UI.Views;

/// <summary>免密放行时段编辑器（多段 + 按星期勾选）。</summary>
public partial class ScheduleEditorWindow
{
    public ObservableCollection<TimeRow> Rows { get; } = new();

    /// <summary>用户确认后的时段列表（取消时为空）。</summary>
    public List<TimeWindow> Result { get; } = new();

    public ScheduleEditorWindow(IEnumerable<TimeWindow>? initial)
    {
        InitializeComponent();

        if (initial != null)
        {
            foreach (var window in initial)
                Rows.Add(TimeRow.From(window));
        }

        // 首次使用时给出一条「工作日 09:00-18:00」，比空白更省事
        if (Rows.Count == 0) Rows.Add(TimeRow.Weekdays());

        RowsList.ItemsSource = Rows;
    }

    private void AddRow_Click(object sender, RoutedEventArgs e) => Rows.Add(TimeRow.Weekdays());

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        string preset = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
        Rows.Clear();
        Rows.Add(preset switch
        {
            "daily" => TimeRow.Daily(),
            "weekend" => TimeRow.Weekend(),
            _ => TimeRow.Weekdays()
        });
    }

    private void RemoveRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TimeRow row)
            Rows.Remove(row);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Result.Clear();

        for (int i = 0; i < Rows.Count; i++)
        {
            if (!Rows[i].TryBuild(out TimeWindow? window, out string? error))
            {
                MessageBox.Show($"第 {i + 1} 个时段无效：{error}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Result.Add(window!);
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

/// <summary>
/// 编辑器里的一行时段。
/// 属性必须可写：WPF 双向绑定会把控件值写回这里。
/// </summary>
public sealed class TimeRow
{
    public bool Mon { get; set; }
    public bool Tue { get; set; }
    public bool Wed { get; set; }
    public bool Thu { get; set; }
    public bool Fri { get; set; }
    public bool Sat { get; set; }
    public bool Sun { get; set; }

    public string Start { get; set; } = "09:00";
    public string End { get; set; } = "18:00";

    public static TimeRow Weekdays() => new()
    {
        Mon = true,
        Tue = true,
        Wed = true,
        Thu = true,
        Fri = true
    };

    public static TimeRow Daily() => new()
    {
        Mon = true,
        Tue = true,
        Wed = true,
        Thu = true,
        Fri = true,
        Sat = true,
        Sun = true
    };

    public static TimeRow Weekend() => new()
    {
        Sat = true,
        Sun = true
    };

    public static TimeRow From(TimeWindow window)
    {
        var days = window.Days ?? new List<DayOfWeek>();

        return new TimeRow
        {
            Mon = days.Contains(DayOfWeek.Monday),
            Tue = days.Contains(DayOfWeek.Tuesday),
            Wed = days.Contains(DayOfWeek.Wednesday),
            Thu = days.Contains(DayOfWeek.Thursday),
            Fri = days.Contains(DayOfWeek.Friday),
            Sat = days.Contains(DayOfWeek.Saturday),
            Sun = days.Contains(DayOfWeek.Sunday),
            Start = window.Start,
            End = window.End
        };
    }

    /// <summary>校验并转换为配置模型；失败时通过 error 给出原因。</summary>
    public bool TryBuild(out TimeWindow? window, out string? error)
    {
        window = null;

        var days = new List<DayOfWeek>(7);
        if (Mon) days.Add(DayOfWeek.Monday);
        if (Tue) days.Add(DayOfWeek.Tuesday);
        if (Wed) days.Add(DayOfWeek.Wednesday);
        if (Thu) days.Add(DayOfWeek.Thursday);
        if (Fri) days.Add(DayOfWeek.Friday);
        if (Sat) days.Add(DayOfWeek.Saturday);
        if (Sun) days.Add(DayOfWeek.Sunday);

        if (days.Count == 0)
        {
            error = "请至少勾选一天。";
            return false;
        }

        if (!ScheduleEvaluator.TryParseTime(Start, out _))
        {
            error = $"开始时间「{Start}」无效，应形如 09:00。";
            return false;
        }

        if (!ScheduleEvaluator.TryParseTime(End, out _))
        {
            error = $"结束时间「{End}」无效，应形如 18:00。";
            return false;
        }

        window = new TimeWindow
        {
            Days = days,
            Start = Start.Trim(),
            End = End.Trim()
        };
        error = null;
        return true;
    }
}
