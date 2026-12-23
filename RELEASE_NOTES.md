# Zero Inertia v1.0.0 — Release Notes

**Zero Inertia v1.0.0** is a native, self-contained Windows maintenance, durable registry recovery, and live telemetry desktop application built on **C# 12**, **.NET 8.0-windows**, and **WPF**, with **zero external NuGet packages** in the shipped application binary (`SystemOptimizer.csproj`).

---

## Highlights

- **53 Durable Recoverable Registry Tweaks (`IAsyncTweakAction`)**
  - **1** Windows 11 Classic Context Menu action (`shell.classic-context-menu`) that preserves missing ancestors and siblings without terminating Explorer.
  - **9** Core migrated pure-registry actions (`CoreRegistryCatalog`), including newly migrated `Audio Latency Stripper` (`core.audio-latency`) and `Auto-Game Detector` (`core.auto-game-mode`) alongside Copilot & Recall, Windows Updates deferral, Taskbar Clutter, Visual Effects, Sticky Keys, Edge Background Killer, and Startup Delay.
  - **43** offline pure-registry actions ported from Chris Titus Tech WinUtil (v26.11.13) across **7** Essential, **24** Preferences, **10** Advanced, and **2** Windows Update policies, with `Minimal`, `Standard`, and `Advanced` presets.
  - Every recoverable action captures typed pre-write snapshots and missing keys in checksummed manifests (`%LOCALAPPDATA%\ZeroInertia\recovery\`), verifies writes, rolls back automatically on failure, and blocks restoration if an external tool modified the target value.
- **16 Audited System & Maintenance Tweaks (`ITweakAction`)**
  - Executed through `SafetyCore.ExecuteWithSafetyResultAsync` with re-entrancy-safe single confirmation, structured audit logging (with bounded atomic file-replace retry), and checked pre-action backups or a Windows System Restore point; Advanced/Expert actions ask before running when no backup could be made, and failed commands are reported as failures.
  - Hardened with bounded timeouts, concurrent stdout/stderr draining, and `ProcessStartInfo.ArgumentList`: native Win32 EcoQoS (`AppThrottlerTweak`), bounded DSCP 46 QoS shaping (`NetworkQosTweak`), idempotent Ultimate Performance power scheme reuse (`UltimatePerformanceTweak`), bounded `powercfg` / `sc.exe` / `Optimize-Volume` execution, and promotional UWP bloatware removal (preserving Camera, Sound Recorder, Alarms & Clock, and Phone Link).
- **Dashboard Memory Optimizer & Animated Feedback**
  - Prominent **Optimize Memory** card visible immediately on startup with GPU-accelerated optimizing spinner, sweep highlight, completion glow pulse, and inline freed-memory badge (no blocking modal popup).
- **WinUtil Package Manager (`239` apps across `10` categories)**
  - WinGet and Chocolatey install, uninstall, installed-package detection, and upgrade-all with strict package-ID validation, FOSS/Selected filters, and **privacy-first opt-in** online app icons (uses local vector category icons by default until enabled in Settings or **REFRESH ICONS** is clicked).
- **Network & DNS Tools (`8` providers)**
  - Live ICMP latency benchmarking, IPv4/IPv6/DHCP adapter DNS switching with strict input validation, and local network maintenance (Flush DNS, Clear ARP, Reset Winsock).
- **Anti-Cheat-Safe ETW FPS HUD & Overlay Studio**
  - Zero-injection ETW DXGI/D3D9 `Present` monitor (`GameFpsMonitorService` + `FrameRateTracker`) computing sliding-window FPS, 1% low (99th-percentile frametime over the last 30 seconds), and frametime history without stealing focus (`ShowActivated="False"`).
  - Native hardware sampler (`OverlayHardwareSensorService`: direct native `nvml.dll` P/Invoke for NVIDIA GPUs with bounded `nvidia-smi` fallback, CPU clock from Windows performance counters, and WDDM GPU Engine & Adapter Memory counters) feeding `Simple`, `Complex`, and `Strip` overlay layouts in `OverlayView` and `MiniHudWindow`.
- **Update Notice**
  - Shows "Update available" with a link to the download page. Checks GitHub at most once a day and only after you say yes; Settings has a switch and a **CHECK FOR UPDATES** button. Nothing is downloaded or installed by itself.
- **Deep Purge Uninstaller, Legacy Panels & Offline Environment Report**
  - Installed-app discovery, safe command parsing with bounded 10-minute uninstaller execution, and leftover file/registry scanning with generic-vendor blacklist protection (`DeepPurgeService`).
  - **14** allowlisted Legacy Windows Panels (`LegacyPanelService`) and offline JSON environment report export (`EnvironmentReportService`).
- **Production CLI, On-Demand UAC, PowerShell Module & Runtime Hardening**
  - `ZeroInertia.exe` ships with `<requestedExecutionLevel level="asInvoker" />`: read-only CLI flags (`--version`, `--help` / `-h`, `--list-tweaks`, `--preview-tweak <id>`) work without UAC; the app window asks for Administrator rights at start and opens in standard mode when the prompt is declined; clicking the `STANDARD · ELEVATE` title-bar badge or invoking an admin-only tweak offers one-click elevation (`Restart as Administrator`).
  - Companion PowerShell module (`ZeroInertiaModule.psm1`) exporting **8** cmdlets (`Get-ZeroInertiaVersion`, `Get-ZeroInertiaTweaks`, `Get-ZeroInertiaTweakPreview`, `Invoke-ZeroInertiaTweak`, `Undo-ZeroInertiaTweak`, `Start-ZeroInertiaOptimization`, `Enable-ZeroInertiaGamingMode`, `Import-ZeroInertiaProfile`).
  - Single-instance GUI guard (`Local\ZeroInertia_SingleInstance_v1`), bounded 512 KiB log rotation (`startup.log` / `error.log` -> `.previous`), Settings About card with **OPEN LOGS FOLDER** and **COPY SYSTEM INFO**, `LICENSE` (GPL-3.0), `NOTICES.md` + `SECURITY.md`, and WCAG 2.1 AA/AAA dark emerald & high-contrast themes with zero hardcoded `#hex` colors outside `Theme/`.

---

## Fixed Before Launch

- **Gaming QoS:** the tweak stopped with an error on every PC. It now applies and reverts.
- **Num Lock:** the change can be undone after a restart.
- **Game Mode and Network Bandwidth Guard:** revert no longer leaves an empty policy key.
- **Undo:** power plan switches (Game Mode, Ultimate Performance, fullscreen boost) return to the plan you had, in any order. A saved state that cannot be read now stops the change instead of being replaced by Windows defaults.
- **DNS:** new **RESTORE PREVIOUS DNS** button. It does nothing when the adapter is on another network or was changed elsewhere, and keeps the saved servers. Encrypted DNS (DoH) settings are not changed or restored, and the app says so first.
- **Deep Purge:** an app counts as removed only when its uninstall entry is gone. Folders used by another installed app or shared by a vendor are not offered.
- **Closing:** choosing Exit in the tray during an install or uninstall now waits for it to finish.
- **Screen readers:** filter, sort and dashboard toggles now do their work when a screen reader switches them.
- **Set Priority:** skips FPS and chat overlays and picks the game behind them.
- **Temp cleanup:** freshly extracted files with an old date are left alone.

---

## System Requirements

- **OS**: Windows 10 (version 2004 / build 19041+) or Windows 11, **64-bit (x64)**. *(Windows 11 build 22000+ required for Windows 11-specific actions such as Classic Context Menu and End Task on Taskbar.)*
- **Privileges**: The app asks for Administrator rights when it starts (on administrator accounts). Without them (`asInvoker`) you can still launch the GUI for live telemetry, browse packages, inspect recovery logs, and run read-only CLI flags (`--version`, `--help`, `-h`, `--list-tweaks`, `--preview-tweak`). Administrator privileges are requested on demand when applying/reverting system tweaks, running ETW DXGI/D3D9 tracing, switching DNS, or installing packages.
- **Installer (`ZeroInertia-v1.0.0-setup.exe`)**: installs for all users into `Program Files`, in English or Turkish. Removal keeps changed Windows settings; use **REVERT ALL TWEAKS** first.
- **Runtime**:
  - **Self-Contained build (`ZeroInertia-v1.0.0-win-x64.zip`)**: Zero prerequisites (bundles .NET 8.0-windows runtime).
  - **Framework-Dependent build (`ZeroInertia-v1.0.0-win-x64-framework-dependent.zip`)**: Compact single-file download for machines with the **.NET 8 Desktop Runtime (x64)** already installed.

---

## Building, Packaging & Checksum Verification

Build, test, publish, and package a release archive from Windows PowerShell 5.1+:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Release.ps1
```

Outputs are generated under `dist/`:
- `dist/ZeroInertia-v1.0.0-win-x64/` — staged self-contained folder (`ZeroInertia.exe`, `ZeroInertiaModule.psm1`, `README.md`, `RELEASE_NOTES.md`, `LICENSE`, `NOTICES.md`, `SECURITY.md`, `SHA256SUMS.txt`)
- `dist/ZeroInertia-v1.0.0-win-x64.zip` & `.sha256` — self-contained portable release archive
- `dist/ZeroInertia-v1.0.0-win-x64-framework-dependent.zip` & `.sha256` — lightweight framework-dependent release archive (requires .NET 8 Desktop Runtime)
- `dist/SHA256SUMS.txt` — per-file SHA-256 checksums

### Verifying SHA-256 Checksums

```powershell
# Verify the zip archive checksum
Get-Content dist\ZeroInertia-v1.0.0-win-x64.zip.sha256
(Get-FileHash dist\ZeroInertia-v1.0.0-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()

# Verify every shipped file inside the extracted folder
Get-Content dist\ZeroInertia-v1.0.0-win-x64\SHA256SUMS.txt
Get-ChildItem dist\ZeroInertia-v1.0.0-win-x64 -File | Where-Object Name -ne 'SHA256SUMS.txt' |
    ForEach-Object { "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
```

---

## Known Boundaries & Honest Verification Scope

- **Automated verification**: The `SystemOptimizer.Tests` MSTest suite (`329` tests) passes with `0` warnings and `0` errors on clean Release build and `win-x64` publish, validating durable registry recovery/conflict protection, `SafetyCore` failure propagation & single confirmation, WCAG 2.1 contrast & zero hardcoded `#hex` token discipline, CLI/PowerShell/log-rotation hardening, service validation, and headless WPF rendering.
- **Open live-host validation**: Automated tests run against injected/isolated temporary fixtures and do not mutate live Windows hives or services. Live-host validation across online Windows 10/11 SKUs — including WinGet/Chocolatey installs, live DNS benchmarking, real NVIDIA/AMD/Intel GPU sensors, real DirectX/Vulkan games under anti-cheat titles, multi-monitor DPI scaling, and interactive screen-reader (Narrator/NVDA) testing — remains outside automated CI coverage.
- **Not signed**: The installer and the app are not signed, so Windows SmartScreen may warn. Check the SHA-256 value before running them.
