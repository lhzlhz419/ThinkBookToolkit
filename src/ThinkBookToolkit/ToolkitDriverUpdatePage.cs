using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ThinkBookToolkit;

internal sealed class ToolkitDriverUpdatePage : ToolkitPageBase
{
    private readonly DriverUpdateViewModel _viewModel;
    private readonly Button _scan;
    private readonly Button _install;
    private readonly CheckBox _showUpToDate;
    private readonly StackPanel _updates = new();
    private readonly TextBlock _status;
    private readonly Dictionary<DriverUpdateItem, Button> _downloadButtons = [];
    private readonly HashSet<string> _queuedPackageIds =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DriverUpdateItem> _scanResults = [];
    private bool _hasScanned;
    private bool _scanBusy;
    private bool _batchInstallQueued;
    private int _queuedInstallCount;

    public ToolkitDriverUpdatePage(ToolkitRuntimeService runtime) : base(runtime)
    {
        _viewModel = new DriverUpdateViewModel(runtime);
        DataContext = _viewModel;
        _scan = ActionButton(L("扫描更新", "Scan for updates"), primary: true);
        _install = ActionButton(L("安装所有更新", "Install all updates"));
        _showUpToDate = new CheckBox
        {
            Content = L("显示无需更新的内容", "Show up-to-date items"),
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            Padding = new Thickness(8, 6, 8, 6)
        };
        _status = StatusText();
        Content = BuildLayout();
        Runtime.DriverInstallations.Changed += OnInstallationsChanged;
        OnInstallationsChanged(this, EventArgs.Empty);
    }

    private void OnInstallationsChanged(object? sender, EventArgs args)
    {
        UpdateActionStates();
        if (_queuedInstallCount != 0) return;
        if (Runtime.DriverInstallations.IsBusy)
            _status.Text = L("驱动更新正在后台排队或安装，切换页面不会中断任务。", "Driver updates are queued or installing in the background. Navigation will not interrupt them.");
        else if (Runtime.DriverInstallations.LastResult is { } result)
            _status.Text = InstallationSummary(result);
    }

    public override void Dispose()
    {
        Runtime.DriverInstallations.Changed -= OnInstallationsChanged;
        base.Dispose();
    }

    private UIElement BuildLayout()
    {
        _scan.Click += async (_, _) => await ScanAsync();
        _install.Click += async (_, _) => await InstallAllAsync();
        _showUpToDate.Checked += (_, _) => RenderVisibleUpdates();
        _showUpToDate.Unchecked += (_, _) => RenderVisibleUpdates();
        _install.IsEnabled = false;

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(_scan);
        actions.Children.Add(_install);
        actions.Children.Add(_showUpToDate);

        var root = new StackPanel();
        root.Children.Add(Card(
            L("Lenovo 驱动更新", "Lenovo driver updates"),
            actions,
            L(
                "直接读取 Lenovo 公共目录并检查适用于当前设备的驱动与固件，无需安装 Lenovo System Update 组件。扫描和安装过程中请保持网络连接。",
                "Read Lenovo's public catalog directly to find applicable drivers and firmware without the Lenovo System Update component. Keep the device online while scanning or installing."),
            "\uE895"));

        root.Children.Add(Card(
            L("更新结果", "Update results"),
            _updates,
            L(
                "开启“显示无需更新的内容”可查看全部已验证条目及适用条件提示；系统、硬件或 BIOS 条件不匹配的项目须确认后单独安装。",
                "Show up-to-date items to view all verified packages and applicability notices. Windows, hardware, or BIOS mismatches require confirmation for individual installation."),
            "\uE777"));

        ShowEmptyState(L(
            "尚未扫描。点击“扫描更新”获取当前设备的适用更新。",
            "Not scanned yet. Select Scan for updates to retrieve applicable updates for this device."));
        _status.Margin = new Thickness(4, 2, 4, 10);
        root.Children.Add(_status);
        return root;
    }

    private async Task ScanAsync()
    {
        if (_scanBusy || Runtime.DriverInstallations.IsBusy)
            return;
        _scanBusy = true;
        UpdateActionStates();
        _status.Text = L("正在通过 Lenovo 引擎扫描更新……", "Scanning with the Lenovo update engine…");
        try
        {
            var result = await _viewModel.ScanAsync();
            _scanResults = result.Updates;
            _hasScanned = true;
            RenderVisibleUpdates();
            var availableCount = result.Updates.Count(update =>
                update.IsRecommendedUpdate);
            var filteredCount = result.Updates.Count(update => !update.IsApplicable || !update.IsInstalledStateKnown || !update.CanInstall);
            _status.Text = availableCount == 0
                ? L("未发现满足全部条件的新更新。", "No new updates meeting all prerequisites were found.")
                : L(
                    $"发现 {availableCount} 项可用更新。",
                    $"{availableCount} available update(s) found.");
            if (result.UsedFallbackCatalog)
                _status.Text = L("该机型没有 Windows 10 目录，已显示 Windows 11 目录供单项选择。",
                    "No Windows 10 catalog exists for this model. Windows 11 packages are shown for individual selection.");
            else if (filteredCount > 0)
                _status.Text += L($" 另有 {filteredCount} 项带适用条件提示，开启“显示无需更新的内容”可查看。",
                    $" {filteredCount} additional package(s) have applicability notices. Enable Show up-to-date items to view them.");
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Lenovo driver update scan failed.", ex);
            _status.Text = L("驱动更新扫描失败：", "Driver update scan failed: ") +
                           ex.Message;
            ShowEmptyState(L(
                "无法获取更新结果。请检查网络连接后重试。",
                "Update results are unavailable. Check the network connection and try again."));
        }
        finally
        {
            _scanBusy = false;
            UpdateActionStates();
        }
    }

    private async Task InstallAllAsync()
    {
        var updates = _scanResults
            .Where(update => update.IsRecommendedUpdate)
            .ToArray();
        if (updates.Length == 0 ||
            !ConfirmInstallation(updates, installingAll: true))
            return;

        await QueueInstallationAsync(updates, isBatch: true);
    }

    private bool ConfirmInstallation(
        IReadOnlyCollection<DriverUpdateItem> updates,
        bool installingAll)
    {
        var includesFirmware = updates.Any(update => update.IsFirmware);
        var compatibilityWarnings = string.Join("\n\n", updates
            .Where(update => !string.IsNullOrWhiteSpace(update.ApplicabilityWarning))
            .Select(update => update.Name + "\n" + update.ApplicabilityWarning));
        if (!includesFirmware && !installingAll && compatibilityWarnings.Length == 0)
            return true;

        var warning = includesFirmware
            ? L(
                "所选内容包含 BIOS 或固件更新。请连接电源、保存工作并暂停 BitLocker（如适用）。安装期间不要关闭电脑。是否继续？",
                "The selection includes BIOS or firmware. Connect AC power, save your work, and suspend BitLocker if applicable. Do not turn off the PC during installation. Continue?")
            : installingAll ? L(
                $"将下载并安装全部 {updates.Count} 项 Lenovo 更新。安装过程中设备或应用可能暂时不可用。是否继续？",
                $"Lenovo will download and install all {updates.Count} update(s). Devices or applications may be temporarily unavailable. Continue?")
            : L("此项目不满足目录声明的全部安装条件。仍要下载并安装吗？",
                "This package does not meet all prerequisites declared by the catalog. Download and install anyway?");
        if (updates.Any(update => update.InstallPlan?.UseBiosWizard == true))
            warning += "\n\n" + L(
                "此版本要求连接交流电且电量至少 31%。请在联想 BIOS 向导中确认更新，完成后电脑可能自动重启。",
                "This version requires AC power and at least 31% battery. Confirm the update in the Lenovo BIOS wizard. The PC may restart automatically when it finishes.");
        if (compatibilityWarnings.Length > 0)
            warning = compatibilityWarnings + "\n\n" + warning;
        return ToolkitMessageBox.Show(
                Window.GetWindow(this),
                warning,
                L("安装 Lenovo 更新", "Install Lenovo updates"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async Task QueueInstallationAsync(
        IReadOnlyCollection<DriverUpdateItem> updates,
        bool isBatch)
    {
        if (updates.Count == 0 || updates.Any(update => !update.CanInstall) ||
            updates.Any(update => Runtime.DriverInstallations.IsQueued(update.PackageId) || _queuedPackageIds.Contains(update.PackageId)))
        {
            return;
        }

        foreach (var update in updates)
            _queuedPackageIds.Add(update.PackageId);
        _queuedInstallCount++;
        _batchInstallQueued |= isBatch;
        UpdateActionStates();

        string completionMessage;
        IReadOnlySet<string> successfulPackageIds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            _status.Text = updates.Count == 1
                ? L(
                    $"正在下载并安装 {updates.First().Name}……",
                    $"Downloading and installing {updates.First().Name}…")
                : L(
                    $"正在下载并安装全部 {updates.Count} 项更新……",
                    $"Downloading and installing all {updates.Count} updates…");
            var result = await _viewModel.InstallAsync(updates);
            successfulPackageIds = updates
                .Select(update => update.PackageId)
                .Except(
                    result.FailedPackageIds,
                    StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            completionMessage = InstallationSummary(result);
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Lenovo driver update installation failed.", ex);
            completionMessage = L("更新安装失败：", "Update installation failed: ") +
                                ex.Message;
        }
        finally
        {
            _queuedInstallCount--;
        }

        foreach (var update in updates)
            _queuedPackageIds.Remove(update.PackageId);
        if (successfulPackageIds.Count > 0)
        {
            _scanResults = ApplySuccessfulInstallations(
                _scanResults,
                successfulPackageIds,
                keepAsUpToDate: _showUpToDate.IsChecked == true || updates.Any(update => update.FromFallbackCatalog));
        }
        RenderVisibleUpdates();

        if (_queuedInstallCount == 0)
        {
            _batchInstallQueued = false;
            UpdateActionStates();
            _status.Text = completionMessage;
        }
        else
        {
            _status.Text = completionMessage + " " + L(
                "正在等待安装队列中的下一项。",
                "Waiting for the next queued installation.");
            UpdateActionStates();
        }
    }

    private string InstallationSummary(DriverUpdateInstallResult result)
    {
        if (result.FailedPackageIds.Count == 0)
            return result.RebootNeeded ? L("安装程序执行成功，请重启以完成更新。", "Installer finished successfully. Restart to complete the update.")
                : L("更新安装完成。", "Updates installed.");
        var details = result.Issues.Count > 0 ? result.Issues.Select(issue => issue.Format(Runtime.IsChinese)) : result.FailedPackageIds;
        var message = L("以下更新未完成：", "These updates did not complete:") + "\n" + string.Join("\n", details);
        return result.RebootNeeded ? message + "\n" + L("其他已安装的更新需要重启。", "Other installed updates require a restart.") : message;
    }

    private void RenderUpdates(IReadOnlyList<DriverUpdateItem> updates)
    {
        _updates.Children.Clear();
        _downloadButtons.Clear();
        foreach (var update in updates)
        {
            var metadata = new List<string>();
            if (!string.IsNullOrWhiteSpace(update.Version))
                metadata.Add(L("版本 ", "Version ") + update.Version);
            if (!string.IsNullOrWhiteSpace(update.CurrentVersion))
                metadata.Add(L("当前 ", "Current ") + update.CurrentVersion);
            if (!string.IsNullOrWhiteSpace(update.Severity))
                metadata.Add(update.Severity);
            if (update.InstallPlan?.UseBiosWizard == true)
                metadata.Add(L("联想向导 · 可能自动重启", "Lenovo wizard · may restart automatically"));
            else if (!string.IsNullOrWhiteSpace(update.RebootType))
                metadata.Add(DriverUpdateController.FormatRebootType(
                    update.RebootType,
                    Runtime.IsChinese));
            if (update.SizeBytes > 0)
                metadata.Add(DriverUpdateController.FormatSize(update.SizeBytes));
            if (!string.IsNullOrWhiteSpace(update.ReleaseDate))
                metadata.Add(update.ReleaseDate);

            _updates.Children.Add(BuildUpdateRow(
                update,
                string.Join(" · ", metadata)));
        }

        if (updates.Count == 0)
            ShowEmptyState(L("当前没有可用更新。", "No updates are currently available."));
        UpdateActionStates();
    }

    private void RenderVisibleUpdates()
    {
        if (!_hasScanned)
            return;
        var showUpToDate = _showUpToDate.IsChecked == true;
        var visible = FilterUpdatesForDisplay(_scanResults, showUpToDate);
        RenderUpdates(SortUpdatesForDisplay(visible, showUpToDate));
    }

    private void ShowEmptyState(string message)
    {
        _updates.Children.Clear();
        _downloadButtons.Clear();
        _updates.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = Brush(Palette.Muted),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 2, 2, 4)
        });
        UpdateActionStates();
    }

    private Border BuildUpdateRow(DriverUpdateItem update, string metadata)
    {
        var row = new Grid { MinHeight = 72 };
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star)
        });
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = GridLength.Auto
        });

        var labels = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        labels.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(update.Category)
                ? L("未分类", "Uncategorized")
                : update.Category,
            FontSize = 12,
            Foreground = Brush(Palette.Muted),
            TextWrapping = TextWrapping.Wrap
        });
        labels.Children.Add(new TextBlock
        {
            Text = update.Name,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush(Palette.Text),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 12, 0)
        });
        if (!string.IsNullOrWhiteSpace(metadata))
        {
            labels.Children.Add(new TextBlock
            {
                Text = metadata,
                FontSize = 12,
                Foreground = Brush(Palette.Muted),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 12, 0)
            });
        }
        if (!string.IsNullOrWhiteSpace(update.ApplicabilityWarning))
        {
            labels.Children.Add(new TextBlock
            {
                Text = update.ApplicabilityWarning,
                Foreground = Brush(Palette.Warning),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 12, 0)
            });
        }
        row.Children.Add(labels);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(new TextBlock
        {
            Text = !update.IsInstalledStateKnown
                ? L("状态未知", "Unknown state")
                : update.FromFallbackCatalog && update.IsUpdateRequired && update.CanInstall
                ? L("仅供单项安装", "Individual installation only")
                : update.IsUpdateRequired && !update.IsApplicable
                ? L("不符合适用条件", "Not applicable")
                : update.IsUpdateRequired
                ? L("需要更新", "Update available")
                : L("无需更新", "Up to date"),
            Foreground = Brush(update.IsUpdateRequired
                ? Palette.Warning
                : Palette.Success),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var download = ActionButton("\uE896", primary: update.IsRecommendedUpdate);
        download.FontFamily = new FontFamily(
            "Segoe Fluent Icons, Segoe MDL2 Assets");
        download.Width = 42;
        download.MinWidth = 42;
        download.Padding = new Thickness(0);
        download.Margin = new Thickness(12, 0, 0, 0);
        download.ToolTip = update.CanInstall ? L(
            "下载并安装此更新",
            "Download and install this update") : update.ApplicabilityWarning;
        AutomationProperties.SetName(
            download,
            L(
                $"下载并安装 {update.Name}",
                $"Download and install {update.Name}"));
        download.Click += async (_, _) =>
        {
            if (ConfirmInstallation([update], installingAll: false))
                await QueueInstallationAsync([update], isBatch: false);
        };
        _downloadButtons[update] = download;
        SetDownloadBusy(
            download,
            _queuedPackageIds.Contains(update.PackageId));
        actions.Children.Add(download);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        return new Border
        {
            Background = Brush(Palette.SurfaceRaised),
            BorderBrush = Brush(Palette.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 8),
            Child = row
        };
    }

    private void UpdateActionStates()
    {
        _scan.IsEnabled = !_scanBusy && !Runtime.DriverInstallations.IsBusy && _queuedInstallCount == 0;
        _install.IsEnabled = !_scanBusy &&
                             !Runtime.DriverInstallations.IsBusy &&
                             _queuedInstallCount == 0 &&
                             _scanResults.Any(update =>
                                 update.IsRecommendedUpdate);
        _showUpToDate.IsEnabled = !_scanBusy;
        foreach (var pair in _downloadButtons)
        {
            var queued = _queuedPackageIds.Contains(pair.Key.PackageId) || Runtime.DriverInstallations.IsQueued(pair.Key.PackageId);
            SetDownloadBusy(pair.Value, queued);
            pair.Value.IsEnabled = !_scanBusy &&
                                   !_batchInstallQueued &&
                                   pair.Key.CanInstall && !queued;
        }
    }

    private static void SetDownloadBusy(Button button, bool busy)
    {
        if (!busy)
        {
            button.Content = "\uE896";
            return;
        }

        if (button.Content is TextBlock)
            return;
        var spinner = new TextBlock
        {
            Text = "\uE895",
            FontFamily = new FontFamily(
                "Segoe Fluent Icons, Segoe MDL2 Assets"),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform()
        };
        ((RotateTransform)spinner.RenderTransform).BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
        button.Content = spinner;
    }

    internal static IReadOnlyList<DriverUpdateItem> ApplySuccessfulInstallations(
        IReadOnlyList<DriverUpdateItem> updates,
        IReadOnlySet<string> installedPackageIds,
        bool keepAsUpToDate) =>
        keepAsUpToDate
            ? updates.Select(update =>
                    installedPackageIds.Contains(update.PackageId)
                        ? update with
                        {
                            CurrentVersion = update.Version,
                            IsUpdateRequired = false
                        }
                        : update)
                .ToArray()
            : updates.Where(update =>
                    !installedPackageIds.Contains(update.PackageId))
                .ToArray();

    internal static IReadOnlyList<DriverUpdateItem> SortUpdatesForDisplay(
        IEnumerable<DriverUpdateItem> updates,
        bool includeUpToDate) =>
        updates
            .OrderByDescending(update =>
                includeUpToDate && update.IsRecommendedUpdate)
            .ThenByDescending(update => ParseReleaseDate(update.ReleaseDate))
            .ThenBy(update => update.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal static IEnumerable<DriverUpdateItem> FilterUpdatesForDisplay(
        IEnumerable<DriverUpdateItem> updates, bool showUpToDate) =>
        updates.Where(update => showUpToDate || update.IsRecommendedUpdate || update.FromFallbackCatalog);

    private static DateTime ParseReleaseDate(string value) =>
        DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out var date)
            ? date
            : DateTime.MinValue;

    private sealed class DriverUpdateViewModel : ToolkitViewModelBase
    {
        public DriverUpdateViewModel(ToolkitRuntimeService runtime) : base(runtime) { }

        public async Task<DriverUpdateScanResult> ScanAsync()
        {
            IsBusy = true;
            try
            {
                var result = await DriverUpdateController.ScanAsync(
                    Runtime.Settings.Language);
                ToolkitLog.Info(
                    "Lenovo driver update scan completed with " +
                    $"{result.Updates.Count(update => update.IsRecommendedUpdate)} " +
                    "available update(s) and " +
                    $"{result.Updates.Count(update => update.IsInstalledStateKnown && !update.IsUpdateRequired)} " +
                    "up-to-date item(s).");
                return result;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<DriverUpdateInstallResult> InstallAsync(
            IReadOnlyCollection<DriverUpdateItem> updates)
        {
            IsBusy = true;
            try
            {
                ToolkitLog.Info(
                    $"Starting Lenovo update installation for {updates.Count} selected package(s).");
                return await Runtime.DriverInstallations.InstallAsync(updates);
            }
            finally
            {
                IsBusy = false;
            }
        }
    }
}
