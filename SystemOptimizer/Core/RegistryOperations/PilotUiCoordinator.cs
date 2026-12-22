namespace SystemOptimizer.Core.RegistryOperations;

public sealed record PilotUiResult(TweakOperationResult? Operation, bool? IsApplied, string Message, bool Success);

// Application orchestration only; confirmation and rendering remain with the WPF shell.
// Actions still execute their existing SafetyCore path.
public sealed class PilotUiCoordinator(Func<IEnumerable<ITweakAction>> catalog)
{
    private int _busy;

    public async Task<PilotUiResult> RunAsync(string name, bool restore,
        Func<IAsyncTweakAction, bool, Task<bool>> confirm, Action<string> progress,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return new(null, null, "Another change is already in progress.", false);
        try
        {
            var pilot = catalog().OfType<IAsyncTweakAction>().FirstOrDefault(t =>
                t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || t.ActionId.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (pilot == null) return new(null, null, $"Unknown or non-recoverable tweak '{name}'.", false);
            if (!await confirm(pilot, restore)) return new(null, null, "Cancelled before execution.", false);
            progress(restore ? "Restoring original registry state…" : "Backing up and applying registry change…");
            var result = restore ? await pilot.RevertAsync(cancellationToken) : await pilot.ApplyAsync(cancellationToken);
            string message = result.Message + (result.Error == null ? "" : " Error: " + result.Error) +
                (result.RecoveryError == null ? "" : " Recovery: " + result.RecoveryError);
            bool actual;
            try { actual = pilot.IsApplied; }
            catch (Exception error)
            {
                return new(result, null, message + " Current state could not be read: " + error.Message, false);
            }
            return new(result, actual, message, result.Success && (restore ? !actual : actual));
        }
        catch (Exception error) { return new(null, null, "The change could not complete: " + error.Message, false); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }
}
