using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using ThinkBookToolkit;

namespace ThinkBookToolkit.UiSmokeTests;

internal static class GpuEjectTests
{
    internal static void Run(DiscreteGpuPresenceSnapshot sleeping)
    {
        static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
        var busy = sleeping with { ActiveSiblings = ["GPU audio"] };
        int waits = 0;
        Check(!HybridAutoGpuPolicy.ShouldNotifySleepingDevice(busy, ref waits) &&
              !HybridAutoGpuPolicy.ShouldNotifySleepingDevice(busy, ref waits) &&
               HybridAutoGpuPolicy.ShouldNotifySleepingDevice(busy, ref waits) && waits == 0,
              "A sibling still in D0 must defer two notifications before the third fallback.");
        Check(HybridAutoGpuPolicy.ShouldNotifySleepingDevice(sleeping, ref waits) &&
              !HybridAutoGpuPolicy.ShouldNotifySleepingDevice(sleeping with { PowerState = DevicePowerState.D0 }, ref waits),
              "Notify when the GPU and siblings sleep, not while the GPU is awake.");
        Check(DiscreteGpuStatusFormatter.Format(DiscreteGpuActivityState.PoweredOn, "P0", true, true) == "尝试弹出" &&
              DiscreteGpuStatusFormatter.Format(DiscreteGpuActivityState.Active, "P8", false, true) == "Attempting to eject",
              "Pending eject text must be independent of the telemetry source.");
        long? since = null;
        var d0 = sleeping with { PowerState = DevicePowerState.D0 };
        Check(!HybridAutoGpuPolicy.ObserveStableD0(DevicePowerState.D0, 100, ref since) &&
              !HybridAutoGpuPolicy.ObserveStableD0(DevicePowerState.D3, 700, ref since) &&
              !HybridAutoGpuPolicy.ObserveStableD0(DevicePowerState.D0, 900, ref since) &&
              !HybridAutoGpuPolicy.ObserveStableD0(DevicePowerState.D0, 3899, ref since) &&
              HybridAutoGpuPolicy.ObserveStableD0(DevicePowerState.D0, 3900, ref since),
              "Short D0 pulses must not reopen NVIDIA polling during eject.");
        Check(HybridAutoGpuPolicy.ResolveTelemetryMode(GpuWorkingMode.Hybrid, true, sleeping, GpuTelemetryMode.Full) == GpuTelemetryMode.Full &&
              HybridAutoGpuPolicy.ResolveTelemetryMode(GpuWorkingMode.IntegratedOnly, true, d0, GpuTelemetryMode.Paused, stableD0:false) == GpuTelemetryMode.Paused &&
              ToolkitRuntimeService.WithDevicePowerStatus(null, d0, GpuTelemetryMode.Full, false) is null,
              "Normal telemetry must not synthesize D0 or pause a worker based on a device power sample.");
        Check(new GpuSleepBlockers(1u << 22, 0, false, true).Describe(true).Single().Contains("驱动查询") &&
              new GpuSleepBlockers(0, 1u << 11, false, true).Describe(false).Single().Contains("audio"),
              "GC-OFF and GC6 must use their respective reason masks.");
        const string instance = @"PCI\VEN_10DE&DEV_2D59";
        foreach (int ptr in new[] { 4, 8 })
        {
            var offset = 2 * ptr + 5;
            var payload = new byte[offset + 2 + instance.Length * 2 + 1];
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ptr), 1);
            payload[ptr + 4] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(offset), (ushort)instance.Length);
            Encoding.Unicode.GetBytes(instance).CopyTo(payload, offset + 2);
            Check(GpuWakeTrace.ParsePower(payload, ptr, 1, out var id, out var op) &&
                  id == instance && op == GpuWakeOperation.RequestD0, "Could not parse SET_POWER D0.");
            payload[^1] = 3;
            Check(!GpuWakeTrace.ParsePower(payload, ptr, 1, out _, out _) &&
                  !GpuWakeTrace.ParsePower(payload.AsSpan(0, offset + 1), ptr, 0, out _, out _) &&
                  GpuWakeTrace.ParsePower(payload.AsSpan(0, payload.Length-1), ptr, 0, out _, out op) &&
                  op == GpuWakeOperation.PowerTransition, "D3/truncated/legacy events misattributed as D0.");

            var adapter = new byte[ptr + 4 + 16 + 8];
            adapter[0] = 42;
            BinaryPrimitives.WriteUInt32LittleEndian(adapter.AsSpan(ptr + 20), 0x10de);
            BinaryPrimitives.WriteUInt32LittleEndian(adapter.AsSpan(ptr + 24), 0x2d59);
            Check(GpuWakeTrace.TryMapAdapter(instance, ptr, adapter, out var handle) && handle == 42 &&
                  !GpuWakeTrace.TryMapAdapter(@"PCI\VEN_10DE&DEV_0001", ptr, adapter, out _) &&
                  !GpuWakeTrace.TryMapAdapter(instance, ptr, adapter.AsSpan(0,ptr), out _), "Wrong ETW adapter association.");
        }
    }
}
