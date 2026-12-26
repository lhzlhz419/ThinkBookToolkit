using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ThinkBookToolkit;

internal sealed class FnKeyNotificationWindow : UiAccessOverlayWindow
{
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _message;
    private bool _positionQueued;

    internal FnKeyNotificationWindow(bool isDark)
    {
        var palette = ToolkitPalette.For(isDark);
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        var text = new StackPanel
        {
            Margin = new Thickness(18, 13, 18, 13),
            MinWidth = 250,
            MaxWidth = 430
        };
        _message = new TextBlock
        {
            Foreground = Brush(palette.Text),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        text.Children.Add(_message);
        Content = new Border
        {
            Background = Brush(palette.Surface),
            BorderBrush = Brush(palette.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 3,
                Opacity = isDark ? 0.48 : 0.22
            },
            Child = text
        };

        SetOverlayClickThrough(true);
        // Moving to the primary display can itself change the HWND's DPI and size.
        DpiChanged += (_, _) => QueuePosition();
        SizeChanged += (_, _) => QueuePosition();
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.8)
        };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Hide();
        };
        Closed += (_, _) => _timer.Stop();
    }

    internal void ShowTemporarily(string title, string detail)
    {
        _message.Text = string.Join(
            " ",
            new[] { title, detail }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (!IsVisible)
            Show();
        UpdateLayout();
        PositionWindow();
        _timer.Stop();
        _timer.Start();
    }

    private void QueuePosition()
    {
        if (_positionQueued || !IsVisible) return;
        _positionQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _positionQueued = false;
            if (IsVisible) PositionWindow();
        }));
    }

    private void PositionWindow()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        // WPF's SystemParameters.WorkArea can retain the system DPI at startup.
        // Keep both rectangles in physical pixels. Only the 54 DIP gap scales.
        const uint spiGetWorkArea = 0x0030;
        if (!SystemParametersInfoW(spiGetWorkArea, 0, out var work, 0) ||
            !GetWindowRect(handle, out var window) || !work.IsValid || !window.IsValid)
        {
            EscalateZOrder();
            return;
        }
        EscalateZOrder(MoveTarget(work.Pixels, window.Pixels, VisualTreeHelper.GetDpi(this).DpiScaleY));
    }

    internal static (int X, int Y)? MoveTarget(Rect work, Rect window, double scaleY)
    {
        var x = (int)Math.Round(OsdPlacementPolicy.Position(window.Left, window.Width,
            work.Left, work.Right, OsdSnapAnchor.Center));
        var y = (int)Math.Max(work.Top, work.Bottom - window.Height - Math.Round(54 * scaleY));
        return window.Left == x && window.Top == y ? null : (x, y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly bool IsValid => Right > Left && Bottom > Top;
        public readonly Rect Pixels => new(Left, Top, Right - Left, Bottom - Top);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SystemParametersInfoW(uint action, uint param, out NativeRect rect, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    private static SolidColorBrush Brush(string value)
    {
        var brush = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

}
