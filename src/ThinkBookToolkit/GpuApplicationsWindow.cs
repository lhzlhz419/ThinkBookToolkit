using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ThinkBookToolkit;

internal sealed class GpuApplicationsWindow : Window
{
    public GpuApplicationsWindow(
        Window? owner,
        IReadOnlyList<DiscreteGpuApplication> applications,
        bool isChinese,
        bool isDark,
        FontFamily fontFamily,
        double fontSize,
        ToolkitRuntimeService? runtime = null)
    {
        if (owner is not null)
            Owner = owner;
        Title = isChinese
            ? "占用独立显卡的应用"
            : "Applications using the discrete GPU";
        Width = 760;
        Height = 480;
        MinWidth = 560;
        MinHeight = 360;
        WindowStartupLocation = owner is null
            ? WindowStartupLocation.CenterScreen
            : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = fontFamily;
        FontSize = fontSize;

        var palette = ToolkitPalette.For(isDark);
        Background = Brush(palette.Canvas);
        Foreground = Brush(palette.Text);
        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition
        {
            Height = new GridLength(1, GridUnitType.Star)
        });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new StackPanel();
        heading.Children.Add(new TextBlock
        {
            Text = Title,
            FontSize = 22,
            FontWeight = FontWeights.SemiBold
        });
        heading.Children.Add(new TextBlock
        {
            Text = isChinese ? "NVIDIA 列出当前持有 GPU 客户端的应用。Windows 事件显示近期的上电请求或性能查询；查询发生时显卡可能已经上电。"
                : "NVIDIA reports current GPU clients. Windows events identify power requests and performance queries. The GPU may already be awake when queried.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush(palette.Muted),
            Margin = new Thickness(0, 5, 0, 14)
        });
        root.Children.Add(heading);

        var content = new StackPanel();
        string L(string cn, string en) => isChinese ? cn : en;
        var scan = new Button { Content = L("采样 8 秒", "Capture for 8 seconds"), MinWidth = 104, Margin = new Thickness(0,16,10,0) };
        var error = "";
        bool busy = false, closed = false;
        void Line(string text, bool title = false)
        {
            content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Brush(title ? palette.Text : palette.Muted), Margin = new Thickness(4,title ? 10 : 3,4,4) });
        }
        void Render()
        {
            content.Children.Clear();
            var device = runtime?.EjectDevice;
            var reasons = runtime?.Snapshot.Temperatures?.GpuBlockers;
            if (device is not null)
            {
                Line(L("尝试弹出", "Attempting to eject"), true);
                Line(L("Windows 设备电源状态：", "Windows device power state: ") + device.PowerState);
                var telemetry = runtime!.Snapshot.Temperatures;
                var driverStatus = telemetry?.DiscreteGpuState is DiscreteGpuActivityState.Active or DiscreteGpuActivityState.Inactive or DiscreteGpuActivityState.Off
                    ? DiscreteGpuStatusFormatter.Format(telemetry.DiscreteGpuState, telemetry.GpuPerformanceState, isChinese)
                    : L("暂无驱动读数", "No current driver reading");
                Line(L("NVIDIA 驱动状态：", "NVIDIA driver status: ") + driverStatus);
            }
            foreach (var name in device?.ActiveSiblings ?? []) Line(L("同一 PCIe 父节点的设备仍上电：", "Powered PCIe sibling: ") + name);
            if (device is not null && reasons is not null)
                foreach (var reason in reasons.Describe(isChinese)) Line(L("驱动报告：", "Driver: ") + reason);
            Line(L("当前驱动客户端", "Current GPU clients"), true);
            if (error.Length > 0) Line(error);
            else if (applications.Count == 0) Line(L("本次未查到 GPU 客户端。", "No GPU clients reported."));
            foreach (var application in applications) content.Children.Add(ApplicationRow(application, palette));
            if (runtime is null) { scan.Visibility = Visibility.Collapsed; return; }
            var status = runtime.WakeDiagnostics.Status();
            bool canScan = device?.MatchingDeviceIds.Count == 1;
            scan.Visibility = canScan ? Visibility.Visible : Visibility.Collapsed;
            scan.IsEnabled = canScan && !status.Scanning;
            if (device is null) return;
            Line(L("近期设备操作", "Recent device operations"), true);
            if (status.Scanning) Line(L("正在监听电源请求和 GPU 性能查询…", "Listening for power requests and GPU performance queries…"));
            else if (status.Error is not null) Line(L("采样未完成：", "Capture incomplete: ") + status.Error);
            else if (status.Hits.Length == 0) Line(status.LastScan == default
                ? L("等待采样。", "Waiting for capture.")
                : L("最近一次采样未发现匹配的进程事件。", "No matching process events in the last capture."));
            if (status.Capture is { PowerEnabled:false }) Line(L("本次未能监听设备电源事件。", "Device power events were unavailable."));
            if (status.Capture is { AdapterMapped:false }) Line(L("本次未取得独显的图形适配器句柄，无法归属节点性能查询。", "The GPU adapter handle was unavailable; node queries could not be attributed."));
            foreach (var hit in status.Hits)
            {
                var operation = hit.Operation switch
                {
                    GpuWakeOperation.RequestD0 => L("请求设备进入 D0（上电）", "Requested D0 (power on)"),
                    GpuWakeOperation.PowerTransition => L("请求切换设备电源状态（目标未知）", "Requested a device power transition (target unavailable)"),
                    _ => L("查询 GPU 节点性能数据", "Queried GPU node performance data")
                };
                Line($"{hit.Name} · PID {hit.Pid} · {operation} × {hit.Count} · {hit.LastSeen:HH:mm:ss}");
                Line(hit.Device + (hit.Path.Length > 0 ? " · " + hit.Path : ""));
            }
        }
        async Task RefreshClients()
        {
            if (runtime is null || busy || closed) return;
            busy = true;
            try
            {
                var result = await runtime.QueryDiscreteGpuApplicationsAsync();
                applications = result.Applications;
                error = result.Success ? "" : result.Error;
            }
            catch (Exception ex) { applications = []; error = ex.GetBaseException().Message; }
            finally { busy = false; if (!closed) Render(); }
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (_, _) => await RefreshClients();
        async Task Scan()
        {
            if (runtime?.EjectDevice is not { } device) return;
            var capture = runtime.WakeDiagnostics.ScanAsync(device);
            Render();
            await capture;
            if (!closed) Render();
        }
        scan.Click += async (_, _) => await Scan();
        Loaded += async (_, _) =>
        {
            if (runtime is null) return;
            timer.Start();
            var query = RefreshClients();
            if (runtime.EjectDevice is not null && runtime.WakeDiagnostics.Status().LastScan == default)
                await Scan();
            await query;
        };
        Closed += (_, _) => { closed = true; timer.Stop(); };
        Render();
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = content
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var close = new Button
        {
            Content = isChinese ? "关闭" : "Close",
            MinWidth = 104,
            MinHeight = 38,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(scan);
        actions.Children.Add(close);
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);
        Content = root;
    }

    private static Border ApplicationRow(
        DiscreteGpuApplication application,
        ToolkitPalette palette)
    {
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel();
        text.Children.Add(new TextBlock
        {
            Text = application.Name,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush(palette.Text)
        });
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(application.ExecutablePath)
                ? "--"
                : application.ExecutablePath,
            Foreground = Brush(palette.Muted),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 12, 0)
        });
        panel.Children.Add(text);
        var pid = new TextBlock
        {
            Text = $"PID {application.ProcessId}",
            Foreground = Brush(palette.Muted),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(pid, 1);
        panel.Children.Add(pid);
        return new Border
        {
            Background = Brush(palette.SurfaceRaised),
            BorderBrush = Brush(palette.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(0, 0, 0, 8),
            Child = panel
        };
    }

    private static SolidColorBrush Brush(string value)
    {
        var brush = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }
}
