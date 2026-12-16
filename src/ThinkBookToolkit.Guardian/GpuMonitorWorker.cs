using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using NvAPIWrapper;
using NvAPIWrapper.Display;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.Exceptions;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;
using NvAPIWrapper.Native.Interfaces.GPU;

namespace ThinkBookToolkit.Guardian;

internal sealed record GpuMonitorSnapshot(
    string Name,
    double? LoadPercent,
    double? MemoryLoadPercent,
    double? CoreClockMhz,
    double? MemoryClockMhz,
    double? CoreTemperatureC,
    double? HotSpotTemperatureC,
    double? MemoryTemperatureC,
    IReadOnlyList<double> MemoryChipTemperaturesC,
    double? PowerW,
    string CoreTemperatureSensor,
    string MemoryTemperatureSensor,
    DiscreteGpuActivityState DiscreteGpuState,
    string PerformanceState, GpuSleepBlockers? Blockers = null)
{
    internal string PowerSensor { get; init; } = "not found";
}

internal static class GpuMonitorWorker
{
    internal const string ReadPoweredEjectCommand = "READ_POWERED_EJECT";
    internal const string ReadCommand = "READ";
    internal const string ReadQuiescingCommand = "READ_QUIESCING";
    internal const string ReadNonNvidiaCommand = "READ_NON_NVIDIA";
    internal const string ReadNonNvidiaFallbackCommand =
        "READ_NON_NVIDIA_FALLBACK";
    internal const string ListApplicationsCommand = "LIST_APPLICATIONS";
    internal const string KillApplicationsCommand = "KILL_APPLICATIONS";
    internal const string ApplyOverclockCommand = "APPLY_OVERCLOCK:";
    internal const string ResetOverclockCommand = "RESET_OVERCLOCK";
    internal const string ReleasePStateCommand = "RELEASE_PSTATE";
    internal const string ReadOverclockRangesCommand = "READ_OVERCLOCK_RANGES";

    public static int Run(string pipeName)
    {
        using var log = new GuardianLog(
            ToolkitStoragePaths.Logs, "gpu-worker", CurveProfileStore.SettingsPath);
        using var deviceNotifications = new GraphicsDeviceNodes();
        Computer? computer = null;
        GuardianNvidiaTelemetryReader? privateTelemetry = null;
        GuardianNvidiaStateReader? stateReader = null;
        try
        {
            if (string.IsNullOrWhiteSpace(pipeName) ||
                !string.Equals(pipeName, Path.GetFileName(pipeName), StringComparison.Ordinal))
            {
                throw new ArgumentException("A valid GPU monitor pipe name is required.");
            }
            using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.None);
            pipe.Connect(5000);
            using var input = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, true);
            using var output = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true)
            {
                AutoFlush = true
            };
            log.Info($"Isolated GPU monitor started (PID {Environment.ProcessId}).");
            var hardwareFailures = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
            var selectedGpuName = string.Empty;
            string? command;
            while ((command = input.ReadLine()) is not null)
            {
                if (string.Equals(command, "EXIT", StringComparison.OrdinalIgnoreCase))
                    return 0;
                if (string.Equals(command, "RESTART", StringComparison.OrdinalIgnoreCase))
                {
                    if (computer is not null)
                        CloseComputer(computer);
                    stateReader?.Dispose();
                    computer = null;
                    privateTelemetry = null;
                    stateReader = null;
                    output.WriteLine("OK");
                    continue;
                }
                if (string.Equals(
                        command,
                        ListApplicationsCommand,
                        StringComparison.OrdinalIgnoreCase))
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(
                        stateReader.QueryApplications()));
                    continue;
                }
                if (string.Equals(
                        command,
                        KillApplicationsCommand,
                        StringComparison.OrdinalIgnoreCase))
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(
                        stateReader.KillApplications()));
                    continue;
                }
                if (command == ReleasePStateCommand)
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(stateReader.ReleasePState()));
                    continue;
                }
                if (command == ReadOverclockRangesCommand)
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(stateReader.ReadOverclockRanges()));
                    continue;
                }
                if (command.StartsWith(
                        ApplyOverclockCommand,
                        StringComparison.OrdinalIgnoreCase))
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(
                        ApplyOverclock(command, stateReader) with { PStateLockMayBeActive = stateReader.OwnsPStateLock }));
                    continue;
                }
                if (string.Equals(
                        command,
                        ResetOverclockCommand,
                        StringComparison.OrdinalIgnoreCase))
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    output.WriteLine(JsonSerializer.Serialize(
                        stateReader.ApplyOverclock(
                            new GpuOverclockSettings(), reset: true)));
                    continue;
                }
                var integratedOnly = string.Equals(
                    command,
                    ReadNonNvidiaCommand,
                    StringComparison.OrdinalIgnoreCase);
                var nonNvidiaFallback = integratedOnly || string.Equals(
                    command,
                    ReadNonNvidiaFallbackCommand,
                    StringComparison.OrdinalIgnoreCase);
                var poweredEject = command == ReadPoweredEjectCommand;
                var quiescing = poweredEject || string.Equals(
                    command,
                    ReadQuiescingCommand,
                    StringComparison.OrdinalIgnoreCase);
                if (!nonNvidiaFallback && !quiescing &&
                    !string.Equals(command, ReadCommand, StringComparison.OrdinalIgnoreCase))
                {
                    output.WriteLine("null");
                    continue;
                }

                GpuMonitorSnapshot? snapshot;
                if (nonNvidiaFallback)
                {
                    var activity = integratedOnly
                        ? NvidiaActivitySnapshot.Off
                        : new NvidiaActivitySnapshot(
                            string.Empty,
                            DiscreteGpuActivityState.Unknown,
                            string.Empty);
                    computer ??= OpenComputer();
                    snapshot = Read(
                        computer,
                        null,
                        log,
                        hardwareFailures,
                        nonNvidiaFallback: true,
                        activity) ??
                        StateOnlySnapshot(activity);
                }
                else
                {
                    stateReader ??= new GuardianNvidiaStateReader(log);
                    var activity = stateReader.Read(
                        includeDisplayActivity: poweredEject || !quiescing);
                    var canReadNvidiaTelemetry =
                        activity.State == DiscreteGpuActivityState.Active ||
                        !quiescing &&
                        activity.State == DiscreteGpuActivityState.Unknown;
                    if (canReadNvidiaTelemetry)
                    {
                        computer ??= OpenComputer();
                        privateTelemetry ??=
                            GuardianNvidiaTelemetryReader.TryCreate();
                        snapshot = Read(
                            computer,
                            privateTelemetry,
                            log,
                            hardwareFailures,
                            nonNvidiaFallback: false,
                            activity);
                    }
                    else
                    {
                        // When Windows still reports D0, retain only the state
                        // reader. Idle adapters must not keep LHM sensors open.
                        if (poweredEject && computer is not null)
                        {
                            CloseComputer(computer);
                            computer = null;
                            privateTelemetry = null;
                        }
                        snapshot = StateOnlySnapshot(activity);
                    }
                }
                var nextGpuName = snapshot?.Name ?? string.Empty;
                if (!string.Equals(
                        selectedGpuName,
                        nextGpuName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    log.Info(string.IsNullOrWhiteSpace(nextGpuName)
                        ? "No usable GPU telemetry source is currently available."
                        : $"GPU telemetry source changed to {nextGpuName}. Core temperature sensor: {snapshot?.CoreTemperatureSensor}; power sensor: {snapshot?.PowerSensor}.");
                    selectedGpuName = nextGpuName;
                }
                output.WriteLine(JsonSerializer.Serialize(snapshot));
            }
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("GPU monitor worker failed.", ex);
            return 1;
        }
        finally
        {
            if (computer is not null)
                CloseComputer(computer);
            stateReader?.Dispose();
        }
    }

    private static GpuWorkerCommandResponse ApplyOverclock(
        string command,
        GuardianNvidiaStateReader stateReader)
    {
        try
        {
            var encoded = command[ApplyOverclockCommand.Length..];
            var json = Encoding.UTF8.GetString(
                Convert.FromBase64String(encoded));
            var settings = JsonSerializer.Deserialize<GpuOverclockSettings>(
                json);
            return settings is null
                ? GpuWorkerCommandResponse.Failure(
                    "GPU overclock settings could not be decoded.")
                : stateReader.ApplyOverclock(settings);
        }
        catch (Exception ex)
        {
            return GpuWorkerCommandResponse.Failure(ex.Message);
        }
    }

    private static Computer OpenComputer()
    {
        // LibreHardwareMonitor discovers Intel integrated graphics through
        // the Intel CPU group. IsCpuEnabled must therefore remain enabled in
        // this isolated process even though only GPU hardware is sampled.
        var computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true
        };
        computer.Open();
        return computer;
    }

    private static void CloseComputer(Computer computer)
    {
        try
        {
            computer.Close();
        }
        catch
        {
        }
    }

    private static GpuMonitorSnapshot? Read(
        Computer computer,
        GuardianNvidiaTelemetryReader? privateTelemetry,
        GuardianLog log,
        HashSet<string> hardwareFailures,
        bool nonNvidiaFallback,
        NvidiaActivitySnapshot activity)
    {
        var candidates = new List<GpuReading>();
        foreach (var hardware in computer.Hardware.Where(item =>
                     IsGpu(item.HardwareType) &&
                     (!nonNvidiaFallback ||
                      item.HardwareType != HardwareType.GpuNvidia)))
        {
            try
            {
                hardware.Update();
                var sensors = new List<SensorReading>();
                CollectSensors(hardware, hardware.Name, sensors);
                candidates.Add(new GpuReading(
                    hardware.Name,
                    hardware.HardwareType,
                    sensors));
                hardwareFailures.Remove(hardware.Name);
            }
            catch (Exception ex)
            {
                if (hardwareFailures.Add(hardware.Name))
                {
                    log.Error(
                        $"GPU telemetry update failed for {hardware.Name}; other adapters will still be considered.",
                        ex);
                }
            }
        }

        var usableCandidates = candidates
            .Where(HasUsefulTelemetry)
            .ToArray();
        IEnumerable<GpuReading> selectableCandidates = usableCandidates.Length > 0
                ? usableCandidates
                : candidates;
        var gpu = selectableCandidates
            .OrderBy(item => Preference(item.Type))
            .ThenByDescending(TelemetryScore)
            .FirstOrDefault();
        if (gpu is null)
            return null;

        var coreTemperature = PickTemperature(
            gpu.Sensors,
            ["gpu core", "core"],
            fallbackToAny: true);
        var memoryTemperature = PickTemperature(
            gpu.Sensors,
            ["gpu memory junction", "memory junction", "gpu memory", "vram"]);
        var lhmHotSpot = PickTemperature(
            gpu.Sensors,
            ["gpu hot spot", "hot spot", "hotspot"]);
        var privateValues = gpu.Type == HardwareType.GpuNvidia
            ? privateTelemetry?.Read(gpu.Name) ?? NvidiaPrivateSnapshot.Empty
            : NvidiaPrivateSnapshot.Empty;
        // LHM's NVIDIA "GPU Memory Controller" load is controller activity,
        // not allocated VRAM utilization. Prefer used/total dedicated-memory
        // data and retain the load sensor only as a last-resort fallback for
        // adapters that do not expose allocation counters.
        var memoryLoad = CalculateMemoryLoad(gpu.Sensors) ?? PickValue(
            gpu.Sensors,
            SensorType.Load,
            ["gpu memory", "memory"]);

        var power = PickPower(gpu.Sensors);
        return new GpuMonitorSnapshot(
            gpu.Name,
            PickValue(gpu.Sensors, SensorType.Load, ["gpu core", "core"]) ??
                gpu.Sensors
                    .Where(sensor => sensor.Type == SensorType.Load)
                    .Where(sensor => !ContainsAny(sensor, ["memory", "video engine", "bus"]))
                    .Select(sensor => (double?)sensor.Value)
                    .FirstOrDefault(),
            memoryLoad,
            PickValue(gpu.Sensors, SensorType.Clock, ["gpu core", "core"]),
            PickValue(gpu.Sensors, SensorType.Clock, ["gpu memory", "memory"]),
            coreTemperature.Sensor?.Value,
            privateValues.HotSpotTemperatureC ?? lhmHotSpot.Sensor?.Value,
            memoryTemperature.Sensor?.Value,
            privateValues.MemoryChipTemperaturesC,
            power?.Value,
            coreTemperature.Name,
            memoryTemperature.Name,
            activity.State,
            activity.PerformanceState, activity.Blockers) { PowerSensor = power?.Name ?? "not found" };
    }

    private static GpuMonitorSnapshot StateOnlySnapshot(
        NvidiaActivitySnapshot activity) =>
        new(
            activity.Name,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            [],
            null,
            "not found",
            "not found",
            activity.State,
            activity.PerformanceState, activity.Blockers);

    private static void CollectSensors(
        IHardware hardware,
        string path,
        List<SensorReading> sensors)
    {
        foreach (var sensor in hardware.Sensors)
        {
            if (sensor.Value is not { } value)
                continue;
            sensors.Add(new SensorReading(
                sensor.Name,
                hardware.Name,
                path + "/" + sensor.Name,
                sensor.SensorType,
                value));
        }
        foreach (var child in hardware.SubHardware)
        {
            child.Update();
            CollectSensors(child, path + "/" + child.Name, sensors);
        }
    }

    private static (SensorReading? Sensor, string Name) PickTemperature(
        IEnumerable<SensorReading> sensors,
        string[] patterns,
        bool fallbackToAny = false)
    {
        var candidates = sensors
            .Where(sensor => sensor.Type == SensorType.Temperature)
            .Where(sensor => sensor.Value is > -40 and < 160)
            .ToArray();
        var selected = candidates
            .Where(sensor => ContainsAny(sensor, patterns))
            .OrderByDescending(sensor => sensor.Value)
            .FirstOrDefault();
        if (selected is null && fallbackToAny)
            selected = candidates.OrderByDescending(sensor => sensor.Value).FirstOrDefault();
        return selected is null
            ? (null, "not found")
            : (selected, selected.Identifier);
    }

    private static double? PickValue(
        IEnumerable<SensorReading> sensors,
        SensorType type,
        string[] patterns) => sensors
            .Where(sensor => sensor.Type == type)
            .Where(sensor => ContainsAny(sensor, patterns))
            .OrderBy(sensor => PatternIndex(sensor, patterns))
            .Select(sensor => (double?)sensor.Value)
            .FirstOrDefault();

    private static SensorReading? PickPower(IEnumerable<SensorReading> sensors)
    {
        var power = sensors.Where(sensor => sensor.Type == SensorType.Power).ToArray();
        return power
            .Where(sensor => ContainsAny(
                sensor,
                ["gpu power", "gpu package", "package", "total board", "board power"]))
            .OrderByDescending(sensor => sensor.Value)
            .FirstOrDefault() ??
            power.OrderByDescending(sensor => sensor.Value).FirstOrDefault();
    }

    private static double? CalculateMemoryLoad(IReadOnlyList<SensorReading> sensors)
    {
        var used = sensors.FirstOrDefault(sensor =>
            sensor.Type is SensorType.Data or SensorType.SmallData &&
            ContainsAny(sensor, ["memory used", "dedicated memory used"]));
        var total = sensors.FirstOrDefault(sensor =>
            sensor.Type is SensorType.Data or SensorType.SmallData &&
            ContainsAny(sensor, ["memory total", "dedicated memory total"]));
        return CalculateDedicatedMemoryLoad(used?.Value, total?.Value);
    }

    internal static double? CalculateDedicatedMemoryLoad(
        double? used,
        double? total) => used.HasValue && total is > 0
        ? Math.Clamp(used.Value * 100 / total.Value, 0, 100)
        : null;

    private static int PatternIndex(SensorReading sensor, string[] patterns)
    {
        for (var index = 0; index < patterns.Length; index++)
        {
            if (ContainsAny(sensor, [patterns[index]]))
                return index;
        }
        return patterns.Length;
    }

    private static bool ContainsAny(SensorReading sensor, string[] patterns)
    {
        var text = sensor.Name + " " + sensor.HardwareName + " " + sensor.Identifier;
        return patterns.Any(pattern =>
            text.Contains(pattern, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGpu(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    private static int Preference(HardwareType type) => type switch
    {
        HardwareType.GpuNvidia => 0,
        HardwareType.GpuAmd => 1,
        _ => 2
    };

    private static bool HasUsefulTelemetry(GpuReading gpu) =>
        TelemetryScore(gpu) > 0;

    private static int TelemetryScore(GpuReading gpu) => gpu.Sensors.Count(sensor =>
        sensor.Type switch
        {
            SensorType.Temperature => sensor.Value is > -40 and < 160,
            SensorType.Load => sensor.Value is >= 0 and <= 100,
            SensorType.Clock => sensor.Value is > 0 and < 20000,
            SensorType.Power => sensor.Value is >= 0 and < 2000,
            _ => false
        });

    private sealed record GpuReading(
        string Name,
        HardwareType Type,
        IReadOnlyList<SensorReading> Sensors);

    private sealed record SensorReading(
        string Name,
        string HardwareName,
        string Identifier,
        SensorType Type,
        double Value);
}

internal sealed record NvidiaActivitySnapshot(
    string Name,
    DiscreteGpuActivityState State,
    string PerformanceState, GpuSleepBlockers? Blockers = null)
{
    public static NvidiaActivitySnapshot Off { get; } =
        new(string.Empty, DiscreteGpuActivityState.Off, string.Empty);
}

internal sealed class GuardianNvidiaStateReader : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly string[] ExcludedApplications =
        ["dwm.exe", "explorer.exe"];
    private readonly GuardianLog _log;
    private PhysicalGPU? _gpu;
    private PhysicalGPU? _pStateOwner;
    internal bool OwnsPStateLock => _pStateOwner is not null;
    private string _gpuName = string.Empty;
    private DateTimeOffset _nextRefresh;
    private bool? _lastIncludeDisplayActivity;
    private NvidiaActivitySnapshot _last =
        new(string.Empty, DiscreteGpuActivityState.Unknown, string.Empty);

    public GuardianNvidiaStateReader(GuardianLog log)
    {
        _log = log;
    }

    public NvidiaActivitySnapshot Read(bool includeDisplayActivity)
    {
        if (_lastIncludeDisplayActivity == includeDisplayActivity &&
            DateTimeOffset.UtcNow < _nextRefresh)
        {
            return _last;
        }

        _lastIncludeDisplayActivity = includeDisplayActivity;
        _nextRefresh = DateTimeOffset.UtcNow + RefreshInterval;
        var next = ReadCore(includeDisplayActivity);
        if (ShouldLogActivityTransition(_last, next))
        {
            _log.Info(
                $"Discrete GPU state changed from {_last.State} " +
                $"to {next.State}.");
        }
        _last = next;
        return next;
    }

    internal static bool ShouldLogActivityTransition(
        NvidiaActivitySnapshot previous,
        NvidiaActivitySnapshot next) =>
        previous.State != next.State;

    private NvidiaActivitySnapshot ReadCore(bool includeDisplayActivity)
    {
        try
        {
            _gpu ??= FindLaptopGpu();
            if (_gpu is null)
                return new(string.Empty, DiscreteGpuActivityState.NotPresent, string.Empty);

            if (string.IsNullOrWhiteSpace(_gpuName))
                _gpuName = _gpu.FullName ?? string.Empty;
            var name = _gpuName;
            GpuSleepBlockers? blockers = null;
            // RTD3/GC6 is powered off, not simply an idle GPU with no apps.
            try
            {
                var info = _gpu.GetCoprocInfo();
                blockers = new(info.NotEnterGCOFFReason, info.NotEnterGC6Reason, info.IsPipelineActive,
                    info.IsGc6Enabled || info.IsRtd3Enabled || info.GcOffVersion != 0);
                if (info.PowerState is CoprocPowerState.Gc6 or CoprocPowerState.GcOff)
                    return new(name, DiscreteGpuActivityState.Off, string.Empty);
            }
            catch (NVIDIAApiException ex) when (!MeansPoweredOff(ex))
            {
                // Older drivers may not expose coprocessor information.
            }
            catch (NotSupportedException) { }
            var performanceState = ReadPerformanceState(_gpu, out var off);
            if (off)
            {
                return new NvidiaActivitySnapshot(
                    name,
                    DiscreteGpuActivityState.Off,
                    string.Empty);
            }

            var applications = GPUApi.QueryActiveApps(_gpu.Handle);
            var active = applications.Any(application =>
                application.ProcessId != Environment.ProcessId &&
                !ExcludedApplications.Contains(
                    application.ProcessName,
                    StringComparer.OrdinalIgnoreCase));
            if (!active && includeDisplayActivity && HasConnectedDisplay(_gpu))
            {
                active = true;
                blockers = (blockers ?? new GpuSleepBlockers(0, 0, false, null)) with { DrivesDisplay = true };
            }
            return new NvidiaActivitySnapshot(
                name,
                active
                    ? DiscreteGpuActivityState.Active
                    : DiscreteGpuActivityState.Inactive,
                performanceState, blockers);
        }
        catch (NVIDIAApiException ex) when (MeansPoweredOff(ex))
        {
            return new NvidiaActivitySnapshot(
                _gpuName,
                DiscreteGpuActivityState.Off,
                string.Empty);
        }
        catch (NVIDIAApiException ex)
        {
            _log.Error(
                $"NVAPI discrete GPU state query failed ({(int)ex.Status}).",
                ex);
            _gpu = null;
            return new NvidiaActivitySnapshot(
                _last.Name,
                DiscreteGpuActivityState.Unknown,
                string.Empty);
        }
        catch (Exception ex)
        {
            _log.Error("Discrete GPU state query failed.", ex);
            _gpu = null;
            return new NvidiaActivitySnapshot(
                _last.Name,
                DiscreteGpuActivityState.Unknown,
                string.Empty);
        }
    }

    public GpuWorkerCommandResponse QueryApplications(bool includeSystemClients = true)
    {
        try
        {
            _gpu ??= FindLaptopGpu();
            if (_gpu is null)
                return GpuWorkerCommandResponse.Failure(
                    "The discrete GPU is unavailable.");

            var applications = new List<DiscreteGpuApplication>();
            foreach (var application in GPUApi.QueryActiveApps(_gpu.Handle))
            {
                if (application.ProcessId == Environment.ProcessId || !includeSystemClients && (
                    ExcludedApplications.Contains(
                        application.ProcessName,
                        StringComparer.OrdinalIgnoreCase) ||
                    IsToolkitProcessName(application.ProcessName)))
                {
                    continue;
                }

                try
                {
                    using var process = Process.GetProcessById(
                        application.ProcessId);
                    var name = string.IsNullOrWhiteSpace(
                            application.ProcessName)
                        ? process.ProcessName
                        : application.ProcessName;
                    var path = string.Empty;
                    try
                    {
                        path = process.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                    }
                    applications.Add(new DiscreteGpuApplication(
                        process.Id,
                        name,
                        path));
                }
                catch (ArgumentException)
                {
                }
            }

            return GpuWorkerCommandResponse.Ok(applications
                .DistinctBy(item => item.ProcessId)
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.ProcessId)
                .ToArray());
        }
        catch (Exception ex)
        {
            _log.Error("Discrete GPU application query failed.", ex);
            return GpuWorkerCommandResponse.Failure(ex.Message);
        }
    }

    public GpuWorkerCommandResponse KillApplications()
    {
        var query = QueryApplications(includeSystemClients: false);
        if (!query.Success)
            return query;

        var killed = 0;
        var failures = new List<string>();
        foreach (var application in query.Applications)
        {
            try
            {
                using var process = Process.GetProcessById(
                    application.ProcessId);
                if (process.Id == Environment.ProcessId ||
                    IsToolkitProcessName(process.ProcessName))
                {
                    continue;
                }
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(3000))
                {
                    failures.Add($"{application.Name} ({application.ProcessId}) did not exit in time");
                    continue;
                }
                killed++;
            }
            catch (ArgumentException)
            {
                // The process already exited between enumeration and kill.
                killed++;
            }
            catch (Exception ex)
            {
                failures.Add(
                    $"{application.Name} ({application.ProcessId}): {ex.Message}");
            }
        }

        _nextRefresh = DateTimeOffset.MinValue;
        return failures.Count == 0
            ? GpuWorkerCommandResponse.Ok(affectedProcesses: killed)
            : new GpuWorkerCommandResponse(
                false,
                string.Join(Environment.NewLine, failures),
                [],
                killed);
    }

    public GpuWorkerCommandResponse ReadOverclockRanges()
    {
        try
        {
            _gpu ??= FindLaptopGpu();
            if (_gpu is null) return GpuWorkerCommandResponse.Failure("The discrete GPU is unavailable.");
            return GpuWorkerCommandResponse.Ok() with
            {
                OverclockRanges = GuardianNvidiaOverclockController.ReadRanges(_gpu)
            };
        }
        catch (Exception ex)
        {
            _log.Error("GPU overclock range query failed.", ex);
            return GpuWorkerCommandResponse.Failure(ex.Message);
        }
    }

    public GpuWorkerCommandResponse ApplyOverclock(
        GpuOverclockSettings settings, bool reset = false)
    {
        if (!GpuOverclockPolicy.TryValidate(settings, out var error))
            return GpuWorkerCommandResponse.Failure(error);
        try
        {
            _gpu ??= FindLaptopGpu();
            if (_gpu is null)
                return GpuWorkerCommandResponse.Failure(
                    "The discrete GPU is unavailable.");
            var level = settings.PStateLockEnabled ? GpuPStateLevel.Find(settings.PStateLockLevel) : null;
            var frequency = level is null || level.IsDynamic ? 0 : NvidiaPStateControl.ReadFrequency(_gpu, level);
            GuardianNvidiaOverclockController.Apply(_gpu, settings, reset);
            if (level?.IsDynamic == true) return ReleasePState();
            if (level is not null)
            {
                _pStateOwner = _gpu;
                try { NvidiaPStateControl.Apply(_gpu, level, frequency); }
                catch
                {
                    // An NVAPI operation may have succeeded before a later write failed.
                    var recovery = ReleasePState();
                    if (!recovery.Success) _log.Error("P-State recovery failed: " + recovery.Error);
                    throw;
                }
            }
            return GpuWorkerCommandResponse.Ok();
        }
        catch (Exception ex)
        {
            _log.Error("Discrete GPU overclock apply failed.", ex);
            return GpuWorkerCommandResponse.Failure(ex.Message);
        }
    }

    private static PhysicalGPU? FindLaptopGpu()
    {
        NVIDIA.Initialize();
        return PhysicalGPU.GetPhysicalGPUs()
            .FirstOrDefault(gpu => gpu.SystemType == SystemType.Laptop) ??
            PhysicalGPU.GetPhysicalGPUs().FirstOrDefault();
    }

    private static bool IsToolkitProcessName(string? name)
    {
        var normalized = Path.GetFileNameWithoutExtension(name ?? string.Empty);
        return normalized.StartsWith("ThinkBookToolkit.GpuWorker", StringComparison.OrdinalIgnoreCase) || string.Equals(
            normalized,
            "ThinkBookToolkit",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadPerformanceState(
        PhysicalGPU gpu,
        out bool poweredOff)
    {
        poweredOff = false;
        try
        {
            var value = gpu.PerformanceStatesInfo
                .CurrentPerformanceState
                .StateId
                .ToString();
            var separator = value.IndexOf('_');
            return separator > 0 ? value[..separator] : value;
        }
        catch (NVIDIAApiException ex) when (MeansPoweredOff(ex))
        {
            poweredOff = true;
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool HasConnectedDisplay(PhysicalGPU gpu)
    {
        try
        {
            return Display.GetDisplays().Any(display =>
                display.PhysicalGPUs.Any(candidate =>
                    candidate.GPUId == gpu.GPUId));
        }
        catch
        {
            return false;
        }
    }

    private static bool MeansPoweredOff(NVIDIAApiException exception)
    {
        var value = (int)exception.Status;
        return value is -105 or -220 or -10 or -8 or -6 or -2 ||
               value == -156;
    }

    internal GpuWorkerCommandResponse ReleasePState()
    {
        try
        {
            var gpu = _pStateOwner ?? _gpu ?? FindLaptopGpu();
            if (gpu is null) return GpuWorkerCommandResponse.Failure("Discrete GPU unavailable for P-State reset.");
            NvidiaPStateControl.Reset(gpu);
            _pStateOwner = null;
            return GpuWorkerCommandResponse.Ok();
        }
        catch (Exception ex)
        {
            _log.Error("Could not restore dynamic P-State.", ex);
            return GpuWorkerCommandResponse.Failure(ex.GetBaseException().Message);
        }
    }

    public void Dispose()
    {
        if (_pStateOwner is not null) ReleasePState();
        _gpu = null;
        try
        {
            NVIDIA.Unload();
        }
        catch
        {
        }
    }
}

internal static class NvidiaPStateControl
{
    internal static uint ReadFrequency(PhysicalGPU gpu, GpuPStateLevel level)
    {
        var states = GPUApi.GetPerformanceStates20(gpu.Handle);
        return FrequencyFor(states.Clocks, level) ??
            throw new InvalidOperationException($"Driver does not report {level.Name} on this GPU.");
    }

    internal static string[] SupportedLevels(IReadOnlyDictionary<PerformanceStateId, IPerformanceStates20ClockEntry[]> clocks) =>
        GpuPStateLevel.Choices.Where(level => level.IsDynamic || FrequencyFor(clocks, level).HasValue).Select(level => level.Name).ToArray();

    internal static uint? FrequencyFor(IReadOnlyDictionary<PerformanceStateId, IPerformanceStates20ClockEntry[]> states,
        GpuPStateLevel level)
    {
        if (!states.TryGetValue((PerformanceStateId)level.State, out var clocks)) return null;
        if (level.StateOnly) return 0; // Driver reports this P-State; no frequency endpoint is needed.
        var clock = clocks.FirstOrDefault(entry => entry.DomainId == PublicClockDomain.Graphics);
        if (clock is null) return null;
        if (level.RatedTdp) return 0; // LLT offers rated TDP only when the GPU reports P0.
        // NvAPIWrapper exposes both arms of the native union. Only ClockType
        // tells us which arm is valid (a non-null FrequencyRange is insufficient).
        var frequency = clock.ClockType switch
        {
            PerformanceStates20ClockType.Single => clock.SingleFrequency.FrequencyInkHz,
            PerformanceStates20ClockType.Range when level.Minimum => clock.FrequencyRange.MinimumFrequencyInkHz,
            PerformanceStates20ClockType.Range => clock.FrequencyRange.MaximumFrequencyInkHz,
            _ => 0u
        };
        return frequency == 0 ? null : frequency;
    }

    internal static void Apply(PhysicalGPU gpu, GpuPStateLevel level, uint frequency) =>
        Apply(level, frequency, value => GPUApi.SetClockBoostLock(gpu.Handle, value),
            value => GPUApi.SetRatedTdpControl(gpu.Handle, value));

    internal static void Apply(GpuPStateLevel level, uint frequency, Action<PrivateClockBoostLockV2> setClock,
        Action<PrivateRatedTdpControlV1> setRatedTdp)
    {
        if (level.RatedTdp)
        {
            setClock(PrivateClockBoostLockV2.CreateDynamicReset());
            setRatedTdp(PrivateRatedTdpControlV1.EnableRatedTdp());
            return;
        }
        if (!level.StateOnly && frequency == 0) throw new ArgumentOutOfRangeException(nameof(frequency));
        setRatedTdp(PrivateRatedTdpControlV1.ClearRatedTdp());
        var state = (PerformanceStateId)level.State;
        setClock(level.StateOnly ? PrivateClockBoostLockV2.CreatePStateLock(state)
            : PrivateClockBoostLockV2.CreatePStateAndFrequencyLock(state, frequency));
    }

    internal static void Reset(PhysicalGPU gpu)
    {
        var errors = new List<string>();
        void Attempt(string operation, Action action)
        {
            try { action(); }
            catch (Exception ex) { errors.Add(operation + ": " + ex.GetBaseException().Message); }
        }
        Attempt("Clear rated TDP", () => GPUApi.SetRatedTdpControl(gpu.Handle, PrivateRatedTdpControlV1.ClearRatedTdp()));
        Attempt("Release clock lock", () => GPUApi.SetClockBoostLock(gpu.Handle, PrivateClockBoostLockV2.CreateDynamicReset()));
        // Older drivers may omit this supplementary request. Clearing the two
        // locks above is still mandatory and either failure is reported.
        try { GPUApi.EnableDynamicPStates(gpu.Handle); }
        catch (NVIDIANotSupportedException) { }
        catch (NVIDIAApiException ex) when (ex.Status is NvAPIWrapper.Native.General.Status.NotSupported
            or NvAPIWrapper.Native.General.Status.NoImplementation) { }
        catch (Exception ex) { errors.Add("Restore dynamic P-States: " + ex.GetBaseException().Message); }
        if (errors.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
    }
}

internal static class GuardianNvidiaOverclockController
{
    internal static GpuOverclockRanges ReadRanges(PhysicalGPU gpu)
    {
        var states = GPUApi.GetPerformanceStates20(gpu.Handle);
        var statesById = states.Clocks;
        var offsets = statesById.TryGetValue(PerformanceStateId.P0_3DPerformance, out var clocks)
            ? RangesFromClocks(clocks) : new GpuOverclockRanges(null, null);
        return offsets with { PStateLevels = NvidiaPStateControl.SupportedLevels(statesById) };
    }

    internal static GpuOverclockRanges RangesFromClocks(IReadOnlyList<IPerformanceStates20ClockEntry> clocks)
    {
        GpuClockOffsetRange? Range(PublicClockDomain domain)
        {
            var entries = clocks.Where(c => c.DomainId == domain).ToArray();
            if (entries.Length != 1) return null;
            var entry = entries[0];
            var delta = entry.FrequencyDeltaInkHz.DeltaRange;
            return GpuClockOffsetRange.FromKhz(delta.Minimum, delta.Maximum, entry.IsEditable);
        }
        return new(Range(PublicClockDomain.Graphics), Range(PublicClockDomain.Memory));
    }

    public static void Apply(
        PhysicalGPU gpu,
        GpuOverclockSettings settings, bool reset = false)
    {
        if (reset && !GpuOverclockPolicy.IsDefault(settings))
            throw new ArgumentException("Only zero offsets and cleared clock locks can use the reset path.");
        // Re-read immediately before any write. Never reuse bounds from an
        // earlier driver session or clamp a stored overclock silently.
        if (!reset && (settings.CoreFrequencyOffsetEnabled || settings.MemoryFrequencyOffsetEnabled) &&
            !GpuOverclockPolicy.TryValidateOffsets(settings, ReadRanges(gpu), out var error))
            throw new ArgumentOutOfRangeException(nameof(settings), error);
        var clockEntries = new List<PerformanceStates20ClockEntryV1>();
        if (settings.CoreFrequencyOffsetEnabled)
        {
            clockEntries.Add(new PerformanceStates20ClockEntryV1(
                PublicClockDomain.Graphics,
                new PerformanceStates20ParameterDelta(
                    checked(settings.CoreFrequencyOffsetMhz * 1000))));
        }
        if (settings.MemoryFrequencyOffsetEnabled)
        {
            clockEntries.Add(new PerformanceStates20ClockEntryV1(
                PublicClockDomain.Memory,
                new PerformanceStates20ParameterDelta(
                    checked(settings.MemoryFrequencyOffsetMhz * 1000))));
        }
        if (clockEntries.Count > 0)
        {
            var performanceState = new[]
            {
                new PerformanceStates20InfoV1.PerformanceState20(
                    PerformanceStateId.P0_3DPerformance,
                    clockEntries.ToArray(),
                    [])
            };
            GPUApi.SetPerformanceStates20(
                gpu.Handle,
                new PerformanceStates20InfoV1(
                    performanceState,
                    (uint)clockEntries.Count,
                    0));
        }

        NvidiaLockedClockApi.Apply(
            gpu.BusInformation.BusId,
            gpu.BusInformation.BusSlot,
            settings.CoreFrequencyLimitEnabled,
            settings.MinimumCoreFrequencyMhz,
            settings.MaximumCoreFrequencyMhz,
            settings.MemoryFrequencyLimitEnabled,
            settings.MinimumMemoryFrequencyMhz,
            settings.MaximumMemoryFrequencyMhz);
    }
}

internal static class NvidiaLockedClockApi
{
    private const int Success = 0;
    private const int NotSupported = 3;

    public static void Apply(
        int busId,
        int busSlot,
        bool applyCore,
        int? minimumCoreMhz,
        int? maximumCoreMhz,
        bool applyMemory,
        uint? minimumMemoryMhz,
        uint? maximumMemoryMhz)
    {
        if (!applyCore && !applyMemory)
            return;

        WithDevice(
            busId,
            busSlot,
            device =>
            {
                if (applyMemory && minimumMemoryMhz.HasValue &&
                    maximumMemoryMhz.HasValue)
                {
                    Check(
                        SetMemoryLockedClocks(
                            device,
                            minimumMemoryMhz.Value,
                            maximumMemoryMhz.Value),
                        "lock memory clocks");
                }
                else if (applyMemory)
                {
                    CheckOptionalReset(
                        ResetMemoryLockedClocks(device),
                        "reset memory clock limits");
                }

                if (applyCore && minimumCoreMhz.HasValue &&
                    maximumCoreMhz.HasValue)
                {
                    Check(
                        NvmlDeviceSetGpuLockedClocks(
                            device,
                            (uint)minimumCoreMhz.Value,
                            (uint)maximumCoreMhz.Value),
                        "lock core clocks");
                }
                else if (applyCore)
                {
                    Check(
                        NvmlDeviceResetGpuLockedClocks(device),
                        "reset core clock limits");
                }
            });
    }

    public static void Reset(int busId, int busSlot) =>
        WithDevice(
            busId,
            busSlot,
            device =>
            {
                CheckOptionalReset(
                    ResetMemoryLockedClocks(device),
                    "reset memory clock limits");
                Check(
                    NvmlDeviceResetGpuLockedClocks(device),
                    "reset core clock limits");
            });

    private static void WithDevice(
        int busId,
        int busSlot,
        Action<IntPtr> action)
    {
        Check(NvmlInit(), "initialize NVIDIA management API");
        try
        {
            var pciAddress = $"00000000:{busId:X2}:{busSlot:X2}.0";
            var status = NvmlDeviceGetHandleByPciBusId(
                pciAddress,
                out var device);
            if (status != Success)
                status = NvmlDeviceGetHandleByIndex(0, out device);
            Check(status, "locate the NVIDIA GPU");
            action(device);
        }
        finally
        {
            _ = NvmlShutdown();
        }
    }

    private static void Check(int status, string operation)
    {
        if (status != Success)
        {
            throw new InvalidOperationException(
                $"NVIDIA could not {operation} (status {status}).");
        }
    }

    private static void CheckOptionalReset(int status, string operation)
    {
        if (status != NotSupported)
            Check(status, operation);
    }

    private static int SetMemoryLockedClocks(
        IntPtr device,
        uint minimumMhz,
        uint maximumMhz)
    {
        try
        {
            return NvmlDeviceSetMemoryLockedClocks(
                device,
                minimumMhz,
                maximumMhz);
        }
        catch (EntryPointNotFoundException)
        {
            return NotSupported;
        }
    }

    private static int ResetMemoryLockedClocks(IntPtr device)
    {
        try
        {
            return NvmlDeviceResetMemoryLockedClocks(device);
        }
        catch (EntryPointNotFoundException)
        {
            return NotSupported;
        }
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlShutdown")]
    private static extern int NvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        CharSet = CharSet.Ansi,
        EntryPoint = "nvmlDeviceGetHandleByPciBusId_v2")]
    private static extern int NvmlDeviceGetHandleByPciBusId(
        string pciBusId,
        out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlDeviceGetHandleByIndex(
        uint index,
        out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
    private static extern int NvmlDeviceSetGpuLockedClocks(
        IntPtr device,
        uint minimumMhz,
        uint maximumMhz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
    private static extern int NvmlDeviceResetGpuLockedClocks(IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlDeviceSetMemoryLockedClocks")]
    private static extern int NvmlDeviceSetMemoryLockedClocks(
        IntPtr device,
        uint minimumMhz,
        uint maximumMhz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "nvmlDeviceResetMemoryLockedClocks")]
    private static extern int NvmlDeviceResetMemoryLockedClocks(IntPtr device);
}

internal sealed record NvidiaPrivateSnapshot(
    IReadOnlyList<double> MemoryChipTemperaturesC,
    double? HotSpotTemperatureC)
{
    public static NvidiaPrivateSnapshot Empty { get; } = new([], null);
}

internal sealed class GuardianNvidiaTelemetryReader
{
    private const uint InitializeInterfaceId = 0x0150E828;
    private const uint EnumPhysicalGpusInterfaceId = 0xE5AC921F;
    private const uint GpuGetFullNameInterfaceId = 0xCEEE8E9F;
    private const uint GpuRegisterOpInterfaceId = 0x2EB3C140;
    private const int RequestSize = 0x1808;
    private const int RecordSize = 0x18;
    private const ushort ReadRegisterOpcode = 0x15;
    private readonly IReadOnlyList<GpuHandle> _gpus;
    private readonly RegisterOpDelegate _registerOp;

    private GuardianNvidiaTelemetryReader(
        IReadOnlyList<GpuHandle> gpus,
        RegisterOpDelegate registerOp)
    {
        _gpus = gpus;
        _registerOp = registerOp;
    }

    public static GuardianNvidiaTelemetryReader? TryCreate()
    {
        try
        {
            var initializePointer = QueryInterface(InitializeInterfaceId);
            var enumeratePointer = QueryInterface(EnumPhysicalGpusInterfaceId);
            var registerPointer = QueryInterface(GpuRegisterOpInterfaceId);
            if (initializePointer == IntPtr.Zero ||
                enumeratePointer == IntPtr.Zero ||
                registerPointer == IntPtr.Zero)
            {
                return null;
            }

            var initialize = Marshal.GetDelegateForFunctionPointer<InitializeDelegate>(initializePointer);
            if (initialize() != 0)
                return null;
            var handles = new IntPtr[64];
            var enumerate = Marshal.GetDelegateForFunctionPointer<EnumPhysicalGpusDelegate>(enumeratePointer);
            if (enumerate(handles, out var count) != 0 || count <= 0)
                return null;

            var getNamePointer = QueryInterface(GpuGetFullNameInterfaceId);
            GetFullNameDelegate? getName = getNamePointer == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<GetFullNameDelegate>(getNamePointer);
            var gpus = new List<GpuHandle>();
            for (var index = 0; index < Math.Min(count, handles.Length); index++)
            {
                if (handles[index] == IntPtr.Zero)
                    continue;
                var name = string.Empty;
                if (getName is not null)
                {
                    var text = new StringBuilder(64);
                    if (getName(handles[index], text) == 0)
                        name = text.ToString();
                }
                gpus.Add(new GpuHandle(handles[index], name));
            }
            return gpus.Count == 0
                ? null
                : new GuardianNvidiaTelemetryReader(
                    gpus,
                    Marshal.GetDelegateForFunctionPointer<RegisterOpDelegate>(registerPointer));
        }
        catch
        {
            return null;
        }
    }

    public NvidiaPrivateSnapshot Read(string gpuName)
    {
        if (!SupportsPrivateTelemetry(gpuName))
            return NvidiaPrivateSnapshot.Empty;
        try
        {
            var gpu = SelectGpu(gpuName);
            if (gpu == IntPtr.Zero)
                return NvidiaPrivateSnapshot.Empty;
            return new NvidiaPrivateSnapshot(
                ReadMemoryChipTemperatures(gpu),
                IsRtx50Series(gpuName) ? ReadBlackwellHotSpot(gpu) : null);
        }
        catch
        {
            return NvidiaPrivateSnapshot.Empty;
        }
    }

    private IReadOnlyList<double> ReadMemoryChipTemperatures(IntPtr gpu)
    {
        var layoutValues = ReadRegisters(gpu, [0x00900200u]);
        if (layoutValues.Count == 0 || layoutValues[0] is not { } layout)
            return [];
        var fourLaneGroups = (layout & 0x00400000u) != 0;
        var positions = Enumerable.Range(0, 16)
            .Select(index =>
            {
                var group = fourLaneGroups ? index / 4 : index / 2;
                var lane = fourLaneGroups ? index & 3 : index & 1;
                var block = 0x009024C0u + (uint)group * 0x4000u;
                return new MemoryPosition(lane, block + 0x10u, block + (uint)lane * 4u);
            })
            .ToArray();
        var addresses = positions
            .SelectMany(position => new[] { position.ValidAddress, position.DataAddress })
            .Distinct()
            .ToArray();
        var values = ReadRegisters(gpu, addresses);
        var registers = addresses
            .Select((address, index) => (address, value: values[index]))
            .ToDictionary(item => item.address, item => item.value);
        var result = new List<double>();
        foreach (var position in positions)
        {
            if (!registers.TryGetValue(position.ValidAddress, out var validValue) ||
                validValue is not { } valid ||
                IsPoisoned(valid) ||
                ((valid >> (24 + position.Lane)) & 1u) == 0 ||
                !registers.TryGetValue(position.DataAddress, out var dataValue) ||
                dataValue is not { } data ||
                IsPoisoned(data))
            {
                continue;
            }
            var value = 2d * (((data >> 16) & 0xFF) - 20);
            if (value is > -40 and < 160)
                result.Add(value);
        }
        return result;
    }

    private double? ReadBlackwellHotSpot(IntPtr gpu)
    {
        var raw = ReadRegisters(gpu, [NvidiaPrivateTelemetryReader.BlackwellHotSpotRegister]).FirstOrDefault();
        return NvidiaPrivateTelemetryReader.DecodeBlackwellHotSpot(raw);
    }

    private IReadOnlyList<uint?> ReadRegisters(IntPtr gpu, IReadOnlyList<uint> addresses)
    {
        if (addresses.Count is <= 0 or > 256)
            return [];
        var request = new byte[RequestSize];
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(0, 4), 0x00011808u);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4, 4), (uint)addresses.Count);
        for (var index = 0; index < addresses.Count; index++)
        {
            var offset = 8 + index * RecordSize;
            BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(offset, 2), ReadRegisterOpcode);
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(offset + 4, 4), addresses[index]);
        }

        var pin = GCHandle.Alloc(request, GCHandleType.Pinned);
        try
        {
            if (_registerOp(gpu, pin.AddrOfPinnedObject()) != 0)
                return Enumerable.Repeat<uint?>(null, addresses.Count).ToArray();
        }
        finally
        {
            pin.Free();
        }

        var result = new uint?[addresses.Count];
        for (var index = 0; index < addresses.Count; index++)
        {
            var offset = 8 + index * RecordSize;
            if (BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(offset + 2, 2)) == 0)
                result[index] = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(offset + 0x10, 4));
        }
        return result;
    }

    private IntPtr SelectGpu(string name)
    {
        if (_gpus.Count == 1)
            return _gpus[0].Handle;
        var normalized = Normalize(name);
        var match = _gpus.FirstOrDefault(gpu =>
            Normalize(gpu.Name).Contains(normalized, StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(Normalize(gpu.Name), StringComparison.OrdinalIgnoreCase));
        return match?.Handle ?? _gpus[0].Handle;
    }

    private static string Normalize(string value) => value
        .Replace("NVIDIA", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("GeForce", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim();

    private static bool SupportsPrivateTelemetry(string name) =>
        name.Contains("RTX 30", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("RTX 40", StringComparison.OrdinalIgnoreCase) ||
        IsRtx50Series(name);

    private static bool IsRtx50Series(string name) =>
        name.Contains("RTX 50", StringComparison.OrdinalIgnoreCase);

    private static bool IsPoisoned(uint value) =>
        (value & 0xFFFF0000u) == 0xBADF0000u;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnumPhysicalGpusDelegate([Out] IntPtr[] handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetFullNameDelegate(IntPtr handle, StringBuilder name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RegisterOpDelegate(IntPtr handle, IntPtr request);

    private sealed record GpuHandle(IntPtr Handle, string Name);
    private sealed record MemoryPosition(int Lane, uint ValidAddress, uint DataAddress);
}
