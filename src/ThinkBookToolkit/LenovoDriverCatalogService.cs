using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace ThinkBookToolkit;

internal sealed record DriverCatalogEntry(
    Uri DescriptorUri,
    string Category,
    string Sha256);

internal sealed record InstalledDriverSnapshot(
    IReadOnlyList<string> HardwareIds,
    string Version,
    DateTime? Date);

internal sealed record DriverSystemSnapshot(
    int WindowsBuild,
    string BiosVersion,
    IReadOnlyList<InstalledDriverSnapshot> Drivers,
    string? EditionId = null);

internal static class LenovoDriverCatalogService
{
    private enum RuleTruth
    {
        False,
        True,
        Unknown
    }

    private const string DownloadHost = "download.lenovo.com";
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim DownloadGate = new(8, 8);
    private static readonly ConcurrentDictionary<string, byte> UnknownRules =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsAvailable(out string detail)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.OSVersion.Version.Major < 10)
        {
            detail = "The independent Lenovo catalog scanner requires Windows 10 or later.";
            return false;
        }
        if (!TryGetMachineType(out var machineType))
        {
            detail = "无法从产品编号读取 Lenovo Machine Type";
            return false;
        }
        detail = $"内置 Lenovo 公共目录扫描器可用（Machine Type {machineType}），无需 Lenovo System Update DLL";
        return true;
    }

    public static async Task<DriverUpdateScanResult> ScanAsync(
        string language,
        CancellationToken cancellationToken)
    {
        if (!TryGetMachineType(out var machineType))
            throw new NotSupportedException(
                "Lenovo Machine Type could not be determined from the product number.");

        var stopwatch = Stopwatch.StartNew();
        var snapshot = await Task.Run(CaptureSystemSnapshot, cancellationToken);
        var snapshotAt = stopwatch.Elapsed;
        var (entries, fallback) = await ReadCatalogAsync(machineType, snapshot.WindowsBuild, DownloadBytesAsync, cancellationToken);
        var catalogAt = stopwatch.Elapsed;
        ToolkitLog.Info(
            $"Lenovo catalog downloaded and parsed: {entries.Count} descriptors; " +
            $"elapsed={catalogAt.TotalMilliseconds:0} ms.");

        ToolkitLog.Info(
            $"Driver system snapshot captured: {snapshot.Drivers.Count} devices; " +
            $"Windows build={snapshot.WindowsBuild}; Win11 fallback={fallback}; step={snapshotAt.TotalMilliseconds:0} ms.");

        var tasks = entries.Select(entry => ReadCandidateAsync(
            entry,
            snapshot,
            language,
            fallback,
            cancellationToken));
        var candidates = (await Task.WhenAll(tasks))
            .Where(item => item is not null)
            .Cast<DriverUpdateItem>()
            .OrderBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var finishedAt = stopwatch.Elapsed;
        ToolkitLog.Info(
            "Independent Lenovo driver scan completed: " +
            $"{candidates.Count(item => item.IsRecommendedUpdate)} update(s), " +
            $"{candidates.Count(item => item.IsInstalledStateKnown && !item.IsUpdateRequired)} installed item(s); " +
            $"{candidates.Count(item => !item.IsApplicable || !item.CanInstall)} package(s) with applicability notices; " +
            $"descriptor step={(finishedAt - catalogAt).TotalMilliseconds:0} ms; " +
            $"total={finishedAt.TotalMilliseconds:0} ms.");
        return new("Success", candidates, fallback);
    }

    internal static async Task<(IReadOnlyList<DriverCatalogEntry> Entries, bool Fallback)> ReadCatalogAsync(
        string machineType, int windowsBuild, Func<Uri, CancellationToken, Task<byte[]>> download, CancellationToken token)
    {
        async Task<IReadOnlyList<DriverCatalogEntry>> Read(string os)
        {
            var uri = ValidateLenovoUri(new Uri($"https://{DownloadHost}/catalog/{machineType}_{os}.xml"));
            return ParseCatalog(DecodeXml(await download(uri, token)));
        }
        if (windowsBuild >= 22000)
            return (await Read("Win11"), false);
        try
        {
            var entries = await Read("Win10");
            if (entries.Count > 0)
                return (entries, false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Lenovo serves both HTTP not-found and valid zero-package catalogs.
        }
        token.ThrowIfCancellationRequested();
        return (await Read("Win11"), true);
    }

    public static async Task<DriverUpdateInstallResult> InstallAsync(
        IReadOnlyCollection<DriverUpdateItem> updates,
        CancellationToken cancellationToken)
    {
        if (updates.Count == 0)
            throw new ArgumentException(
                "At least one update must be selected.",
                nameof(updates));

        var issues = new List<DriverInstallIssue>();
        var rebootNeeded = false;
        // Interactive firmware utilities may reboot the machine themselves.
        foreach (var update in updates.OrderBy(item => item.InstallPlan?.UseBiosWizard == true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var issue = await DownloadAndInstallAsync(update, cancellationToken);
                if (issue is not null)
                {
                    issues.Add(issue);
                    ToolkitLog.Warning("Lenovo update: " + issue.Format(false));
                    continue;
                }
                rebootNeeded |= DriverUpdateController.RequiresRestart(
                    update.RebootType);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                issues.Add(new(update.PackageId, null, false, false, ex.Message));
                ToolkitLog.Error(
                    $"Independent Lenovo update {update.PackageId} failed.",
                    ex);
            }
        }
        return new(
            issues.Count == 0 ? "Success" : "PartialFailure",
            rebootNeeded,
            issues.Select(issue => issue.PackageId).ToArray()) { Issues = issues };
    }

    internal static DriverInstallIssue? ClassifyInstallerExit(DriverUpdateItem update, int exitCode)
    {
        var plan = update.InstallPlan!;
        return plan.SuccessExitCodes.Contains(exitCode) ? null :
            new(update.PackageId, exitCode, plan.CancelExitCodes.Contains(exitCode), plan.UseBiosWizard);
    }

    internal static IReadOnlyList<DriverCatalogEntry> ParseCatalog(
        string catalogXml)
    {
        var result = new List<DriverCatalogEntry>();
        var document = XDocument.Parse(catalogXml, LoadOptions.None);
        var root = document.Root;
        if (root?.Name != "packages") throw new InvalidDataException("Invalid Lenovo catalog root.");
        foreach (var package in root.Elements("package"))
        {
            var location = package.Element("location")?.Value.Trim();
            var category = package.Element("category")?.Value.Trim();
            var checksum = package.Element("checksum")?.Value.Trim();
            if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) ||
                string.IsNullOrWhiteSpace(category) ||
                !IsSha256(checksum))
            {
                continue;
            }
            result.Add(new(
                ValidateLenovoUri(uri),
                category,
                checksum!.ToUpperInvariant()));
        }
        if (result.Count == 0 && (root.HasElements || root.Attribute("count")?.Value.Trim() != "0"))
            throw new InvalidDataException("No readable packages in the Lenovo catalog.");
        return result;
    }

    internal static DriverUpdateItem? ParseDescriptor(
        string descriptorXml,
        Uri descriptorUri,
        string category,
        DriverSystemSnapshot snapshot,
        string language,
        bool includeFiltered = false,
        bool fromFallbackCatalog = false)
    {
        var document = XDocument.Parse(
            descriptorXml,
            LoadOptions.PreserveWhitespace);
        var package = document.Root;
        if (package is null ||
            !package.Name.LocalName.Equals("Package", StringComparison.Ordinal))
        {
            return null;
        }

        var hidden = bool.TryParse(package.Attribute("hide")?.Value, out var hide) && hide;
        if (hidden && !includeFiltered) return null;
        var packageId = package.Attribute("id")?.Value.Trim();
        var version = package.Attribute("version")?.Value.Trim();
        if (string.IsNullOrWhiteSpace(packageId) ||
            string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var dependency = EvaluateContainer(
            Child(package, "Dependencies"),
            snapshot);
        var detectNode = Child(package, "DetectInstall");
        var detected = detectNode is null
            ? RuleTruth.False
            : EvaluateContainer(detectNode, snapshot);
        if (!includeFiltered && (dependency != RuleTruth.True ||
            detected == RuleTruth.Unknown))
        {
            return null;
        }

        var title = LocalizedDescription(
            Child(package, "Title"),
            language);
        if (string.IsNullOrWhiteSpace(title))
            title = package.Attribute("name")?.Value ?? packageId;

        var installer = ParseInstallPlan(package, descriptorUri);
        if (installer is null && !includeFiltered)
            return null;

        var chinese = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var warnings = new List<string>();
        if (fromFallbackCatalog)
            warnings.Add(chinese
                ? $"该机型没有 Windows 10 目录。本包来自 Windows 11 目录，与当前 Windows 10（Build {snapshot.WindowsBuild}）的兼容性未经确认，谨慎安装。"
                : $"No Windows 10 catalog exists for this model. This Windows 11 catalog package has unconfirmed compatibility with Windows 10 (build {snapshot.WindowsBuild}). Install with caution.");
        var dependencies = Child(package, "Dependencies");
        var windowsRules = dependencies?.DescendantsAndSelf()
            .Where(node => node.Name.LocalName == "_WindowsBuildVersion").ToArray() ?? [];
        var windowsMismatch = dependency != RuleTruth.True && windowsRules.Any(node =>
            EvaluateRule(node, snapshot) == RuleTruth.False);
        var nonWindowsDependency = dependency;
        if (windowsMismatch && dependencies is not null)
        {
            var relaxed = new XElement(dependencies);
            // Evaluate the remaining prerequisites to explain mixed mismatches.
            // This does not change the package's actual applicability result.
            foreach (var node in relaxed.Descendants().Where(node =>
                         node.Name.LocalName == "_WindowsBuildVersion" &&
                         !node.Ancestors().Any(parent => parent.Name.LocalName == "Not") &&
                         EvaluateRule(node, snapshot) == RuleTruth.False).ToArray())
                node.ReplaceWith(new XElement("And"));
            nonWindowsDependency = EvaluateContainer(relaxed, snapshot);
            var declared = string.Join(" / ", windowsRules.SelectMany(node => node.Elements())
                .Where(node => node.Name.LocalName == "Version")
                .Select(node => node.Value.Trim().Replace("^", chinese ? " 及以上" : " or later"))
                .Distinct());
            warnings.Add(chinese
                ? $"只声明支持 Windows Build {declared} 系统，未声明支持当前 Windows Build {snapshot.WindowsBuild} 系统，谨慎安装。"
                : $"Only declares support for Windows Build {declared}; support for the current Windows Build {snapshot.WindowsBuild} is not declared. Install with caution.");
        }
        if (nonWindowsDependency != RuleTruth.True)
            warnings.Add(nonWindowsDependency == RuleTruth.Unknown
                ? (chinese ? "部分适用条件无法判断，不能安装。" : "Some applicability conditions could not be evaluated; installation is unavailable.")
                : (chinese ? "硬件、BIOS 或其他安装前置条件不满足，谨慎安装；确认后可单独安装。" : "Hardware, BIOS, or other installation prerequisites are not met. Install with caution; individual installation is available after confirmation."));
        var biosLevels = dependencies?.DescendantsAndSelf()
            .Where(node => node.Name.LocalName == "_Bios" && EvaluateRule(node, snapshot) == RuleTruth.False)
            .SelectMany(node => node.Elements()).Where(node => node.Name.LocalName == "Level")
            .Select(node => node.Value.Trim()).Distinct().ToArray() ?? [];
        if (dependency != RuleTruth.True && biosLevels.Length > 0)
            warnings.Add(chinese
                ? $"目录声明的 BIOS 前置版本：{string.Join(" / ", biosLevels)}；当前 BIOS：{snapshot.BiosVersion}。"
                : $"Declared prerequisite BIOS versions: {string.Join(" / ", biosLevels)}; current BIOS: {snapshot.BiosVersion}.");
        bool RuleIsKnown(XElement rule) => rule.Name.LocalName is "And" or "Or" or "Not"
            ? rule.Elements().All(RuleIsKnown)
            : EvaluateRule(rule, snapshot) != RuleTruth.Unknown;
        var dependencyKnown = dependency == RuleTruth.True || (dependency != RuleTruth.Unknown &&
            (dependencies?.Elements().All(RuleIsKnown) ?? true));
        if (!dependencyKnown && nonWindowsDependency != RuleTruth.Unknown)
            warnings.Add(chinese ? "另有适用条件无法判断，不能安装。" : "Other applicability conditions are unknown; installation is unavailable.");
        if (detected == RuleTruth.Unknown)
            warnings.Add(chinese ? "无法确认已安装状态，不能安装。" : "Installed state is unknown; installation is unavailable.");
        if (hidden)
            warnings.Add(chinese ? "联想目录将此项目标记为隐藏，不能安装。" : "Lenovo marks this package as hidden; installation is unavailable.");
        if (installer is null)
            warnings.Add(chinese ? "安装命令或安装文件校验信息不受支持，不能安装。" : "The installation command or checksum metadata is unsupported; installation is unavailable.");

        var releaseDate = Child(package, "ReleaseDate")?.Value.Trim() ??
                          string.Empty;
        var size = Descendants(package, "Installer")
            .SelectMany(element => element.Elements())
            .Where(element => element.Name.LocalName == "File")
            .Select(element => ParseLong(Child(element, "Size")?.Value))
            .Sum();
        var severity = package.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Severity")?
            .Attribute("type")?.Value switch
        {
            "1" => "Critical",
            "2" => "Recommended",
            "3" => "Optional",
            _ => string.Empty
        };
        var reboot = package.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Reboot")?
            .Attribute("type")?.Value ?? string.Empty;
        return new(
            packageId,
            title,
            version,
            ResolveInstalledVersion(detectNode, snapshot),
            category,
            severity,
            reboot,
            size,
            NormalizeDate(releaseDate),
            IsUpdateRequired: detected != RuleTruth.True,
            InstallPlan: installer,
            IsApplicable: dependency == RuleTruth.True && !hidden,
            IsInstalledStateKnown: detected != RuleTruth.Unknown,
            CanInstall: dependencyKnown && detected != RuleTruth.Unknown && !hidden && installer is not null,
            ApplicabilityWarning: string.Join("\n", warnings),
            FromFallbackCatalog: fromFallbackCatalog);
    }

    internal static bool HardwareIdMatches(string installed, string expected)
    {
        var left = NormalizeHardwareId(installed);
        var right = NormalizeHardwareId(expected);
        if (left.Length == 0 || right.Length == 0)
            return false;
        return left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
               left.StartsWith(right + "&", StringComparison.OrdinalIgnoreCase) ||
               left.Contains("\\" + right, StringComparison.OrdinalIgnoreCase) ||
               left.Contains(right, StringComparison.OrdinalIgnoreCase);
    }

    internal static int CompareVersions(string left, string right)
    {
        var leftParts = VersionParts(left);
        var rightParts = VersionParts(right);
        var length = Math.Max(leftParts.Count, rightParts.Count);
        for (var index = 0; index < length; index++)
        {
            var leftValue = index < leftParts.Count ? leftParts[index] : 0;
            var rightValue = index < rightParts.Count ? rightParts[index] : 0;
            var comparison = leftValue.CompareTo(rightValue);
            if (comparison != 0)
                return comparison;
        }
        return 0;
    }

    private static async Task<DriverUpdateItem?> ReadCandidateAsync(
        DriverCatalogEntry entry,
        DriverSystemSnapshot snapshot,
        string language,
        bool fromFallbackCatalog,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await ReadDescriptorAsync(entry, cancellationToken);
            return ParseDescriptor(
                DecodeXml(bytes),
                entry.DescriptorUri,
                entry.Category,
                snapshot,
                language,
                includeFiltered: true,
                fromFallbackCatalog: fromFallbackCatalog);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ToolkitLog.Warning(
                $"Lenovo descriptor {entry.DescriptorUri.AbsolutePath} was skipped: {ex.Message}");
            return null;
        }
    }

    private static async Task<byte[]> ReadDescriptorAsync(
        DriverCatalogEntry entry,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(CacheDirectory(), "descriptors");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, entry.Sha256 + ".xml");
        if (File.Exists(path))
        {
            var cached = await File.ReadAllBytesAsync(path, cancellationToken);
            // The cache key is the SHA-256 published by the freshly downloaded
            // catalog. Signature verification was required before this exact
            // content-addressed file was first stored.
            if (HashMatches(cached, entry.Sha256))
                return cached;
        }

        await DownloadGate.WaitAsync(cancellationToken);
        try
        {
            var bytes = await DownloadBytesAsync(
                entry.DescriptorUri,
                cancellationToken);
            if (!HashMatches(bytes, entry.Sha256))
                throw new InvalidDataException(
                    "The descriptor SHA-256 does not match the Lenovo catalog.");
            if (!VerifyDescriptorSignature(bytes))
                throw new InvalidDataException(
                    "The Lenovo descriptor XML signature is invalid.");
            var temporary = path + ".download";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, path, overwrite: true);
            return bytes;
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static DriverUpdateInstallPlan? ParseInstallPlan(
        XElement package,
        Uri descriptorUri)
    {
        var installerFile = Descendants(package, "Installer")
            .SelectMany(element => element.Elements())
            .FirstOrDefault(element => element.Name.LocalName == "File");
        var fileName = Child(installerFile, "Name")?.Value.Trim();
        var sha256 = Child(installerFile, "CRC")?.Value.Trim();
        var install = Child(package, "Install");
        var commandLine = install?.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Cmdline")?
            .Value.Trim();
        if (string.IsNullOrWhiteSpace(fileName) ||
            Path.GetFileName(fileName) != fileName ||
            !IsSha256(sha256) ||
            string.IsNullOrWhiteSpace(commandLine) ||
            !string.Equals(
                install?.Attribute("type")?.Value,
                "cmd",
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefix = "%PACKAGEPATH%\\" + fileName;
        var quotedPrefix = "\"" + prefix + "\"";
        string arguments;
        if (commandLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            arguments = commandLine[prefix.Length..].TrimStart();
        else if (commandLine.StartsWith(
                     quotedPrefix,
                     StringComparison.OrdinalIgnoreCase))
            arguments = commandLine[quotedPrefix.Length..].TrimStart();
        else
            return null;

        static int[] ExitCodes(string? csv) => (csv ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries |
                        StringSplitOptions.TrimEntries)
            .Select(value => int.TryParse(
                value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var result) ? (int?)result : null)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .Distinct()
            .ToArray();
        var successCodes = ExitCodes(install?.Attribute("rc")?.Value);
        if (successCodes.Length == 0)
            successCodes = [0];

        // Lenovo's R2CN61WW README documents launching this signed EXE without
        // arguments. Its silent mode maps distinct flash errors to the same 259.
        bool useWizard = fileName.Equals("r2cn61ww.exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(package.Attribute("id")?.Value, "r2cn61ww", StringComparison.OrdinalIgnoreCase) &&
            arguments.Equals("-s", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(sha256, "7C4C3D62F4A2D6FE3F667511AEA5497A08B0764F60A5338A57F6C992E8108D16", StringComparison.OrdinalIgnoreCase);
        return new(
            ValidateLenovoUri(new Uri(descriptorUri, fileName)),
            fileName,
            sha256!.ToUpperInvariant(),
            arguments,
            successCodes) { CancelExitCodes = ExitCodes(install?.Attribute("rccancel")?.Value), UseBiosWizard = useWizard };
    }

    // This release's platform.ini enables both AC and battery checks and
    // requires BatteryLifePercent to be strictly greater than BatteryBound=30.
    internal static DriverInstallIssue? CheckBiosPower(DriverUpdateItem update,
        (bool? OnAc, bool? HasBattery, int? ChargePercent) power)
    {
        if (update.InstallPlan?.UseBiosWizard != true) return null;
        var (onAc, present, percent) = power;
        if (present == false)
            return new(update.PackageId, null, false, true, "Lenovo requires a connected battery.", "联想要求连接电池。");
        if (percent is <= 30)
            return new(update.PackageId, null, false, true,
                $"Battery at {percent}%. Connect AC and charge to at least 31% before installing.",
                $"当前电量 {percent}%。请接通电源，充至至少 31% 后再安装。");
        if (onAc == false)
            return new(update.PackageId, null, false, true, "Connect AC power before installing.", "请接通外接电源后再安装。");
        return null; // Unknown readings are checked by the Lenovo wizard itself.
    }

    private static async Task<DriverInstallIssue?> DownloadAndInstallAsync(
        DriverUpdateItem update,
        CancellationToken cancellationToken)
    {
        if (!update.CanInstall)
            throw new InvalidOperationException("This package does not meet its installation prerequisites.");
        var plan = update.InstallPlan ?? throw new InvalidOperationException(
            "The update has no validated installation plan.");
        if (plan.UseBiosWizard && CheckBiosPower(update, BatteryInformationReader.ReadSystemPowerStatus()) is { } powerIssue)
            return powerIssue;
        var packageDirectory = Path.Combine(
            CacheDirectory(),
            "packages",
            SafePathPart(update.PackageId),
            SafePathPart(update.Version));
        Directory.CreateDirectory(packageDirectory);
        var installerPath = Path.Combine(packageDirectory, plan.FileName);
        if (!File.Exists(installerPath) ||
            !await HashMatchesFileAsync(
                installerPath,
                plan.Sha256,
                cancellationToken))
        {
            var temporary = installerPath + ".download";
            await DownloadFileAsync(
                plan.InstallerUri,
                temporary,
                cancellationToken);
            if (!await HashMatchesFileAsync(
                    temporary,
                    plan.Sha256,
                    cancellationToken))
                throw new InvalidDataException(
                    "The installer SHA-256 does not match the Lenovo descriptor.");
            File.Move(temporary, installerPath, overwrite: true);
        }

        VerifyInstallerTrust(installerPath);
        if (plan.UseBiosWizard && CheckBiosPower(update, BatteryInformationReader.ReadSystemPowerStatus()) is { } changedPower)
            return changedPower;
        var start = CreateInstallerStartInfo(plan, installerPath);
        ToolkitLog.Info($"Launching validated Lenovo installer for {update.PackageId} ({(plan.UseBiosWizard ? "official wizard" : "catalog command")}).");
        return ClassifyInstallerExit(update, await RunInstallerAsync(start, update.IsFirmware, cancellationToken));
    }

    internal static ProcessStartInfo CreateInstallerStartInfo(DriverUpdateInstallPlan plan, string installerPath)
    {
        var packageDirectory = Path.GetDirectoryName(installerPath)!;
        var arguments = plan.UseBiosWizard ? "" : plan.Arguments
            .Replace(
                "%PACKAGEPATH%\\TMP",
                Quote(Path.Combine(packageDirectory, "TMP")),
                StringComparison.OrdinalIgnoreCase)
            .Replace(
                "%PACKAGEPATH%",
                Quote(packageDirectory),
                StringComparison.OrdinalIgnoreCase);
        return new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = arguments,
            WorkingDirectory = packageDirectory,
            UseShellExecute = false,
            CreateNoWindow = !plan.UseBiosWizard
        };
    }

    internal static async Task<int> RunInstallerAsync(ProcessStartInfo start, bool firmware, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException(
            "The validated Lenovo installer did not start.");
        try
        {
            // Once launched, only the vendor utility can safely stop a flash.
            await process.WaitForExitAsync(firmware ? CancellationToken.None : cancellationToken);
        }
        catch (OperationCanceledException) when (!firmware)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            throw;
        }
        return process.ExitCode;
    }

    private static DriverSystemSnapshot CaptureSystemSnapshot()
    {
        var devices = new Dictionary<string, HashSet<string>>(
            StringComparer.OrdinalIgnoreCase);
        using (var searcher = new ManagementObjectSearcher(
                   "SELECT DeviceID, HardwareID, CompatibleID FROM Win32_PnPEntity"))
        using (var results = searcher.Get())
        {
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var deviceId = Convert.ToString(item["DeviceID"]);
                    if (string.IsNullOrWhiteSpace(deviceId))
                        continue;
                    var ids = devices.TryGetValue(deviceId, out var existing)
                        ? existing
                        : devices[deviceId] = new(
                            StringComparer.OrdinalIgnoreCase);
                    ids.Add(deviceId);
                    AddStrings(ids, item["HardwareID"]);
                    AddStrings(ids, item["CompatibleID"]);
                }
            }
        }

        var drivers = new List<InstalledDriverSnapshot>();
        using (var searcher = new ManagementObjectSearcher(
                   "SELECT DeviceID, DriverVersion, DriverDate FROM Win32_PnPSignedDriver"))
        using (var results = searcher.Get())
        {
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var deviceId = Convert.ToString(item["DeviceID"]);
                    if (string.IsNullOrWhiteSpace(deviceId))
                        continue;
                    var ids = devices.TryGetValue(deviceId, out var existing)
                        ? existing.ToArray()
                        : [deviceId];
                    drivers.Add(new(
                        ids,
                        Convert.ToString(item["DriverVersion"]) ?? string.Empty,
                        ParseWmiDate(Convert.ToString(item["DriverDate"]))));
                }
            }
        }
        return new(
            Environment.OSVersion.Version.Build,
            DeviceModelDetector.CurrentIdentity.BiosVersion,
            drivers, Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", null) as string);
    }

    private static RuleTruth EvaluateContainer(
        XElement? container,
        DriverSystemSnapshot snapshot)
    {
        if (container is null)
            return RuleTruth.True;
        var rules = container.Elements()
            .Where(element => element.Name.LocalName != "Comment")
            .ToArray();
        if (rules.Length == 0)
            return RuleTruth.True;
        return rules.Length == 1
            ? EvaluateRule(rules[0], snapshot)
            : CombineAnd(rules.Select(rule => EvaluateRule(rule, snapshot)));
    }

    private static RuleTruth EvaluateRule(
        XElement rule,
        DriverSystemSnapshot snapshot)
    {
        switch (rule.Name.LocalName)
        {
            case "And":
                return CombineAnd(rule.Elements().Select(child =>
                    EvaluateRule(child, snapshot)));
            case "Or":
                return CombineOr(rule.Elements().Select(child =>
                    EvaluateRule(child, snapshot)));
            case "Not":
                return Negate(EvaluateContainer(rule, snapshot));
            case "_OS":
                if (snapshot.WindowsBuild < 10240) return RuleTruth.Unknown;
                var systems = rule.Elements().Where(element => element.Name.LocalName == "OS")
                    .Select(element => element.Value.Trim()).Where(value => value.Length > 0).ToArray();
                if (systems.Length == 0) return RuleTruth.Unknown;
                var currentSystem = snapshot.WindowsBuild >= 22000 ? "WIN11" : "WIN10";
                return CombineOr(systems.Select(system =>
                {
                    var name = system.Trim().ToUpperInvariant();
                    if (name.EndsWith(".*", StringComparison.Ordinal)) name = name[..^2];
                    if (name == currentSystem) return RuleTruth.True;
                    if (!name.StartsWith(currentSystem + "-", StringComparison.Ordinal)) return RuleTruth.False;
                    if (snapshot.EditionId is null) return RuleTruth.Unknown;
                    var edition = name[(currentSystem.Length + 1)..] switch
                    {
                        "ENT" => "Enterprise",
                        "PRO" => "Professional",
                        _ => null
                    };
                    if (edition is null) return RuleTruth.Unknown;
                    return string.Equals(snapshot.EditionId, edition, StringComparison.OrdinalIgnoreCase)
                        ? RuleTruth.True : RuleTruth.False;
                }));
            case "_WindowsBuildVersion":
                var versions = rule.Elements().Where(element => element.Name.LocalName == "Version").ToArray();
                return versions.Length == 0 ? RuleTruth.Unknown :
                    CombineOr(versions.Select(element => EvaluateWindowsBuild(element.Value, snapshot.WindowsBuild)));
            case "_PnPID":
                return snapshot.Drivers.Any(driver =>
                           driver.HardwareIds.Any(id =>
                               HardwareIdMatches(id, rule.Value)))
                    ? RuleTruth.True
                    : RuleTruth.False;
            case "_Driver":
                return EvaluateDriverRule(rule, snapshot);
            case "_Bios":
                return rule.Elements()
                    .Where(element => element.Name.LocalName == "Level")
                    .Select(element => element.Value.Trim())
                    .Any(level => WildcardPrefixMatches(
                        snapshot.BiosVersion,
                        level))
                    ? RuleTruth.True
                    : RuleTruth.False;
            case "Comment":
                return RuleTruth.True;
            default:
                if (UnknownRules.TryAdd(rule.Name.LocalName, 0))
                {
                    ToolkitLog.Warning(
                        $"Independent Lenovo scanner does not evaluate rule {rule.Name.LocalName}; affected packages are skipped.");
                }
                return RuleTruth.Unknown;
        }
    }

    private static RuleTruth EvaluateWindowsBuild(string value, int currentBuild)
    {
        var text = value.Trim();
        var minimum = text.EndsWith('^');
        var digits = minimum ? text[..^1].Trim() : text;
        if (currentBuild <= 0 || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var requiredBuild) ||
            requiredBuild <= 0)
            return RuleTruth.Unknown;
        return (minimum ? currentBuild >= requiredBuild : currentBuild == requiredBuild) ? RuleTruth.True : RuleTruth.False;
    }

    private static RuleTruth EvaluateDriverRule(
        XElement rule,
        DriverSystemSnapshot snapshot)
    {
        var hardwareIds = rule.Elements()
            .Where(element => element.Name.LocalName == "HardwareID")
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();
        var matches = snapshot.Drivers
            .Where(driver => hardwareIds.Any(expected =>
                driver.HardwareIds.Any(installed =>
                    HardwareIdMatches(installed, expected))))
            .ToArray();
        if (matches.Length == 0)
            return RuleTruth.False;

        var required = rule.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Version")?
            .Value;
        if (string.IsNullOrWhiteSpace(required))
            return RuleTruth.True;
        required = MinimumVersion(required);
        return matches.Any(driver =>
                   !string.IsNullOrWhiteSpace(driver.Version) &&
                   CompareVersions(driver.Version, required) >= 0)
            ? RuleTruth.True
            : RuleTruth.False;
    }

    private static string ResolveInstalledVersion(
        XElement? detectNode,
        DriverSystemSnapshot snapshot)
    {
        if (detectNode is null)
            return string.Empty;
        if (detectNode.DescendantsAndSelf().Any(element =>
                element.Name.LocalName == "_Bios"))
            return snapshot.BiosVersion;

        var versions = new List<string>();
        foreach (var driverRule in detectNode.DescendantsAndSelf().Where(
                     element => element.Name.LocalName == "_Driver"))
        {
            var expected = driverRule.Elements()
                .Where(element => element.Name.LocalName == "HardwareID")
                .Select(element => element.Value.Trim())
                .ToArray();
            versions.AddRange(snapshot.Drivers
                .Where(driver => expected.Any(id =>
                    driver.HardwareIds.Any(installed =>
                        HardwareIdMatches(installed, id))))
                .Select(driver => driver.Version)
                .Where(version => !string.IsNullOrWhiteSpace(version)));
        }
        return versions.OrderByDescending(
                version => version,
                Comparer<string>.Create(CompareVersions))
            .FirstOrDefault() ?? string.Empty;
    }

    private static RuleTruth CombineAnd(IEnumerable<RuleTruth> values)
    {
        var unknown = false;
        foreach (var value in values)
        {
            if (value == RuleTruth.False)
                return RuleTruth.False;
            unknown |= value == RuleTruth.Unknown;
        }
        return unknown ? RuleTruth.Unknown : RuleTruth.True;
    }

    private static RuleTruth CombineOr(IEnumerable<RuleTruth> values)
    {
        var unknown = false;
        foreach (var value in values)
        {
            if (value == RuleTruth.True)
                return RuleTruth.True;
            unknown |= value == RuleTruth.Unknown;
        }
        return unknown ? RuleTruth.Unknown : RuleTruth.False;
    }

    private static RuleTruth Negate(RuleTruth value) => value switch
    {
        RuleTruth.True => RuleTruth.False,
        RuleTruth.False => RuleTruth.True,
        _ => RuleTruth.Unknown
    };

    private static async Task<byte[]> DownloadBytesAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        ValidateLenovoUri(uri);
        using var response = await Http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static async Task DownloadFileAsync(
        Uri uri,
        string path,
        CancellationToken cancellationToken)
    {
        ValidateLenovoUri(uri);
        using var response = await Http.GetAsync(
            uri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(
            cancellationToken);
        await using var target = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);
        await source.CopyToAsync(target, cancellationToken);
    }

    private static bool VerifyDescriptorSignature(byte[] bytes)
    {
        try
        {
            var xml = new XmlDocument { PreserveWhitespace = true };
            using var stream = new MemoryStream(bytes, writable: false);
            xml.Load(stream);
            var signature = xml.GetElementsByTagName(
                    "Signature",
                    SignedXml.XmlDsigNamespaceUrl)
                .OfType<XmlElement>()
                .FirstOrDefault();
            if (signature is null)
                return false;
            var signedXml = new SignedXml(xml);
            signedXml.LoadXml(signature);
            foreach (KeyInfoClause clause in signedXml.KeyInfo)
            {
                if (clause is not KeyInfoX509Data data)
                    continue;
                if (data.Certificates is null)
                    continue;
                foreach (var certificateValue in data.Certificates)
                {
                    using var certificate = certificateValue switch
                    {
                        X509Certificate2 value => new X509Certificate2(value),
                        X509Certificate value => new X509Certificate2(value),
                        _ => null
                    };
                    if (certificate is null ||
                        !certificate.Subject.Contains(
                            "O=Lenovo",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (signedXml.CheckSignature(certificate, true))
                        return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static void VerifyInstallerTrust(string path)
    {
        if (WinVerifyTrust(path) != 0)
            throw new InvalidDataException(
                "Windows could not validate the installer Authenticode signature.");
#pragma warning disable SYSLIB0057
        using var certificate = new X509Certificate2(
            X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        if (!certificate.Subject.Contains(
                "O=Lenovo",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "The installer is not signed by Lenovo.");
        }
    }

    private static int WinVerifyTrust(string path)
    {
        var fileInfo = new WinTrustFileInfo(path);
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf(fileInfo));
        try
        {
            Marshal.StructureToPtr(fileInfo, filePointer, false);
            var data = new WinTrustData(filePointer);
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            return WinVerifyTrust(
                new IntPtr(-1),
                ref action,
                ref data);
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePointer);
            Marshal.FreeHGlobal(filePointer);
            fileInfo.Dispose();
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"ThinkBookToolkit/{ApplicationUpdateService.CurrentVersionText}");
        return client;
    }

    private static bool TryGetMachineType(out string machineType)
    {
        var product = DeviceModelDetector.CurrentIdentity.ProductNumber
            .Trim()
            .ToUpperInvariant();
        machineType = product.Length >= 4 ? product[..4] : string.Empty;
        return machineType.Length == 4 && machineType.All(char.IsLetterOrDigit);
    }

    private static string CacheDirectory() => ToolkitStoragePaths.Downloads;

    private static Uri ValidateLenovoUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals(DownloadHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Only the official Lenovo HTTPS download host is allowed.");
        }
        return uri;
    }

    private static string LocalizedDescription(
        XElement? container,
        string language)
    {
        if (container is null)
            return string.Empty;
        var descriptions = container.Elements()
            .Where(element => element.Name.LocalName == "Desc")
            .ToArray();
        var preferred = language.StartsWith(
                "zh",
                StringComparison.OrdinalIgnoreCase)
            ? new[] { "CHS", "ZH-CN", "CN", "EN" }
            : new[] { "EN" };
        foreach (var id in preferred)
        {
            var match = descriptions.FirstOrDefault(element =>
                string.Equals(
                    element.Attribute("id")?.Value,
                    id,
                    StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match?.Value))
                return match.Value.Trim();
        }
        return descriptions.FirstOrDefault()?.Value.Trim() ?? string.Empty;
    }

    private static IEnumerable<XElement> Descendants(
        XElement root,
        string localName) => root.Descendants().Where(element =>
        element.Name.LocalName == localName);

    private static XElement? Child(XElement? root, string localName) =>
        root?.Elements().FirstOrDefault(element =>
            element.Name.LocalName == localName);

    private static void AddStrings(ISet<string> target, object? value)
    {
        if (value is string text)
            target.Add(text);
        else if (value is string[] values)
            foreach (var item in values)
                if (!string.IsNullOrWhiteSpace(item))
                    target.Add(item);
    }

    private static DateTime? ParseWmiDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return ManagementDateTimeConverter.ToDateTime(value);
        }
        catch
        {
            return null;
        }
    }

    private static string MinimumVersion(string value)
    {
        var separator = value.IndexOf('^');
        return (separator >= 0 ? value[..separator] : value)
            .Trim()
            .TrimEnd('*');
    }

    private static IReadOnlyList<long> VersionParts(string value)
    {
        var result = new List<long>();
        foreach (var part in value.Split(
                     ['.', '-', '_'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            result.Add(long.TryParse(
                digits,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var number) ? number : 0);
        }
        return result;
    }

    private static bool WildcardPrefixMatches(string value, string pattern)
    {
        pattern = pattern.Trim();
        return pattern.EndsWith('*')
            ? value.StartsWith(
                pattern[..^1],
                StringComparison.OrdinalIgnoreCase)
            : value.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeHardwareId(string value) =>
        value.Trim().Replace('/', '\\').ToUpperInvariant();

    private static bool IsSha256(string? value) =>
        value?.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool HashMatches(byte[] bytes, string expected) =>
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(
            expected,
            StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> HashMatchesFileAsync(
        string path,
        string expected,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).Equals(
            expected,
            StringComparison.OrdinalIgnoreCase);
    }

    private static long ParseLong(string? value) =>
        long.TryParse(
            value,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var number) ? number : 0;

    private static string NormalizeDate(string value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value;

    private static string SafePathPart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var result = new string(value.Select(character =>
            invalid.Contains(character) ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(result) ? "package" : result;
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string DecodeXml(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true,
        SetLastError = false)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid actionId,
        ref WinTrustData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class WinTrustFileInfo : IDisposable
    {
        private readonly uint _structSize =
            (uint)Marshal.SizeOf<WinTrustFileInfo>();
        private IntPtr _filePath;
        private readonly IntPtr _fileHandle = IntPtr.Zero;
        private readonly IntPtr _knownSubject = IntPtr.Zero;

        public WinTrustFileInfo(string path) =>
            _filePath = Marshal.StringToCoTaskMemUni(path);

        public void Dispose()
        {
            if (_filePath == IntPtr.Zero)
                return;
            Marshal.FreeCoTaskMem(_filePath);
            _filePath = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        private uint _structSize;
        private IntPtr _policyCallbackData;
        private IntPtr _sipClientData;
        private uint _uiChoice;
        private uint _revocationChecks;
        private uint _unionChoice;
        private IntPtr _fileInfo;
        private uint _stateAction;
        private IntPtr _stateData;
        private IntPtr _urlReference;
        private uint _providerFlags;
        private uint _uiContext;

        public WinTrustData(IntPtr fileInfo)
        {
            _structSize = (uint)Marshal.SizeOf<WinTrustData>();
            _policyCallbackData = IntPtr.Zero;
            _sipClientData = IntPtr.Zero;
            _uiChoice = 2;
            _revocationChecks = 0;
            _unionChoice = 1;
            _fileInfo = fileInfo;
            _stateAction = 0;
            _stateData = IntPtr.Zero;
            _urlReference = IntPtr.Zero;
            _providerFlags = 0x00000100;
            _uiContext = 0;
        }
    }
}
