using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;

namespace ThinkBookToolkit;

internal sealed record GpuDevicePresenceSnapshot(
    int Generation,
    IReadOnlyList<string> ActiveNames,
    bool Reliable)
{
    internal IReadOnlyList<string> ActiveInstanceIds { get; init; } = [];
    internal IReadOnlyList<string> PresentNames { get; init; } = [];
    internal bool HasNvidiaDevice { get; init; }

    public bool IsActive(string gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
            return false;
        if (!Reliable)
            return true;
        var normalized = GpuDevicePresenceDetector.Normalize(gpuName);
        return ActiveNames.Any(name =>
            GpuDevicePresenceDetector.Normalize(name).Contains(
                normalized,
                StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(
                GpuDevicePresenceDetector.Normalize(name),
                StringComparison.OrdinalIgnoreCase));
    }
}

internal static class GpuDevicePresenceDetector
{
    private static readonly object Sync = new();
    private static long _revision = -1;
    private static long _lastRefresh;
    private static GpuDevicePresenceSnapshot _snapshot = new(0, [], false);

    public static bool IsActive(string gpuName) => Capture().IsActive(gpuName);

    public static GpuDevicePresenceSnapshot Capture(bool force = false)
    {
        lock (Sync)
        {
            var revision = GraphicsDeviceNodes.Revision;
            var interval = GraphicsDeviceNodes.Watching && _snapshot.Reliable ? 5 : 1;
            if (!force && revision == _revision &&
                Stopwatch.GetElapsedTime(_lastRefresh) < TimeSpan.FromSeconds(interval))
                return _snapshot;

            _lastRefresh = Stopwatch.GetTimestamp();
            _revision = revision;
            try
            {
                var names = new List<string>();
                var presentNames = new List<string>();
                var ids = new List<string>();
                var nvidia = false;
                foreach (var id in GraphicsDeviceNodes.DisplayIds())
                {
                    if (!GraphicsDeviceNodes.TryLocate(id, out var node, out var problem)) continue;
                    var name = GraphicsDeviceNodes.DisplayName(node);
                    if (name.Length > 0) presentNames.Add(name);
                    nvidia |= id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ||
                              name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                    if (problem != 0) continue;
                    ids.Add(id);
                    if (name.Length > 0) names.Add(name);
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                ids.Sort(StringComparer.OrdinalIgnoreCase);
                var changed = !_snapshot.ActiveInstanceIds.SequenceEqual(ids, StringComparer.OrdinalIgnoreCase) ||
                              !_snapshot.ActiveNames.SequenceEqual(names, StringComparer.OrdinalIgnoreCase);
                _snapshot = new(_snapshot.Generation + (changed ? 1 : 0), names.ToArray(), true)
                {
                    ActiveInstanceIds = ids.ToArray(),
                    PresentNames = presentNames.ToArray(),
                    HasNvidiaDevice = nvidia
                };
                if (changed)
                    ToolkitLog.Info("Active display adapters changed: " +
                        (names.Count == 0 ? "none detected" : string.Join(", ", names)));
            }
            catch (Exception ex)
            {
                _snapshot = _snapshot with { Reliable = false };
                ToolkitLog.Warning("Display-adapter presence check failed: " + ex.Message);
            }
            return _snapshot;
        }
    }

    internal static string Normalize(string value) => value
        .Replace("NVIDIA", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("GeForce", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("Laptop GPU", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim();
}
