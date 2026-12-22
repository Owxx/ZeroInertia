using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.RegistryOperations;

public sealed record RegistryValueTarget(
    RegistryHive Hive,
    string SubKey,
    string ValueName,
    RegistryValueData? DesiredValue)
{
    public string HivePrefix => Hive switch
    {
        RegistryHive.CurrentUser => "HKCU",
        RegistryHive.LocalMachine => "HKLM",
        RegistryHive.Users => "HKU",
        _ => Hive.ToString()
    };

    public string DisplayValueName => string.IsNullOrEmpty(ValueName) ? "(Default)" : ValueName;
    public string FullDisplayPath => $"{HivePrefix}\\{SubKey}\\{DisplayValueName}";
    public string RecoveryTarget => $"Registry64:{HivePrefix}\\{SubKey}\\{DisplayValueName}";
}

public sealed record RegistryTweakSpec(
    string ActionId,
    string Name,
    string Description,
    string Category,
    RiskTier RiskLevel,
    bool IsSecuritySensitive,
    RegistryValueTarget[] Targets,
    string[] Presets,
    bool BroadcastShellChange = false,
    bool RequiresRestart = false,
    int MinWindowsBuild = 0)
{
    public string BuildPreview()
    {
        var lines = new List<string>
        {
            $"{Name} ({ActionId})",
            Description,
            "",
            $"Registry targets ({Targets.Length}):"
        };
        foreach (var t in Targets.Take(8))
        {
            string op = t.DesiredValue == null
                ? "Delete value"
                : $"Set {t.DesiredValue.Kind} = {FormatValue(t.DesiredValue)}";
            lines.Add($"• {t.FullDisplayPath} → {op}");
        }
        if (Targets.Length > 8)
            lines.Add($"• … and {Targets.Length - 8} more registry value(s).");
        lines.Add("");
        lines.Add("All original values, value types, and missing parent keys are captured durably before writing. Explorer is never terminated.");
        if (RequiresRestart)
            lines.Add("A sign-out or restart may be required for Windows to apply this setting.");
        return string.Join("\n", lines);
    }

    private static string FormatValue(RegistryValueData data) => data.Kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => $"\"{data.Text}\"",
        RegistryValueKind.DWord or RegistryValueKind.QWord => data.Number.ToString(),
        RegistryValueKind.Binary or RegistryValueKind.None => $"[{data.Bytes?.Length ?? 0} bytes]",
        RegistryValueKind.MultiString => $"[{data.Strings?.Length ?? 0} strings]",
        _ => data.Kind.ToString()
    };
}

public interface IMultiRegistryTree
{
    bool KeyExists(RegistryHive hive, string subKey);
    RegistryValueData? ReadValue(RegistryHive hive, string subKey, string valueName);
    void WriteValue(RegistryHive hive, string subKey, string valueName, RegistryValueData data);
    void DeleteValue(RegistryHive hive, string subKey, string valueName);
    void DeleteKeyIfEmpty(RegistryHive hive, string subKey);
}

public sealed class WindowsMultiRegistryTree : IMultiRegistryTree
{
    private static RegistryKey OpenRoot(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    public bool KeyExists(RegistryHive hive, string subKey)
    {
        using var root = OpenRoot(hive);
        using var key = root.OpenSubKey(subKey, writable: false);
        return key != null;
    }

    public RegistryValueData? ReadValue(RegistryHive hive, string subKey, string valueName)
    {
        using var root = OpenRoot(hive);
        using var key = root.OpenSubKey(subKey, writable: false);
        if (key == null) return null;
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)) return null;
        object? raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw == null) return null;
        return RegistryValueData.FromObject(raw, key.GetValueKind(valueName));
    }

    public void WriteValue(RegistryHive hive, string subKey, string valueName, RegistryValueData data)
    {
        using var root = OpenRoot(hive);
        using var key = root.CreateSubKey(subKey, writable: true)
            ?? throw new IOException($"Could not open registry key '{hive}\\{subKey}' for writing.");
        key.SetValue(valueName, data.ToObject(), data.Kind);
        key.Flush();
    }

    public void DeleteValue(RegistryHive hive, string subKey, string valueName)
    {
        using var root = OpenRoot(hive);
        using var key = root.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public void DeleteKeyIfEmpty(RegistryHive hive, string subKey)
    {
        using var root = OpenRoot(hive);
        bool empty;
        using (var key = root.OpenSubKey(subKey, writable: false))
            empty = key != null && key.ValueCount == 0 && key.SubKeyCount == 0;
        if (empty) root.DeleteSubKey(subKey, throwOnMissingSubKey: false);
    }
}

internal sealed class NamedRegistryRecoveryResource(string id, RegistryValueTarget target, IMultiRegistryTree? tree = null) : IRecoveryResource
{
    private readonly IMultiRegistryTree _tree = tree ?? new WindowsMultiRegistryTree();
    public string Id => id;
    public RecoveryKind Kind => RecoveryKind.RegistryValue;
    public string Target => target.RecoveryTarget;
    public string[] DependsOn => [];

    internal RegistryValueState CaptureState()
    {
        var missing = new List<string>();
        string current = "";
        foreach (var segment in target.SubKey.Split('\\'))
        {
            current = current.Length == 0 ? segment : current + "\\" + segment;
            if (!_tree.KeyExists(target.Hive, current)) missing.Add(current);
        }
        var data = _tree.ReadValue(target.Hive, target.SubKey, target.ValueName);
        return new(data != null, data, missing.ToArray());
    }

    internal RegistryValueState ExpectedState => target.DesiredValue == null
        ? new(false, null, [])
        : new(true, target.DesiredValue, []);

    internal JsonElement ExpectedJson => RecoveryJson.State(ExpectedState);

    public JsonElement Capture(RecoveryStore store) => RecoveryJson.State(CaptureState());

    public void Validate(JsonElement state, RecoveryStore store)
    {
        var value = RecoveryJson.Read<RegistryValueState>(state);
        if (value.MissingKeys == null || value.Exists != (value.Data != null) || value.MissingKeys.Length > 32)
            throw new InvalidDataException("Registry snapshot is incomplete.");
        _ = value.Data?.ToObject();
        string? prior = null;
        foreach (string path in value.MissingKeys)
        {
            if (string.IsNullOrEmpty(path) ||
                !(path.Equals(target.SubKey, StringComparison.OrdinalIgnoreCase) ||
                  target.SubKey.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) ||
                (prior != null && !path.StartsWith(prior + "\\", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Registry snapshot cannot redirect restoration outside the declared target.");
            prior = path;
        }
        if (value.Exists && value.MissingKeys.Length != 0)
            throw new InvalidDataException("Existing registry value cannot list missing ancestors.");
    }

    public bool Matches(JsonElement current, JsonElement recorded)
    {
        var a = RecoveryJson.Read<RegistryValueState>(current);
        var b = RecoveryJson.Read<RegistryValueState>(recorded);
        return StatesMatch(a, b);
    }

    /// <summary>
    /// Windows writes the current Num Lock state here at every sign-out. A different value is then not a change by
    /// the user or another app, so it must not block a restore.
    /// </summary>
    internal bool IsRewrittenByWindows =>
        target.ValueName.Equals("InitialKeyboardIndicators", StringComparison.OrdinalIgnoreCase);

    public bool CanRestore(JsonElement current, JsonElement original, JsonElement expected) =>
        IsRewrittenByWindows || Matches(current, original) || Matches(current, expected);

    internal static bool StatesMatch(RegistryValueState a, RegistryValueState b) =>
        a.Exists == b.Exists && (!b.Exists || b.Data!.SameAs(a.Data));

    internal void ApplyTarget()
    {
        if (target.DesiredValue == null)
            _tree.DeleteValue(target.Hive, target.SubKey, target.ValueName);
        else
            _tree.WriteValue(target.Hive, target.SubKey, target.ValueName, target.DesiredValue);
    }

    public void Restore(JsonElement state, RecoveryStore store)
    {
        Validate(state, store);
        var original = RecoveryJson.Read<RegistryValueState>(state);
        if (original.Exists)
        {
            _tree.WriteValue(target.Hive, target.SubKey, target.ValueName,
                original.Data ?? throw new InvalidDataException("Missing original registry value."));
        }
        else
        {
            _tree.DeleteValue(target.Hive, target.SubKey, target.ValueName);
            foreach (string path in original.MissingKeys.Reverse())
                _tree.DeleteKeyIfEmpty(target.Hive, path);
        }
    }
}

public static class ShellChangeNotifier
{
    private const int HWND_BROADCAST = 0xffff;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
        uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    public static void BroadcastNonDestructive()
    {
        try
        {
            _ = SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, UIntPtr.Zero,
                "ImmersiveColorSet", SMTO_ABORTIFHUNG, 1000, out _);
            _ = SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, UIntPtr.Zero,
                "Environment", SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Shell broadcast notice: {ex.Message}");
        }
    }
}

public sealed class MultiRegistryExecutor
{
    private readonly RegistryTweakSpec _spec;
    private readonly IMultiRegistryTree _tree;
    private readonly RecoveryStore _store;
    private readonly IAuditLogger _audit;
    private readonly Func<bool> _isSupported;
    private readonly Func<bool> _isElevated;
    private readonly Action _broadcastShell;

    internal MultiRegistryExecutor(
        RegistryTweakSpec spec,
        IMultiRegistryTree tree,
        RecoveryStore store,
        IAuditLogger audit,
        Func<bool> isSupported,
        Func<bool> isElevated,
        Action? broadcastShell = null)
    {
        _spec = spec;
        _tree = tree;
        _store = store;
        _audit = audit;
        _isSupported = isSupported;
        _isElevated = isElevated;
        _broadcastShell = broadcastShell ?? ShellChangeNotifier.BroadcastNonDestructive;
    }

    public static MultiRegistryExecutor Create(
        RegistryTweakSpec spec,
        IMultiRegistryTree tree,
        string recoveryRoot,
        string identity,
        IAuditLogger audit,
        Func<bool> isSupported,
        Func<bool> isElevated,
        Action? broadcastShell = null) =>
        new(spec, tree, new RecoveryStore(recoveryRoot, identity), audit, isSupported, isElevated, broadcastShell);

    public static bool IsSpecApplied(RegistryTweakSpec spec, IMultiRegistryTree? tree = null)
    {
        var effectiveTree = tree ?? new WindowsMultiRegistryTree();
        foreach (var target in spec.Targets)
        {
            var res = new NamedRegistryRecoveryResource("probe", target, effectiveTree);
            if (!NamedRegistryRecoveryResource.StatesMatch(res.CaptureState(), res.ExpectedState))
                return false;
        }
        return spec.Targets.Length > 0;
    }

    public async Task<TweakOperationResult> ExecuteAsync(bool restore, CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try { await SafetyCore.RecoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return new(null, OperationOutcome.Cancelled, "Cancelled before execution.")
            { ActionId = _spec.ActionId, StartedAt = startedAt, CompletedAt = DateTimeOffset.UtcNow };
        }
        try
        {
            var result = await Task.Run(() => Execute(restore, cancellationToken)).ConfigureAwait(false);
            return result with { ActionId = _spec.ActionId, StartedAt = startedAt, CompletedAt = DateTimeOffset.UtcNow };
        }
        finally { SafetyCore.RecoveryGate.Release(); }
    }

    private NamedRegistryRecoveryResource[] BuildResources() =>
        _spec.Targets.Select((t, i) => new NamedRegistryRecoveryResource($"reg-{i}", t, _tree)).ToArray();

    private TweakOperationResult Execute(bool restore, CancellationToken token)
    {
        if (!_isSupported())
            return Result(null, OperationOutcome.Rejected, $"{_spec.Name} is not supported on this Windows build.");
        if (!_isElevated())
            return Result(null, OperationOutcome.Rejected, "Administrator privileges are required.");
        if (token.IsCancellationRequested)
            return Result(null, OperationOutcome.Cancelled, "Cancelled before execution.");

        if (restore)
            return new GroupedRecoveryCoordinator(_store, _audit, _tree, _broadcastShell).RestoreLatest(_spec.ActionId);

        try
        {
            using var lease = _store.AcquireLease();
            return ExecuteApply(token);
        }
        catch (OperationCanceledException)
        {
            return Result(null, OperationOutcome.Cancelled, "Cancelled before execution.");
        }
        catch (Exception ex)
        {
            return Result(null, OperationOutcome.FailedUnchanged,
                "Preflight/storage failed; no registry change was started.", error: ex.Message);
        }
    }

    private TweakOperationResult ExecuteApply(CancellationToken token)
    {
        var resources = BuildResources();
        var existingAll = _store.ReadAll();
        var active = existingAll.LastOrDefault(m => m.ActionId == _spec.ActionId && m.Stage != RecoveryStage.Restored);
        if (active != null)
        {
            var changed = resources.Where(r => !NamedRegistryRecoveryResource.StatesMatch(r.CaptureState(), r.ExpectedState)).ToArray();
            if (active.Stage == RecoveryStage.Applied && changed.Length == 0)
                return Result(active.OperationId, OperationOutcome.NoChange,
                    $"{_spec.Name} is already applied; the original recovery baseline was preserved.", restart: _spec.RequiresRestart);
            if (active.Stage == RecoveryStage.Applied && changed.All(r => r.IsRewrittenByWindows))
            {
                foreach (var resource in changed) resource.ApplyTarget();
                return Result(active.OperationId, OperationOutcome.Succeeded,
                    $"{_spec.Name} applied again. Windows had changed it at sign-out. The first saved values are kept for revert.", restart: _spec.RequiresRestart);
            }
            string? unresolved = RecoveryClosure.CloseIfNothingToUndo(active, _store, _audit, _tree);
            if (unresolved != null) return Result(active.OperationId, OperationOutcome.RecoveryRequired, unresolved);
        }

        if (resources.All(r => NamedRegistryRecoveryResource.StatesMatch(r.CaptureState(), r.ExpectedState)))
        {
            return Result(null, OperationOutcome.NoChange,
                $"{_spec.Name} already matches the desired registry state outside Zero Inertia; no change or recovery ownership was recorded.");
        }

        var plan = new RecoveryPlan(_spec.ActionId, 1,
            resources.Select(r => new RecoveryStep(r, r.ExpectedJson)).ToArray());

        RecoveryManifest? manifest = null;
        var touchedIndices = new List<int>();
        try
        {
            manifest = RecoveryPreparation.Capture(plan, _store, _audit, token);
            token.ThrowIfCancellationRequested();

            manifest = Save(manifest with { Stage = RecoveryStage.Executing });
            for (int i = 0; i < resources.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                manifest = SaveResource(manifest, i, ResourceStage.MayHaveChanged);
                touchedIndices.Add(i);
                resources[i].ApplyTarget();
                if (!NamedRegistryRecoveryResource.StatesMatch(resources[i].CaptureState(), resources[i].ExpectedState))
                    throw new IOException($"Applied value could not be verified for {resources[i].Target}.");
                manifest = SaveResource(manifest, i, ResourceStage.Applied);
            }

            token.ThrowIfCancellationRequested();
            manifest = Save(manifest with { Stage = RecoveryStage.Applied });
            // The change and its undo record are both durable here, so a failed log line must not roll them back.
            string auditNote = "";
            try
            {
                _audit.LogAction(_spec.ActionId, _spec.RiskLevel,
                    $"{manifest.OperationId}: applied and verified ({resources.Length} value(s))", "Original", "Applied");
            }
            catch (Exception auditError)
            {
                System.Diagnostics.Debug.WriteLine(auditError);
                auditNote = " The change log could not be updated.";
            }

            if (_spec.BroadcastShellChange) _broadcastShell();

            string suffix = _spec.RequiresRestart
                ? " Sign out or restart Windows for full effect."
                : (_spec.BroadcastShellChange ? " Shell change notification broadcast (Explorer was not restarted)." : "");
            return Result(manifest.OperationId, OperationOutcome.Succeeded,
                $"{_spec.Name} applied and verified.{suffix}{auditNote}",
                touched: _spec.Targets.Select(t => t.FullDisplayPath).ToArray(),
                restart: _spec.RequiresRestart);
        }
        catch (Exception error)
        {
            return HandleApplyFailure(manifest, resources, touchedIndices, error);
        }
    }

    private TweakOperationResult HandleApplyFailure(
        RecoveryManifest? manifest,
        NamedRegistryRecoveryResource[] resources,
        List<int> touchedIndices,
        Exception error)
    {
        if (manifest == null)
        {
            if (error is RecoveryOwnedException)
                return Result(null, OperationOutcome.FailedUnchanged, error.Message);
            return Result(null, error is OperationCanceledException ? OperationOutcome.Cancelled : OperationOutcome.FailedUnchanged,
                "Operation stopped before changing the registry.", error: error.Message);
        }

        if (touchedIndices.Count == 0)
        {
            try
            {
                var updatedResources = manifest.Resources.Select(r => r with { Stage = ResourceStage.Restored }).ToArray();
                _ = Save(manifest with { Stage = RecoveryStage.Restored, Resources = updatedResources, PrimaryError = Limit(error.Message) });
            }
            catch (Exception persistEx)
            {
                System.Diagnostics.Debug.WriteLine(persistEx);
                return Result(manifest.OperationId, OperationOutcome.RecoveryRequired,
                    "Operation stopped before changing the registry, but recovery journal could not be finalized.",
                    error: error.Message, recoveryError: persistEx.Message);
            }
            return Result(manifest.OperationId, error is OperationCanceledException ? OperationOutcome.Cancelled : OperationOutcome.FailedUnchanged,
                "Operation stopped before changing the registry.", error: error.Message);
        }

        var rollbackErrors = new List<string>();
        var current = manifest with { Stage = RecoveryStage.Restoring };
        for (int idx = touchedIndices.Count - 1; idx >= 0; idx--)
        {
            int i = touchedIndices[idx];
            try
            {
                current = SaveResource(current, i, ResourceStage.Restoring);
                resources[i].Restore(current.Resources[i].Original, _store);
                if (!resources[i].Matches(resources[i].Capture(_store), current.Resources[i].Original))
                    throw new IOException($"Rollback verification failed for {resources[i].Target}.");
                current = SaveResource(current, i, ResourceStage.Restored);
            }
            catch (Exception recEx)
            {
                rollbackErrors.Add($"{resources[i].Id}: {recEx.Message}");
                try { current = SaveResource(current, i, ResourceStage.Conflict); }
                catch (Exception stageEx) { System.Diagnostics.Debug.WriteLine($"SaveResource conflict error: {stageEx.Message}"); }
            }
        }

        if (rollbackErrors.Count > 0)
        {
            string combined = Limit(string.Join(" | ", rollbackErrors));
            try
            {
                _ = Save(current with
                {
                    Stage = RecoveryStage.RecoveryRequired,
                    PrimaryError = Limit(error.Message),
                    RecoveryError = combined
                });
            }
            catch (Exception persistEx) { System.Diagnostics.Debug.WriteLine(persistEx); }
            return Result(manifest.OperationId, OperationOutcome.RecoveryRequired,
                "Recovery needs attention; preserve the operation manifest.",
                error: error.Message, recoveryError: combined,
                touched: touchedIndices.Select(i => _spec.Targets[i].FullDisplayPath).ToArray());
        }

        try
        {
            var allRestored = current.Resources.Select(r => r with { Stage = ResourceStage.Restored }).ToArray();
            _ = Save(current with { Stage = RecoveryStage.Restored, Resources = allRestored, PrimaryError = Limit(error.Message), RecoveryError = null });
        }
        catch (Exception persistEx)
        {
            System.Diagnostics.Debug.WriteLine(persistEx);
            return Result(manifest.OperationId, OperationOutcome.RecoveryRequired,
                "Original registry state was restored, but recovery journal could not be finalized.",
                error: error.Message, recoveryError: persistEx.Message,
                touched: touchedIndices.Select(i => _spec.Targets[i].FullDisplayPath).ToArray());
        }

        try { _audit.LogAction(_spec.ActionId, _spec.RiskLevel, $"{manifest.OperationId}: {error.Message}", "Attempted", "Restored"); }
        catch (Exception auditError) { System.Diagnostics.Debug.WriteLine(auditError); }

        return Result(manifest.OperationId,
            error is OperationCanceledException ? OperationOutcome.Cancelled : OperationOutcome.FailedRestored,
            "Operation did not complete; original registry state was restored and verified.",
            error: error.Message,
            touched: touchedIndices.Select(i => _spec.Targets[i].FullDisplayPath).ToArray());
    }

    private RecoveryManifest Save(RecoveryManifest manifest)
    {
        manifest = manifest with { UpdatedAt = DateTimeOffset.UtcNow < manifest.StartedAt ? manifest.StartedAt : DateTimeOffset.UtcNow };
        _store.Save(manifest);
        return manifest;
    }

    private RecoveryManifest SaveResource(RecoveryManifest manifest, int index, ResourceStage stage)
    {
        var copy = manifest.Resources.ToArray();
        copy[index] = copy[index] with { Stage = stage };
        return Save(manifest with { Resources = copy });
    }

    private static string Limit(string value) => value.Length <= 8192 ? value : value[..8192];

    private TweakOperationResult Result(
        Guid? operationId,
        OperationOutcome outcome,
        string message,
        string? error = null,
        string? recoveryError = null,
        string[]? touched = null,
        bool restart = false) =>
        new(operationId, outcome, message, error, recoveryError, restart)
        {
            ActionId = _spec.ActionId,
            ChangedResources = touched ?? []
        };
}
