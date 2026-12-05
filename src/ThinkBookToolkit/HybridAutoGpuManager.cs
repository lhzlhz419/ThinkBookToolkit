using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media;

namespace ThinkBookToolkit;

internal enum HybridAutoGpuState
{
    FullTelemetry,
    QuiescingDiscreteGpu,
    IntegratedOnlyTelemetry,
    WaitingForDiscreteGpu,
    Suspended
}

internal readonly record struct DiscreteGpuHardwareIdentity(
    string VendorId,
    string DeviceId)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(VendorId) ||
                           string.IsNullOrWhiteSpace(DeviceId);

    public bool Matches(string deviceInstanceId) =>
        !IsEmpty &&
        deviceInstanceId.Contains(
            "VEN_" + VendorId,
            StringComparison.OrdinalIgnoreCase) &&
        deviceInstanceId.Contains(
            "DEV_" + DeviceId,
            StringComparison.OrdinalIgnoreCase);
}

internal sealed record DiscreteGpuPresenceSnapshot(
    bool Reliable,
    bool IsPresent,
    IReadOnlyList<string> MatchingDeviceIds,
    DevicePowerState PowerState = DevicePowerState.Unknown)
{
    public IReadOnlyList<string> ActiveSiblings { get; init; } = [];
    public IReadOnlyList<string> RelatedInstanceIds { get; init; } = [];
}

// DEVICE_POWER_STATE as reported by Windows in CM_POWER_DATA.
internal enum DevicePowerState { Unknown, D0, D1, D2, D3 }

internal sealed record GpuPresenceObservation(DiscreteGpuPresenceSnapshot Presence, bool EjectPending, GpuTelemetryMode Mode);

internal static class HybridAutoGpuPolicy
{
    public static bool ShouldDisconnectDiscreteGpu(
        GpuWorkingMode? workingMode,
        bool isAcConnected) =>
        workingMode == GpuWorkingMode.IntegratedOnly ||
        workingMode == GpuWorkingMode.HybridAuto && !isAcConnected;

    public static bool ShouldUseSoftwareRendering(
        GpuWorkingMode? workingMode) =>
        workingMode is GpuWorkingMode.IntegratedOnly or
            GpuWorkingMode.HybridAuto;

    public static bool ShouldEnterSilentEjectWindow(
        GpuTelemetryMode telemetryMode,
        DiscreteGpuActivityState activityState) =>
        telemetryMode == GpuTelemetryMode.Quiescing &&
        activityState is DiscreteGpuActivityState.Inactive or
            DiscreteGpuActivityState.Off or DiscreteGpuActivityState.NotPresent;

    public static GpuTelemetryMode ResolveTelemetryMode(
        GpuWorkingMode? workingMode,
        bool isAcConnected,
        DiscreteGpuPresenceSnapshot presence,
        GpuTelemetryMode previous,
        bool startupProtectionActive = false,
        bool stableD0 = true)
    {
        if (!workingMode.HasValue)
        {
            if (presence.Reliable)
            {
                return presence.IsPresent
                    ? startupProtectionActive
                        ? previous
                        : GpuTelemetryMode.Full
                    : GpuTelemetryMode.IntegratedOnly;
            }

            return startupProtectionActive || previous != GpuTelemetryMode.Paused
                ? previous
                : GpuTelemetryMode.Full;
        }

        if (ShouldDisconnectDiscreteGpu(workingMode, isAcConnected))
        {
            if (presence.Reliable && !presence.IsPresent)
                return GpuTelemetryMode.IntegratedOnly;
            if (presence.Reliable && presence.PowerState != DevicePowerState.Unknown)
                return !startupProtectionActive && presence.PowerState == DevicePowerState.D0 && stableD0
                    ? GpuTelemetryMode.PoweredEject : GpuTelemetryMode.Paused;

            // Quiescing keeps telemetry available only while the dGPU has a
            // real client. The worker changes this to Paused as soon as NVAPI
            // reports Inactive/Off, and the policy must retain that silent
            // window until PnP removal completes or the requested mode no
            // longer requires an eject.
            return startupProtectionActive ||
                   previous == GpuTelemetryMode.Paused
                ? GpuTelemetryMode.Paused
                : GpuTelemetryMode.Quiescing;
        }

        if (presence.Reliable)
        {
            return presence.IsPresent
                ? GpuTelemetryMode.Full
                : GpuTelemetryMode.IntegratedOnly;
        }

        return previous == GpuTelemetryMode.Paused
            ? GpuTelemetryMode.Full
            : previous;
    }

    internal static bool ObserveStableD0(DevicePowerState power, long nowMs, ref long? sinceMs)
    {
        if (power != DevicePowerState.D0)
        {
            sinceMs = null;
            return false;
        }
        sinceMs ??= nowMs;
        return nowMs - sinceMs.Value >= 3000;
    }

    internal static bool ShouldNotifySleepingDevice(DiscreteGpuPresenceSnapshot device, ref int siblingWait)
    {
        if (!device.Reliable || !device.IsPresent || device.PowerState is not (DevicePowerState.D1 or DevicePowerState.D2 or DevicePowerState.D3))
        {
            siblingWait = 0;
            return false;
        }
        if (device.ActiveSiblings.Count > 0 && ++siblingWait < 3) return false;
        siblingWait = 0;
        return true;
    }
}

internal sealed class HybridAutoGpuManager : IDisposable
{
    private const int MaximumNotifyAttempts = 5;
    private static readonly TimeSpan NotifyRetryDelay = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LenovoDiscreteGpuNotifier _notifier = new();
    private readonly DiscreteGpuPresenceDetector _presenceDetector;
    private CancellationTokenSource? _reconcileCancellation;
    private GpuWorkingMode? _workingMode;
    private bool _isAcConnected = true;
    private bool? _lastPresence;
    private volatile DiscreteGpuPresenceSnapshot? _ejectDevice;
    private long? _d0SinceMs;
    private volatile GpuPresenceObservation _observation = new(new(false, false, []), false, GpuTelemetryMode.Full);
    internal GpuPresenceObservation Observation => _observation;
    internal DiscreteGpuPresenceSnapshot? EjectDevice => _ejectDevice;
    private long _lastLowPowerNotifyMs = -15_000;
    private int _lowPowerNotifyRunning;
    private bool _wasReadyForEject;
    private bool? _reconcileDirection;
    private bool _startupProtectionActive;
    private bool _suspended;
    private bool _disposed;

    public HybridAutoGpuManager()
    {
        _presenceDetector = new DiscreteGpuPresenceDetector(
            () => _notifier.HardwareIdentity);
        _startupProtectionActive =
            GpuTelemetryControl.Mode == GpuTelemetryMode.Paused;
    }

    public HybridAutoGpuState State { get; private set; } =
        HybridAutoGpuState.FullTelemetry;

    public event EventHandler<bool>? PresenceChanged;

    public static void PrepareForApplicationStartup()
    {
        try
        {
            var state = GpuModeController.ReadState();
            if (!HybridAutoGpuPolicy.ShouldUseSoftwareRendering(
                    state.CurrentMode))
                return;

            var isAcConnected = true;
            if (BatteryInformationReader.TryGetAcConnectionState(
                    out var detectedAcState))
            {
                isAcConnected = detectedAcState;
            }
            if (HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                    state.CurrentMode,
                    isAcConnected))
            {
                GpuTelemetryControl.SetMode(
                    GpuTelemetryMode.Paused,
                    state.CurrentMode == GpuWorkingMode.IntegratedOnly
                        ? "iGPU-only mode is active at application startup"
                        : "Hybrid Auto started on battery power");
            }
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                "Hybrid GPU startup protection could not be initialized: " +
                ex.Message);
        }
    }

    public async Task UpdateAsync(
        GpuWorkingMode? workingMode,
        bool isAcConnected)
    {
        if (_disposed)
            return;

        bool? changed = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _workingMode = workingMode;
            _isAcConnected = isAcConnected;
            _suspended = false;
            if (!HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                    workingMode,
                    isAcConnected))
            {
                _startupProtectionActive = false;
            }
            ApplyRenderMode();
            var presence = _presenceDetector.Capture(readEjectDiagnostics: HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(_workingMode, _isAcConnected));
            changed = ApplyPresence(presence);
            SyncReconcileLoop(presence);
        }
        finally
        {
            _gate.Release();
        }

        PublishPresenceChange(changed);
    }

    public void Suspend()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
                return;

            _suspended = true;
            _d0SinceMs = null;
            _ejectDevice = null;
            _observation = new(new(false, false, []), false, GpuTelemetryMode.Paused);
            CancelReconcileLoop();
            State = HybridAutoGpuState.Suspended;
            GpuTelemetryControl.SetMode(
                GpuTelemetryMode.Paused,
                "Windows is entering sleep");
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool? ApplyPresence(DiscreteGpuPresenceSnapshot presence)
    {
        bool? changed = null;
        if (presence.Reliable)
        {
            if (_lastPresence.HasValue &&
                _lastPresence.Value != presence.IsPresent)
            {
                changed = presence.IsPresent;
            }
            _lastPresence = presence.IsPresent;
        }

        if (presence.Reliable && !presence.IsPresent)
            _startupProtectionActive = false;

        var expectEject = HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(_workingMode, _isAcConnected);
        if (expectEject && _reconcileDirection != true && (!presence.Reliable || presence.IsPresent))
            _startupProtectionActive = true;
        if (!expectEject || presence.Reliable)
            _ejectDevice = expectEject && presence.IsPresent ? presence : null;
        var previousMode = GpuTelemetryControl.Mode;
        var telemetryMode = HybridAutoGpuPolicy.ResolveTelemetryMode(
            _workingMode,
            _isAcConnected,
            presence,
            previousMode,
            _startupProtectionActive, HybridAutoGpuPolicy.ObserveStableD0(
                expectEject && presence.Reliable && presence.IsPresent ? presence.PowerState : DevicePowerState.Unknown,
                Environment.TickCount64, ref _d0SinceMs));
        GpuTelemetryControl.SetMode(
            telemetryMode,
            DescribeTransition(presence, telemetryMode));
        _observation = new(presence, _ejectDevice is not null, GpuTelemetryControl.Mode);
        State = telemetryMode switch
        {
            GpuTelemetryMode.IntegratedOnly =>
                HybridAutoGpuState.IntegratedOnlyTelemetry,
            GpuTelemetryMode.Quiescing or GpuTelemetryMode.PoweredEject =>
                HybridAutoGpuState.QuiescingDiscreteGpu,
            _ when HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                _workingMode,
                _isAcConnected) &&
                (!presence.Reliable || presence.IsPresent) =>
                HybridAutoGpuState.QuiescingDiscreteGpu,
            GpuTelemetryMode.Full => HybridAutoGpuState.FullTelemetry,
            _ => HybridAutoGpuState.WaitingForDiscreteGpu
        };

        if (changed.HasValue)
        {
            ToolkitLog.Info(
                changed.Value
                    ? "The discrete GPU was connected."
                    : "The discrete GPU was disconnected.");
            _ = Task.Run(() => _notifier.TryNotify(changed.Value));
        }

        return changed;
    }

    internal async Task ObserveSleepNotificationAsync(DiscreteGpuActivityState? driverState)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var device = _ejectDevice;
            var driverOff = driverState == DiscreteGpuActivityState.Off && GpuTelemetryControl.Mode == GpuTelemetryMode.PoweredEject;
            var asleep = device is { Reliable: true, IsPresent: true } &&
                (driverOff || device.PowerState is DevicePowerState.D1 or DevicePowerState.D2 or DevicePowerState.D3);
            var ready = asleep && device!.ActiveSiblings.Count == 0;
            var delay = ready && !_wasReadyForEject ? 2000 : 15000;
            _wasReadyForEject = ready;
            if (!asleep || _disposed || _suspended || _startupProtectionActive || _reconcileDirection != true ||
                !driverOff && _reconcileCancellation is not null ||
                Environment.TickCount64 - Interlocked.Read(ref _lastLowPowerNotifyMs) < delay ||
                Interlocked.CompareExchange(ref _lowPowerNotifyRunning, 1, 0) != 0) return;
            Interlocked.Exchange(ref _lastLowPowerNotifyMs, Environment.TickCount64);
            _ = Task.Run(() =>
            {
                try
                {
                    var latest = _ejectDevice;
                    if (latest is not null && latest.MatchingDeviceIds.Count == 1 &&
                        device!.MatchingDeviceIds.Contains(latest.MatchingDeviceIds[0], StringComparer.OrdinalIgnoreCase) &&
                        (latest.PowerState == device.PowerState || latest.PowerState is DevicePowerState.D1 or DevicePowerState.D2 or DevicePowerState.D3))
                        _notifier.TryNotify(true);
                }
                finally { Volatile.Write(ref _lowPowerNotifyRunning, 0); }
            });
        }
        finally { _gate.Release(); }
    }

    private string DescribeTransition(
        DiscreteGpuPresenceSnapshot presence,
        GpuTelemetryMode telemetryMode)
    {
        if (telemetryMode == GpuTelemetryMode.Paused)
        {
            return HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                       _workingMode,
                       _isAcConnected)
                ? _workingMode == GpuWorkingMode.IntegratedOnly
                    ? "iGPU-only mode is preparing to disconnect the discrete GPU"
                    : "Hybrid Auto is preparing to disconnect the discrete GPU"
                : "waiting for the discrete GPU state to stabilize";
        }
        if (telemetryMode == GpuTelemetryMode.IntegratedOnly)
            return "the discrete GPU is not present";
        if (HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                _workingMode,
                _isAcConnected) &&
            (!presence.Reliable || presence.IsPresent))
        {
            return telemetryMode == GpuTelemetryMode.Paused
                ? "the discrete GPU is inactive; NVIDIA monitoring is fully stopped while firmware removal completes"
                : "the discrete GPU is still active; monitoring remains available until its clients release it";
        }
        return presence.Reliable
            ? "the discrete GPU is present"
            : "the previous reliable GPU state is being retained";
    }

    private void SyncReconcileLoop(DiscreteGpuPresenceSnapshot presence)
    {
        var shouldDisconnect =
            HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                _workingMode,
                _isAcConnected);
        var shouldWake =
            _workingMode == GpuWorkingMode.HybridAuto && _isAcConnected;
        var unresolved =
            shouldDisconnect && (!presence.Reliable || presence.IsPresent) ||
            shouldWake && presence.Reliable && !presence.IsPresent;
        if (!unresolved)
        {
            CancelReconcileLoop();
            return;
        }

        // One bounded retry sequence per unresolved request. Polling the same
        // PnP state after the fifth attempt must not start the sequence again.
        if (_reconcileDirection == shouldDisconnect)
            return;

        CancelReconcileLoop();
        _reconcileDirection = shouldDisconnect;
        _reconcileCancellation = new CancellationTokenSource();
        var token = _reconcileCancellation.Token;
        _ = ReconcileAsync(shouldDisconnect, token);
    }

    private async Task ReconcileAsync(
        bool shouldDisconnect,
        CancellationToken token)
    {
        var completedAttempts = false;
        try
        {
            var siblingWait = 0;
            for (var attempt = 1;
                 attempt <= (shouldDisconnect ? 14 : MaximumNotifyAttempts);
                 attempt++)
            {
                await Task.Delay(shouldDisconnect ? TimeSpan.FromMilliseconds(attempt <= 10 ? 2500 : 10000) : NotifyRetryDelay, token).ConfigureAwait(false);

                bool? changed;
                bool resolved;
                DiscreteGpuPresenceSnapshot presence;
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var contextStillMatches = shouldDisconnect
                        ? HybridAutoGpuPolicy.ShouldDisconnectDiscreteGpu(
                            _workingMode,
                            _isAcConnected)
                        : _workingMode == GpuWorkingMode.HybridAuto &&
                          _isAcConnected;
                    if (!contextStillMatches || _suspended)
                        return;

                    presence = _presenceDetector.Capture(force: true, readEjectDiagnostics: shouldDisconnect);
                    if (shouldDisconnect && attempt == 10) _startupProtectionActive = false;
                    changed = ApplyPresence(presence);
                    resolved = presence.Reliable &&
                        (shouldDisconnect
                            ? !presence.IsPresent
                            : presence.IsPresent);
                }
                finally
                {
                    _gate.Release();
                }

                PublishPresenceChange(changed);
                if (resolved)
                    return;
                if (shouldDisconnect)
                {
                    if (!HybridAutoGpuPolicy.ShouldNotifySleepingDevice(presence, ref siblingWait)) continue;
                    Interlocked.Exchange(ref _lastLowPowerNotifyMs, Environment.TickCount64);
                }
                token.ThrowIfCancellationRequested();
                ToolkitLog.Info($"Notifying Lenovo firmware: step={attempt}, present={presence.IsPresent}, power={presence.PowerState}.");
                await Task.Run(() => _notifier.TryNotify(presence.IsPresent), token).ConfigureAwait(false);
            }
            completedAttempts = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ToolkitLog.Error(
                "Hybrid GPU dGPU reconciliation failed.",
                ex);
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_reconcileCancellation?.Token == token)
                {
                    _reconcileCancellation.Dispose();
                    _reconcileCancellation = null;
                    if (!completedAttempts) _reconcileDirection = null;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private void PublishPresenceChange(bool? connected)
    {
        if (connected.HasValue)
            PresenceChanged?.Invoke(this, connected.Value);
    }

    private void ApplyRenderMode()
    {
        if (!_workingMode.HasValue)
            return;

        RenderOptions.ProcessRenderMode =
            HardwareAccelerationManager.CurrentMode ==
            HardwareAccelerationMode.Disabled
                ? RenderMode.SoftwareOnly
                : RenderMode.Default;
    }

    private void CancelReconcileLoop()
    {
        _reconcileDirection = null;
        var cancellation = _reconcileCancellation;
        _reconcileCancellation = null;
        if (cancellation is null)
            return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            CancelReconcileLoop();
        }
        finally
        {
            _gate.Release();
        }
        // A cancelled retry may still be unwinding through the semaphore.
        // It is process-local and intentionally left undisposed here so that
        // shutdown cannot turn cancellation into an unobserved exception.
    }
}

internal sealed class LenovoDiscreteGpuNotifier
{
    private const uint GpuStatusCapabilityId = 0x02070000;
    private const uint GpuDidVidCapabilityId = 0x02090000;
    private static readonly Regex HardwareIdPattern = new(
        @"VEN_([0-9A-Fa-f]{4}).*DEV_([0-9A-Fa-f]{4})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Lazy<DiscreteGpuHardwareIdentity?> _hardwareIdentity =
        new(() =>
        {
            var identity = TryReadHardwareIdentity();
            ToolkitLog.Info(
                identity is { IsEmpty: false } value
                    ? $"Lenovo dGPU hardware ID resolved as " +
                      $"VEN_{value.VendorId}&DEV_{value.DeviceId}."
                    : "Lenovo dGPU hardware ID is unavailable; NVIDIA PCI identity fallback will be used.");
            return identity;
        });

    public DiscreteGpuHardwareIdentity? HardwareIdentity =>
        _hardwareIdentity.Value;

    public bool TryNotify(bool isPresent)
    {
        var failures = new List<string>();
        if (TryInvoke(
                "LENOVO_GAMEZONE_DATA.NotifyDGPUStatus",
                () =>
                {
                    using var instance = LenovoWmi.GetActiveInstance(
                        "LENOVO_GAMEZONE_DATA");
                    LenovoWmi.InvokeVoid(
                        instance,
                        "NotifyDGPUStatus",
                        new Dictionary<string, object>
                        {
                            ["Status"] = isPresent ? 1 : 0
                        });
                },
                failures))
        {
            return true;
        }

        if (TryInvoke(
                "LENOVO_OTHER_METHOD.Set_DGPU_Device_Status",
                () =>
                {
                    using var instance = LenovoWmi.GetActiveInstance(
                        "LENOVO_OTHER_METHOD");
                    LenovoWmi.InvokeVoid(
                        instance,
                        "Set_DGPU_Device_Status",
                        new Dictionary<string, object>
                        {
                            ["Status"] = isPresent ? 1 : 0
                        });
                },
                failures))
        {
            return true;
        }

        if (TryInvoke(
                "LENOVO_OTHER_METHOD.SetFeatureValue(GPUStatus)",
                () => LenovoWmi.SetFeatureValue(
                    GpuStatusCapabilityId,
                    isPresent ? 1 : 0),
                failures))
        {
            return true;
        }

        ToolkitLog.Warning(
            "No Lenovo dGPU notification method succeeded: " +
            string.Join(" | ", failures));
        return false;
    }

    private static DiscreteGpuHardwareIdentity? TryReadHardwareIdentity()
    {
        try
        {
            using var instance = LenovoWmi.GetActiveInstance(
                "LENOVO_GAMEZONE_DATA");
            var value = LenovoWmi.InvokeString(
                instance,
                "GetDGPUHWId",
                null,
                "Data");
            var match = HardwareIdPattern.Match(
                value.Replace("PCIVEN_", "PCI\\VEN_", StringComparison.OrdinalIgnoreCase));
            if (match.Success)
            {
                return new(
                    match.Groups[1].Value.ToUpperInvariant(),
                    match.Groups[2].Value.ToUpperInvariant());
            }
        }
        catch
        {
        }

        foreach (var read in new Func<int>[]
                 {
                     () =>
                     {
                         using var instance = LenovoWmi.GetActiveInstance(
                             "LENOVO_OTHER_METHOD");
                         return LenovoWmi.InvokeInt(
                             instance,
                             "Get_DGPU_Device_DIDVID",
                             null,
                             "DGPU_ID");
                     },
                     () => LenovoWmi.GetFeatureValue(GpuDidVidCapabilityId)
                 })
        {
            try
            {
                var value = unchecked((uint)read());
                var vendorId = value & 0xFFFF;
                var deviceId = value >> 16;
                if (vendorId != 0 && deviceId != 0)
                {
                    return new(
                        vendorId.ToString("X4"),
                        deviceId.ToString("X4"));
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool TryInvoke(
        string name,
        Action action,
        ICollection<string> failures)
    {
        try
        {
            action();
            ToolkitLog.Info(name + " completed successfully.");
            return true;
        }
        catch (Exception ex)
        {
            failures.Add(name + ": " + ex.GetBaseException().Message);
            return false;
        }
    }
}

internal sealed class DiscreteGpuPresenceDetector
{
    private static readonly Guid DisplayClassGuid =
        new("4D36E968-E325-11CE-BFC1-08002BE10318");
    private readonly Func<DiscreteGpuHardwareIdentity?> _identityProvider;
    private bool _lastReadEjectDiagnostics;
    private DateTimeOffset _lastCapture;
    private DiscreteGpuPresenceSnapshot _cached = new(false, false, []);

    public DiscreteGpuPresenceDetector(
        Func<DiscreteGpuHardwareIdentity?> identityProvider)
    {
        _identityProvider = identityProvider;
    }

    public DiscreteGpuPresenceSnapshot Capture(bool force = false, bool readEjectDiagnostics = false)
    {
        if (!force && readEjectDiagnostics == _lastReadEjectDiagnostics &&
            DateTimeOffset.UtcNow - _lastCapture < TimeSpan.FromMilliseconds(500))
        {
            return _cached;
        }

        _lastCapture = DateTimeOffset.UtcNow;
        _lastReadEjectDiagnostics = readEjectDiagnostics;
        try
        {
            _cached = EnumeratePresentDisplayDevices(_identityProvider(), readEjectDiagnostics);
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                "PnP dGPU presence check failed: " + ex.Message);
            _cached = new(false, _cached.IsPresent, _cached.MatchingDeviceIds);
        }

        return _cached;
    }

    // PnPUtil /restart-device is available from Windows 10 2004. Earlier
    // releases support DIF_PROPERTYCHANGE on the same display device instance.
    internal static bool RestartLegacyDisplayDevice(string instanceId)
    {
        var guid = DisplayClassGuid;
        var set = Native.SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, Native.DigcfPresent);
        if (set == Native.InvalidHandleValue) throw new Win32Exception();
        try
        {
            var device = new Native.SpDevInfoData { Size = Marshal.SizeOf<Native.SpDevInfoData>() };
            if (!Native.SetupDiOpenDeviceInfo(set, instanceId, IntPtr.Zero, 0, ref device))
                throw new Win32Exception();
            const uint propertyChange = 0x12; // DIF_PROPERTYCHANGE
            var change = new Native.PropertyChange
            {
                HeaderSize = 8, Function = propertyChange,
                StateChange = 3, Scope = 2 // DICS_PROPCHANGE, DICS_FLAG_CONFIGSPECIFIC, current profile
            };
            if (!Native.SetupDiSetClassInstallParams(set, ref device, ref change, Marshal.SizeOf<Native.PropertyChange>()) ||
                !Native.SetupDiCallClassInstaller(propertyChange, set, ref device))
                throw new Win32Exception();
            var info = new Native.DeviceInstallParams { Size = Marshal.SizeOf<Native.DeviceInstallParams>() };
            if (!Native.SetupDiGetDeviceInstallParams(set, ref device, ref info)) throw new Win32Exception();
            return (info.Flags & (0x80u | 0x100u)) != 0; // DI_NEEDRESTART | DI_NEEDREBOOT
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
    }

    private static DiscreteGpuPresenceSnapshot EnumeratePresentDisplayDevices(DiscreteGpuHardwareIdentity? identity, bool readEjectDiagnostics)
    {
        var classGuid = DisplayClassGuid;
        var handle = Native.SetupDiGetClassDevs(
            ref classGuid,
            null,
            IntPtr.Zero,
            Native.DigcfPresent);
        if (handle == Native.InvalidHandleValue)
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                "SetupDiGetClassDevs failed for display adapters.");
        }

        try
        {
            var result = new List<string>();
            var power = DevicePowerState.Unknown;
            var siblings = new List<string>();
            var related = new List<string>();
            for (uint index = 0; ; index++)
            {
                var data = new Native.SpDevInfoData
                {
                    Size = Marshal.SizeOf<Native.SpDevInfoData>()
                };
                if (!Native.SetupDiEnumDeviceInfo(handle, index, ref data))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == Native.ErrorNoMoreItems)
                        break;
                    throw new Win32Exception(
                        error,
                        "SetupDiEnumDeviceInfo failed for display adapters.");
                }

                if (Native.CMGetDevNodeStatus(
                        out var status,
                        out _,
                        data.DeviceInstance,
                        0) != 0 ||
                    (status & Native.DnHasProblem) != 0)
                {
                    continue;
                }

                _ = Native.SetupDiGetDeviceInstanceId(
                    handle,
                    ref data,
                    null,
                    0,
                    out var required);
                if (required <= 1)
                    continue;
                var instanceId = new StringBuilder(required);
                if (!Native.SetupDiGetDeviceInstanceId(
                        handle,
                        ref data,
                        instanceId,
                        instanceId.Capacity,
                        out _))
                {
                    continue;
                }
                var id = instanceId.ToString();
                var matches = identity is { IsEmpty: false } expected ? expected.Matches(id) :
                    id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;
                result.Add(id);
                // An individual adapter's D-state cannot describe multiple GPUs.
                power = readEjectDiagnostics && result.Count == 1 ? ReadDevicePower(handle, ref data) : DevicePowerState.Unknown;
                if (readEjectDiagnostics) CollectSiblings(data.DeviceInstance, siblings, related);
            }

            return new(true, result.Count != 0, result, power) { ActiveSiblings = siblings, RelatedInstanceIds = related };
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(handle);
        }
    }

    private static void CollectSiblings(uint gpu, List<string> active, List<string> related)
    {
        if (Native.CM_Get_Parent(out var parent, gpu, 0) != 0 || Native.CM_Get_Child(out var node, parent, 0) != 0) return;
        do
        {
            if (node == gpu) continue;
            Inspect(node);
            if (Native.CM_Get_Child(out var child, node, 0) == 0)
                do { Inspect(child); } while (Native.CM_Get_Sibling(out child, child, 0) == 0);
        } while (Native.CM_Get_Sibling(out node, node, 0) == 0);

        void Inspect(uint device)
        {
            if (Native.CMGetDevNodeStatus(out var status, out _, device, 0) != 0 || (status & Native.DnHasProblem) != 0) return;
            var id = new StringBuilder(256);
            if (Native.CM_Get_Device_IDW(device, id, id.Capacity, 0) != 0) return;
            related.Add(id.ToString());
            var buf = new byte[56];
            uint len = (uint)buf.Length;
            // CM_DRP_DEVICE_POWER_DATA is one greater than SPDRP_DEVICE_POWER_DATA.
            if (Native.CM_Get_DevNode_Registry_PropertyW(device, 0x1f, out var type, buf, ref len, 0) != 0 ||
                type != 3 || len < 8 || BitConverter.ToInt32(buf, 4) != 1) return;
            buf = new byte[1024];
            len = (uint)buf.Length;
            // CM_DRP_FRIENDLYNAME, then CM_DRP_DEVICEDESC.
            foreach (uint property in new uint[] { 13, 1 })
            {
                len = (uint)buf.Length;
                if (Native.CM_Get_DevNode_Registry_PropertyW(device, property, out type, buf, ref len, 0) == 0 && type == 1 && len > 2)
                {
                    active.Add(Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0'));
                    return;
                }
            }
            active.Add(id.ToString());
        }
    }

    private static DevicePowerState ReadDevicePower(IntPtr set, ref Native.SpDevInfoData device)
    {
        const uint spdrpDevicePowerData = 0x1E;
        var buffer = new byte[56]; // CM_POWER_DATA, including PD_MostRecentPowerState after PD_Size.
        if (!Native.SetupDiGetDeviceRegistryPropertyW(set, ref device, spdrpDevicePowerData, out var type,
                buffer, (uint)buffer.Length, out var size) || type != 3 || size < 8 || size > buffer.Length ||
            BitConverter.ToUInt32(buffer, 0) < 8) return DevicePowerState.Unknown;
        var value = BitConverter.ToInt32(buffer, 4);
        return value is >= 1 and <= 4 ? (DevicePowerState)value : DevicePowerState.Unknown;
    }

    private static class Native
    {
        public static readonly IntPtr InvalidHandleValue = new(-1);
        public const uint DigcfPresent = 0x00000002;
        public const int ErrorNoMoreItems = 259;
        public const uint DnHasProblem = 0x00000400;

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        public static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SpDevInfoData device,
            uint property, out uint type, [Out] byte[] buffer, uint size, out uint required);

        [StructLayout(LayoutKind.Sequential)]
        public struct PropertyChange { public uint HeaderSize, Function, StateChange, Scope, HardwareProfile; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DeviceInstallParams
        {
            public int Size;
            public uint Flags, FlagsEx;
            public IntPtr Parent, Handler, Context, FileQueue;
            public UIntPtr ClassInstallReserved;
            public uint Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? DriverPath;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiOpenDeviceInfo(IntPtr set, string id, IntPtr parent, uint flags, ref SpDevInfoData device);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiSetClassInstallParams(IntPtr set, ref SpDevInfoData device, ref PropertyChange change, int size);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SpDevInfoData device);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInstallParams(IntPtr set, ref SpDevInfoData device, ref DeviceInstallParams info);

        [StructLayout(LayoutKind.Sequential)]
        public struct SpDevInfoData
        {
            public int Size;
            public Guid ClassGuid;
            public uint DeviceInstance;
            public UIntPtr Reserved;
        }

        [DllImport(
            "setupapi.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(
            ref Guid classGuid,
            string? enumerator,
            IntPtr parent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInfo(
            IntPtr deviceInfoSet,
            uint memberIndex,
            ref SpDevInfoData deviceInfoData);

        [DllImport(
            "setupapi.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInstanceId(
            IntPtr deviceInfoSet,
            ref SpDevInfoData deviceInfoData,
            StringBuilder? deviceInstanceId,
            int deviceInstanceIdSize,
            out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(
            IntPtr deviceInfoSet);

        [DllImport("cfgmgr32.dll")] public static extern uint CM_Get_Parent(out uint parent, uint device, uint flags);
        [DllImport("cfgmgr32.dll")] public static extern uint CM_Get_Child(out uint child, uint device, uint flags);
        [DllImport("cfgmgr32.dll")] public static extern uint CM_Get_Sibling(out uint sibling, uint device, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern uint CM_Get_Device_IDW(uint device, StringBuilder id, int capacity, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        public static extern uint CM_Get_DevNode_Registry_PropertyW(uint device, uint property, out uint type, [Out] byte[] buffer, ref uint length, uint flags);

        [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Status")]
        public static extern uint CMGetDevNodeStatus(
            out uint status,
            out uint problemNumber,
            uint deviceInstance,
            uint flags);
    }
}
