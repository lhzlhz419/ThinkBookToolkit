using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using ThinkBookToolkit.FanBackend;

namespace ThinkBookToolkit;

internal sealed record HardwareMonitorMetric(
    string Label,
    string Value);

internal class HardwareMonitorViewModel : ToolkitViewModelBase
{
    private ToolkitRuntimeSnapshot _snapshot;
    private static readonly PropertyInfo[] DisplayProperties = typeof(HardwareMonitorViewModel)
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(property => property.DeclaringType == typeof(HardwareMonitorViewModel) &&
            property.CanRead && property.GetIndexParameters().Length == 0).ToArray();
    private readonly object?[] _displayValues = new object?[DisplayProperties.Length];

    public HardwareMonitorViewModel(ToolkitRuntimeService runtime)
        : base(runtime)
    {
        _snapshot = runtime.Snapshot;
    }

    protected ToolkitRuntimeSnapshot Snapshot => _snapshot;

    public string CpuModel => Model(_snapshot.Temperatures?.CpuName);
    public string CpuUtilization => Percent(_snapshot.Temperatures?.CpuLoadPercent);
    public string CpuAverageFrequency => Frequency(_snapshot.Temperatures?.CpuAverageClockMhz);
    public string CpuPerformanceCoreAverageFrequency => Frequency(
        _snapshot.Temperatures?.CpuPerformanceCoreAverageClockMhz);
    public string CpuEfficiencyCoreAverageFrequency => Frequency(
        _snapshot.Temperatures?.CpuEfficiencyCoreAverageClockMhz);
    public string CpuLpeAverageFrequency => Frequency(_snapshot.Temperatures?.CpuLpeAverageClockMhz);
    public bool CpuLpeAverageFrequencyVisible => HasHybridCoreFrequencies && _snapshot.Temperatures?.CpuLpeAverageClockMhz.HasValue == true &&
        Show(OverviewCardIds.Cpu, "lpe-average-frequency");
    public string CpuMaximumFrequency => Frequency(_snapshot.Temperatures?.CpuMaximumClockMhz);
    public bool CpuAverageFrequencyVisible =>
        Show(OverviewCardIds.Cpu, "average-frequency");
    public bool CpuPerformanceCoreAverageFrequencyVisible =>
        HasHybridCoreFrequencies &&
        Show(OverviewCardIds.Cpu, "performance-core-average-frequency");
    public bool CpuEfficiencyCoreAverageFrequencyVisible =>
        HasHybridCoreFrequencies &&
        Show(OverviewCardIds.Cpu, "efficiency-core-average-frequency");
    public string CpuTemperature => Temperature(_snapshot.Temperatures?.CpuTempC);
    public string CpuPower => Power(_snapshot.Temperatures?.CpuPowerW);

    public string GpuModel => Model(_snapshot.Temperatures?.GpuName);
    public bool DedicatedGpuMetricsVisible => _snapshot.ShowDiscreteGpuControls &&
        !HardwareAccelerationManager.IsIntegratedAdapter(_snapshot.Temperatures?.GpuName ?? "");
    public bool GpuCoreTemperatureVisible => DedicatedGpuMetricsVisible ||
        _snapshot.Temperatures?.GpuTempC is not null || HasOverride(nameof(GpuCoreTemperature));
    public string GpuUtilization => Percent(_snapshot.Temperatures?.GpuLoadPercent);
    public string GpuMemoryUtilization => Percent(_snapshot.Temperatures?.GpuMemoryLoadPercent);
    public string GpuCoreFrequency => Frequency(_snapshot.Temperatures?.GpuCoreClockMhz);
    public string GpuMemoryFrequency => Frequency(_snapshot.Temperatures?.GpuMemoryClockMhz);
    public string GpuCoreTemperature => Temperature(_snapshot.Temperatures?.GpuTempC);
    public string GpuHotSpotTemperature => Temperature(_snapshot.Temperatures?.GpuHotSpotTempC);
    public string GpuMemoryTemperature => FormatGpuMemoryTemperatures(_snapshot.Temperatures);
    public string GpuPower => Power(_snapshot.Temperatures?.GpuPowerW);

    public string BatteryState => _snapshot.Battery is not { } battery
        ? "--"
        : battery.IsAcConnected
            ? Runtime.L("交流电", "AC power")
            : Runtime.L("放电中", "Discharging");
    public string BatteryCharge => _snapshot.Battery is { FullChargeCapacityWh: > 0 } battery
        ? $"{Math.Clamp(battery.CurrentCapacityWh * 100 / battery.FullChargeCapacityWh, 0, 100):0}%"
        : "--";
    public string BatteryCapacity => _snapshot.Battery is { } battery
        ? $"{battery.CurrentCapacityWh:0.00} Wh"
        : "--";
    public string BatteryHealth => _snapshot.Battery is { } battery
        ? $"{battery.HealthPercent:0.00}%"
        : "--";
    public string BatteryPower => _snapshot.Battery is { } battery
        ? $"{battery.ChargeDischargePowerW:+0.0;-0.0;0.0} W"
        : "--";
    public string BatteryTemperature => Temperature(_snapshot.Battery?.TemperatureC);

    public string PhysicalMemory => MemoryPair(
        _snapshot.Temperatures?.PhysicalMemoryUsedGb,
        _snapshot.Temperatures?.PhysicalMemoryTotalGb);
    public string VirtualMemory => MemoryPair(
        _snapshot.Temperatures?.VirtualMemoryUsedGb,
        _snapshot.Temperatures?.VirtualMemoryTotalGb);
    public string MemorySlot1Temperature => MemorySlotTemperature(0);
    public string MemorySlot2Temperature => MemorySlotTemperature(1);
    public bool MemorySlot1TemperatureVisible => _snapshot.Temperatures?.MemorySlotTemperature(0) is not null ||
        HasOverride(nameof(MemorySlot1Temperature));
    public bool MemorySlot2TemperatureVisible => _snapshot.Temperatures?.MemorySlotTemperature(1) is not null ||
        HasOverride(nameof(MemorySlot2Temperature));
    private bool HasMemoryTemperature => _snapshot.Temperatures?.MemorySlotTemperaturesC.Any(value => value.HasValue) == true;
    private bool HasOverride(string property) => PluginSensorBinding.Format(Runtime.Plugins, property, "") != "";
    public string MemoryUtilization => MemoryUtilizationValue(
        _snapshot.Temperatures?.PhysicalMemoryUsedGb,
        _snapshot.Temperatures?.PhysicalMemoryTotalGb);
    public string MemoryAverageTemperature => Temperature(_snapshot.Temperatures?.MemorySlotTemperaturesC.Average());
    public IReadOnlyList<HardwareMonitorMetric> StorageMetrics =>
        BuildStorageMetrics(_snapshot.Temperatures);
    public IReadOnlyList<HardwareMonitorMetric> StorageTemperatureMetrics =>
        BuildStorageMetrics(_snapshot.Temperatures, includeHealth: false);
    public IReadOnlyList<HardwareMonitorMetric> StorageHealthMetrics =>
        BuildStorageMetrics(_snapshot.Temperatures, includeTemperatures: false);

    public string Fan1Speed => FanSpeed(_snapshot.Fans?.Fan1Rpm);
    public string Fan2Speed => FanSpeed(_snapshot.Fans?.Fan2Rpm);
    public string Fan1Target => FanTarget(1);
    public string Fan2Target => FanTarget(2);

    public string CompactCpu => CompactValues(
        (Show(OverviewCardIds.Cpu, "temperature"), PluginSensorBinding.Format(Runtime.Plugins, nameof(CpuTemperature), CpuTemperature)),
        (Show(OverviewCardIds.Cpu, "power"), PluginSensorBinding.Format(Runtime.Plugins, nameof(CpuPower), CpuPower)));
    public string CompactGpu => CompactValues(
        (GpuCoreTemperatureVisible && Show(OverviewCardIds.Gpu, "core-temperature"), PluginSensorBinding.Format(Runtime.Plugins, nameof(GpuCoreTemperature), GpuCoreTemperature)),
        (Show(OverviewCardIds.Gpu, "power"), PluginSensorBinding.Format(Runtime.Plugins, nameof(GpuPower), GpuPower)));
    public string CompactGpuDetail => CompactValues([
        (GpuCoreTemperatureVisible && Show(OverviewCardIds.Gpu, "core-temperature"), Runtime.L("温度", "Temperature")),
        (Show(OverviewCardIds.Gpu, "power"), Runtime.L("功耗", "Power"))], " / ");
    public bool CompactGpuVisible => GpuCoreTemperatureVisible && Show(OverviewCardIds.Gpu, "core-temperature") ||
        Show(OverviewCardIds.Gpu, "power");
    public string CompactBattery => CompactValues(
        (Show(OverviewCardIds.Battery, "charge"), BatteryCharge),
        (Show(OverviewCardIds.Battery, "capacity"), BatteryCapacity),
        (Show(OverviewCardIds.Battery, "health"), BatteryHealth),
        (Show(OverviewCardIds.Battery, "power"),
            PluginSensorBinding.Format(Runtime.Plugins, nameof(BatteryPower), BatteryPower)));
    public string CompactMemory => CompactValues(
        (Show(OverviewCardIds.MemoryStorage, "utilization"), MemoryUtilization),
        (HasMemoryTemperature && Show(OverviewCardIds.MemoryStorage, "average-temperature"), MemoryAverageTemperature));
    public string CompactMemoryDetail => CompactValues([
        (Show(OverviewCardIds.MemoryStorage, "utilization"), Runtime.L("利用率", "Utilization")),
        (HasMemoryTemperature && Show(OverviewCardIds.MemoryStorage, "average-temperature"), Runtime.L("温度", "Temperature"))], " / ");
    public bool CompactMemoryVisible => Show(OverviewCardIds.MemoryStorage, "utilization") ||
        HasMemoryTemperature && Show(OverviewCardIds.MemoryStorage, "average-temperature");
    public string CompactFans
    {
        get
        {
            var first = Show(OverviewCardIds.Fans, "fan1-speed")
                ? _snapshot.Fans?.Fan1Rpm
                : null;
            var second = Show(OverviewCardIds.Fans, "fan2-speed")
                         && DeviceModelDetector.HasSecondFan()
                ? _snapshot.Fans?.Fan2Rpm
                : null;
            if (Runtime.Plugins.Sensors.Any(s => s.Replaces is "toolkit.sensor.fan1Rpm" or "toolkit.sensor.fan2Rpm"))
            {
                var left = Show(OverviewCardIds.Fans, "fan1-speed") ? PluginSensorBinding.Format(Runtime.Plugins, nameof(Fan1Speed), Fan1Speed) : null;
                var right = Show(OverviewCardIds.Fans, "fan2-speed") && DeviceModelDetector.HasSecondFan() ? PluginSensorBinding.Format(Runtime.Plugins, nameof(Fan2Speed), Fan2Speed) : null;
                return left is null ? right ?? "--" : right is null ? left : WithoutRpmSuffix(left) + " / " + right;
            }
            return RpmPair(first, second);
        }
    }
    public string CompactFanTargets
    {
        get
        {
            var firstVisible = Show(OverviewCardIds.Fans, "fan1-target");
            var secondVisible = Show(OverviewCardIds.Fans, "fan2-target");
            if (!DeviceModelDetector.HasSecondFan())
                secondVisible = false;
            if (firstVisible && secondVisible)
                return $"{WithoutRpmSuffix(Fan1Target)} / {Fan2Target}";
            if (firstVisible)
                return Fan1Target;
            if (secondVisible)
                return Fan2Target;
            return "--";
        }
    }
    public string CompactVramAndHotSpot => CompactValues(
        [
            (Show(OverviewCardIds.Gpu, "vram-temperature"),
                Temperature(_snapshot.Temperatures?.VramTempC)),
            (Show(OverviewCardIds.Gpu, "hotspot-temperature"),
                GpuHotSpotTemperature)
        ],
        " / ");

    public string PowerCpuPl1 => PowerValue(PowerSetting.CpuPl1, value => value.CpuPl1);
    public string PowerCpuPl2 => PowerValue(PowerSetting.CpuPl2,
        value => value.CpuPl2,
        Runtime.BetaCpuPowerKind == BetaCpuPowerKind.AmdPbo ? "A" : "W");
    public string PowerCpuTemperature => PowerValue(PowerSetting.CpuTemperatureLimit, value => value.CpuTemperatureLimit, "°C");
    public string PowerTurboTime => PowerValue(PowerSetting.CpuTurboTimeLimit,
        value => value.CpuTurboTimeLimit,
        Runtime.BetaCpuPowerKind switch
        {
            BetaCpuPowerKind.AmdPbo => "A",
            BetaCpuPowerKind.AmdApu => "W",
            _ => "s"
        });
    public string PowerGpuBoost => PowerValue(PowerSetting.GpuPowerBoost, value => value.GpuPowerBoost);
    public string PowerGpuTgp => PowerValue(PowerSetting.GpuConfigurableTgp, value => value.GpuConfigurableTgp);
    public string PowerGpuTemperature => PowerValue(PowerSetting.GpuTemperatureLimit, value => value.GpuTemperatureLimit, "°C");
    public string PowerGpuToCpu => PowerValue(PowerSetting.GpuToCpuDynamicBoost, value => value.GpuToCpuDynamicBoost);
    public string PowerAtpp => _snapshot.PowerSettings is { } power &&
                               power.IsAvailable(PowerSetting.Atpp) &&
                               power.Atpp.HasValue
        ? $"{power.Atpp.Value} W"
        : "--";
    public string PowerNvTargetTpp => NvPcfPowerValue(
        PowerSetting.NvPcfAcTargetTppLimit,
        value => value.NvPcfAcTargetTppLimit);
    public string PowerNvDefaultGpu => NvPcfPowerValue(
        PowerSetting.NvPcfAcDefaultGpuLimit,
        value => value.NvPcfAcDefaultGpuLimit);
    public string PowerNvMinGpu => NvPcfPowerValue(
        PowerSetting.NvPcfAcMinGpuLimit,
        value => value.NvPcfAcMinGpuLimit);
    public string PowerNvMaxGpu => NvPcfPowerValue(
        PowerSetting.NvPcfAcMaxGpuLimit,
        value => value.NvPcfAcMaxGpuLimit);
    public string PowerNvGpuTemperature => NvPcfPowerValue(
        PowerSetting.NvApiGpuTemperatureLimit,
        value => value.NvApiGpuTemperatureLimit,
        "°C");
    public string PowerNvDynamicBoost => _snapshot.PowerSettings is { } power &&
                                         power.IsAvailable(PowerSetting.NvPcfDynamicBoost) &&
                                         power.NvPcfDynamicBoostEnabled.HasValue
        ? power.NvPcfDynamicBoostEnabled.Value
            ? Runtime.L("开启", "On")
            : Runtime.L("关闭", "Off")
        : "--";

    public bool PowerCpuPl1Visible => PowerVisible(PowerSetting.CpuPl1, "cpu-pl1");
    public bool PowerCpuPl2Visible => PowerVisible(PowerSetting.CpuPl2, "cpu-pl2");
    public bool PowerCpuTemperatureVisible => PowerVisible(PowerSetting.CpuTemperatureLimit, "cpu-temperature");
    public bool PowerTurboTimeVisible => PowerVisible(PowerSetting.CpuTurboTimeLimit, "turbo-time");
    public bool PowerGpuBoostVisible => PowerVisible(PowerSetting.GpuPowerBoost, "gpu-boost");
    public bool PowerGpuTgpVisible => PowerVisible(PowerSetting.GpuConfigurableTgp, "gpu-tgp");
    public bool PowerGpuTemperatureVisible => PowerVisible(PowerSetting.GpuTemperatureLimit, "gpu-temperature");
    public bool PowerGpuToCpuVisible => PowerVisible(PowerSetting.GpuToCpuDynamicBoost, "gpu-to-cpu");
    public bool PowerAtppVisible => PowerVisible(PowerSetting.Atpp, "atpp") &&
                                    _snapshot.PowerSettings?.Atpp.HasValue == true;
    public bool PowerNvTargetTppVisible => PowerVisible(
        PowerSetting.NvPcfAcTargetTppLimit, "nv-target-tpp");
    public bool PowerNvDefaultGpuVisible => PowerVisible(
        PowerSetting.NvPcfAcDefaultGpuLimit, "nv-default-gpu");
    public bool PowerNvMinGpuVisible => PowerVisible(
        PowerSetting.NvPcfAcMinGpuLimit, "nv-min-gpu");
    public bool PowerNvMaxGpuVisible => PowerVisible(
        PowerSetting.NvPcfAcMaxGpuLimit, "nv-max-gpu");
    public bool PowerNvGpuTemperatureVisible => PowerVisible(
        PowerSetting.NvApiGpuTemperatureLimit, "nv-gpu-temperature");
    public bool PowerNvDynamicBoostVisible => PowerVisible(
        PowerSetting.NvPcfDynamicBoost, "nv-dynamic-boost");

    public string WarrantyStatus => _snapshot.Warranty?.State switch
    {
        WarrantyState.InWarranty => Runtime.L("在保", "Covered"),
        WarrantyState.Expired => Runtime.L("已过保", "Expired"),
        WarrantyState.NotStarted => Runtime.L("尚未开始", "Not started"),
        _ => Runtime.L("暂无信息", "Unavailable")
    };
    public string WarrantyStart => WarrantyDate(_snapshot.Warranty?.StartDate);
    public string WarrantyEnd => WarrantyDate(_snapshot.Warranty?.EndDate);
    public string WarrantyRemainingDays => _snapshot.Warranty is
        {
            State: WarrantyState.InWarranty,
            EndDate: { } endDate
        }
            ? $"{Math.Max(0, endDate.DayNumber - DateOnly.FromDateTime(DateTime.Now).DayNumber)} {Runtime.L("天", "days")}"
            : "--";
    public bool WarrantyRemainingDaysVisible =>
        Show(OverviewCardIds.Warranty, "remaining-days") &&
        _snapshot.Warranty is
        {
            State: WarrantyState.InWarranty,
            EndDate: not null
        };
    public string WarrantyProgress => _snapshot.Warranty is { State: not WarrantyState.Unavailable } warranty
        ? $"{warranty.ProgressPercentage}%"
        : "--";
    public string CompactWarranty
    {
        get
        {
            var statusVisible = Show(OverviewCardIds.Warranty, "status");
            var remainingVisible = Show(OverviewCardIds.Warranty, "remaining-days") &&
                                   _snapshot.Warranty?.State == WarrantyState.InWarranty;
            var status = _snapshot.Warranty?.State switch
            {
                WarrantyState.InWarranty => Runtime.L("在保", "Covered"),
                WarrantyState.Expired => Runtime.L("过保", "Expired"),
                WarrantyState.NotStarted => Runtime.L("尚未开始", "Not started"),
                _ => Runtime.L("暂无信息", "Unavailable")
            };
            return CompactValues(
                (statusVisible, status),
                (remainingVisible, WarrantyRemainingDays));
        }
    }

    public virtual void Update(ToolkitRuntimeSnapshot snapshot)
    {
        _snapshot = snapshot;
        for (var index = 0; index < DisplayProperties.Length; index++)
        {
            var property = DisplayProperties[index];
            var value = property.GetValue(this);
            var previous = _displayValues[index];
            if (Equals(previous, value) ||
                previous is IReadOnlyList<HardwareMonitorMetric> oldMetrics &&
                value is IReadOnlyList<HardwareMonitorMetric> newMetrics &&
                oldMetrics.SequenceEqual(newMetrics))
                continue;
            _displayValues[index] = value;
            Notify(property.Name);
        }
    }

    private bool Show(string cardId, string itemId) =>
        OverviewLayoutDefaults.IsItemEnabled(
            Runtime.Settings.OverviewLayout,
            cardId,
            itemId);

    private bool HasHybridCoreFrequencies =>
        _snapshot.Temperatures?.CpuPerformanceCoreAverageClockMhz.HasValue ==
            true &&
        _snapshot.Temperatures?.CpuEfficiencyCoreAverageClockMhz.HasValue ==
            true;

    private static string CompactValues(
        params (bool Visible, string Value)[] values) =>
        CompactValues(values, " · ");

    private static string CompactValues(
        IEnumerable<(bool Visible, string Value)> values,
        string separator)
    {
        var visible = values
            .Where(value => value.Visible)
            .Select(value => value.Value)
            .ToArray();
        return visible.Length == 0
            ? "--"
            : string.Join(separator, visible);
    }

    private static string RpmPair(int? first, int? second)
    {
        if (!first.HasValue && !second.HasValue)
            return "--";
        if (first.HasValue && second.HasValue)
            return $"{first.Value} / {second.Value} RPM";
        return $"{first ?? second} RPM";
    }

    private static string WithoutRpmSuffix(string value) =>
        value.EndsWith(" RPM", StringComparison.Ordinal)
            ? value[..^4]
            : value;

    private string FanTarget(int fan)
    {
        if (_snapshot.FullSpeed)
            return "MAX";
        if (!_snapshot.FanControlRunning)
            return Runtime.L("固件自动", "Firmware automatic");
        if (_snapshot.FanTarget is not { } target)
            return "--";
        var rpm = fan == 1 ? target.Fan1Rpm : target.Fan2Rpm;
        if (rpm == 0 &&
            Runtime.FanControlSemantics.ZeroRpmBehavior ==
            FanTargetZeroBehavior.ReleaseFanToFirmwareControl)
        {
            return Runtime.L("固件自动", "Firmware automatic");
        }
        return $"{rpm} RPM";
    }

    private string PowerValue(
        PowerSetting setting,
        Func<PowerSettingsState, int> value,
        string unit = "W") =>
        _snapshot.PowerSettings is { } power && power.IsAvailable(setting)
            ? $"{value(power)} {unit}"
            : "--";

    private string NvPcfPowerValue(
        PowerSetting setting,
        Func<PowerSettingsState, int?> value,
        string unit = "W") =>
        _snapshot.PowerSettings is { } power &&
        power.IsAvailable(setting) &&
        value(power) is { } watts
            ? $"{watts} {unit}"
            : "--";

    private bool PowerVisible(PowerSetting setting, string itemId) =>
        _snapshot.ShowPowerSetting(setting) &&
        OverviewLayoutDefaults.IsItemEnabled(
            Runtime.Settings.OverviewLayout,
            OverviewCardIds.Power,
            itemId) &&
        _snapshot.PowerSettings?.IsAvailable(setting) == true;

    private static string WarrantyDate(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "--";

    private string MemorySlotTemperature(int index)
    {
        return _snapshot.Temperatures?.MemorySlotTemperature(index) is { } value
            ? Temperature(value)
            : "-";
    }

    private static string MemoryUtilizationValue(double? used, double? total) =>
        used.HasValue && total is > 0
            ? $"{Math.Clamp(used.Value * 100 / total.Value, 0, 100):0.0}%"
            : "--";

    private IReadOnlyList<HardwareMonitorMetric> BuildStorageMetrics(
        TemperatureSnapshot? temperatures,
        bool includeTemperatures = true,
        bool includeHealth = true)
    {
        if (temperatures?.StorageDevices is not { Count: > 0 } storage)
            return [];

        var result = new List<HardwareMonitorMetric>(storage.Count * 2);
        for (var index = 0; index < storage.Count; index++)
        {
            var device = storage[index];
            var number = index + 1;
            // 保留硬盘原有的多个温度值，最多显示前三个。
            var temperature = device.TemperaturesC.Count > 0
                ? string.Join(
                    "/",
                    device.TemperaturesC
                        .Take(3)
                        .Select(value => value.ToString(
                            "0.0",
                            CultureInfo.InvariantCulture))) + " °C"
                : "--";
            var life = device.LifePercent.HasValue
                ? $"{device.LifePercent.Value:0.0}%"
                : "--";

            if (includeTemperatures)
                result.Add(new HardwareMonitorMetric(
                    Runtime.IsChinese
                        ? $"硬盘{number} {device.Name}"
                        : $"Disk {number} {device.Name}",
                    temperature));
            if (includeHealth)
                result.Add(new HardwareMonitorMetric(
                    Runtime.IsChinese
                        ? $"硬盘{number}健康度"
                        : $"Disk {number} health",
                    life));
        }
        return result;
    }

    private static string FormatGpuMemoryTemperatures(
        TemperatureSnapshot? temperatures)
    {
        if (temperatures?.VramChipTemperaturesC is { Count: > 0 } chips)
        {
            return string.Join("/", chips.Select(value =>
                value.ToString("0.#", CultureInfo.InvariantCulture))) + " °C";
        }
        return Temperature(temperatures?.VramTempC);
    }

    private static string Model(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "--" : value;

    private static string Percent(double? value) =>
        value.HasValue ? $"{value.Value:0.0}%" : "--";

    private static string Frequency(double? value) =>
        value.HasValue ? $"{value.Value:0} MHz" : "--";

    private static string Temperature(double? value) =>
        value.HasValue ? $"{value.Value:0.0} °C" : "--";

    private static string Power(double? value) =>
        value.HasValue ? $"{value.Value:0.0} W" : "--";

    private static string FanSpeed(int? value) =>
        value.HasValue ? $"{value.Value} RPM" : "--";

    private static string MemoryPair(double? used, double? total) =>
        used.HasValue && total.HasValue
            ? $"{used.Value:0.0} / {total.Value:0.0} GB"
            : "--";
}
