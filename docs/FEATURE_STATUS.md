# Feature Status — Zero Inertia (`v1.0.0`)

This inventory documents the implemented features, tweak catalog, safety architecture, and verification boundaries of **Zero Inertia v1.0.0**.

## Tweak Catalog Summary (`69` total registered in `TweakRegistry`)

| Group | Count | Execution Path & Recovery Model |
| --- | ---: | --- |
| Classic Context Menu action | **1** | `IAsyncTweakAction` (`RegistryTweakExecutor` + durable `RecoveryStore`) |
| Core migrated pure-registry tweaks (`CoreRegistryCatalog`) | **9** | `IAsyncTweakAction` (`MultiRegistryExecutor` + durable `RecoveryStore`) |
| WinUtil offline pure-registry tweaks (`WinUtilCatalog`) | **43** | `IAsyncTweakAction` (`MultiRegistryExecutor` + durable `RecoveryStore`) |
| **Total Recoverable `IAsyncTweakAction` Tweaks** | **53** | Typed pre-write capture, post-write verification, rollback on failure, external-change conflict protection, CLI & Settings restore |
| **System & Maintenance `ITweakAction` Actions** | **16** | Unlocked by default (`MutationAvailability.IsUnlocked = true`), gated by `SafetyCore.ExecuteWithSafetyResultAsync` (re-entrancy safe single prompt, audit log, targeted backup or System Restore fallback) |
| **Removed Stub / Duplicate / AV-Triggering Tweaks** | **3** | `GpuUndervoltTweak`, `TelemetryFirewallTweak`, and `DefenderExclusionTweak` removed from `TweakRegistry` |

---

## 1. Recoverable `IAsyncTweakAction` Tweaks (`53`)

### Classic Context Menu (`1`)

| ActionId | Implementation | Name | Risk | Surface |
| --- | --- | --- | --- | --- |
| `shell.classic-context-menu` | `ClassicContextMenuTweak` | Classic Context Menu | Safe | HKCU 64-bit `Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32` default value; preserves missing ancestors and siblings; never kills Explorer. |

### Core Migrated Pure-Registry Tweaks (`9`, `CoreRegistryCatalog`)

| ActionId | Implementation | Name | Risk | Surface |
| --- | --- | --- | --- | --- |
| `core.disable-copilot-recall` | `DisableCopilotRecallTweak` | Kill Copilot & Recall | Safe | HKCU/HKLM `WindowsCopilot` (`TurnOffWindowsCopilot`) and `WindowsAI` (`DisableAIDataAnalysis`) policies. |
| `core.pause-windows-updates` | `PauseWindowsUpdatesTweak` | Pause Windows Updates | Advanced (Security-Sensitive) | HKLM `WindowsUpdate` feature (365d) and quality (30d) deferral policy values. |
| `core.disable-taskbar-clutter` | `TaskbarClutterTweak` | Disable Taskbar Clutter | Safe | HKCU `TaskbarDa`, `DisableSearchBoxSuggestions`, and `TurnOffWindowsCopilot` values (with shell change broadcast). |
| `core.optimize-visual-effects` | `OptimizeVisualEffectsTweak` | Optimize Visual Effects | Safe | HKCU `VisualFXSetting` and `MinAnimate` values (with shell change broadcast). |
| `core.disable-sticky-keys` | `DisableStickyKeysTweak` | Disable Sticky Keys | Safe | HKCU `Control Panel\Accessibility\StickyKeys\Flags` (`"506"`). |
| `core.edge-background-killer` | `EdgeBackgroundTweak` | Edge Background Killer | Safe | HKCU/HKLM `SOFTWARE\Policies\Microsoft\Edge` `BackgroundModeEnabled` and `StartupBoostEnabled`. |
| `core.startup-apps-delay` | `StartupAppsTweak` | Startup Apps Manager | Safe | HKCU `Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize\StartupDelayInMSec` (`0`). |
| `core.audio-latency` | `AudioLatencyTweak` | Audio Latency Stripper | Safe | HKLM `SOFTWARE\Microsoft\Windows\CurrentVersion\Audio\DisableProtectedAudioDG` (`1`). *(SettingsView's "STRIP AUDIO" hardware tool runs this same recoverable action.)* |
| `core.auto-game-mode` | `AutoGameTweak` | Auto-Game Detector | Safe | HKCU `Software\Microsoft\GameBar\AllowAutoGameMode` (`1`). |

### WinUtil Offline Pure-Registry Catalog (`43`, `WinUtilCatalog`)

Ported from Chris Titus Tech WinUtil (v26.11.13) onto `WinUtilRegistryTweakAction` + `MultiRegistryExecutor` + `RecoveryStore`:
- **WinUtil Essential (`7`)**: Disable Activity History (`winutil.activity-history`), Disable Consumer Features (`winutil.consumer-features`), Disable Delivery Optimization P2P (`winutil.delivery-optimization`), Enable End Task on Taskbar (`winutil.end-task-taskbar`, Win11+), Disable Windows Platform Binary Table / WPBT (`winutil.wpbt-disable`), Prevent Device Companion Apps (`winutil.device-metadata`), and Restore Previous Start Menu Layout (`winutil.revert-start-menu`).
- **Preferences (`24`)**: BSoD Verbose Mode, System Tray Battery Percentage, Dark Theme for Windows, Show File Explorer Extensions, Show Hidden Files in Explorer, Verbose Logon Status Messages, Block New Outlook Auto-Migration, Scrollbars Always Visible, Disable Multiplane Overlay (MPO), Disable Mouse Acceleration, Enable Num Lock on Startup, Disable Window Snapping, Disable S0 Sleep Network Connectivity, Enable S3 Sleep (Disable Modern Standby), Hide Windows Settings Home Page, Disable Start Menu Bing Search, Disable Logon Screen Acrylic Blur, Disable Lock Screen, Hide Start Menu Recommendations, Disable Sticky Keys Shortcut, Taskbar Left Alignment, Hide Taskbar Search Icon, Hide Taskbar Task View Icon, and Enable NTFS Long Paths (>260 chars).
- **WinUtil Advanced (`10`)**: Microsoft Edge Policy Debloat (`winutil.edge-debloat`), Brave Browser Policy Debloat (`winutil.brave-debloat`), Disable Explorer Home & Gallery (`winutil.explorer-home-gallery`), Disable Storage Sense (`winutil.storage-sense-disable`), Disable Notifications & Calendar Tray (`winutil.notifications-disable`), Prefer IPv4 Over IPv6 (`winutil.prefer-ipv4`), Disable UWP Background Apps (`winutil.background-apps-disable`), Set Hardware Clock to UTC (`winutil.utc-time`), Disable Unsigned RDP File Warnings (`winutil.unsigned-rdp-warnings`), and Visual Effects: Best Performance (`winutil.visual-effects-performance`).
- **Windows Updates (`2`)**: `winutil.updates.security` (Windows Updates: Security Mode (Recommended)) and `winutil.updates.disable-policy` (Windows Updates: Disable Auto-Update Policy).
- **Presets**: `Minimal`, `Standard`, and `Advanced` curated preset groups exposed in the UI and PowerShell module.

All 53 recoverable ActionIds are resolvable by `RecoveryCatalog` (`CoreRegistryCatalog.FindAnyRegisteredSpec` + `ClassicMenuTarget`), restorable via Settings recovery controls, and invocable via `--list-tweaks`, `--preview-tweak`, `--run-tweak`, and `--revert-tweak`.

---

## 2. System & Maintenance `ITweakAction` Actions (`16`)

These non-manifest actions handle Windows services, power schemes, runtime process priorities, hosts files, QoS policies, and one-shot maintenance tasks. They are gated by `MutationAvailability.RequireMigrated()` (unlocked by default in v1.0.0) and executed through `SafetyCore.ExecuteWithSafetyResultAsync`:

| Implementation | Display Name | Risk | Status / Notes |
| --- | --- | --- | --- |
| `NvmeTrimTweak` | NVMe / SSD Force-TRIM | Safe | One-shot bounded `powershell.exe` `ArgumentList` (`Optimize-Volume -DriveLetter C -ReTrim -Verbose`, 30s timeout, concurrent stdout/stderr drain, exit-code validation). *(SettingsView's "TRIM SSD" hardware tool separately runs `defrag.exe` through `HardwareService` with a 120s timeout.)* |
| `PrefetchTweak` | Disable Prefetch/Superfetch | Safe | Stops/disables `SysMain` via bounded `sc.exe` `ArgumentList` (15s timeout, idempotent `1062`/`1056` handling) and sets `EnablePrefetcher` to `0` (reverts to `auto` / `3`). |
| `DisableIndexingTweak` | Disable Search Indexing | Safe | Stops/disables `WSearch` via bounded `sc.exe` `ArgumentList` (15s timeout, idempotent `1062`/`1056` handling). |
| `AudioPriorityTweak` | Audio Service High Priority | Safe | Temporary runtime priority elevation (`High` / `Normal`) for `audiodg`. |
| `UltimatePerformanceTweak` | Ultimate Performance Plan | Safe | Queries `powercfg -list` via bounded `PowerCfgRunner` (`ArgumentList`, 15s timeout) to reuse an existing Ultimate Performance GUID before duplicating; reverts to Balanced (`381b4222-...`). |
| `UsbSuspendTweak` | Disable USB Selective Suspend | Safe | Disables/restores AC USB selective suspend on `SCHEME_CURRENT` via bounded `powercfg` `ArgumentList` (15s timeout, exit-code checked). |
| `HostsBlockTweak` | Hosts-File Telemetry Block | Safe (Security-Sensitive) | Appends/removes telemetry hosts line; declares hosts file for `SafetyCore` directory/file backup. |
| `AppThrottlerTweak` | Background App Throttler | Safe (Security-Sensitive) | Real native Win32 EcoQoS (`SetProcessInformation(ProcessPowerThrottling)`) targeting 16 safe non-critical background processes (excluding system, self, and foreground PIDs) with PID + start-time tracking and OS-managed revert. |
| `NetworkQosTweak` | Gaming QoS Traffic Shaping | Advanced | Synchronously invokes bounded, validated `NetworkService.SetQosPolicyAsync` / `RemoveQosPolicyAsync` (DSCP 46 for `cs2.exe` and `VALORANT-Win64-Shipping.exe`, `New-NetQosPolicy` / `Remove-NetQosPolicy`). |
| `GameModeTweak` | Game Mode | Safe | Composite power plan, GameDVR, and TCP Nagle registry/powercfg toggle. |
| `DisableTelemetryTweak` | Disable Telemetry Service | Advanced | Stops/disables `DiagTrack` service via bounded `TweaksEngine.RunCommand` (10s timeout). |
| `FlushNetworkCacheTweak` | Flush Network Cache | Safe | One-shot DNS flush, ARP clear, and IP stack reset. |
| `PurgeCachesTweak` | Purge Temp Caches | Safe | One-shot destructive cleanup of user Temp, `Windows\Temp`, and `Windows\Prefetch`. |
| `HighPrecisionTimerTweak` | High Precision Timer (0.5ms) | Advanced | Session-scoped `NtSetTimerResolution` request. |
| `NetworkBandwidthGuardTweak` | Network Bandwidth Guard | Advanced | Sets Delivery Optimization policy and pauses `wuauserv` / `DoSvc`. |
| `UwpBloatwareTweak` | Deep UWP Bloatware Stripper | Advanced | Removes 14 promotional/telemetry UWP packages via bounded `ArgumentList` PowerShell; preserves Windows Camera, Sound Recorder, Alarms & Clock, and Phone Link. |

### Removed Stub / Duplicate / AV-Triggering Tweaks (`3`)

- **`GpuUndervoltTweak` ("GPU Undervolt (Expert)")**: Removed from `TweakRegistry` and `Stage3Tweaks.cs`. The unused `HardwareService` method was removed too.
- **`TelemetryFirewallTweak` ("Hosts Telemetry Firewall")**: Removed from `TweakRegistry` and `Stage3Tweaks.cs` as a duplicate of `HostsBlockTweak`. The unused `NetworkService` helpers were removed too.
- **`DefenderExclusionTweak` ("Defender Exclusions")**: Removed from `TweakRegistry` and `Security.cs` to eliminate hardcoded `C:\Games` paths and Windows Defender `Add-MpPreference` PowerShell false positives.

---

## 3. Application Features & Services

| Feature / Subsystem | State in `v1.0.0` | Implementation Highlights |
| --- | --- | --- |
| **WinUtil Package Manager** | Enabled (Online, Opt-In Icons) | `239`-app catalog across `10` categories (`WinUtilAppCatalog`); WinGet & Chocolatey install/uninstall/upgrade-all with strict package-ID validation, bounded async `ArgumentList` execution (`InstallerService`), FOSS/Selected filters, and privacy-first opt-in magic-byte-validated disk-cached icons (`PackageIconService`, local category vector icons by default until enabled or **REFRESH ICONS** is clicked). |
| **Update Notice** | Enabled (Online, Opt-In) | `AppUpdateService` compares the newest published GitHub release with this version at most once a day after consent; `LinkOpener` opens the release page through the Windows desktop so the browser does not inherit Administrator rights. Finds nothing while the repository has no public release. |
| **Network & DNS Tools** | Enabled (Online + Local) | `8`-provider WinUtil DNS catalog (`NetworkService.WinUtilDnsProfiles`), concurrent ICMP latency benchmarking, IPv4/IPv6/DHCP adapter DNS switching with strict adapter/IP/family validation, and Flush DNS / Clear ARP / Reset Winsock maintenance. |
| **ETW FPS HUD & Overlay Studio** | Enabled (Local) | Real-time ETW DXGI/D3D9 `Present` monitor (`GameFpsMonitorService` + `FrameRateTracker`) computing sliding-window FPS, 1% low (99th-percentile frametime over 30 s), and frametime graph without stealing focus (`ShowActivated="False"`); `OverlayHardwareSensorService` (native `nvml.dll` P/Invoke, bounded `nvidia-smi` fallback, CPU clock from performance counters, WDDM counters); `Simple` / `Complex` / `Strip` layouts in `OverlayView` and `MiniHudWindow`. |
| **Deep Purge** | Enabled (Local) | HKLM/HKCU Uninstall discovery, bounded uninstaller execution (10-minute timeout + safe `TryParseUninstallCommand`), and heuristic leftover file/registry scanner with generic-name blacklist (`Microsoft`, `Windows`, `Update`, `Intel`, `AMD`, `NVIDIA`). |
| **Legacy Windows Panels** | Enabled (Local) | `14` allowlisted classic Windows panels (`LegacyPanelService`) exposed in Settings and Command Palette; unknown IDs rejected. |
| **Environment Report Export** | Enabled (Offline) | Schema-versioned JSON report (`EnvironmentReportService`, `AppVersion.Display` = `1.0.0`) exporting all 69 registered / 53 recoverable tweaks, recovery inspection status, and recent audit logs. |
| **CLI & PowerShell Module** | Enabled | `PilotCommandLine` (`--version`, `--help`, `-h`, `--list-tweaks`, `--preview-tweak`, `--run-tweak`, `--revert-tweak`) and `ZeroInertiaModule.psm1` (`8` exported cmdlets). `ZeroInertia.exe` ships with `asInvoker`: read-only flags run directly without UAC, while write actions require elevation. |
| **Backup & Snapshot Infrastructure** | Enabled | Durable `RecoveryStore` manifests for all 53 recoverable tweaks; real bounded local backups in `StateSnapshotService` (`BackupDirectory` with reparse-point skipping and `snapshot-manifest.json`, `BackupAppxPackage` JSON manifest, `BackupRegistryKey` exit-code/timeout checked, `CreateSystemRestorePointDetailedAsync`). |
| **Production Startup & Support Tools** | Enabled | Single-instance GUI mutex (`Local\ZeroInertia_SingleInstance_v1`), clickable on-demand `STANDARD · ELEVATE` badge, bounded 512 KiB log rotation (`App.AppendBoundedLog`), Settings About card (`AppVersion.Tag`, **OPEN LOGS FOLDER**, **COPY SYSTEM INFO**), `LICENSE` (GPL-3.0), `NOTICES.md` + `SECURITY.md`, and dual self-contained + framework-dependent packaging via `scripts/Build-Release.ps1`. |
| **Accessibility & Theming** | Enabled | WCAG 2.1 AA default dark emerald (`Tokens.xaml`) and WCAG AAA high-contrast (`HighContrast.xaml`), zero hardcoded `#hex` colors outside `Theme/`, `AutomationProperties.Name` across interactive controls, reduced-motion guard (`ToggleSwitch.ShouldAnimate` + `SystemParameters.ClientAreaAnimation`), and first-load OS High Contrast detection. |
| **Diagnostics & Telemetry** | Enabled (Read-Only) | Explicit `Loading` / `Available` / `Stale` / `Unavailable` states; invalid readings create graph gaps instead of synthetic zeros; no synthetic health score; XMP/EXPO reports configured speed honestly without claiming profile verification. |

---

## 4. Evidence Boundaries & Open Validation

- **Verified by automated tests (`329` tests in `SystemOptimizer.Tests`):**
  - Multi-registry capture, apply, verify, rollback, sibling preservation, external-change conflict blocking, and durable manifest persistence across restarts (including `core.audio-latency` and `core.auto-game-mode`).
  - `SafetyCore` exception propagation, single confirmation / `skipConfirmation`, nested re-entrant safety-scope deduplication, empty `dryRunInfo` fallback to restore points, and real `StateSnapshotService.BackupDirectory` snapshot creation.
  - WCAG 2.1 contrast ratios for both `Tokens.xaml` and `HighContrast.xaml`, zero hardcoded `#hex` colors across `MainWindow.xaml`, `Views/*.xaml`, and `Components/*.xaml`, reduced-motion and OS High Contrast helpers.
  - Release readiness: `AppVersion` / `.csproj` / `app.manifest` v1.0.0 metadata, zero NuGet `PackageReference`s, zero leftover `"0.9.5"` or `"BETA"` strings in UI XAML, `--version` / `--help` / `-h` / `--list-tweaks` CLI + read-only guard, and `App.AppendBoundedLog` log rotation.
  - Service hardening for `FrameRateTracker`, `DeepPurgeService`, `NetworkService` (DNS with exact undo, QoS), `PackageIconService`, `OverlayHardwareSensorService`, `ScheduledMaintenance`, `DebloatService`, and `HardwareService`.
  - Clean Release build (`0` warnings, `0` errors), dual self-contained + framework-dependent `win-x64` single-file publish, and `scripts/Build-Release.ps1` staging + zip + SHA-256 checksum generation.
- **Checked in a virtual machine with administrator rights (2026-12-23, Windows 11 LTSC 24H2, no network):** 64 of 65 reversible tweaks applied and returned Windows to its original values one by one; 63 applied together survived a restart (except the ones that say they end with the app or a restart) and were reverted together. Not covered: Audio Service High Priority (no sound device).
- **Not yet validated on live hardware / production hosts:**
  - Real Windows Explorer shell sign-out/sign-in behavior across Windows 10/11 SKUs.
  - Real-process kill / power-loss crash interruption recovery on live NTFS + live registry hives.
  - Live ETW DXGI/D3D9 FPS tracing under active fullscreen/borderless games with anti-cheat engines.
  - Live execution of WinGet/Chocolatey installs, DNS changes, UWP removals, and NVIDIA/AMD/Intel live hardware GPU sensors.
  - Full interactive screen-reader (Narrator / NVDA) walkthrough across all 8 views.
