using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ThinkBookToolkit;

// WrapPanel measures each selector and status at its natural width. Distribute
// spare space across a full row without making a short trailing row oversized.
internal sealed class OverviewModePanel : WrapPanel
{
    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = Children.Cast<UIElement>().Where(child => child.Visibility != Visibility.Collapsed).ToArray();
        double top = 0;
        for (int first = 0; first < children.Length;)
        {
            int end = first;
            double used = 0, height = 0;
            while (end < children.Length)
            {
                var size = children[end].DesiredSize;
                if (end > first && used + size.Width > finalSize.Width + 0.000001) break;
                used += size.Width;
                height = Math.Max(height, size.Height);
                end++;
            }
            var extra = first == 0 || end < children.Length
                ? Math.Max(0, finalSize.Width - used) / (end - first) : 0;
            double left = 0;
            for (int i = first; i < end; i++)
            {
                var width = Math.Min(finalSize.Width, children[i].DesiredSize.Width + extra);
                children[i].Arrange(new Rect(left, top, width, height));
                left += width;
            }
            top += height;
            first = end;
        }
        return finalSize;
    }
}

internal sealed class ToolkitOverviewPage : ToolkitPageBase,
    IControlStateRefreshable
{
    private readonly OverviewViewModel _viewModel;
    private readonly ComboBox _itsMode = new() { MinWidth = 140 };
    private readonly ComboBox _gpuMode = new() { MinWidth = 160 };
    private readonly ComboBox _fanMode = new() { MinWidth = 150 };
    private readonly Button _restartNow;
    private bool _syncingModes;
    private bool _modeWriteBusy;
    private readonly List<UIElement> _discreteGpuPills = [];

    public ToolkitOverviewPage(ToolkitRuntimeService runtime)
        : base(runtime)
    {
        _viewModel = new OverviewViewModel(runtime);
        DataContext = _viewModel;
        _restartNow = ActionButton(L("重启", "Restart"), primary: true);
        PopulateModeChoices();
        Content = BuildLayout();
        WireModeControls();
        runtime.SnapshotChanged += OnSnapshotChanged;
        SyncModeControls();
    }

    private UIElement BuildLayout()
    {
        var root = new StackPanel();
        root.Children.Add(BuildHero());
        if (Runtime.Settings.OverviewPageMode == OverviewPageMode.Compact)
        {
            root.Children.Add(BuildCompactMetrics());
        }
        else
        {
            var metrics = HardwareMonitorCards(
                layout: Runtime.Settings.OverviewLayout, overviewPlugins: true);
            metrics.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(metrics);
            foreach (var action in Runtime.Plugins.Actions.Where(a => a.Action.QuickAccess.Contains("overview")))
                root.Children.Add(Card(action.Plugin.Manifest.Name, PluginActionControls.Create(Runtime, action.Action)));
        }
        return root;
    }

    private UIElement BuildCompactMetrics()
    {
        var layout = Runtime.Settings.OverviewLayout;
        var metrics = new AdaptiveUniformPanel
        {
            MinimumItemWidth = 260,
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Add(
            OverviewCardIds.Cpu,
            ["temperature", "power"],
            "CPU",
            nameof(OverviewViewModel.CompactCpu),
            Detail(
                OverviewCardIds.Cpu,
                ("temperature", L("温度", "Temperature")),
                ("power", L("功耗", "Power"))),
            "\uE950",
            Palette.Accent);
        Add(
            OverviewCardIds.Gpu,
            ["core-temperature", "power"],
            "GPU",
            nameof(OverviewViewModel.CompactGpu),
            "",
            "\uE7F4",
            "#A984FF",
            nameof(OverviewViewModel.CompactGpuDetail),
            nameof(OverviewViewModel.CompactGpuVisible));
        Add(
            OverviewCardIds.Battery,
            ["charge", "capacity", "health", "power"],
            L("电池", "Battery"),
            nameof(OverviewViewModel.CompactBattery),
            Detail(
                OverviewCardIds.Battery,
                ("charge", L("电量", "Charge")),
                ("capacity", L("容量", "Capacity")),
                ("health", L("健康度", "Health")),
                ("power", L("功率", "Power"))),
            "\uE850",
            Palette.Success);
        Add(
            OverviewCardIds.MemoryStorage,
            ["utilization", "average-temperature"],
            L("内存", "Memory"),
            nameof(OverviewViewModel.CompactMemory),
            "",
            "\uE950",
            "#49BCE8",
            nameof(OverviewViewModel.CompactMemoryDetail),
            nameof(OverviewViewModel.CompactMemoryVisible));
        Add(
            OverviewCardIds.Fans,
            DeviceModelDetector.HasSecondFan()
                ? ["fan1-speed", "fan2-speed"]
                : ["fan1-speed"],
            DeviceModelDetector.HasSecondFan()
                ? L("双风扇", "Dual fans")
                : L("风扇", "Fan"),
            nameof(OverviewViewModel.CompactFans),
            DeviceModelDetector.HasSecondFan()
                ? SlashDetail(
                    OverviewCardIds.Fans,
                    ("fan1-speed", "FAN1"),
                    ("fan2-speed", "FAN2"))
                : L("转速", "Speed"),
            "\uE9CA",
            "#56C2C9");
        Add(
            OverviewCardIds.Warranty,
            ["status", "remaining-days"],
            L("保修信息", "Warranty"),
            nameof(OverviewViewModel.CompactWarranty),
            Detail(
                OverviewCardIds.Warranty,
                ("status", L("保修状态", "Warranty status")),
                ("remaining-days", L("剩余天数", "Days remaining"))),
            "\uE73E",
            Palette.Warning);
        return metrics;

        string Detail(
            string cardId,
            params (string ItemId, string Label)[] values) =>
            BuildDetail(cardId, values, null);

        string SlashDetail(
            string cardId,
            params (string ItemId, string Label)[] values) =>
            BuildDetail(cardId, values, " / ");

        string BuildDetail(
            string cardId,
            IEnumerable<(string ItemId, string Label)> values,
            string? separator)
        {
            var labels = values
                .Where(value => OverviewLayoutDefaults.IsItemEnabled(
                    layout,
                    cardId,
                    value.ItemId))
                .Select(value => value.Label)
                .ToArray();
            if (separator is not null)
                return string.Join(separator, labels);
            if (labels.Length < 2)
                return labels.FirstOrDefault() ?? string.Empty;
            if (Runtime.IsChinese)
                return labels.Length == 2
                    ? string.Join("与", labels)
                    : string.Join("、", labels[..^1]) + "与" + labels[^1];
            return labels.Length == 2
                ? string.Join(" and ", labels)
                : string.Join(", ", labels[..^1]) + " and " + labels[^1];
        }

        void Add(
            string cardId,
            string[] items,
            string title,
            string property,
            string detail,
            string glyph,
            string accent,
            string? detailProperty = null,
            string? visibilityProperty = null)
        {
            if (!OverviewLayoutDefaults.AnyItemEnabled(
                    layout,
                    cardId,
                    items))
            {
                return;
            }
            var value = new TextBlock();
            if (Runtime.Plugins.OverviewItems(cardId).Any(x => x.Item.Action != "add" && items.Contains(x.Item.Target)))
            {
                var extended = CompactOverviewPluginCard(cardId, title, items);
                metrics.Children.Add(extended);
                return;
            }
            value.SetBinding(TextBlock.TextProperty, new Binding(property));
            var card = MetricCard(
                title,
                value,
                detail,
                glyph,
                accent,
                20,
                true,
                detailProperty,
                visibilityProperty);
            card.Tag = cardId;
            metrics.Children.Add(card);
        }
    }

    private Border BuildHero()
    {
        var heroAlpha = HeroBackgroundAlpha(
            Runtime.HasCustomBackground);
        Color HeroColor(string value)
        {
            var color = ColorFrom(value);
            color.A = heroAlpha;
            return color;
        }
        var content = new ResponsiveGrid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = L("设备控制中心", "DEVICE CONTROL CENTER"),
            FontFamily = UiTypography.FontFamilyFor(Runtime.Settings.Language),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = HeroTextBrush("#D7E1FF")
        });
        left.Children.Add(new TextBlock
        {
            Text = DeviceModelDetector.CurrentIdentity.Model,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
            Foreground = HeroTextBrush("#FFFFFF"),
            Margin = new Thickness(0, 7, 0, 3)
        });
        left.Children.Add(new TextBlock
        {
            Text = DeviceModelDetector.CurrentIdentity.ProductNumber,
            Foreground = HeroTextBrush("#DDE5FF"),
            FontSize = 12
        });
        var pills = new OverviewModePanel
        {
            Margin = new Thickness(0, 15, 0, 0)
        };
        var layout = Runtime.Settings.OverviewLayout;
        AddHero(
            OverviewHeroIds.PerformanceMode,
            HeroModeControl(
                L("性能模式", "Performance mode"),
                _itsMode));
        AddHero(
            OverviewHeroIds.GpuMode,
            HeroModeControl(
                L("GPU 模式", "GPU mode"),
                _gpuMode));
        AddHero(
            OverviewHeroIds.FanControl,
            HeroModeControl(
                L("风扇控制", "Fan control"),
                _fanMode));
        AddHero(
            OverviewHeroIds.DiscreteGpuStatus,
            HeroStatus(
                L("独显状态", "Discrete GPU"),
                nameof(OverviewViewModel.DiscreteGpuStatus),
                16));
        AddHero(
            OverviewHeroIds.RestartStatus,
            HeroRestartStatus(
                L("重启状态", "Restart state"),
                nameof(OverviewViewModel.PendingRestart)));
        Grid.SetRow(pills, 1);
        Grid.SetColumnSpan(pills, 2);
        content.Children.Add(pills);
        content.Children.Add(left);

        var decoration = new TextBlock
        {
            Text = "\uE770",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 72,
            Foreground = HeroTextBrush("#80FFFFFF"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(28, 0, 8, 0)
        };
        Grid.SetColumn(decoration, 1);
        content.Children.Add(decoration);
        content.Reflow = width => decoration.Visibility = width < 900 ? Visibility.Collapsed : Visibility.Visible;
        return new Border
        {
            MinHeight = 172,
            CornerRadius = new CornerRadius(20),
            Background = new LinearGradientBrush(
                HeroColor(Runtime.Settings.ThemeColors.Hero(Runtime.IsDark).Start),
                HeroColor(Runtime.Settings.ThemeColors.Hero(Runtime.IsDark).End),
                0),
            Padding = new Thickness(24, 20, 22, 20),
            Margin = new Thickness(0, 0, 0, 16),
            ClipToBounds = true,
            Child = content
        };

        void AddHero(string id, UIElement element)
        {
            if (OverviewLayoutDefaults.IsHeroCardEnabled(layout, id))
            {
                if (element is FrameworkElement pill) pill.Margin = new Thickness(0, 0, 8, 8);
                if (OverviewHeroIds.RequiresDiscreteGpu(id)) _discreteGpuPills.Add(element);
                pills.Children.Add(element);
            }
        }
    }

    private SolidColorBrush HeroTextBrush(string defaultColor) =>
        Brush(Runtime.Settings.ThemeColors.DefaultHero(Runtime.IsDark)
            ? defaultColor : Runtime.Settings.ThemeColors.HeroText(Runtime.IsDark));

    internal static byte HeroBackgroundAlpha(bool hasBackgroundImage) =>
        hasBackgroundImage ? (byte)0xB3 : byte.MaxValue;

    private Border HeroStatus(string label, string property, double valueFontSize = 14)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = HeroTextBrush("#CFD8FA"),
            FontSize = 12
        });
        var valueHost = new Grid
        {
            MinHeight = 32,
            Margin = new Thickness(0, 5, 0, 0)
        };
        var value = new TextBlock
        {
            Foreground = HeroTextBrush("#FFFFFF"),
            FontWeight = FontWeights.SemiBold,
            FontSize = valueFontSize,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        value.SetBinding(TextBlock.TextProperty, new Binding(property));
        valueHost.Children.Add(value);
        stack.Children.Add(valueHost);
        return new Border
        {
            Background = Brush("#24FFFFFF"),
            BorderBrush = Brush("#35FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 7),
            Child = stack
        };
    }

    private Border HeroRestartStatus(string label, string property)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = HeroTextBrush("#CFD8FA"),
            FontSize = 12
        });
        var valueHost = new Grid
        {
            MinHeight = 32,
            Margin = new Thickness(0, 5, 0, 0)
        };
        valueHost.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = GridLength.Auto
        });
        valueHost.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = GridLength.Auto
        });
        var value = new TextBlock
        {
            Foreground = HeroTextBrush("#FFFFFF"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        value.SetBinding(TextBlock.TextProperty, new Binding(property));
        valueHost.Children.Add(value);
        _restartNow.MinWidth = 54;
        _restartNow.MinHeight = 30;
        _restartNow.Padding = new Thickness(10, 4, 10, 4);
        _restartNow.Margin = new Thickness(8, 0, 0, 0);
        _restartNow.SetBinding(
            VisibilityProperty,
            new Binding(nameof(OverviewViewModel.RestartRequired))
            {
                Converter = new BooleanToVisibilityConverter()
            });
        Grid.SetColumn(_restartNow, 1);
        valueHost.Children.Add(_restartNow);
        stack.Children.Add(valueHost);
        return new Border
        {
            Background = Brush("#24FFFFFF"),
            BorderBrush = Brush("#35FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 7),
            Child = stack
        };
    }

    private Border HeroModeControl(string label, ComboBox selector)
    {
        selector.HorizontalAlignment = HorizontalAlignment.Stretch;
        selector.Margin = new Thickness(0, 5, 0, 0);
        selector.MinHeight = 32;
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = HeroTextBrush("#E3E9FF"),
            FontSize = 12
        });
        stack.Children.Add(selector);
        return new Border
        {
            Background = Brush("#24FFFFFF"),
            BorderBrush = Brush("#35FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 8),
            Child = stack
        };
    }

    private void PopulateModeChoices()
    {
        AddChoice(_itsMode, L("智能模式", "Auto"), ItsMode.Intelligent);
        AddChoice(_itsMode, L("省电模式", "Cool"), ItsMode.PowerSaving);
        AddChoice(_itsMode, L("性能模式", "Performance"), ItsMode.Performance);
        AddChoice(_itsMode, L("极客模式", "Geek"), ItsMode.Geek);
        foreach (GpuWorkingMode mode in Enum.GetValues<GpuWorkingMode>())
        {
            AddChoice(
                _gpuMode,
                GpuModeText.Name(mode, Runtime.IsChinese),
                mode);
        }
        AddChoice(_fanMode, L("固件自动", "Firmware automatic"), FanControlMode.FirmwareAutomatic);
        AddChoice(_fanMode, L("固定转速", "Fixed RPM"), FanControlMode.FixedRpm);
        AddChoice(_fanMode, L("风扇曲线", "Fan curve"), FanControlMode.FanCurve);
        AddChoice(_fanMode, L("高级曲线", "Advanced curve"), FanControlMode.AdvancedCurve);
    }

    private void WireModeControls()
    {
        _restartNow.Click += async (_, _) => await RestartNowAsync();
        _itsMode.SelectionChanged += async (_, _) =>
        {
            if (_syncingModes ||
                _modeWriteBusy ||
                Selected<ItsMode>(_itsMode) is not { } mode)
            {
                return;
            }
            _modeWriteBusy = true;
            SyncModeControls();
            var error = await Runtime.SetItsModeAsync(mode);
            if (!string.IsNullOrWhiteSpace(error))
                Runtime.SetStatus(L("性能模式切换失败：", "Performance-mode change failed: ") + error);
            _modeWriteBusy = false;
            SyncModeControls();
        };
        _gpuMode.SelectionChanged += async (_, _) =>
        {
            if (_syncingModes ||
                _modeWriteBusy ||
                Selected<GpuWorkingMode>(_gpuMode) is not { } mode)
            {
                return;
            }
            _modeWriteBusy = true;
            SyncModeControls();
            var error = await Runtime.SetGpuModeAsync(mode);
            if (!string.IsNullOrWhiteSpace(error))
                Runtime.SetStatus(L("GPU 模式切换失败：", "GPU-mode change failed: ") + error);
            _modeWriteBusy = false;
            SyncModeControls();
        };
        _fanMode.SelectionChanged += async (_, _) =>
        {
            if (_syncingModes ||
                _modeWriteBusy ||
                Selected<FanControlMode>(_fanMode) is not { } mode)
            {
                return;
            }
            _modeWriteBusy = true;
            SyncModeControls();
            var error = await Runtime.SetFanModeAsync(mode);
            if (!string.IsNullOrWhiteSpace(error))
                Runtime.SetStatus(L("风扇策略切换失败：", "Fan-strategy change failed: ") + error);
            _modeWriteBusy = false;
            SyncModeControls();
        };
    }

    private async System.Threading.Tasks.Task RestartNowAsync()
    {
        if (ToolkitMessageBox.Show(
                Window.GetWindow(this),
                L(
                    "将先恢复固件自动风扇控制，然后立即重新启动 Windows。是否继续？",
                    "Toolkit will restore firmware-automatic fan control and restart Windows immediately. Continue?"),
                "ThinkBook Toolkit",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        _restartNow.IsEnabled = false;
        if (Runtime.FanRuntime is not null &&
            (Runtime.Snapshot.FanControlRunning || Runtime.Snapshot.FullSpeed))
        {
            var restoreError = await Runtime.RestoreFirmwareAutoAsync();
            if (!string.IsNullOrWhiteSpace(restoreError))
            {
                Runtime.SetStatus(L(
                    "重启已取消，因为恢复固件自动风扇控制失败：",
                    "Restart cancelled because firmware-automatic fan control could not be restored: ") +
                    restoreError);
                _restartNow.IsEnabled = true;
                return;
            }
        }

        try
        {
            BiosAdvancedController.RestartComputer();
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Windows restart could not be started.", ex);
            Runtime.SetStatus(L("无法启动重启：", "Could not start the restart: ") +
                              ex.Message);
            _restartNow.IsEnabled = true;
        }
    }

    private void OnSnapshotChanged(object? sender, EventArgs args) =>
        SyncModeControls();

    public System.Threading.Tasks.Task RefreshControlStateAsync()
    {
        _viewModel.Update(Runtime.Snapshot);
        SyncModeControls();
        return System.Threading.Tasks.Task.CompletedTask;
    }

    private void SyncModeControls()
    {
        _syncingModes = true;
        var snapshot = Runtime.Snapshot;
        foreach (var pill in _discreteGpuPills) pill.Visibility = snapshot.ShowDiscreteGpuControls ? Visibility.Visible : Visibility.Collapsed;
        var itsPath = new ItsModeDetector().GetControlPath();
        SyncPerformanceChoices(_itsMode, snapshot, itsPath, Runtime.IsChinese);
        foreach (var item in _gpuMode.Items.OfType<ComboBoxItem>())
        {
            item.Visibility = snapshot.SupportedGpuModes.Count == 0 ||
                              item.Tag is GpuWorkingMode mode &&
                              snapshot.SupportedGpuModes.Contains(mode)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        if (Enum.TryParse<GpuWorkingMode>(
                snapshot.PendingGpuMode,
                out var pendingGpuMode))
        {
            Select(_gpuMode, pendingGpuMode);
        }
        else if (snapshot.GpuMode.HasValue)
        {
            Select(_gpuMode, snapshot.GpuMode.Value);
        }
        Select(
            _fanMode,
            ToolkitRuntimeService.ResolveTrayFanMode(snapshot));
        _itsMode.IsEnabled = !_modeWriteBusy &&
                             Runtime.Report?.IsAvailable(FeatureIds.PerformanceMode) == true;
        _gpuMode.IsEnabled = !_modeWriteBusy &&
                             Runtime.Report?.IsAvailable(FeatureIds.GpuMode) == true &&
                             snapshot.SupportedGpuModes.Count > 0;
        _fanMode.IsEnabled = !_modeWriteBusy &&
                             Runtime.Report?.IsAvailable(FeatureIds.FanControl) == true;
        _syncingModes = false;
    }

    private static void AddChoice<T>(ComboBox combo, string label, T value) where T : struct =>
        combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });

    private static T? Selected<T>(ComboBox combo) where T : struct =>
        combo.SelectedItem is ComboBoxItem { Tag: T value } ? value : null;

    private static void Select<T>(ComboBox combo, T value) where T : struct =>
        combo.SelectedItem = combo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, value));

    private sealed class OverviewViewModel : HardwareMonitorViewModel
    {
        private string _pendingRestart = "--";
        private string _discreteGpuStatus = "--";
        private bool _restartRequired;

        public OverviewViewModel(ToolkitRuntimeService runtime)
            : base(runtime)
        {
            runtime.SnapshotChanged += OnSnapshotChanged;
            Update(runtime.Snapshot);
        }

        public string PendingRestart { get => _pendingRestart; private set => SetField(ref _pendingRestart, value); }
        public string DiscreteGpuStatus { get => _discreteGpuStatus; private set => SetField(ref _discreteGpuStatus, value); }
        public bool RestartRequired { get => _restartRequired; private set => SetField(ref _restartRequired, value); }

        private void OnSnapshotChanged(object? sender, EventArgs args) =>
            Update(Runtime.Snapshot);

        public override void Update(ToolkitRuntimeSnapshot snapshot)
        {
            base.Update(snapshot);
            RestartRequired = !string.IsNullOrWhiteSpace(
                snapshot.PendingGpuMode);
            PendingRestart = RestartRequired
                ? Runtime.L("需要", "Required")
                : Runtime.L("无需重启", "No restart required");
            DiscreteGpuStatus = DiscreteGpuStatusFormatter.Format(
                snapshot.Temperatures?.DiscreteGpuState ??
                    DiscreteGpuActivityState.Unknown,
                snapshot.Temperatures?.GpuPerformanceState,
                Runtime.IsChinese, snapshot.EjectPending);
        }

        public override void Dispose()
        {
            Runtime.SnapshotChanged -= OnSnapshotChanged;
        }
    }

    public override void Dispose()
    {
        Runtime.SnapshotChanged -= OnSnapshotChanged;
        base.Dispose();
    }
}
