using System;
using System.Threading.Tasks;

namespace ThinkBookToolkit;

// BIOS enumeration is driven by explicit invalidations, never by the sensor timer.
internal sealed class FirmwareRefreshPolicy(TimeProvider clock)
{
    private long _lastCheck = clock.GetTimestamp();
    private bool _review;
    private bool _required;

    internal void OnForeground()
    {
        if (clock.GetElapsedTime(_lastCheck) >= TimeSpan.FromSeconds(30))
            _review = true;
    }

    internal void OnTopologyChanged() => _review = true;

    internal void RequireCheck() => _required = true;

    internal async Task<bool> TakeAsync(Func<bool> gameRunning)
    {
        if (!_review && !_required) return false;
        var required = _required;
        _required = _review = false;
        if (!required)
        {
            try
            {
                if (await Task.Run(gameRunning)) return false;
            }
            catch (Exception ex)
            {
                ToolkitLog.Warning("Deferred firmware review because game detection failed: " + ex.Message);
                return false;
            }
        }
        _lastCheck = clock.GetTimestamp();
        return true;
    }
}
