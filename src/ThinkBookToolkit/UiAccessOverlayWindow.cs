using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ThinkBookToolkit;

/// <summary>
/// Shared native-window behavior for UIAccess overlays. It mirrors LLT's OSD
/// handling: overlays never activate, stay out of the taskbar, preserve their
/// extended styles when Windows recreates the taskbar and reassert TOPMOST
/// without stealing focus.
/// </summary>
internal abstract class UiAccessOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WmStyleChanging = 0x007C;
    private const int WmWindowPosChanging = 0x0046;
    private const int WmDwmCompositionChanged = 0x031e;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const uint LwaAlpha = 2;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int SwpNoSize = 0x0001;
    private const int SwpNoMove = 0x0002;
    private const int SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly uint TaskbarCreatedMessage =
        RegisterWindowMessage("TaskbarCreated");

    private HwndSource? _source;
    private bool _clickThrough;

    protected UiAccessOverlayWindow()
    {
        // WPF per-pixel windows synchronously wait for the render thread in
        // HwndTarget.OnResize. During a DPI change that thread can be inside
        // UpdateLayeredWindowIndirect sending a message back to this HWND.
        // Keep a regular top-level WPF render target and let DWM blend its alpha.
        WindowStyle = WindowStyle.None;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => EscalateZOrder();
        Closed += (_, _) =>
        {
            if (_source is not null)
                _source.RemoveHook(WndProc);
            _source = null;
        };
    }

    protected void SetOverlayClickThrough(bool enabled)
    {
        _clickThrough = enabled;
        ApplyOverlayStyles();
    }

    protected void EscalateZOrder((int X, int Y)? pixelPosition = null)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        _ = SetWindowPos(
            handle,
            HwndTopmost,
            pixelPosition?.X ?? 0,
            pixelPosition?.Y ?? 0,
            0,
            0,
            SwpNoSize | SwpNoActivate | (pixelPosition.HasValue ? 0 : SwpNoMove));
    }

    private void OnSourceInitialized(object? sender, EventArgs args)
    {
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _source?.AddHook(WndProc);
        ApplyCompositedBackground();
        ApplyOverlayStyles();
        EscalateZOrder();
    }

    private void ApplyCompositedBackground()
    {
        if (_source?.CompositionTarget is not { } target) return;
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        int hr = DwmExtendFrameIntoClientArea(_source.Handle, ref margins);
        target.BackgroundColor = hr >= 0 ? Colors.Transparent : SystemColors.WindowColor;
        if (hr < 0) ToolkitLog.Warning($"DWM overlay transparency unavailable (0x{hr:X8}).");
    }

    private int OverlayStyles(int style)
    {
        style |= WsExToolWindow | WsExNoActivate;
        // A system-managed layered HWND lets mouse input pass to other
        // processes. Constant alpha 255 preserves the visual's own colors.
        return _clickThrough ? style | WsExTransparent | WsExLayered
            : style & ~(WsExTransparent | WsExLayered);
    }

    private void ApplyOverlayStyles()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        var style = (int)GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        var wanted = OverlayStyles(style);
        if (style != wanted)
            _ = SetWindowLongPtr(handle, GwlExStyle, new IntPtr(wanted));
        if (_clickThrough)
            _ = SetLayeredWindowAttributes(handle, 0, 255, LwaAlpha);
    }

    private IntPtr WndProc(
        IntPtr window,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == WmStyleChanging &&
            wParam.ToInt32() == GwlExStyle)
        {
            var value = Marshal.PtrToStructure<StyleStruct>(lParam);
            value.StyleNew = OverlayStyles(value.StyleNew);
            Marshal.StructureToPtr(value, lParam, false);
            handled = true;
        }
        else if (message == WmWindowPosChanging)
        {
            var value = Marshal.PtrToStructure<WindowPosition>(lParam);
            value.Flags |= SwpNoActivate;
            Marshal.StructureToPtr(value, lParam, false);
            handled = true;
        }
        else if (message == WmDwmCompositionChanged)
        {
            ApplyCompositedBackground();
        }
        else if ((uint)message == TaskbarCreatedMessage)
        {
            ApplyOverlayStyles();
            EscalateZOrder();
            handled = true;
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct StyleStruct
    {
        public int StyleOld;
        public int StyleNew;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public IntPtr Window;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int Flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(
        IntPtr window,
        int index,
        IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
}
