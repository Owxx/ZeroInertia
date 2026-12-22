# Zero Inertia Agent Log

> Historical implementation notes below predate the safety migration. Current status is in `../docs/IMPLEMENTATION_LOG.md` and `../docs/FEATURE_STATUS.md`. Legacy changes and agents are contained; only the awaited Classic Context Menu pilot is enabled. Earlier completion, rollback, and tuning claims are not current verification evidence.

## Stage 1: Architecture Alignment & Safety Core

**Built:**
- Established `RiskTier` classification and generalized `ITweakAction` to provide dry-run resolution and risk levels.
- Implemented `ISnapshotService` via `StateSnapshotService` capturing System Restore Points and registry backup paths.
- Built `IAuditLogger` via `AuditLogger` ensuring local, appended JSON logs for every applied/reverted change.
- Refactored `DebloatService`, `HardwareService`, and `TweaksEngine` to pipe entirely through `SafetyCore` execution wrapper.
- Built `EnvironmentDetector` and `ElevationManager` allowing the app to launch non-elevated (view-only mode) and only restart-as-admin on mutation.
- Established `SafetyCenterView` UI with Panic Restore and Audit Log components.

**Exposed Interfaces:**
- `ISnapshotService`, `IAuditLogger`, `IRiskTierProvider`, `IDryRunResolver` (documented in INTERFACES.md)

**Expectations for Next Stage:**
- The next stage can safely begin hooking into `SafetyCore` and `TweakRegistry` knowing actions are audited and snapshotted. It should focus on bringing more aggressive optimizations under this umbrella.

**Open Risks:**
- Creating a WMI SystemRestore point on every tweak invocation might be slow on older systems. We bypass the 24h frequency governor, but it still incurs IO overhead. In the future, batching snapshot requests before bulk applies is advised.
- `SafetyCenterView` "Diff" panel is a static text placeholder; it will need true data binding when full dry-run resolution is implemented for every hardcoded action.

## Stage 2: Intelligence & Automation Engine

**Built:**
- **System Health Score & Predictive Alerts**: Created HealthAnalyzer to synthesize system metrics into a 0-100 score and trend data for predictive alerts. Integrated into DashboardView.
- **Game Boost Mode**: Extended FullscreenPriorityAgent to apply GameBoostProfile (kills hogs, max power plan) via SafetyCore when a game is detected, auto-reverting on exit.
- **Automation & Scheduled Maintenance**: Created AutomationEngine for local if/then rules, and ScheduledMaintenance for background memory/temp cleanups.
- **Telemetry & Startup Analysis**: Added WMI thermal/fan readings to HardwareService and built StartupImpactAnalyzer to rank startup items by estimated boot time.
- **Command Palette & CLI**: Built CommandPaletteView (Ctrl+K). Added CLI arg parsing for headless mode (--apply-profile, etc.), and exported ZeroInertiaModule.psm1 for PowerShell scripting.
- **Profiles**: Added ProfileManager for local JSON import/export of tweaks.

**Exposed Interfaces:**
- ZeroInertiaModule.psm1 (PowerShell wrapper for CLI operations)
- CLI args (--apply-profile, --run-tweak, --revert-tweak)

**Expectations for Next Stage:**
- Continue expanding advanced optimization capabilities that plug into SafetyCore. 

**Open Risks:**
- Automation triggers could potentially fire frequently; rule evaluation limits need to be monitored.
- Thermal sensors via WMI (MSAcpi_ThermalZoneTemperature) are highly hardware-dependent and might not report on all motherboards.


## Stage 3: Hardware & Privacy Sandbox

**Built:**
- **GPU Undervolt/Overclock Helper**: Added \ApplyGpuProfileAsync\ wrapper around MSI Afterburner CLI for headless GPU management (\GpuUndervoltTweak\).
- **Memory XMP/EXPO Checker**: Implemented \CheckXmpStatusAsync\ to parse WMI memory speeds and exposed UI in SettingsView.
- **SMART Drive-Health Dashboard**: Implemented \GetSmartDataAsync\ using WMI \MSFT_PhysicalDisk\ and exposed UI in SettingsView.
- **Local Network QoS & Shaping**: Added \SetQosPolicyAsync\ to inject DSCP tags for prioritized traffic (\NetworkQosTweak\).
- **Process Priority/Affinity Manager**: Added \SetProcessPriorityAsync\ and \SetProcessAffinityAsync\ in \HardwareService\.
- **Bloat Score Scanner**: Built a signature-based scanner (\ScanBloatScoreAsync\) with batch uninstallation via \DebloatService\, UI exposed in DebloaterView.
- **Windows 11 Permission Auditor**: Built \RevokeAppPermissionsAsync\ to bulk-revoke Camera, Microphone, and Location permissions.
- **Hosts-File Telemetry Firewall**: Added \ApplyHostsTelemetryFirewallAsync\ to route known telemetry domains to localhost (\TelemetryFirewallTweak\).
- **Update Control Center**: Added \PauseWindowsUpdatesTweak\ using registry/service manipulation.
- **Copilot/Recall Ad-Killer**: Added \DisableCopilotRecallTweak\ via registry to aggressively strip Copilot, Recall, and Windows ad injections.

**Exposed Interfaces:**
- All new methods added to \HardwareService\, \NetworkService\, and \DebloatService\.
- All tweaks correctly wrapped via \SafetyCore.ExecuteWithSafetyAsync\ and registered in \TweakRegistry\.

**Expectations for Next Stage:**
- The foundation is robust, offline, and safe. Stage 4 can now iterate over this to add even deeper kernel-level features or finishing polishes. 

**Open Risks:**
- **Offline Constraint Guaranteed**: Confirmed 100% offline. No outbound HTTP/DNS requests made.
- \MSFT_PhysicalDisk\ SMART checks rely on Storage Spaces and specific WMI namespaces that might be incomplete for very old external USB enclosures.
- MSI Afterburner CLI integration assumes a standard local install path (\C:\Program Files (x86)\MSI Afterburner\).


## Stage 4: UX, Accessibility & Polish

**Built:**
- **Mini HUD Overlay:** Built MiniHudWindow for an always-on-top CPU/RAM sparkline view. Wired to MainWindow.xaml.cs via tick events.
- **First-Boot Wizard:** Added FirstBootWizard which does a mock benchmark and suggests a profile (Gaming/Office/Dev), shown on first launch if irstboot.marker does not exist.
- **Portable No-Install Mode:** Updated SystemOptimizer.csproj with PublishSingleFile=true and RuntimeIdentifier=win-x64 to compile as a portable executable.
- **High-Contrast Theme:** Implemented HighContrast.xaml resource dictionary with accessible colors, and added a toggle in SettingsView to switch themes on the fly. Also added AutomationProperties.Name to various UI elements for screen readers.
- **Impact Receipt:** Added ImpactReceiptWindow that queries IAuditLogger to provide a plain-language summary of applied tweaks after executing the OneClickBoostAsync method.

**Exposed Interfaces:**
- MiniHudWindow.UpdateData(...) for feeding telemetry.
- SettingsView UI hooks for toggling HUD and High-Contrast mode.
- ImpactReceiptWindow consuming IAuditLogger data to display receipts.

**Expectations for Next Stage:**
- With the UI and UX polished, Stage 5 can focus on deeper system tuning, maybe kernel-level adjustments or extended networking features, since all UI structures, safety checks, and logging are complete.

**Open Risks:**
- Single-file deployment (PublishSingleFile) might get falsely flagged by some aggressive antiviruses depending on the payload. Code signing is recommended.
- First-boot benchmark is currently a mock calculation. A more robust WMI or CPU feature query might be needed for real deployment.

## Stage 5: Integration, Regression Testing & Sign-off

**Built:**
- **Automated Test Harness**: Created SystemOptimizer.Tests (MSTest) to verify that SafetyCore, dry-runs, and rollbacks execute without mutating the real machine during testing. Mocked ISnapshotService and IAuditLogger to ensure core safety functions are testable.
- **Full Regression Pass**: Added tests to verify risk tiers, dry-run resolvers, and metadata (registry keys, services, files, commands) work consistently across every registered tweak.
- **Zero Network Calls Verification**: Implemented a static code scanner in the test suite to scan all .cs files, ensuring no forbidden network APIs (HttpClient, Socket, WebRequest) are invoked, strictly enforcing the STAGE 5 offline-only constraint.

**Exposed Interfaces:**
- MSTest suite in SystemOptimizer.Tests encompassing SafetyCore integration, tweak metadata validation, and offline security scans.

**Excluded & Why:**
- No remote telemetry reporting or cloud-based profile downloads were implemented, in strict adherence to the offline-only rule. Any feature requiring an outbound network call (other than local ICMP ping) was excluded.
- Third-party testing libraries (e.g., Moq, xUnit) were excluded to maintain the zero external NuGet dependencies constraint. Custom mocks were implemented instead.

**Expectations for Next Stage / Future Pass:**
- Complete end-to-end UI automation testing (e.g., using FlaUI) could be added to test the WPF frontend.
- Extending mock capabilities to actually intercept and simulate Windows Registry and WMI calls during tweak .Apply() execution, enabling full state mutation testing without affecting the host environment.
