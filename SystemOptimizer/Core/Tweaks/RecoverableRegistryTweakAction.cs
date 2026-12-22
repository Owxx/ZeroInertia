using System.Diagnostics;
using System.IO;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;

namespace SystemOptimizer.Core.Tweaks;

/// <summary>
/// A registry tweak that is applied and restored through the durable recovery store.
/// </summary>
/// <param name="spec">Name, text and ActionId of this tweak.</param>
/// <param name="owner">
/// Set when another tweak changes the same registry values. This one then applies and restores the owner's values
/// and recovery record, so both show the same state and either one can undo the other.
/// </param>
public abstract class RecoverableRegistryTweakAction(RegistryTweakSpec spec, RegistryTweakSpec? owner = null) : IAsyncTweakAction
{
    public RegistryTweakSpec Spec => spec;
    // A record under this tweak's own ActionId comes from a version in which it had its own values.
    internal RegistryTweakSpec EffectiveSpec => owner == null || RegistryTweakRecords.Has(spec.ActionId) ? spec : owner;
    public string Name => spec.Name;
    public string ActionId => spec.ActionId;
    public string Description => spec.Description;
    public string Category => spec.Category;
    public string Preview => (EffectiveSpec with { Name = spec.Name, ActionId = spec.ActionId, Description = spec.Description }).BuildPreview();
    public bool IsSecuritySensitive => spec.IsSecuritySensitive;
    public RiskTier RiskLevel => spec.RiskLevel;
    public bool IsApplied => MultiRegistryExecutor.IsSpecApplied(EffectiveSpec);
    public bool HasRecordedState => RegistryTweakRecords.Has(EffectiveSpec.ActionId);

    public IEnumerable<string> GetModifiedRegistryKeys() =>
        EffectiveSpec.Targets.Select(t => t.FullDisplayPath).Distinct(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
    public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
    public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();

    public Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        string? conflict = FindConflict(EffectiveSpec, RegistryTweakRecords.Active());
        return conflict == null
            ? SafetyCore.ExecuteRegistryTweakAsync(EffectiveSpec, restore: false, cancellationToken)
            : Task.FromResult(new TweakOperationResult(null, OperationOutcome.Rejected,
                $"{Name} changes the same Windows settings as {conflict}. Revert {conflict} first, then try again.") { ActionId = ActionId });
    }

    public Task<TweakOperationResult> RevertAsync(CancellationToken cancellationToken = default)
        => SafetyCore.ExecuteRegistryTweakAsync(EffectiveSpec, restore: true, cancellationToken);

    public void Apply() => throw new InvalidOperationException("Await ApplyAsync through SafetyCore.");
    public void Revert() => throw new InvalidOperationException("Await RevertAsync through SafetyCore.");

    /// <summary>Name of an applied tweak that holds one of these registry values, or null.</summary>
    internal static string? FindConflict(RegistryTweakSpec spec, IEnumerable<RecoveryManifest> active)
    {
        var targets = spec.Targets.Select(t => t.RecoveryTarget).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var other = active.FirstOrDefault(m => m.ActionId != spec.ActionId && m.Resources.Any(r => targets.Contains(r.Target)));
        return other == null ? null : CoreRegistryCatalog.FindAnyRegisteredSpec(other.ActionId)?.Name ?? other.ActionId;
    }
}

/// <summary>Which registry tweaks this app applied and has not restored yet.</summary>
internal static class RegistryTweakRecords
{
    private static readonly object Sync = new();
    private static string? _stamp;
    private static RecoveryManifest[] _active = [];

    /// <summary>True when the last read failed, so a missing record proves nothing.</summary>
    internal static bool ReadFailed { get; private set; }

    internal static bool Has(string actionId) => Active().Any(m => m.ActionId == actionId);

    /// <summary>Every tweak asks this at startup, so manifests are read again only when their files changed.</summary>
    internal static RecoveryManifest[] Active()
    {
        try
        {
            var store = RecoveryStore.CreateDefault();
            var folder = new DirectoryInfo(Path.Combine(store.Root, "operations"));
            string stamp = folder.FullName + (folder.Exists
                ? string.Concat(folder.EnumerateFiles("*.json").Select(f => $"|{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"))
                : "");
            lock (Sync)
            {
                if (stamp != _stamp)
                {
                    _active = store.ReadAll().Where(m => m.Stage != RecoveryStage.Restored).ToArray();
                    _stamp = stamp;
                }
                ReadFailed = false;
                return _active;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Recovery records could not be read: {ex.Message}");
            ReadFailed = true;
            return [];
        }
    }
}
