using System;
using System.Threading.Tasks;

namespace ThinkBookToolkit;

internal readonly record struct PowerReadContext(
    ItsMode Mode, int ModeGeneration, bool? OnAc, BetaCpuPowerKind? CpuBackend,
    bool NvApi, long GpuGeneration, long LockRevision);

// Callers already serialize hardware access with _powerSettingsGate. Only
// adjacent consumers may share a sample, never two consecutive timer ticks.
internal sealed class PowerReadbackCache(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMilliseconds(300);
    private PowerReadContext _context;
    private PowerSettingsState? _sample;
    private long _started;
    private long _revision;

    internal void Invalidate()
    {
        _revision++;
        _sample = null;
    }

    internal async Task<PowerSettingsState> ReadAsync(PowerReadContext context,
        Func<PowerSettingsState> read, bool fresh = false, Func<PowerSettingsState, bool>? canShare = null)
    {
        if (!fresh && _sample is { } recent && _context == context && clock.GetElapsedTime(_started) < Lifetime &&
            (canShare is null || canShare(recent)))
            return recent;

        Invalidate();
        var revision = _revision;
        var started = clock.GetTimestamp();
        var result = await Task.Run(read);
        if (_revision == revision)
        {
            _context = context;
            _started = started;
            _sample = result;
        }
        return result;
    }
}
