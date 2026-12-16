using System;
using System.Threading.Tasks;

namespace ThinkBookToolkit.UiSmokeTests;

internal static class RefreshPerformanceTests
{
    internal static async Task RunAsync()
    {
        VerifyGpuReads();
        VerifyQuietReads();
        VerifyAdapterMatching();
        await VerifyTriggersAsync();
        await VerifyPowerReadsAsync();
    }

    private static void VerifyGpuReads()
    {
        int probes = 0, bios = 0, live = 0;
        var device = "Switchable Graphics";
        var failLive = false;
        var reader = new GpuModeController.ModeReader(
            () =>
            {
                probes++;
                return new(GpuControlProtocol.AdvancedBios, 0, true, true, true, true,
                    null, "Switchable Graphics", [GpuWorkingMode.Hybrid, GpuWorkingMode.Discrete]);
            },
            () => { bios++; return device; },
            (caps, name) =>
            {
                live++;
                if (failLive) throw new TimeoutException();
                var direct = name == "Discrete Graphics";
                return new(direct ? GpuWorkingMode.Discrete : GpuWorkingMode.Hybrid,
                    caps.SupportedModes, direct, caps.Protocol);
            });
        reader.Read();
        for (var i = 0; i < 8; i++) reader.Read();
        Check(probes == 1 && bios == 1 && live == 9, "Steady GPU polls must only sample live state.");
        device = "Discrete Graphics";
        Check(reader.Read(true).UsesDirectGraphicsConfiguration && bios == 2, "BIOS change missed on manual refresh.");
        device = "";
        try { reader.Read(true); throw new Exception("Missing GraphicsDevice accepted after resume."); }
        catch (InvalidOperationException) { }
        Check(reader.Read().UsesDirectGraphicsConfiguration, "A temporary BIOS failure erased direct mode.");
        device = "Switchable Graphics";
        try { reader.Change(_ => throw new TimeoutException()); }
        catch (TimeoutException) { }
        failLive = true;
        try { reader.Read(); throw new Exception("A failed mode write did not invalidate the cached route."); }
        catch (TimeoutException) { }
        failLive = false;
        Check(reader.Read().CurrentMode == GpuWorkingMode.Hybrid && bios == 4 && probes == 5,
            "A partial write needs one route refresh; live retries must not re-enumerate the BIOS.");
    }

    private static void VerifyQuietReads()
    {
        var clock = new Clock();
        var bits = 1;
        var running = true;
        var reads = 0;
        var setting = "QuietPerformanceMode,Disable";
        var controller = new QuietPerformanceController(() => bits, () => running,
            () => { reads++; return [setting]; }, clock);
        QuietPerformanceStatus Poll()
        {
            clock.Advance(6000);
            return controller.Read();
        }

        Check(Poll().ConfirmsSwitch(false), "Quiet status not initialized.");
        for (var i = 0; i < 8; i++) Poll();
        Check(reads == 1, "Steady quiet-mode polls must not scan the BIOS.");
        bits = 3;
        Check(!Poll().ConfirmsSwitch(true), "Dispatcher bits alone cannot confirm a quiet-mode write.");
        setting = "QuietPerformanceMode,Enable";
        Check(Poll().ConfirmsSwitch(true) && reads == 3, "Firmware did not get a chance to catch up.");
        running = false;
        Check(Poll().State == QuietSwitch.Unknown, "Stopped service was ignored.");
        running = true;
        Check(Poll().ConfirmsSwitch(true) && reads == 4, "Service restart must invalidate the overlay.");
        setting = "";
        Check(controller.Read(force: true).State == QuietSwitch.Unknown, "Explicit verification used stale status.");
        for (var i = 0; i < 8; i++) Poll();
        Check(reads == 6, "A missing BIOS setting caused unbounded retries.");
    }

    private static void VerifyAdapterMatching()
    {
        const string gpu = @"PCI\VEN_10DE&DEV_1234";
        var snapshot = new GpuDevicePresenceSnapshot(1, ["Intel", "NVIDIA"], true)
            { ActiveInstanceIds = [@"PCI\VEN_8086&DEV_0001", gpu] };
        var result = DiscreteGpuPresenceDetector.MatchAdapters(snapshot, null, false);
        Check(result is { IsPresent: true, PowerState: DevicePowerState.Unknown } &&
            result.MatchingDeviceIds is [gpu] && result.ActiveSiblings.Count == 0,
            "Normal polling should match the NVIDIA device without eject diagnostics.");
        Check(!DiscreteGpuPresenceDetector.MatchAdapters(snapshot, new DiscreteGpuHardwareIdentity("10DE", "5678"), false).IsPresent,
            "A different NVIDIA adapter must not satisfy a known hardware identity.");
    }

    private static async Task VerifyTriggersAsync()
    {
        var clock = new Clock();
        var policy = new FirmwareRefreshPolicy(clock);
        policy.OnForeground();
        Check(!await policy.TakeAsync(() => false), "Startup activation repeated a BIOS scan.");
        clock.Advance(60000);
        Check(!await policy.TakeAsync(() => false), "An idle timer triggered a firmware review.");
        policy.OnForeground();
        Check(!await policy.TakeAsync(() => true), "Optional checks must be skipped in a game.");
        policy.OnForeground();
        Check(await policy.TakeAsync(() => false), "Foreground review missed after the game.");
        policy.OnForeground();
        Check(!await policy.TakeAsync(() => false), "Repeated activation caused duplicate reviews.");
        policy.OnTopologyChanged();
        Check(await policy.TakeAsync(() => false), "A new GPU should prompt a check.");
        policy.OnTopologyChanged();
        policy.RequireCheck();
        policy.RequireCheck();
        Check(await policy.TakeAsync(() => true) && !await policy.TakeAsync(() => false),
            "Explicit requests should coalesce and override game suppression.");
    }

    private static async Task VerifyPowerReadsAsync()
    {
        var clock = new Clock();
        var cache = new PowerReadbackCache(clock);
        var context = new PowerReadContext(ItsMode.Performance, 0, true, null, false, 0, 0);
        var reads = 0;
        PowerSettingsState Read() => new(++reads, 120, 95, 56, 10, 80, 85, 10, 25);
        var first = await cache.ReadAsync(context, Read);
        clock.Advance(140);
        Check(ReferenceEquals(first, await cache.ReadAsync(context, Read)), "Adjacent lock and overview reads did not share data.");
        await cache.ReadAsync(context, Read, canShare: _ => false);
        await cache.ReadAsync(context, Read, fresh: true);
        Check(reads == 3, "Corrective writes and post-write checks must re-read hardware.");
        clock.Advance(300);
        await cache.ReadAsync(context, Read);
        Check(reads == 4, "Expired power sample crossed a polling interval.");
        foreach (var changed in new[] { context with { ModeGeneration = 1 }, context with { OnAc = false },
                     context with { NvApi = true }, context with { GpuGeneration = 1 }, context with { LockRevision = 1 } })
        {
            await cache.ReadAsync(changed, Read);
            await cache.ReadAsync(context, Read);
        }
        Check(reads == 14, "Power samples must not cross mode, AC, driver or lock changes.");
        cache.Invalidate();
        await cache.ReadAsync(context, Read);
        try { await cache.ReadAsync(context, () => throw new TimeoutException(), fresh: true); }
        catch (TimeoutException) { }
        await cache.ReadAsync(context, Read);
        Check(reads == 16, "Invalidated or failed reads left a reusable sample.");
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
