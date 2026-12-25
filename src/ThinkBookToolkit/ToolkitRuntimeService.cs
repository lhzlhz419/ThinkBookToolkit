using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ThinkBookToolkit.FanBackend;
using Forms = System.Windows.Forms;

namespace ThinkBookToolkit;

internal sealed record PerformanceRuntimeSnapshot(
    TemperatureSnapshot? Temperatures,
    FanSnapshot? Fans,
    FanTargets? Target,
    bool IsRunning,
    bool IsFullSpeed,
    ControlStrategy Strategy,
    int ProfileIndex,
    ItsMode ItsMode,
    GpuWorkingMode? GpuMode,
    string PendingGpuMode,
    int MinimumFanRpm,
    int MaximumFanRpm,
    FanRpmLimits FanRpmLimits,
    bool EffectiveGameMode,
    bool GamesRunning,
    string Status)
{
    public bool ResumeControlAfterFullSpeed { get; init; }
}

internal sealed record ToolkitRuntimeSnapshot(
    TemperatureSnapshot? Temperatures,
    FanSnapshot? Fans,
    BatteryInformationSnapshot? Battery,
    ItsMode ItsMode,
    GpuWorkingMode? GpuMode,
    IReadOnlyList<GpuWorkingMode> SupportedGpuModes,
    bool FanControlRunning,
    bool FullSpeed,
    ControlStrategy FanStrategy,
    FanTargets? FanTarget,
    string PendingGpuMode,
    DateTimeOffset UpdatedAt,
    string? Error)
{
    public string PendingGpuModeSource { get; init; } = string.Empty;
    internal bool EjectPending { get; init; }
    internal bool ShowDiscreteGpuControls =>
        Temperatures?.DiscreteGpuState != DiscreteGpuActivityState.NotPresent ||
        SupportedGpuModes.Count != 0 || GpuMode.HasValue ||
        HardwareAccelerationManager.IsDiscreteAdapter(Temperatures.GpuName ?? "");
    internal bool ShowPowerSetting(PowerSetting setting) => ShowDiscreteGpuControls ||
        setting is PowerSetting.CpuPl1 or PowerSetting.CpuPl2 or PowerSetting.CpuTemperatureLimit or PowerSetting.CpuTurboTimeLimit or PowerSetting.Atpp;
    public bool ResumeControlAfterFullSpeed { get; init; }
    public QuietPerformanceStatus QuietPerformance { get; init; } = QuietPerformanceStatus.Unsupported;
    public ItsMode PerformanceMode => QuietPerformance.Selection(ItsMode);
    internal bool SupportsSelection(ItsMode mode, ItsModeControlPath path) =>
        mode == ItsMode.QuietPerformance ? path == ItsModeControlPath.ModernDispatcher && QuietPerformance.Available
            : ItsModeDetector.IsModeSupported(mode, path);
    public PowerSettingsState? PowerSettings { get; init; }
    public WarrantySnapshot? Warranty { get; init; }
    public IReadOnlyList<PublishedPluginSensor> PluginSensors { get; init; } = [];

    public static ToolkitRuntimeSnapshot Empty { get; } = new(
        null,
        null,
        null,
        ItsMode.Unknown,
        null,
        [],
        false,
        false,
        ControlStrategy.FixedRpm,
        null,
        string.Empty,
        DateTimeOffset.MinValue,
        null);
}

internal sealed partial class ToolkitRuntimeService : IDisposable
{
    internal static TimeSpan BatteryRefreshInterval { get; } =
        TimeSpan.FromSeconds(2);
    private readonly DispatcherTimer _pollTimer = new();
    private readonly DispatcherTimer _powerSettingsLockTimer = new();
    private readonly SemaphoreSlim _powerSettingsGate = new(1, 1);
    private readonly PowerReadbackCache _powerReadback = new(TimeProvider.System);
    private readonly SemaphoreSlim _gpuModeGate = new(1, 1);
    private readonly FirmwareRefreshPolicy _firmwareChecks = new(TimeProvider.System);
    private GraphicsDeviceNodes? _deviceNotifications;
    private bool _forceRefreshPending;
    private readonly QuietPerformanceController _quietPerformance = new();
    private long _powerLockRevision;
    private readonly SemaphoreSlim _temperatureReadGate = new(1, 1);
    private readonly SemaphoreSlim _batteryReadGate = new(1, 1);
    private readonly FanWatchdogClient _fanWatchdog = new();
    private readonly HybridAutoGpuManager _hybridAutoGpu = new();
    private readonly bool _launchedAtStartup;
    private readonly bool _persistSystemSessionState;
    private readonly LenovoFnKeyManager _fnKeyManager;
    private readonly AutomationRunner _automationRunner;
    private readonly KeyboardMacroService _macroService;
    private readonly FpsSensorController _fpsMonitor;
    private readonly ToolkitOsdManager _osdManager;
    internal DriverInstallationCoordinator DriverInstallations { get; } = new();
    private readonly KeyboardBacklightStartupRestore _keyboardBacklightStartupRestore = new();
    private readonly SensorRecordingService _sensorRecording;
    private readonly GameProcessDetector _gameProcessDetector;
    private MainWindow? _fanRuntime;
    private TemperatureReader? _temperatureReader;
    private ToolkitMainWindow? _window;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ContextMenuStrip? _trayMenu;
    private BatteryInformationSnapshot? _cachedBattery;
    private PowerSettingsState? _cachedPowerSettings;
    private WarrantySnapshot? _cachedWarranty;
    private GpuModeState? _cachedGpuMode;
    private DateTimeOffset _lastBatteryRefresh;
    private DateTimeOffset _lastGpuRefresh;
    private DateTimeOffset _nextGpuOverclockRetry;
    private GpuWorkingMode? _legacyGpuModeOverride;
    private bool _legacyGpuModeAwaitingDisconnect;
    private int _legacyGpuModeWriteAttempts;
    private DateTimeOffset _nextLegacyGpuModeWrite;
    private bool? _lastAutomationAcConnected;
    private bool? _lastAutomationGamesRunning;
    private readonly string _bootSessionId;
    private bool _polling;
    private bool _powerSettingsLockBusy;
    private bool _fanPerformanceLinkBusy;
    private int _fanPerformanceModeChangeGeneration;
    private int _systemSessionEnding;
    private ItsMode _lastFanLinkedPerformanceMode = ItsMode.Unknown;
    private ItsMode? _confirmedPerformanceModeDuringRefresh;
    private readonly SemaphoreSlim _itsModeSwitchGate = new(1, 1);
    private bool _switchingPerformanceMode;
    private int _itsModeReadGeneration;
    private readonly ResumePerformanceModePolicy _resumeMode = new();
    private ItsMode _lastConfirmedItsMode = ItsMode.Unknown;
    private readonly PowerLockFeedback _powerLockFeedback = new();
    private string _powerLockFeedbackScope = "";
    private bool _disposed;
    private bool _systemThemeSubscribed;
    private bool _lastSystemThemeDark;
    private bool _powerModeSubscribed;
    private FnKeyNotificationWindow? _fnKeyNotification;
    private bool _fnDiscoveryOwnsListener;
    private bool? _fnKeyNotificationDark;

    public ToolkitRuntimeService(
        AppSettings settings,
        bool launchedAtStartup = false,
        bool persistSystemSessionState = true,
        PluginManagerOptions? pluginOptions = null)
    {
        Settings = settings;
        Settings.GpuOverclock = GpuOverclockPolicy.Normalize(
            Settings.GpuOverclock);
        Settings.GpuOverclock.Enabled =
            Settings.AutoEnableGpuOverclockOnStartup;
        _launchedAtStartup = launchedAtStartup;
        _persistSystemSessionState = persistSystemSessionState;
        _fnKeyManager = new LenovoFnKeyManager(this);
        _automationRunner = new AutomationRunner(this);
        _macroService = new KeyboardMacroService(
            settings,
            _fnKeyManager.HandleStandardKeyboardEvent);
        _gameProcessDetector = new GameProcessDetector(settings);
        _fpsMonitor = new FpsSensorController(
            _gameProcessDetector.FindRunningGameProcessForFps);
        _bootSessionId = GpuModeRestartState.CurrentBootSessionId;
        LenovoDependencyDirectory.Configure(settings);
        Snapshot = ToolkitRuntimeSnapshot.Empty;
        Plugins = new ToolkitPluginManager(this, pluginOptions);
        Plugins.AutomationSignal += signal => _ = RunPluginAutomationTriggersAsync(signal);
        _osdManager = new ToolkitOsdManager(this);
        _sensorRecording = new SensorRecordingService(this);
        _pollTimer.Tick += async (_, _) => await RefreshAsync();
        _powerSettingsLockTimer.Tick += async (_, _) =>
            await EnforcePowerSettingsLockAsync();
        _hybridAutoGpu.PresenceChanged += OnDiscreteGpuPresenceChanged;
        GpuTelemetryControl.ModeChanged += OnGpuTelemetryModeChanged;
        SyncPollingInterval();
        SyncSystemThemeSubscription();
    }

    public AppSettings Settings { get; }
    internal ToolkitPluginManager Plugins { get; }
    public bool TrySetLogLevel(string level, out string? error)
    {
        error = null;
        if (level is not ("INFO" or "WARN" or "ERROR" or "NONE")) { error = "Invalid log level."; return false; }
        var previous = Settings.LogLevel;
        try { Settings.LogLevel = level; CurveProfileStore.SaveSettings(Settings); ToolkitLog.Configure(level); return true; }
        catch (Exception ex) { Settings.LogLevel = previous; error = ex.Message; return false; }
    }
    public bool TrySetLogRetentionDays(int days, out string? error)
    {
        error = null;
        if (!FileRetentionPolicy.Days.Contains(days)) { error = "Invalid retention days."; return false; }
        var previous = Settings.LogRetentionDays;
        try { Settings.LogRetentionDays = days; CurveProfileStore.SaveSettings(Settings); return true; }
        catch (Exception ex) { Settings.LogRetentionDays = previous; error = ex.Message; return false; }
    }
    internal void PublishPluginSensors(IReadOnlyList<PublishedPluginSensor> sensors)
    {
        if (_disposed) return;
        Snapshot = Snapshot with { PluginSensors = sensors };
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static TimeSpan PerformanceFanStrategyApplyDelay { get; } =
        TimeSpan.FromSeconds(2);

    internal PowerSettingsLockSelection CurrentPowerSettingsLocks =>
        CurrentPowerModeLock(create: false)?.Locks ??
        new PowerSettingsLockSelection();

    internal PowerSettingsState? CurrentPowerSettingsLockTarget =>
        CurrentPowerModeLock(create: false)?.Target;

    public FeatureAvailabilityReport? Report { get; private set; }

    public ToolkitRuntimeSnapshot Snapshot { get; private set; }

    internal FpsTelemetrySnapshot CurrentFps => _fpsMonitor.Current;

    internal event EventHandler<FpsTelemetrySnapshot> FpsTelemetryUpdated
    {
        add => _fpsMonitor.Updated += value;
        remove => _fpsMonitor.Updated -= value;
    }

    internal void SetFpsMonitoringConsumer(string consumer, bool enabled) =>
        _fpsMonitor.SetConsumerEnabled(consumer, enabled);

    internal string CurrentSensorRecordingPath =>
        _sensorRecording.CurrentPath;

    internal IReadOnlyList<SensorRecordingSample>
        CurrentBufferedSensorRecordingSamples =>
        _sensorRecording.BufferedSamples;

    internal event EventHandler SensorRecordingSampleWritten
    {
        add => _sensorRecording.SampleWritten += value;
        remove => _sensorRecording.SampleWritten -= value;
    }

    public MainWindow? FanRuntime => _fanRuntime;

    // Saved preference is user intent; effective activation additionally needs
    // a live GPU and a successful NVPCF probe.
    internal bool NvApiGpuPowerEnabled { get; private set; }

    internal bool NvApiGpuPowerVisible { get; private set; }
    private DateTimeOffset _nextNvApiProbe;
    private bool _nvApiDefaultsResetPending;
    private bool _nvApiSuspensionSavePending;
    private bool _nvApiGpuWasActive;
    private int _nvApiReadFailed;
    private readonly NvPcfDriverDetector _nvPcfDriver = new();
    internal GpuWakeDiagnostics WakeDiagnostics { get; } = new();
    internal DiscreteGpuPresenceSnapshot? EjectDevice => _hybridAutoGpu.EjectDevice;
    private readonly DiscreteGpuPresenceDetector _gpuPresence = new(() => null);
    private bool _gpuRestartBusy;

    internal static FeatureAvailabilityReport RestoreConnectedGpuFeatures(
        FeatureAvailabilityReport report, bool connected) => !connected || !report.Items.Any(item => !item.Available &&
            item.Id is FeatureIds.DiscreteGpuManagement or FeatureIds.GpuOverclock) ? report :
        new(report.Items.Select(item => !item.Available &&
            item.Id is FeatureIds.DiscreteGpuManagement or FeatureIds.GpuOverclock
                ? item with { Available = true, PartiallyAvailable = false,
                    Detail = "重新检测到 NVIDIA 独立显卡，NVAPI 控制组件可用。" }
                : item));

    private TemperatureSnapshot? RefreshConnectedGpu(TemperatureSnapshot? temperatures, GpuPresenceObservation observation)
    {
        var presence = observation.Presence;
        if (presence.Reliable && presence.IsPresent && presence.MatchingDeviceIds.Any(id =>
                id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) && Report is { } report &&
            (!report.IsAvailable(FeatureIds.DiscreteGpuManagement) ||
             !report.IsAvailable(FeatureIds.GpuOverclock)))
        {
            var restored = RestoreConnectedGpuFeatures(report, connected: true);
            if (!ReferenceEquals(restored, report))
            {
                Report = restored;
                FeatureAvailabilityCache.Current = Report;
                AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        return WithDevicePowerStatus(temperatures, presence, observation.Mode, observation.EjectPending);
    }

    internal static TemperatureSnapshot? WithDevicePowerStatus(TemperatureSnapshot? snapshot,
        DiscreteGpuPresenceSnapshot presence, GpuTelemetryMode mode, bool ejectPending)
    {
        if (!ejectPending && !(presence.Reliable && !presence.IsPresent)) return snapshot;
        var passive = mode is GpuTelemetryMode.Paused or GpuTelemetryMode.IntegratedOnly;
        if (!passive && (!presence.Reliable || presence.IsPresent &&
            snapshot?.DiscreteGpuState is DiscreteGpuActivityState.Active or DiscreteGpuActivityState.Inactive or DiscreteGpuActivityState.Off))
            return snapshot;

        var state = !presence.Reliable ? DiscreteGpuActivityState.Unknown :
            !presence.IsPresent ? DiscreteGpuActivityState.NotPresent : presence.PowerState switch
            {
                DevicePowerState.D0 => DiscreteGpuActivityState.PoweredOn,
                DevicePowerState.D1 or DevicePowerState.D2 or DevicePowerState.D3 => DiscreteGpuActivityState.LowPower,
                _ => DiscreteGpuActivityState.Present
            };
        return (snapshot ?? new TemperatureSnapshot(null, null, null, null, null, "", "", ""))
            with { DiscreteGpuState = state, GpuPerformanceState = string.Empty, GpuBlockers = null };
    }

    internal static bool CanProbeNvApiPower(TemperatureSnapshot? temperatures) =>
        temperatures?.DiscreteGpuState == DiscreteGpuActivityState.Active &&
        (temperatures.GpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
         temperatures.GpuName.Contains("GeForce", StringComparison.OrdinalIgnoreCase));

    private async Task UpdateNvApiAvailabilityAsync(TemperatureSnapshot? temperatures,
        NvPcfDriverStatus? driverForTesting = null, Func<Task>? probeForTesting = null, Action? saveForTesting = null,
        Func<bool, Task<PowerSettingsState>>? switchForTesting = null)
    {
        var driver = driverForTesting ?? await Task.Run(_nvPcfDriver.Capture);
        if (driver is NvPcfDriverStatus.Missing or NvPcfDriverStatus.Disabled or NvPcfDriverStatus.Unavailable)
        {
            _nvApiGpuWasActive = false;
            _nextNvApiProbe = DateTimeOffset.MinValue;
            await ForceDisableNvApiAsync("NVPCF: " + driver, saveForTesting);
            return;
        }
        if (Interlocked.Exchange(ref _nvApiReadFailed, 0) != 0)
        {
            _nextNvApiProbe = DateTimeOffset.UtcNow.AddSeconds(30);
            await ForceDisableNvApiAsync("NVPCF 接口读取失败。 / NVPCF interface read failed.", saveForTesting);
            return;
        }
        if (_nvApiSuspensionSavePending) SaveNvApiSuspension(saveForTesting);
        var active = CanProbeNvApiPower(temperatures);
        var changed = active != _nvApiGpuWasActive;
        _nvApiGpuWasActive = active;
        if (!active && NvApiGpuPowerEnabled)
            await ChangeNvApiGpuPowerAsync(false, automatic: true, switchForTesting, saveForTesting);
        if (!active) NvApiGpuPowerVisible = false;
        if (!active)
        {
            _nextNvApiProbe = DateTimeOffset.MinValue;
            if (changed)
            {
                NvPcfPowerController.Shutdown();
                if (Report is not null)
                {
                    Report = new FeatureAvailabilityReport(Report.Items.Select(item =>
                        item.Id == FeatureIds.NvApiGpuPower
                            ? item with { Available = false, PartiallyAvailable = false,
                                Detail = "等待 NVIDIA 独显活跃后检测。" }
                            : item));
                    FeatureAvailabilityCache.Current = Report;
                }
                AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        if (!changed && Report?.IsAvailable(FeatureIds.NvApiGpuPower) == true)
        {
            if (Settings.UseNvApiGpuPower && !NvApiGpuPowerEnabled &&
                DateTimeOffset.UtcNow >= _nextNvApiProbe)
            {
                _nextNvApiProbe = DateTimeOffset.UtcNow.AddSeconds(30);
                await ChangeNvApiGpuPowerAsync(true, automatic: true, switchForTesting, saveForTesting);
            }
            return;
        }
        if (!changed && DateTimeOffset.UtcNow < _nextNvApiProbe) return;
        _nextNvApiProbe = DateTimeOffset.UtcNow.AddSeconds(30);
        var available = false;
        var failureDetail = "";
        await _powerSettingsGate.WaitAsync();
        try
        {
            FeatureAvailability feature;
            try
            {
                if (_nvApiDefaultsResetPending && probeForTesting is null)
                {
                    await Task.Run(NvPcfPowerController.ResetAllPowerOverrides);
                    _nvApiDefaultsResetPending = false;
                }
                if (probeForTesting is not null) await probeForTesting();
                else await Task.Run(NvPcfPowerController.Read);
                available = true;
                feature = new(FeatureIds.NvApiGpuPower, "性能", "NVAPI GPU 功耗调整（Beta）",
                    true, "已读取 4 项 NVPCF 功耗参数。");
            }
            catch (Exception ex)
            {
                failureDetail = ex.GetBaseException().Message;
                feature = new(FeatureIds.NvApiGpuPower, "性能", "NVAPI GPU 功耗调整（Beta）",
                    false, ex.GetBaseException().Message);
                ToolkitLog.Warning("Deferred NVAPI capability probe failed: " + ex);
            }
            finally { NvPcfPowerController.Shutdown(); }
            if (Report is not null)
            {
                Report = new FeatureAvailabilityReport(Report.Items
                    .Where(item => item.Id != FeatureIds.NvApiGpuPower).Append(feature));
                FeatureAvailabilityCache.Current = Report;
            }
        }
        finally { _powerSettingsGate.Release(); }
        if (!available)
        {
            await ForceDisableNvApiAsync(failureDetail, saveForTesting);
            return;
        }
        NvApiGpuPowerVisible = true;
        if (Settings.UseNvApiGpuPower && Report?.IsAvailable(FeatureIds.NvApiGpuPower) == true)
            await ChangeNvApiGpuPowerAsync(true, automatic: true, switchForTesting, saveForTesting);
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    // Stop using an unavailable driver while retaining the user's preference.
    // Persistence failure must never reactivate the effective backend.
    private async Task ForceDisableNvApiAsync(string detail, Action? saveForTesting)
    {
        var changed = NvApiGpuPowerVisible || NvApiGpuPowerEnabled ||
            Report?.IsAvailable(FeatureIds.NvApiGpuPower) == true;
        Interlocked.Exchange(ref _nvApiReadFailed, 0);
        if (!changed && !_nvApiSuspensionSavePending && Report?.Items.FirstOrDefault(i => i.Id == FeatureIds.NvApiGpuPower)?.Detail == detail) return;
        _powerSettingsLockTimer.Stop();
        await _powerSettingsGate.WaitAsync();
        try
        {
            var wasEnabled = NvApiGpuPowerEnabled;
            if (wasEnabled) ResetAcceptedPowerLimits();
            _nvApiSuspensionSavePending |= changed;
            NvApiGpuPowerEnabled = false;
            NvApiGpuPowerVisible = false;
            _nvApiDefaultsResetPending |= wasEnabled;
            NvPcfPowerController.Shutdown();
            if (changed)
            {
                _cachedPowerSettings = null;
                if (Snapshot.PowerSettings is { } power)
                    Snapshot = Snapshot with { PowerSettings = power with
                    {
                        AvailableSettings = power.AvailableSettings & ~NvPcfPowerPolicy.NvPcfMask & ~NvPcfPowerPolicy.NvPcfOptionalMask,
                        NvPcfAcTargetTppLimit = null, NvPcfAcDefaultGpuLimit = null, NvPcfAcMinGpuLimit = null, NvPcfAcMaxGpuLimit = null,
                        NvPcfDynamicBoostEnabled = null, NvApiGpuTemperatureLimit = null
                    } };
                SyncLegacyPowerLockFields();
            }
            if (Report is not null)
            {
                Report = new(Report.Items.Where(i => i.Id != FeatureIds.NvApiGpuPower).Append(
                    new FeatureAvailability(FeatureIds.NvApiGpuPower, "性能", "NVAPI GPU 功耗调整（Beta）", false, detail)));
                FeatureAvailabilityCache.Current = Report;
            }
            if (_nvApiSuspensionSavePending) SaveNvApiSuspension(saveForTesting);
        }
        finally { _powerSettingsGate.Release(); SyncPowerSettingsLockTimer(); }
        if (changed)
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SaveNvApiSuspension(Action? saveForTesting)
    {
        try
        {
            if (saveForTesting is null) CurveProfileStore.SaveSettings(Settings);
            else saveForTesting();
            _nvApiSuspensionSavePending = false;
        }
        catch (Exception ex) { ToolkitLog.Error("NVAPI was suspended, but saving the updated power state failed; will retry.", ex); }
    }

    internal Task UpdateNvApiAvailabilityForTestingAsync(TemperatureSnapshot? temperatures, NvPcfDriverStatus driver,
        Func<Task> probe, Action save, Func<bool, Task<PowerSettingsState>>? change = null) =>
        UpdateNvApiAvailabilityAsync(temperatures, driver, probe, save, change);
    internal bool IntelMmioCpuPowerEnabled =>
        Settings.UseIntelMmioCpuPower &&
        Report?.IsAvailable(FeatureIds.IntelMmioCpuPower) == true;
    internal bool AmdZenStatesCpuPowerEnabled =>
        Settings.UseAmdZenStatesCpuPower &&
        Report?.IsAvailable(FeatureIds.AmdZenStatesCpuPower) == true;
    internal BetaCpuPowerKind? BetaCpuPowerKind => IntelMmioCpuPowerEnabled
        ? ThinkBookToolkit.BetaCpuPowerKind.IntelMmio
        : AmdZenStatesCpuPowerEnabled
            ? AmdZenStatesPowerController.CachedKind
            : null;

    internal bool CanReadPowerSettings =>
        Report?.IsAvailable(FeatureIds.PowerSettings) == true ||
        NvApiGpuPowerEnabled || IntelMmioCpuPowerEnabled ||
        AmdZenStatesCpuPowerEnabled;

    internal bool CanWritePowerSettings =>
        PowerSettingsController.CurrentProfile.Writable &&
        Report?.IsAvailable(FeatureIds.PowerSettings) == true ||
        NvApiGpuPowerEnabled || IntelMmioCpuPowerEnabled ||
        AmdZenStatesCpuPowerEnabled;

    public TimeSpan? FanBackendMinimumReadInterval =>
        _fanRuntime?.RuntimeBackendMinimumReadInterval;

    public TimeSpan? FanBackendMinimumWriteInterval =>
        _fanRuntime?.RuntimeBackendMinimumWriteInterval;

    internal PendingFanBackendStartupNotice?
        PrepareFanBackendStartupNotice()
    {
        if (_fanRuntime is null)
            return null;

        var identity = _fanRuntime.RuntimeBackendIdentity;
        if (FanBackendStartupNoticePreference.ReconcileBackend(
                Settings,
                identity))
        {
            TrySaveFanBackendNoticePreference();
        }

        return FanBackendStartupNoticePreference.GetPending(
            Settings,
            identity,
            _fanRuntime.RuntimeBackendStartupNotice,
            Settings.Language);
    }

    internal void SuppressFanBackendStartupNotice(
        string backendIdentity)
    {
        if (!FanBackendStartupNoticePreference.Suppress(
                Settings,
                backendIdentity))
        {
            return;
        }

        TrySaveFanBackendNoticePreference();
    }

    public bool FanBackendSupportsDisableControlOnSleep =>
        _fanRuntime?.RuntimeBackendSupportsDisableControlOnSleep ??
        Report?.IsAvailable(FeatureIds.SleepFanControl) == true;

    public bool CanConfigureSleepFanControl =>
        _fanRuntime?.RuntimeCanAttemptDisableControlOnSleep ??
        Report?.IsAvailable(FeatureIds.SleepFanControl) == true;

    public FanBackendControlSemantics FanControlSemantics =>
        _fanRuntime?.RuntimeFanControlSemantics ??
        new(
            FanTargetZeroBehavior.ReleaseFanToFirmwareControl,
            FanAutomaticControlRestoreMechanism.WriteZeroToBothTargets,
            "IFanBackend.RestoreAuto()",
            new(
                FanFullSpeedControlMechanism.DedicatedBackendOperation,
                "IFanBackend.SetFullSpeed(true)",
                "IFanBackend.SetFullSpeed(false)"));

    public bool NativeFanFullSpeedAvailable =>
        Report?.IsAvailable(FeatureIds.FanFullSpeed) == true;

    public bool CanUseFanFullSpeed =>
        NativeFanFullSpeedAvailable ||
        Settings.UseAlternativeFullSpeedMethod;

    public bool IsChinese => Settings.Language != "en-US";

    public bool IsDark => ResolveDarkTheme(Settings.Theme);

    public bool HasCustomBackground =>
        !string.IsNullOrWhiteSpace(Settings.BackgroundImagePath) ||
        Settings.BackgroundBaseColorEnabled;

    public bool ExitRequested { get; private set; }

    internal bool IsSystemSessionEnding =>
        Volatile.Read(ref _systemSessionEnding) != 0;

    public event EventHandler? SnapshotChanged;

    public event EventHandler? AvailabilityChanged;

    public event EventHandler? AppearanceChanged;

    public event EventHandler? BackgroundImageChanged;

    public event EventHandler? OverviewLayoutChanged;

    public event EventHandler? FnKeyTakeoverChanged;

    public event EventHandler? ControlStateChanged;

    public event EventHandler? AutomationChanged;
    internal AutomationExecutionQueue AutomationExecution => _automationRunner.Execution;
    internal bool AutomationSessionLocked { get; private set; }
    private int _automationResumePending;
    private bool _automationSessionSubscribed;
    private bool _automationStartupFired;
    internal void CancelAutomation(string? id = null) => AutomationExecution.Cancel(id);

    public event EventHandler? MacroChanged;

    public event EventHandler<FnKeyDiscoveredInfo>? FnKeyDiscovered;

    internal async Task<string?> SetFnKeyDiscoveryModeAsync(bool enabled)
    {
        if (enabled)
        {
            if (!_fnKeyManager.IsRunning)
            {
                var error = await _fnKeyManager.StartAsync();
                if (!string.IsNullOrWhiteSpace(error))
                    return error;
                _fnDiscoveryOwnsListener = !Settings.TakeOverFnKeys;
            }
            _fnKeyManager.DiscoveryMode = true;
            return null;
        }
        _fnKeyManager.DiscoveryMode = false;
        if (_fnDiscoveryOwnsListener)
        {
            _fnDiscoveryOwnsListener = false;
            return await _fnKeyManager.StopAsync(
                restoreLenovoHotkeys: true);
        }
        return null;
    }

    internal void PublishFnKeyDiscovered(FnKeyDiscoveredInfo info) =>
        FnKeyDiscovered?.Invoke(this, info);

    internal async Task<AutomationRunResult> RunAutomationAsync(
        string automationId,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || IsSystemSessionEnding || ExitRequested)
            return AutomationRunResult.Failure(L("程序正在退出，无法运行自动化。", "Toolkit is exiting; automation cannot run."));
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            return await (await dispatcher.InvokeAsync(() =>
                _automationRunner.RunAsync(
                    automationId,
                    cancellationToken)));
        }
        return await _automationRunner.RunAsync(
            automationId,
            cancellationToken);
    }

    internal bool TrySaveAutomations(
        IEnumerable<AutomationDefinition> automations,
        out string? error)
    {
        var values = automations.ToArray();
        if (values.Any(a => a is null || a.Steps is null || a.Steps.Any(s => s is null || AutomationStepCatalog.Validate(s) is not null)))
        {
            error = L("自动化包含无效步骤参数，请检查后再保存。", "Automation contains invalid step parameters; review them before saving.");
            return false;
        }
        if (UniqueDefinitionNames.HasDuplicates(
                values.Select(item => item.Name)))
        {
            error = L(
                "自动化名称不能重复。",
                "Automation names must be unique.");
            return false;
        }
        var previousAutomations = Settings.Automations;
        var previousBindings = Settings.FnKeyAutomationBindings;
        var previousDoubleBindings =
            Settings.FnKeyDoublePressAutomationBindings;
        Settings.Automations = AutomationSettingsDefaults.Normalize(values);
        Settings.FnKeyAutomationBindings =
            AutomationSettingsDefaults.NormalizeFnBindings(
                previousBindings,
                Settings.Automations,
                Settings.CustomFnKeyNames);
        Settings.FnKeyDoublePressAutomationBindings =
            AutomationSettingsDefaults.NormalizeFnBindings(
                previousDoubleBindings,
                Settings.Automations,
                Settings.CustomFnKeyNames);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            foreach (var state in AutomationExecution.States.Where(s => s.Phase is AutomationRunPhase.Running or AutomationRunPhase.Queued))
                if (!Settings.Automations.Any(a => a.Enabled && a.Id.Equals(state.Id, StringComparison.OrdinalIgnoreCase))) CancelAutomation(state.Id);
            AutomationChanged?.Invoke(this, EventArgs.Empty);
            _lastAutomationGamesRunning = null;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.Automations = previousAutomations;
            Settings.FnKeyAutomationBindings = previousBindings;
            Settings.FnKeyDoublePressAutomationBindings =
                previousDoubleBindings;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySetAutomationEnabled(bool enabled, out string? error)
    {
        var previous = Settings.AutomationEnabled;
        Settings.AutomationEnabled = enabled;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            if (!enabled) CancelAutomation();
            AutomationChanged?.Invoke(this, EventArgs.Empty);
            _lastAutomationGamesRunning = null;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.AutomationEnabled = previous;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySaveMacros(
        IEnumerable<KeyboardMacroDefinition> macros,
        out string? error)
    {
        var values = macros.ToArray();
        if (UniqueDefinitionNames.HasDuplicates(
                values.Select(item => item.Name)))
        {
            error = L(
                "宏名称不能重复。",
                "Macro names must be unique.");
            return false;
        }
        var duplicateTrigger = values
            .Where(item => item.TriggerVirtualKey.HasValue)
            .GroupBy(item => item.TriggerVirtualKey!.Value)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateTrigger is not null)
        {
            error = L(
                $"按键 {KeyboardMacroKeyNames.Format(duplicateTrigger.Key)} 已绑定到多个宏。",
                $"Key {KeyboardMacroKeyNames.Format(duplicateTrigger.Key)} is assigned to more than one macro.");
            return false;
        }
        var previous = Settings.Macros;
        Settings.Macros = KeyboardMacroDefaults.Normalize(values);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            MacroChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.Macros = previous;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySetMacroEnabled(bool enabled, out string? error)
    {
        if (enabled)
        {
            var startError = _macroService.Start();
            if (!string.IsNullOrWhiteSpace(startError))
            {
                error = startError;
                return false;
            }
        }
        var previous = Settings.MacroEnabled;
        Settings.MacroEnabled = enabled;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            MacroChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.MacroEnabled = previous;
            error = ex.Message;
            return false;
        }
    }

    internal string? StartMacroRecording(
        Action<KeyboardMacroEvent> recorded,
        Action stopped) =>
        _macroService.StartRecording(recorded, stopped);

    internal void StopMacroRecording() => _macroService.StopRecording();

    internal string? StartMacroTriggerCapture(Action<int?> captured) =>
        _macroService.StartTriggerCapture(captured);

    internal void CancelMacroTriggerCapture() =>
        _macroService.CancelTriggerCapture();

    internal Task<string?> RunMacroAsync(
        string macroId,
        CancellationToken cancellationToken = default,
        string executionSource = "direct") =>
        _macroService.PlayAsync(
            macroId,
            cancellationToken,
            executionSource);

    internal bool TrySaveGameDetectionPaths(
        IEnumerable<string> included,
        IEnumerable<string> excluded,
        out string? error)
    {
        var previousIncluded = Settings.IncludedGamePaths;
        var previousExcluded = Settings.ExcludedGamePaths;
        Settings.IncludedGamePaths =
            CurveProfileStore.NormalizeApplicationPaths(included);
        Settings.ExcludedGamePaths =
            CurveProfileStore.NormalizeApplicationPaths(excluded);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            _gameProcessDetector.ReloadKnownGames();
            _lastAutomationGamesRunning = null;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.IncludedGamePaths = previousIncluded;
            Settings.ExcludedGamePaths = previousExcluded;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySaveFnAutomationBindings(
        IReadOnlyDictionary<string, string> singlePressBindings,
        IReadOnlyDictionary<string, string> doublePressBindings,
        out string? error)
    {
        var previous = Settings.FnKeyAutomationBindings;
        var previousDouble = Settings.FnKeyDoublePressAutomationBindings;
        Settings.FnKeyAutomationBindings =
            AutomationSettingsDefaults.NormalizeFnBindings(
                singlePressBindings,
                Settings.Automations,
                Settings.CustomFnKeyNames);
        Settings.FnKeyDoublePressAutomationBindings =
            AutomationSettingsDefaults.NormalizeFnBindings(
                doublePressBindings,
                Settings.Automations,
                Settings.CustomFnKeyNames);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            AutomationChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.FnKeyAutomationBindings = previous;
            Settings.FnKeyDoublePressAutomationBindings = previousDouble;
            error = ex.Message;
            return false;
        }
    }

    internal async Task<bool> TryRunFnAutomationAsync(
        string keyId,
        bool doublePress = false)
    {
        if (!Settings.AutomationEnabled)
            return false;
        var bindings = doublePress
            ? Settings.FnKeyDoublePressAutomationBindings
            : Settings.FnKeyAutomationBindings;
        if (!bindings.TryGetValue(
                keyId,
                out var automationId))
        {
            return false;
        }
        var automation = Settings.Automations.FirstOrDefault(item =>
            item.Id.Equals(
                automationId,
                StringComparison.OrdinalIgnoreCase));
        if (automation is null || !automation.Enabled)
            return false;
        if (AutomationExecution.IsPending(automation.Id)) return true;
        ShowFnKeyNotification(
            L("自动化", "Automation"),
            automation.Name);
        var result = await RunAutomationAsync(automation.Id);
        if (!result.Success)
            SetStatus(result.Error);
        return true;
    }

    internal bool TryAddDiscoveredFnKey(
        FnKeyDiscoveredInfo info,
        out string? error)
    {
        var previous = Settings.CustomFnKeyNames;
        var updated = new Dictionary<string, string>(
            previous,
            StringComparer.OrdinalIgnoreCase)
        {
            [info.BindingId] = string.IsNullOrWhiteSpace(info.Name)
                ? $"Fn + 0x{unchecked((uint)info.Code):X} ({info.Channel})"
                : info.Name.Trim()
        };
        Settings.CustomFnKeyNames =
            AutomationSettingsDefaults.NormalizeCustomFnKeyNames(updated);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            AutomationChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.CustomFnKeyNames = previous;
            error = ex.Message;
            return false;
        }
    }

    internal bool HasFnAutomationBinding(string keyId) =>
        Settings.AutomationEnabled &&
        (HasFnAutomationBinding(keyId, doublePress: false) ||
         HasFnAutomationBinding(keyId, doublePress: true));

    internal bool HasFnAutomationBinding(string keyId, bool doublePress)
    {
        if (!Settings.AutomationEnabled)
            return false;
        var bindings = doublePress
            ? Settings.FnKeyDoublePressAutomationBindings
            : Settings.FnKeyAutomationBindings;
        return bindings.TryGetValue(keyId, out var automationId) &&
               Settings.Automations.Any(item => item.Enabled && item.Id.Equals(
                   automationId,
                   StringComparison.OrdinalIgnoreCase));
    }

    public event EventHandler<string>? StatusChanged;
    internal event EventHandler<PluginToastNotification>? PluginToastRequested;
    internal void PublishPluginToast(PluginToastNotification notification) => PluginToastRequested?.Invoke(this, notification);

    internal void SetReportForTesting(FeatureAvailabilityReport report)
    {
        Report = report;
        FeatureAvailabilityCache.Current = report;
        SyncPowerSettingsLockTimer();
        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void SetSnapshotForTesting(ToolkitRuntimeSnapshot snapshot)
    {
        NvApiGpuPowerVisible = CanProbeNvApiPower(snapshot.Temperatures) && Report?.IsAvailable(FeatureIds.NvApiGpuPower) == true;
        NvApiGpuPowerEnabled = NvApiGpuPowerVisible && Settings.UseNvApiGpuPower &&
            Report?.IsAvailable(FeatureIds.NvApiGpuPower) == true;
        Snapshot = snapshot;
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    public string L(string chinese, string english) =>
        IsChinese ? chinese : english;

    private void TrySaveFanBackendNoticePreference()
    {
        try
        {
            CurveProfileStore.SaveSettings(Settings);
        }
        catch
        {
            StatusChanged?.Invoke(
                this,
                L(
                    "无法保存风扇插件提示设置。",
                    "The fan plug-in notice preference could not be saved."));
        }
    }

    public static bool ResolveDarkTheme(string theme)
    {
        if (theme == "dark")
            return true;
        if (theme == "light")
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 1)) == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task InitializeAsync()
    {
        var startup = Stopwatch.StartNew();
        var previousStage = TimeSpan.Zero;
        void LogStage(string stage)
        {
            var elapsed = startup.Elapsed;
            ToolkitLog.Info(
                $"Startup stage completed: {stage}; " +
                $"step={(elapsed - previousStage).TotalMilliseconds:0} ms; " +
                $"total={elapsed.TotalMilliseconds:0} ms.");
            previousStage = elapsed;
        }

        _deviceNotifications ??= new GraphicsDeviceNodes();
        var macroHookError = _macroService.Start();
        if (!string.IsNullOrWhiteSpace(macroHookError))
        {
            ToolkitLog.Warning(
                "The keyboard macro listener could not be started: " +
                macroHookError);
        }
        await Plugins.PrepareFanBackendAsync(Environment.GetCommandLineArgs().Contains("--disable-plugins"));
        LogStage("plugin fan backend selection");
        Report = await FeatureAvailabilityService.DetectAsync();
        ToolkitLog.Info(
            $"Feature detection completed: {Report.Items.Count(item => item.Usable)}/{Report.Items.Count} usable.");
        FeatureAvailabilityDiagnostics.LogIssues(Report);
        FeatureAvailabilityCache.Current = Report;
        try
        {
            await _keyboardBacklightStartupRestore.ApplyOnceAsync(Settings, Report.IsAvailable(FeatureIds.KeyboardBacklight));
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning("Startup keyboard backlight restore failed: " + ex.Message);
            SetStatus(L("启动时恢复键盘背光失败：", "Startup keyboard backlight restore failed: ") + ex.Message);
        }
        InitializeAlternativeFullSpeedMethod();
        LogStage("feature detection");

        // This must run before MainWindow raises Loaded: the embedded fan
        // runtime creates its TemperatureReader from that event.
        await RefreshHybridGpuProtectionAsync(refreshConfiguration: false);
        LogStage("hybrid GPU protection initialization");
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _powerModeSubscribed = true;
        SystemEvents.SessionSwitch += OnAutomationSessionSwitch;
        _automationSessionSubscribed = true;

        if (Report.IsAvailable(FeatureIds.FanControl))
        {
            _fanRuntime = new MainWindow(
                startToTrayRequested: false,
                embeddedMode: true,
                sharedSettings: Settings,
                sharedGameProcessDetector: _gameProcessDetector)
            {
                ShowInTaskbar = false
            };
            _ = new WindowInteropHelper(_fanRuntime).EnsureHandle();
            _fanWatchdog.TryArm(
                _fanRuntime.RuntimeBackendIdentity,
                out _);
            _fanRuntime.RaiseEvent(new RoutedEventArgs(
                FrameworkElement.LoadedEvent,
                _fanRuntime));
        }
        else
        {
            if (Report.IsAvailable(FeatureIds.TemperatureMonitoring))
                _temperatureReader = new TemperatureReader();
        }
        LogStage("fan and hardware runtime creation");

        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        await Task.Yield();
        LogStage("overview availability notification");

        await RestoreShutdownPerformanceModeAsync();
        if (Settings.TakeOverFnKeys)
        {
            var error = await _fnKeyManager.StartAsync();
            if (!string.IsNullOrWhiteSpace(error))
            {
                Settings.TakeOverFnKeys = false;
                TrySaveSettingsAfterBackgroundChange(
                    "Fn-key takeover startup rollback");
                SetStatus(L(
                    "Fn 快捷键接管启动失败：",
                    "Fn-key takeover could not be started: ") + error);
            }
        }
        LogStage("startup settings and Fn-key takeover");
        await ApplyPendingGpuModeAsync();
        LogStage("pending GPU mode handling");
        await RefreshAsync(force: true);
        LogStage("initial hardware refresh");
        _ = RefreshWarrantyAsync();
        _pollTimer.Start();
        SyncPowerSettingsLockTimer();
        _osdManager.Sync();
        _sensorRecording.Sync();
        _sensorRecording.RecoverClosedFiles();
        LogStage("background refresh scheduling");
    }

    internal void NotifyStartupReady()
    {
        if (!_automationStartupFired)
        {
            _automationStartupFired = true;
            _ = RunAutomationTriggersAsync(AutomationTriggerKind.ToolkitStarted);
        }
    }

    public void AttachWindow(ToolkitMainWindow window, bool startToTrayRequested)
    {
        _window = window;
        window.Activated += OnWindowActivated;
        InitializeTray();
    }

    internal void NotifyStartupFailure(string message)
    {
        ToolkitLog.Error(message);
        try { _trayIcon?.ShowBalloonTip(5000, "ThinkBook Toolkit", message, Forms.ToolTipIcon.Error); }
        catch (Exception ex) { ToolkitLog.Warning("Startup notification could not be shown: " + ex.Message); }
    }

    private void InitializeAlternativeFullSpeedMethod()
    {
        if (!ShouldInitializeAlternativeFullSpeedMethod(Report, Settings))
        {
            return;
        }

        Settings.UseAlternativeFullSpeedMethod = true;
        Settings.AlternativeFullSpeedMethodInitialized = true;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            ToolkitLog.Info(
                "The fan backend cannot provide native full speed; the " +
                "alternative maximum-RPM method was enabled by default.");
        }
        catch (Exception ex)
        {
            ToolkitLog.Error(
                "The default alternative full-speed setting could not be saved.",
                ex);
        }
    }

    internal static bool ShouldInitializeAlternativeFullSpeedMethod(
        FeatureAvailabilityReport? report,
        AppSettings settings) =>
        report?.IsAvailable(FeatureIds.FanControl) == true &&
        !report.IsAvailable(FeatureIds.FanFullSpeed) &&
        !settings.AlternativeFullSpeedMethodInitialized;

    public void ShowMainWindow()
    {
        if (_window is null)
            return;
        if (!_window.Dispatcher.CheckAccess())
        {
            _window.Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            return;
        }
        _window.ShowInTaskbar = true;
        _window.ShowActivated = true;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    internal void MinimizeMainWindow()
    {
        if (_window is null)
            return;
        if (!_window.Dispatcher.CheckAccess())
        {
            _window.Dispatcher.BeginInvoke(new Action(MinimizeMainWindow));
            return;
        }
        _window.WindowState = WindowState.Minimized;
    }

    internal void ToggleMainWindow()
    {
        if (_window is null)
            return;
        if (!_window.Dispatcher.CheckAccess())
        {
            _window.Dispatcher.BeginInvoke(new Action(ToggleMainWindow));
            return;
        }
        if (_window.IsVisible &&
            _window.WindowState != WindowState.Minimized &&
            _window.IsActive)
            MinimizeMainWindow();
        else
            ShowMainWindow();
    }

    internal void NotifyControlStateChanged() =>
        ControlStateChanged?.Invoke(this, EventArgs.Empty);

    internal async Task<string?> SetFixedRpmGameModeAsync(bool gameMode)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");
        try
        {
            _fanRuntime.RuntimeSetManualFixedMode(gameMode);
            await RefreshAsync(force: true);
            NotifyControlStateChanged();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    internal async Task<string?> SetInputSettingAsync(
        InputSettingKind kind,
        bool enabled)
    {
        try
        {
            if (Settings.TakeOverFnKeys &&
                (kind is InputSettingKind.CapsLockOsd or
                    InputSettingKind.NumLockOsd))
            {
                if (!TrySetLockKeyOsd(kind, enabled, out var saveError))
                    return saveError;
            }
            else
            {
                var confirmed = await Task.Run(() =>
                    InputSettingsController.SetState(kind, enabled));
                if (!confirmed.Supported || confirmed.Enabled != enabled)
                {
                    return L(
                        "硬件未确认新的状态。",
                        "Hardware did not confirm the new state.");
                }
                if ((kind is InputSettingKind.CapsLockOsd or
                    InputSettingKind.NumLockOsd) &&
                    !TrySetLockKeyOsd(kind, enabled, out var saveError))
                {
                    return saveError;
                }
            }
            NotifyControlStateChanged();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public void HideToTray()
    {
        if (_window is null)
            return;
        _window.ShowInTaskbar = false;
        _window.Hide();
    }

    public void RequestExit()
    {
        ExitRequested = true;
        CancelAutomation();
        _window?.Close();
    }

    internal bool ApplicationRestartRequested { get; private set; }
    internal void RequestApplicationRestart()
    {
        if (IsSystemSessionEnding) return;
        ApplicationRestartRequested = true;
        RequestExit();
    }
    internal async Task CancelApplicationRestartAsync()
    {
        ApplicationRestartRequested = false; ExitRequested = false;
        Plugins.ResumeAfterCancelledExit();
        _pollTimer.Start(); SyncPowerSettingsLockTimer();
        if (Settings.TakeOverFnKeys)
        {
            var error = await SetFnKeyTakeoverAsync(true);
            if (!string.IsNullOrWhiteSpace(error)) ToolkitLog.Warning("Fn takeover could not resume after cancelled restart: " + error);
        }
    }

    internal void PrepareForSystemShutdown(ReasonSessionEnding reason)
    {
        if (Interlocked.Exchange(ref _systemSessionEnding, 1) != 0)
            return;

        CancelAutomation();
        ExitRequested = true;
        _pollTimer.Stop();
        _powerSettingsLockTimer.Stop();
        WakeDiagnostics.Reset();
        _hybridAutoGpu.Suspend();
        ToolkitLog.Info(
            $"Windows session is ending ({reason}); stopping background controls.");

        if (_persistSystemSessionState &&
            ShouldRecordShutdownPerformanceMode(reason))
            RecordShutdownPerformanceMode();
        var hotkeysRestoreError =
            _fnKeyManager.StopAndRestoreSynchronously(startService: false);
        if (!string.IsNullOrWhiteSpace(hotkeysRestoreError))
        {
            ToolkitLog.Error(
                "Lenovo Hotkeys could not be restored during Windows shutdown.",
                new InvalidOperationException(hotkeysRestoreError));
        }

        var fansRestored = true;
        if (_fanRuntime is not null &&
            !_fanRuntime.RuntimePrepareForSystemShutdown(out var error))
        {
            fansRestored = false;
            ToolkitLog.Error(
                "Firmware automatic fan control could not be restored during Windows shutdown.",
                new InvalidOperationException(error));
        }
        if (fansRestored)
            _fanWatchdog.TryDisarm(out _);

        // SessionEnding must finish the file synchronously before Windows
        // tears down the dispatcher. Stop preserves the enabled preference,
        // so startup Sync creates a fresh file next time.
        try { _sensorRecording.Stop(); }
        catch (Exception ex)
        {
            ToolkitLog.Error("Sensor recording could not finish during shutdown.", ex);
        }

        Snapshot = Snapshot with
        {
            FanControlRunning = false,
            FullSpeed = false,
            FanTarget = null,
            UpdatedAt = DateTimeOffset.Now
        };
        DisplaySettingsController.Shutdown();
        SoundSettingsController.Shutdown();
    }

    public async Task RestoreForExitAsync()
    {
        CancelAutomation();
        _resumeMode.Cancel();
        if (IsSystemSessionEnding)
            return;
        _pollTimer.Stop();
        _powerSettingsLockTimer.Stop();
        await Plugins.SuspendForExitAsync();
        var hotkeysRestoreError = await _fnKeyManager.StopAsync(
            restoreLenovoHotkeys: true);
        if (!string.IsNullOrWhiteSpace(hotkeysRestoreError))
        {
            ToolkitLog.Warning(
                "Lenovo Hotkeys could not be restored before exit: " +
                hotkeysRestoreError);
        }
        if (_fanRuntime is not null)
            await _fanRuntime.RuntimeRestoreFirmwareAutoAsync();
        _fanWatchdog.TryDisarm(out _);
    }

    private PowerReadContext PowerContext() => new(Snapshot.PerformanceMode, _itsModeReadGeneration,
        _cachedBattery?.IsAcConnected, BetaCpuPowerKind, NvApiGpuPowerEnabled,
        GpuTelemetryControl.SamplingState.Generation, _powerLockRevision);

    // Only call under _powerSettingsGate. Writes and their confirmation reads
    // never use a pre-write sample.
    private Task<PowerSettingsState> ReadPowerSampleAsync(bool fresh = false) =>
        _powerReadback.ReadAsync(PowerContext(), ReadPowerSettingsCore, fresh);

    public async Task<PowerSettingsState> ReadPowerSettingsAsync(bool fresh = true)
    {
        await _powerSettingsGate.WaitAsync();
        try
        {
            return await ReadPowerSampleAsync(fresh);
        }
        finally
        {
            _powerSettingsGate.Release();
        }
    }

    public async Task<PowerSettingsState> ApplyPowerSettingsAsync(
        PowerSettingsState state)
    {
        await _powerSettingsGate.WaitAsync();
        try
        {
            ResetAcceptedPowerLimits();
            var profile = CurrentPowerModeLock(create: false);
            var revision = _powerLockRevision;
            var confirmed = await Task.Run(() =>
                ApplyPowerSettingsCore(state));
            if (revision == _powerLockRevision && ReferenceEquals(profile, CurrentPowerModeLock(create: false)))
            {
                _cachedPowerSettings = confirmed;
                Snapshot = Snapshot with { PowerSettings = confirmed };
                UpdatePowerLockTargetAfterApply(confirmed, state);
            }
            return confirmed;
        }
        finally
        {
            _powerSettingsGate.Release();
        }
    }

    internal PowerSettingsState? GetDefaultPowerSettingsState(ItsMode mode)
    {
        var state = PowerSettingsController.GetDefaultState(mode);
        return state is null || !NvApiGpuPowerEnabled
            ? state
            : NvPcfPowerPolicy.FromLegacy(state);
    }

    public async Task<PowerSettingsState> RestoreDefaultPowerSettingsAsync(
        ItsMode mode)
    {
        if (!NvApiGpuPowerEnabled)
            throw new NotSupportedException(
                "NVAPI GPU power control is not enabled.");
        await _powerSettingsGate.WaitAsync();
        try
        {
            ResetAcceptedPowerLimits();
            var confirmed = await Task.Run(() =>
            {
                NvPcfPowerController.ResetToDefaults();
                PowerSettingsState? wmi = null;
                var defaults = PowerSettingsController.GetDefaultState(mode);
                if (defaults is not null &&
                    PowerSettingsController.CurrentProfile.Writable)
                {
                    try
                    {
                        var wmiDefaults = defaults with
                        {
                            AvailableSettings =
                                defaults.AvailableSettings &
                                ~NvPcfPowerPolicy.LegacyGpuMask
                        };
                        wmi = PowerSettingsController.WriteAndReadState(
                            wmiDefaults);
                    }
                    catch (Exception ex)
                    {
                        ToolkitLog.Warning(
                            "nvpcf was reset, but Lenovo WMI defaults could " +
                            "not be restored: " + ex.Message);
                        wmi = TryReadWmiPowerSettings();
                    }
                }
                else
                {
                    wmi = TryReadWmiPowerSettings();
                }
                return NvPcfPowerPolicy.Merge(
                    wmi,
                    NvPcfPowerController.ReadAfterReset());
            });
            _cachedPowerSettings = confirmed;
            Snapshot = Snapshot with { PowerSettings = confirmed };
            UpdatePowerLockTargetAfterApply(confirmed);
            return confirmed;
        }
        finally
        {
            _powerSettingsGate.Release();
        }
    }

    public Task<string?> SetNvApiGpuPowerEnabledAsync(bool enabled) =>
        ChangeNvApiGpuPowerAsync(enabled, automatic: false);

    private async Task<string?> ChangeNvApiGpuPowerAsync(bool enabled, bool automatic,
        Func<bool, Task<PowerSettingsState>>? switchForTesting = null, Action? saveForTesting = null)
    {
        if (enabled == NvApiGpuPowerEnabled &&
            (automatic || enabled == Settings.UseNvApiGpuPower))
            return null;
        if (enabled &&
            (!NvApiGpuPowerVisible || Report?.IsAvailable(FeatureIds.NvApiGpuPower) != true))
        {
            return L(
                "当前设备无法读取全部四项 NVPCF 功耗参数。",
                "All four NVPCF power values are unavailable on this device.");
        }

        _powerSettingsLockTimer.Stop();
        await _powerSettingsGate.WaitAsync();
        var changed = false;
        string? failure = null;
        _ = CurrentPowerModeLock(create: false);
        var previousEnabled = Settings.UseNvApiGpuPower;
        var previousActive = NvApiGpuPowerEnabled;
        var previousLegacyProfiles = ClonePowerModeLocks(
            Settings.PowerSettingsLocksByMode);
        var previousNvApiProfiles = ClonePowerModeLocks(
            Settings.NvApiPowerSettingsLocksByMode);
        var previousLocks = Settings.PowerSettingsLocks;
        var previousTarget = Settings.PowerSettingsLockTarget;
        try
        {
            if (automatic && enabled && !Settings.UseNvApiGpuPower)
                return null; // A manual disable may have completed while waiting for the gate.
            if (enabled && (!NvApiGpuPowerVisible || Report?.IsAvailable(FeatureIds.NvApiGpuPower) != true))
                throw new InvalidOperationException("NVPCF is no longer available.");
            ResetAcceptedPowerLimits();
            if (!enabled && !NvApiGpuPowerEnabled)
            {
                if (automatic) return null;
                // Cancel a pending automatic restore without touching an unavailable driver.
                Settings.UseNvApiGpuPower = false;
                if (saveForTesting is null) CurveProfileStore.SaveSettings(Settings);
                else saveForTesting();
                return null;
            }
            PowerSettingsState confirmed;
            if (switchForTesting is not null)
                confirmed = await switchForTesting(enabled);
            else
            {
                var source = automatic && !enabled
                    ? _cachedPowerSettings ?? Snapshot.PowerSettings ?? NvPcfPowerPolicy.EmptyState()
                    : await Task.Run(ReadPowerSettingsCore);
                confirmed = enabled ? await EnableNvApiGpuPowerCoreAsync(source) : await DisableNvApiGpuPowerCoreAsync(source);
            }
            NvApiGpuPowerEnabled = enabled;
            if (!automatic)
                Settings.UseNvApiGpuPower = enabled;
            _cachedPowerSettings = confirmed;
            SyncLegacyPowerLockFields();
            if (saveForTesting is null) CurveProfileStore.SaveSettings(Settings);
            else saveForTesting();
            changed = true;
            ToolkitLog.Info(
                $"NVAPI GPU power control changed: enabled={enabled}.");
        }
        catch (Exception ex)
        {
            Settings.UseNvApiGpuPower = previousEnabled;
            NvApiGpuPowerEnabled = previousActive;
            Settings.PowerSettingsLocksByMode = previousLegacyProfiles;
            Settings.NvApiPowerSettingsLocksByMode = previousNvApiProfiles;
            Settings.PowerSettingsLocks = previousLocks;
            Settings.PowerSettingsLockTarget = previousTarget;
            ToolkitLog.Error(
                "NVAPI GPU power control could not be changed.",
                ex);
            failure = ex.GetBaseException().Message;
        }
        finally
        {
            _powerSettingsGate.Release();
            SyncPowerSettingsLockTimer();
        }

        if (changed)
        {
            if (switchForTesting is null) await EnforcePowerSettingsLockAsync();
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            if (!automatic)
                await RefreshAsync(force: true);
        }
        return failure;
    }

    public string? SetBetaCpuPowerEnabled(bool intel, bool enabled)
    {
        var feature = intel ? FeatureIds.IntelMmioCpuPower :
            FeatureIds.AmdZenStatesCpuPower;
        if (enabled && Report?.IsAvailable(feature) != true)
        {
            var detail = Report?.Items.FirstOrDefault(item =>
                item.Id == feature)?.Detail;
            return L("当前 CPU Beta 功耗接口不可用：",
                       "The CPU Beta power interface is unavailable: ") +
                   (string.IsNullOrWhiteSpace(detail)
                       ? L("未通过功能检测。", "capability detection failed.")
                       : detail);
        }
        var oldIntel = Settings.UseIntelMmioCpuPower;
        var oldAmd = Settings.UseAmdZenStatesCpuPower;
        var previousLegacyProfiles = ClonePowerModeLocks(Settings.PowerSettingsLocksByMode);
        var previousNvApiProfiles = ClonePowerModeLocks(Settings.NvApiPowerSettingsLocksByMode);
        try
        {
            Settings.UseIntelMmioCpuPower = intel && enabled;
            Settings.UseAmdZenStatesCpuPower = !intel && enabled;
            if (oldIntel != Settings.UseIntelMmioCpuPower || oldAmd != Settings.UseAmdZenStatesCpuPower)
                ResetAcceptedPowerLimits();
            CurveProfileStore.SaveSettings(Settings);
            _cachedPowerSettings = null;
            _powerReadback.Invalidate();
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }
        catch (Exception ex)
        {
            Settings.UseIntelMmioCpuPower = oldIntel;
            Settings.UseAmdZenStatesCpuPower = oldAmd;
            Settings.PowerSettingsLocksByMode = previousLegacyProfiles;
            Settings.NvApiPowerSettingsLocksByMode = previousNvApiProfiles;
            return ex.Message;
        }
    }

    private async Task<PowerSettingsState> EnableNvApiGpuPowerCoreAsync(
        PowerSettingsState legacy)
    {
        if (_nvApiDefaultsResetPending)
        {
            await Task.Run(NvPcfPowerController.ResetAllPowerOverrides);
            _nvApiDefaultsResetPending = false;
        }
        if (legacy.Atpp is null &&
            PowerSettingsController.GetDefaultState(Snapshot.ItsMode) is
            { Atpp: { } defaultAtpp })
        {
            legacy = legacy with
            {
                Atpp = defaultAtpp,
                AvailableSettings = legacy.AvailableSettings |
                    PowerSettingsController.Flag(PowerSetting.Atpp)
            };
        }
        var nvSnapshot = await Task.Run(NvPcfPowerController.Read);
        var current = NvPcfPowerPolicy.Merge(
            legacy,
            nvSnapshot);
        var converted = NvPcfPowerPolicy.FromLegacy(legacy);
        var profile = PowerModeLock(
            Settings.NvApiPowerSettingsLocksByMode,
            Snapshot.ItsMode,
            create: true) ?? new PowerModeLockSettings();
        var convertible = NvPcfPowerPolicy.ConvertibleSettingsFromWmi(
            PowerSettingsController.CurrentProfile,
            legacy);
        var settings = new[]
        {
            PowerSetting.NvPcfAcTargetTppLimit,
            PowerSetting.NvPcfAcDefaultGpuLimit,
            PowerSetting.NvPcfAcMinGpuLimit,
            PowerSetting.NvPcfAcMaxGpuLimit,
            PowerSetting.NvApiGpuTemperatureLimit
        }.Where(setting =>
            (convertible & PowerSettingsController.Flag(setting)) != 0)
         .ToArray();
        ToolkitLog.Info(
            settings.Length == 0
                ? "NVAPI Beta toggle will preserve all current GPU power " +
                  "values because none has a writable Lenovo WMI counterpart."
                : "NVAPI Beta toggle will convert only writable Lenovo WMI " +
                  "counterparts: " + string.Join(", ", settings));
        var desired = ApplyConvertedOrLockedValues(
            current,
            converted,
            profile,
            settings,
            out var selection);
        var written = selection.Any
            ? await Task.Run(() =>
                NvPcfPowerController.WriteAndRead(desired, selection))
            : nvSnapshot;
        var confirmed = NvPcfPowerPolicy.Merge(
            legacy,
            written);
        profile.Target = UpdateProfileTarget(
            profile.Target,
            confirmed,
            settings,
            profile.Locks);
        PowerLockAcceptancePolicy.Accept(profile, confirmed, selection);
        return confirmed;
    }

    private async Task<PowerSettingsState> DisableNvApiGpuPowerCoreAsync(
        PowerSettingsState nvState)
    {
        var converted = NvPcfPowerPolicy.ToLegacy(nvState);
        try
        {
            await Task.Run(NvPcfPowerController.ResetAllPowerOverrides);
            _nvApiDefaultsResetPending = false;
        }
        catch (Exception ex)
        {
            _nvApiDefaultsResetPending = true;
            NvPcfPowerController.Shutdown();
            ToolkitLog.Error(
                "NVAPI GPU power overrides could not be reset while " +
                "disabling the feature; the feature will still be disabled.",
                ex);
            SetStatus(L(
                "NVAPI 功耗调整已关闭，但恢复 NVIDIA 默认功耗设置失败：",
                "NVAPI power control was disabled, but NVIDIA defaults could not be restored: ") +
                ex.GetBaseException().Message);
        }
        return TryReadWmiPowerSettings() ?? converted;
    }

    private static PowerSettingsState ApplyConvertedOrLockedValues(
        PowerSettingsState current,
        PowerSettingsState converted,
        PowerModeLockSettings profile,
        IEnumerable<PowerSetting> settings,
        out PowerSettingsLockSelection selection)
    {
        var desired = current;
        selection = new PowerSettingsLockSelection();
        foreach (var setting in settings)
        {
            if (!current.IsAvailable(setting))
                continue;
            var source = profile.Locks.IsLocked(setting) &&
                         profile.Target is { } target &&
                         target.IsAvailable(setting) &&
                         PowerSettingsController.Value(target, setting).HasValue
                ? target
                : converted;
            if (!source.IsAvailable(setting) ||
                !PowerSettingsController.Value(source, setting).HasValue)
                continue;
            desired = PowerSettingsController.WithSetting(
                desired,
                source,
                setting);
            selection = selection.With(setting, true);
        }
        return desired;
    }

    private static PowerSettingsState? UpdateProfileTarget(
        PowerSettingsState? previous,
        PowerSettingsState current,
        IEnumerable<PowerSetting> settings,
        PowerSettingsLockSelection locks)
    {
        if (!locks.Any)
            return null;
        var target = PowerSettingsController.IsValidState(previous)
            ? previous!
            : current;
        foreach (var setting in settings)
        {
            if (!locks.IsLocked(setting) && current.IsAvailable(setting))
                target = PowerSettingsController.WithSetting(
                    target,
                    current,
                    setting);
        }
        return target;
    }

    private PowerSettingsState ReadPowerSettingsCore()
    {
        var wmi = TryReadWmiPowerSettings();
        if (IntelMmioCpuPowerEnabled)
            wmi = MergeBetaCpu(wmi, IntelMmioPowerController.Read());
        else if (AmdZenStatesCpuPowerEnabled)
            wmi = MergeBetaCpu(wmi, AmdZenStatesPowerController.Read());
        if (NvApiGpuPowerEnabled)
        {
            if (GpuTelemetryControl.Mode != GpuTelemetryMode.Full)
            {
                if (_cachedPowerSettings is { } cached &&
                    NvPcfPowerPolicy.TryValues(
                        cached,
                        out var target,
                        out var @default,
                        out var minimum,
                        out var maximum))
                {
                    var bounds = NvPcfPowerController.CachedSliderBounds ??
                                 (@default, maximum);
                    return NvPcfPowerPolicy.Merge(
                        wmi,
                        new NvPcfPowerSnapshot(
                            target,
                            @default,
                            minimum,
                            maximum,
                            bounds.MinimumW,
                            bounds.MaximumW,
                            cached.NvPcfDynamicBoostEnabled,
                            cached.NvApiGpuTemperatureLimit,
                            NvPcfPowerController.CachedTemperatureBounds?.MinimumC,
                            NvPcfPowerController.CachedTemperatureBounds?.MaximumC,
                            "Cached while dGPU is unavailable"));
                }
                return wmi ?? throw new InvalidOperationException(
                    "The discrete GPU is unavailable, so NVPCF values cannot be read.");
            }
            try { return NvPcfPowerPolicy.Merge(wmi, NvPcfPowerController.Read()); }
            catch { Interlocked.Exchange(ref _nvApiReadFailed, 1); throw; }
        }
        return wmi ?? throw new InvalidOperationException(
            "No power values could be read.");
    }

    private PowerSettingsState ApplyPowerSettingsCore(
        PowerSettingsState state)
    {
        BetaCpuPowerSnapshot? beta = null;
        if (IntelMmioCpuPowerEnabled)
            beta = IntelMmioPowerController.Write(
                state.CpuPl1, state.CpuPl2, state.CpuTurboTimeLimit);
        else if (AmdZenStatesCpuPowerEnabled)
        {
            var names = BetaCpuPowerKind == ThinkBookToolkit.BetaCpuPowerKind.AmdPbo
                ? new[] { "ppt", "tdc", "edc" }
                : new[] { "stapm", "fast", "slow" };
            _ = AmdZenStatesPowerController.Write(names[0], state.CpuPl1);
            _ = AmdZenStatesPowerController.Write(names[1], state.CpuPl2);
            _ = AmdZenStatesPowerController.Write(names[2], state.CpuTurboTimeLimit);
            if (state.IsAvailable(PowerSetting.CpuTemperatureLimit))
                _ = AmdZenStatesPowerController.Write("tctlmax", state.CpuTemperatureLimit);
            beta = AmdZenStatesPowerController.Read();
        }
        if (!NvApiGpuPowerEnabled && beta is null)
            return PowerSettingsController.WriteAndReadState(state);
        if (!NvApiGpuPowerEnabled)
        {
            var draft = state with { AvailableSettings =
                state.AvailableSettings & ~BetaCpuMask() };
            var wmiOnly = PowerSettingsController.CurrentProfile.Writable &&
                          Report?.IsAvailable(FeatureIds.PowerSettings) == true
                ? PowerSettingsController.WriteAndReadState(draft)
                : TryReadWmiPowerSettings();
            return MergeBetaCpu(wmiOnly, beta!);
        }
        if (GpuTelemetryControl.Mode != GpuTelemetryMode.Full)
            throw new InvalidOperationException(
                "The discrete GPU is unavailable, so NVPCF values cannot be written.");
        if (!NvPcfPowerPolicy.IsValid(state))
            throw new ArgumentException(
                "All four NVPCF power values must be positive integers.",
                nameof(state));

        PowerSettingsState? wmi = null;
        if (PowerSettingsController.CurrentProfile.Writable &&
            Report?.IsAvailable(FeatureIds.PowerSettings) == true)
        {
            try
            {
                var wmiDraft = state with
                {
                    AvailableSettings =
                        state.AvailableSettings &
                        ~NvPcfPowerPolicy.NvPcfMask &
                        ~NvPcfPowerPolicy.LegacyGpuMask &
                        ~BetaCpuMask()
                };
                wmi = PowerSettingsController.WriteAndReadState(wmiDraft);
            }
            catch (Exception ex)
            {
                ToolkitLog.Warning(
                    "Lenovo WMI power values could not be written while " +
                    "NVAPI GPU power control remains active: " + ex.Message);
                SetStatus(L(
                    "联想功耗接口写入失败；NVAPI GPU 功耗参数将继续应用。",
                    "Lenovo power values could not be written; the NVAPI GPU power values will still be applied."));
                wmi = TryReadWmiPowerSettings();
            }
        }
        else
        {
            wmi = TryReadWmiPowerSettings();
        }
        var nvPcf = NvPcfPowerController.WriteAndRead(state);
        var result = NvPcfPowerPolicy.Merge(wmi, nvPcf);
        return beta is null ? result : MergeBetaCpu(result, beta);
    }

    private PowerSettingAvailability BetaCpuMask() =>
        IntelMmioCpuPowerEnabled
            ? PowerSettingsController.Flag(PowerSetting.CpuPl1) |
              PowerSettingsController.Flag(PowerSetting.CpuPl2) |
              PowerSettingsController.Flag(PowerSetting.CpuTurboTimeLimit)
            : AmdZenStatesCpuPowerEnabled
                ? PowerSettingsController.Flag(PowerSetting.CpuPl1) |
                  PowerSettingsController.Flag(PowerSetting.CpuPl2) |
                  PowerSettingsController.Flag(PowerSetting.CpuTurboTimeLimit) |
                  PowerSettingsController.Flag(PowerSetting.CpuTemperatureLimit)
                : PowerSettingAvailability.None;

    private static PowerSettingsState MergeBetaCpu(
        PowerSettingsState? state,
        BetaCpuPowerSnapshot beta)
    {
        state ??= new PowerSettingsState(0, 0, 0, 0, 0, 0, 0, 0)
        { AvailableSettings = PowerSettingAvailability.None };
        var names = beta.Kind == ThinkBookToolkit.BetaCpuPowerKind.AmdPbo
            ? new[] { "ppt", "tdc", "edc" }
            : beta.Kind == ThinkBookToolkit.BetaCpuPowerKind.AmdApu
                ? new[] { "stapm", "fast", "slow" }
                : new[] { "pl1", "pl2", "turbo" };
        var available = state.AvailableSettings |
            PowerSettingsController.Flag(PowerSetting.CpuPl1) |
            PowerSettingsController.Flag(PowerSetting.CpuPl2) |
            PowerSettingsController.Flag(PowerSetting.CpuTurboTimeLimit);
        if (beta.TctlMax.HasValue)
            available |= PowerSettingsController.Flag(PowerSetting.CpuTemperatureLimit);
        return state with
        {
            CpuPl1 = beta.Values[names[0]], CpuPl2 = beta.Values[names[1]],
            CpuTurboTimeLimit = beta.Values[names[2]],
            CpuTemperatureLimit = beta.TctlMax ?? state.CpuTemperatureLimit,
            AvailableSettings = available,
            BetaCpuPowerKind = beta.Kind
        };
    }

    private PowerSettingsState? TryReadWmiPowerSettings()
    {
        if (Report?.IsAvailable(FeatureIds.PowerSettings) != true)
            return null;
        try
        {
            return PowerSettingsController.ReadState();
        }
        catch (Exception ex)
        {
            if (!NvApiGpuPowerEnabled)
                throw;
            ToolkitLog.Warning(
                "WMI power values are unavailable while NVAPI GPU power " +
                "control remains usable: " + ex.Message);
            return null;
        }
    }

    private void UpdatePowerLockTargetAfterApply(
        PowerSettingsState confirmed, PowerSettingsState? requested = null)
    {
        var modeLock = CurrentPowerModeLock(create: false);
        if (modeLock?.Locks is not { Any: true })
        {
            TrySaveSettingsAfterBackgroundChange("power clamp acceptance reset");
            return;
        }
        modeLock.Target = requested ?? confirmed;
        PowerLockAcceptancePolicy.Accept(modeLock, confirmed, modeLock.Locks);
        var inactiveProfiles = NvApiGpuPowerEnabled
            ? Settings.PowerSettingsLocksByMode
            : Settings.NvApiPowerSettingsLocksByMode;
        var inactive = PowerModeLock(
            inactiveProfiles,
            Snapshot.ItsMode,
            create: false);
        if (inactive is not null)
        {
            var inactiveTarget = PowerSettingsController.IsValidState(
                inactive.Target)
                ? inactive.Target!
                : confirmed;
            foreach (var setting in new[]
                     {
                         PowerSetting.CpuPl1,
                         PowerSetting.CpuPl2,
                         PowerSetting.CpuTemperatureLimit,
                         PowerSetting.CpuTurboTimeLimit
                     })
            {
                if (inactive.Locks.IsLocked(setting))
                    inactiveTarget = PowerSettingsController.WithSetting(
                        inactiveTarget,
                        requested ?? confirmed,
                        setting);
            }
            inactive.Target = inactive.Locks.Any ? inactiveTarget : null;
            var common = inactive.Locks with
            {
                GpuPowerBoost = false, GpuConfigurableTgp = false, GpuTemperatureLimit = false,
                GpuToCpuDynamicBoost = false, Atpp = false,
                NvPcfAcTargetTppLimit = false, NvPcfAcDefaultGpuLimit = false,
                NvPcfAcMinGpuLimit = false, NvPcfAcMaxGpuLimit = false,
                NvPcfDynamicBoost = false, NvApiGpuTemperatureLimit = false
            };
            PowerLockAcceptancePolicy.Accept(inactive, confirmed, common);
        }
        Settings.PowerSettingsLocks = modeLock.Locks;
        Settings.PowerSettingsLockTarget = modeLock.Target;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
        }
        catch (Exception ex)
        {
            SetStatus(L(
                "功耗设置已应用，但新的锁定目标无法保存：",
                "Power settings were applied, but the new lock target could not be saved: ") + ex.Message);
        }
    }

    private static Dictionary<string, PowerModeLockSettings> ClonePowerModeLocks(
        Dictionary<string, PowerModeLockSettings>? source)
    {
        var result = new Dictionary<string, PowerModeLockSettings>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source ?? [])
        {
            result[pair.Key] = new PowerModeLockSettings
            {
                Locks = pair.Value.Locks with { },
                Target = pair.Value.Target,
                AcceptedTarget = pair.Value.AcceptedTarget
            };
        }
        return result;
    }

    private static PowerModeLockSettings? PowerModeLock(
        Dictionary<string, PowerModeLockSettings> profiles,
        ItsMode mode,
        bool create)
    {
        if (mode == ItsMode.Unknown)
            return null;
        var key = mode.ToString();
        if (profiles.TryGetValue(key, out var profile))
            return profile;
        if (!create)
            return null;
        profile = new PowerModeLockSettings();
        profiles[key] = profile;
        return profile;
    }

    private void SyncLegacyPowerLockFields()
    {
        var modeLock = CurrentPowerModeLock(create: false);
        Settings.PowerSettingsLocks = modeLock is null
            ? new PowerSettingsLockSelection() : modeLock.Locks with { };
        Settings.PowerSettingsLockTarget = modeLock?.Target;
    }

    public Task<GpuWorkerCommandResponse> QueryDiscreteGpuApplicationsAsync() =>
        Task.Run(() =>
        {
            if (GpuTelemetryControl.Mode is GpuTelemetryMode.Paused or GpuTelemetryMode.IntegratedOnly)
                return GpuWorkerCommandResponse.Failure(L("NVIDIA 查询已暂停以便独显休眠。", "NVIDIA polling is paused to allow the GPU to sleep."));
            return _fanRuntime is not null
            ? _fanRuntime.RuntimeQueryDiscreteGpuApplications()
            : _temperatureReader?.QueryDiscreteGpuApplications() ??
              GpuWorkerCommandResponse.Failure(
                  L("独立显卡监控不可用。", "Discrete GPU monitoring is unavailable."));
        });

    public async Task<GpuWorkerCommandResponse>
        KillDiscreteGpuApplicationsAsync()
    {
        var result = await Task.Run(() => _fanRuntime is not null
            ? _fanRuntime.RuntimeKillDiscreteGpuApplications()
            : _temperatureReader?.KillDiscreteGpuApplications() ??
              GpuWorkerCommandResponse.Failure(
                  L("独立显卡监控不可用。", "Discrete GPU monitoring is unavailable.")));
        if (result.AffectedProcesses > 0)
            await RefreshAsync(force: true);
        return result;
    }

    public async Task<string?> RestartDiscreteGpuAsync()
    {
        if (_gpuRestartBusy || !DiscreteGpuStatusFormatter.IsRestartMode(Snapshot.GpuMode) ||
            !DiscreteGpuStatusFormatter.CanRestart(Snapshot.Temperatures?.DiscreteGpuState))
            return L("当前状态无法重启独立显卡。", "The discrete GPU cannot be restarted in its current state.");
        _gpuRestartBusy = true;
        _powerSettingsLockTimer.Stop();
        await _powerSettingsGate.WaitAsync();
        try
        {
            var presence = await Task.Run(() => _gpuPresence.Capture(force: true));
            if (!presence.Reliable || presence.MatchingDeviceIds.Count != 1)
                return L("无法唯一确定要重启的独立显卡。", "Could not identify a unique discrete GPU to restart.");
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                var start = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add("/restart-device");
                start.ArgumentList.Add(presence.MatchingDeviceIds[0]);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("PnPUtil did not start.");
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var detail = (await output) + (await error);
                if (process.ExitCode != 0)
                    return L("重启独立显卡失败：", "Discrete GPU restart failed: ") + detail.Trim();
            }
            else if (await Task.Run(() => DiscreteGpuPresenceDetector.RestartLegacyDisplayDevice(presence.MatchingDeviceIds[0])))
            {
                return L("Windows 需要重启系统才能完成显卡重启。", "Restart Windows to complete the GPU restart.");
            }
            _cachedPowerSettings = null;
            _powerReadback.Invalidate();
            GraphicsDeviceNodes.Invalidate();
            _firmwareChecks.RequireCheck();
            NvPcfPowerController.Shutdown();
            GpuTelemetryControl.RestartWorkers();
            _nextGpuOverclockRetry = DateTimeOffset.MinValue;
            return null;
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Discrete GPU restart failed.", ex);
            return ex.GetBaseException().Message;
        }
        finally
        {
            _powerSettingsGate.Release();
            _gpuRestartBusy = false;
            SyncPowerSettingsLockTimer();
            await RefreshAsync(force: true);
        }
    }

    public async Task<string?> SetGpuOverclockEnabledAsync(bool enabled)
    {
        if (Snapshot.Temperatures?.DiscreteGpuState is
            DiscreteGpuActivityState.Off or DiscreteGpuActivityState.NotPresent)
        {
            return L(
                "独立显卡已关闭，无法更改超频状态。",
                "The discrete GPU is off, so its overclock state cannot be changed.");
        }

        var previous = GpuOverclockPolicy.Normalize(Settings.GpuOverclock);
        var result = enabled
            ? await ExecuteGpuOverclockAsync(previous, force: true)
            : await ResetGpuOverclockAsync();
        if (!result.Success)
            return result.Error;

        previous.Enabled = enabled;
        try
        {
            Settings.GpuOverclock = previous;
            CurveProfileStore.SaveSettings(Settings);
            _nextGpuOverclockRetry = DateTimeOffset.MinValue;
            return null;
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("GPU overclock state could not be saved.", ex);
            return ex.Message;
        }
    }

    public bool TrySetGpuOverclockStartupEnabled(
        bool enabled,
        out string? error)
    {
        var previous = Settings.AutoEnableGpuOverclockOnStartup;
        Settings.AutoEnableGpuOverclockOnStartup = enabled;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.AutoEnableGpuOverclockOnStartup = previous;
            ToolkitLog.Error(
                "GPU overclock startup preference could not be saved.",
                ex);
            error = ex.Message;
            return false;
        }
    }

    public async Task<string?> SaveGpuOverclockSettingsAsync(
        GpuOverclockSettings settings,
        bool applyEvenIfDisabled = false)
    {
        if (!GpuOverclockPolicy.TryValidate(settings, out var error))
            return error;
        settings = GpuOverclockPolicy.Normalize(settings);

        if (!applyEvenIfDisabled && (settings.CoreFrequencyOffsetEnabled || settings.MemoryFrequencyOffsetEnabled))
        {
            var rangeResponse = await ReadGpuOverclockRangesAsync();
            if (!rangeResponse.Success || rangeResponse.OverclockRanges is null)
                return L("无法读取驱动超频范围：", "Could not read driver overclock ranges: ") + rangeResponse.Error;
            if (!GpuOverclockPolicy.TryValidateOffsets(settings, rangeResponse.OverclockRanges, out error))
                return error;
        }

        var enabled = Settings.GpuOverclock.Enabled;
        settings.Enabled = enabled;
        if (enabled || applyEvenIfDisabled)
        {
            if (Snapshot.Temperatures?.DiscreteGpuState is
                DiscreteGpuActivityState.Off or DiscreteGpuActivityState.NotPresent)
            {
                return L(
                    "独立显卡已关闭，当前设置无法应用。",
                    "The discrete GPU is off, so these settings cannot be applied.");
            }
            var result = applyEvenIfDisabled && GpuOverclockPolicy.IsDefault(settings)
                ? await ResetGpuOverclockAsync()
                : await ExecuteGpuOverclockAsync(settings, force: true);
            if (!result.Success)
                return result.Error;
        }

        var previous = Settings.GpuOverclock;
        try
        {
            Settings.GpuOverclock = settings;
            CurveProfileStore.SaveSettings(Settings);
            _nextGpuOverclockRetry = DateTimeOffset.MinValue;
            return null;
        }
        catch (Exception ex)
        {
            Settings.GpuOverclock = previous;
            ToolkitLog.Error("GPU overclock settings could not be saved.", ex);
            return ex.Message;
        }
    }

    internal Task<GpuWorkerCommandResponse> ReadGpuOverclockRangesAsync() =>
        Task.Run(() => _fanRuntime is not null
            ? _fanRuntime.RuntimeReadGpuOverclockRanges()
            : _temperatureReader?.ReadGpuOverclockRanges() ??
                GpuWorkerCommandResponse.Failure(L("独立显卡监控不可用。", "Discrete GPU monitoring is unavailable.")));

    private Task<GpuWorkerCommandResponse> ExecuteGpuOverclockAsync(
        GpuOverclockSettings settings,
        bool force = false) =>
        Task.Run(() => _fanRuntime is not null
            ? _fanRuntime.RuntimeApplyGpuOverclock(settings, force)
            : _temperatureReader?.ApplyGpuOverclock(settings, force) ??
              GpuWorkerCommandResponse.Failure(
                  L("独立显卡监控不可用。", "Discrete GPU monitoring is unavailable.")));

    private Task<GpuWorkerCommandResponse> ResetGpuOverclockAsync() =>
        Task.Run(() => _fanRuntime is not null
            ? _fanRuntime.RuntimeResetGpuOverclock()
            : _temperatureReader?.ResetGpuOverclock() ??
              GpuWorkerCommandResponse.Failure(
                  L("独立显卡监控不可用。", "Discrete GPU monitoring is unavailable.")));

    public bool TrySetPowerSettingLock(
        PowerSetting setting,
        bool enabled,
        PowerSettingsState? target,
        out string? error)
    {
        var previousLegacyProfiles = ClonePowerModeLocks(
            Settings.PowerSettingsLocksByMode);
        var previousNvApiProfiles = ClonePowerModeLocks(
            Settings.NvApiPowerSettingsLocksByMode);
        if (enabled &&
            (!CanWritePowerSetting(setting) ||
             !PowerSettingsController.IsValidState(target) ||
             !target!.IsAvailable(setting) ||
             !PowerSettingsController.Value(target, setting).HasValue))
        {
            error = L(
                "此功耗参数当前不可写，或尚未成功读取当前值。",
                "This power value is not currently writable, or its current value has not been read successfully.");
            return false;
        }

        var modeLock = CurrentPowerModeLock(create: enabled);
        if (modeLock is null)
        {
            error = L(
                "无法确定当前性能模式。",
                "The current performance mode could not be determined.");
            return false;
        }
        var previousSelection = modeLock.Locks with { };
        var previousTarget = modeLock.Target;
        var selection = previousSelection.With(setting, enabled);
        modeLock.Locks = selection;
        if (enabled)
        {
            modeLock.Target =
                PowerSettingsController.IsValidState(previousTarget)
                    ? PowerSettingsController.WithSetting(
                        previousTarget!,
                        target!,
                        setting)
                    : target;
        }
        else if (!selection.Any)
        {
            modeLock.Target = null;
        }
        MirrorCommonPowerLock(setting, enabled, target);
        ResetAcceptedPowerLimits();
        Settings.PowerSettingsLocks = modeLock.Locks;
        Settings.PowerSettingsLockTarget = modeLock.Target;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            SyncPowerSettingsLockTimer();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.PowerSettingsLocksByMode = previousLegacyProfiles;
            Settings.NvApiPowerSettingsLocksByMode = previousNvApiProfiles;
            Settings.PowerSettingsLocks = previousSelection;
            Settings.PowerSettingsLockTarget = previousTarget;
            SyncPowerSettingsLockTimer();
            error = ex.Message;
            return false;
        }
    }

    private void MirrorCommonPowerLock(
        PowerSetting setting,
        bool enabled,
        PowerSettingsState? target)
    {
        if (setting is not (PowerSetting.CpuPl1 or PowerSetting.CpuPl2 or
            PowerSetting.CpuTemperatureLimit or
            PowerSetting.CpuTurboTimeLimit))
            return;
        var inactiveProfiles = NvApiGpuPowerEnabled
            ? Settings.PowerSettingsLocksByMode
            : Settings.NvApiPowerSettingsLocksByMode;
        var inactive = PowerModeLock(
            inactiveProfiles,
            Snapshot.ItsMode,
            create: enabled);
        if (inactive is null)
            return;
        inactive.Locks = inactive.Locks.With(setting, enabled);
        if (enabled && target is not null)
        {
            inactive.Target = PowerSettingsController.IsValidState(inactive.Target)
                ? PowerSettingsController.WithSetting(
                    inactive.Target!, target, setting)
                : target;
        }
        else if (!inactive.Locks.Any)
        {
            inactive.Target = null;
        }
    }

    internal bool CanWritePowerSetting(PowerSetting setting)
    {
        if (setting is PowerSetting.NvPcfAcTargetTppLimit or
            PowerSetting.NvPcfAcDefaultGpuLimit or
            PowerSetting.NvPcfAcMinGpuLimit or
            PowerSetting.NvPcfAcMaxGpuLimit or
            PowerSetting.NvPcfDynamicBoost or
            PowerSetting.NvApiGpuTemperatureLimit)
        {
            return NvApiGpuPowerEnabled;
        }

        if (NvApiGpuPowerEnabled && setting is
            PowerSetting.GpuPowerBoost or
            PowerSetting.GpuConfigurableTgp or
            PowerSetting.GpuTemperatureLimit or
            PowerSetting.GpuToCpuDynamicBoost or
            PowerSetting.Atpp)
        {
            return false;
        }

        if (AmdZenStatesCpuPowerEnabled && setting is
            PowerSetting.CpuPl1 or
            PowerSetting.CpuPl2 or
            PowerSetting.CpuTurboTimeLimit or
            PowerSetting.CpuTemperatureLimit)
        {
            return true;
        }

        if (IntelMmioCpuPowerEnabled && setting is
            PowerSetting.CpuPl1 or
            PowerSetting.CpuPl2 or
            PowerSetting.CpuTurboTimeLimit)
        {
            return true;
        }

        return PowerSettingsController.IsWmiWritableSetting(
            PowerSettingsController.CurrentProfile,
            setting);
    }

    private PowerSettingsLockSelection WritablePowerLocks(
        PowerSettingsLockSelection selection)
    {
        var filtered = selection with { };
        foreach (var setting in Enum.GetValues<PowerSetting>())
        {
            if (filtered.IsLocked(setting) &&
                !CanWritePowerSetting(setting))
            {
                filtered = filtered.With(setting, false);
            }
        }
        return filtered;
    }

    public bool TrySetPowerSettingsLockInterval(
        int seconds,
        out string? error)
    {
        if (!PowerSettingsController.IsSupportedLockInterval(seconds))
        {
            error = L(
                "功耗锁定间隔无效。",
                "The power lock interval is invalid.");
            return false;
        }

        var previous = Settings.PowerSettingsLockIntervalSeconds;
        Settings.PowerSettingsLockIntervalSeconds = seconds;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            SyncPowerSettingsLockTimer();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.PowerSettingsLockIntervalSeconds = previous;
            SyncPowerSettingsLockTimer();
            error = ex.Message;
            return false;
        }
    }

    internal async Task<ToolkitRuntimeSnapshot> ReadOsdSnapshotAsync()
    {
        var snapshot = Snapshot;
        if (_disposed)
            return snapshot;
        snapshot = snapshot with { Battery = await ReadBatterySnapshotAsync() ?? snapshot.Battery };

        if (_fanRuntime is not null)
        {
            var performance = await _fanRuntime.RuntimeReadOsdSnapshotAsync();
            return snapshot with
            {
                Temperatures = performance.Temperatures ?? snapshot.Temperatures,
                Fans = performance.Fans ?? snapshot.Fans,
                UpdatedAt = DateTimeOffset.Now,
                Error = null
            };
        }

        var temperatures = await ReadTemperatureSnapshotAsync();
        return snapshot with
        {
            Temperatures = temperatures ?? snapshot.Temperatures,
            UpdatedAt = DateTimeOffset.Now,
            Error = null
        };
    }

    private async Task<TemperatureSnapshot?> ReadTemperatureSnapshotAsync()
    {
        var reader = _temperatureReader;
        if (reader is null)
            return null;
        await _temperatureReadGate.WaitAsync();
        try
        {
            return await Task.Run(reader.Read);
        }
        finally
        {
            _temperatureReadGate.Release();
        }
    }

    private async Task<BatteryInformationSnapshot?> ReadBatterySnapshotAsync(bool force = false)
    {
        if (_disposed || Report?.IsAvailable(FeatureIds.BatteryInformation) != true)
            return _cachedBattery;
        await _batteryReadGate.WaitAsync();
        try
        {
            if (!_disposed && (force || _cachedBattery is null ||
                DateTimeOffset.UtcNow - _lastBatteryRefresh >= TimeSpan.FromMilliseconds(500)))
            {
                _cachedBattery = await Task.Run(BatteryInformationReader.Read);
                _lastBatteryRefresh = DateTimeOffset.UtcNow;
            }
            return _cachedBattery;
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning("Battery refresh failed: " + ex.Message);
            _lastBatteryRefresh = DateTimeOffset.UtcNow;
            return _cachedBattery;
        }
        finally { _batteryReadGate.Release(); }
    }

    private void InitializeHybridCoreDisplayDefaults(
        TemperatureSnapshot? temperatures)
    {
        if (Settings.HybridCoreDisplayDefaultsInitialized ||
            temperatures?.CpuPerformanceCoreAverageClockMhz is null ||
            temperatures.CpuEfficiencyCoreAverageClockMhz is null)
        {
            return;
        }
        Settings.OverviewLayout = OverviewLayoutDefaults.Normalize(
            Settings.OverviewLayout);
        var cpu = Settings.OverviewLayout.Cards[OverviewCardIds.Cpu];
        cpu.Items["average-frequency"] = false;
        cpu.Items["performance-core-average-frequency"] = true;
        cpu.Items["efficiency-core-average-frequency"] = true;
        Settings.Osd.Sensors.Remove(OsdSensor.CpuAverageFrequency);
        Settings.SensorRecording.Sensors.Remove(
            OsdSensor.CpuAverageFrequency);
        if (!Settings.Osd.Sensors.Contains(
                OsdSensor.CpuPerformanceCoreAverageFrequency))
        {
            Settings.Osd.Sensors.Add(
                OsdSensor.CpuPerformanceCoreAverageFrequency);
        }
        if (!Settings.SensorRecording.Sensors.Contains(
                OsdSensor.CpuPerformanceCoreAverageFrequency))
        {
            Settings.SensorRecording.Sensors.Add(
                OsdSensor.CpuPerformanceCoreAverageFrequency);
        }
        if (!Settings.Osd.Sensors.Contains(
                OsdSensor.CpuEfficiencyCoreAverageFrequency))
        {
            Settings.Osd.Sensors.Add(
                OsdSensor.CpuEfficiencyCoreAverageFrequency);
        }
        if (!Settings.SensorRecording.Sensors.Contains(
                OsdSensor.CpuEfficiencyCoreAverageFrequency))
        {
            Settings.SensorRecording.Sensors.Add(
                OsdSensor.CpuEfficiencyCoreAverageFrequency);
        }
        Settings.HybridCoreDisplayDefaultsInitialized = true;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            _osdManager.ApplySettings();
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            ToolkitLog.Info(
                "Hybrid CPU topology detected; P-core and E-core average " +
                "frequencies replaced the combined average by default.");
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                "Hybrid-core display defaults could not be saved: " +
                ex.Message);
        }
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (_disposed || _gpuRestartBusy) return;
        if (_polling)
        {
            _forceRefreshPending |= force;
            return;
        }
        _polling = true;
        try
        {
            do
            {
                _forceRefreshPending = false;
                await RefreshCoreAsync(force);
                force = _forceRefreshPending;
            }
            while (force && !_disposed && !_gpuRestartBusy);
        }
        finally { _polling = false; }
    }

    private async Task RefreshCoreAsync(bool force)
    {
        ItsMode? modeToLink = null;
        int? modeToLinkGeneration = null;
        var itsReadGeneration = Volatile.Read(ref _itsModeReadGeneration);
        try
        {
            var refreshConfiguration = await _firmwareChecks.TakeAsync(_gameProcessDetector.AreGamesRunning);
            await RefreshHybridGpuProtectionAsync(refreshConfiguration);

            if (_fanRuntime is not null && force)
                await _fanRuntime.RuntimeRefreshAsync();

            var performance = _fanRuntime?.RuntimeSnapshot();
            var itsMode = _confirmedPerformanceModeDuringRefresh ??
                (_switchingPerformanceMode ? Snapshot.ItsMode : performance?.ItsMode ?? ItsMode.Unknown);
            if (!_switchingPerformanceMode && Report?.IsAvailable(FeatureIds.PerformanceMode) == true && itsMode == ItsMode.Unknown)
                itsMode = await Task.Run(() => new ItsModeDetector().ReadMode());
            itsMode = ResolveItsModeForRefresh(itsMode, itsReadGeneration);
            // Backend handoff must select locks for the newly observed mode.
            var quiet = Snapshot.QuietPerformance;
            if (!_switchingPerformanceMode && Report?.IsAvailable(FeatureIds.PerformanceMode) == true)
            {
                quiet = await Task.Run(() => ReadQuietStatus(new ItsModeDetector().GetControlPath(), refreshConfiguration));
                if (_switchingPerformanceMode || itsReadGeneration != Volatile.Read(ref _itsModeReadGeneration))
                    quiet = Snapshot.QuietPerformance;
            }
            itsMode = ResolveItsModeForRefresh(itsMode, itsReadGeneration);
            Snapshot = Snapshot with { ItsMode = itsMode, QuietPerformance = quiet };
            var temperatures = performance?.Temperatures;
            var fans = performance?.Fans;
            if (temperatures is null && _temperatureReader is not null)
                temperatures = await ReadTemperatureSnapshotAsync();
            InitializeHybridCoreDisplayDefaults(temperatures);
            var gpuObservation = _hybridAutoGpu.Observation;
            temperatures = RefreshConnectedGpu(temperatures, gpuObservation);
            WakeDiagnostics.Observe(gpuObservation.EjectPending ? gpuObservation.Presence : null, temperatures);
            await UpdateNvApiAvailabilityAsync(temperatures);
            if (Settings.GpuOverclock.Enabled &&
                GpuTelemetryControl.Mode == GpuTelemetryMode.Full &&
                (temperatures?.DiscreteGpuState is
                    DiscreteGpuActivityState.Active or
                    DiscreteGpuActivityState.Inactive) &&
                DateTimeOffset.UtcNow >= _nextGpuOverclockRetry)
            {
                var result = await ExecuteGpuOverclockAsync(
                    Settings.GpuOverclock);
                if (!result.Success)
                {
                    ToolkitLog.Warning(
                        "Saved GPU overclock settings could not be reapplied: " +
                        result.Error);
                    _nextGpuOverclockRetry =
                        DateTimeOffset.UtcNow.AddSeconds(30);
                }
            }
            var now = DateTimeOffset.UtcNow;
            BatteryInformationSnapshot? battery = _cachedBattery;
            if (Report?.IsAvailable(FeatureIds.BatteryInformation) == true)
            {
                if (force ||
                    _cachedBattery is null ||
                    now - _lastBatteryRefresh >= BatteryRefreshInterval)
                {
                    await ReadBatterySnapshotAsync(force);
                }
                battery = _cachedBattery;
            }
            if (CanReadPowerSettings)
            {
                if (await _powerSettingsGate.WaitAsync(0))
                {
                    try
                    {
                        var context = PowerContext();
                        var measured = await ReadPowerSampleAsync();
                        if (context == PowerContext()) _cachedPowerSettings = measured;
                    }
                    catch (Exception ex)
                    {
                        ToolkitLog.Warning(
                            "Power values could not be refreshed: " +
                            ex.Message);
                    }
                    finally
                    {
                        _powerSettingsGate.Release();
                    }
                }
            }

            GpuWorkingMode? gpuMode =
                _legacyGpuModeOverride ?? performance?.GpuMode;
            IReadOnlyList<GpuWorkingMode> gpuModes =
                _cachedGpuMode?.SupportedModes ?? [];
            if (Report?.IsAvailable(FeatureIds.GpuMode) == true && !_legacyGpuModeOverride.HasValue && _cachedGpuMode is { } gpu)
                gpuMode = gpu.CurrentMode;
            await _hybridAutoGpu.ObserveSleepNotificationAsync(temperatures?.DiscreteGpuState);
            await ReconcileLegacyLiveGpuModeAsync();
            gpuMode = _legacyGpuModeOverride ?? gpuMode;

            bool? automationGamesRunning = null;
            if (ShouldMonitorAutomationGameEvents(Settings) || Plugins.Installations.Any(p => p.Enabled && p.Error is null &&
                p.Manifest.EventSubscriptions.Any(e => e is "game.started" or "game.stopped")))
            {
                try
                {
                    automationGamesRunning = await Task.Run(
                        _gameProcessDetector.AreGamesRunning);
                }
                catch (Exception ex)
                {
                    ToolkitLog.Warning(
                        "Independent automation game detection failed: " +
                        ex.Message);
                }
            }
            else
            {
                _lastAutomationGamesRunning = null;
            }

            itsMode = ResolveItsModeForRefresh(itsMode, itsReadGeneration);
            Snapshot = new(
                temperatures,
                fans,
                battery,
                itsMode,
                gpuMode,
                gpuModes,
                performance?.IsRunning == true,
                performance?.IsFullSpeed == true,
                performance?.Strategy ?? Settings.ControlStrategy,
                performance?.Target,
                Settings.PendingGpuMode,
                DateTimeOffset.Now,
                null)
            {
                EjectPending = gpuObservation.EjectPending && temperatures?.DiscreteGpuState != DiscreteGpuActivityState.NotPresent,
                PendingGpuModeSource = Settings.PendingGpuModeSource,
                ResumeControlAfterFullSpeed = performance?.ResumeControlAfterFullSpeed == true,
                QuietPerformance = Snapshot.QuietPerformance,
                PowerSettings = _cachedPowerSettings,
                PluginSensors = Plugins.Sensors,
                Warranty = _cachedWarranty
            };
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            ProcessAutomationTriggerStates(
                battery?.IsAcConnected,
                automationGamesRunning);
            UpdateTrayText();
            RefreshPerformanceTray();
            SyncPowerSettingsLockTimer();
            if (TrackFanPerformanceMode(Snapshot) is { } generation)
            {
                modeToLink = Snapshot.PerformanceMode;
                modeToLinkGeneration = generation;
            }
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Runtime status refresh failed.", ex);
            Snapshot = Snapshot with
            {
                UpdatedAt = DateTimeOffset.Now,
                Error = ex.Message
            };
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            SetStatus(L("状态刷新失败：", "Refresh failed: ") + ex.Message);
        }
        if (modeToLink.HasValue && modeToLinkGeneration.HasValue)
        {
            _ = ApplyFanStrategyForPerformanceModeAsync(
                modeToLink.Value,
                modeToLinkGeneration.Value);
        }
    }

    private void ProcessAutomationTriggerStates(
        bool? acConnected,
        bool? gamesRunning)
    {
        var triggers = ResolveAutomationTransitions(
                     _lastAutomationAcConnected,
                     acConnected,
                     _lastAutomationGamesRunning,
                     gamesRunning);
        if (acConnected.HasValue)
            _lastAutomationAcConnected = acConnected.Value;
        if (gamesRunning.HasValue)
            _lastAutomationGamesRunning = gamesRunning.Value;
        foreach (var trigger in triggers) _ = RunAutomationTriggersAsync(trigger);
    }

    internal static bool ShouldMonitorAutomationGameEvents(
        AppSettings settings) =>
        settings.AutomationEnabled &&
        settings.Automations.Any(automation =>
            automation.Enabled && (automation.Triggers.Contains(AutomationTriggerKind.GameStarted) ||
            automation.Triggers.Contains(AutomationTriggerKind.GameStopped)));

    internal static IReadOnlyList<AutomationTriggerKind>
        ResolveAutomationTransitions(
            bool? previousAcConnected,
            bool? acConnected,
            bool? previousGamesRunning,
            bool? gamesRunning)
    {
        var result = new List<AutomationTriggerKind>(2);
        if (previousAcConnected.HasValue && acConnected.HasValue &&
            previousAcConnected.Value != acConnected.Value)
        {
            result.Add(acConnected.Value
                ? AutomationTriggerKind.AcAdapterConnected
                : AutomationTriggerKind.AcAdapterDisconnected);
        }
        if (previousGamesRunning.HasValue && gamesRunning.HasValue &&
            previousGamesRunning.Value != gamesRunning.Value)
        {
            result.Add(gamesRunning.Value
                ? AutomationTriggerKind.GameStarted
                : AutomationTriggerKind.GameStopped);
        }
        return result;
    }

    private async Task RunAutomationTriggersAsync(
        AutomationTriggerKind trigger)
    {
        Plugins.NotifyEvent(trigger switch
        {
            AutomationTriggerKind.AcAdapterConnected => "power.connected",
            AutomationTriggerKind.AcAdapterDisconnected => "power.disconnected",
            AutomationTriggerKind.GameStarted => "game.started",
            AutomationTriggerKind.GameStopped => "game.stopped",
            AutomationTriggerKind.ToolkitStarted => "host.started",
            AutomationTriggerKind.SystemResumed => "host.resume",
            AutomationTriggerKind.SessionLocked => "session.locked",
            _ => "session.unlocked"
        });
        if (!Settings.AutomationEnabled || _disposed || IsSystemSessionEnding || ExitRequested)
            return;
        var automations = Settings.Automations
            .Where(automation => automation.Enabled && automation.Triggers.Contains(trigger) && !AutomationExecution.IsPending(automation.Id))
            .Select(automation => automation.Id)
            .ToArray();
        var runs = automations.Select(automationId => RunAutomationAsync(automationId)).ToArray();
        for (var i = 0; i < runs.Length; i++)
        {
            ToolkitLog.Info(
                $"Automation trigger {trigger} matched {automations[i]}.");
            var result = await runs[i];
            if (!result.Success && !result.Cancelled)
                SetStatus(result.Error);
        }
    }

    private async Task RunPluginAutomationTriggersAsync(string signal)
    {
        if (!Settings.AutomationEnabled || _disposed || IsSystemSessionEnding || ExitRequested) return;
        foreach (var automation in Settings.Automations.Where(a => a.Enabled && a.PluginTriggers.Contains(signal) && !AutomationExecution.IsPending(a.Id)).ToArray())
        {
            var result = await RunAutomationAsync(automation.Id);
            if (!result.Success && !result.Cancelled) SetStatus(result.Error);
        }
    }

    private async Task RefreshWarrantyAsync()
    {
        if (_disposed ||
            Report?.IsAvailable(FeatureIds.WarrantyInformation) != true)
            return;
        try
        {
            _cachedWarranty = await WarrantyService.GetWarrantyAsync(
                CancellationToken.None);
            Snapshot = Snapshot with { Warranty = _cachedWarranty };
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning("Warranty information could not be refreshed: " + ex.Message);
        }
    }

    private async Task RestoreShutdownPerformanceModeAsync()
    {
        if (!_launchedAtStartup ||
            !PerformanceModeCycle.TryParseSelectableMode(
                Settings.ShutdownPerformanceMode,
                out var savedMode))
        {
            return;
        }

        var (raw, quiet) = await Task.Run(ReadPerformanceState);
        // A pre-upgrade shutdown record described only the ITS base. Do not
        // treat that old "Performance" record as consent to clear a BIOS flag.
        var baseOnly = savedMode == ItsMode.Performance && Settings.ShutdownQuietPerformanceEnabled is null;
        string? error = null;
        if (!(baseOnly ? raw == savedMode : quiet.ConfirmsSelection(raw, savedMode)))
            error = await SetPerformanceSelectionAsync(savedMode, baseOnly);
        if (!string.IsNullOrWhiteSpace(error))
        {
            ToolkitLog.Warning(
                $"The shutdown performance mode {savedMode} could not be restored: {error}");
            return;
        }

        Settings.ShutdownPerformanceMode = string.Empty;
        Settings.ShutdownQuietPerformanceEnabled = null;
        TrySaveSettingsAfterBackgroundChange(
            "shutdown performance-mode restore");
        ToolkitLog.Info(
            $"Restored the shutdown performance mode: {savedMode}.");
    }

    private void RecordShutdownPerformanceMode()
    {
        var quiet = Snapshot.QuietPerformance;
        var mode = Snapshot.PerformanceMode;
        if (!PerformanceModeCycle.IsSelectableMode(mode))
        {
            try
            {
                var observed = ReadPerformanceState();
                quiet = observed.Quiet;
                mode = quiet.Selection(observed.Base);
            }
            catch (Exception ex)
            {
                ToolkitLog.Warning(
                    "The performance mode could not be read during shutdown: " +
                    ex.Message);
            }
        }
        if (!PerformanceModeCycle.IsSelectableMode(mode))
            return;
        Settings.ShutdownPerformanceMode = mode.ToString();
        Settings.ShutdownQuietPerformanceEnabled = quiet.Available && mode is ItsMode.Performance or ItsMode.QuietPerformance
            ? mode == ItsMode.QuietPerformance : null;
        TrySaveSettingsAfterBackgroundChange(
            "shutdown performance-mode capture");
        ToolkitLog.Info(
            $"Recorded the shutdown performance mode: {mode}.");
    }

    internal static bool ShouldRecordShutdownPerformanceMode(
        ReasonSessionEnding reason) =>
        reason == ReasonSessionEnding.Shutdown;

    private void TrySaveSettingsAfterBackgroundChange(string operation)
    {
        try
        {
            CurveProfileStore.SaveSettings(Settings);
        }
        catch (Exception ex)
        {
            ToolkitLog.Error(
                $"Settings could not be saved after {operation}.",
                ex);
        }
    }

    private ItsMode ResolveItsModeForRefresh(ItsMode observed, int readGeneration)
    {
        if (readGeneration != Volatile.Read(ref _itsModeReadGeneration))
            return _lastConfirmedItsMode;
        return _switchingPerformanceMode
            ? _confirmedPerformanceModeDuringRefresh ?? Snapshot.ItsMode : observed;
    }

    private QuietPerformanceStatus ReadQuietStatus(ItsModeControlPath path, bool force) =>
        path == ItsModeControlPath.ModernDispatcher ? _quietPerformance.Read(force) : QuietPerformanceStatus.Unsupported;

    private (ItsMode Base, QuietPerformanceStatus Quiet) ReadPerformanceState()
    {
        var detector = new ItsModeDetector();
        var path = detector.GetControlPath();
        return (detector.ReadMode(path), ReadQuietStatus(path, force: true));
    }

    internal bool SupportsPerformanceSelection(ItsMode mode, ItsModeControlPath path) =>
        Snapshot.SupportsSelection(mode, path);

    public Task<string?> SetItsModeAsync(ItsMode mode) => SetPerformanceSelectionAsync(mode, baseOnly: false);

    private async Task<string?> SetPerformanceSelectionAsync(ItsMode mode, bool baseOnly)
    {
        // Explicit/automation commands take priority over a pending wake restore.
        _resumeMode.Cancel();
        await _itsModeSwitchGate.WaitAsync();
        try
        {
            _switchingPerformanceMode = true;
            return await SetItsModeCoreAsync(mode, baseOnly);
        }
        finally
        {
            _switchingPerformanceMode = false;
            _itsModeSwitchGate.Release();
        }
    }

    private async Task<string?> SetItsModeCoreAsync(ItsMode mode, bool baseOnly = false)
    {
        var detector = new ItsModeDetector();
        var controlPath = detector.GetControlPath();
        var quietRequested = mode == ItsMode.QuietPerformance;
        if (quietRequested ? controlPath != ItsModeControlPath.ModernDispatcher : !ItsModeDetector.IsModeSupported(mode, controlPath))
        {
            return controlPath == ItsModeControlPath.LegacyLitssvc &&
                   mode == ItsMode.Geek
                ? L(
                    "旧版 LITSSVC 接口不支持极客模式",
                    "The legacy LITSSVC interface does not support Geek mode")
                : L(
                    "当前设备没有可用于此模式的 ITS 切换接口",
                    "No ITS interface for this mode is available on this device");
        }
        var isAcConnected = Snapshot.Battery?.IsAcConnected;
        if (BatteryInformationReader.TryGetAcConnectionState(
                out var currentAcState))
        {
            isAcConnected = currentAcState;
        }
        if (!PerformanceModeAvailability.CanSelect(
                mode,
                isAcConnected))
        {
            return L(
                "使用电池时无法选择极客模式",
                "Geek mode is unavailable while running on battery");
        }
        try
        {
            var compositeConfirmed = false;
            if (!baseOnly && controlPath == ItsModeControlPath.ModernDispatcher && mode is ItsMode.Performance or ItsMode.QuietPerformance)
            {
                var initial = await Task.Run(() => _quietPerformance.Read(force: true));
                if (quietRequested || initial.State != QuietSwitch.Unsupported)
                {
                    if (!initial.Available)
                    {
                        Snapshot = Snapshot with { QuietPerformance = initial };
                        SnapshotChanged?.Invoke(this, EventArgs.Empty);
                        return L("静音性能开关不可用：", "Quiet performance switch unavailable: ") + (initial.Detail ?? "PE_SpecialPowerMode");
                    }
                    bool baseChanged;
                    try
                    {
                        var (changed, verified) = await Task.Run(() => _quietPerformance.Set(quietRequested, initial));
                        baseChanged = changed;
                        Snapshot = Snapshot with { QuietPerformance = verified };
                    }
                    catch
                    {
                        try
                        {
                            var observed = await Task.Run(ReadPerformanceState);
                            _lastConfirmedItsMode = observed.Base;
                            Interlocked.Increment(ref _itsModeReadGeneration);
                            Snapshot = Snapshot with { ItsMode = observed.Base, QuietPerformance = observed.Quiet };
                            SnapshotChanged?.Invoke(this, EventArgs.Empty);
                        }
                        catch (Exception readError) { ToolkitLog.Warning("Quiet performance recovery read failed: " + readError.Message); }
                        throw;
                    }
                    mode = ItsMode.Performance;
                    if (!baseChanged)
                    {
                        // The BIOS overlay has its own fan linkage, while power
                        // settings still belong to the underlying ITS performance base.
                        _lastConfirmedItsMode = mode;
                        Interlocked.Increment(ref _itsModeReadGeneration);
                        Snapshot = Snapshot with { ItsMode = mode };
                        SnapshotChanged?.Invoke(this, EventArgs.Empty);
                        QueueCurrentPerformanceFanLink();
                        return null;
                    }
                    compositeConfirmed = true;
                }
            }
            if (!compositeConfirmed) await Task.Run(() => ItsModeController.SetMode(mode, controlPath));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(
                controlPath == ItsModeControlPath.LegacyLitssvc ? 10 : 3);
            var confirmed = compositeConfirmed;
            var lastReadMode = ItsMode.Unknown;
            while (!confirmed && DateTimeOffset.UtcNow < deadline)
            {
                lastReadMode = await Task.Run(() => detector.ReadMode(controlPath));
                if (lastReadMode == mode)
                {
                    confirmed = true;
                    break;
                }
                await Task.Delay(200);
            }
            if (!confirmed &&
                controlPath == ItsModeControlPath.ModernDispatcher &&
                detector.IsLegacyPathAvailable())
            {
                ToolkitLog.Warning(
                    "The modern ITS dispatcher accepted the command but did " +
                    "not confirm it; retrying through the available LITSSVC " +
                    $"legacy path. target={mode}; lastRead={lastReadMode}.");
                await Task.Run(() => ItsModeController.SetLegacyMode(mode));
                ItsModeDetector.PreferLegacyPathForCurrentProcess();
                controlPath = ItsModeControlPath.LegacyLitssvc;
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    lastReadMode = await Task.Run(() => detector.ReadMode(controlPath));
                    if (lastReadMode == mode)
                    {
                        confirmed = true;
                        break;
                    }
                    await Task.Delay(200);
                }
            }
            if (!confirmed)
            {
                ToolkitLog.Warning($"ITS mode not confirmed on {controlPath}: target={mode}; lastRead={lastReadMode}.");
                return L(
                    "固件未确认新的性能模式",
                    "Firmware did not confirm the new mode");
            }

            _lastConfirmedItsMode = mode;
            Interlocked.Increment(ref _itsModeReadGeneration);
            var switchState = compositeConfirmed ? Snapshot.QuietPerformance : await Task.Run(() => ReadQuietStatus(controlPath, force: true));
            _powerReadback.Invalidate();
            Snapshot = Snapshot with { ItsMode = mode, QuietPerformance = switchState };
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            _confirmedPerformanceModeDuringRefresh = mode;
            QueueCurrentPerformanceFanLink(force: true);
            try
            {
                await RefreshAsync(force: true);
            }
            finally
            {
                _confirmedPerformanceModeDuringRefresh = null;
            }
            _powerSettingsLockTimer.Stop();
            try
            {
                await ResetNvPcfAfterPerformanceModeChangeAsync(mode);
            }
            catch (Exception ex)
            {
                ToolkitLog.Error(
                    "NVPCF defaults could not be restored " +
                    $"after switching to {mode}.",
                    ex);
                SetStatus(L(
                    "性能模式已切换，但 NVAPI GPU 功耗恢复默认失败：",
                    "The performance mode changed, but the NVAPI GPU power defaults could not be restored: ") +
                    ex.GetBaseException().Message);
            }
            SyncPowerSettingsLockTimer();
            await EnforcePowerSettingsLockAsync();
            return null;
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Performance-mode switch failed.", ex);
            return ex.Message;
        }
    }

    private async Task ResetNvPcfAfterPerformanceModeChangeAsync(
        ItsMode mode)
    {
        if (!NvApiGpuPowerEnabled ||
            GpuTelemetryControl.Mode != GpuTelemetryMode.Full)
        {
            return;
        }
        await _powerSettingsGate.WaitAsync();
        try
        {
            _powerReadback.Invalidate();
            var confirmed = await Task.Run(() =>
            {
                NvPcfPowerController.ResetToDefaults();
                return NvPcfPowerPolicy.Merge(
                    TryReadWmiPowerSettings(),
                    NvPcfPowerController.ReadAfterReset());
            });
            _cachedPowerSettings = confirmed;
            Snapshot = Snapshot with { PowerSettings = confirmed };
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            ToolkitLog.Info(
                $"NVPCF defaults were restored after switching to {mode}; " +
                "locked values will now be reapplied.");
        }
        finally
        {
            _powerSettingsGate.Release();
        }
    }

    internal async Task TogglePerformanceModeFromFnAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null &&
            !dispatcher.HasShutdownStarted &&
            !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(TogglePerformanceModeFromFnAsync)
                .Task
                .Unwrap();
            return;
        }
        var isAcConnected = Snapshot.Battery?.IsAcConnected ?? true;
        if (BatteryInformationReader.TryGetAcConnectionState(
                out var currentAcState))
        {
            isAcConnected = currentAcState;
        }
        var current = Snapshot.PerformanceMode;
        if (!PerformanceModeCycle.IsSelectableMode(current))
            current = await Task.Run(() => new ItsModeDetector().ReadMode());
        var next = PerformanceModeCycle.Next(
            Settings.FnPerformanceModeOrder,
            Settings.FnPerformanceModeEnabled,
            current,
            isAcConnected,
            candidate => SupportsPerformanceSelection(candidate, new ItsModeDetector().GetControlPath()));
        if (!PerformanceModeCycle.IsSelectableMode(next))
            return;
        ShowFnKeyNotification(
            string.Empty,
            PerformanceModeDisplayName(next));
        var error = await SetItsModeAsync(next);
        if (!string.IsNullOrWhiteSpace(error))
        {
            SetStatus(
                L("性能模式切换失败：", "Performance-mode switch failed: ") +
                error);
        }
    }

    internal void ShowFnKeyNotification(string title, string detail)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
                ShowFnKeyNotification(title, detail)));
            return;
        }
        if (_fnKeyNotification is null || _fnKeyNotificationDark != IsDark)
        {
            try { _fnKeyNotification?.Close(); } catch { }
            _fnKeyNotification = new FnKeyNotificationWindow(IsDark);
            _fnKeyNotificationDark = IsDark;
        }
        _fnKeyNotification.ShowTemporarily(title, detail);
    }

    internal async Task<string?> SetFnKeyTakeoverAsync(bool enabled)
    {
        if (enabled == Settings.TakeOverFnKeys &&
            enabled == _fnKeyManager.IsRunning)
        {
            return null;
        }
        if (enabled)
        {
            var startError = await _fnKeyManager.StartAsync();
            if (!string.IsNullOrWhiteSpace(startError))
                return startError;
            Settings.TakeOverFnKeys = true;
            try
            {
                CurveProfileStore.SaveSettings(Settings);
            }
            catch (Exception ex)
            {
                Settings.TakeOverFnKeys = false;
                await _fnKeyManager.StopAsync(restoreLenovoHotkeys: true);
                return ex.Message;
            }
        }
        else
        {
            var stopError = await _fnKeyManager.StopAsync(
                restoreLenovoHotkeys: true);
            if (!string.IsNullOrWhiteSpace(stopError))
                return stopError;
            Settings.TakeOverFnKeys = false;
            try
            {
                CurveProfileStore.SaveSettings(Settings);
            }
            catch (Exception ex)
            {
                Settings.TakeOverFnKeys = true;
                await _fnKeyManager.StartAsync();
                return ex.Message;
            }
        }
        FnKeyTakeoverChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    internal bool TrySetPerformanceModeOrder(
        IReadOnlyList<ItsMode> order,
        out string? error)
        => TrySetPerformanceModeConfiguration(
            order,
            Settings.FnPerformanceModeEnabled,
            out error);

    internal bool TrySetPerformanceModeConfiguration(
        IReadOnlyList<ItsMode> order,
        IReadOnlyCollection<ItsMode> enabled,
        out string? error)
    {
        if (!enabled.Any(PerformanceModeCycle.IsSelectableMode))
        {
            error = L(
                "至少需要启用一个性能模式。",
                "At least one performance mode must remain enabled.");
            return false;
        }
        var previousOrder = Settings.FnPerformanceModeOrder;
        var previousEnabled = Settings.FnPerformanceModeEnabled;
        Settings.FnPerformanceModeOrder =
            PerformanceModeCycle.NormalizeOrder(order);
        Settings.FnPerformanceModeEnabled =
            PerformanceModeCycle.NormalizeEnabled(enabled);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.FnPerformanceModeOrder = previousOrder;
            Settings.FnPerformanceModeEnabled = previousEnabled;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySetLockKeyOsd(
        InputSettingKind kind,
        bool enabled,
        out string? error)
    {
        if (kind is not InputSettingKind.CapsLockOsd and
            not InputSettingKind.NumLockOsd)
        {
            error = "The requested setting is not a lock-key OSD setting.";
            return false;
        }
        var previous = kind == InputSettingKind.CapsLockOsd
            ? Settings.ShowCapsLockOsd
            : Settings.ShowNumLockOsd;
        if (kind == InputSettingKind.CapsLockOsd)
            Settings.ShowCapsLockOsd = enabled;
        else
            Settings.ShowNumLockOsd = enabled;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            if (kind == InputSettingKind.CapsLockOsd)
                Settings.ShowCapsLockOsd = previous;
            else
                Settings.ShowNumLockOsd = previous;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySetRefreshRateCycle(
        IEnumerable<uint> rates,
        bool includeDynamic,
        out string? error)
    {
        var normalized = RefreshRateController.NormalizeConfiguredRates(
            rates);
        if (normalized.Count == 0 && !includeDynamic)
        {
            error = L(
                "至少需要启用一个刷新率。",
                "At least one refresh rate must remain enabled.");
            return false;
        }
        var previous = Settings.RefreshRateCycleHz;
        var previousDynamic = Settings.IncludeDynamicRefreshRateInCycle;
        Settings.RefreshRateCycleHz = normalized;
        Settings.IncludeDynamicRefreshRateInCycle = includeDynamic;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.RefreshRateCycleHz = previous;
            Settings.IncludeDynamicRefreshRateInCycle = previousDynamic;
            error = ex.Message;
            return false;
        }
    }

    internal bool TrySetRefreshRateCycle(
        IEnumerable<uint> rates,
        out string? error) =>
        TrySetRefreshRateCycle(
            rates,
            Settings.IncludeDynamicRefreshRateInCycle,
            out error);

    private string PerformanceModeDisplayName(ItsMode mode) => mode switch
    {
        ItsMode.PowerSaving => L("省电模式", "Cool"),
        ItsMode.Intelligent => L("智能模式", "Auto"),
        ItsMode.Performance => L("性能模式", "Performance"),
        ItsMode.QuietPerformance => L("静音性能模式", "Quiet performance"),
        ItsMode.Geek => L("极客模式", "Geek"),
        _ => L("未知", "Unknown")
    };

    public async Task<string?> SetGpuModeAsync(GpuWorkingMode target)
    {
        await _gpuModeGate.WaitAsync();
        try
        {
            var hasCurrentBootTarget =
                GpuModeRestartState.TryGetCurrentBootTarget(
                    Settings,
                    _bootSessionId,
                    out var pendingTarget);
            var hasCurrentBootTransition =
                GpuModeRestartState.TryGetCurrentBootTransition(
                    Settings,
                    _bootSessionId,
                    out var transition);

            if (hasCurrentBootTarget && target == pendingTarget)
            {
                PublishGpuTransitionState();
                return null;
            }

            var state = hasCurrentBootTransition
                ? null
                : await Task.Run(GpuModeController.ReadFreshState);
            var source = hasCurrentBootTransition
                ? transition.Source
                : _legacyGpuModeOverride ?? state!.CurrentMode;
            var sourceUsesDirectGraphicsConfiguration =
                hasCurrentBootTransition
                    ? transition.SourceUsesDirectGraphicsConfiguration
                    : _legacyGpuModeOverride.HasValue
                        ? false
                        : state!.UsesDirectGraphicsConfiguration;
            var result = await Task.Run(() =>
                GpuModeController.SetModeFromEffectiveState(
                    source,
                    sourceUsesDirectGraphicsConfiguration,
                    target));
            if (result.RequiresRestart)
            {
                ClearLegacyLiveGpuModeOverride();
                GpuModeRestartState.MarkPending(
                    Settings,
                    source,
                    sourceUsesDirectGraphicsConfiguration,
                    target,
                    _bootSessionId,
                    result);
                if (!string.IsNullOrWhiteSpace(result.Warning))
                    ToolkitLog.Warning(
                        "GPU parent mode was staged, but the child mode " +
                        "will need post-boot completion: " + result.Warning);
            }
            else
            {
                GpuModeRestartState.Clear(Settings);
                if (result.AwaitingLiveConfirmation)
                {
                    BeginLegacyLiveGpuModeTransition(target, state);
                    SetStatus(L(
                        "已请求切换到混合核显模式，正在等待独显负载释放",
                        "iGPU-only mode was requested; waiting for discrete GPU clients to release it"));
                }
                else
                {
                    ClearLegacyLiveGpuModeOverride();
                }
            }
            CurveProfileStore.SaveSettings(Settings);
            PublishGpuTransitionState();
            return null;
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("GPU working-mode switch failed.", ex);
            return ex.Message;
        }
        finally
        {
            _lastGpuRefresh = DateTimeOffset.MinValue;
            _powerReadback.Invalidate();
            _gpuModeGate.Release();
            await RefreshAsync(force: true);
        }
    }

    public async Task<string?> SetFanControlAsync(bool enabled)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");
        try
        {
            async Task<string?> ApplyAsync()
            {
                await _fanRuntime.RuntimeSetControlEnabledAsync(enabled);
                await RefreshAsync(force: true);
                return null;
            }

            if (!enabled)
                return await ApplyAsync();

            var state = _fanRuntime.RuntimeSnapshot();
            var mode = state.Strategy switch
            {
                ControlStrategy.FanCurve => FanControlMode.FanCurve,
                ControlStrategy.AdvancedCurve =>
                    FanControlMode.AdvancedCurve,
                _ => FanControlMode.FixedRpm
            };
            return await RunFanActionAfterLinkedPerformanceModeAsync(
                _fanRuntime.RuntimeWouldUseFanControl(
                    mode,
                    Snapshot.ItsMode),
                ApplyAsync);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<string?> SetFanModeAsync(FanControlMode mode)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");

        if (mode == FanControlMode.FirmwareAutomatic)
            return await RestoreFirmwareAutoAsync();

        return await RunFanActionAfterLinkedPerformanceModeAsync(
            _fanRuntime.RuntimeWouldUseFanControl(mode, Snapshot.ItsMode),
            () => ApplyFanModeCoreAsync(mode));
    }

    private async Task<string?> ApplyFanModeCoreAsync(FanControlMode mode)
    {
        var fanRuntime = _fanRuntime;
        if (fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");

        try
        {
            if (Snapshot.FanControlRunning || Snapshot.FullSpeed)
                await fanRuntime.RuntimeRestoreFirmwareAutoAsync();

            var strategy = mode switch
            {
                FanControlMode.FanCurve => ControlStrategy.FanCurve,
                FanControlMode.AdvancedCurve => ControlStrategy.AdvancedCurve,
                _ => ControlStrategy.FixedRpm
            };
            if (!fanRuntime.RuntimeSetStrategy(strategy))
            {
                return L(
                    "后台未接受新的控制策略。",
                    "The background controller did not accept the new strategy.");
            }

            Settings.FanCurveWarningAccepted |=
                strategy is ControlStrategy.FanCurve or
                    ControlStrategy.AdvancedCurve;
            CurveProfileStore.SaveSettings(Settings);
            await fanRuntime.RuntimeSetControlEnabledAsync(true);
            await RefreshAsync(force: true);
            return null;
        }
        catch (Exception ex)
        {
            await RefreshAsync(force: true);
            return ex.Message;
        }
    }

    public async Task<string?> SelectFanProfileAsync(int index)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");

        try
        {
            _fanRuntime.RuntimeSelectProfile(index);
            var runtimeState = _fanRuntime.RuntimeSnapshot();
            if (runtimeState.IsRunning &&
                runtimeState.Strategy == ControlStrategy.FanCurve)
            {
                await _fanRuntime.RuntimeRefreshAsync();
            }
            await RefreshAsync();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<string?> SetFanRpmLimitsAsync(FanRpmLimits limits)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");
        if (Snapshot.FullSpeed)
        {
            return L(
                "请先关闭风扇拉满，再调整转速上下限。",
                "Turn off full fan speed before changing RPM limits.");
        }

        var resumeControl = Snapshot.FanControlRunning;
        var resumeStrategy = Snapshot.FanStrategy;
        try
        {
            if (resumeControl)
                await _fanRuntime.RuntimeRestoreFirmwareAutoAsync();

            _fanRuntime.RuntimeSetFanRpmLimits(limits);

            if (resumeControl)
            {
                if (!_fanRuntime.RuntimeSetStrategy(resumeStrategy))
                    throw new InvalidOperationException(L(
                        "无法恢复原风扇控制策略。",
                        "Could not restore the previous fan strategy."));
                await _fanRuntime.RuntimeSetControlEnabledAsync(true);
            }

            await RefreshAsync(force: true);
            return null;
        }
        catch (Exception ex)
        {
            if (resumeControl)
            {
                try
                {
                    if (_fanRuntime.RuntimeSetStrategy(resumeStrategy))
                        await _fanRuntime.RuntimeSetControlEnabledAsync(true);
                }
                catch
                {
                }
            }
            await RefreshAsync(force: true);
            return ex.Message;
        }
    }

    public async Task<string?> RestoreFirmwareAutoAsync()
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");
        try
        {
            await _fanRuntime.RuntimeRestoreFirmwareAutoAsync();
            await RefreshAsync(force: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<string?> SetFullSpeedAsync(bool enabled)
    {
        if (_fanRuntime is null)
            return L("风扇功能不可用", "Fan controls are unavailable");
        if (enabled && !CanUseFanFullSpeed)
        {
            return L(
                "当前风扇后端不支持风扇拉满；请先在设置中启用替代方案。",
                "The current fan backend does not support full speed. Enable the alternative method in Settings first.");
        }
        try
        {
            async Task<string?> ApplyAsync()
            {
                await _fanRuntime.RuntimeSetFullSpeedAsync(enabled);
                await RefreshAsync(force: true);
                return null;
            }

            return enabled
                ? await RunFanActionAfterLinkedPerformanceModeAsync(
                    willUseFanControl: true,
                    ApplyAsync)
                : await ApplyAsync();
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    internal StartupLaunchMode CurrentStartupMode =>
        !Settings.StartWithWindows
            ? StartupLaunchMode.Disabled
            : Settings.DelayStartup
                ? StartupLaunchMode.Delayed
                : StartupLaunchMode.Enabled;

    public bool TrySetStartupMode(
        StartupLaunchMode value,
        out string? error)
    {
        var oldEnabled = Settings.StartWithWindows;
        var oldDelayed = Settings.DelayStartup;
        Settings.StartWithWindows = value != StartupLaunchMode.Disabled;
        Settings.DelayStartup = value == StartupLaunchMode.Delayed;
        error = MainWindow.ApplyStartupTaskSetting(Settings);
        if (!string.IsNullOrWhiteSpace(error))
        {
            Settings.StartWithWindows = oldEnabled;
            Settings.DelayStartup = oldDelayed;
            var rollbackError = MainWindow.ApplyStartupTaskSetting(Settings);
            if (!string.IsNullOrWhiteSpace(rollbackError))
                error += L("；系统任务回滚失败：", "; scheduled-task rollback failed: ") + rollbackError;
            return false;
        }
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            return true;
        }
        catch (Exception ex)
        {
            Settings.StartWithWindows = oldEnabled;
            Settings.DelayStartup = oldDelayed;
            var rollbackError = MainWindow.ApplyStartupTaskSetting(Settings);
            error = ex.Message + (string.IsNullOrWhiteSpace(rollbackError)
                ? string.Empty
                : L("；系统任务回滚失败：", "; scheduled-task rollback failed: ") + rollbackError);
            return false;
        }
    }

    public bool TrySetStartWithWindows(bool value, out string? error) =>
        TrySetStartupMode(
            value ? StartupLaunchMode.Enabled : StartupLaunchMode.Disabled,
            out error);

    public bool TrySetStartToTray(bool value, out string? error)
    {
        var old = Settings.StartToTray;
        Settings.StartToTray = value;
        error = MainWindow.ApplyStartupTaskSetting(Settings);
        if (!string.IsNullOrWhiteSpace(error))
        {
            Settings.StartToTray = old;
            var rollbackError = MainWindow.ApplyStartupTaskSetting(Settings);
            if (!string.IsNullOrWhiteSpace(rollbackError))
                error += L("；系统任务回滚失败：", "; scheduled-task rollback failed: ") + rollbackError;
            return false;
        }
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            return true;
        }
        catch (Exception ex)
        {
            Settings.StartToTray = old;
            var rollbackError = MainWindow.ApplyStartupTaskSetting(Settings);
            error = ex.Message + (string.IsNullOrWhiteSpace(rollbackError)
                ? string.Empty
                : L("；系统任务回滚失败：", "; scheduled-task rollback failed: ") + rollbackError);
            return false;
        }
    }

    public bool TrySetMinimizeToTray(bool value, out string? error) =>
        TrySaveSetting(
            () => Settings.MinimizeToTray,
            current => Settings.MinimizeToTray = current,
            value,
            out error);

    public bool TrySetCloseToTray(bool value, out string? error) =>
        TrySaveSetting(
            () => Settings.CloseToTray,
            current => Settings.CloseToTray = current,
            value,
            out error);

    public bool TrySetAlternativeFullSpeedMethod(bool value, out string? error)
    {
        var previousValue = Settings.UseAlternativeFullSpeedMethod;
        var previousInitialized =
            Settings.AlternativeFullSpeedMethodInitialized;
        Settings.UseAlternativeFullSpeedMethod = value;
        Settings.AlternativeFullSpeedMethodInitialized = true;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            SnapshotChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.UseAlternativeFullSpeedMethod = previousValue;
            Settings.AlternativeFullSpeedMethodInitialized =
                previousInitialized;
            error = ex.Message;
            return false;
        }
    }

    public bool TrySetContinuouslyWriteFanTargets(bool value, out string? error) =>
        TrySaveSetting(
            () => Settings.ContinuouslyWriteFanTargets,
            current => Settings.ContinuouslyWriteFanTargets = current,
            value,
            out error);


    public bool TrySetOsdEnabled(bool enabled, out string? error)
    {
        var previous = Settings.OsdEnabled;
        Settings.OsdEnabled = enabled;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            _osdManager.Sync();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.OsdEnabled = previous;
            _osdManager.Sync();
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    public bool TrySetOsdSettings(
        ToolkitOsdSettings settings,
        out string? error)
    {
        var previous = Settings.Osd;
        Settings.Osd = CurveProfileStore.NormalizeOsdSettings(settings);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            _osdManager.ApplySettings();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.Osd = previous;
            _osdManager.ApplySettings();
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    internal bool TrySetKeyboardBacklightRestoreOnStartup(bool enabled, out string? error)
    {
        var previous = Settings.RestoreKeyboardBacklightOnStartup;
        Settings.RestoreKeyboardBacklightOnStartup = enabled;
        try { CurveProfileStore.SaveSettings(Settings); error = null; return true; }
        catch (Exception ex)
        {
            Settings.RestoreKeyboardBacklightOnStartup = previous;
            error = ex.Message;
            return false;
        }
    }

    internal bool TryRememberKeyboardBacklightLevel(KeyboardBacklightLevel level, out string? error)
    {
        if (!Enum.IsDefined(level))
        {
            error = L("无效的键盘背光亮度。", "Invalid keyboard backlight brightness.");
            return false;
        }
        var previous = Settings.LastKeyboardBacklightLevel;
        Settings.LastKeyboardBacklightLevel = level;
        if (TrySetKeyboardBacklightRestoreOnStartup(Settings.RestoreKeyboardBacklightOnStartup, out error)) return true;
        Settings.LastKeyboardBacklightLevel = previous;
        return false;
    }

    internal bool TryResetOsdPosition(System.Windows.Window owner, out string? error)
    {
        var monitor = OsdMonitorPolicy.ForWindow(new System.Windows.Interop.WindowInteropHelper(owner).Handle);
        if (monitor is null)
        {
            error = L("未找到可用的显示器，请稍后重试。", "No display is available. Please try again shortly.");
            return false;
        }
        var settings = CurveProfileStore.NormalizeOsdSettings(Settings.Osd);
        OsdMonitorPolicy.ResetPosition(settings, monitor);
        return TrySetOsdSettings(settings, out error);
    }

    public bool TrySetSensorRecordingEnabled(
        bool enabled,
        out string? error)
    {
        var previous = Settings.SensorRecordingEnabled;
        var previousPath = Settings.LastSensorRecordingPath;
        Settings.SensorRecordingEnabled = enabled;
        try
        {
            _sensorRecording.Sync();
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.SensorRecordingEnabled = previous;
            Settings.LastSensorRecordingPath = previousPath;
            try { _sensorRecording.Sync(); } catch { }
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    public bool TrySetSensorRecordingSettings(
        SensorRecordingSettings settings,
        out string? error)
    {
        var previous = Settings.SensorRecording;
        Settings.SensorRecording =
            CurveProfileStore.NormalizeSensorRecordingSettings(settings);
        try
        {
            _sensorRecording.Sync();
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.SensorRecording = previous;
            try { _sensorRecording.Sync(); } catch { }
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    internal void SaveOsdPosition()
    {
        try
        {
            CurveProfileStore.SaveSettings(Settings);
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                "The OSD position could not be saved: " + ex.Message);
        }
    }

    public bool TrySetOverviewLayout(
        OverviewLayoutSettings layout,
        out string? error)
    {
        var previous = Settings.OverviewLayout;
        Settings.OverviewLayout = OverviewLayoutDefaults.Normalize(layout);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.OverviewLayout = previous;
            error = ex.Message;
            return false;
        }
    }

    public bool TrySetOverviewPageMode(
        OverviewPageMode mode,
        out string? error)
    {
        if (!Enum.IsDefined(mode))
        {
            error = L("概览页模式无效。", "The overview mode is invalid.");
            return false;
        }
        var previous = Settings.OverviewPageMode;
        Settings.OverviewPageMode = mode;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            OverviewLayoutChanged?.Invoke(this, EventArgs.Empty);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.OverviewPageMode = previous;
            error = ex.Message;
            return false;
        }
    }

    public bool TrySetPerformanceFanLink(
        PerformanceFanLinkSettings value,
        out string? error)
    {
        var previous = Settings.PerformanceFanLink;
        Settings.PerformanceFanLink =
            PerformanceFanLinkDefaults.Normalize(value);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.PerformanceFanLink = previous;
            error = ex.Message;
            return false;
        }
    }

    private async Task ApplyFanStrategyForPerformanceModeAsync(
        ItsMode mode,
        int generation)
    {
        try
        {
            await ApplyFanStrategyForPerformanceModeCoreAsync(
                mode,
                generation);
        }
        catch (Exception ex)
        {
            ToolkitLog.Error(
                "Delayed performance-mode fan linkage failed.",
                ex);
        }
    }

    internal int? TrackFanPerformanceMode(ToolkitRuntimeSnapshot snapshot, bool force = false)
    {
        var mode = snapshot.QuietPerformance.ConfirmsSelection(snapshot.ItsMode, snapshot.PerformanceMode)
            ? snapshot.PerformanceMode : ItsMode.Unknown;
        if (!force && mode == _lastFanLinkedPerformanceMode) return null;
        _lastFanLinkedPerformanceMode = mode;
        var generation = ++_fanPerformanceModeChangeGeneration;
        // Unknown readback must invalidate older delayed actions too.
        return mode == ItsMode.Unknown ? null : generation;
    }

    private void QueueCurrentPerformanceFanLink(bool force = false)
    {
        if (TrackFanPerformanceMode(Snapshot, force) is { } generation)
            _ = ApplyFanStrategyForPerformanceModeAsync(Snapshot.PerformanceMode, generation);
    }

    private async Task ApplyFanStrategyForPerformanceModeCoreAsync(
        ItsMode mode,
        int generation)
    {
        var initialLink = PerformanceFanLinkDefaults.Normalize(
            Settings.PerformanceFanLink);
        if (_fanPerformanceLinkBusy ||
            !initialLink.SwitchFanStrategyWithPerformanceMode ||
            Array.IndexOf(
                PerformanceFanLinkDefaults.SupportedModes,
                mode) < 0 ||
            _fanRuntime is null)
        {
            return;
        }

        ToolkitLog.Info(
            $"Performance mode {mode} was detected; delaying its linked fan strategy by {PerformanceFanStrategyApplyDelay.TotalSeconds:0} seconds.");
        await Task.Delay(PerformanceFanStrategyApplyDelay);
        if (_disposed ||
            generation != _fanPerformanceModeChangeGeneration ||
            _fanPerformanceLinkBusy)
        {
            return;
        }
        if (!await IsPerformanceModeConfirmedAsync(mode))
        {
            ToolkitLog.Warning(
                $"Linked fan strategy for {mode} was cancelled because the performance mode was no longer confirmed after the delay.");
            return;
        }
        if (_disposed || _switchingPerformanceMode ||
            generation != _fanPerformanceModeChangeGeneration || _fanPerformanceLinkBusy)
            return;

        var link = PerformanceFanLinkDefaults.Normalize(
            Settings.PerformanceFanLink);
        if (!link.SwitchFanStrategyWithPerformanceMode)
            return;

        var selection = PerformanceFanLinkDefaults.SelectionFor(link, mode);
        _fanPerformanceLinkBusy = true;
        try
        {
            if (selection.Mode == FanControlMode.FanCurve)
            {
                var profileError = await SelectFanProfileAsync(
                    selection.ProfileIndex);
                if (!string.IsNullOrWhiteSpace(profileError))
                {
                    ToolkitLog.Warning(
                        "Linked fan profile could not be selected: " +
                        profileError);
                    return;
                }
            }
            var error = selection.Mode == FanControlMode.FirmwareAutomatic
                ? await RestoreFirmwareAutoAsync()
                : await ApplyFanModeCoreAsync(selection.Mode);
            if (!string.IsNullOrWhiteSpace(error))
            {
                ToolkitLog.Warning(
                    "Linked fan strategy could not be applied: " + error);
                SetStatus(L(
                    "性能模式已切换，但关联的风扇策略未能应用：",
                    "The performance mode changed, but its linked fan strategy could not be applied: ") + error);
            }
        }
        finally
        {
            _fanPerformanceLinkBusy = false;
        }
    }

    private async Task<string?> RunFanActionAfterLinkedPerformanceModeAsync(
        bool willUseFanControl,
        Func<Task<string?>> applyFanAction)
    {
        var link = PerformanceFanLinkDefaults.Normalize(
            Settings.PerformanceFanLink);
        if (link.FanControlTargetMode == ItsMode.Unknown ||
            !willUseFanControl)
        {
            return await applyFanAction();
        }

        var current = Snapshot.PerformanceMode;
        if (Snapshot.QuietPerformance.ConfirmsSelection(Snapshot.ItsMode, current) &&
            PerformanceFanLinkDefaults.IsNoSwitchMode(link, current))
            return await applyFanAction();

        if (_fanPerformanceLinkBusy)
        {
            return L(
                "另一个性能模式与风扇联动操作正在进行，请稍候。",
                "Another performance-mode and fan linkage operation is in progress.");
        }

        _fanPerformanceLinkBusy = true;
        try
        {
            var error = await SetItsModeAsync(link.FanControlTargetMode);
            if (!string.IsNullOrWhiteSpace(error))
            {
                return L(
                    "关联的性能模式未能应用，风扇设置未更改：",
                    "The linked performance mode could not be applied, so the fan setting was not changed: ") + error;
            }

            ToolkitLog.Info(
                $"Linked performance mode {link.FanControlTargetMode} was confirmed; delaying the requested fan action by {PerformanceFanStrategyApplyDelay.TotalSeconds:0} seconds.");
            var generation = _fanPerformanceModeChangeGeneration;
            await Task.Delay(PerformanceFanStrategyApplyDelay);
            var confirmed = await IsPerformanceModeConfirmedAsync(link.FanControlTargetMode);
            var currentLink = PerformanceFanLinkDefaults.Normalize(Settings.PerformanceFanLink);
            if (_disposed || _switchingPerformanceMode || generation != _fanPerformanceModeChangeGeneration ||
                currentLink.FanControlTargetMode != link.FanControlTargetMode || !confirmed)
            {
                return L(
                    "等待期间性能模式发生变化，风扇设置未更改。",
                    "The performance mode changed during the delay, so the fan setting was not changed.");
            }

            return await applyFanAction();
        }
        finally
        {
            _fanPerformanceLinkBusy = false;
        }
    }

    private async Task<bool> IsPerformanceModeConfirmedAsync(
        ItsMode expectedMode)
    {
        try
        {
            var (baseMode, quiet) = await Task.Run(ReadPerformanceState);
            return quiet.ConfirmsSelection(baseMode, expectedMode);
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                $"Performance mode could not be confirmed before applying a linked fan action: {ex.Message}");
            return false;
        }
    }

    internal bool IsUsingFanControl() => IsUsingFanControl(
        Snapshot,
        FanControlSemantics);

    internal static bool IsUsingFanControl(
        ToolkitRuntimeSnapshot snapshot,
        FanBackendControlSemantics semantics)
    {
        if (snapshot.FullSpeed)
            return true;
        if (!snapshot.FanControlRunning)
            return false;
        if (snapshot.FanStrategy != ControlStrategy.FixedRpm)
            return true;
        return snapshot.FanTarget is not { Fan1Rpm: 0, Fan2Rpm: 0 } ||
               semantics.ZeroRpmBehavior !=
               FanTargetZeroBehavior.ReleaseFanToFirmwareControl;
    }

    public async Task<string?> RestartDataReadersAsync()
    {
        try
        {
            _pollTimer.Stop();
            if (_fanRuntime is not null)
                await _fanRuntime.RuntimeRestartDataReadersAsync();
            else
            {
                _temperatureReader?.Dispose();
                _temperatureReader = Report?.IsAvailable(
                    FeatureIds.TemperatureMonitoring) == true
                    ? new TemperatureReader()
                    : null;
            }
            _firmwareChecks.RequireCheck();
            GraphicsDeviceNodes.Invalidate();
            _powerReadback.Invalidate();
            _cachedBattery = null;
            _cachedPowerSettings = null;
            _lastBatteryRefresh = DateTimeOffset.MinValue;
            _lastGpuRefresh = DateTimeOffset.MinValue;
            _nextGpuOverclockRetry = DateTimeOffset.MinValue;
            await RefreshAsync(force: true);
            ToolkitLog.Info("Data readers were restarted by the user.");
            return null;
        }
        catch (Exception ex)
        {
            ToolkitLog.Error("Data readers could not be restarted.", ex);
            return ex.Message;
        }
        finally
        {
            if (!_disposed)
                _pollTimer.Start();
        }
    }

    public bool TrySetDisableControlOnSleep(bool value, out string? error)
    {
        if (FanBackendSupportsDisableControlOnSleep)
        {
            return TrySaveSetting(
                () => Settings.DisableControlOnSleep,
                current => Settings.DisableControlOnSleep = current,
                value,
                out error);
        }

        return TrySaveSetting(
            () => Settings.AttemptDisableControlOnSleepWhenUnsupported,
            current => Settings.AttemptDisableControlOnSleepWhenUnsupported = current,
            value,
            out error);
    }

    public bool TrySetFanIoMinimumIntervals(
        double? readSeconds,
        double? writeSeconds,
        out string? error)
    {
        if (!CurveProfileStore.IsValidFanIoIntervalOverride(readSeconds) ||
            !CurveProfileStore.IsValidFanIoIntervalOverride(writeSeconds))
        {
            error = L(
                "间隔必须留空或填写正整数秒数。",
                "Intervals must be blank or positive whole seconds.");
            return false;
        }

        var previousRead = Settings.FanReadMinimumIntervalSeconds;
        var previousWrite = Settings.FanWriteMinimumIntervalSeconds;
        Settings.FanReadMinimumIntervalSeconds = readSeconds;
        Settings.FanWriteMinimumIntervalSeconds = writeSeconds;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            _fanRuntime?.RuntimeRefreshSleepControlCapability();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.FanReadMinimumIntervalSeconds = previousRead;
            Settings.FanWriteMinimumIntervalSeconds = previousWrite;
            _fanRuntime?.RuntimeRefreshSleepControlCapability();
            error = ex.Message;
            return false;
        }
    }

    public bool TrySetRefreshInterval(double seconds, out string? error)
    {
        if (!TrySaveSetting(
                () => Settings.IntervalSeconds,
                current => Settings.IntervalSeconds = current,
                seconds,
                out error))
        {
            return false;
        }
        SyncPollingInterval();
        _fanRuntime?.RefreshSharedPollingInterval();
        return true;
    }

    public bool TrySetLanguage(string language, out string? error)
    {
        if (Settings.Language == language)
        {
            error = null;
            return true;
        }
        if (!TrySaveSetting(
                () => Settings.Language,
                current => Settings.Language = current,
                language,
                out error))
        {
            return false;
        }
        RaiseAppearanceChanged();
        UpdateTrayMenu();
        return true;
    }

    public bool TrySetTheme(string theme, out string? error)
    {
        if (Settings.Theme == theme)
        {
            error = null;
            return true;
        }
        if (!TrySaveSetting(
                () => Settings.Theme,
                current => Settings.Theme = current,
                theme,
                out error))
        {
            return false;
        }
        SyncSystemThemeSubscription();
        RaiseAppearanceChanged();
        return true;
    }

    public bool TrySetBackgroundImage(
        string? path,
        double scalePercent,
        double opacityPercent,
        int blurRadius,
        BackgroundImageSizeMode sizeMode,
        bool inverted,
        bool baseColorEnabled,
        string? baseColor,
        int mediaSpeedPercent,
        out string? error)
    {
        var normalizedPath = path?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(normalizedPath))
        {
            if (!AnimatedBackgroundImage.IsSupportedPath(normalizedPath))
            {
                error = L(
                    "不支持所选背景媒体格式。",
                    "The selected background media format is not supported.");
                return false;
            }
            if (!File.Exists(normalizedPath))
            {
                error = L(
                    "所选背景媒体文件不存在。",
                    "The selected background media file does not exist.");
                return false;
            }
            try
            {
                normalizedPath = Path.GetFullPath(normalizedPath);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        if (scalePercent is < 10 or > 500)
        {
            error = L(
                "背景图像大小必须在 10% 到 500% 之间。",
                "Background image size must be between 10% and 500%.");
            return false;
        }
        if (opacityPercent is < 0 or > 100)
        {
            error = L(
                "背景透明度必须在 0% 到 100% 之间。",
                "Background transparency must be between 0% and 100%.");
            return false;
        }
        if (blurRadius is < 0 or > 40)
        {
            error = L(
                "背景模糊必须在 0 到 40 之间。",
                "Background blur must be between 0 and 40.");
            return false;
        }
        if (!Enum.IsDefined(sizeMode))
        {
            error = L(
                "背景图像大小模式无效。",
                "The background image size mode is invalid.");
            return false;
        }
        var rawBaseColor = baseColor?.Trim().ToUpperInvariant() ?? string.Empty;
        if (rawBaseColor.StartsWith("0X", StringComparison.Ordinal))
            rawBaseColor = rawBaseColor[2..];
        if (baseColorEnabled &&
            (rawBaseColor.Length != 6 ||
             rawBaseColor.Any(character => !Uri.IsHexDigit(character))))
        {
            error = L(
                "基础背景颜色必须是六位十六进制颜色。",
                "The base background color must be a six-digit hexadecimal color.");
            return false;
        }
        var normalizedBaseColor = CurveProfileStore.NormalizeBackgroundColor(
            rawBaseColor);
        if (mediaSpeedPercent is < 10 or > 500)
        {
            error = L(
                "动画和视频播放速度必须在 10% 到 500% 之间。",
                "Animation and video playback speed must be between 10% and 500%.");
            return false;
        }

        var previousPath = Settings.BackgroundImagePath;
        var previousScale = Settings.BackgroundImageScalePercent;
        var previousOpacity = Settings.BackgroundImageOpacityPercent;
        var previousBlur = Settings.BackgroundImageBlurRadius;
        var previousSizeMode = Settings.BackgroundImageSizeMode;
        var previousInverted = Settings.BackgroundImageInverted;
        var previousBaseColorEnabled = Settings.BackgroundBaseColorEnabled;
        var previousBaseColor = Settings.BackgroundBaseColor;
        var previousMediaSpeed = Settings.BackgroundMediaSpeedPercent;
        Settings.BackgroundImagePath = normalizedPath;
        Settings.BackgroundImageScalePercent = scalePercent;
        Settings.BackgroundImageOpacityPercent = opacityPercent;
        Settings.BackgroundImageBlurRadius = blurRadius;
        Settings.BackgroundImageSizeMode = sizeMode;
        Settings.BackgroundImageInverted = inverted;
        Settings.BackgroundBaseColorEnabled = baseColorEnabled;
        Settings.BackgroundBaseColor = normalizedBaseColor;
        Settings.BackgroundMediaSpeedPercent = mediaSpeedPercent;
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            BackgroundImageChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            Settings.BackgroundImagePath = previousPath;
            Settings.BackgroundImageScalePercent = previousScale;
            Settings.BackgroundImageOpacityPercent = previousOpacity;
            Settings.BackgroundImageBlurRadius = previousBlur;
            Settings.BackgroundImageSizeMode = previousSizeMode;
            Settings.BackgroundImageInverted = previousInverted;
            Settings.BackgroundBaseColorEnabled = previousBaseColorEnabled;
            Settings.BackgroundBaseColor = previousBaseColor;
            Settings.BackgroundMediaSpeedPercent = previousMediaSpeed;
            error = ex.Message;
            return false;
        }
    }

    public bool TrySetHardwareAccelerationMode(
        HardwareAccelerationMode mode,
        out string? error)
    {
        if (!Enum.IsDefined(mode))
        {
            error = L(
                "硬件加速模式无效。",
                "The hardware acceleration mode is invalid.");
            return false;
        }
        var previous = Settings.HardwareAccelerationMode;
        try
        {
            HardwareAccelerationManager.SetWindowsGpuPreference(mode);
            Settings.HardwareAccelerationMode = mode;
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            Settings.HardwareAccelerationMode = previous;
            try
            {
                HardwareAccelerationManager.SetWindowsGpuPreference(previous);
            }
            catch (Exception rollbackError)
            {
                ToolkitLog.Error(
                    "The previous Windows GPU rendering preference could not be restored.",
                    rollbackError);
            }
            error = ex.Message;
            return false;
        }
    }

    private bool TrySaveSetting<T>(
        Func<T> read,
        Action<T> write,
        T value,
        out string? error)
    {
        var previous = read();
        write(value);
        try
        {
            CurveProfileStore.SaveSettings(Settings);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            write(previous);
            error = ex.Message;
            return false;
        }
    }

    public void SetStatus(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            ToolkitLog.Info(message);
        StatusChanged?.Invoke(this, message);
    }

    private void PublishGpuTransitionState()
    {
        Snapshot = Snapshot with
        {
            PendingGpuMode = Settings.PendingGpuMode,
            PendingGpuModeSource = Settings.PendingGpuModeSource,
            UpdatedAt = DateTimeOffset.Now
        };
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ApplyPendingGpuModeAsync()
    {
        if (Report?.IsAvailable(FeatureIds.GpuMode) != true ||
            !GpuModeRestartState.TryParsePendingMode(
                Settings.PendingGpuMode,
                out var pending) ||
            !GpuModeRestartState.HasRestartedSince(
                Settings.PendingGpuModeBootSessionId,
                _bootSessionId))
        {
            return;
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        Exception? lastError = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var state = await Task.Run(GpuModeController.ReadFreshState);
                _cachedGpuMode = state;
                _lastGpuRefresh = DateTimeOffset.UtcNow;
                if (state.CurrentMode == pending)
                {
                    GpuModeRestartState.Clear(Settings);
                    CurveProfileStore.SaveSettings(Settings);
                    return;
                }
                if (!GpuModeController.IsHybridMode(pending))
                {
                    FailPendingGpuMode(
                        $"GPU mode remained {state.CurrentMode} after restart.");
                    return;
                }
                if (state.UsesDirectGraphicsConfiguration)
                {
                    FailPendingGpuMode(
                        "GPU mode transition failed: the system is still " +
                        "using a direct graphics configuration after restart.");
                    return;
                }

                Settings.PendingGpuModePostBootAttempts++;
                _lastGpuRefresh = DateTimeOffset.MinValue;
                var result = await Task.Run(() =>
                    GpuModeController.SetMode(pending));
                if (result.RequiresRestart)
                {
                    FailPendingGpuMode(
                        "GPU child mode could not be applied without " +
                        "requesting another restart.");
                    return;
                }
                await Task.Delay(500);
            }
            catch (Exception ex)
            {
                lastError = ex;
                Settings.PendingGpuModeLastError =
                    ex.GetBaseException().Message;
                await Task.Delay(750);
            }
        }
        FailPendingGpuMode(
            "GPU post-boot mode application timed out" +
            (lastError is null
                ? "."
                : ": " + lastError.GetBaseException().Message));
    }

    private void FailPendingGpuMode(string error)
    {
        ToolkitLog.Error("Pending GPU mode transition failed: " + error);
        GpuModeRestartState.MarkFailed(Settings, error);
        CurveProfileStore.SaveSettings(Settings);
        PublishGpuTransitionState();
        SetStatus(L("GPU 模式切换失败：", "GPU mode switch failed: ") +
                  error);
    }

    private async Task EnforcePowerSettingsLockAsync()
    {
        if (_disposed ||
            _powerSettingsLockBusy ||
            !CanWritePowerSettings)
        {
            return;
        }

        var scope = $"{Snapshot.ItsMode}/{IntelMmioCpuPowerEnabled}/{AmdZenStatesCpuPowerEnabled}/{NvApiGpuPowerEnabled}";
        if (_powerLockFeedbackScope != scope) { _powerLockFeedbackScope = scope; _powerLockFeedback.Reset(); }
        if (!_powerLockFeedback.CanAttempt(DateTimeOffset.UtcNow)) return;

        _powerSettingsLockBusy = true;
        await _powerSettingsGate.WaitAsync();
        var failureSelection = CurrentPowerSettingsLocks with { };
        var failureStage = PowerLockStage.Read;
        var failureCpuKind = BetaCpuPowerKind;
        try
        {
            var modeLock = CurrentPowerModeLock(create: false);
            var desiredTarget = modeLock?.Target;
            var revision = _powerLockRevision;
            var target = PowerLockAcceptancePolicy.Effective(modeLock);
            var selection = modeLock is null
                ? new PowerSettingsLockSelection()
                : modeLock.Locks with { };
            var effectiveSelection = WritablePowerLocks(selection);
            if (GpuTelemetryControl.Mode != GpuTelemetryMode.Full)
            {
                effectiveSelection = effectiveSelection with
                {
                    NvPcfAcTargetTppLimit = false,
                    NvPcfAcDefaultGpuLimit = false,
                    NvPcfAcMinGpuLimit = false,
                    NvPcfAcMaxGpuLimit = false,
                    NvPcfDynamicBoost = false,
                    NvApiGpuTemperatureLimit = false
                };
            }
            if (!PowerSettingsController.IsValidLockConfiguration(
                    effectiveSelection,
                    desiredTarget))
            {
                return;
            }

            failureSelection = effectiveSelection with { };
            var readContext = PowerContext();
            // A shared sample can confirm an unchanged target, but re-read
            // before a corrective write that also carries companion values.
            var current = await _powerReadback.ReadAsync(readContext, ReadPowerSettingsCore,
                canShare: sample => !PowerSettingsController.RequiresLockReapply(sample, target!, effectiveSelection));
            if (readContext != PowerContext()) return;
            failureCpuKind = current.BetaCpuPowerKind ?? failureCpuKind;
            var active = CurrentPowerModeLock(create: false);
            if (revision != _powerLockRevision || !ReferenceEquals(active, modeLock) || active?.Locks != selection || active?.Target != desiredTarget)
            {
                return;
            }

            // The overview may have skipped its read while the lock held the gate.
            _cachedPowerSettings = current;
            var readback = PowerLockAcceptancePolicy.Inspect(current, effectiveSelection);
            var latestReadback = current;
            var issues = readback.Issues.ToList();
            var companionImpact = "";
            effectiveSelection = readback.Readable;
            // CPU Beta writes use a combined PL1/PL2/time (or PPT/TDC/EDC)
            // operation. Never fill unreadable companion values with zero.
            if ((IntelMmioCpuPowerEnabled || AmdZenStatesCpuPowerEnabled) &&
                (effectiveSelection.CpuPl1 || effectiveSelection.CpuPl2 || effectiveSelection.CpuTurboTimeLimit ||
                 AmdZenStatesCpuPowerEnabled && effectiveSelection.CpuTemperatureLimit))
            {
                var companion = PowerLockAcceptancePolicy.Inspect(current, new PowerSettingsLockSelection
                    { CpuPl1 = true, CpuPl2 = true, CpuTurboTimeLimit = true });
                if (companion.Issues.Count > 0)
                {
                    issues.AddRange(companion.Issues);
                    var impacted = PowerLockOperationException.Select(effectiveSelection,
                        PowerSetting.CpuPl1, PowerSetting.CpuPl2, PowerSetting.CpuTurboTimeLimit);
                    if (AmdZenStatesCpuPowerEnabled) impacted.CpuTemperatureLimit = effectiveSelection.CpuTemperatureLimit;
                    companionImpact = L("（CPU 组合接口受影响的锁定项：", " (CPU grouped-operation affected locks: ") +
                        PowerLockOperationException.Names(impacted, IsChinese, failureCpuKind) + (IsChinese ? "）" : ")");
                    effectiveSelection = effectiveSelection with
                    {
                        CpuPl1 = false, CpuPl2 = false, CpuTurboTimeLimit = false,
                        CpuTemperatureLimit = IntelMmioCpuPowerEnabled && effectiveSelection.CpuTemperatureLimit
                    };
                }
            }

            if (PowerSettingsController.RequiresLockReapply(
                    current,
                    target!,
                    effectiveSelection))
            {
                var restored = PowerSettingsController.ApplyLockedValues(
                    current,
                    target!,
                    effectiveSelection);
                Exception? wmiLockError = null;
                _powerReadback.Invalidate();
                failureStage = PowerLockStage.Write;
                failureSelection = effectiveSelection with { };
                await Task.Run(() =>
                {
                    var wmiSelection = effectiveSelection;
                    if (IntelMmioCpuPowerEnabled || AmdZenStatesCpuPowerEnabled)
                        wmiSelection = wmiSelection with
                        {
                            CpuPl1 = false, CpuPl2 = false,
                            CpuTurboTimeLimit = false,
                            CpuTemperatureLimit = IntelMmioCpuPowerEnabled &&
                                effectiveSelection.CpuTemperatureLimit
                        };
                    if (PowerSettingsController.CurrentProfile.Writable &&
                        Report?.IsAvailable(FeatureIds.PowerSettings) == true &&
                        wmiSelection.Any)
                    {
                        try
                        {
                            PowerLockOperationException.Run(() => PowerSettingsController.WriteLockedState(
                                current,
                                target!,
                                wmiSelection,
                                desiredTarget), "Lenovo WMI", wmiSelection);
                        }
                        catch (Exception ex)
                        {
                            wmiLockError = ex;
                        }
                    }
                    var cpuSelection = PowerLockOperationException.Select(effectiveSelection,
                        PowerSetting.CpuPl1, PowerSetting.CpuPl2, PowerSetting.CpuTurboTimeLimit,
                        PowerSetting.CpuTemperatureLimit);
                    try
                    {
                        if (IntelMmioCpuPowerEnabled &&
                            (effectiveSelection.CpuPl1 || effectiveSelection.CpuPl2 ||
                             effectiveSelection.CpuTurboTimeLimit))
                            PowerLockOperationException.Run(() => IntelMmioPowerController.Write(
                                restored.CpuPl1, restored.CpuPl2,
                                restored.CpuTurboTimeLimit), "Intel MMIO",
                                cpuSelection with { CpuTemperatureLimit = false }, cpuKind: failureCpuKind);
                        else if (AmdZenStatesCpuPowerEnabled &&
                                 (effectiveSelection.CpuPl1 || effectiveSelection.CpuPl2 ||
                                  effectiveSelection.CpuTurboTimeLimit ||
                                  effectiveSelection.CpuTemperatureLimit))
                        {
                            var names = BetaCpuPowerKind == ThinkBookToolkit.BetaCpuPowerKind.AmdPbo
                                ? new[] { "ppt", "tdc", "edc" }
                                : new[] { "stapm", "fast", "slow" };
                            PowerLockOperationException.Run(() => AmdZenStatesPowerController.Write(names[0], restored.CpuPl1),
                                "AMD ZenStates", cpuSelection, PowerSetting.CpuPl1, failureCpuKind);
                            PowerLockOperationException.Run(() => AmdZenStatesPowerController.Write(names[1], restored.CpuPl2),
                                "AMD ZenStates", cpuSelection, PowerSetting.CpuPl2, failureCpuKind);
                            PowerLockOperationException.Run(() => AmdZenStatesPowerController.Write(names[2], restored.CpuTurboTimeLimit),
                                "AMD ZenStates", cpuSelection, PowerSetting.CpuTurboTimeLimit, failureCpuKind);
                            if (effectiveSelection.CpuTemperatureLimit)
                                PowerLockOperationException.Run(() => AmdZenStatesPowerController.Write("tctlmax", restored.CpuTemperatureLimit),
                                    "AMD ZenStates", cpuSelection, PowerSetting.CpuTemperatureLimit, failureCpuKind);
                        }
                        if (NvApiGpuPowerEnabled &&
                            (effectiveSelection.NvPcfAcTargetTppLimit ||
                             effectiveSelection.NvPcfAcDefaultGpuLimit ||
                             effectiveSelection.NvPcfAcMinGpuLimit ||
                             effectiveSelection.NvPcfAcMaxGpuLimit ||
                             effectiveSelection.NvPcfDynamicBoost ||
                             effectiveSelection.NvApiGpuTemperatureLimit))
                        {
                            PowerLockOperationException.Run(() => NvPcfPowerController.WriteAndRead(
                                restored,
                                effectiveSelection), "NVIDIA NVAPI", PowerLockOperationException.Select(effectiveSelection,
                                    PowerSetting.NvPcfAcTargetTppLimit, PowerSetting.NvPcfAcDefaultGpuLimit,
                                    PowerSetting.NvPcfAcMinGpuLimit, PowerSetting.NvPcfAcMaxGpuLimit,
                                    PowerSetting.NvPcfDynamicBoost, PowerSetting.NvApiGpuTemperatureLimit));
                        }
                    }
                    catch (Exception ex) when (wmiLockError is not null)
                    {
                        throw new AggregateException(wmiLockError, ex);
                    }
                });
                if (wmiLockError is not null)
                {
                    throw wmiLockError;
                }
                // Do not report the requested state as hardware confirmation.
                // A backend can accept a write yet clamp it to a different value.
                failureStage = PowerLockStage.Readback;
                restored = await ReadPowerSampleAsync(fresh: true);
                latestReadback = restored;
                if (readContext != PowerContext() || revision != _powerLockRevision ||
                    !ReferenceEquals(modeLock, CurrentPowerModeLock(create: false)) ||
                    modeLock!.Locks != selection || modeLock.Target != desiredTarget) return;
                var after = PowerLockAcceptancePolicy.Inspect(restored, effectiveSelection);
                issues.AddRange(after.Issues);
                var previousAccepted = modeLock.AcceptedTarget;
                PowerLockAcceptancePolicy.Accept(modeLock, restored, effectiveSelection);
                if (previousAccepted != modeLock.AcceptedTarget)
                    ToolkitLog.Info("Power lock hardware readback accepted: " + PowerLockValues(selection, desiredTarget, target, restored));
                _cachedPowerSettings = restored;
                Snapshot = Snapshot with { PowerSettings = restored };
                SnapshotChanged?.Invoke(this, EventArgs.Empty);
                if (previousAccepted != modeLock.AcceptedTarget)
                {
                    failureStage = PowerLockStage.Save;
                    CurveProfileStore.SaveSettings(Settings);
                }
            }
            _powerLockFeedback.ReadSucceeded();
            var uniqueIssues = issues.DistinctBy(issue => issue.Setting).ToArray();
            var problem = uniqueIssues.Length == 0 ? "" : L(
                "部分功耗锁定参数暂无法确认：", "Some locked power parameters cannot be confirmed: ") +
                PowerLockAcceptancePolicy.Describe(uniqueIssues, IsChinese, failureCpuKind) + companionImpact + L(
                    "。可用参数继续锁定，未确认项保留原目标，稍后自动重试。",
                    ". Available parameters remain locked; unconfirmed targets are preserved and will be retried.");
            if (problem != _powerLockFeedback.LastProblem && problem.Length > 0)
                ToolkitLog.Warning(problem + " " + PowerLockValues(selection, desiredTarget, target, latestReadback));
            if (_powerLockFeedback.ShouldNotify(problem, DateTimeOffset.UtcNow)) SetStatus(problem);
        }
        catch (Exception ex)
        {
            _powerLockFeedback.Failed(DateTimeOffset.UtcNow);
            var message = L(
                "恢复锁定的功耗参数失败：",
                "Failed to restore locked power parameters: ") +
                PowerLockOperationException.Describe(ex, failureSelection, failureStage, failureCpuKind, IsChinese) + L(
                    "（已延后重试，最多间隔 30 秒）", " (retry delayed, up to 30 seconds)");
            if (message != _powerLockFeedback.LastProblem) ToolkitLog.Error(message, ex);
            if (_powerLockFeedback.ShouldNotify(message, DateTimeOffset.UtcNow)) SetStatus(message);
        }
        finally
        {
            _powerSettingsGate.Release();
            _powerSettingsLockBusy = false;
        }
    }

    private static string PowerLockValues(PowerSettingsLockSelection selection, PowerSettingsState? desired,
        PowerSettingsState? effective, PowerSettingsState actual) => string.Join("; ", Enum.GetValues<PowerSetting>()
        .Where(selection.IsLocked).Select(setting =>
            $"{setting}: requested={(desired is null ? null : PowerSettingsController.Value(desired, setting))}, " +
            $"effective={(effective is null ? null : PowerSettingsController.Value(effective, setting))}, " +
            $"actual={(actual.IsAvailable(setting) ? PowerSettingsController.Value(actual, setting)?.ToString() ?? "missing" : "unavailable")}"));

    private void ResetAcceptedPowerLimits()
    {
        _powerReadback.Invalidate();
        _powerLockRevision++;
        _powerLockFeedback.Reset();
        PowerLockAcceptancePolicy.Clear(Settings);
    }

    private void SyncPowerSettingsLockTimer()
    {
        var interval = TimeSpan.FromSeconds(
            PowerSettingsController.IsSupportedLockInterval(
                Settings.PowerSettingsLockIntervalSeconds)
                ? Settings.PowerSettingsLockIntervalSeconds
                : 2);
        var modeLock = CurrentPowerModeLock(create: false);
        var effectiveLocks = modeLock is null
            ? new PowerSettingsLockSelection()
            : WritablePowerLocks(modeLock.Locks);
        if (GpuTelemetryControl.Mode != GpuTelemetryMode.Full)
        {
            effectiveLocks = effectiveLocks with
            {
                NvPcfAcTargetTppLimit = false,
                NvPcfAcDefaultGpuLimit = false,
                NvPcfAcMinGpuLimit = false,
                NvPcfAcMaxGpuLimit = false,
                NvPcfDynamicBoost = false,
                NvApiGpuTemperatureLimit = false
            };
        }
        var enabled = !_disposed && modeLock is not null &&
            effectiveLocks.Any &&
            PowerSettingsController.IsValidLockConfiguration(
                effectiveLocks,
                modeLock.Target) &&
            CanWritePowerSettings;
        SyncPowerSettingsTimer(_powerSettingsLockTimer, enabled, interval);
    }

    internal static void SyncPowerSettingsTimer(DispatcherTimer timer, bool enabled, TimeSpan interval)
    {
        // Repeated status refreshes must not postpone an unchanged deadline.
        if (timer.Interval != interval) timer.Interval = interval;
        if (enabled)
        {
            if (!timer.IsEnabled) timer.Start();
        }
        else if (timer.IsEnabled) timer.Stop();
    }

    private PowerModeLockSettings? CurrentPowerModeLock(bool create)
    {
        var mode = Snapshot.ItsMode;
        if (mode == ItsMode.Unknown)
            return null;
        Settings.PowerSettingsLocksByMode ??=
            new Dictionary<string, PowerModeLockSettings>(
                StringComparer.OrdinalIgnoreCase);
        Settings.NvApiPowerSettingsLocksByMode ??=
            new Dictionary<string, PowerModeLockSettings>(
                StringComparer.OrdinalIgnoreCase);
        var profiles = NvApiGpuPowerEnabled
            ? Settings.NvApiPowerSettingsLocksByMode
            : Settings.PowerSettingsLocksByMode;
        var key = mode.ToString();
        if (profiles.TryGetValue(key, out var profile))
            return profile;
        var migrateLegacy = NvApiGpuPowerEnabled == Settings.UseNvApiGpuPower &&
                            profiles.Count == 0 &&
                            Settings.PowerSettingsLocks is { Any: true };
        if (!create && !migrateLegacy)
            return null;
        profile = new PowerModeLockSettings
        {
            Locks = migrateLegacy
                ? Settings.PowerSettingsLocks with { }
                : new PowerSettingsLockSelection(),
            Target = migrateLegacy
                ? Settings.PowerSettingsLockTarget
                : null
        };
        profiles[key] = profile;
        return profile;
    }

    private void SyncPollingInterval()
    {
        _pollTimer.Interval = TimeSpan.FromSeconds(
            Math.Max(0.5, Settings.IntervalSeconds));
    }

    private void SyncSystemThemeSubscription()
    {
        _lastSystemThemeDark = IsDark;
        var shouldSubscribe = Settings.Theme == "system";
        if (shouldSubscribe == _systemThemeSubscribed)
            return;
        if (shouldSubscribe)
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        else
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _systemThemeSubscribed = shouldSubscribe;
    }

    private void OnWindowActivated(object? sender, EventArgs args) => RequestFirmwareReview();

    internal void RequestFirmwareReview() => _firmwareChecks.OnForeground();

    private async Task RefreshHybridGpuProtectionAsync(bool refreshConfiguration)
    {
        await _gpuModeGate.WaitAsync();
        try
        {
            GpuWorkingMode? mode =
                _legacyGpuModeOverride ?? _cachedGpuMode?.CurrentMode ?? _fanRuntime?.RuntimeSnapshot().GpuMode;
            var now = DateTimeOffset.UtcNow;
            if (Report?.IsAvailable(FeatureIds.GpuMode) == true &&
                !_legacyGpuModeOverride.HasValue &&
                (refreshConfiguration || now - _lastGpuRefresh >= TimeSpan.FromSeconds(5)))
            {
                _lastGpuRefresh = now;
                try
                {
                    _cachedGpuMode = await Task.Run(() => refreshConfiguration
                        ? GpuModeController.ReadFreshState()
                        : GpuModeController.ReadState());
                    mode = _cachedGpuMode.CurrentMode;
                }
                catch (Exception ex)
                {
                    ToolkitLog.Warning("GPU working mode could not be refreshed for hybrid GPU protection: " +
                        ex.Message);
                }
            }

            var isAcConnected = _cachedBattery?.IsAcConnected ?? true;
            if (BatteryInformationReader.TryGetAcConnectionState(out var currentAcState))
                isAcConnected = currentAcState;

            await _hybridAutoGpu.UpdateAsync(mode, isAcConnected);
        }
        finally { _gpuModeGate.Release(); }
    }

    private void OnPowerModeChanged(
        object sender,
        PowerModeChangedEventArgs args)
    {
        if (_disposed)
            return;

        if (args.Mode == PowerModes.Suspend)
        {
            Plugins.NotifyEvent("host.suspend");
            Interlocked.Exchange(ref _automationResumePending, 1);
            CancelAutomation();
            _resumeMode.Capture(PerformanceModeCycle.IsSelectableMode(Snapshot.PerformanceMode)
                ? Snapshot.PerformanceMode : Snapshot.QuietPerformance.Selection(_lastConfirmedItsMode));
            ToolkitLog.Info(
                "Windows suspend event received; pausing GPU telemetry.");
            WakeDiagnostics.Reset();
            _hybridAutoGpu.Suspend();
            return;
        }

        if (args.Mode is not (PowerModes.StatusChange or PowerModes.Resume))
            return;

        ToolkitLog.Info("Windows power event received: " + args.Mode + ".");
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        dispatcher.BeginInvoke(
            DispatcherPriority.Send,
            new Action(() =>
            {
                _ = HandlePowerModeChangedAsync(args.Mode == PowerModes.Resume);
            }));
    }

    private async Task HandlePowerModeChangedAsync(bool resumed = false)
    {
        var runResumeAutomation = resumed && Interlocked.Exchange(ref _automationResumePending, 0) == 1;
        var ticket = resumed ? _resumeMode.Take() : null;
        try
        {
            _powerReadback.Invalidate();
            if (resumed)
            {
                GraphicsDeviceNodes.Invalidate();
                _firmwareChecks.RequireCheck();
            }
            await RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            ToolkitLog.Error(
                "Hybrid GPU power-event handling failed.",
                ex);
        }
        if (ticket is not null) await RestoreResumePerformanceModeAsync(ticket);
        if (runResumeAutomation) await RunAutomationTriggersAsync(AutomationTriggerKind.SystemResumed);
    }

    private void OnAutomationSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (_disposed) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            if (args.Reason == SessionSwitchReason.SessionLock && !AutomationSessionLocked)
            {
                AutomationSessionLocked = true;
                _ = RunAutomationTriggersAsync(AutomationTriggerKind.SessionLocked);
            }
            else if (args.Reason == SessionSwitchReason.SessionUnlock && AutomationSessionLocked)
            {
                AutomationSessionLocked = false;
                _ = RunAutomationTriggersAsync(AutomationTriggerKind.SessionUnlocked);
            }
        }));
    }

    private async Task RestoreResumePerformanceModeAsync(ResumePerformanceModePolicy.Ticket ticket)
    {
        string? error = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            if (_disposed || IsSystemSessionEnding || !_resumeMode.IsCurrent(ticket)) return;
            await _itsModeSwitchGate.WaitAsync();
            try
            {
                if (_disposed || !_resumeMode.IsCurrent(ticket)) return;
                _switchingPerformanceMode = true;
                var (raw, quiet) = await Task.Run(ReadPerformanceState);
                if (!_resumeMode.IsCurrent(ticket)) return;
                if (quiet.ConfirmsSelection(raw, ticket.Mode))
                {
                    _lastConfirmedItsMode = raw;
                    Interlocked.Increment(ref _itsModeReadGeneration);
                    Snapshot = Snapshot with { ItsMode = raw, QuietPerformance = quiet };
                    SnapshotChanged?.Invoke(this, EventArgs.Empty);
                    error = null;
                }
                else error = await SetItsModeCoreAsync(ticket.Mode);
                if (string.IsNullOrWhiteSpace(error))
                {
                    ToolkitLog.Info($"Restored pre-suspend performance mode: {ticket.Mode}.");
                    return;
                }
                // The setter has already requested cache repair and waited for
                // readback. Do not keep rewriting an already-correct BIOS flag.
                if (Snapshot.ItsMode == ItsMode.Performance && Snapshot.QuietPerformance.Available &&
                    Snapshot.PerformanceMode == ticket.Mode && !Snapshot.QuietPerformance.ConfirmsSelection(Snapshot.ItsMode, ticket.Mode))
                    break;
            }
            catch (Exception ex) { error = ex.GetBaseException().Message; }
            finally { _switchingPerformanceMode = false; _itsModeSwitchGate.Release(); }
        }
        if (_resumeMode.IsCurrent(ticket))
        {
            ToolkitLog.Warning("Resume performance-mode restore failed: " + error);
            SetStatus(L("唤醒后恢复性能模式失败：", "Could not restore performance mode after resume: ") + error);
        }
    }

    private void OnDiscreteGpuPresenceChanged(
        object? sender,
        bool connected)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;

        dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() =>
            {
                _firmwareChecks.OnTopologyChanged();
                _powerReadback.Invalidate();
                if (!connected &&
                    _legacyGpuModeOverride ==
                    GpuWorkingMode.IntegratedOnly)
                {
                    ConfirmLegacyLiveGpuModeDisconnect();
                }
                var message = connected
                    ? L("独立显卡已连接", "The discrete GPU is connected")
                    : L("独立显卡已断开连接", "The discrete GPU is disconnected");
                SetStatus(message);
                _trayIcon?.ShowBalloonTip(
                    3000,
                    "ThinkBook Toolkit",
                    message,
                    Forms.ToolTipIcon.Info);
            }));
    }

    private void BeginLegacyLiveGpuModeTransition(
        GpuWorkingMode target,
        GpuModeState? detectedState)
    {
        _legacyGpuModeOverride = target;
        _legacyGpuModeAwaitingDisconnect =
            target == GpuWorkingMode.IntegratedOnly;
        _legacyGpuModeWriteAttempts = 1;
        _nextLegacyGpuModeWrite =
            DateTimeOffset.UtcNow.AddSeconds(2);
        if (detectedState is not null)
        {
            _cachedGpuMode = detectedState with { CurrentMode = target };
            _lastGpuRefresh = DateTimeOffset.UtcNow;
        }
        ToolkitLog.Info(
            $"Legacy live GPU mode transition is pending: target={target}; " +
            "the previous firmware readback is intentionally ignored.");
    }

    private async Task ReconcileLegacyLiveGpuModeAsync()
    {
        if (!_legacyGpuModeAwaitingDisconnect ||
            _legacyGpuModeOverride != GpuWorkingMode.IntegratedOnly)
        {
            return;
        }

        if (_hybridAutoGpu.State ==
            HybridAutoGpuState.IntegratedOnlyTelemetry)
        {
            ConfirmLegacyLiveGpuModeDisconnect();
            return;
        }

        // Retry only after the isolated NVIDIA/LHM process has completely
        // stopped. A write followed by continuous GPU probing is exactly the
        // failure mode observed on affected old ThinkBook firmware.
        if (GpuTelemetryControl.Mode != GpuTelemetryMode.Paused ||
            _legacyGpuModeWriteAttempts >= 5 ||
            DateTimeOffset.UtcNow < _nextLegacyGpuModeWrite)
        {
            return;
        }

        _legacyGpuModeWriteAttempts++;
        _nextLegacyGpuModeWrite =
            DateTimeOffset.UtcNow.AddSeconds(2);
        try
        {
            ToolkitLog.Info(
                $"Retrying the legacy iGPU-only request after GPU " +
                $"telemetry stopped (attempt " +
                $"{_legacyGpuModeWriteAttempts}/5).");
            await Task.Run(
                GpuModeController.RetryLegacyIntegratedOnlyWithoutReadback);
        }
        catch (Exception ex)
        {
            ToolkitLog.Warning(
                $"Legacy iGPU-only retry " +
                $"{_legacyGpuModeWriteAttempts}/5 failed: " +
                ex.GetBaseException().Message);
        }
    }

    private void ConfirmLegacyLiveGpuModeDisconnect()
    {
        if (!_legacyGpuModeAwaitingDisconnect)
            return;
        _legacyGpuModeAwaitingDisconnect = false;
        ToolkitLog.Info(
            $"Legacy live GPU mode transition was confirmed by dGPU PnP " +
            $"removal after {_legacyGpuModeWriteAttempts} write attempt(s).");
    }

    private void ClearLegacyLiveGpuModeOverride()
    {
        _legacyGpuModeOverride = null;
        _legacyGpuModeAwaitingDisconnect = false;
        _legacyGpuModeWriteAttempts = 0;
        _nextLegacyGpuModeWrite = DateTimeOffset.MinValue;
    }

    private static void OnGpuTelemetryModeChanged(GpuTelemetryMode mode)
    {
        if (mode != GpuTelemetryMode.Full)
            NvPcfPowerController.Shutdown();
    }

    private void OnUserPreferenceChanged(
        object sender,
        UserPreferenceChangedEventArgs args)
    {
        if (_disposed || Settings.Theme != "system")
            return;
        var dark = IsDark;
        if (dark == _lastSystemThemeDark) return;
        _lastSystemThemeDark = dark;
        RaiseAppearanceChanged();
    }

    internal bool TrySetThemeColors(ThemeColorSettings colors, out string? error)
    {
        if (!ThemeColorSettings.Valid(colors))
        {
            error = L("请输入有效的六位 HEX 颜色。", "Enter valid six-digit HEX colors.");
            return false;
        }
        var previous = Settings.ThemeColors;
        Settings.ThemeColors = ThemeColorSettings.Normalize(colors);
        try { CurveProfileStore.SaveSettings(Settings); }
        catch (Exception ex)
        {
            Settings.ThemeColors = previous;
            error = ex.Message;
            return false;
        }
        error = null;
        RaiseAppearanceChanged();
        return true;
    }

    private void RaiseAppearanceChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Defer rebuilding the shell until the current selector event has
        // completed. This avoids replacing a page while its SelectionChanged
        // handler is still walking the old visual tree.
        dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => AppearanceChanged?.Invoke(this, EventArgs.Empty)));
    }

    private void InitializeTray()
    {
        if (_trayIcon is not null)
            return;
        _trayMenu = new Forms.ContextMenuStrip();
        _trayMenu.Opening += (_, _) => UpdateTrayMenu();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadSystemApplicationIcon(),
            Visible = true,
            ContextMenuStrip = _trayMenu,
            Text = "ThinkBook Toolkit"
        };
        _trayIcon.DoubleClick += (_, _) =>
            Application.Current.Dispatcher.BeginInvoke(new Action(ShowMainWindow));
        UpdateTrayMenu();
    }

    private void UpdateTrayMenu()
    {
        if (_trayMenu is null)
            return;
        _trayMenu.Items.Clear();
        AddPerformanceTrayItems(_trayMenu);
        var state = Snapshot.FanControlRunning
            ? L("Toolkit 正在控制风扇", "Toolkit controls the fans")
            : L("固件自动控制", "Firmware automatic control");
        _trayMenu.Items.Add(new Forms.ToolStripMenuItem(state) { Enabled = false });
        var metrics = Snapshot.Temperatures is { } temperatures
            ? $"CPU {FormatTemperature(temperatures.CpuTempC)}  GPU {FormatTemperature(temperatures.GpuTempC)}"
            : "CPU --  GPU --";
        _trayMenu.Items.Add(new Forms.ToolStripMenuItem(metrics) { Enabled = false });
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());

        if (_fanRuntime is not null)
        {
            var strategy = new Forms.ToolStripMenuItem(
                L("风扇策略", "Fan strategy"));
            strategy.DropDownItems.Add(CreateTrayFanModeItem(
                L("固件自动", "Firmware automatic"),
                FanControlMode.FirmwareAutomatic));
            strategy.DropDownItems.Add(CreateTrayFanModeItem(
                L("固定转速", "Fixed RPM"),
                FanControlMode.FixedRpm));
            strategy.DropDownItems.Add(CreateTrayFanModeItem(
                L("风扇曲线", "Fan curve"),
                FanControlMode.FanCurve));
            strategy.DropDownItems.Add(CreateTrayFanModeItem(
                L("高级曲线", "Advanced curve"),
                FanControlMode.AdvancedCurve));
            _trayMenu.Items.Add(strategy);
        }

        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        var show = new Forms.ToolStripMenuItem(L("显示主窗口", "Show main window"));
        foreach (var entry in Plugins.Actions.Where(a => a.Action.QuickAccess.Contains("tray")))
        {
            var action = entry.Action;
            var item = new Forms.ToolStripMenuItem(entry.Plugin.Manifest.Name + " · " + action.Title.Resolve(IsChinese));
            item.Click += async (_, _) =>
            {
                item.Enabled = false;
                try
                {
                    var defaults = System.Text.Json.JsonSerializer.SerializeToElement(action.Parameters.ToDictionary(p => p.Id, p => p.DefaultValue));
                    var error = await Plugins.InvokeActionAsync(action.Id, defaults);
                    if (error is not null) SetStatus(error);
                }
                catch (Exception ex) { SetStatus(ex.GetBaseException().Message); }
                finally { if (!item.IsDisposed) item.Enabled = true; }
            };
            _trayMenu.Items.Add(item);
        }
        show.Click += (_, _) =>
            Application.Current.Dispatcher.BeginInvoke(new Action(ShowMainWindow));
        _trayMenu.Items.Add(show);
        var exit = new Forms.ToolStripMenuItem(L("退出", "Exit"));
        exit.Click += (_, _) =>
            Application.Current.Dispatcher.BeginInvoke(new Action(RequestExit));
        _trayMenu.Items.Add(exit);
    }

    private Forms.ToolStripMenuItem CreateTrayFanModeItem(
        string text,
        FanControlMode mode)
    {
        var item = new Forms.ToolStripMenuItem(text)
        {
            Checked = CurrentTrayFanMode() == mode,
            CheckOnClick = false
        };
        item.Click += async (_, _) =>
        {
            if (CurrentTrayFanMode() == mode)
                return;

            var error = await SetFanModeAsync(mode);
            if (!string.IsNullOrWhiteSpace(error))
            {
                SetStatus(
                    L("风扇策略切换失败：", "Fan strategy switch failed: ") +
                    error);
            }
            UpdateTrayMenu();
        };
        return item;
    }

    private FanControlMode CurrentTrayFanMode()
        => ResolveTrayFanMode(Snapshot);

    internal static FanControlMode ResolveTrayFanMode(
        ToolkitRuntimeSnapshot snapshot)
    {
        if (!snapshot.FanControlRunning && !(snapshot.FullSpeed && snapshot.ResumeControlAfterFullSpeed))
            return FanControlMode.FirmwareAutomatic;
        return snapshot.FanStrategy switch
        {
            ControlStrategy.FanCurve => FanControlMode.FanCurve,
            ControlStrategy.AdvancedCurve => FanControlMode.AdvancedCurve,
            _ => FanControlMode.FixedRpm
        };
    }

    private void UpdateTrayText()
    {
        if (_trayIcon is null)
            return;
        var fan = DeviceModelDetector.HasSecondFan()
            ? $"F1 {Snapshot.Fans?.Fan1Rpm ?? 0} F2 {Snapshot.Fans?.Fan2Rpm ?? 0}"
            : $"FAN {Snapshot.Fans?.Fan1Rpm ?? 0}";
        var text = $"CPU {FormatTemperature(Snapshot.Temperatures?.CpuTempC)} " +
                   $"GPU {FormatTemperature(Snapshot.Temperatures?.GpuTempC)} " +
                   fan;
        _trayIcon.Text = text.Length <= 63 ? text : text[..63];
    }

    private static string FormatTemperature(double? value) =>
        value.HasValue ? $"{value.Value:0}°C" : "--";

    private static Icon LoadSystemApplicationIcon()
    {
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            if (icon is not null)
                return icon;
        }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_window is not null) _window.Activated -= OnWindowActivated;
        _deviceNotifications?.Dispose();
        AutomationExecution.Dispose();
        if (_automationSessionSubscribed) SystemEvents.SessionSwitch -= OnAutomationSessionSwitch;
        _resumeMode.Cancel();
        _pollTimer.Stop();
        _powerSettingsLockTimer.Stop();
        if (_systemThemeSubscribed)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _systemThemeSubscribed = false;
        }
        if (_powerModeSubscribed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _powerModeSubscribed = false;
        }
        _hybridAutoGpu.PresenceChanged -= OnDiscreteGpuPresenceChanged;
        GpuTelemetryControl.ModeChanged -= OnGpuTelemetryModeChanged;
        _fnKeyManager.Dispose();
        _macroService.Dispose();
        Plugins.Dispose();
        _sensorRecording.Dispose();
        _fpsMonitor.Dispose();
        _osdManager.Dispose();
        try { _fnKeyNotification?.Close(); } catch { }
        _fnKeyNotification = null;
        _fnKeyNotificationDark = null;
        _temperatureReader?.Dispose();
        NvPcfPowerController.Shutdown();
        WakeDiagnostics.Reset();
        _hybridAutoGpu.Dispose();
        try { _fanRuntime?.Close(); } catch { }
        _fanRuntime = null;
        _gameProcessDetector.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _performanceIcon?.Dispose();
        }
        _trayMenu?.Dispose();
        DisplaySettingsController.Shutdown();
        SoundSettingsController.Shutdown();
    }
}
