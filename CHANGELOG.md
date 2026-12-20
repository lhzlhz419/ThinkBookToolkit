# Changelog

All notable changes to ThinkBook Toolkit are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.1.2] - 2026-12-20

### Added

- Added optional NVIDIA P-State locking in the overclock settings. The selector
  lists Dynamic and driver-reported levels, including state-only None options.
- Added pending dGPU ejection status and diagnostics for driver clients, powered
  PCIe siblings, driver-reported blockers and processes associated with recent
  wake requests.
- Added Intelligent Sensing and OLED screen protection on compatible devices.
  Detection also checks the configured dependency folder for Lenovo components.
- Added separate LP E-core frequency readings in Overview, OSD and recordings,
  and support for grouping multiple plugin sensor curves on one chart.
- Added WMI fan control for QLCN XiaoXin Pro 14 models. Both fans default to a
  maximum of 6700 RPM and honor individual overrides.

### Changed

- Cache GPU capabilities and firmware routing to keep BIOS enumeration out of
  regular background polling. Keep live GPU state checks, share adjacent power
  reads and use device notifications for adapter and NVPCF detection.
- Restrict drive health, temperature and partition queries to internal drives.
  Hide unavailable memory temperatures and discrete-only controls on systems
  without a discrete GPU or GPU mode selection.
- Show verified driver and BIOS entries with applicability details on request.
  Windows 10 uses its own catalog first. Windows 11 fallback packages and items
  with unmet prerequisites require individual confirmation.
- Build signed test installers on branch pushes. Tagged releases are validated
  and published through a separate workflow with custom or generated notes.

### Fixed

- Preserved the selected fan strategy during full speed, kept separate Quiet
  Performance fan links and retained CPU power locks when applying edits.
- Fixed narrow-window clipping, scaling across monitors and a hang when
  transparent overlays resized during DPI changes.
- Improved Windows 10 refresh-rate fallback and verification. Added power checks
  and the interactive Lenovo wizard for the verified R2CN61WW BIOS package.
- Corrected LP E-core clock mapping, Blackwell hotspot readings and main
  warranty dates affected by unrelated long-term service plans.

## [1.1.1] - 2026-11-12

### Added

- Added independently configurable light/dark accent and background colors,
  coordinated surface/text colors, Overview header gradients, previews and defaults.
- Added internal-panel resolution, DPI presets and custom account-wide scaling
  alongside refresh-rate settings, with timed confirmation for reversible changes.
- Added Quiet Performance as a selectable mode on compatible BIOS/Dispatcher
  combinations, including BIOS and service-cache confirmation.
- Added restoration of the last confirmed performance mode after sleep/hibernation.
- Expanded automation with built-in device controls, startup/resume/session
  triggers, per-rule enable switches, a serial execution queue, cancellation,
  progress and recent results.
- Added plugin event subscriptions, actions/triggers/conditions for automation,
  sensor threshold conditions, scoped cross-plugin setting writes, command
  receipts, independent scheduling and opt-in transport retries.
- Added plugin update/rollback staging, package/settings backups, dependency
  checks, capability declarations and settings migration. Existing v1 plugins
  remain supported, with new capabilities available through manifest v2.
- Added plugin setting editors, conditional visibility, UI helpers and Overview/
  tray actions. New sensor recordings retain provider and chart metadata.

### Changed

- NVIDIA core and memory offset limits now come from the driver's editable P0
  clock ranges and are checked again before writes. Saved out-of-range values
  are retained for correction. The overclock dialog can refresh driver ranges.
- NVAPI Beta retains the user's enable preference while NVPCF is unavailable
  and resumes after successful probing. An explicit disable cancels recovery.
- First-time risk acknowledgement requires typing the full sentence. Users
  with a previous acceptance can copy/paste when confirming another version.
- Closed combo boxes no longer change selection on mouse-wheel input. Page
  scrolling and scrolling within an expanded list remain available.
- Startup-to-tray initializes without displaying the main window.

### Fixed

- Fixed GPU-worker broken-pipe cleanup preventing reconnection. Driver
  communication has bounded read/write waits and failed writes are not replayed.
- Fixed plugin IPC waiting on the WPF dispatcher and falsely timing out while
  the UI was busy. Startup and request deadlines are separate, with stage details.
- Fixed power-lock handling of partial readback and firmware-clamped values,
  repeated error notifications and missing per-lock failure attribution.
- Enabled WPF pointer input to avoid the legacy PenIMC COM activation failure
  observed after runtime servicing. Guardian now launches a fresh recovery
  process so late recovery does not depend on an old runtime's unloaded files.
- Fixed Quiet Performance requests reporting success while the Dispatcher cache
  disagreed with BIOS, and preserved the meaning of older shutdown-mode records.
- Fixed plugin settings colliding with reserved manager-state filenames,
  stale responses after disable and failed host commands reporting action success.
- Removed raw display device names from normal display status and folded
  automation run history into its own expandable area.

## [1.1.0] - 2026-10-08

### Added

- Added a versioned plugin system with isolated worker processes, reviewed
  permissions, safe ZIP import, declared settings and sensors, overview rows,
  replaceable pages and fan backends, optional custom WPF pages, and attributed
  plugin toasts. Imported plugins start disabled; the sample plugin is built
  separately and is not included in public releases.
- Added per-surface plugin-sensor selection for Overview, OSD and recording,
  plugin setting groups, and optional chart-axis bounds for plugin sensors.
- Added safe plugin uninstall with fingerprint checks, deferred cleanup for
  loaded assemblies, and a guarded Toolkit restart flow.
- Added startup restoration of the last confirmed keyboard-backlight level.

### Changed

- Replaced the built-in localhost HTTP data/control listener with the reviewed
  plugin APIs. Existing HTTP integration settings are ignored and no listener
  is opened by Toolkit.
- Plugin sensor cards, OSD entries, charts, settings and dialogs follow the
  selected theme and language; Overview and history views retain stable layout
  while plugin values change.
- OSD monitor matching now uses validated EDID identity when display paths
  change across GPU/MUX transitions, without guessing between identical panels.
- Sensor recordings use unique file names, queue compression off the UI thread,
  recover closed recordings after an interrupted session, and retain source
  files if compression fails.
- Driver installations now continue when the user navigates away and share a
  process-wide queue. Helper processes have bounded execution times.
- Power locks now preserve the requested target separately from confirmed
  firmware-clamped values, verify hardware readback, and keep unchanged timer
  deadlines stable.

### Fixed

- Fixed plugin setting validation, grouped settings, UI lifecycle cleanup,
  custom sensor placement, chart bounds, toast permissions and duplicate
  suppression, and safe handling of changed or loaded plugin files during
  uninstall.
- Fixed power-lock races when profiles change during hardware reads or writes;
  unconfirmed or unavailable readings no longer become accepted lock values.
- Fixed recording recovery, retention handling for unique recording names,
  numeric chart edge cases, keyboard-backlight confirmation, OSD display
  identity restoration, and driver-install queue state after navigation.

## [1.0.4] - 2026-09-06

### Added

- Added a dedicated non-UIAccess GPU worker executable for isolated NVIDIA
  telemetry, GPU overclock operations and GPU application management.
- Added a Log level setting with `INFO`, `WARN`, `ERROR` and `NONE` options;
  the default is `ERROR`.
- Added a Restart discrete GPU action for supported Hybrid, Hybrid iGPU and
  Hybrid Auto modes.

### Changed

- GPU activity now distinguishes an absent adapter from a powered-off adapter.
  Hybrid GPU monitoring can recover after the adapter returns, while NVAPI
  capability probing is deferred until an active NVIDIA GPU is available.
- NVAPI power settings and independent per-mode locks survive temporary dGPU
  disappearance and are reapplied after recovery. GPU workers restart after
  adapter changes or an explicit GPU restart.
- Public release packaging now publishes and signs the isolated GPU worker and
  rejects proprietary Lenovo dependencies in public packages.

### Fixed

- Fixed GPU worker startup and named-pipe lifecycle so the UIAccess main
  executable is not used as a child process for GPU telemetry.
- Fixed inactive/off/missing dGPU status and restart-button visibility in the
  Performance page.
- Fixed warranty-date extraction from the Lenovo `智询常伴` service entry and
  invalidated older warranty caches with schema version 4.

## [1.0.3] - 2026-09-06

### Added

- Added configurable image, animated GIF and video backgrounds, including
  size modes, scaling, transparency, blur, inversion, base color and playback
  speed. GIF playback uses embedded delays and disposal/logical-screen
  composition; animated-media settings previews show the first frame.
- Added hardware-acceleration preferences: disabled, Windows automatic,
  integrated GPU and discrete GPU when detected, with restart guidance.
- Added a configurable sensor OSD with horizontal/vertical layouts, independent
  refresh, font size, opacity, position locking, edge snapping, multi-monitor
  positioning, sensor selection, colors and warning/critical thresholds.
- Added FPS, 1% Low and frame-interval telemetry, including configured-game
  fallback; separate GPU/VRAM groups, per-device temperatures, committed memory,
  battery capacity and power, and per-fan readings.
- Added sensor recording with configurable sampling, buffered minute batches,
  compact numeric storage, gzip archives and temporary extraction for viewing.
  History charts support time ranges, bounded point counts, averaged sampling,
  hover values and clickable legends. Shutdown finalizes the recording while
  preserving the preference to start a new file on the next launch.
- Added a Sensors and integration navigation page, automation actions for OSD,
  OSD position locking and sensor recording, and optional loopback HTTP control
  of performance mode, fan strategy and full fan speed alongside data sharing.
- Added an opt-in automatic GPU-overclock switch for subsequent launches,
  independent of saved overclock values; the default is disabled.
- Added P-core/E-core average-frequency readings and battery capacity in the
  Overview, OSD and recording; battery power recording is disabled by default.
- Added self-signed UIAccess release packaging for sensor and Fn-key overlays,
  plus a separate non-UIAccess Guardian service executable.

### Changed

- Warranty summary dates and remaining days now use Lenovo `baseinfo`, while
  the detailed warranty dialog displays valid `detailinfo` entries only.
- Game start/stop automation detection is independent of fixed-RPM game detection.
- Legacy ITS switching uses native LITSSVC service controls with diagnostics and
  compatibility fallback. Legacy Hybrid iGPU switching avoids immediate WMI
  readback and supports deferred confirmation and bounded retries.
- Readable and writable power settings are handled separately; Beta switches
  convert only supported writable WMI values and preserve usable locks.
- Background playback uses bounded buffers and releases media when hidden or
  cleared. Unblurred media uses high-quality scaling; video output is capped
  at a 1280-pixel long edge. Background loading is deferred until initialization.
- Reduced refresh allocations through direct Overview configuration lookups,
  change-only property notifications, cached core classification, shared recent
  sensor samples and lower-frequency static battery queries. The embedded fan
  runtime no longer builds the legacy layout or curve editors.
- Navigation releases departed pages; closed history viewers release samples
  and chart caches. Small histories preserve source samples; larger histories
  interpolate empty averaging buckets only between valid adjacent readings.

### Fixed

- Fixed background visibility through cards and controls, light/dark theme
  inconsistencies, GIF composition, video white frames and video blur handling.
- Fixed sensor OSD lock/unlock handling, unwanted secure-screen visibility,
  multi-monitor dragging, tab clipping, color editors and sensor availability.
- Fixed VRAM utilization reporting and hybrid-core classification overlap.
- Fixed startup-task launching and installer elevation handling for UIAccess.
- Fixed Guardian service startup using the UIAccess main executable; the service
  now runs through its dedicated entry point without UIAccess.
- Fixed device-page asynchronous work accessing a disposed cancellation source
  after navigation, including late Loaded events and repeated disposal.
- Fixed historical-record first display, artificial resampling gaps, battery
  chart bounds and unreleased battery event-log records.

## [1.0.2] - 2026-08-27

### Added

- Added optional NVAPI GPU power control through the pinned LLT
  NvAPIWrapper source dependency. It reads and writes the four NVPCF power
  values together in milliwatts, supports Dynamic Boost and a supported GPU
  thermal limit, keeps independent per-performance-mode locks, and restores
  NVIDIA defaults through the wrapper's reset operation.
- Added Beta CPU power control independent of Lenovo WMI: Intel systems can
  write PL1, PL2 and Turbo Time through verified PawnIO/InpOut MMIO access,
  while AMD systems use ZenStates-Core through an isolated GPL helper for
  PPT/TDC/EDC or STAPM/Fast/Slow and TctlMax.
- Added automatic acquisition and release packaging of the three
  redistributable Intel power-control files required by the MMIO path and the
  AMD helper.
- Added optional loopback-only HTTP JSON data sharing. A configurable local
  port exposes the latest global-refresh snapshot for CPU/GPU temperature and
  power, fan RPM and the current performance mode, using JSON `null` for
  unavailable readings.
- Added independent feature detection and diagnostic logging for NVAPI GPU
  power, Intel MMIO CPU power, AMD ZenStates CPU power and local data sharing.

### Changed

- Older ThinkBook GPU-mode switching now selects the appropriate legacy
  three-mode, G-Sync or advanced-BIOS protocol while retaining the existing
  Hybrid, Hybrid iGPU and Hybrid Auto names. Harmless legacy
  `GetGsyncStatus` failures no longer prevent a supported mode change.
- Legacy ITS systems now use the `LITSSVC` path for Geek-mode switching where
  supported.
- NVAPI and Lenovo-WMI GPU locks are maintained separately. Switching the
  NVAPI option converts only unlocked values, preserves each side's lock
  state, and reapplies mode defaults and locked values in the correct order.
- AMD power readouts and editors now list power/current limits before TctlMax.
  The three NVAPI GPU TGP values occupy separate Overview rows.
- The Fn-key takeover switch and its adjacent actions now share one vertical
  alignment.
- Added pinned NvAPIWrapper and ZenStates-Core submodules, licensing notices,
  and public-release packaging for the separate AMD helper.

### Fixed

- Fixed disabling NVAPI power control getting stuck, reporting an invalid
  power-lock configuration, or leaving a persistent status message. Disabling
  now uses the wrapper's `ResetAll` path and reports completion or failure as
  a transient in-app notification.
- Fixed NVAPI option changes rebuilding or flashing the current page.
- Fixed GPU-mode regressions on newer machines and corrected restart-state
  evaluation when switching away from and back to a pending mode before
  rebooting.
- Fixed the ZenStates option being unavailable on supported AMD systems and
  verified its helper build, capability probe, persistence, write and
  read-back path.
- Fixed release publication conflicts caused by the Toolkit and
  ZenStates-Core license files sharing the same output name.

## [1.0.1] - 2026-08-25

### Added

- Added Lenovo China warranty lookup with normalized entitlement details,
  longest-valid end-date selection, remaining-day display, detailed warranty
  dialog, and schema-versioned local caching.
- Added an explicit single-fan model declaration, initially containing
  ThinkBook 16 G8+ IPH. Its WMI fan backend uses only `0x04030001`, while fan
  readings, targets, limits, fixed-RPM tables, ordinary curves, advanced
  curves, tray text, and Overview adapt to one fan without probing FAN2.
- Added standard-keyboard `PrintScreen` discovery as a distinct Fn event
  source so the physical Fn+F10 screenshot key can be discovered and assigned
  when firmware does not report it through Lenovo WMI or EnergyDrv.

### Changed

- Fn+F10 now consistently opens Windows screen snipping through
  `ms-screenclip:` whether Toolkit is foreground or background. WMI, EnergyDrv,
  and standard-keyboard reports share one custom binding and are deduplicated
  without breaking double-press actions; opening screen snipping no longer
  shows a Toolkit OSD.
- Warranty summaries use the latest valid entitlement end date rather than a
  shorter base entitlement when multiple warranty products are returned.

### Fixed

- Fixed Follow-system dark mode leaving selectors, text fields, buttons, child
  windows, or native title bars in the light theme. Existing controls now stay
  connected to dynamic application styles, and the hidden fan runtime can no
  longer overwrite the visible shell's global theme resources.
- Fixed Fn+F10 doing nothing or taking an immediate full-screen capture while
  Toolkit was foreground, and fixed its built-in/custom action and discovery
  behavior differing between foreground and background.
- Fixed dual-fan assumptions causing invalid FAN2 reads, writes, controls, and
  labels on declared single-fan models.

## [1.0.0] - 2026-08-24

### Added

- Added a full Automation page with ordered device-control, application,
  delay, and macro steps; manual execution; AC-power and game-state triggers;
  and configurable Fn-key single- and double-press bindings.
- Added editable keyboard macros with low-level recording, per-event key,
  Down/Up state and delay editing, ordinary-key bindings, serialized playback,
  safe key release, and detailed execution logging.
- Added Fn-key discovery for both Lenovo WMI and EnergyDrv events. Every
  discovered raw key can be added to the custom key list without conflating
  identical values from different event sources.
- Added an independent Lenovo driver, firmware, and BIOS update page. Toolkit
  now reads Lenovo's public machine-type catalog directly, evaluates package
  applicability, verifies hashes and Lenovo signatures, and serializes
  per-package download and installation without Lenovo System Update DLLs.
- Added BIOS I/O and virtualization controls for the settings actually exposed
  by the current firmware, with up to three responsive controls per row.
- Added custom game-detection include and exclude application lists. Exclusions
  override Windows GameConfigStore, explicit inclusions, effective Game Mode,
  and inherited child-process detection.
- Added a bilingual, per-version startup risk acknowledgement. Hardware
  initialization and fan-backend notices do not continue until the exact
  acknowledgement is typed and saved for the current application version.
- Added Dynamic Refresh Rate discovery and switching alongside fixed panel
  refresh rates, with external Windows/Fn+R changes reflected in the Display
  page.
- Added independently enabled NVIDIA overclock parameters and optional core
  and memory clock ranges. Disabled parameters are left untouched.
- Added separate feature monitoring for native full fan speed, keyboard
  macros, automation, driver updates, BIOS I/O controls, Fn takeover, refresh
  rates, GPU management, and GPU overclocking.

### Changed

- Feature detection now records the completion time and result of every probe,
  logs concrete partial/unavailable reasons, avoids opening the hardware stack
  twice, and lets Overview become usable before slower background readings.
- Hardware monitoring now initializes storage and discrete-GPU telemetry in
  the background, handles GPU removal without terminating the application, and
  falls back to integrated-GPU or CPU-only data when appropriate.
- Game detection now combines GameConfigStore entries, effective Windows Game
  Mode, foreground processes, descendant processes, and the custom path lists.
- Automation and macro cards share the same controls, colors, responsive rows,
  editor cards, collapsed-by-default behavior, and unique case-insensitive
  names with generated numeric suffixes.
- Fn-triggered UI updates now refresh visible controls in place instead of
  destroying and recreating pages, eliminating page flashes and preserving
  responsive input.
- Fn double-press handling no longer blocks the driver event queue, and custom
  raw-key bindings retain microphone-event deduplication.
- Native full fan speed is probed independently from ordinary fan control. If
  native full speed is unavailable, Toolkit can default to the configured
  maximum-RPM fallback without hiding ordinary controls.
- The Performance-mode controller now prefers modern
  `LenovoProcessManagement`, but falls back to legacy `LITSSVC` commands on
  older ITS systems; unsupported Geek mode is omitted on the legacy path.
- Driver-update cards now show Lenovo package titles and categories, place
  required updates before current packages, expose independent queued install
  actions, and optionally retain successfully installed packages as current.
- Expanded automation and macro logs with trigger source, queueing, step/event
  progress, elapsed time, failure/cancellation details, and privacy-safe
  redaction of application paths and arguments.

### Fixed

- Fixed fan curves retaining a stale target when GPU temperature is unavailable;
  CPU temperature alone now remains sufficient for curve calculation.
- Fixed external refresh-rate changes not updating the current Display-page
  selection.
- Fixed old Delay enum values being interpreted as Macro steps after macro
  support was introduced. Numeric delays and GUID macro references are now
  migrated in both directions while their numeric identifiers remain stable.
- Fixed duplicate automation and macro names, stale bindings after deletion,
  empty macro editor borders, theme-inconsistent game lists, and mismatched
  automation/macro control sizes.
- Fixed partial power-setting displays reserving empty grid slots and improved
  handling when only a subset of WMI power values is readable.
- Fixed status-refresh actions rebuilding entire pages when Fn keys or
  automations changed an input, display, sound, battery, cooling, or performance
  control.

## [0.2.7] - 2026-08-12

### Added

- Added discrete-GPU lifecycle management for Hybrid Auto and Hybrid iGPU
  modes. Toolkit releases NVIDIA monitoring resources before firmware removes
  the adapter, follows PnP-confirmed disconnect and reconnect events, and shows
  desktop notifications when the discrete GPU changes state.
- Added discrete-GPU status and NVIDIA performance-state reporting to Overview
  and Performance, together with views for GPU-using applications and an
  optional action to close those applications.
- Added NVIDIA GPU overclock controls for core and memory offsets plus an
  optional core-clock range, with explicit safety guidance and reset support.
- Added optional Lenovo Hotkeys takeover for ThinkBook Fn keys, topmost OSD
  notifications, configurable Fn+Q performance-mode order, Fn+R refresh-rate
  cycling, and Toolkit-provided CapsLock and NumLock OSD handling.
- Added laptop-panel refresh-rate selection and a configurable list shared by
  the Display page and Fn+R. The default cycle contains 60 Hz and the highest
  available refresh rate.
- Added disabled, immediate, and delayed Windows startup modes.
- Added the application version to the native title bar and Settings. Manual
  update checking uses the latest stable GitHub Release and exposes a download
  button inline when a newer version is available.

### Changed

- Upgraded LibreHardwareMonitorLib to `0.9.7-pre717` and aligned its sensor
  support dependencies with the versions required by that build.
- Moved NVIDIA telemetry and control into the isolated GPU worker and tightened
  startup and mode-transition coordination so sensor polling no longer keeps
  an eject-capable discrete GPU connected.
- Performance-mode and fan-strategy linkage now waits two seconds after a
  performance-mode switch is confirmed before applying the requested fan
  strategy. Fan-initiated linkage no longer changes the fan strategy when the
  linked performance-mode switch fails.
- Power-limit locks now retain their per-performance-mode values across mode
  changes, and Geek mode is omitted while the computer is running on battery.
- Refined the fan-curve editor layout: profile and name share one row, fan
  selection moved beside the chart, and the independent-fan toggle now uses
  direct rather than inverted wording.
- Settings navigation now uses a short fade-and-slide transition, and update,
  GPU, refresh-rate, and Fn-key capabilities appear in feature monitoring.

### Fixed

- Restored the previously selected fan strategy after a normal restart rather
  than always returning to firmware automatic control.
- Fixed discrete-GPU removal failures caused by active hardware telemetry and
  improved fallback to integrated-GPU readings after the adapter disappears.
- Reduced Fn-key input latency and missed rapid key presses, synchronized mute
  and microphone indicator LEDs, restored Fn+R handling, and restored Lenovo
  Hotkeys whenever Toolkit exits or Windows shuts down.
- Preserved the current performance mode across Windows shutdown and startup
  without changing ordinary manual-exit behavior.
- Hardened microphone endpoint handling against unsupported COM interfaces and
  moved operation results to non-blocking Toolkit notifications.
- Removed the unavailable PCH temperature reading and its unused embedded
  hardware module.

## [0.2.6] - 2026-08-09

### Added

- Added Compact and Detailed Overview modes. Compact mode includes configurable
  CPU, GPU, battery, memory, fan, and warranty cards; Detailed mode retains the
  complete hardware, power-limit, and warranty presentation.
- Added two-way, independently configurable linkage between performance modes
  and fan strategies, including per-mode curve-profile selection and a
  no-switch whitelist.
- Added a demand-start Windows guardian service that monitors the Toolkit
  process, restores firmware automatic fan control after forced termination,
  and then stops itself.

### Changed

- Moved the compact live-status panel to the Cooling page, added combined VRAM
  and hot-spot temperatures, and removed live status from the Performance page.
- Isolated GPU telemetry in a child process so native display-driver failures do
  not terminate the main application; non-NVIDIA telemetry is selected while
  the discrete adapter is unavailable.
- Renamed the supported 14-inch model to `ThinkBook 14 G6+ IMH` throughout the
  application and tests.
- Updated the application icon with transparent corners and aligned Overview
  subtitles with the readings that remain enabled.

### Fixed

- Setup now asks a running Toolkit instance to restore firmware automatic fan
  control and exit before files are replaced. Older versions that do not
  support the update-exit signal receive a focused tray-exit prompt, and the
  guardian service is stopped before Restart Manager checks file locks.
- Restored firmware automatic fan control during Windows session shutdown and
  blocked late background writes once shutdown preparation begins.
- Prevented disabled or removed discrete-GPU telemetry failures from crashing
  the main process, and allowed integrated-GPU readings to take over afterward.
- Removed empty slots when only part of the power-setting interface is readable.
- Corrected compact fan-target formatting and warranty remaining-day visibility.

## [0.2.5] - 2026-08-08

### Added

- Added configurable Overview cards and readings, including power-limit and
  warranty cards. The Performance live-status cards follow the same choices.
- Expanded CPU, GPU, memory, storage, battery, and fan telemetry, including
  per-chip VRAM temperatures when supported.
- Added writable power profiles for ThinkBook 16p G5 IRX and ThinkBook 14 G6+
  IMH, partial-read support on other WMI-capable devices, and power locks
  stored independently for each performance mode.
- Added per-session logging, force-refreshing of hardware readers, and
  single-instance startup handling.

### Changed

- Split Performance and Cooling into separate navigation pages and moved fan
  controls to Cooling.
- Refined responsive layouts, Overview power-value visibility, compact setting
  rows, dark native title bars, and the startup/application behavior section.
- On ThinkBook 16p G6 IAX, GPU Power Boost retains a 0–15 slider while manual
  input accepts any non-negative integer.

### Fixed

- Added display-adapter presence checks and NVIDIA telemetry-handle refreshes
  to avoid stale discrete-GPU access after the adapter is removed or disabled.
- Improved logging for hardware refreshes, fan sampling, GPU-mode changes, and
  unhandled task exceptions.

## [0.2.4] - 2026-08-02

### Changed

- Moved each per-parameter power lock switch to the far right of its setting
  row, after the slider or selector, for consistent alignment and scanning.

## [0.2.3] - 2026-08-02

### Changed

- Replaced the single power-setting lock switch with an independent lock
  switch for every available power parameter. The common check interval remains
  configurable at 1, 2, 3, 5, or 10 seconds.
- Background enforcement now compares and writes only locked parameters;
  changes to unlocked parameters no longer trigger a restore.
- Existing v0.2.2 configurations with the global power lock enabled are
  migrated to per-parameter locks without changing their saved target values.

## [0.2.2] - 2026-08-02

### Added

- Added persistent power-setting locking. Toolkit can check the current power
  values every 1, 2, 3, 5, or 10 seconds and restore the saved target only
  when a value differs.
- Added optional ATPP read/write support through Lenovo Other Method feature
  `0x02040000`, including a 25–105 W slider, unrestricted positive-integer
  manual input, live readout, and per-performance-mode defaults.

### Changed

- Power-setting reads, manual writes, and background lock enforcement are now
  serialized so they cannot access the firmware interface concurrently.
- ATPP availability is reported independently: an unavailable ATPP interface
  no longer reduces the availability of the original power controls, while a
  detected writable interface is identified in feature monitoring.

## [0.2.1] - 2026-07-31

### Changed

- The installer now explicitly warns when an existing custom fan backend has
  an incompatible or unreadable file version and will be replaced.
- Raised the replaceable fan-backend API to 1.1. Backends can now optionally
  provide localized startup notice text; notice suppression is reset whenever
  the backend DLL contents change.
- Changed the lowest Advanced Curve default target from 0/0 RPM to
  1500/1500 RPM. Advanced Curve endpoints now obey the configured fan RPM
  limits as well.
- Public Release packages no longer include PDB files, and user-facing crash
  dialogs show a concise error while retaining full diagnostics in the crash
  log.

### Fixed

- Fixed the Performance page crashing while loading fixed-RPM drafts when the
  selected fan backend is unavailable.
- Replaced build-machine source paths in development symbols with a stable
  mapped source root.

## [0.2.0] - 2026-07-29

### Added

- Added the Advanced Curve fan strategy with editable CPU/GPU hysteresis
  thresholds, per-point fan targets, temperature smoothing, and independent
  ramp-up and ramp-down limits.
- Added a horizontally scrollable point table. Every point can insert a new
  point to its right or be removed while retaining at least two points.
- Added full-range ramp-up and ramp-down limits to the existing Fan Curve
  strategy, while retaining the separate post-high-temperature ramp-down limit.
- Added installer support for preserving a compatible replaceable fan backend
  during an overwrite installation.

### Changed

- Hardware targets produced by curve strategies are rounded to 100 RPM.
- Updated the Advanced Curve default rates to 50/20 RPM/s for points 1-4,
  100/50 RPM/s for points 5-9, and unlimited/100 RPM/s for points 10-12.
- Chinese rate selectors now display `无限制` instead of `inf`.
- Existing configurations that still contain an earlier built-in Advanced
  Curve are migrated to the new defaults without replacing customized curves.
- The tray fan-strategy menu now includes Advanced Curve.

### Fixed

- Fixed vertical and horizontal wheel interaction over the Advanced Curve
  table and aligned its fixed labels with the scrollable cells.
- Fixed the installer so a saved custom Lenovo DLL directory is preselected
  and placed in the directory input field.
- Fixed error 740 when launching Toolkit from the installer completion page by
  launching Toolkit as the original non-elevated user.

## [0.1.2] - 2026-07-28

### Fixed

- Corrected GPU-mode pending-restart tracking and presentation when changing
  the requested mode more than once before restarting.

## [0.1.1] - 2026-07-26

### Added

- Added the .NET 9 online installer and optional custom Lenovo DLL directory.

## [0.1.0] - 2026-07-26

### Added

- First public release with the replaceable fan-backend contract and the core
  ThinkBook Toolkit device controls.

[Unreleased]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.1.2...HEAD
[1.1.2]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.1.1...v1.1.2
[1.1.1]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.0.4...v1.1.0
[1.0.3]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.0.2...v1.0.3
[1.0.2]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.7...v1.0.0
[0.2.7]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.6...v0.2.7
[0.2.6]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.5...v0.2.6
[0.2.5]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.4...v0.2.5
[0.2.4]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.3...v0.2.4
[0.2.3]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.1.2...v0.2.0
[0.1.2]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/lhzlhz419/ThinkBookToolkit/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/lhzlhz419/ThinkBookToolkit/releases/tag/v0.1.0
