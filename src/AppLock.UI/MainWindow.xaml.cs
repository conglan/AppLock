using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using AppLock.Core.Apps;
using AppLock.Core.Config;
using AppLock.Core.Ipc;
using AppLock.Core.Logging;
using AppLock.Core.Models;
using AppLock.Core.Security;
using AppLock.Core.SystemIntegration;
using AppLock.UI.Services;
using AppLock.UI.Views;
using Microsoft.Win32;

namespace AppLock.UI;

public partial class MainWindow
{
    private const string AllGroupsFilter = "全部分组";
    private const string UngroupedFilter = "未分组";
    private const string ReleasePageUrl = "https://github.com/conglan/AppLock/releases";
    private const string LatestReleaseApi =
        "https://api.github.com/repos/conglan/AppLock/releases/latest";
    private const int WM_GETMINMAXINFO = 0x0024;

    private AppLockConfig _config = new();
    private readonly ObservableCollection<ProtectedApp> _apps = new();

    /// <summary>UI 侧编辑中的放行时段副本，保存时写回 _config。</summary>
    private List<TimeWindow> _allowedWindows = new();
    private readonly ObservableCollection<LogRow> _logs = new();

    /// <summary>
    /// 配置是否已成功从服务读取。
    /// 若为 false（服务未运行 / IPC 失败），_config 只是默认值，
    /// 此时**禁止**回写配置，否则会用空配置覆盖磁盘上的真实配置（应用列表全部丢失）。
    /// </summary>
    private bool _configLoaded;

    /// <summary>
    /// 正在以代码方式同步 Toggle 状态（而非用户操作）。
    /// 用于抑制 Changed 事件，避免「进入系统集成页」就重新执行 IFEO 注册、
    /// 或弹出安全桌面风险确认框。
    /// </summary>
    private bool _syncingToggles;

    /// <summary>设置页即时保存是否正在进行（用于合并连续改动）。</summary>
    private bool _autoSaveRunning;

    /// <summary>等待中的即时保存（连续改动期间置位，去抖结束后再落盘）。</summary>
    private bool _autoSavePending;

    /// <summary>代码回填界面时抑制自动保存事件。</summary>
    private bool _suppressAutoSave;

    /// <summary>代码重建分组筛选列表时抑制 SelectionChanged。</summary>
    private bool _suppressGroupFilter;

    /// <summary>
    /// 窗口已隐藏到托盘、界面资源已释放。
    /// 再次显示时需要重新加载数据（见 OnIsVisibleChanged）。
    /// </summary>
    private bool _resourcesReleased;

    public MainWindow()
    {
        InitializeComponent();
        AppsListView.ItemsSource = _apps;
        LogsListView.ItemsSource = _logs;

        ApplyVersionText();

        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
        IsVisibleChanged += OnIsVisibleChanged;

        // 垂直滚动条会占用视图宽度：出现/消失时同步表头右边距，否则固定列会错位
        AppsListView.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, _) => UpdateAppsHeaderMargin()));

        UpdateSelectionDependentButtons();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WindowProcedure);
    }

    private IntPtr WindowProcedure(
        IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WM_GETMINMAXINFO || lParam == IntPtr.Zero)
            return IntPtr.Zero;

        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        info.MinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        info.MinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        Marshal.StructureToPtr(info, lParam, fDeleteOld: false);
        handled = true;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    /// <summary>
    /// 显示程序版本号（左侧导航常驻 + 「关于」页）。
    ///
    /// 取的是程序集信息版本，而不是注册表卸载项版本：
    ///   1. 由 installer\publish.ps1 用 -p:Version 注入，与安装包版本同源
    ///   2. 直接覆盖二进制（未走安装包）时也能反映真实构建
    /// </summary>
    private void ApplyVersionText()
    {
        string version = GetAppVersion();
        NavVersionText.Text = "版本 " + version;
        VersionText.Text = $"版本 {version} · .NET {Environment.Version.ToString(3)}";
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(MainWindow).Assembly;

        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        // informational 形如 1.1.7+abcdef0（带源码版本后缀），只取版本部分
        if (!string.IsNullOrWhiteSpace(informational))
            return informational.Split('+')[0];

        return assembly.GetName().Version?.ToString(3) ?? "未知";
    }

    /// <summary>
    /// 让表头右侧与行内容的实际右边界对齐。
    /// 行内容 = ListView 内边距 8 + 行内 Grid 边距 8 = 16；
    /// 出现垂直滚动条时行宽再减一个滚动条宽度，表头需同步补上。
    /// </summary>
    private void UpdateAppsHeaderMargin()
    {
        double reserved = 0;
        if (FindDescendant<ScrollViewer>(AppsListView) is { } sv &&
            sv.ComputedVerticalScrollBarVisibility == Visibility.Visible)
        {
            reserved = SystemParameters.VerticalScrollBarWidth;
        }

        AppsHeader.Margin = new Thickness(16, 12, 16 + reserved, 8);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    /// <summary>关闭窗口时隐藏到托盘，而不是退出程序。</summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (App.IsPreviewMode) return;

        // 真正退出时（托盘菜单「退出」）不拦截
        if (App.IsExiting) return;

        e.Cancel = true;
        Hide();

        // 隐藏后释放界面资源：图标位图、列表数据、日志行。
        // 托盘常驻时这些数据没有意义，却会长期占用内存。
        ReleaseUiResources();
    }

    /// <summary>窗口重新显示时，若之前释放过资源则重新加载。</summary>
    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && _resourcesReleased)
        {
            _resourcesReleased = false;
            await ReloadAfterShowAsync();
        }
    }

    /// <summary>
    /// 释放界面持有的内存。
    ///
    /// 主要释放对象：
    ///   1. 每个受保护应用的图标 BitmapSource（每个约 100–300 KB）
    ///   2. 应用列表 / 日志列表的 ObservableCollection 元素
    ///   3. ListView 的 ItemsSource 引用
    /// 最后把工作集归还给系统（页面被换出，需要时再按需换入）。
    /// </summary>
    private void ReleaseUiResources()
    {
        try
        {
            // 1. 释放图标位图（这是最大的单项占用）
            foreach (var app in _config.ProtectedApps)
                app.IconSource = null;

            // 2. 清空列表数据
            _apps.Clear();
            _logs.Clear();

            // 3. 断开 ListView 绑定，让可视化树释放容器
            AppsListView.ItemsSource = null;
            LogsListView.ItemsSource = null;

            // 4. 强制回收 + 归还工作集
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            TrimWorkingSet();

            _resourcesReleased = true;
        }
        catch
        {
            // 释放失败不影响功能
        }
    }

    /// <summary>窗口重新显示后恢复数据。</summary>
    private async Task ReloadAfterShowAsync()
    {
        AppsListView.ItemsSource = _apps;
        LogsListView.ItemsSource = _logs;

        await LoadConfigAsync(attempts: 2);
        RefreshApps();
        UpdateStatus();

        if (!_configLoaded) _ = RetryLoadConfigAsync();
    }

    /// <summary>
    /// 把当前进程的工作集归还给系统。
    /// 传 -1,-1 表示由系统决定裁剪量；页面被换出到页面文件，
    /// 下次访问时按需换入，不影响功能。
    /// </summary>
    private static void TrimWorkingSet()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(process.Handle, -1, -1);
        }
        catch
        {
            // 非关键操作
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, int minSize, int maxSize);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (App.IsPreviewMode)
        {
            LoadPreviewConfig();
            return;
        }

        // 开机自启时服务可能尚未就绪：多试几次，避免把默认值当成真实配置显示
        await LoadConfigAsync(attempts: 3);
        RefreshApps();
        await RefreshLogsAsync();
        UpdateStatus();

        // 首次启动强制设置密码，避免出现「无密码保护」的空窗期。
        // 仅在配置成功从服务读取时才提示：若服务未运行，_config 是默认值，
        // 此时提示「首次设置密码」会误导用户（实际可能早已设置过）。
        if (!_configLoaded)
        {
            _ = RetryLoadConfigAsync();
            return;
        }

        if (!_config.PasswordConfigured)
        {
            _ = Dispatcher.BeginInvoke(new Action(PromptFirstTimePassword));
        }
    }

    private void LoadPreviewConfig()
    {
        _config = new AppLockConfig
        {
            PasswordConfigured = true,
            ProtectionEnabled = true,
            TempUnlockMinutes = 10,
            TempUnlockGlobal = true,
            ProtectedApps =
            {
                new ProtectedApp
                {
                    DisplayName = "记事本",
                    FileName = "notepad.exe",
                    ExecutablePath = @"C:\Windows\System32\notepad.exe",
                    Group = "办公",
                    DailyUsageLimitMinutes = 60,
                    Enabled = true
                },
                new ProtectedApp
                {
                    DisplayName = "计算器",
                    FileName = "calc.exe",
                    ExecutablePath = @"C:\Windows\System32\calc.exe",
                    Group = "工具",
                    Enabled = true
                },
                new ProtectedApp
                {
                    DisplayName = "命令提示符",
                    FileName = "cmd.exe",
                    ExecutablePath = @"C:\Windows\System32\cmd.exe",
                    Group = "开发",
                    DailyUsageLimitMinutes = 30,
                    Enabled = false
                }
            },
            AllowedWindows =
            {
                new TimeWindow
                {
                    Days = { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                             DayOfWeek.Thursday, DayOfWeek.Friday },
                    Start = "09:00",
                    End = "18:00"
                }
            },
            TrustedParents = { "code*" }
        };
        _configLoaded = true;
        _allowedWindows = _config.AllowedWindows.Select(w => w.Clone()).ToList();
        ApplyImportedConfigToUi();
        PasswordStatusText.Text = "预览模式：未连接后台服务";
        PolicyStatusText.Text = "预览模式：策略导入导出不会执行。";
        UpdateStatusText.Text = "预览模式：版本更新检查不会执行。";
    }

    /// <summary>首次启动时引导设置密码。</summary>
    private async void PromptFirstTimePassword()
    {
        MessageBox.Show(
            "首次使用需要先设置应用锁密码。\n\n此密码用于打开受保护应用，请务必牢记。",
            "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);

        var dialog = new ChangePasswordWindow(requireOldPassword: false);
        if (dialog.ShowDialog() == true)
        {
            // 密码走专用 IPC 命令，不塞进 _config（服务独有字段）
            string hash = PasswordHasher.Hash(dialog.NewPassword);
            string response = await ServiceClient.SetPasswordAsync(hash, string.Empty);

            if (response == IpcResponses.Success)
            {
                _config.PasswordConfigured = true;
                PasswordStatusText.Text = "已设置密码";
            }
            else
            {
                MessageBox.Show("设置密码失败：服务未响应。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            MessageBox.Show(
                "未设置密码，应用保护功能将无法生效。\n可随时在「安全设置」中设置。",
                "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── 配置 ─────────────────────────

    /// <summary>
    /// 从服务读取配置（UI 以普通权限运行，无法直接读 ProgramData）。
    /// 服务不可用时回退到本地读取（仅开发/管理员场景有效）。
    ///
    /// 必须重试：UI 往往比服务先起来（开机自启），首次 IPC 会因管道未就绪
    /// 而失败。旧实现只读一次，失败后 _config 就一直是**默认值**，
    /// 界面把「临时解锁对所有应用生效」等默认值当真值显示，
    /// 看起来就像是「设置自己又变回去了」。
    /// </summary>
    private async Task<bool> LoadConfigAsync(int attempts = 1)
    {
        string? json = null;
        for (int i = 0; i < Math.Max(1, attempts); i++)
        {
            json = await ServiceClient.GetConfigAsync();
            if (!string.IsNullOrEmpty(json)) break;
            if (i < attempts - 1) await Task.Delay(500 * (i + 1));
        }

        _configLoaded = false;

        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                _config = JsonSerializer.Deserialize<AppLockConfig>(json, ConfigStore.JsonOptions)
                          ?? new AppLockConfig();
                _configLoaded = true;
            }
            catch
            {
                _config = ConfigStore.Load();
                _configLoaded = false;
            }
        }
        else
        {
            // 服务不可用：如果界面已经加载过真实配置，保留当前列表，
            // 刷新失败不能把用户正在看的分组/应用清空。
            if (!_configLoaded && _config.ProtectedApps.Count == 0)
                _config = ConfigStore.Load();
            _configLoaded = false;
        }

        // 以代码方式同步控件状态时抑制 Changed 事件，
        // 避免加载配置就触发「保存配置」等副作用。
        bool previousSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        _syncingToggles = true;
        try
        {
            ProtectionToggle.IsChecked = _config.ProtectionEnabled;
            UnlockMinutesBox.Value = _config.TempUnlockMinutes;
            GlobalUnlockToggle.IsChecked = _config.TempUnlockGlobal;
            MaxAttemptsBox.Value = _config.MaxFailedAttempts;
            LockoutSecondsBox.Value = _config.LockoutSeconds;
            PollingBox.Value = _config.PollingIntervalMs;
            AuditToggle.IsChecked = _config.AuditLoggingEnabled;
        }
        finally
        {
            _syncingToggles = false;
            _suppressAutoSave = previousSuppress;
        }

        _allowedWindows = _config.AllowedWindows.Select(w => w.Clone()).ToList();
        UpdateScheduleSummary();

        RefreshTrustedParents();
        RefreshGroupFilter();

        PasswordStatusText.Text = _config.PasswordConfigured ? "已设置密码" : "尚未设置密码，请先设置";

        return _configLoaded;
    }

    /// <summary>
    /// 服务比 UI 晚启动时，后台补读配置并刷新界面。
    /// 否则界面会长期停留在默认值（开关看起来全是“开”），而实际配置并非如此。
    /// </summary>
    private async Task RetryLoadConfigAsync()
    {
        for (int i = 0; i < 6 && !_configLoaded; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2 * (i + 1)));
            if (_configLoaded) return;

            if (!await LoadConfigAsync()) continue;

            RefreshApps();
            UpdateStatus();
            RefreshSystemStatus();

            // 托盘可见性也依赖配置，这里同步一次
            if (!App.IsPreviewMode && Application.Current is App app)
                app.SetTrayIconVisible(!_config.HideTrayIcon);

            // 首次启动的密码引导也需要在拿到真配置后再判定
            if (!_config.PasswordConfigured) PromptFirstTimePassword();
        }
    }

    /// <summary>
    /// 把「设置」页控件上的当前值采集进 _config。
    ///
    /// 关键：任何保存路径（切保护总开关、增删应用、改时段…）推送前都必须先采集。
    /// 否则用户在设置页拨动了开关却没点「保存设置」，随后任意一次其它保存
    /// 都会把 _config 里**旧的**值重新落盘，表现为「明明关掉了，重启后又变回打开」。
    /// </summary>
    private void CollectSettingsFromUi()
    {
        _config.TempUnlockMinutes = (int)(UnlockMinutesBox.Value ?? 10);
        _config.TempUnlockGlobal = GlobalUnlockToggle.IsChecked == true;
        _config.MaxFailedAttempts = (int)(MaxAttemptsBox.Value ?? 5);
        _config.LockoutSeconds = (int)(LockoutSecondsBox.Value ?? 60);
        _config.PollingIntervalMs = (int)(PollingBox.Value ?? 300);
        _config.AuditLoggingEnabled = AuditToggle.IsChecked == true;
        _config.AllowedWindows = _allowedWindows.Select(w => w.Clone()).ToList();
    }

    /// <summary>
    /// 保存配置：只通过 IPC 交给服务落盘（服务以 SYSTEM 运行，有写权限）。
    /// UI 本地不再调用 ConfigStore.Save，避免普通权限下 ACL 拒绝。
    ///
    /// 安全前提：配置必须已成功从服务读取（_configLoaded）。
    /// 否则 _config 只是默认值，回写会抹掉磁盘上的真实配置。
    /// </summary>
    private async Task<bool> PushConfigAsync(bool silent = false, bool collectFromUi = true)
    {
        if (!_configLoaded)
        {
            if (!silent)
            {
                MessageBox.Show(
                    "无法连接到 AppLock 服务，配置未保存。\n\n" +
                    "请确认服务已安装并正在运行，然后点击「刷新」重新加载配置。",
                    "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }

        // 推送前先把界面上的真实值采集一遍，避免「改了没点保存」的值被旧值覆盖。
        // 策略导入已经在候选配置上完成合并，不能再被当前界面旧值覆盖。
        if (collectFromUi)
            CollectSettingsFromUi();

        if (!await EnsureSettingsAuthorizedAsync(silent))
        {
            await ReloadAfterFailedAuthorizationAsync();
            return false;
        }

        try
        {
            // 必须用单行 JSON：管道协议按行传输，多行 JSON 会被 ReadLine 截断
            var singleLineOptions = new JsonSerializerOptions(ConfigStore.JsonOptions)
            {
                WriteIndented = false
            };
            string json = JsonSerializer.Serialize(_config, singleLineOptions);
            string response = await ServiceClient.UpdateConfigAsync(SettingsSession.Token, json);

            if (response == IpcResponses.Unauthorized)
            {
                SettingsSession.Clear();
                if (!await EnsureSettingsAuthorizedAsync(silent: false))
                {
                    await ReloadAfterFailedAuthorizationAsync();
                    return false;
                }

                response = await ServiceClient.UpdateConfigAsync(SettingsSession.Token, json);
            }

            return response == "SUCCESS";
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> EnsureSettingsAuthorizedAsync(bool silent)
    {
        if (!_config.PasswordConfigured) return true;
        return await SettingsSession.EnsureAuthorizedAsync(this);
    }

    private async Task ReloadAfterFailedAuthorizationAsync()
    {
        await LoadConfigAsync(attempts: 1);
        RefreshApps();
        RefreshTrustedParents();
        UpdateScheduleSummary();
        UpdateStatus();
    }

    private void SetToggleWithoutEvents(Wpf.Ui.Controls.ToggleSwitch toggle, bool value)
    {
        _syncingToggles = true;
        try { toggle.IsChecked = value; }
        finally { _syncingToggles = false; }
    }

    private void UpdateStatus()
    {
        if (!_configLoaded)
        {
            StatusText.Text = "未连接到服务 · 请先安装并启动 AppLock 服务";
            return;
        }

        StatusText.Text = _config.ProtectionEnabled
            ? $"保护中 · {_config.ProtectedApps.Count(a => a.Enabled)} 个启用 / 共 {_config.ProtectedApps.Count} 个"
            : "保护已暂停";
    }

    // ───────────────────────── 应用列表 ─────────────────────────

    private void RefreshApps()
    {
        string selectedGroup = GroupFilterCombo.SelectedItem as string ?? AllGroupsFilter;
        string search = AppSearchBox.Text?.Trim() ?? string.Empty;
        _apps.Clear();
        foreach (var app in _config.ProtectedApps)
        {
            if (MatchesGroupFilter(app, selectedGroup) &&
                MatchesAppSearch(app, search))
            {
                // 运行时填充图标（不持久化）
                app.IconSource = LoadIcon(app.ExecutablePath);
                _apps.Add(app);
            }
        }

        EmptyAppsHint.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectionDependentButtons();
        UpdateStatus();

        // 项数变化可能引起滚动条出现/消失，重新对齐表头
        Dispatcher.BeginInvoke(UpdateAppsHeaderMargin, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static bool MatchesGroupFilter(ProtectedApp app, string filter)
    {
        if (filter == AllGroupsFilter) return true;

        string group = (app.Group ?? string.Empty).Trim();
        return filter == UngroupedFilter
            ? group.Length == 0
            : group.Equals(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void AppsSelection_Changed(object sender, SelectionChangedEventArgs e)
        => UpdateSelectionDependentButtons();

    private void UpdateSelectionDependentButtons()
    {
        bool hasSelection = AppsListView.SelectedItems.Count > 0;
        RemoveAppButton.IsEnabled = hasSelection;
        EnableSelectedButton.IsEnabled = hasSelection;
        DisableSelectedButton.IsEnabled = hasSelection;
        SetGroupButton.IsEnabled = hasSelection;
        AppScheduleButton.IsEnabled = hasSelection;
        EditAppScheduleButton.IsEnabled = hasSelection;
        SetDailyUsageLimitButton.IsEnabled = hasSelection;
    }

    private static bool MatchesAppSearch(ProtectedApp app, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;

        return (app.DisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (app.FileName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (app.Publisher?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (app.Group?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (app.ExecutablePath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void AppSearch_Changed(object sender, TextChangedEventArgs e) => RefreshApps();

    private void RefreshGroupFilter()
    {
        string? previous = GroupFilterCombo.SelectedItem as string;
        var groups = (_config.ProtectedApps ?? new List<ProtectedApp>())
            .Select(a => (a.Group ?? string.Empty).Trim())
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        bool hasUngrouped = (_config.ProtectedApps ?? new List<ProtectedApp>())
            .Any(a => string.IsNullOrWhiteSpace(a.Group));

        var items = new List<string> { AllGroupsFilter };
        if (hasUngrouped) items.Add(UngroupedFilter);
        items.AddRange(groups.Select(g => g));

        _suppressGroupFilter = true;
        try
        {
            GroupFilterCombo.ItemsSource = items;
            GroupFilterCombo.SelectedItem =
                previous != null && items.Contains(previous, StringComparer.OrdinalIgnoreCase)
                    ? previous
                    : AllGroupsFilter;
        }
        finally
        {
            _suppressGroupFilter = false;
        }
    }

    private void GroupFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGroupFilter) return;
        RefreshApps();
    }

    private async void SetGroup_Click(object sender, RoutedEventArgs e)
    {
        var selected = AppsListView.SelectedItems
            .Cast<ProtectedApp>()
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var groups = selected
            .Select(a => (a.Group ?? string.Empty).Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        string initial = groups.Count == 1 ? groups[0] : string.Empty;

        var dialog = new Views.GroupEditorWindow(initial) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        foreach (var app in selected)
            app.Group = dialog.GroupName;

        RefreshGroupFilter();
        RefreshApps();
        await PushConfigAsync();
    }

    private async void EnableSelected_Click(object sender, RoutedEventArgs e)
        => await SetSelectedEnabledAsync(true);

    private async void DisableSelected_Click(object sender, RoutedEventArgs e)
        => await SetSelectedEnabledAsync(false);

    private async Task SetSelectedEnabledAsync(bool enabled)
    {
        var selected = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        bool changed = false;
        foreach (var app in selected)
        {
            if (app.Enabled == enabled) continue;
            app.Enabled = enabled;
            changed = true;
        }

        if (!changed) return;

        RefreshApps();
        await PushConfigAsync();
    }

    /// <summary>
    /// 从 exe 提取图标为 WPF ImageSource。
    ///
    /// 关键：按显示尺寸（24×24）解码，而不是原始尺寸。
    /// 系统图标常见 32/48/256 像素，256×256 的 32 位位图约 256 KB，
    /// 几十个应用就会占用数 MB。按 24×24 解码后每个仅约 2 KB。
    /// </summary>
    private static System.Windows.Media.ImageSource? LoadIcon(string exePath)
    {
        try
        {
            using var icon = Services.IconFactory.ExtractAppIcon(exePath);
            if (icon == null) return null;

            var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

            // 冻结：允许跨线程共享，且不参与变更通知，减少内存与 CPU 开销
            bitmap.Freeze();

            // 缩放到实际显示尺寸（ListView 中为 24×24）
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(
                bitmap,
                new System.Windows.Media.ScaleTransform(
                    24.0 / bitmap.PixelWidth,
                    24.0 / bitmap.PixelHeight));
            scaled.Freeze();

            return scaled;
        }
        catch
        {
            return null;
        }
    }

    private async void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要保护的应用",
            Filter = "可执行文件 (*.exe)|*.exe",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true) return;

        int added = 0;
        foreach (string path in dialog.FileNames)
        {
            try
            {
                var app = AppMetadataReader.Read(path);
                string selectedGroup = GroupFilterCombo.SelectedItem as string ?? AllGroupsFilter;
                if (selectedGroup != AllGroupsFilter && selectedGroup != UngroupedFilter)
                    app.Group = selectedGroup;

                // 去重：同文件名 + 同发布者视为重复
                bool exists = _config.ProtectedApps.Any(a =>
                    a.FileName.Equals(app.FileName, StringComparison.OrdinalIgnoreCase) &&
                    a.Publisher == app.Publisher);

                if (exists) continue;

                _config.ProtectedApps.Add(app);
                added++;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"无法读取 {Path.GetFileName(path)}：\n{ex.Message}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        if (added == 0)
        {
            MessageBox.Show("所选应用已在保护列表中。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RefreshApps();
        await PushConfigAsync();
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择要保护的文件夹",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        string folderPath = dialog.FolderName;

        // 去重：同一目录（忽略大小写与末尾分隔符）只允许一条规则
        string normalized = folderPath.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        bool exists = _config.ProtectedApps.Any(a =>
            a.RuleType == RuleType.Folder &&
            string.Equals(
                a.ExecutablePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                normalized,
                StringComparison.OrdinalIgnoreCase));

        if (exists)
        {
            MessageBox.Show("该文件夹已在保护列表中。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 统计目录下的 exe 数量，让用户确认影响范围
        int exeCount = 0;
        try
        {
            exeCount = Directory.EnumerateFiles(
                folderPath, "*.exe", SearchOption.AllDirectories).Count();
        }
        catch
        {
            // 无权限枚举时忽略，不影响添加
        }

        string confirmMessage =
            $"将保护整个文件夹：\n{folderPath}\n\n" +
            $"该文件夹及其子文件夹下的所有程序（当前约 {exeCount} 个 .exe）" +
            $"启动时都需要输入密码。\n\n" +
            "注意：把程序复制到该文件夹外即可绕过此规则。\n\n" +
            "确定要添加吗？";

        if (MessageBox.Show(confirmMessage, "AppLock · 添加文件夹保护",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            var app = AppMetadataReader.ReadFolder(folderPath);

            string selectedGroup = GroupFilterCombo.SelectedItem as string ?? AllGroupsFilter;
            if (selectedGroup != AllGroupsFilter && selectedGroup != UngroupedFilter)
                app.Group = selectedGroup;

            _config.ProtectedApps.Add(app);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法添加文件夹：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RefreshApps();
        await PushConfigAsync();
    }

    private async void RemoveApp_Click(object sender, RoutedEventArgs e)
    {
        var selected = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        string prompt = selected.Count == 1
            ? $"确定要移除「{selected[0].DisplayName}」的保护吗？"
            : $"确定要移除选中的 {selected.Count} 个应用吗？";
        var result = MessageBox.Show(prompt, "AppLock",
            MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        foreach (var app in selected)
            _config.ProtectedApps.Remove(app);

        RefreshGroupFilter();
        RefreshApps();
        await PushConfigAsync();
    }

    private async void RefreshApps_Click(object sender, RoutedEventArgs e)
    {
        await LoadConfigAsync(attempts: 2);
        RefreshApps();
        UpdateStatus();
    }

    // ───────────────────────── 设置 ─────────────────────────

    /// <summary>
    /// 从设置页退出 AppLock（需验证密码）。
    ///
    /// 托盘图标被隐藏时托盘菜单里的「退出」就没了，必须保留一个不依赖托盘的入口，
    /// 否则用户只能去任务管理器结束进程。
    /// </summary>
    private async void ExitApplication_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) await app.ExitApplicationAsync();
    }

    /// <summary>设置页的数字项变更（解锁时长/失败阈值/冷却/扫描间隔）。</summary>
    private void SettingsNumber_Changed(object sender, Wpf.Ui.Controls.NumberBoxValueChangedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles || _suppressAutoSave) return;
        _ = AutoSaveSettingsAsync();
    }

    /// <summary>设置页的开关变更（审计日志）。</summary>
    private void SettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles || _suppressAutoSave) return;
        _ = AutoSaveSettingsAsync();
    }

    /// <summary>
    /// 设置页即时保存：连续改动（按住数字框微调按钮、快速连续切换开关）
    /// 合并成一次落盘。
    ///
    /// 400ms 内没有新的改动才真正推送：避免每一下按键都重写 config.state，
    /// 从而频繁触服务端热重载与审计日志刷屏。
    /// </summary>
    private async Task AutoSaveSettingsAsync()
    {
        if (_suppressAutoSave) return;

        if (_autoSaveRunning)
        {
            _autoSavePending = true;
            return;
        }

        _autoSaveRunning = true;
        try
        {
            do
            {
                _autoSavePending = false;
                await Task.Delay(400);
            }
            while (_autoSavePending);

            // silent：不弹框，失败只改状态栏，避免连续修改时被弹窗打断
            if (!await PushConfigAsync(silent: true))
                StatusText.Text = _config.PasswordConfigured && !SettingsSession.IsAuthorized
                    ? "设置未保存：未通过密码验证"
                    : "保存失败：服务未响应";
        }
        finally
        {
            _autoSaveRunning = false;
        }
    }

    // ───────────────────────── 免密放行时段 ─────────────────────────

    private void UpdateScheduleSummary()
    {
        ScheduleSummaryText.Text = _allowedWindows.Count == 0
            ? "未设置（任何时间都按解锁时长）"
            : $"{ScheduleEvaluator.Describe(_allowedWindows)}（时段内只需验证一次）";
    }

    private async void EditSchedule_Click(object sender, RoutedEventArgs e)
    {
        var editor = new ScheduleEditorWindow(_allowedWindows) { Owner = this };
        if (editor.ShowDialog() != true) return;

        _allowedWindows = editor.Result;
        UpdateScheduleSummary();
        await SaveScheduleAsync();
    }

    private async void ClearSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_allowedWindows.Count == 0) return;

        var confirm = MessageBox.Show(
            "清除后所有受保护应用在任何时间都需要密码，确定吗？",
            "AppLock", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        _allowedWindows = new List<TimeWindow>();
        UpdateScheduleSummary();
        await SaveScheduleAsync();
    }

    private async Task SaveScheduleAsync()
    {
        _config.AllowedWindows = _allowedWindows.Select(w => w.Clone()).ToList();

        bool pushed = await PushConfigAsync();
        MessageBox.Show(pushed ? "验证时段已保存并生效。" : "保存失败：服务未响应。",
            "AppLock", MessageBoxButton.OK,
            pushed ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    /// <summary>为选中的应用设置例外：继承全局验证时段，或任何时间都按解锁时长。</summary>
    private async void AppSchedule_Click(object sender, RoutedEventArgs e)
    {
        var selected = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var result = MessageBox.Show(
            $"将同时修改选中的 {selected.Count} 个应用。\n\n" +
            $"全局时段：{ScheduleEvaluator.Describe(_allowedWindows)}\n\n" +
            "是 = 继承全局时段（时段内只需验证一次）\n" +
            "否 = 不使用时段（始终按解锁时长）\n" +
            "如需维护窗口或独立时段，请使用「自定义时段…」按钮。",
            "验证时段策略", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        if (result == MessageBoxResult.Cancel) return;

        var mode = result == MessageBoxResult.Yes
            ? ScheduleMode.Inherit
            : ScheduleMode.Disabled;
        foreach (var app in selected)
            app.ScheduleMode = mode;

        RefreshApps();
        await PushConfigAsync();
    }

    private async void EditAppSchedule_Click(object sender, RoutedEventArgs e)
    {
        var selected = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var editor = new ScheduleEditorWindow(selected[0].AllowedWindows) { Owner = this };
        if (editor.ShowDialog() != true) return;

        foreach (var app in selected)
        {
            app.ScheduleMode = ScheduleMode.Custom;
            app.AllowedWindows = editor.Result.Select(w => w.Clone()).ToList();
        }

        RefreshApps();
        await PushConfigAsync();
    }

    private async void SetDailyUsageLimit_Click(object sender, RoutedEventArgs e)
    {
        var selected = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中选择一个或多个应用。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var limits = selected
            .Select(a => a.DailyUsageLimitMinutes)
            .Distinct()
            .ToList();
        int initial = limits.Count == 1 ? limits[0] : 0;

        var dialog = new UsageLimitWindow(initial) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        foreach (var app in selected)
            app.DailyUsageLimitMinutes = dialog.LimitMinutes;

        RefreshApps();
        await PushConfigAsync();
    }

    // ───────────────────────── 受信任父进程 ─────────────────────────

    private void RefreshTrustedParents()
    {
        TrustedParentsList.ItemsSource = null;
        TrustedParentsList.ItemsSource = _config.TrustedParents;
    }

    private async void AddTrustedParent_Click(object sender, RoutedEventArgs e)
    {
        string value = TrustedParentInput.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(value)) return;

        // 危险值二次确认
        if (value == "*")
        {
            var confirm = MessageBox.Show(
                "填写 * 会放行所有父进程启动的受保护应用，等同于关闭全部保护。\n\n确定要添加吗？",
                "AppLock · 风险确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes) return;
        }

        if (_config.TrustedParents.Any(p => p.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("该条目已存在。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _config.TrustedParents.Add(value);
        TrustedParentInput.Text = string.Empty;
        RefreshTrustedParents();

        bool pushed = await PushConfigAsync();
        if (!pushed)
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void RemoveTrustedParent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string value }) return;

        _config.TrustedParents.RemoveAll(p => p.Equals(value, StringComparison.OrdinalIgnoreCase));
        RefreshTrustedParents();

        bool pushed = await PushConfigAsync();
        if (!pushed)
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void ProtectionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        _config.ProtectionEnabled = ProtectionToggle.IsChecked == true;
        UpdateStatus();
        await PushConfigAsync();
    }

    /// <summary>
    /// 「临时解锁对所有应用生效」即时保存。
    ///
    /// 以前只有点「保存设置」才落盘：用户拨动开关后直接关窗，或顺手改了别的设置，
    /// 服务端保存的仍是旧值，下次启动读回来的就是「已打开」。
    /// </summary>
    private async void GlobalUnlockToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        bool global = GlobalUnlockToggle.IsChecked == true;
        CollectSettingsFromUi();

        if (await PushConfigAsync(silent: true)) return;

        // 保存失败：回滚开关，避免界面显示与实际配置不一致
        _syncingToggles = true;
        try
        {
            GlobalUnlockToggle.IsChecked = !global;
        }
        finally
        {
            _syncingToggles = false;
        }

        _config.TempUnlockGlobal = !global;
        StatusText.Text = "保存失败：服务未响应";
    }

    private async void ExportPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (!_configLoaded)
        {
            MessageBox.Show("请先连接 AppLock 服务并加载配置。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
        CollectSettingsFromUi();

        var dialog = new SaveFileDialog
        {
            Title = "导出 AppLock 策略",
            Filter = "AppLock 策略包 (*.json)|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            FileName = $"AppLock-Policy-{DateTime.Now:yyyyMMdd-HHmm}.json"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var selectedApps = AppsListView.SelectedItems.Cast<ProtectedApp>().ToList();
            bool exportSelectedOnly = false;
            if (selectedApps.Count > 0)
            {
                var scope = MessageBox.Show(
                    $"当前选中 {selectedApps.Count} 个应用。\n\n" +
                    "是：仅导出选中应用。\n" +
                    "否：导出全部受保护应用。\n" +
                    "取消：停止导出。",
                    "导出范围", MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question, MessageBoxResult.No);

                if (scope == MessageBoxResult.Cancel) return;
                exportSelectedOnly = scope == MessageBoxResult.Yes;
            }

            var package = PolicyPackage.FromConfig(
                _config, exportSelectedOnly ? selectedApps : null);
            string json = JsonSerializer.Serialize(package, ConfigStore.JsonOptions);
            await File.WriteAllTextAsync(dialog.FileName, json, new UTF8Encoding(false));
            PolicyStatusText.Text =
                $"已导出 {package.ProtectedApps.Count} 个应用" +
                $"{(exportSelectedOnly ? "（选中应用）" : string.Empty)}，未包含任何密码。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出策略失败：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ImportPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (!_configLoaded)
        {
            MessageBox.Show("请先连接 AppLock 服务并加载配置。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var dialog = new OpenFileDialog
        {
            Title = "导入 AppLock 策略",
            Filter = "AppLock 策略包 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length > 5 * 1024 * 1024)
            {
                MessageBox.Show("策略文件超过 5 MB，已拒绝导入。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string json = await File.ReadAllTextAsync(dialog.FileName);
            var options = new JsonSerializerOptions(ConfigStore.JsonOptions)
            {
                PropertyNameCaseInsensitive = true
            };
            var package = JsonSerializer.Deserialize<PolicyPackage>(json, options);

            if (package == null)
            {
                MessageBox.Show("策略文件为空或格式错误。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!package.TryValidate(out string error))
            {
                MessageBox.Show($"策略文件无效：\n{error}", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string summary =
                $"应用：{package.ProtectedApps.Count}\n" +
                $"全局时段：{package.AllowedWindows.Count}\n" +
                $"受信任父进程：{package.TrustedParents.Count}\n" +
                $"保护总开关：{(package.Settings.ProtectionEnabled ? "开启" : "暂停")}\n\n" +
                "是：合并导入，保留本机中策略包没有的项目。\n" +
                "否：替换导入，清空本机应用、时段和父进程列表后再导入。\n" +
                "取消：不修改任何设置。";

            var modeResult = MessageBox.Show(
                summary, "确认导入策略", MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel);

            if (modeResult == MessageBoxResult.Cancel) return;

            var mode = modeResult == MessageBoxResult.Yes
                ? PolicyImportMode.Merge
                : PolicyImportMode.Replace;

            string impact = BuildPolicyImportPreview(_config, package, mode);
            var impactConfirm = MessageBox.Show(
                impact + "\n\n确定应用这份策略吗？",
                "策略变更预览",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (impactConfirm != MessageBoxResult.Yes) return;

            var previous = _config;
            var candidate = CloneConfig(_config);
            package.ApplyTo(candidate, mode);
            _config = candidate;

            bool pushed = await PushConfigAsync(
                silent: false, collectFromUi: false);

            if (!pushed)
            {
                await LoadConfigAsync(attempts: 1);
                if (!_configLoaded) _config = previous;
                ApplyImportedConfigToUi();
                MessageBox.Show("策略未导入：服务未响应或授权失败。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ApplyImportedConfigToUi();
            PolicyStatusText.Text =
                $"已{(mode == PolicyImportMode.Merge ? "合并" : "替换")}导入 " +
                $"{package.ProtectedApps.Count} 个应用；密码未改变。";
            MessageBox.Show("策略导入完成，密码和临时解锁状态未修改。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入策略失败：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string BuildPolicyImportPreview(
        AppLockConfig current, PolicyPackage package, PolicyImportMode mode)
    {
        var currentApps = (current.ProtectedApps ?? new List<ProtectedApp>())
            .Where(a => a != null)
            .ToList();
        var incomingApps = (package.ProtectedApps ?? new List<ProtectedApp>())
            .Where(a => a != null)
            .ToList();

        var currentByFile = currentApps
            .GroupBy(a => a.FileName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var incomingByFile = incomingApps
            .GroupBy(a => a.FileName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var added = incomingApps
            .Where(a => !currentByFile.ContainsKey(a.FileName ?? string.Empty))
            .Select(a => a.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var replaced = incomingApps
            .Where(a => currentByFile.TryGetValue(a.FileName ?? string.Empty, out var old) &&
                        !AppsEquivalent(old, a))
            .Select(a => a.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var removed = mode == PolicyImportMode.Replace
            ? currentApps
                .Where(a => !incomingByFile.ContainsKey(a.FileName ?? string.Empty))
                .Select(a => a.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new List<string>();

        static string FormatList(List<string> values, int limit = 12)
        {
            if (values.Count == 0) return "无";
            string text = string.Join("、", values.Take(limit));
            if (values.Count > limit) text += $"…（共 {values.Count} 项）";
            return text;
        }

        return
            $"新增应用：{added.Count}\n{FormatList(added)}\n\n" +
            $"覆盖应用：{replaced.Count}\n{FormatList(replaced)}\n\n" +
            $"替换删除：{removed.Count}\n{FormatList(removed)}";
    }

    private static bool AppsEquivalent(ProtectedApp left, ProtectedApp right)
    {
        static string WindowKey(TimeWindow window)
            => string.Join(',', (window.Days ?? new List<DayOfWeek>())
                    .Distinct()
                    .OrderBy(d => d)) +
               $"|{window.Start}|{window.End}";

        string leftWindows = string.Join(
            ";", (left.AllowedWindows ?? new List<TimeWindow>()).Select(WindowKey));
        string rightWindows = string.Join(
            ";", (right.AllowedWindows ?? new List<TimeWindow>()).Select(WindowKey));

        return string.Equals(left.FileName, right.FileName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal) &&
               string.Equals(left.ExecutablePath, right.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.OriginalFileName, right.OriginalFileName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.Group, right.Group, StringComparison.Ordinal) &&
               left.Enabled == right.Enabled &&
               left.ScheduleMode == right.ScheduleMode &&
               leftWindows == rightWindows;
    }

    private static AppLockConfig CloneConfig(AppLockConfig source)
    {
        string json = JsonSerializer.Serialize(source, ConfigStore.JsonOptions);
        return JsonSerializer.Deserialize<AppLockConfig>(json, ConfigStore.JsonOptions)
               ?? new AppLockConfig();
    }

    private void ApplyImportedConfigToUi()
    {
        bool previousSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        _syncingToggles = true;
        try
        {
            ProtectionToggle.IsChecked = _config.ProtectionEnabled;
            UnlockMinutesBox.Value = _config.TempUnlockMinutes;
            GlobalUnlockToggle.IsChecked = _config.TempUnlockGlobal;
            MaxAttemptsBox.Value = _config.MaxFailedAttempts;
            LockoutSecondsBox.Value = _config.LockoutSeconds;
            PollingBox.Value = _config.PollingIntervalMs;
            AuditToggle.IsChecked = _config.AuditLoggingEnabled;
            _allowedWindows = (_config.AllowedWindows ?? new List<TimeWindow>())
                .Select(w => w.Clone())
                .ToList();

            RefreshGroupFilter();
            RefreshApps();
            RefreshTrustedParents();
            UpdateScheduleSummary();
            UpdateStatus();
            RefreshSystemStatus();

            if (Application.Current is App app)
                app.SetTrayIconVisible(!_config.HideTrayIcon);
        }
        finally
        {
            _syncingToggles = false;
            _suppressAutoSave = previousSuppress;
        }
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ChangePasswordWindow(_config.PasswordConfigured);
        if (dialog.ShowDialog() != true) return;

        // 密码走专用 IPC 命令；旧密码由服务端验证（UI 拿不到哈希）
        string hash = PasswordHasher.Hash(dialog.NewPassword);
        string response = await ServiceClient.SetPasswordAsync(hash, dialog.OldPassword);

        if (response == IpcResponses.Success)
        {
            _config.PasswordConfigured = true;
            PasswordStatusText.Text = "已设置密码";
            MessageBox.Show("密码已更新。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("当前密码不正确。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── 日志 ─────────────────────────

    private async Task RefreshLogsAsync()
    {
        _logs.Clear();

        // UI 是普通权限，直接读 ProgramData\AppLock\audit.log 会被 ACL 拒绝，
        // 必须通过 IPC 由服务（SYSTEM）代读。
        string? json = await ServiceClient.GetLogsAsync(300);

        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                var entries = JsonSerializer.Deserialize<List<AuditEntry>>(json, ConfigStore.JsonOptions);
                if (entries != null)
                {
                    foreach (var entry in entries)
                    {
                        _logs.Add(new LogRow
                        {
                            TimestampText = entry.Timestamp.ToString("MM-dd HH:mm:ss"),
                            Event = entry.Event,
                            Detail = $"[{entry.AppKey}] {entry.Detail}"
                        });
                    }
                }
            }
            catch
            {
                // 解析失败时保持空列表
            }
        }

        // 注意：AuditLog.LastError / FailureCount 是**服务进程**内的静态状态，
        // UI 进程从不写审计日志，因此这里读到的恒为 null / 0。
        // 日志写入失败的可观测性由服务端负责（降级写 Windows 事件日志），
        // UI 侧不再展示这个永远为空的警告。
        AuditErrorText.Visibility = Visibility.Collapsed;
    }

    private async void RefreshLogs_Click(object sender, RoutedEventArgs e) => await RefreshLogsAsync();

    /// <summary>
    /// 导出审计日志到用户可写目录。
    /// audit.log 位于 ProgramData\AppLock，ACL 只允许 SYSTEM/Administrators；
    /// 普通权限下 File.Exists 会静默返回 false，因此改为经 IPC 由服务代读后另存。
    /// </summary>
    private async void ExportLogFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? json = await ServiceClient.GetLogsAsync(2000);
            if (string.IsNullOrEmpty(json))
            {
                MessageBox.Show("服务未响应，无法导出日志（请确认服务正在运行）。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            List<AuditEntry> entries;
            try
            {
                entries = JsonSerializer.Deserialize<List<AuditEntry>>(json, ConfigStore.JsonOptions)
                          ?? new List<AuditEntry>();
            }
            catch
            {
                MessageBox.Show("日志内容解析失败，无法导出。", "AppLock",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string path = Path.Combine(
                Path.GetTempPath(),
                $"AppLock-audit-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            var text = new StringBuilder();
            text.AppendLine("# AppLock 审计日志导出");
            text.AppendLine($"# 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}    条数：{entries.Count}");
            text.AppendLine("# 时间\t事件\t应用\t详情");
            foreach (var entry in entries.OrderBy(x => x.Timestamp))
            {
                text.AppendLine(
                    $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss}\t{entry.Event}\t{entry.AppKey}\t{entry.Detail}");
            }

            await File.WriteAllTextAsync(path, text.ToString(), new UTF8Encoding(true));

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法导出日志：{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────────────────── 导航 ─────────────────────────

    private void ShowPage(FrameworkElement page)
    {
        AppsPage.Visibility = Visibility.Collapsed;
        SecurityPage.Visibility = Visibility.Collapsed;
        SystemPage.Visibility = Visibility.Collapsed;
        LogsPage.Visibility = Visibility.Collapsed;
        AboutPage.Visibility = Visibility.Collapsed;

        page.Visibility = Visibility.Visible;

        SetNavAppearance(NavAppsButton, page == AppsPage);
        SetNavAppearance(NavSecurityButton, page == SecurityPage);
        SetNavAppearance(NavSystemButton, page == SystemPage);
        SetNavAppearance(NavLogsButton, page == LogsPage);
        SetNavAppearance(NavAboutButton, page == AboutPage);
    }

    private static void SetNavAppearance(Wpf.Ui.Controls.Button button, bool active)
    {
        button.Appearance = active
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Transparent;
    }

    private void NavApps_Click(object sender, RoutedEventArgs e) => ShowPage(AppsPage);
    private void NavSecurity_Click(object sender, RoutedEventArgs e) => ShowPage(SecurityPage);
    private void NavSystem_Click(object sender, RoutedEventArgs e) { RefreshSystemStatus(); ShowPage(SystemPage); }
    private async void NavLogs_Click(object sender, RoutedEventArgs e) { await RefreshLogsAsync(); ShowPage(LogsPage); }
    private void NavAbout_Click(object sender, RoutedEventArgs e) => ShowPage(AboutPage);

    // ───────────────────────── 系统集成 ─────────────────────────

    private void RefreshSystemStatus()
    {
        bool installed = ServiceInstaller.IsInstalled();
        bool running = ServiceInstaller.IsRunning();

        ServiceStatusText.Text = installed
            ? (running ? "服务状态：已安装并运行中" : "服务状态：已安装，但未运行")
            : "服务状态：未安装";

        // 以代码方式同步 Toggle 状态时必须抑制 Changed 事件，
        // 否则每次进入本页都会重新执行 IFEO 注册 / 弹出安全桌面风险确认框。
        _syncingToggles = true;
        try
        {
            StartupToggle.IsChecked = StartupManager.IsEnabled();
            IfeoToggle.IsChecked = _config.IfeoEnabled;
            SecureDesktopToggle.IsChecked = _config.UseSecureDesktop;
            HideTrayToggle.IsChecked = _config.HideTrayIcon;
        }
        finally
        {
            _syncingToggles = false;
        }

        UninstallPasswordStatusText.Text = _config.UninstallPasswordConfigured
            ? "已设置卸载密码"
            : "未设置（卸载无需密码）";

        ExitPasswordStatusText.Text = _config.ExitPasswordConfigured
            ? "已设置独立退出密码"
            : "未设置（退出时验证主密码）";

        RecoveryCodeStatusText.Text = _config.RecoveryCodeConfigured
            ? "已设置恢复码（成功恢复后自动失效）"
            : "未设置恢复码";
    }

    private async void RunCompatibilityCheck_Click(object sender, RoutedEventArgs e)
    {
        var lines = await BuildCompatibilityReportAsync();
        CompatibilityReportText.Text = string.Join(Environment.NewLine, lines);
    }

    private async Task<List<string>> BuildCompatibilityReportAsync()
    {
        var lines = new List<string>();

        Version osVersion = Environment.OSVersion.Version;
        string osName = osVersion.Build >= 22000 ? "Windows 11" : "Windows 10";
        lines.Add($"系统：{osName} {osVersion}，{(Environment.Is64BitOperatingSystem ? "64 位" : "32 位")}");
        lines.Add($"进程架构：{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            bool elevated = principal.IsInRole(
                System.Security.Principal.WindowsBuiltInRole.Administrator);
            lines.Add($"当前身份：{identity.Name}，管理员={elevated}");
        }
        catch
        {
            lines.Add("当前身份：无法读取");
        }

        int sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        lines.Add($"当前会话：Session {sessionId}" +
                  (sessionId == 0 ? "（Session 0 无法显示交互弹窗）" : string.Empty));

        bool installed = ServiceInstaller.IsInstalled();
        bool running = ServiceInstaller.IsRunning();
        lines.Add($"后台服务：{(installed ? "已安装" : "未安装")}，{(running ? "运行中" : "未运行")}");

        string? configJson = await ServiceClient.GetConfigAsync();
        lines.Add($"配置 IPC：{(string.IsNullOrEmpty(configJson) ? "不可用" : "正常")}");

        bool secureDesktopOk = false;
        string secureDesktopDetail;
        try
        {
            IntPtr desktop = Native.SecureDesktopHost.ProbeCreateDesktop();
            secureDesktopOk = desktop != IntPtr.Zero;
            if (desktop != IntPtr.Zero)
                Native.SecureDesktopHost.ProbeCloseDesktop(desktop);

            secureDesktopDetail = secureDesktopOk
                ? "正常"
                : $"失败（错误码 {Marshal.GetLastWin32Error()}）";
        }
        catch (Exception ex)
        {
            secureDesktopDetail = ex.Message;
        }

        lines.Add($"安全桌面 API：{secureDesktopDetail}");
        lines.Add(secureDesktopOk && installed && running && !string.IsNullOrEmpty(configJson)
            ? "结论：当前环境满足运行条件。"
            : "结论：存在未满足项，请根据上方项目处理后再部署。");

        return lines;
    }

    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "保存 AppLock 诊断包",
            Filter = "AppLock 诊断包 (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = $"AppLock-Diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };

        if (dialog.ShowDialog() != true) return;

        string tempDir = Path.Combine(
            Path.GetTempPath(), "AppLock.Diagnostics." + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tempDir);

            var report = await BuildCompatibilityReportAsync();
            await File.WriteAllLinesAsync(
                Path.Combine(tempDir, "compatibility.txt"),
                report,
                new UTF8Encoding(false));

            var configSummary = new
            {
                _config.Version,
                _config.ProtectionEnabled,
                _config.AuditLoggingEnabled,
                _config.IfeoEnabled,
                _config.UseSecureDesktop,
                _config.HideTrayIcon,
                ProtectedApps = (_config.ProtectedApps ?? new List<ProtectedApp>())
                    .Select(a => new
                    {
                        a.DisplayName,
                        a.FileName,
                        a.ExecutablePath,
                        a.Group,
                        a.Enabled,
                        a.ScheduleMode
                    })
                    .ToList(),
                TrustedParents = _config.TrustedParents ?? new List<string>()
            };

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "config-summary.json"),
                JsonSerializer.Serialize(configSummary, new JsonSerializerOptions(ConfigStore.JsonOptions)
                {
                    WriteIndented = true
                }),
                new UTF8Encoding(false));

            string auditJson = await ServiceClient.GetLogsAsync(5000) ?? "[]";
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "audit.json"),
                auditJson,
                new UTF8Encoding(false));

            string manifest = JsonSerializer.Serialize(new
            {
                GeneratedAt = DateTimeOffset.Now,
                AppVersion = GetAppVersion(),
                Machine = Environment.MachineName,
                User = Environment.UserName,
                SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId,
                IncludesSecrets = false
            }, new JsonSerializerOptions(ConfigStore.JsonOptions)
            {
                WriteIndented = true
            });
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "manifest.json"),
                manifest,
                new UTF8Encoding(false));

            if (File.Exists(dialog.FileName))
                File.Delete(dialog.FileName);

            ZipFile.CreateFromDirectory(
                tempDir, dialog.FileName, CompressionLevel.Optimal, includeBaseDirectory: false);

            MessageBox.Show(
                "诊断包已生成。\n\n包含：环境检查、非敏感配置摘要和最近审计日志；不包含密码哈希。",
                "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"生成诊断包失败：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateStatusText.Text = "正在检查更新…";
        try
        {
            using var client = new System.Net.Http.HttpClient
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AppLock-Update-Check");

            string json = await client.GetStringAsync(LatestReleaseApi);
            using var document = JsonDocument.Parse(json);
            string tag = document.RootElement.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString() ?? string.Empty
                : string.Empty;

            string currentText = GetAppVersion();
            string latestText = tag.TrimStart('v', 'V');

            if (Version.TryParse(currentText.Split('-')[0], out var current) &&
                Version.TryParse(latestText.Split('-')[0], out var latest))
            {
                UpdateStatusText.Text = latest > current
                    ? $"发现新版本：{tag}（当前 {currentText}）。请从发布页下载。"
                    : $"当前已是最新版本：{currentText}。";
            }
            else
            {
                UpdateStatusText.Text = $"最新发布：{tag}，当前版本：{currentText}。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text =
                $"检查更新失败：{ex.Message}\n可以点击「打开发布页」手动查看版本。";
        }
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ReleasePageUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开发布页：\n{ex.Message}", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void InstallService_Click(object sender, RoutedEventArgs e)
    {
        string serviceExe = Path.Combine(AppContext.BaseDirectory, "AppLock.Service.exe");
        if (!File.Exists(serviceExe))
        {
            MessageBox.Show($"找不到服务程序：\n{serviceExe}\n\n请先编译 Service 项目，或将两个程序放在同一目录。",
                "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // UI 以普通权限运行，安装服务需要管理员权限 → 通过 Service.exe 的 CLI 模式提权执行
        // （Service.exe 清单声明 requireAdministrator，启动时会触发 UAC）
        var (ok, message) = ElevationHelper.RunElevated(serviceExe, "--install-service");

        MessageBox.Show(message, "AppLock", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshSystemStatus();
    }

    private async void UninstallService_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        // 卸载密码由服务端校验（UI 无权限直接 sc delete）
        string password = string.Empty;

        if (_config.UninstallPasswordConfigured)
        {
            var verify = new Views.VerifyPasswordWindow("请输入卸载密码");
            if (verify.ShowDialog() != true) return;
            password = verify.Password;
        }

        var confirm = MessageBox.Show("确定要卸载 AppLock 服务吗？卸载后将不再保护任何应用。",
            "AppLock", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        string response = await ServiceClient.UninstallServiceAsync(
            SettingsSession.Token, password);

        if (response == IpcResponses.Unauthorized)
        {
            SettingsSession.Clear();
            if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
            response = await ServiceClient.UninstallServiceAsync(
                SettingsSession.Token, password);
        }

        if (response == IpcResponses.Success)
        {
            MessageBox.Show("服务已卸载。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("卸载密码不正确。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("卸载失败：服务未响应或权限不足。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        RefreshSystemStatus();
    }

    private void StartService_Click(object sender, RoutedEventArgs e)
    {
        string serviceExe = Path.Combine(AppContext.BaseDirectory, "AppLock.Service.exe");
        var (ok, message) = ElevationHelper.RunElevated(serviceExe, "--start-service");

        MessageBox.Show(message, "AppLock", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshSystemStatus();
    }

    private void StopService_Click(object sender, RoutedEventArgs e)
    {
        string serviceExe = Path.Combine(AppContext.BaseDirectory, "AppLock.Service.exe");
        var (ok, message) = ElevationHelper.RunElevated(serviceExe, "--stop-service");

        MessageBox.Show(message, "AppLock", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshSystemStatus();
    }

    private void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        bool enable = StartupToggle.IsChecked == true;
        string exePath = Path.Combine(AppContext.BaseDirectory, "AppLock.UI.exe");

        bool ok = enable ? StartupManager.Enable(exePath) : StartupManager.Disable();
        if (!ok)
        {
            MessageBox.Show("设置开机自启失败。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
            StartupToggle.IsChecked = !enable;
        }
    }

    /// <summary>
    /// 切换托盘图标可见性。
    ///
    /// 隐藏托盘图标可防止他人通过托盘菜单发现并操作 AppLock，
    /// 但密码框功能不受影响（由后台 TriggerListener 触发）。
    /// </summary>
    private async void HideTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        bool hide = HideTrayToggle.IsChecked == true;

        if (hide)
        {
            var confirm = MessageBox.Show(
                "隐藏托盘图标后：\n\n" +
                "· 他人无法通过托盘菜单发现或操作 AppLock\n" +
                "· 托盘「退出」入口也会消失，只能通过任务管理器结束进程\n" +
                "· 密码框功能不受影响\n\n" +
                "确定要隐藏吗？",
                "AppLock · 风险确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                HideTrayToggle.IsChecked = false;
                return;
            }
        }

        _config.HideTrayIcon = hide;

        bool pushed = await PushConfigAsync();
        if (!pushed)
        {
            SetToggleWithoutEvents(HideTrayToggle, !hide);
            _config.HideTrayIcon = !hide;
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 立即应用（无需重启）
        if (Application.Current is App app)
            app.SetTrayIconVisible(!hide);
    }

    private async void IfeoToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        bool enable = IfeoToggle.IsChecked == true;

        if (!await EnsureSettingsAuthorizedAsync(silent: false))
        {
            SetToggleWithoutEvents(IfeoToggle, !enable);
            return;
        }

        // IFEO 需写 HKLM，UI 无权限，必须由服务（SYSTEM）执行
        string response = await ServiceClient.SetIfeoAsync(enable, SettingsSession.Token);

        if (response == IpcResponses.Unauthorized)
        {
            SettingsSession.Clear();
            if (!await EnsureSettingsAuthorizedAsync(silent: false))
            {
                SetToggleWithoutEvents(IfeoToggle, !enable);
                return;
            }

            response = await ServiceClient.SetIfeoAsync(enable, SettingsSession.Token);
        }

        if (response == IpcResponses.Success)
        {
            _config.IfeoEnabled = enable;
            MessageBox.Show(
                enable
                    ? $"已为 {_config.ProtectedApps.Count} 个应用注册 IFEO 预启动拦截。"
                    : "已取消所有 IFEO 注册。",
                "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            // 失败时回滚开关状态，不落盘
            SetToggleWithoutEvents(IfeoToggle, !enable);
            MessageBox.Show(
                "IFEO 操作失败。\n\n可能原因：\n" +
                "· 服务未以 SYSTEM 权限运行\n" +
                "· 找不到 AppLock.Launcher.exe\n" +
                "· 注册表访问被拒绝",
                "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SetUninstallPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        var dialog = new Views.ChangePasswordWindow(_config.UninstallPasswordConfigured);
        if (dialog.ShowDialog() != true) return;

        // 卸载密码走专用 IPC 命令；旧密码由服务端验证
        string hash = PasswordHasher.Hash(dialog.NewPassword);
        string response = await ServiceClient.SetUninstallPasswordAsync(
            SettingsSession.Token, hash, dialog.OldPassword);

        if (response == IpcResponses.Unauthorized)
        {
            SettingsSession.Clear();
            if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
            response = await ServiceClient.SetUninstallPasswordAsync(
                SettingsSession.Token, hash, dialog.OldPassword);
        }

        if (response == IpcResponses.Success)
        {
            // 只更新标志位，绝不写入假哈希。
            // 若写 "(set)" 之类的占位值，后续 PushConfigAsync 会把它推给服务，
            // 服务端 UninstallPasswordHash 被污染，卸载密码校验将永久失败。
            _config.UninstallPasswordConfigured = true;
            RefreshSystemStatus();
            MessageBox.Show("卸载密码已设置。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("当前卸载密码不正确。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 设置独立退出密码。
    /// 旧密码校验规则（服务端）：已设退出密码则验退出密码，否则验主密码。
    /// </summary>
    private async void SetExitPassword_Click(object sender, RoutedEventArgs e)
    {
        bool requireOld = _config.ExitPasswordConfigured || _config.PasswordConfigured;

        var dialog = new Views.ChangePasswordWindow(requireOld);
        if (dialog.ShowDialog() != true) return;

        string hash = PasswordHasher.Hash(dialog.NewPassword);
        string response = await ServiceClient.SetExitPasswordAsync(hash, dialog.OldPassword);

        if (response == IpcResponses.Success)
        {
            _config.ExitPasswordConfigured = true;
            RefreshSystemStatus();
            MessageBox.Show("退出密码已设置。托盘「退出」将验证此密码。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("当前密码不正确。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>清除独立退出密码，回退为校验主密码。</summary>
    private async void ClearExitPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.ExitPasswordConfigured)
        {
            MessageBox.Show("当前未设置独立退出密码（退出时验证主密码）。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var verify = new Views.VerifyPasswordWindow("请输入当前退出密码以清除");
        if (verify.ShowDialog() != true) return;

        string response = await ServiceClient.SetExitPasswordAsync(string.Empty, verify.Password);

        if (response == IpcResponses.Success)
        {
            _config.ExitPasswordConfigured = false;
            RefreshSystemStatus();
            MessageBox.Show("独立退出密码已清除，退出时将验证主密码。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("当前退出密码不正确。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("保存失败：服务未响应。", "AppLock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void GenerateRecoveryCode_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;

        byte[] random = RandomNumberGenerator.GetBytes(16);
        string hex = Convert.ToHexString(random);
        string recoveryCode = string.Join(
            "-", Enumerable.Range(0, 8).Select(i => hex.Substring(i * 4, 4)));

        string response = await ServiceClient.SetRecoveryCodeAsync(
            SettingsSession.Token, PasswordHasher.Hash(recoveryCode));

        if (response == IpcResponses.Unauthorized)
        {
            SettingsSession.Clear();
            if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
            response = await ServiceClient.SetRecoveryCodeAsync(
                SettingsSession.Token, PasswordHasher.Hash(recoveryCode));
        }

        if (response == IpcResponses.Success)
        {
            _config.RecoveryCodeConfigured = true;
            RefreshSystemStatus();
            MessageBox.Show(
                "恢复码已生成。恢复码只显示这一次，请离线妥善保存，不要和主密码放在一起：\n\n" +
                recoveryCode,
                "AppLock · 恢复码",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("生成恢复码失败：服务未响应或授权无效。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ClearRecoveryCode_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.RecoveryCodeConfigured)
        {
            MessageBox.Show("当前未设置恢复码。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
        if (MessageBox.Show("确定清除恢复码吗？清除后将无法用恢复码重置主密码。",
                "AppLock", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        string response = await ServiceClient.ClearRecoveryCodeAsync(SettingsSession.Token);
        if (response == IpcResponses.Unauthorized)
        {
            SettingsSession.Clear();
            if (!await EnsureSettingsAuthorizedAsync(silent: false)) return;
            response = await ServiceClient.ClearRecoveryCodeAsync(SettingsSession.Token);
        }

        if (response == IpcResponses.Success)
        {
            _config.RecoveryCodeConfigured = false;
            RefreshSystemStatus();
            MessageBox.Show("恢复码已清除。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show("清除恢复码失败：服务未响应。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RecoverPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.RecoveryCodeConfigured)
        {
            MessageBox.Show("当前未设置恢复码，无法使用恢复流程。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new RecoveryPasswordWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;

        string newHash = PasswordHasher.Hash(dialog.NewPassword);
        string response = await ServiceClient.RecoverPasswordAsync(
            dialog.RecoveryCode, newHash);

        if (response == IpcResponses.Success)
        {
            _config.PasswordConfigured = true;
            _config.RecoveryCodeConfigured = false;
            SettingsSession.Clear();
            RefreshSystemStatus();
            MessageBox.Show("主密码已重置，恢复码已失效。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (response.StartsWith(IpcResponses.LockedOut, StringComparison.Ordinal))
        {
            string[] parts = response.Split('|');
            string seconds = parts.Length > 1 ? parts[1] : "60";
            MessageBox.Show($"尝试次数过多，请等待 {seconds} 秒后重试。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (response == IpcResponses.Invalid)
        {
            MessageBox.Show("恢复码无效或已失效。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("恢复失败：服务未响应。", "AppLock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SecureDesktopToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncingToggles) return;

        bool enable = SecureDesktopToggle.IsChecked == true;
        // 开启时二次确认，避免误触导致黑屏风险
        if (enable)
        {
            var confirm = MessageBox.Show(
                "安全桌面会接管整个屏幕，在远程桌面、多显示器或部分显卡驱动下可能异常，\n" +
                "极端情况会导致黑屏（可按 Ctrl+Alt+Del 再按 Esc 恢复）。\n\n" +
                "普通全屏遮罩已能防住绝大多数场景，确定要开启吗？",
                "AppLock · 风险确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                SecureDesktopToggle.IsChecked = false;
                return;
            }
        }

        _config.UseSecureDesktop = enable;
        if (!await PushConfigAsync())
            SetToggleWithoutEvents(SecureDesktopToggle, _config.UseSecureDesktop);
    }
}

/// <summary>日志列表行。</summary>
public sealed class LogRow
{
    public string TimestampText { get; set; } = string.Empty;
    public string Event { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}
