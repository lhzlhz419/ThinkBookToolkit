using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using DiskInfoToolkit;
using DiskInfoToolkit.Constants;
using DiskInfoToolkit.Core;
using DiskInfoToolkit.Pnp;

namespace ThinkBookToolkit;

internal static class InternalDiskInventory
{
    internal static List<StorageDevice> Enumerate()
    {
        var disks = new List<StorageDevice>();
        var io = new WindowsStorageIoControl();
        // GetDisks() already probes every disk and maps every drive letter.
        // Enumerating PnP interfaces only reads device metadata.
        foreach (var node in PnpDiskEnumerator.EnumerateDiskInterfaces())
        {
            try
            {
                if (!IsFixedPath(node, ReadPath(node.DeviceInstanceID)))
                    continue;

                using var handle = io.OpenDevice(node.DevicePath, IoAccess.None, IoShare.All,
                    IoCreation.OpenExisting, IoFlags.Normal);
                if (handle.IsInvalid || !io.TryGetStorageDeviceDescriptor(handle, out var descriptor))
                    continue;

                var adapterBus = io.TryGetStorageAdapterDescriptor(handle, out var adapter)
                    ? adapter.BusType : StorageBusType.Unknown;
                if (!TryGetInternalBus(descriptor.BusType, adapterBus, descriptor.RemovableMedia, out var bus))
                    continue;

                var disk = CreateDevice(node, bus);
                if (io.TryGetStorageDeviceNumber(handle, out var number))
                    disk.StorageDeviceNumber = number.DeviceNumber;
                disks.Add(disk);
            }
            catch (Exception ex)
            {
                ToolkitLog.Warning($"Skipping disk during internal storage detection: {ex.Message}");
            }
        }
        return disks;
    }

    internal static bool TryGetInternalBus(StorageBusType device, StorageBusType adapter,
        bool removableMedia, out StorageBusType bus)
    {
        static bool Supported(StorageBusType type) =>
            type is StorageBusType.Nvme or StorageBusType.Sata or StorageBusType.Ata or
                StorageBusType.RAID or StorageBusType.Sas or StorageBusType.Scsi;

        bus = device == StorageBusType.Unknown ? adapter : device;
        return !removableMedia && Supported(bus) && (adapter == StorageBusType.Unknown || Supported(adapter));
    }

    internal readonly record struct Link(string InstanceId, uint? RemovalPolicy, uint? Capabilities,
        bool SafeRemovalRequired, bool Tunneled);

    internal static bool IsFixedPath(PnpDiskNode disk, IEnumerable<Link> path)
    {
        if (string.IsNullOrWhiteSpace(disk.DevicePath) ||
            !(disk.DeviceInstanceID.StartsWith(@"SCSI\Disk", StringComparison.OrdinalIgnoreCase) ||
              disk.DeviceInstanceID.StartsWith(@"IDE\Disk", StringComparison.OrdinalIgnoreCase)) ||
            disk.FriendlyName.StartsWith("VirtualDisk", StringComparison.OrdinalIgnoreCase) ||
            disk.FriendlyName.StartsWith("Drobo5D", StringComparison.OrdinalIgnoreCase) ||
            ControllerServiceProbeRules.IsUsbMassStorageService(disk.ParentService) ||
            disk.ParentClass.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
            disk.ParentService.Equals("sdstor", StringComparison.OrdinalIgnoreCase) ||
            disk.ParentService.Equals("rtsuer", StringComparison.OrdinalIgnoreCase))
            return false;

        // An external PCIe SSD can report NVMe and fixed media. Check the
        // upstream bridges too, before opening the disk for the first time.
        const uint expectNoRemoval = 1;
        const uint ejectOrRemovableOrDock = 0x02 | 0x04 | 0x08;
        var pci = false;
        foreach (var link in path)
        {
            if (link.RemovalPolicy != expectNoRemoval || link.Capabilities is not uint capabilities ||
                (capabilities & ejectOrRemovableOrDock) != 0 || link.SafeRemovalRequired || link.Tunneled)
                return false;

            var bus = link.InstanceId.Split('\\', 2)[0].ToUpperInvariant();
            switch (bus)
            {
                case "PCI":
                    pci = true;
                    break;
                case "SCSI" or "IDE" or "PCIIDE":
                    break;
                case "ACPI" or "ROOT":
                    return pci;
                default:
                    return false;
            }
        }
        return false;
    }

    internal static StorageDevice CreateDevice(PnpDiskNode node, StorageBusType bus)
    {
        var controller = new StorageControllerInfo
        {
            Name = node.ParentDisplayName,
            Class = node.ParentClass,
            Service = node.ParentService,
            HardwareID = node.ParentHardwareID,
            Identifier = node.ControllerIdentifier,
            Family = node.ParentService.ToUpperInvariant() switch
            {
                "IASTOR" or "IASTORV" or "IASTORA" or "IASTORAC" or "IASTORAV" or "IASTORAVC" or "IASTORVD"
                    => StorageControllerFamily.IntelRst,
                "IAVROC" => StorageControllerFamily.IntelVroc,
                "STORNVME" => StorageControllerFamily.StorNvme,
                "STORAHCI" => StorageControllerFamily.Ahci,
                "AMDSATA" or "AMD_SATA" => StorageControllerFamily.AmdSata,
                _ => StorageControllerFamily.Unknown
            }
        };
        if (VendorIDParser.TryParse(node.ParentHardwareID, out var vendor, out var device, out var revision, out _))
        {
            controller.VendorID = vendor;
            controller.DeviceID = device;
            controller.Revision = revision;
        }
        return new StorageDevice
        {
            DevicePath = node.DevicePath,
            AlternateDevicePath = node.DevicePath,
            DeviceInstanceID = node.DeviceInstanceID,
            ParentInstanceID = node.ParentInstanceID,
            DisplayName = string.IsNullOrWhiteSpace(node.FriendlyName) ? node.DeviceDescription : node.FriendlyName,
            DeviceDescription = node.DeviceDescription,
            Controller = controller,
            BusType = bus
        };
    }

    private static IEnumerable<Link> ReadPath(string instanceId)
    {
        if (CM_Locate_DevNodeW(out var device, instanceId, 0) != 0) yield break;
        var id = new StringBuilder(256);
        for (var depth = 0; depth < 32; depth++)
        {
            yield return new Link(instanceId, ReadProperty(device, RemovalPolicy), ReadProperty(device, Capabilities),
                ReadProperty(device, SafeRemovalRequired) == 1, ReadProperty(device, IsTunneledDevice) == 1);
            if (CM_Get_Parent(out var parent, device, 0) != 0 ||
                CM_Get_Device_IDW(parent, id, id.Capacity, 0) != 0)
                yield break;
            device = parent;
            instanceId = id.ToString();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    // devpkey.h and pciprop.h. Older Windows versions may omit the tunnel flag.
    private static readonly PropertyKey RemovalPolicy = new(new("a45c254e-df1c-4efd-8020-67d146a850e0"), 33);
    private static readonly PropertyKey Capabilities = new(RemovalPolicy.Format, 17);
    private static readonly PropertyKey SafeRemovalRequired = new(new("afd97640-86a3-4210-b67c-289c41aabe55"), 2);
    private static readonly PropertyKey IsTunneledDevice = new(new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62"), 47);

    private static uint? ReadProperty(uint device, PropertyKey key)
    {
        uint length = sizeof(uint);
        if (CM_Get_DevNode_PropertyW(device, in key, out var type, out var value, ref length, 0) != 0)
            return null;
        return (type, length) switch
        {
            (7, 4) => value, // DEVPROP_TYPE_UINT32
            (17, 1) => (byte)value == 0 ? 0u : 1u, // DEVPROP_TYPE_BOOLEAN
            _ => null
        };
    }

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint device, string instanceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Parent(out uint parent, uint device, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint device, StringBuilder id, int length, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint device, in PropertyKey key, out uint type,
        out uint value, ref uint length, uint flags);
}
