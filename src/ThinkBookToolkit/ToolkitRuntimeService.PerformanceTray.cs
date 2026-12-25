using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace ThinkBookToolkit;

internal sealed partial class ToolkitRuntimeService
{
    private bool? _trayAc;
    private Icon? _performanceIcon;
    private Icon? _originalTrayIcon;
    private ItsMode? _renderedMode;
    private int _trayRequest;

    // Lenovo Hotkeys can cycle modes between fan telemetry updates.
    // Keep confirmed in-flight changes authoritative and preserve the quiet overlay.
    private ItsMode ReadTrayMode()
    {
        if (!_switchingPerformanceMode && !_disposed && !IsSystemSessionEnding && !ExitRequested)
        {
            try
            {
                var raw = new ItsModeDetector().ReadMode();
                if (raw != ItsMode.Unknown)
                    return Snapshot.QuietPerformance.Selection(raw);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
            {
                // A temporarily inaccessible registry key should not break the tray.
            }
        }
        return Snapshot.PerformanceMode;
    }

    private void RefreshPerformanceTray()
    {
        if (_disposed || _trayIcon is null || IsSystemSessionEnding || ExitRequested) return;
        RenderPerformanceIcon();
        if (Snapshot.Battery?.IsAcConnected is not bool ac || _trayAc == ac) return;
        _trayAc = ac;
        var target = ac ? Settings.PluggedInTrayDefault : Settings.BatteryTrayDefault;
        // Defer until the current snapshot refresh releases its locks.
        var request = ++_trayRequest;
        if (target == ItsMode.Unknown) return;
        System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (request == _trayRequest && Snapshot.Battery?.IsAcConnected == ac)
                await ApplyTraySelectionAsync(target);
        }));
    }

    private async Task ApplyTraySelectionAsync(ItsMode target)
    {
        if (_disposed || IsSystemSessionEnding || ExitRequested ||
            target == ItsMode.Unknown || !Enum.IsDefined(target) || ReadTrayMode() == target) return;
        try
        {
            if (await SetItsModeAsync(target) is string error)
                ReportTrayFailure(error);
        }
        catch (Exception ex) { ReportTrayFailure(ex.Message); }
    }

    private void ReportTrayFailure(string message)
    {
        if (_disposed) return;
        SetStatus(message);
        _trayIcon?.ShowBalloonTip(4000, "ThinkBook Toolkit", message, Forms.ToolTipIcon.Warning);
    }

    private void AddPerformanceTrayItems(Forms.ContextMenuStrip menu)
    {
        var ac = Snapshot.Battery?.IsAcConnected;
        var path = new ItsModeDetector().GetControlPath();
        if (path == ItsModeControlPath.Unavailable) return;
        var power = ac switch
        {
            true => L("已插电", "Plugged in"),
            false => L("使用电池", "On battery"),
            _ => L("电源未知", "Power source unknown")
        };
        var handler = _fnKeyManager.IsRunning
            ? L("Fn+Q 由 Toolkit 处理", "Toolkit handles Fn+Q")
            : L("Toolkit 未接管 Fn+Q", "Fn+Q left to system");
        menu.Items.Add(new Forms.ToolStripMenuItem(power + " · " + handler) { Enabled = false });
        AddChoices(L("切换模式", "Switch mode"), null, ReadTrayMode());
        AddChoices(L("电池默认模式", "Battery default"), false, Settings.BatteryTrayDefault);
        AddChoices(L("插电默认模式", "Plugged-in default"), true, Settings.PluggedInTrayDefault);
        var toggle = new Forms.ToolStripMenuItem(L("托盘显示性能模式", "Show mode on tray icon"))
            { Checked = Settings.ShowPerformanceTrayIcon };
        toggle.Click += (_, _) =>
        {
            var previous = Settings.ShowPerformanceTrayIcon;
            Settings.ShowPerformanceTrayIcon = !previous;
            try { CurveProfileStore.SaveSettings(Settings); }
            catch (Exception ex) { Settings.ShowPerformanceTrayIcon = previous; ReportTrayFailure(ex.Message); }
            RenderPerformanceIcon();
        };
        menu.Items.Add(toggle);
        menu.Items.Add(new Forms.ToolStripSeparator());

        void AddChoices(string label, bool? source, ItsMode selected)
        {
            string Name(ItsMode mode) => mode == ItsMode.Unknown && source.HasValue
                ? L("不更改", "Unchanged") : PerformanceModeDisplayName(mode);
            var group = new Forms.ToolStripMenuItem(label + " · " + Name(selected));
            foreach (var mode in Enum.GetValues<ItsMode>())
            {
                if (mode == ItsMode.Unknown ? !source.HasValue : !Snapshot.SupportsSelection(mode, path)) continue;
                var item = new Forms.ToolStripMenuItem(Name(mode))
                {
                    Checked = mode == selected,
                    Enabled = mode == ItsMode.Unknown || PerformanceModeAvailability.CanSelect(mode, source ?? ac)
                };
                item.Click += async (_, _) =>
                {
                    if (source is bool plugged)
                    {
                        if (plugged) Settings.PluggedInTrayDefault = mode;
                        else Settings.BatteryTrayDefault = mode;
                        try { CurveProfileStore.SaveSettings(Settings); }
                        catch (Exception ex)
                        {
                            if (plugged) Settings.PluggedInTrayDefault = selected;
                            else Settings.BatteryTrayDefault = selected;
                            ReportTrayFailure(ex.Message);
                            return;
                        }
                        if (Snapshot.Battery?.IsAcConnected != plugged) return;
                    }
                    ++_trayRequest;
                    await ApplyTraySelectionAsync(mode);
                };
                group.DropDownItems.Add(item);
            }
            menu.Items.Add(group);
        }
    }

    private void RenderPerformanceIcon()
    {
        if (_trayIcon is null) return;
        _originalTrayIcon ??= _trayIcon.Icon;
        ItsMode? mode = Settings.ShowPerformanceTrayIcon ? ReadTrayMode() : null;
        if (_renderedMode == mode) return;
        var previous = _performanceIcon;
        _performanceIcon = mode.HasValue ? DrawPerformanceIcon(mode.Value) : null;
        _trayIcon.Icon = _performanceIcon ?? _originalTrayIcon;
        _renderedMode = mode;
        previous?.Dispose();
    }

    [DllImport("user32.dll", EntryPoint = "DestroyIcon")]
    private static extern bool ReleaseTrayHandle(IntPtr handle);

    private static Icon DrawPerformanceIcon(ItsMode mode)
    {
        var (letter, color) = mode switch
        {
            ItsMode.PowerSaving => ("Q", Color.SeaGreen),
            ItsMode.Intelligent => ("B", Color.RoyalBlue),
            ItsMode.Performance => ("P", Color.Firebrick),
            ItsMode.Geek => ("G", Color.DarkViolet),
            ItsMode.QuietPerformance => ("S", Color.Teal),
            _ => ("?", Color.DimGray)
        };
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        using var font = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        graphics.Clear(color);
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        graphics.DrawString(letter, font, Brushes.White, new RectangleF(0, 0, 32, 32), format);
        var handle = bitmap.GetHicon();
        try { using var borrowed = Icon.FromHandle(handle); return (Icon)borrowed.Clone(); }
        finally { ReleaseTrayHandle(handle); }
    }
}
