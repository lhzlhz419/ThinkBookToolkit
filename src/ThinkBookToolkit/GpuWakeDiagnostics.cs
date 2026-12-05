using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace ThinkBookToolkit;

internal sealed record GpuSleepBlockers(uint GcOff, uint Gc6, bool PipelineActive, bool? SleepSupported, bool DrivesDisplay = false)
{
    internal bool HasReason => SleepSupported == true && (GcOff != 0 || Gc6 != 0 || PipelineActive);
    internal bool HasDriverQuery => (GcOff & (1u << 22)) != 0;

    internal IEnumerable<string> Describe(bool chinese)
    {
        if (DrivesDisplay) yield return chinese ? "独显正在驱动显示器" : "A display is connected to the discrete GPU";
        if (SleepSupported == false) { yield return chinese ? "驱动未报告 GC6 或 RTD3 支持" : "Driver reports no GC6 or RTD3 support"; yield break; }
        var mask = GcOff != 0 ? GcOff : Gc6;
        if (mask == 0 && PipelineActive) yield return chinese ? "图形或计算流水线仍活跃" : "Graphics or compute pipeline active";
        for (var bit = 0; bit < 32; bit++)
        {
            if ((mask & (1u << bit)) == 0) continue;
            var (cn, en) = GcOff != 0 ? bit switch
            {
                0 => ("活动负载或设备移除锁", "Active workload or device removal lock"),
                5 => ("断电冷却期", "Power-off cooldown"),
                6 => ("外设子状态锁", "Peripheral state lock"),
                7 => ("客户端仍持有 GPU 资源", "GPU resources held by clients"),
                10 => ("空闲延迟计时器", "Idle hysteresis timer"),
                13 => ("等待电源转换同步", "Power transition pending"),
                14 => ("性能提升锁", "Performance boost lock"),
                17 or 24 => ("正在检查设备关系", "Device relations check"),
                19 or 20 => ("驱动尚未满足断电条件", "Driver power-off prerequisite"),
                22 => ("驱动查询请求仍在进行", "Driver escape request held"),
                25 or 30 => ("驱动内部同步或运行锁", "Driver synchronization or runtime hold"),
                26 => ("电源策略覆盖", "Power policy override"),
                28 => ("GPU 引擎仍活跃", "GPU engine active"),
                _ => ("驱动报告的其他阻塞", "Other driver hold")
            } : bit switch
            {
                1 => ("驱动已禁用休眠", "Sleep disabled by driver"),
                2 or 12 => ("显示接口或交换链仍在使用", "Display interface or swap chain in use"),
                3 or 4 => ("总线扫描或电源事件", "Bus scan or power event"),
                5 or 6 => ("电源规则或 ACPI 锁", "Power rule or ACPI lock"),
                7 or 8 or 9 or 16 or 17 => ("仍持有设备、显存或驱动引用", "Device, surface or driver reference held"),
                10 => ("显示器保持活跃", "Monitor active"),
                11 => ("显卡音频控制器仍活跃", "GPU audio controller active"),
                13 or 14 => ("命令或驱动工作尚未完成", "Command buffer or driver work pending"),
                _ => ("驱动报告的其他阻塞", "Other driver hold")
            };
            yield return $"{(chinese ? cn : en)} ({(GcOff != 0 ? "GC-OFF" : "GC6")} 0x{1u << bit:X})";
        }
    }
}

internal enum GpuWakeOperation { RequestD0, PowerTransition, QueryNodePerformance }
internal sealed record GpuWakeHit(int Pid, string Name, string Path, string Device, GpuWakeOperation Operation, int Count, DateTimeOffset LastSeen);
internal sealed record GpuWakeCapture(GpuWakeHit[] Hits, bool PowerEnabled, bool AdapterMapped);

internal sealed class GpuWakeDiagnostics
{
    private readonly object _sync = new();
    private readonly List<GpuWakeHit> _hits = [];
    private readonly Queue<DateTimeOffset> _wakes = new();
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);
    private string? _target;
    private DevicePowerState _previous;
    private int _inactive;
    private DateTimeOffset _lastInactive, _lastScan;
    private CancellationTokenSource? _cancel;
    private Task? _scan;
    private string? _error;
    private GpuWakeCapture? _lastCapture;
    internal (GpuWakeHit[] Hits, bool Scanning, DateTimeOffset LastScan, string? Error, GpuWakeCapture? Capture) Status()
    {
        lock (_sync)
        {
            _hits.RemoveAll(h => DateTimeOffset.UtcNow - h.LastSeen >= Retention);
            return (_hits.OrderByDescending(h => h.LastSeen).ToArray(), _scan is { IsCompleted: false }, _lastScan, _error, _lastCapture);
        }
    }

    internal void Reset() { lock (_sync) Clear(); }

    private void Clear()
    {
        _cancel?.Cancel();
        _cancel = null;
        _scan = null;
        _target = _error = null;
        _lastCapture = null;
        _hits.Clear();
        _wakes.Clear();
        _previous = DevicePowerState.Unknown;
        _inactive = 0;
        _lastInactive = _lastScan = default;
    }

    internal void Observe(DiscreteGpuPresenceSnapshot? device, TemperatureSnapshot? sample)
    {
        lock (_sync)
        {
            var id = device?.MatchingDeviceIds.Count == 1 ? device.MatchingDeviceIds[0] : null;
            if (_target != id) { Clear(); _target = id; }
            if (id is null || device is null) return;
            var now = DateTimeOffset.UtcNow;
            while (_wakes.TryPeek(out var first) && now - first > TimeSpan.FromMinutes(1)) _wakes.Dequeue();
            if (device.PowerState == DevicePowerState.D0 && _previous is DevicePowerState.D1 or DevicePowerState.D2 or DevicePowerState.D3)
                _wakes.Enqueue(now);
            if (device.PowerState != DevicePowerState.Unknown) _previous = device.PowerState;
            if (sample?.DiscreteGpuState != DiscreteGpuActivityState.Inactive) { _inactive = 0; _lastInactive = default; return; }
            if (now - _lastInactive >= TimeSpan.FromSeconds(5)) { _inactive++; _lastInactive = now; }
            if (now - _lastScan >= Retention && (_wakes.Count >= 2 ||
                sample.GpuBlockers is { HasReason: true } reason && (_inactive >= 3 || reason.HasDriverQuery)))
                _ = ScanAsync(device);
        }
    }

    internal Task ScanAsync(DiscreteGpuPresenceSnapshot device)
    {
        lock (_sync)
        {
            if (device.MatchingDeviceIds.Count != 1 || device.MatchingDeviceIds[0] != _target) return Task.CompletedTask;
            if (_scan is { IsCompleted: false }) return _scan;
            var cts = new CancellationTokenSource();
            _cancel = cts;
            _lastScan = DateTimeOffset.UtcNow;
            _error = null;
            return _scan = Task.Run(() =>
            {
                try
                {
                    var capture = GpuWakeTrace.Capture(device, cts.Token);
                    lock (_sync)
                    {
                        if (_cancel != cts) return;
                        _lastCapture = capture;
                        var hits = capture.Hits;
                        _hits.RemoveAll(h => DateTimeOffset.UtcNow-h.LastSeen >= Retention ||
                            hits.Any(n => n.Pid == h.Pid && (n.Name != h.Name || n.Operation == h.Operation && n.Device == h.Device)));
                        _hits.AddRange(hits);
                    }
                }
                catch (Exception ex)
                {
                    lock (_sync) if (_cancel == cts) _error = ex.GetBaseException().Message;
                }
                finally
                {
                    lock (_sync) if (_cancel == cts) _cancel = null;
                    cts.Dispose();
                }
            });
        }
    }
}

internal static class GpuWakeTrace
{
    private static readonly Guid KernelPower = new("331C3B3A-2005-44C2-AC5E-77220C37D6B4");
    private static readonly Guid Dxg = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    internal static bool ParsePower(ReadOnlySpan<byte> data, int pointer, int version, out string id, out GpuWakeOperation operation)
    {
        id = "";
        operation = GpuWakeOperation.PowerTransition;
        int lengthOffset = 2 * pointer + 5;
        if (pointer is not (4 or 8) || data.Length < lengthOffset + 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[pointer..]) != 1 || data[pointer + 4] != 2) return false;
        int bytes = BinaryPrimitives.ReadUInt16LittleEndian(data[lengthOffset..]) * 2;
        int end = lengthOffset + 2 + bytes;
        if (bytes == 0 || end > data.Length) return false;
        if (version >= 1)
        {
            if (end == data.Length || data[end] != 0) return false;
            operation = GpuWakeOperation.RequestD0;
        }
        id = Encoding.Unicode.GetString(data.Slice(lengthOffset + 2, bytes)).TrimEnd('\0');
        return true;
    }

    private static ulong Pointer(ReadOnlySpan<byte> bytes, int size) => size == 8 ?
        BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    internal static bool TryMapAdapter(string gpu, int pointer, ReadOnlySpan<byte> bytes, out ulong handle)
    {
        handle = 0;
        if (pointer is not (4 or 8) || bytes.Length < pointer + 4) return false;
        uint configLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[pointer..]);
        if (configLength > 65536) return false;
        var vendorOffset = pointer + 4 + (int)configLength + 16;
        if (bytes.Length < vendorOffset + 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[vendorOffset..]) != 0x10de) return false;
        var deviceId = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(vendorOffset + 4)..]);
        if (!gpu.Contains($"DEV_{deviceId:X4}", StringComparison.OrdinalIgnoreCase)) return false;
        handle = Pointer(bytes, pointer);
        return handle != 0;
    }

    internal static GpuWakeCapture Capture(DiscreteGpuPresenceSnapshot device, CancellationToken token)
    {
        var gpu = device.MatchingDeviceIds.Single();
        var ids = new HashSet<string>(device.RelatedInstanceIds, StringComparer.OrdinalIgnoreCase) { gpu };
        var adapters = new HashSet<ulong>();
        var hits = new Dictionary<(int, string, GpuWakeOperation), GpuWakeHit>();
        using var session = new TraceEventSession("ThinkBookToolkit-GpuWake-" + Guid.NewGuid().ToString("N"), TraceEventSessionOptions.Create);
        using var ready = new ManualResetEventSlim();
        session.Source.AllEvents += data =>
        {
            var eventId = (int)data.ID;
            if (!(data.ProviderGuid == KernelPower && eventId == 7 || data.ProviderGuid == Dxg && eventId is 110 or 468)) return;
            var bytes = data.EventData();
            var ptr = data.PointerSize;
            if (ptr is not (4 or 8) || bytes.Length < ptr) return;
            if (data.ProviderGuid == Dxg && eventId == 110)
            {
                if (TryMapAdapter(gpu, ptr, bytes, out var handle))
                {
                    adapters.Add(handle);
                    ready.Set();
                }
                return;
            }
            var pid = data.ProcessID;
            if (pid <= 4 || pid == Environment.ProcessId) return;
            var id = gpu;
            var operation = GpuWakeOperation.QueryNodePerformance;
            if (data.ProviderGuid == KernelPower)
            {
                if (!ParsePower(bytes,ptr,data.Version,out id,out operation) || !ids.Contains(id)) return;
            }
            else if (!adapters.Contains(Pointer(bytes,ptr))) return;
            var key = (pid,id,operation);
            var now = new DateTimeOffset(data.TimeStamp);
            if (hits.TryGetValue(key,out var old))
            {
                if (operation != GpuWakeOperation.QueryNodePerformance || now-old.LastSeen >= TimeSpan.FromMilliseconds(500))
                    hits[key] = old with { Count=old.Count+1, LastSeen=now };
                return;
            }
            string name = $"PID {pid}", path = "";
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
                path = process.MainModule?.FileName ?? "";
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            hits[key] = new(pid,name,path,id,operation,1,now);
        };
        bool powerEnabled = false, dxgEnabled = false;
        try { session.EnableProvider(KernelPower,TraceEventLevel.Informational,0x8); powerEnabled = true; }
        catch (Exception ex) { ToolkitLog.Warning("GPU wake power provider: " + ex.Message); }
        try { session.EnableProvider(Dxg,TraceEventLevel.Verbose,0x201); dxgEnabled = true; }
        catch (Exception ex) when (powerEnabled) { ToolkitLog.Warning("GPU wake graphics provider: " + ex.Message); }
        var consume = Task.Factory.StartNew(session.Source.Process,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        try
        {
            if (dxgEnabled)
            {
                session.CaptureState(Dxg,0x201);
                ready.Wait(TimeSpan.FromMilliseconds(350),token);
                session.EnableProvider(Dxg,TraceEventLevel.Verbose,0x200);
            }
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(8));
        }
        finally { session.Stop(); consume.GetAwaiter().GetResult(); }
        return new(hits.Values.ToArray(), powerEnabled, adapters.Count > 0);
    }
}
