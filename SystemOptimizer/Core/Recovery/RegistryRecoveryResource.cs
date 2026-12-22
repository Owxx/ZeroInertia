using System.IO;
using System.Text.Json;
using SystemOptimizer.Core.RegistryOperations;

namespace SystemOptimizer.Core.Recovery;

internal sealed class RegistryRecoveryResource : IRecoveryResource
{
    private readonly IRegistryValueStore _registry = new WindowsClassicMenuStore();
    public string Id => "classic-menu-default";
    public RecoveryKind Kind => RecoveryKind.RegistryValue;
    public string Target => "Registry64:HKCU\\" + ClassicMenuTarget.Key + "\\(Default)";
    public string[] DependsOn => [];
    internal static JsonElement Desired => RecoveryJson.State(new RegistryValueState(true, ClassicMenuTarget.Desired, []));
    public JsonElement Capture(RecoveryStore store) => RecoveryJson.State(_registry.Capture());

    public void Validate(JsonElement state, RecoveryStore store)
    {
        var value = RecoveryJson.Read<RegistryValueState>(state);
        if (value.MissingKeys == null || value.Exists != (value.Data != null) || value.MissingKeys.Length > 32)
            throw new InvalidDataException("Registry snapshot is incomplete.");
        _ = value.Data?.ToObject();
        string? prior = null;
        foreach (string path in value.MissingKeys)
        {
            if (string.IsNullOrEmpty(path) || !(path == ClassicMenuTarget.Key || ClassicMenuTarget.Key.StartsWith(path + "\\", StringComparison.Ordinal)) ||
                (prior != null && !path.StartsWith(prior + "\\", StringComparison.Ordinal)))
                throw new InvalidDataException("Registry snapshot cannot redirect restoration outside the pilot target.");
            prior = path;
        }
        if (value.Exists && value.MissingKeys.Length != 0) throw new InvalidDataException("Existing registry value has missing ancestors.");
    }

    public bool Matches(JsonElement current, JsonElement recorded)
    {
        var a = RecoveryJson.Read<RegistryValueState>(current);
        var b = RecoveryJson.Read<RegistryValueState>(recorded);
        return a.Exists == b.Exists && (!b.Exists || b.Data!.SameAs(a.Data));
    }

    public void Restore(JsonElement state, RecoveryStore store)
    {
        Validate(state, store);
        _registry.Restore(RecoveryJson.Read<RegistryValueState>(state));
    }
}

internal static class RecoveryCatalog
{
    internal static RecoveryPlan Get(string actionId, IMultiRegistryTree? tree = null)
    {
        if (actionId == ClassicMenuTarget.ActionId)
            return new(actionId, 1, [new(new RegistryRecoveryResource(), RegistryRecoveryResource.Desired)]);

        var spec = Tweaks.CoreRegistryCatalog.FindAnyRegisteredSpec(actionId);
        if (spec != null)
        {
            var steps = spec.Targets
                .Select((target, i) =>
                {
                    var resource = new NamedRegistryRecoveryResource($"reg-{i}", target, tree);
                    return new RecoveryStep(resource, resource.ExpectedJson);
                })
                .ToArray();
            return new(spec.ActionId, 1, steps);
        }

        throw new NotSupportedException("This action has no approved recovery definition. Its data was retained.");
    }

    internal static RecoveryPlan Validate(RecoveryManifest manifest, RecoveryStore store, IMultiRegistryTree? tree = null)
    {
        store.Validate(manifest);
        var plan = Get(manifest.ActionId, tree);
        if (plan.Version != manifest.ActionVersion || plan.Steps.Length != manifest.Resources.Length)
            throw new InvalidDataException("Recovery action version or resource count is incompatible.");
        for (int i = 0; i < plan.Steps.Length; i++)
        {
            var definition = plan.Steps[i];
            var recorded = manifest.Resources[i];
            if (recorded.Id != definition.Resource.Id || recorded.Kind != definition.Resource.Kind ||
                recorded.Target != definition.Resource.Target || !recorded.DependsOn.SequenceEqual(definition.Resource.DependsOn) ||
                !RecoveryJson.Equal(recorded.Expected, definition.Expected))
                throw new InvalidDataException("Manifest resources disagree with the compiled action definition.");
            definition.Resource.Validate(recorded.Original, store);
            definition.Resource.Validate(recorded.Expected, store);
        }
        return plan;
    }

    /// <summary>
    /// Builds the restore steps from the record itself, so a tweak that was changed or removed later can still be undone.
    /// Targets are limited to values a released version has written; nothing else in the record can choose where to write.
    /// </summary>
    internal static RecoveryPlan ForRestore(RecoveryManifest manifest, RecoveryStore store, IMultiRegistryTree? tree = null)
    {
        store.Validate(manifest);
        var steps = manifest.Resources.Select(record =>
        {
            var target = KnownRegistryTargets.Find(record.Target);
            if (target == null || record.Kind != RecoveryKind.RegistryValue || record.DependsOn.Length != 0)
                throw new InvalidDataException($"The record names a target this app does not restore: {record.Target}");
            var resource = new NamedRegistryRecoveryResource(record.Id, target, tree);
            resource.Validate(record.Original, store);
            resource.Validate(record.Expected, store);
            return new RecoveryStep(resource, record.Expected);
        }).ToArray();
        return new(manifest.ActionId, manifest.ActionVersion, steps);
    }

    internal static string DisplayName(string actionId) => actionId == ClassicMenuTarget.ActionId
        ? "Classic Context Menu"
        : Tweaks.CoreRegistryCatalog.FindAnyRegisteredSpec(actionId)?.Name ?? actionId;
}
