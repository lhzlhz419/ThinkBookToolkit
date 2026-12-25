# ThinkBook Toolkit

## 免责声明

ThinkBook Toolkit 是独立开发的实验性项目，与联想公司无关，不是联想官方项目，也未获得联想的认可、支持或赞助。

本软件会读取并写入硬件和固件设置。不正确或不兼容的设置可能影响散热、性能、稳定性、硬件寿命、保修状态或数据安全。使用者须自行判断并承担全部风险和后果。如果您不了解或不接受这些风险，请勿安装或使用本软件。

去售后前，请把 ThinkBook Toolkit 软件卸载或者拔掉安装该软件的硬盘，避免不必要的麻烦。每个软件版本首次启动时，必须在程序内手动输入风险确认文字后才能继续使用。

**所有功能仅在 ThinkBook 16p G6 IAX、BIOS R2CN57WW 上进行过测试。不保证任何功能在其它机型或 BIOS 版本上可用或安全。功能检测只决定界面显示哪些项目，不代表兼容性或安全性已经得到验证。**

[English](README.md)

[更新日志](CHANGELOG.md)

## 项目简介

ThinkBook Toolkit 是面向部分 Lenovo ThinkBook 设备的 Windows 原生控制中心。软件使用 WPF 构建，常用调控都在同一个主窗口中完成，并优先加载概览，再逐步检测其它功能。软件可以独立运行，不依赖 ThinkBook Fan Control。

右键单击 Toolkit 托盘图标即可切换联想性能模式，并分别设置电池供电和插电时的默认模式。启用**托盘显示性能模式**后，图标会显示当前模式。按 Fn+Q 切换时，图标和已打开的菜单会同步更新。

目前包括以下功能：

- 性能模式、GPU 工作模式、温度与功耗监控、风扇控制；
- 固定转速、CPU/GPU 风扇曲线、可增减点并带迟滞阈值的高级曲线、配置方案、带包含/排除名单的游戏检测和风扇拉满；
- 充电模式、隔夜充电、持续 USB 供电、开盖启动和完整电池信息；
- 固定/动态屏幕刷新率、护眼、色彩模式、Dolby、扬声器/麦克风降噪、键盘、功能键、OSD 和触摸板设置；
- 设备、固件、存储和联想保修信息；
- 功耗参数查看、受支持设备上的参数调整，以及按参数独立启用的功耗锁定；
- 直接读取 Lenovo 公共目录，独立扫描并安装适用于当前设备的驱动、固件与 BIOS 更新；此功能不依赖 Lenovo System Update DLL；
- BIOS 启动操作、开机 Logo 更换，以及由 BIOS 实际能力决定是否显示的 I/O 与虚拟化开关；
- 可按任意顺序组合设备控制、应用启动、键盘宏和延迟的自动化，支持电源/游戏事件触发，以及 Fn 快捷键单击、双击绑定和按键发现；发现到的任意 WMI/驱动按键均可加入自定义列表；
- 可录制、逐项编辑并绑定普通按键的键盘宏；宏录制内容包括按键、按下/释放状态和事件间隔；
- 可审核启用的插件，扩展页面、设置、传感器、概览读数或风扇后端；
- 深浅色主题、中英文、托盘控制和开机自启。

不可用的功能不会出现在对应调控页面中；设置页可以查看完整的功能可用性汇总。

## 运行要求与安全提示

Windows 10 上优先扫描该机型的 Windows 10 驱动目录。联想未提供目录或目录为空时，页面会列出 Windows 11 目录的包并提示兼容性。此类包须逐项确认安装，不计入“安装所有更新”。

- Windows 11 x64，并以管理员权限运行；
- 设备对应功能所需的联想驱动和服务；
- 在已测试设备上，LibreHardwareMonitor 读取 CPU 温度需要系统已安装并能够使用 [PawnIO](https://pawnio.eu/)。PawnIO 是系统级组件，不随 Toolkit 或外置依赖目录提供；
- Intel MMIO 功耗墙 Beta 还需要在程序目录提供 `IntelMSR.bin`、`IntelMCHBAR.bin` 和 `InpOutx64.dll`；AMD 功耗墙 Beta 通过独立 GPL Helper 使用 ZenStates-Core，并同样要求 PawnIO；
- 使用自定义风扇控制时，应持续观察温度；
- 使用可替换风扇后端前，应先确认能够可靠恢复固件自动控制。

切换 GPU 模式或执行部分固件操作可能需要重启。正常退出以及执行会重启计算机的操作前，软件会先尝试恢复固件自动风扇控制。

## 插件与本机集成

内置的本机 HTTP 联动接口已移除；Toolkit 不再打开数据共享端口。需要读取传感器或请求受支持的控制操作时，可导入并审核可信插件，通过 `sensors.read`、`data.read` 和 `host.control` 权限调用插件 API。导入的插件默认停用；普通插件逻辑使用独立工作进程，授权的 WPF 页面和风扇后端会在 Toolkit 进程中运行。插件不是恶意代码沙箱，只启用审阅过的代码。旧版联动设置会被忽略。导入、权限和安全边界见[插件系统说明](docs/plugin-system.md)。

## 可替换风扇后端

Toolkit 会从程序目录加载 `ThinkBookToolkit.FanBackend.dll`。本仓库只包含 WMI 实现；替换这一个文件即可改变风扇监控与控制方式。Toolkit 不会根据设备型号选择或拒绝某个后端。

替换用的程序集需要面向兼容的 .NET Windows 运行时，引用 `ThinkBookToolkit.FanBackend.Contracts.dll`，并提供一个具有无参构造函数、公开且非抽象的 `IFanBackend` 实现。后端必须声明：

- 通过 `ApiVersion` 声明风扇后端 API 版本 `1.1`；
- 用于识别的 `Name` 和 `Transport`；
- 可选的本地化启动提示；不需要提示时返回 `null`；
- 是否支持在睡眠前释放风扇控制并在唤醒后恢复；
- 普通读取和普通写入的最小间隔（同时写入两个风扇视为一个批次；风扇拉满和恢复自动不受该间隔约束）；
- 目标转速为 `0` 时，是把对应风扇交还固件，还是在保持手动控制的同时关闭风扇；
- 恢复固件自动控制的方式；
- 开启和关闭风扇拉满的方式；
- 风扇状态/范围读取、双风扇目标写入、恢复自动和风扇拉满操作。

最小声明示例：

```csharp
using System;
using System.Collections.Generic;
using ThinkBookToolkit.FanBackend;

public sealed class ExampleFanBackend : IFanBackend
{
    public Version ApiVersion => FanBackendContract.CurrentVersion;
    public string Name => "Example fan backend";
    public string Transport => "Vendor WMI";
    public FanBackendStartupNotice? StartupNotice => null;
    public bool SupportsDisableControlOnSleep => false;
    public TimeSpan MinimumReadInterval => TimeSpan.FromSeconds(0.5);
    public TimeSpan MinimumWriteInterval => TimeSpan.FromSeconds(6);

    public FanBackendControlSemantics ControlSemantics { get; } = new(
        FanTargetZeroBehavior.ReleaseFanToFirmwareControl,
        FanAutomaticControlRestoreMechanism.WriteZeroToBothTargets,
        "Write zero to both fan targets",
        new(
            FanFullSpeedControlMechanism.FeatureToggle,
            "Enable the vendor full-speed feature",
            "Disable the vendor full-speed feature"));

    public FanBackendSnapshot ReadSnapshot() =>
        throw new NotImplementedException("Add hardware-specific telemetry here.");

    public void Apply(int fan1Rpm, int fan2Rpm) =>
        throw new NotImplementedException("Write both targets as one batch here.");

    public void RestoreAuto() =>
        throw new NotImplementedException("Add the declared restore operation here.");

    public void SetFullSpeed(bool enabled) =>
        throw new NotImplementedException("Add full-speed enable and disable here.");
}
```

需要启动提示的后端可以按语言代码声明标题和正文，并提供回退文本：

```csharp
private static readonly FanBackendStartupNoticeText EnglishNotice = new(
    "Fan backend notice",
    "Important information supplied by this backend.");

public FanBackendStartupNotice? StartupNotice { get; } = new(
    new Dictionary<string, FanBackendStartupNoticeText>(
        StringComparer.OrdinalIgnoreCase)
    {
        ["zh-CN"] = new("风扇后端提示", "由此后端提供的重要信息。"),
        ["en-US"] = EnglishNotice
    },
    EnglishNotice);
```

Toolkit 会根据当前界面语言选择文本。用户可以只确认，也可以选择“确定并不再显示”；
后者仅对当前 DLL 内容有效。替换风扇后端后，即使文件名相同，Toolkit 也会重新记录是否隐藏提示。

这些声明必须准确描述实际实现。Toolkit 不会假定 `0 RPM` 一定表示恢复自动，也不会假定风扇拉满等同于写入最大转速。

## 构建与测试

安装 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)，然后先在仓库根目录初始化固定版本的 NvAPIWrapper 源码依赖：

```powershell
git submodule update --init --recursive
```

随后运行：

```powershell
.\scripts\build.ps1
```

生成位于 `dist\v0.2.4\ThinkBookToolkit-0.2.4-win-x64-framework-dependent` 的公开、依赖框架版本：

```powershell
.\scripts\build.ps1 -Configuration Release -Publish
```

生成在线安装包（需要安装 [Inno Setup 6](https://jrsoftware.org/isdl.php)）：

```powershell
.\scripts\build.ps1 -Configuration Release -Installer
```

输出文件为 `dist\v0.2.4\ThinkBookToolkit-0.2.4-Setup.exe`。安装位置默认为
`Program Files\ThinkBook Toolkit`，可在安装向导中修改。如果所选文件夹非空，安装器会明确提示
其中所有内容将被删除，并且只有确认后才继续；应始终选择 Toolkit 专用文件夹。如果目录中已有
文件版本兼容的风扇后端，安装器会默认保留并允许改用安装包内置后端。如果已有后端的文件版本
不符合当前要求或无法读取，安装器会明确提示该自定义后端将被内置后端替换。完成页默认勾选
启动 Toolkit。安装器会检测 64 位 .NET 9 Desktop Runtime；如果未安装，则下载微软官方
.NET 9.0.18 Desktop Runtime
安装程序、校验固定的 SHA-256 后静默安装。只有确实需要把运行时一并打包的较大便携版本时，
才使用 `-Publish -SelfContained`。

公开发布构建默认排除本地专有联想 DLL。仅为自己的电脑生成包含本地依赖的私用构建时，可增加
`-IncludeLocalProprietaryDependencies`。当前软件版本为 `0.2.4`，可替换风扇后端 API 版本为 `1.1`，配置文件格式版本为 `1.0`。

运行不会写入硬件的 UI 冒烟测试：

```powershell
dotnet run --project .\tests\ThinkBookToolkit.UiSmokeTests\ThinkBookToolkit.UiSmokeTests.csproj -c Release
```

运行无需管理员权限、不会写入硬件的 UI 预览：

```powershell
dotnet run --project .\tests\ThinkBookToolkit.UiPreview\ThinkBookToolkit.UiPreview.csproj -c Release
```

## 可选专有组件

部分显示、声音和固件功能会加载 [Lenovo Vantage](https://apps.microsoft.com/detail/9wzdncrfj4mv) 或 [联想电脑管家](https://guanjia.lenovo.com.cn/) 安装的 DLL 组件。这些专有文件不存放在本仓库中；运行对应功能时，仍可能需要相关的联想软件、服务和驱动。

安装向导提供“自定义联想 DLL 目录”选项，默认不勾选。启用后，目录保存到
`%USERPROFILE%\.thinkbook_toolkit\app_settings.csharp.json` 的
`UseCustomLenovoDllDirectory` 和 `CustomLenovoDllDirectory` 字段。Toolkit 会先检查有效且已启用的
自定义目录，再使用原有回退位置（程序目录；适用时也包括系统中安装的 Vantage 插件目录）。自定义根目录中应包含
`VantageAddins` 和/或 `LenovoPcManager`；安装器只保存目录引用，不会把这些文件复制到安装目录。

未安装 Vantage 时，显示页可以直接使用依赖文件夹中的联想组件。将依赖根目录选为包含
`VantageAddins` 的文件夹，保留 `SmartInteractAddin`、`ThinkSmartSenseAddin` 和
`LenovoDisplayAddin` 各自的版本子目录及其配套文件。查找顺序依次为 Toolkit 设置中的依赖文件夹、
已启用的自定义联想 DLL 目录、程序目录、系统 Vantage 插件目录。只有后端报告能力并读到当前值才显示对应行。
独立 OLED 监控随 Toolkit 运行，离开显示页后仍工作，退出 Toolkit 时结束。智能感知仍依赖设备的
HPD 驱动或服务，视觉感知机型还需能验证联想策略和摄像头权限。

如果需要在本机发布包中加入从您自己的安装环境取得的文件，可把 MSBuild 属性 `ExternalDependenciesRoot` 指向包含 `VantageAddins` 和/或 `LenovoPcManager` 的目录。默认本地路径是仓库旁的 `ThinkBookToolkit.Dependencies`。没有该目录的全新源码副本仍可构建；如果程序也无法从已安装的软件中找到必需组件，对应的可选功能会显示为不可用。

当前本地依赖目录结构如下。版本目录名表示开发时使用的组件版本，不构成兼容性保证。

```text
ThinkBookToolkit.Dependencies/
|-- LibreHardwareMonitorLib.dll        # 0.9.7-pre717 本地参考副本；实际构建使用 NuGet 包
|-- LenovoPcManager/
|   `-- WrapPlugin.dll
`-- VantageAddins/
    |-- LenovoDisplayAddin/
    |   `-- 1.0.1.78/                  # Spectrum OLED 屏幕保护
    |-- ThinkSmartSenseAddin/
    |   `-- 1.0.0.77/                  # Think 平台智能感知
    |-- LenovoProductivitySystemAddin/
    |   `-- 1.0.0.138/                 # BIOS 工具、元数据和声明文件
    |-- LenovoSystemUpdateAddin/
    |   `-- 1.0.34.37/                 # 联想官方驱动与固件更新引擎
    |-- MultimediaAddin/
    |   `-- 1.1.4.10/                  # Dolby 支持和原生运行库
    |-- SmartColorAddin/
    |   `-- 1.1.4.22/                  # 色彩插件和 x64 辅助程序
    |-- SmartInteractAddin/
    |   `-- 1.0.8.209/                 # 交互插件、数据和 x64 辅助程序
    `-- SmartNoiseCancelledAddin/
        `-- 1.3.1.77/                  # 音频插件、资源和 x64 辅助程序
```

`VantageAddins` 和 `LenovoPcManager` 中是专有厂商组件，因此有意存放在仓库外，不受 Toolkit 许可证覆盖，也不应在未经相应权利人许可的情况下重新分发。每个组件随附的许可证和第三方声明优先适用。PawnIO 需要单独安装，因此不在此目录中。

## 数据与隐私

打开保修信息时，程序会把设备序列号发送给联想的保修服务。结果缓存在 `%USERPROFILE%\.thinkbook_toolkit\warranty_cache.csharp.json`；缓存只保存序列号的 SHA-256 摘要和保修日期，不保存明文序列号。

## 致谢

- [Lenovo Legion Toolkit（LLT）](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit) 为面向联想设备的专用工具结构和交互设计提供了参考；
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) 提供硬件传感器访问；
- [WindowsDisplayAPI](https://github.com/LenovoLegionToolkit-Team/WindowsDisplayAPI) 提供 Windows 显示路径与动态刷新率访问；
- [NAudio](https://github.com/naudio/NAudio) 提供接管 Fn 快捷键时所需的 Windows 音频端点状态和麦克风静音控制；
- [PawnIO](https://github.com/namazso/PawnIO) 提供 LibreHardwareMonitor 读取 CPU 温度所需的系统级访问；
- 部分功能会与 [Lenovo Vantage](https://apps.microsoft.com/detail/9wzdncrfj4mv) 和 [联想电脑管家](https://guanjia.lenovo.com.cn/) 的组件协作。

Lenovo、ThinkBook、Vantage 及相关名称的商标权归其各自权利人所有。

## 许可证

除非文件中另有声明，本仓库的原创源代码使用 [Mozilla Public License 2.0](LICENSE) 许可。第三方组件继续遵循各自的许可证，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。MPL-2.0 不授予对与 Toolkit 配合使用的联想软件、商标或其它专有组件的任何权利。
