namespace SystemOptimizer.Core.RegistryOperations;

public static class PilotCommandLine
{
    private const string UsageSummary =
        "Usage: ZeroInertia.exe [--version | --help | -h | --list-tweaks | --preview-tweak <id> | --run-tweak <id> | --revert-tweak <id>]";

    private static string BuildHelpText() => string.Join(Environment.NewLine,
    [
        $"{AppVersion.ProductName} {AppVersion.Tag}",
        UsageSummary,
        "",
        "Commands:",
        "  --version                 Print product name and version.",
        "  --help, -h                Show this help text and exit codes.",
        "  --list-tweaks             List all recoverable registry tweaks (ActionId, RiskLevel, Name).",
        "  --preview-tweak <id>      Preview registry targets without modifying the system.",
        "  --run-tweak <id>          Apply a recoverable tweak with durable recovery snapshot.",
        "  --revert-tweak <id>       Restore the recorded original state for a tweak.",
        "",
        "PowerShell does not wait for this program when it is started directly. To wait and read the exit code, use",
        "  $p = Start-Process -FilePath ZeroInertia.exe -ArgumentList '--list-tweaks' -Wait -PassThru -NoNewWindow; $p.ExitCode",
        "or the functions in ZeroInertiaModule.psm1. Applying and restoring need an Administrator terminal.",
        "",
        "Exit codes:",
        "  0  Succeeded / NoChange / Read-only command completed",
        "  2  Invalid command-line arguments",
        "  3  Rejected (unsupported OS, missing elevation, or unknown/non-recoverable tweak)",
        "  4  Cancelled before completion",
        "  5  Operation failed (unchanged or rolled back)",
        "  6  Recovery required (conflict or incomplete restore preserved)"
    ]);

    public static async Task<int> RunAsync(string[] args, IEnumerable<ITweakAction> catalog,
        Action<string> write, CancellationToken cancellationToken = default)
    {
        if (args.Length == 1)
        {
            if (args[0].Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                write($"{AppVersion.ProductName} {AppVersion.Tag}");
                return 0;
            }

            if (args[0].Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                write(BuildHelpText());
                return 0;
            }

            if (args[0].Equals("--list-tweaks", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var action in catalog.OfType<IAsyncTweakAction>())
                    write($"{action.ActionId}\t{action.RiskLevel}\t{action.Name}");
                return 0;
            }
        }

        if (args.Length != 2 ||
            !(args[0].Equals("--run-tweak", StringComparison.OrdinalIgnoreCase) ||
              args[0].Equals("--revert-tweak", StringComparison.OrdinalIgnoreCase) ||
              args[0].Equals("--preview-tweak", StringComparison.OrdinalIgnoreCase)))
        {
            write(UsageSummary);
            return 2;
        }

        var candidate = catalog.OfType<IAsyncTweakAction>().FirstOrDefault(t =>
            t.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase) || t.ActionId.Equals(args[1], StringComparison.OrdinalIgnoreCase));
        if (candidate == null) { write($"Unknown or non-recoverable tweak '{args[1]}'. Use --list-tweaks."); return 3; }
        if (args[0].Equals("--preview-tweak", StringComparison.OrdinalIgnoreCase)) { write(candidate.Preview); return 0; }
        // Supplying the explicit command is consent to this recoverable tweak. No modal windows in CLI.
        bool isRun = args[0].Equals("--run-tweak", StringComparison.OrdinalIgnoreCase);
        var result = isRun ? await candidate.ApplyAsync(cancellationToken) : await candidate.RevertAsync(cancellationToken);
        write($"{result.OperationId}: {result.Outcome}: {result.Message}");
        if (result.Error != null) write("Error: " + result.Error);
        if (result.RecoveryError != null) write("Recovery: " + result.RecoveryError);
        return result.Outcome switch
        {
            OperationOutcome.Succeeded or OperationOutcome.NoChange => 0,
            OperationOutcome.Rejected => 3,
            OperationOutcome.Cancelled => 4,
            OperationOutcome.RecoveryRequired => 6,
            _ => 5
        };
    }
}
