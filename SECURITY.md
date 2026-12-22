# Security Policy — Zero Inertia

## Elevation & Privilege Model

- `ZeroInertia.exe` ships with `<requestedExecutionLevel level="asInvoker" />`. On administrator accounts the app window restarts itself as Administrator at launch, after the Windows prompt. Declining it opens the app in standard mode.
- Read-only CLI commands (`--version`, `--help`, `-h`, `--list-tweaks`, `--preview-tweak <id>`) and read-only Dashboard monitoring run without Administrator privileges.
- System-mutating actions (HKLM registry/service tweaks, DNS switching, ETW DXGI/D3D9 frame tracing) require Administrator privileges and prompt for explicit elevation (`Restart as Administrator`) and confirmation through `SafetyCore`.

## Safety & Recovery Guarantees

- **53 pure-registry tweaks** execute through `GroupedRecoveryCoordinator` and `MultiRegistryExecutor` using versioned, SHA-256 checksummed operation manifests under `%LOCALAPPDATA%\ZeroInertia\recovery\`, pre-write snapshots, post-write verification, automatic rollback on failure, and external-conflict protection (exit code `6` when another tool modified a value).
- **Structured audit log**: All system-mutating actions are logged atomically to the per-user `%LOCALAPPDATA%\ZeroInertia\audit\audit_log.json` with reparse-point validation, size caps (2,000 entries / 4 MiB), and bounded retry on transient file locks.
- **Anti-cheat-safe overlay**: In-game FPS tracing uses passive Windows ETW DXGI/D3D9 `Present` events rather than DLL injection or process memory hooking.
- **Zero hidden telemetry**: Zero Inertia collects no analytics or telemetry. Outbound network calls occur only when explicitly triggered by the user (DNS ping benchmarks, WinGet/Chocolatey installs, or opt-in package icon downloads).

## Verifying Release Integrity

Before running any downloaded release archive, verify its SHA-256 checksum against the published `SHA256SUMS.txt` and `.sha256` files:

```powershell
Get-FileHash ZeroInertia-v1.0.0-win-x64.zip -Algorithm SHA256
Get-FileHash ZeroInertia.exe -Algorithm SHA256
```

## Reporting a Vulnerability

If you discover a security vulnerability, privilege-escalation bug, command-injection vector, or unsafe registry/file mutation, please report it privately through the repository's GitHub Security Advisories page rather than opening a public issue. Include reproduction steps, Windows build number, and `ZeroInertia --version` output.
