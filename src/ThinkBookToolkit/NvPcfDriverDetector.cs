using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using Microsoft.Win32;

namespace ThinkBookToolkit;

internal enum NvPcfDriverStatus { Unknown, Available, Missing, Disabled, Unavailable }

internal sealed class NvPcfDriverDetector
{
    private long _lastCheck;
    private long _revision = -1;
    private NvPcfDriverStatus _cached;

    internal NvPcfDriverStatus Capture()
    {
        var revision = GraphicsDeviceNodes.Revision;
        var fallbackSeconds = GraphicsDeviceNodes.Watching && _cached == NvPcfDriverStatus.Available ? 30 : 5;
        if (revision == _revision && Stopwatch.GetElapsedTime(_lastCheck) < TimeSpan.FromSeconds(fallbackSeconds))
            return _cached;
        _lastCheck = Stopwatch.GetTimestamp();
        _revision = revision;
        try
        {
            using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\nvpcf");
            if (service is null) return _cached = NvPcfDriverStatus.Missing;
            if (service.GetValue("Start") is int start && start == 4) return _cached = NvPcfDriverStatus.Disabled;
            var devices = new List<(bool Present, uint Error)>();
            foreach (var id in GraphicsDeviceNodes.NvPcfIds())
            {
                if (GraphicsDeviceNodes.TryLocate(id, out _, out var error))
                    devices.Add((error != 45, error));
            }
            return _cached = Evaluate(devices);
        }
        catch (Exception ex)
        {
            // Failure to inspect Windows metadata is not proof of absence;
            // the isolated NVPCF capability probe can still establish support.
            ToolkitLog.Warning("NVPCF driver detection failed: " + ex.Message);
            return _cached = NvPcfDriverStatus.Unknown;
        }
    }

    internal static NvPcfDriverStatus Evaluate(IEnumerable<(bool Present, uint Error)> devices)
    {
        var present = devices.Where(d => d.Present).ToArray();
        if (present.Any(d => d.Error == 0)) return NvPcfDriverStatus.Available;
        if (present.Any(d => d.Error == 22)) return NvPcfDriverStatus.Disabled;
        return present.Length == 0 ? NvPcfDriverStatus.Missing : NvPcfDriverStatus.Unavailable;
    }
}
