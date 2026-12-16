using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ThinkBookToolkit;

// Instance notifications only invalidate cached metadata. No driver calls or
// UI work run in the Config Manager callback.
internal sealed class GraphicsDeviceNodes : IDisposable
{
    private const uint Present = 0x100;
    private const uint ByClass = 0x200;
    private const uint ByService = 0x2;
    private const uint DoNotGenerate = 0x10000040;
    private const uint BufferSmall = 0x1A;
    private const uint NoSuchDevNode = 0x0D;
    private const uint HasProblem = 0x400;
    private static long _revision;
    private static int _watchers;
    private static readonly NotificationCallback Callback = OnDeviceChanged;
    private IntPtr _registration;

    internal static long Revision => Interlocked.Read(ref _revision);
    internal static bool Watching => Volatile.Read(ref _watchers) > 0;
    internal static void Invalidate() => Interlocked.Increment(ref _revision);

    internal GraphicsDeviceNodes()
    {
        // CM_NOTIFY_FILTER_TYPE_DEVICEINSTANCE, CM_NOTIFY_FILTER_FLAG_ALL_DEVICE_INSTANCES.
        var filter = new NotificationFilter { Size = (uint)Marshal.SizeOf<NotificationFilter>(), Type = 2, Flags = 2 };
        var result = CM_Register_Notification(in filter, IntPtr.Zero, Callback, out var registration);
        if (result != 0)
        {
            ToolkitLog.Warning($"PnP notifications unavailable (0x{result:X}); using periodic metadata checks.");
            return;
        }
        _registration = registration;
        Interlocked.Increment(ref _watchers);
        Invalidate();
    }

    private static uint OnDeviceChanged(IntPtr handle, IntPtr context, uint action, IntPtr data, uint size)
    {
        Invalidate();
        return 0;
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _registration, IntPtr.Zero);
        if (handle == IntPtr.Zero) return;
        CM_Unregister_Notification(handle);
        Interlocked.Decrement(ref _watchers);
    }

    internal static string[] DisplayIds() =>
        ListIds("{4D36E968-E325-11CE-BFC1-08002BE10318}", ByClass | Present);

    internal static string[] NvPcfIds() => ListIds("nvpcf", ByService | Present | DoNotGenerate);

    private static string[] ListIds(string filter, uint flags)
    {
        // The device list can grow between the size and data calls.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Check(CM_Get_Device_ID_List_SizeW(out var length, filter, flags));
            if (length <= 1) return [];
            var buffer = new char[length];
            var result = CM_Get_Device_ID_ListW(filter, buffer, length, flags);
            if (result == BufferSmall) continue;
            Check(result);
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        throw new InvalidOperationException("The PnP device list is changing.");
    }

    internal static bool TryLocate(string id, out uint node, out uint problem)
    {
        problem = 0;
        var result = CM_Locate_DevNodeW(out node, id, 0);
        if (result == NoSuchDevNode) return false;
        Check(result);
        result = CM_Get_DevNode_Status(out var status, out var code, node, 0);
        if (result == NoSuchDevNode) return false;
        Check(result);
        if ((status & HasProblem) != 0) problem = code == 0 ? uint.MaxValue : code;
        return true;
    }

    internal static string DisplayName(uint node)
    {
        // CM_DRP_FRIENDLYNAME, then CM_DRP_DEVICEDESC.
        var buffer = new byte[1024];
        foreach (uint property in new uint[] { 13, 1 })
        {
            var size = (uint)buffer.Length;
            if (CM_Get_DevNode_Registry_PropertyW(node, property, out var type, buffer, ref size, 0) == 0 &&
                type == 1 && size > 2)
                return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0').Trim();
        }
        return string.Empty;
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new InvalidOperationException($"Config Manager query failed: 0x{result:X}.");
    }

    // Four DWORDs followed by a union whose largest member is WCHAR InstanceId[200].
    [StructLayout(LayoutKind.Sequential, Size = 16 + 200 * 2)]
    private struct NotificationFilter { public uint Size, Flags, Type, Reserved; }

    private delegate uint NotificationCallback(IntPtr handle, IntPtr context, uint action, IntPtr data, uint size);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Register_Notification(in NotificationFilter filter, IntPtr context, NotificationCallback callback, out IntPtr handle);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Unregister_Notification(IntPtr handle);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    internal static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, [Out] byte[] buffer, ref uint length, uint flags);
}
