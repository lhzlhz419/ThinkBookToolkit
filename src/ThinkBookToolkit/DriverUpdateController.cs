using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace ThinkBookToolkit;

internal sealed record DriverUpdateInstallPlan(
    Uri InstallerUri,
    string FileName,
    string Sha256,
    string Arguments,
    IReadOnlyList<int> SuccessExitCodes)
{
    public IReadOnlyList<int> CancelExitCodes { get; init; } = [];
    public bool UseBiosWizard { get; init; }
}

internal sealed record DriverUpdateItem(
    string PackageId,
    string Name,
    string Version,
    string CurrentVersion,
    string Category,
    string Severity,
    string RebootType,
    long SizeBytes,
    string ReleaseDate,
    bool IsUpdateRequired = true,
    DriverUpdateInstallPlan? InstallPlan = null,
    bool IsApplicable = true,
    bool IsInstalledStateKnown = true,
    bool CanInstall = true,
    string ApplicabilityWarning = "",
    bool FromFallbackCatalog = false)
{
    public bool IsRecommendedUpdate => !FromFallbackCatalog && IsApplicable && IsInstalledStateKnown && CanInstall && IsUpdateRequired;
    public bool IsFirmware => InstallPlan?.UseBiosWizard == true ||
        Category.Contains("BIOS", StringComparison.OrdinalIgnoreCase) || Category.Contains("firmware", StringComparison.OrdinalIgnoreCase) ||
        Name.Contains("BIOS", StringComparison.OrdinalIgnoreCase) || Name.Contains("firmware", StringComparison.OrdinalIgnoreCase);
}

internal sealed record DriverUpdateScanResult(
    string Status,
    IReadOnlyList<DriverUpdateItem> Updates,
    bool UsedFallbackCatalog = false);

internal sealed record DriverUpdateInstallResult(
    string Status,
    bool RebootNeeded,
    IReadOnlyList<string> FailedPackageIds)
{
    public IReadOnlyList<DriverInstallIssue> Issues { get; init; } = [];
}

internal sealed record DriverInstallIssue(string PackageId, int? ExitCode, bool DeclaredStop, bool BiosWizard, string? Detail = null, string? ChineseDetail = null)
{
    public string Format(bool chinese)
    {
        if (ExitCode is null) return $"{PackageId} · {(chinese ? ChineseDetail ?? Detail : Detail)}";
        var reason = (BiosWizard, ExitCode) switch
        {
            (true, 1701 or 1704) => chinese ? "已取消或退出联想向导" : "Lenovo wizard cancelled or closed",
            (true, 1702) => chinese ? "联想向导未检测到外接电源" : "Lenovo wizard did not detect AC power",
            (true, 1703) => chinese ? "联想向导未能加载刷写驱动" : "Lenovo wizard could not load the flash driver",
            _ when DeclaredStop => chinese ? "安装器已中止，请查看安装器提示" : "Installer stopped; see the installer's message",
            _ => chinese ? "安装器未完成" : "Installer did not complete"
        };
        return $"{PackageId} · {reason} ({ExitCode})";
    }
}

internal static class DriverUpdateController
{
    public static bool IsAvailable(out string detail) =>
        LenovoDriverCatalogService.IsAvailable(out detail);

    public static Task<DriverUpdateScanResult> ScanAsync(
        string language,
        CancellationToken cancellationToken = default) =>
        LenovoDriverCatalogService.ScanAsync(language, cancellationToken);

    public static Task<DriverUpdateInstallResult> InstallAsync(
        IReadOnlyCollection<DriverUpdateItem> updates,
        CancellationToken cancellationToken = default) =>
        LenovoDriverCatalogService.InstallAsync(updates, cancellationToken);

    internal static string FormatSize(long bytes)
    {
        if (bytes <= 0)
            return "—";
        var units = new[] { "B", "KB", "MB", "GB" };
        var value = (double)bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return value.ToString(
                   value >= 10 ? "0" : "0.0",
                   CultureInfo.InvariantCulture) +
               " " + units[index];
    }

    internal static string FormatRebootType(string rebootType, bool chinese)
    {
        var normalized = rebootType.Trim();
        if (normalized.Length == 0)
            return string.Empty;

        return normalized.ToLowerInvariant() switch
        {
            "0" or "noreboot" or "norebootrequired" =>
                chinese ? "无需重启" : "No restart",
            "1" or "rebootforced" =>
                chinese ? "必须重启" : "Restart required",
            "2" or "reserved" =>
                chinese ? "可能需要重启" : "Restart may be required",
            "3" or "rebootrequested" or "rebootrequired" =>
                chinese ? "需要重启" : "Restart required",
            "4" or "poweroffforced" or "shutdownrequested" =>
                chinese ? "需要关机" : "Shutdown required",
            "5" or "rebootdelayed" =>
                chinese ? "需要重启（可稍后）" :
                    "Restart required (can be deferred)",
            _ => normalized
        };
    }

    internal static bool RequiresRestart(string rebootType) =>
        rebootType.Trim().ToLowerInvariant() is not
            ("" or "0" or "noreboot" or "norebootrequired");
}
