using System.Text.Json;
using System.IO;

namespace SystemOptimizer.Core.Recovery;

public enum RecoveryStage { Prepared, Executing, Applied, Restoring, Restored, RecoveryRequired }
public enum ResourceStage { Captured, MayHaveChanged, Applied, Restoring, Restored, Conflict }
public enum RecoveryKind { RegistryValue, File, Directory, Service, PowerSetting }

public sealed record RecoveryResourceRecord(string Id, RecoveryKind Kind, string Target,
    string[] DependsOn, JsonElement Original, JsonElement Expected, ResourceStage Stage);

public sealed record RecoveryManifest(int SchemaVersion, Guid OperationId, string ActionId,
    int ActionVersion, string Identity, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt,
    RecoveryStage Stage, RecoveryResourceRecord[] Resources, string? PrimaryError = null,
    string? RecoveryError = null, string? LegacyJournalSha256 = null);

public sealed record RecoverySummary(Guid OperationId, string ActionId, DateTimeOffset StartedAt,
    RecoveryStage Stage, string? PrimaryError, string? RecoveryError);

public sealed record RecoveryInspection(IReadOnlyList<RecoverySummary> Operations, string? Error)
{
    public string Description => Error != null ? "Recovery data needs review: " + Error :
        Operations.Any(o => o.Stage is RecoveryStage.Prepared or RecoveryStage.Executing or
            RecoveryStage.Restoring or RecoveryStage.RecoveryRequired)
        ? "An incomplete operation needs explicit restoration. No system change was made during startup." :
        Operations.Any(o => o.Stage == RecoveryStage.Applied)
        ? "A recorded application change is available to restore." : "No active recovery operation was found.";
}

// Descriptors are supplied by compiled action code, never reconstructed from imported manifests.
internal interface IRecoveryResource
{
    string Id { get; }
    RecoveryKind Kind { get; }
    string Target { get; }
    string[] DependsOn { get; }
    JsonElement Capture(RecoveryStore store);
    void Validate(JsonElement state, RecoveryStore store);
    bool Matches(JsonElement current, JsonElement recorded);
    bool CanRestore(JsonElement current, JsonElement original, JsonElement expected)
        => Matches(current, original) || Matches(current, expected);
    bool PrepareRestore(JsonElement original, RecoveryStore store) => false;
    void Restore(JsonElement state, RecoveryStore store);
}

internal sealed record RecoveryStep(IRecoveryResource Resource, JsonElement Expected);
internal sealed record RecoveryPlan(string ActionId, int Version, RecoveryStep[] Steps);

internal static class RecoveryJson
{
    internal static readonly JsonSerializerOptions Options = new() { WriteIndented = true, MaxDepth = 32 };
    internal static JsonElement State<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    internal static T Read<T>(JsonElement state) => state.Deserialize<T>(Options)
        ?? throw new InvalidDataException("Recovery state is missing or incompatible.");
    internal static bool Equal(JsonElement a, JsonElement b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
