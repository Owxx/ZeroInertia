namespace SystemOptimizer.Core.Tweaks;

/// <summary>Typed powercfg calls. Every call throws when powercfg fails.</summary>
internal sealed class PowerCfg(Func<string[], (int ExitCode, string Stdout, string Stderr)> run)
{
    internal static PowerCfg Default { get; } = new(args => ToolRunner.Run("powercfg " + args[0], "powercfg", 15_000, args));

    private string Run(params string[] args)
    {
        var (exitCode, stdout, stderr) = run(args);
        if (exitCode == 0) return stdout;
        string detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        throw new InvalidOperationException($"powercfg {args[0]} failed (exit {exitCode}): {(detail.Length == 0 ? "No error output." : detail)}");
    }

    internal string GetActiveLine() => Run("/GETACTIVESCHEME");

    internal string GetActive() => UltimatePerformanceTweak.TryExtractFirstGuid(GetActiveLine())?.ToString("D")
        ?? throw new InvalidOperationException("The active power plan could not be read.");

    internal string List() => Run("/LIST");
    internal bool Exists(string scheme) => List().Contains(scheme, StringComparison.OrdinalIgnoreCase);
    internal void SetActive(string scheme) => Run("/SETACTIVE", scheme);
    internal void Delete(string scheme) => Run("/DELETE", scheme);

    internal string Duplicate(string template) => UltimatePerformanceTweak.TryExtractFirstGuid(Run("/DUPLICATESCHEME", template))?.ToString("D")
        ?? throw new InvalidOperationException("Windows did not report the power plan it created.");

    internal (int Ac, int Dc) ReadIndices(string scheme, string subgroup, string setting)
    {
        var (ac, dc) = UsbSuspendTweak.ParsePowerSettingIndices(Run("/QUERY", scheme, subgroup, setting));
        return ac is int acValue && dc is int dcValue
            ? (acValue, dcValue)
            : throw new InvalidOperationException("The current power setting could not be read. Nothing was changed.");
    }

    internal void WriteIndices(string scheme, string subgroup, string setting, int ac, int dc)
    {
        Run("/SETACVALUEINDEX", scheme, subgroup, setting, ac.ToString());
        Run("/SETDCVALUEINDEX", scheme, subgroup, setting, dc.ToString());
        // Windows loads changed values only when the plan is activated again.
        if (GetActive().Equals(scheme, StringComparison.OrdinalIgnoreCase)) SetActive(scheme);
    }
}

internal sealed record PowerPlanClaim(string Owner, string Target, string Previous);

/// <summary>
/// Durable stack of the power plan switches made by Game Mode, Ultimate Performance and the fullscreen boost.
/// They can be undone in any order: undoing one below the top hands its previous plan to the one above it, and
/// a plan the user picked in the meantime is left alone.
/// </summary>
internal sealed class PowerPlanLedger(PowerCfg powercfg, string? directory = null)
{
    private const string StateKey = "power-plan-claims";
    private static readonly object Sync = new();
    private sealed record ClaimList(PowerPlanClaim[] Claims);

    internal static PowerPlanLedger Default { get; } = new(PowerCfg.Default);
    internal PowerCfg PowerCfg => powercfg;

    internal bool Has(string owner) => Load().Any(c => c.Owner == owner);

    /// <param name="earlierRecord">The previous plan saved by a version without this ledger. It counts only while its switch is still in place.</param>
    internal void Activate(string owner, string target, string? earlierRecord = null)
    {
        lock (Sync)
        {
            var claims = Read();
            var before = claims.ToArray();
            string active = powercfg.GetActive();
            int index = claims.FindIndex(c => c.Owner == owner);
            if (index >= 0)
            {
                if (index == claims.Count - 1 && Same(claims[index].Target, target) && Same(active, target)) return;
                Unlink(claims, index);
            }
            claims.Add(new(owner, target, index < 0 && earlierRecord != null && Same(active, target) ? earlierRecord : active));
            Save(claims);
            try { powercfg.SetActive(target); }
            catch { Save(before); throw; }
        }
    }

    /// <summary>Returns false when this owner has no recorded switch. The record is kept when switching back fails.</summary>
    internal bool Release(string owner)
    {
        lock (Sync)
        {
            var claims = Read();
            int index = claims.FindIndex(c => c.Owner == owner);
            if (index < 0) return false;
            if (index == claims.Count - 1) SwitchBack(claims[index].Target, claims[index].Previous);
            Unlink(claims, index);
            Save(claims);
            return true;
        }
    }

    /// <summary>Goes back to <paramref name="previous"/> only while <paramref name="target"/> is still the active plan.</summary>
    internal void SwitchBack(string target, string previous)
    {
        if (Same(target, previous) || !Same(powercfg.GetActive(), target)) return;
        string plans = powercfg.List();
        if (!plans.Contains(previous, StringComparison.OrdinalIgnoreCase))
            previous = TweaksEngine.BalancedScheme;
        powercfg.SetActive(previous);
    }

    private static void Unlink(List<PowerPlanClaim> claims, int index)
    {
        // When the user picked another plan in between, the later switch already remembers that plan.
        if (index + 1 < claims.Count && Same(claims[index + 1].Previous, claims[index].Target))
            claims[index + 1] = claims[index + 1] with { Previous = claims[index].Previous };
        claims.RemoveAt(index);
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private List<PowerPlanClaim> Load() => [.. TweakStateStore.Load<ClaimList>(StateKey, directory)?.Claims ?? []];
    private List<PowerPlanClaim> Read() => [.. TweakStateStore.Read<ClaimList>(StateKey, directory)?.Claims ?? []];

    private void Save(IReadOnlyCollection<PowerPlanClaim> claims)
    {
        if (claims.Count == 0) TweakStateStore.Delete(StateKey, directory);
        else TweakStateStore.Save(StateKey, new ClaimList([.. claims]), directory);
    }
}