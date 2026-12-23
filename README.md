# Zero Inertia (`v1.0.0`)

A native Windows system maintenance, durable registry recovery, and live telemetry application built with **C# 12**, **.NET 8.0-windows**, and **WPF**. The application project (`SystemOptimizer`) uses **zero external NuGet packages** (native BCL, WPF, P/Invoke, ETW, and WMI only). The separate test project (`SystemOptimizer.Tests`) uses MSTest.

**Release `v1.0.0`:** Zero Inertia ships **69 registered system tweaks** in `TweakRegistry` — **53 durable recoverable `IAsyncTweakAction` tweaks** backed by typed registry snapshots and checksummed operation manifests, plus **16 audited system & maintenance `ITweakAction` actions** routed through `SafetyCore` with re-entrancy-safe single confirmation, audit logging, and checked pre-action backups (a System Restore point is used when targets cannot be backed up; Advanced and Expert actions ask before running when no backup could be made). See [RELEASE_NOTES.md](RELEASE_NOTES.md) and [docs/FEATURE_STATUS.md](docs/FEATURE_STATUS.md) for the full feature inventory and verification boundaries.

---

## Install

1. Download `ZeroInertia-v1.0.0-setup.exe` from the Releases page and run it. Windows asks for Administrator rights because the app goes into `Program Files`.
2. The files are not signed yet, so Windows SmartScreen may show "Windows protected your PC". Compare the file with its `.sha256` file first, then choose **More info** and **Run anyway**.
3. Start **Zero Inertia** from the Start menu and choose **Yes** when Windows asks for Administrator rights.

No installation wanted? Unpack `ZeroInertia-v1.0.0-win-x64.zip` and run `ZeroInertia.exe`.

**Before removing the app**, open Settings and use **REVERT ALL TWEAKS**. Uninstalling does not undo changed Windows settings. The saved original values stay in your profile, so a later install can still undo them.

Zero Inertia changes Windows settings. Create a restore point first and try one change at a time.

---

## Key capabilities

- **Durable Recoverable Tweaks (`53` `IAsyncTweakAction` actions)**
  - **1 Classic Context Menu action** (`shell.classic-context-menu`, Windows 11 HKCU CLSID default value; never restarts Explorer).
  - **9 Core migrated pure-registry tweaks** (`CoreRegistryCatalog`): Kill Copilot & Recall, Pause Windows Updates, Disable Taskbar Clutter, Optimize Visual Effects, Disable Sticky Keys, Edge Background Killer, Startup Apps Manager, Audio Latency Stripper (`core.audio-latency`), and Auto-Game Detector (`core.auto-game-mode`).
  - **43 WinUtil offline pure-registry tweaks** (`WinUtilCatalog`, ported from Chris Titus Tech WinUtil v26.11.13 across **7** Essential, **24** Preferences, **10** Advanced, and **2** Windows Update policies, with `Minimal` / `Standard` / `Advanced` presets).
  - All 53 actions capture typed original registry values and missing keys before mutation, verify post-write state, roll back automatically on mid-apply failure, preserve unrelated sibling values, and refuse to overwrite externally modified values during restore.
- **System & Maintenance Actions (`16` `ITweakAction` actions)**
  - Routed through `SafetyCore.ExecuteWithSafetyResultAsync` with single confirmation, structured audit logs, and checked targeted backups or a System Restore point (if neither can be made, Advanced/Expert actions ask before continuing and Safe actions record that they ran without a backup); failed commands are reported as failures; lockable via `MutationAvailability.IsUnlocked = false` for strict containment testing.
  - Includes native Win32 EcoQoS background throttling (`AppThrottlerTweak` via `SetProcessInformation(ProcessPowerThrottling)`), bounded Windows QoS DSCP 46 shaping (`NetworkQosTweak`), idempotent Ultimate Performance power scheme reuse (`UltimatePerformanceTweak`), bounded `powercfg` / `sc.exe` / `Optimize-Volume` runners, hosts telemetry blocking, and promotional UWP bloatware removal (`RiskTier.Expert`, 14 packages, cannot be undone from the app; never removes Xbox Identity Provider, Xbox Game Bar, Media Player, Movies & TV, Camera, Sound Recorder, Alarms & Clock, or Phone Link). Flush Network Cache only flushes DNS and ARP (no TCP/IP stack reset), Purge Temp Caches only deletes temp files older than 24 hours, and the Fullscreen Priority Agent switches power plans without closing other apps.
  - Previously stubbed/duplicate actions (`GpuUndervoltTweak`, `TelemetryFirewallTweak`) are removed from `TweakRegistry`.
- **WinUtil Package Manager (`239` apps across `10` categories)**
  - Supports WinGet and Chocolatey install, uninstall, installed-package detection, and upgrade-all using validated package IDs and bounded `ArgumentList` subprocess execution.
  - Quick filters (`All` / 10 categories / `FOSS` / `Selected Only`) and disk-cached live icon downloads validated by magic-byte inspection (`PackageIconService`).
- **Network & DNS Tools (`8` providers)**
  - Live ICMP latency benchmarking and adapter DNS switching (IPv4, IPv6, and Automatic DHCP reset) across 8 providers: Cloudflare, Google, Quad9, OpenDNS, Cloudflare Malware, Cloudflare Family, AdGuard Ads & Trackers, and AdGuard Family.
  - Local network maintenance actions: Flush DNS, Clear ARP cache, and Reset Winsock.
- **ETW In-Game FPS HUD & Overlay Studio**
  - Zero-dependency real-time ETW DXGI/D3D9 `Present` frame-rate monitor (`GameFpsMonitorService` + `FrameRateTracker`) computing sliding-window FPS, 1% low (99th-percentile frametime over the last 30 seconds), and frametime history without DLL injection.
  - Native hardware telemetry sampler (`OverlayHardwareSensorService`: CPU clock from Windows performance counters, bounded `nvidia-smi`, and WDDM GPU Engine / Adapter Memory counters).
  - Three HUD layouts (`Simple`, `Complex`, `Strip`), backdrop/accent/opacity/scale/click-through settings, and a draggable `MiniHudWindow`.
- **Deep Purge, Legacy Panels & Offline Environment Report**
  - Installed-app inventory (HKLM/HKCU Uninstall hives), bounded standard uninstaller launcher (10-minute timeout + safe command parsing), and heuristic leftover file/registry scanner with generic-name blacklist protection (`DeepPurgeService`).
  - **14 allowlisted Legacy Windows Panels** (`LegacyPanelService`) and offline JSON environment report export (`EnvironmentReportService`).
- **Accessibility, Theme System & Production Startup**
  - Calibrated **WCAG 2.1 AA** default dark emerald theme (`Theme/Tokens.xaml`) and **WCAG AAA** high-contrast theme (`Theme/HighContrast.xaml`) with runtime `{DynamicResource}` switching, zero hardcoded `#hex` colors in views/components, `AutomationProperties.Name` labels, reduced-motion guard (`SystemParameters.ClientAreaAnimation`), and first-launch OS High Contrast detection.
  - Single-instance GUI guard (`Local\ZeroInertia_SingleInstance_v1`), bounded 512 KiB log rotation (`startup.log` / `error.log`), and Settings About card with **OPEN LOGS FOLDER** and **COPY SYSTEM INFO**.

---

## Network & online policy

Online features are explicitly enabled by product decision. Zero Inertia performs bounded, timeout-protected online operations that you start or allow:
- WinGet / Chocolatey package management (`239`-app catalog) and app icon downloads (`PackageIconService`).
- Live ICMP DNS latency benchmarking (`8` public resolvers).
- Update check (`AppUpdateService`): reads the newest version number from GitHub and shows a notice. It never downloads or installs anything.

Core registry tweaks (`53` recoverable actions), legacy panel launchers, environment report exports, local hardware/ETW monitoring, and recovery manifests operate offline.

---

## Build, test & release packaging

Use a Windows machine with the .NET 8 SDK and Windows Desktop targeting pack:

```powershell
# Run full Release tests and self-contained single-file publish
dotnet test ZeroInertia.sln -c Release
dotnet publish SystemOptimizer/SystemOptimizer.csproj -c Release -r win-x64

# Or build, test, publish, stage, zip, and generate SHA-256 checksums in one step:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Release.ps1
```

`scripts/Build-Release.ps1` produces:
- `dist/ZeroInertia-v1.0.0-win-x64/` (staged `ZeroInertia.exe`, `ZeroInertiaModule.psm1`, `README.md`, `RELEASE_NOTES.md`, `SHA256SUMS.txt`)
- `dist/ZeroInertia-v1.0.0-setup.exe` (installer, needs [Inno Setup 6](https://jrsoftware.org/isinfo.php); skipped when it is not installed)
- `dist/ZeroInertia-v1.0.0-win-x64.zip` and `dist/ZeroInertia-v1.0.0-win-x64.zip.sha256`
- `dist/SHA256SUMS.txt`

Both build and publish must succeed with **0 warnings and 0 errors** and 100% passing tests in `SystemOptimizer.Tests` (`329` tests). Always run the freshly published executable under `dist/ZeroInertia-v1.0.0-win-x64/` or `SystemOptimizer/bin/Release/net8.0-windows/win-x64/publish/`.

---

## CLI & PowerShell module

### Recoverable CLI (`ZeroInertia.exe`)

The app window asks for Administrator rights when it starts. If you choose **No**, it opens in standard mode, where you can look around but not change system settings. Command-line use never shows that prompt (`asInvoker` manifest). Read-only commands (`--version`, `--help`, `-h`, `--list-tweaks`, `--preview-tweak`) run from a normal terminal; `--run-tweak` and `--revert-tweak` need an elevated (Administrator) terminal and exit with code `3` otherwise:

```powershell
$exe = Join-Path $PWD 'dist/ZeroInertia-v1.0.0-win-x64/ZeroInertia.exe'
& $exe --version
& $exe --help
& $exe --list-tweaks
& $exe --preview-tweak shell.classic-context-menu
& $exe --run-tweak shell.classic-context-menu
& $exe --revert-tweak shell.classic-context-menu
```

`ZeroInertia.exe` is a windowed program, so PowerShell does not wait for it by itself. To wait and read the exit code:

```powershell
$p = Start-Process -FilePath $exe -ArgumentList '--run-tweak', 'shell.classic-context-menu' -Wait -PassThru -NoNewWindow
$p.ExitCode
```

CLI operations await completion without modal UI dialogs. Exit codes:
- `0`: succeeded, no change required, or read-only command completed
- `2`: invalid command-line arguments
- `3`: rejected (unknown/non-recoverable ActionId, unsupported Windows build, or missing elevation)
- `4`: cancelled before completion
- `5`: operation failed (unchanged or rolled back)
- `6`: recovery required (conflict or incomplete restore preserved)

### PowerShell Module (`SystemOptimizer/ZeroInertiaModule.psm1`)

The companion module is copied into the build, publish, and staged release outputs:

```powershell
Import-Module .\dist\ZeroInertia-v1.0.0-win-x64\ZeroInertiaModule.psm1
Get-ZeroInertiaVersion
Get-ZeroInertiaTweaks
Get-ZeroInertiaTweakPreview -ActionId core.disable-copilot-recall
Invoke-ZeroInertiaTweak -ActionId core.disable-copilot-recall
Undo-ZeroInertiaTweak -ActionId core.disable-copilot-recall
Start-ZeroInertiaOptimization -Profile Balanced -Preview
Enable-ZeroInertiaGamingMode -Preview
```

Exported cmdlets (`8`): `Get-ZeroInertiaVersion`, `Get-ZeroInertiaTweaks`, `Get-ZeroInertiaTweakPreview`, `Invoke-ZeroInertiaTweak`, `Undo-ZeroInertiaTweak`, `Start-ZeroInertiaOptimization`, `Enable-ZeroInertiaGamingMode`, and `Import-ZeroInertiaProfile`.

---

## Project map

| Path | Responsibility |
| --- | --- |
| `SystemOptimizer/Core/AppVersion.cs` | Single source of truth for `ProductName` (`Zero Inertia`), `Display` (`1.0.0`), `Tag` (`v1.0.0`), and `UserAgent` |
| `SystemOptimizer/Core/RegistryOperations/` | Typed registry model, `MultiRegistryExecutor`, `RegistryTweakExecutor`, atomic journals, `PilotCommandLine` |
| `SystemOptimizer/Core/Recovery/` | Versioned/checksummed `RecoveryStore`, `RecoveryCatalog`, `GroupedRecoveryCoordinator`, file/registry recovery resources |
| `SystemOptimizer/Core/SafetyCore.cs` | `ExecuteWithSafetyResultAsync` (re-entrancy safe), pilot/registry tweak executors, single-prompt safety gate |
| `SystemOptimizer/Core/StateSnapshotService.cs` | Durable recovery inspection/retention, bounded local directory/AppX/registry backups, System Restore helper |
| `SystemOptimizer/Core/TweakRegistry.cs` | 69 catalog registrations (53 recoverable `IAsyncTweakAction` + 16 system/maintenance `ITweakAction`) |
| `SystemOptimizer/Core/Tweaks/` | `ClassicContextMenuTweak` (1), `CoreRegistryCatalog` (9), `WinUtilCatalog` (43), and 16 system/maintenance tweaks |
| `SystemOptimizer/Services/` | Package manager (`InstallerService`, `PackageIconService`), DNS/network (`NetworkService`), ETW FPS (`GameFpsMonitorService`), sensors (`OverlayHardwareSensorService` with native NVML + WDDM fallback), `DeepPurgeService`, `DebloatService`, `HardwareService`, `AuditLogger` |
| `SystemOptimizer/Views/` | Eight main views (`Dashboard`, `Debloater`, `PackageManager`, `Network`, `AgentControl`, `DeepPurge`, `Overlay`, `Settings`), command palette, and `MiniHudWindow` |
| `SystemOptimizer/ViewModels/` & `Components/` | `DashboardViewModel`, `TweakExecutionController`, `TrayHudController`, `ToggleSwitch`, `MiniRingGauge`, dialogs |
| `SystemOptimizer/Theme/` | `Tokens.xaml`, `HighContrast.xaml`, `Typography.xaml`, `Icons.xaml` |
| `SystemOptimizer/ZeroInertiaModule.psm1` | Companion PowerShell automation module aligned with recoverable CLI commands |
| `scripts/Build-Release.ps1` | Windows PowerShell 5.1 release packager (clean build, tests, self-contained & framework-dependent publish, staging, zip, SHA-256 checksums) |
| `SystemOptimizer.Tests/` | MSTest suite (329 tests: recovery, containment, WCAG contrast & token hygiene, safety core, service hardening, release readiness, WPF UI) |
| `LICENSE`, `NOTICES.md` & `SECURITY.md` | GPL-3.0 license, name and third-party notices, and security/integrity disclosure |
| `installer/` | Inno Setup script for the installer |
| `.github/workflows/` | Automatic build and test, and the draft release for a version tag |
| `docs/` | Feature status inventory |

---

## Network & Privacy Disclosure

Zero Inertia sends **zero analytics, crash reports, or background telemetry**. It goes online only for things you start yourself or have allowed:

| Feature | Trigger | Endpoints / Tools |
| --- | --- | --- |
| **Package Manager Icons** | Off by default (`Auto-Fetch Online Package Icons` in Settings, or manual **REFRESH ICONS** button) | `github.com`, `t2.gstatic.com`, `www.google.com/s2/favicons`, `icons.duckduckgo.com` (magic-byte validated, 512 KiB cap) |
| **Package Install / Upgrade** | Explicit user click in Package Manager | Local `winget.exe` / `choco.exe` CLI |
| **Update Check** | Once a day when the app opens, only after you answer **YES** to the question on first start (can be changed in Settings), or the **CHECK FOR UPDATES** button | `api.github.com` (sees your IP address and the app version). **DOWNLOAD** opens the release page in your browser |
| **DNS Latency Benchmark** | Explicit user click in Network Guard | ICMP ping to the 8 selected public DNS IPv4 servers (Cloudflare, Google, Quad9, OpenDNS, AdGuard) |

---

## Support the project

Zero Inertia is free. If it helps you, you can support it with a one-time or monthly donation through [GitHub Sponsors](https://github.com/sponsors/Owxx). Donations are voluntary and unlock nothing extra. Reporting a problem or sharing the app helps too.

---

## License

Zero Inertia is open source under the [GNU GPL v3.0](LICENSE). You may use, change and share it, but if you share a changed version, you must share its source code under the same license. The name "Zero Inertia" and the logo are not included; see [NOTICES.md](NOTICES.md).

---

## Third-Party Attribution

- Offline registry tweak definitions, package catalog metadata (`winutil_applications.json`), and DNS provider presets incorporate catalog structure adapted from [Chris Titus Tech's WinUtil](https://github.com/ChrisTitusTech/winutil) (MIT License).

---

## Local state & recovery storage

- `%LOCALAPPDATA%\ZeroInertia\recovery\operations\<operation-id>.json`: authoritative versioned/checksummed operation manifests (with `.previous` backup files; completed history retained up to 32 manifests via audited pruning).
- `%LOCALAPPDATA%\ZeroInertia\recovery\content\`: content-addressed file snapshots for file recovery resources.
- `%LOCALAPPDATA%\ZeroInertia\recovery\writer.lock`: whole-store exclusive lease.
- `%LOCALAPPDATA%\ZeroInertia\beta-backups\`: bounded local backups for legacy system actions (`registry\`, `files\`, `appx\`, directory name preserved for backward compatibility with existing user snapshots).
- `%LOCALAPPDATA%\ZeroInertia\icon-cache\`: magic-byte-validated application icons for the Package Manager (14-day TTL, 512 KiB cap).
- `%APPDATA%\ZeroInertia\settings.json`: versioned theme, tray, online-icon opt-in, and overlay preferences (atomic writes with `.previous`).
- `%APPDATA%\ZeroInertia\logs\`: bounded application startup and error logs (`startup.log` / `error.log`, rotating to `.previous` at 512 KiB).
- `%LOCALAPPDATA%\ZeroInertia\audit\audit_log.json`: per-user structured audit log capped at 2,000 entries / 4 MiB with bounded file-move retry; corrupt or oversized history is preserved and blocks mutation preparation. (Builds before this change wrote to `%ProgramData%\SystemOptimizer\`; that file is left in place and no longer used.)
- `%LOCALAPPDATA%\ZeroInertia\game-mode-state.json`: the power plan and Game DVR values captured when Game Mode is turned on, used to restore them exactly when it is turned off.

---

## Evidence boundaries

- **Automated verification (passing):** The MSTest suite (`329` tests in `SystemOptimizer.Tests`) validates durable multi-registry apply/rollback/conflict recovery (including `core.audio-latency` and `core.auto-game-mode`), `ScheduledMaintenance` temp cleanup, audit retention/corruption handling, `SafetyCore` failure propagation and single confirmation, WCAG 2.1 contrast and zero hardcoded `#hex` colors, v1.0.0 metadata and zero pre-release UI strings, bounded log rotation, service input/pipe/magic-byte/FPS hardening, CLI exit codes, and headless WPF rendering/theme switching using injected or isolated temporary fixtures.
- **Open live-host validation:** Automated unit tests do not modify live Windows system keys, services, or QoS policies. Interactive live-host validation across online Windows 10/11 machines — including WinGet/Chocolatey installs, live DNS benchmarking, real NVIDIA/AMD/Intel GPU sensors, real DirectX/Vulkan games, multi-monitor DPI scaling, and full screen-reader accessibility testing — remains outside automated CI coverage.
