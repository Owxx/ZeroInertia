using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Automation;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests;

[TestClass]
public class CoreResilienceTests
{
    private const string Identity = "test-machine:test-user";

    private sealed class FakeRegistry : IMultiRegistryTree, IRegistryTree
    {
        private readonly Dictionary<string, Dictionary<string, RegistryValueData>> _keys = new(StringComparer.OrdinalIgnoreCase);

        private static string Path(RegistryHive hive, string key) => hive + "\\" + key;

        public bool KeyExists(RegistryHive hive, string subKey) => _keys.ContainsKey(Path(hive, subKey));

        public RegistryValueData? ReadValue(RegistryHive hive, string subKey, string valueName) =>
            _keys.TryGetValue(Path(hive, subKey), out var values) ? values.GetValueOrDefault(valueName) : null;

        public void WriteValue(RegistryHive hive, string subKey, string valueName, RegistryValueData data)
        {
            string current = "";
            foreach (string part in subKey.Split('\\'))
            {
                current = current.Length == 0 ? part : current + "\\" + part;
                _keys.TryAdd(Path(hive, current), new(StringComparer.OrdinalIgnoreCase));
            }
            _keys[Path(hive, subKey)][valueName] = data;
        }

        public void DeleteValue(RegistryHive hive, string subKey, string valueName)
        {
            if (_keys.TryGetValue(Path(hive, subKey), out var values)) values.Remove(valueName);
        }

        public void DeleteKeyIfEmpty(RegistryHive hive, string subKey)
        {
            string path = Path(hive, subKey);
            if (_keys.TryGetValue(path, out var values) && values.Count == 0 &&
                !_keys.Keys.Any(k => k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
                _keys.Remove(path);
        }

        bool IRegistryTree.KeyExists(string path) => KeyExists(RegistryHive.CurrentUser, path);
        RegistryValueData? IRegistryTree.ReadDefault(string path) => ReadValue(RegistryHive.CurrentUser, path, "");
        void IRegistryTree.WriteDefault(string path, RegistryValueData data) => WriteValue(RegistryHive.CurrentUser, path, "", data);
        void IRegistryTree.DeleteDefault(string path) => DeleteValue(RegistryHive.CurrentUser, path, "");
        void IRegistryTree.DeleteKeyIfEmpty(string path) => DeleteKeyIfEmpty(RegistryHive.CurrentUser, path);
    }

    /// <summary>Fails the audit writes whose "after" state is listed.</summary>
    private sealed class SelectiveAudit(params string[] failOn) : IAuditLogger
    {
        public List<string> Events { get; } = [];
        public void LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState)
        {
            if (failOn.Contains(afterState)) throw new IOException("Audit denied");
            Events.Add(afterState);
        }
        public IEnumerable<AuditLogEntry> GetLogs() => [];
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia-core-" + Guid.NewGuid().ToString("N"));
        public FakeRegistry Registry { get; } = new();
        public RecoveryStore Store { get; }
        public string Operations => Path.Combine(Root, "store", "operations");

        public Fixture() => Store = NewStore();
        public RecoveryStore NewStore(TimeSpan? wait = null) =>
            new(Path.Combine(Root, "store"), Identity) { LeaseWait = wait ?? TimeSpan.FromMilliseconds(200) };

        public Task<TweakOperationResult> Apply(string actionId, IAuditLogger? audit = null) =>
            new MultiRegistryExecutor(CoreRegistryCatalog.FindAnyRegisteredSpec(actionId)!, Registry, Store,
                audit ?? new SelectiveAudit(), () => true, () => true, () => { }).ExecuteAsync(false);

        public GroupedRecoveryCoordinator Coordinator(IAuditLogger? audit = null) =>
            new(Store, audit ?? new SelectiveAudit(), Registry, () => { });

        public RegistryTweakExecutor ClassicMenu() => new(new WindowsClassicMenuStore(Registry),
            new DurablePilotJournalStore(Store, new SelectiveAudit()), new SelectiveAudit(), () => true, () => true);

        public void Seed(RecoveryManifest manifest)
        {
            using (Store.AcquireLease())
            {
                Store.Save(manifest with
                {
                    Stage = RecoveryStage.Prepared,
                    Resources = manifest.Resources.Select(r => r with { Stage = ResourceStage.Captured }).ToArray()
                });
                if (manifest.Stage != RecoveryStage.Prepared) Store.Save(manifest);
            }
        }

        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }

    private const string GameMode = "core.auto-game-mode";
    private const string GameModeKey = @"Software\Microsoft\GameBar";
    private const string GameModeValue = "AllowAutoGameMode";
    private const string Audio = "core.audio-latency";

    private static RegistryValueData DWord(long value) => new(RegistryValueKind.DWord, Number: value);

    private static RecoveryManifest Record(string actionId, string target, RegistryValueState original, RegistryValueState expected,
        RecoveryStage stage = RecoveryStage.Applied, ResourceStage resource = ResourceStage.Applied, DateTimeOffset? started = null)
    {
        var at = started ?? DateTimeOffset.UtcNow.AddMinutes(-5);
        return new(1, Guid.NewGuid(), actionId, 1, Identity, at, at, stage,
            [new("reg-0", RecoveryKind.RegistryValue, target, [], RecoveryJson.State(original), RecoveryJson.State(expected), resource)]);
    }

    // ── Restore from the record itself ───────────────────────────────────────

    [TestMethod]
    public async Task RemovedTweakRecord_DoesNotBlockOthers_AndCanStillBeRestored()
    {
        using var f = new Fixture();
        const string key = @"Control Panel\Desktop";
        f.Registry.WriteValue(RegistryHive.CurrentUser, key, "MenuShowDelay", new(RegistryValueKind.String, Text: "0"));
        var removed = Record("core.removed-in-a-later-version", $@"Registry64:HKCU\{key}\MenuShowDelay",
            new(true, new(RegistryValueKind.String, Text: "400"), []), new(true, new(RegistryValueKind.String, Text: "0"), []));
        f.Seed(removed);

        Assert.AreEqual(OperationOutcome.Succeeded, (await f.Apply(GameMode)).Outcome);
        Assert.AreEqual(OperationOutcome.Succeeded, f.Coordinator().RestoreLatest(GameMode).Outcome);

        var result = f.Coordinator().RestoreLatest(selectedId: removed.OperationId);
        Assert.AreEqual(OperationOutcome.Succeeded, result.Outcome, result.Message + result.RecoveryError);
        Assert.AreEqual("400", f.Registry.ReadValue(RegistryHive.CurrentUser, key, "MenuShowDelay")!.Text);
    }

    [TestMethod]
    public async Task ChangedTweakDefinition_RestoresTheOriginallyRecordedValues()
    {
        using var f = new Fixture();
        f.Registry.WriteValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue, DWord(7));
        f.Seed(Record(GameMode, $@"Registry64:HKCU\{GameModeKey}\{GameModeValue}", new(false, null, []), new(true, DWord(7), [])));

        var result = f.Coordinator().RestoreLatest(GameMode);

        Assert.AreEqual(OperationOutcome.Succeeded, result.Outcome, result.Message + result.RecoveryError);
        Assert.IsNull(f.Registry.ReadValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue));
        Assert.AreEqual(OperationOutcome.Succeeded, (await f.Apply(GameMode)).Outcome);
    }

    [TestMethod]
    public void RecordWithUnknownTarget_IsRefusedAndNothingIsWritten()
    {
        using var f = new Fixture();
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        f.Registry.WriteValue(RegistryHive.LocalMachine, key, "Planted", DWord(1));
        f.Seed(Record(GameMode, $@"Registry64:HKLM\{key}\Planted", new(true, DWord(5), []), new(true, DWord(1), [])));

        Assert.IsFalse(f.Coordinator().RestoreLatest(GameMode).Success);
        Assert.AreEqual(1, f.Registry.ReadValue(RegistryHive.LocalMachine, key, "Planted")!.Number);
    }

    [TestMethod]
    public void EveryCurrentTarget_CanBeRestored()
    {
        foreach (var target in CoreRegistryCatalog.AllSpecs.Concat(WinUtilCatalog.AllSpecs).SelectMany(s => s.Targets))
            Assert.IsNotNull(KnownRegistryTargets.Find(target.RecoveryTarget), target.RecoveryTarget);
        Assert.IsNotNull(KnownRegistryTargets.Find(new RegistryRecoveryResource().Target));
        Assert.IsNull(KnownRegistryTargets.Find(@"Registry64:HKLM\SOFTWARE\Unrelated\Value"));
    }

    [DataTestMethod]
    [DataRow(RegistryValueKind.String)]
    [DataRow(RegistryValueKind.ExpandString)]
    [DataRow(RegistryValueKind.DWord)]
    [DataRow(RegistryValueKind.QWord)]
    [DataRow(RegistryValueKind.Binary)]
    [DataRow(RegistryValueKind.MultiString)]
    [DataRow(RegistryValueKind.None)]
    public async Task ClassicMenu_OriginalTypeAndData_SurviveApplyAndRestore(RegistryValueKind kind)
    {
        using var f = new Fixture();
        object value = kind switch
        {
            RegistryValueKind.String => "custom",
            RegistryValueKind.ExpandString => "%TEMP%\\custom",
            RegistryValueKind.DWord => -123,
            RegistryValueKind.QWord => 9876543210L,
            RegistryValueKind.MultiString => new[] { "alpha", "beta" },
            _ => new byte[] { 1, 7, 255 }
        };
        var original = RegistryValueData.FromObject(value, kind);
        f.Registry.WriteValue(RegistryHive.CurrentUser, ClassicMenuTarget.Key, "", original);

        Assert.IsTrue((await f.ClassicMenu().ApplyAsync()).Success);
        Assert.IsTrue(ClassicMenuTarget.Desired.SameAs(f.Registry.ReadValue(RegistryHive.CurrentUser, ClassicMenuTarget.Key, "")));
        var restored = f.Coordinator().RestoreLatest(ClassicMenuTarget.ActionId);
        Assert.AreEqual(OperationOutcome.Succeeded, restored.Outcome, restored.Message + restored.RecoveryError);
        Assert.IsTrue(original.SameAs(f.Registry.ReadValue(RegistryHive.CurrentUser, ClassicMenuTarget.Key, "")));
    }

    [TestMethod]
    public async Task ClassicMenu_MissingKeysAreRemovedAgain_AndExternalChangesAreKept()
    {
        using var f = new Fixture();
        Assert.IsTrue((await f.ClassicMenu().ApplyAsync()).Success);

        Assert.IsFalse(f.Coordinator(new SelectiveAudit("Restoring")).RestoreLatest(ClassicMenuTarget.ActionId).Success);
        Assert.AreEqual(RecoveryStage.Applied, f.Store.ReadAll().Single().Stage, "A restore that could not be logged must not start.");

        Assert.IsTrue(f.Coordinator().RestoreLatest(ClassicMenuTarget.ActionId).Success);
        Assert.IsFalse(f.Registry.KeyExists(RegistryHive.CurrentUser, @"Software\Classes"));

        Assert.IsTrue((await f.ClassicMenu().ApplyAsync()).Success);
        f.Registry.WriteValue(RegistryHive.CurrentUser, ClassicMenuTarget.Key, "", new(RegistryValueKind.String, "external"));
        Assert.AreEqual(OperationOutcome.RecoveryRequired, f.Coordinator().RestoreLatest(ClassicMenuTarget.ActionId).Outcome);
        Assert.AreEqual("external", f.Registry.ReadValue(RegistryHive.CurrentUser, ClassicMenuTarget.Key, "")!.Text);
    }

    // ── Open records and shared values ───────────────────────────────────────

    [TestMethod]
    public async Task ValueAlreadyBackAtOriginal_ClosesTheRecordAndAppliesAgain()
    {
        using var f = new Fixture();
        f.Registry.WriteValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue, DWord(0));
        var first = await f.Apply(GameMode);
        f.Registry.WriteValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue, DWord(0));
        f.Registry.DeleteValue(RegistryHive.CurrentUser, GameModeKey, "AutoGameModeEnabled");

        var second = await f.Apply(GameMode);

        Assert.AreEqual(OperationOutcome.Succeeded, second.Outcome, second.Message);
        Assert.AreNotEqual(first.OperationId, second.OperationId);
        Assert.AreEqual(1, f.Store.ReadAll().Count(m => m.Stage != RecoveryStage.Restored));
    }

    [TestMethod]
    public async Task Conflict_CanBeClosedKeepingCurrentValues_ThenAppliedAgain()
    {
        using var f = new Fixture();
        var first = await f.Apply(GameMode);
        f.Registry.WriteValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue, DWord(42));

        var blocked = await f.Apply(GameMode);
        Assert.AreEqual(OperationOutcome.RecoveryRequired, blocked.Outcome);
        StringAssert.Contains(blocked.Message, "keep the current values");

        var audit = new SelectiveAudit();
        var closed = f.Coordinator(audit).CloseKeepingCurrentValues(first.OperationId!.Value);
        Assert.AreEqual(OperationOutcome.Succeeded, closed.Outcome, closed.Error);
        CollectionAssert.Contains(audit.Events, "Closed");
        Assert.AreEqual(42, f.Registry.ReadValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue)!.Number);
        Assert.AreEqual(OperationOutcome.Rejected, f.Coordinator().CloseKeepingCurrentValues(first.OperationId.Value).Outcome);
        Assert.AreEqual(OperationOutcome.Succeeded, (await f.Apply(GameMode)).Outcome);
    }

    // Windows saves the Num Lock state at every sign-out, so this value differs after a restart without anyone changing it.
    [TestMethod]
    [DataRow(false, DisplayName = "Revert after a restart")]
    [DataRow(true, DisplayName = "Apply again after a restart, then revert")]
    public async Task NumLock_RewrittenByWindowsAtSignOut_StillRestoresTheFirstValues(bool applyAgain)
    {
        const string key = @"Control Panel\Keyboard", value = "InitialKeyboardIndicators", numLock = "winutil.pref.numlock-startup";
        using var f = new Fixture();
        f.Registry.WriteValue(RegistryHive.CurrentUser, key, value, new(RegistryValueKind.String, "2147483648"));
        f.Registry.WriteValue(RegistryHive.Users, @".Default\" + key, value, new(RegistryValueKind.String, "2147483648"));
        Assert.IsTrue((await f.Apply(numLock)).Success);
        f.Registry.WriteValue(RegistryHive.CurrentUser, key, value, new(RegistryValueKind.String, "0"));

        if (applyAgain)
        {
            var again = await f.Apply(numLock);
            Assert.AreEqual(OperationOutcome.Succeeded, again.Outcome, again.Message);
            Assert.AreEqual("2", f.Registry.ReadValue(RegistryHive.CurrentUser, key, value)!.Text);
        }

        var restored = f.Coordinator().RestoreLatest(numLock);
        Assert.AreEqual(OperationOutcome.Succeeded, restored.Outcome, restored.Message + restored.RecoveryError);
        Assert.AreEqual("2147483648", f.Registry.ReadValue(RegistryHive.CurrentUser, key, value)!.Text);
        Assert.AreEqual("2147483648", f.Registry.ReadValue(RegistryHive.Users, @".Default\" + key, value)!.Text);
    }

    [TestMethod]
    public async Task SharedValue_MessageNamesTheTweakThatOwnsIt()
    {
        using var f = new Fixture();
        f.Seed(Record(Audio, $@"Registry64:HKCU\{GameModeKey}\{GameModeValue}", new(false, null, []), new(true, DWord(0), [])));

        var result = await f.Apply(GameMode);

        Assert.AreEqual(OperationOutcome.FailedUnchanged, result.Outcome);
        StringAssert.Contains(result.Message, CoreRegistryCatalog.AudioLatencySpec.Name);
        Assert.IsNull(f.Registry.ReadValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue));
    }

    [TestMethod]
    public async Task AuditFailure_BeforeWriteLeavesNoOpenRecord_AfterWriteKeepsTheChange()
    {
        using var f = new Fixture();
        Assert.IsFalse((await f.Apply(GameMode, new SelectiveAudit("Prepared"))).Success);
        Assert.IsNull(f.Registry.ReadValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue));
        Assert.IsFalse(f.Store.ReadAll().Any(m => m.Stage != RecoveryStage.Restored));

        var applied = await f.Apply(GameMode, new SelectiveAudit("Applied"));
        Assert.AreEqual(OperationOutcome.Succeeded, applied.Outcome, applied.Error);
        StringAssert.Contains(applied.Message, "change log could not be updated");
        Assert.AreEqual(RecoveryStage.Applied, f.Store.ReadAll().Last().Stage);
        Assert.IsTrue(f.Coordinator(new SelectiveAudit("Restored")).RestoreLatest(GameMode).Success);
    }

    // ── Store ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task MissingPrimaryFile_IsRecoveredFromThePreviousCopy()
    {
        using var f = new Fixture();
        var applied = await f.Apply(GameMode);
        File.Delete(Path.Combine(f.Operations, applied.OperationId!.Value.ToString("N") + ".json"));

        Assert.AreEqual(applied.OperationId, f.Store.ReadAll().Single().OperationId);
        Assert.IsTrue(f.Coordinator().RestoreLatest(GameMode).Success);
        Assert.IsNull(f.Registry.ReadValue(RegistryHive.CurrentUser, GameModeKey, GameModeValue));
        Assert.AreEqual(RecoveryStage.Restored, f.Store.ReadAll().Single().Stage);
    }

    [TestMethod]
    public async Task FullHistory_IsTrimmedInsteadOfBlockingTheNextChange()
    {
        using var f = new Fixture();
        var template = Record(Audio, @"Registry64:HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Audio\DisableProtectedAudioDG",
            new(false, null, []), new(true, DWord(1), []), RecoveryStage.Restored, ResourceStage.Restored) with { PrimaryError = "test" };
        using (f.Store.AcquireLease())
        {
            for (int i = 0; i < RecoveryStore.RetentionThreshold; i++)
                f.Store.Save(template with { OperationId = Guid.NewGuid() });
        }

        Assert.AreEqual(OperationOutcome.Succeeded, (await f.Apply(GameMode)).Outcome);
        Assert.AreEqual(33, f.Store.ReadAll().Length);
        Assert.AreEqual(0, Directory.GetFiles(f.Operations, "*.previous").Count(p => !File.Exists(p[..^9])));
    }

    [TestMethod]
    public async Task BusyStore_IsWaitedForBeforeFailing()
    {
        using var f = new Fixture();
        var held = f.NewStore().AcquireLease();
        var error = Assert.ThrowsException<IOException>(() => f.NewStore().AcquireLease());
        StringAssert.Contains(error.Message, "Another copy");

        var waiting = Task.Run(() => { using var lease = f.NewStore(TimeSpan.FromSeconds(20)).AcquireLease(); });
        await Task.Delay(150);
        Assert.IsFalse(waiting.IsCompleted);
        held.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [TestMethod]
    public void BackupDirectory_WithALockedFile_IsNotReportedAsComplete()
    {
        var previousAudit = SafetyCore.AuditLogger;
        string source = Path.Combine(Path.GetTempPath(), "zi_partial_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        try
        {
            SafetyCore.AuditLogger = new MockAuditLogger();
            File.WriteAllText(Path.Combine(source, "readable.txt"), "a");
            string locked = Path.Combine(source, "locked.txt");
            using (new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None))
                Assert.IsFalse(new StateSnapshotService().BackupDirectory(source));

            string snapshot = Directory.GetDirectories(Path.Combine(AppPaths.LocalData, "beta-backups", "files"))
                .Single(d => d.Contains(Path.GetFileName(source), StringComparison.OrdinalIgnoreCase));
            StringAssert.Contains(File.ReadAllText(Path.Combine(snapshot, "snapshot-manifest.json")), "locked.txt");
            Assert.IsTrue(new StateSnapshotService().BackupDirectory(source));
        }
        finally
        {
            SafetyCore.AuditLogger = previousAudit;
            Directory.Delete(source, recursive: true);
        }
    }

    // ── Preferences ──────────────────────────────────────────────────────────

    [TestMethod]
    public void Settings_UnknownMembersAreIgnored_ResetReplacesDamagedFile_AndPreviousCopyIsUsed()
    {
        string path = Path.Combine(AppPaths.RoamingData, "settings.json");
        Directory.CreateDirectory(AppPaths.RoamingData);
        try
        {
            File.WriteAllText(path, """{"SchemaVersion":1,"MinimizeToTray":true,"AddedInALaterVersion":5}""");
            UserSettings.Load();
            Assert.IsNull(UserSettings.PersistenceWarning);
            Assert.IsTrue(UserSettings.Current.MinimizeToTray);

            File.Move(path, path + ".previous", overwrite: true);
            UserSettings.Load();
            Assert.IsTrue(UserSettings.Current.MinimizeToTray, "The previous copy must be used when the primary is missing.");

            File.WriteAllText(path, "{damaged");
            UserSettings.Load();
            UserSettings.Save();
            Assert.IsNotNull(UserSettings.PersistenceWarning);
            Assert.AreEqual("{damaged", File.ReadAllText(path), "An ordinary save must not replace an unreadable file.");

            UserSettings.ResetAllToDefaults();
            Assert.IsNull(UserSettings.PersistenceWarning);
            Assert.IsFalse(UserSettings.Read(path).MinimizeToTray);
            string kept = Directory.GetFiles(AppPaths.RoamingData, "settings.corrupt-*.json").Single();
            Assert.AreEqual("{damaged", File.ReadAllText(kept));
        }
        finally
        {
            foreach (string file in Directory.GetFiles(AppPaths.RoamingData, "settings.*")) File.Delete(file);
            UserSettings.Load();
        }
    }

    // ── Profiles ─────────────────────────────────────────────────────────────

    private class FakeTweak(string name, RiskTier risk = RiskTier.Safe, bool oneShot = false, Action? onApply = null) : ITweakAction
    {
        public string Name => name;
        public string Description => "Fake";
        public RiskTier RiskLevel => risk;
        public bool IsSecuritySensitive => false;
        public bool IsOneShot => oneShot;
        public bool IsApplied { get; set; }
        public int Applies { get; private set; }
        public int Reverts { get; private set; }
        public void Apply() { Applies++; IsApplied = true; onApply?.Invoke(); }
        public void Revert() { Reverts++; IsApplied = false; }
        public IEnumerable<string> GetModifiedRegistryKeys() => [];
        public IEnumerable<string> GetModifiedServices() => [];
        public IEnumerable<string> GetModifiedFiles() => [];
        public IEnumerable<string> GetExecutedCommands() => [];
    }

    private sealed class FakeRecoverableTweak(string name, string id) : FakeTweak(name), IAsyncTweakAction
    {
        public string ActionId => id;
        public string Preview => "Preview";
        public Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
        {
            Apply();
            return Task.FromResult(new TweakOperationResult(Guid.NewGuid(), OperationOutcome.Succeeded, "Applied"));
        }
        public Task<TweakOperationResult> RevertAsync(CancellationToken cancellationToken = default)
        {
            Revert();
            return Task.FromResult(new TweakOperationResult(Guid.NewGuid(), OperationOutcome.Succeeded, "Restored"));
        }
    }

    private static async Task WithTweaks(ITweakAction[] tweaks, Func<string, Task> body)
    {
        var (snapshot, audit, elevated) = (SafetyCore.SnapshotService, SafetyCore.AuditLogger, SafetyCore.IsElevatedOverride);
        string file = Path.Combine(Path.GetTempPath(), "zi_profile_" + Guid.NewGuid().ToString("N") + ".json");
        var registered = TweakRegistry.RegisteredTweaks.ToArray();
        var states = TweakRegistry.TweakStates.ToArray();
        try
        {
            SafetyCore.SnapshotService = new MockSnapshotService();
            SafetyCore.AuditLogger = new MockAuditLogger();
            SafetyCore.IsElevatedOverride = () => true;
            TweakRegistry.RegisteredTweaks.Clear();
            TweakRegistry.TweakStates.Clear();
            foreach (var tweak in tweaks) TweakRegistry.Register(tweak);
            await body(file);
        }
        finally
        {
            (SafetyCore.SnapshotService, SafetyCore.AuditLogger, SafetyCore.IsElevatedOverride) = (snapshot, audit, elevated);
            TweakRegistry.RegisteredTweaks.Clear();
            TweakRegistry.RegisteredTweaks.AddRange(registered);
            TweakRegistry.TweakStates.Clear();
            foreach (var (name, state) in states) TweakRegistry.TweakStates[name] = state;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [TestMethod]
    public Task ProfileExport_LeavesOutOneShotActions_AndWritesIdsForTheModule() => WithTweaks(
        [new FakeTweak("Purge", oneShot: true), new FakeTweak("System"), new FakeRecoverableTweak("Registry", "test.registry")], file =>
    {
        foreach (var tweak in TweakRegistry.RegisteredTweaks) TweakRegistry.TweakStates[tweak.Name] = true;

        ProfileManager.ExportProfile(file);

        var profile = JsonSerializer.Deserialize<OptimizationProfile>(File.ReadAllText(file))!;
        CollectionAssert.AreEqual(new[] { "Registry", "System" }, profile.EnabledTweaks);
        CollectionAssert.AreEqual(new[] { "test.registry" }, profile.ActionIds);
        return Task.CompletedTask;
    });

    [TestMethod]
    public async Task ProfileImport_AppliesOnlyWhatThePreviewLists()
    {
        var purge = new FakeTweak("Purge", oneShot: true);
        var expert = new FakeTweak("Strip Apps", RiskTier.Expert);
        var system = new FakeTweak("System", RiskTier.Advanced);
        var registry = new FakeRecoverableTweak("Registry", "test.registry");
        await WithTweaks([purge, expert, system, registry], async file =>
        {
            // A stale cached state must not hide that the tweak is off now.
            TweakRegistry.TweakStates["System"] = true;
            File.WriteAllText(file, """{"EnabledTweaks":["Purge","Strip Apps","System","Registry","Gone"],"ActionIds":["test.registry"]}""");

            var preview = await ProfileManager.PreviewProfileAsync(file);
            Assert.IsTrue(preview.Success);
            Assert.AreEqual(5, preview.Items.Count);
            Assert.AreEqual(2, preview.WillApplyCount);
            Assert.AreEqual(ProfileItemStatus.SkippedOneShot, preview.Items.Single(i => i.Name == "Purge").Status);
            Assert.AreEqual(ProfileItemStatus.SkippedExpert, preview.Items.Single(i => i.Name == "Strip Apps").Status);
            Assert.AreEqual(ProfileItemStatus.Unknown, preview.Items.Single(i => i.Name == "Gone").Status);
            StringAssert.Contains(preview.Summary, "System (Advanced risk)");
            Assert.AreEqual(0, system.Applies + registry.Applies);

            var result = await ProfileManager.ImportAndApplyProfileAsync(file);
            Assert.IsTrue(result.Success, result.Summary);
            Assert.AreEqual(2, result.Applied);
            Assert.AreEqual(3, result.Skipped);
            Assert.AreEqual(0, purge.Applies + expert.Applies);
            Assert.AreEqual(1, registry.Applies);
        });
    }

    [TestMethod]
    public async Task ProfileImport_FailureAndCancellation_RevertEverythingThatChanged()
    {
        using var cancellation = new CancellationTokenSource();
        var first = new FakeRecoverableTweak("First", "test.first");
        var halfDone = new FakeTweak("Half done", onApply: () => throw new IOException("second step failed"));
        await WithTweaks([first, halfDone], async file =>
        {
            File.WriteAllText(file, """{"ActionIds":["test.first"],"EnabledTweaks":["First","Half done"]}""");
            var result = await ProfileManager.ImportAndApplyProfileAsync(file);
            Assert.IsFalse(result.Success);
            Assert.AreEqual(1, result.Failed);
            Assert.AreEqual(1, first.Reverts);
            Assert.AreEqual(1, halfDone.Reverts, "The tweak that failed half way must be reverted too.");
            StringAssert.Contains(result.Summary, "2 tweak(s)");
        });

        var cancels = new FakeTweak("Cancels", onApply: cancellation.Cancel);
        var never = new FakeTweak("Never");
        await WithTweaks([cancels, never], async file =>
        {
            File.WriteAllText(file, """{"EnabledTweaks":["Cancels","Never"]}""");
            var result = await ProfileManager.ImportAndApplyProfileAsync(file, cancellation.Token);
            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.Summary, "cancelled");
            Assert.AreEqual(1, cancels.Reverts);
            Assert.AreEqual(0, never.Applies);
        });
    }

    // ── Command line and PowerShell module ───────────────────────────────────

    [TestMethod]
    public async Task CommandLine_UnknownTweakIsNamed_AndUnelevatedChangeIsRejected()
    {
        var previous = SafetyCore.IsElevatedOverride;
        SafetyCore.IsElevatedOverride = () => false;
        try
        {
            TweakRegistry.Initialize();
            var output = new List<string>();
            Assert.AreEqual(3, await PilotCommandLine.RunAsync(["--run-tweak", "winutil.typo"], TweakRegistry.RegisteredTweaks, output.Add));
            StringAssert.Contains(output.Single(), "winutil.typo");
            StringAssert.Contains(output.Single(), "--list-tweaks");
            Assert.AreEqual(2, await PilotCommandLine.RunAsync(["--lst-tweaks"], TweakRegistry.RegisteredTweaks, output.Add));

            foreach (string command in new[] { "--run-tweak", "--revert-tweak" })
            {
                output.Clear();
                Assert.AreEqual(3, await PilotCommandLine.RunAsync([command, GameMode], TweakRegistry.RegisteredTweaks, output.Add));
            }
        }
        finally { SafetyCore.IsElevatedOverride = previous; }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ZeroInertia.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("ZeroInertia.sln was not found.");
    }

    [TestMethod]
    public void Module_ImportsAppProfiles_ReportsEveryResult_AndQuotesArguments()
    {
        string profile = Path.Combine(Path.GetTempPath(), "zi_module_" + Guid.NewGuid().ToString("N") + ".json");
        string script = Path.ChangeExtension(profile, ".ps1");
        try
        {
            File.WriteAllText(profile, """{"Name":"Old","EnabledTweaks":["Classic Context Menu","Fails","Last"]}""");
            string module = Path.Combine(RepoRoot(), "SystemOptimizer", "ZeroInertiaModule.psm1");
            // The CLI runner is replaced inside the module, so no program is started.
            File.WriteAllText(script, $$"""
                $ErrorActionPreference = 'Stop'
                $m = Import-Module '{{module}}' -PassThru -Force
                & $m {
                    function script:Start-ZeroInertiaCli { param([string[]]$Arguments)
                        $code = if ($Arguments[1] -eq 'Fails') { 6 } else { 0 }
                        [pscustomobject]@{ ExitCode = $code; Output = @("id: Succeeded: $($Arguments[1])") } }
                }
                $r = @(Import-ZeroInertiaProfile -Path '{{profile}}' 3>$null 6>$null)
                'R:' + (($r | ForEach-Object { $_.ActionId + '=' + $_.Status }) -join ';')
                'V:' + (Get-ZeroInertiaVersion)
                'Q:' + (& $m { ConvertTo-ZeroInertiaArgument 'Classic Context Menu' })
                """);
            var start = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, output + errors.Result);
            StringAssert.Contains(output, "R:Classic Context Menu=Applied;Fails=Failed;Last=Applied");
            StringAssert.Contains(output, "V:id: Succeeded");
            StringAssert.Contains(output, "Q:\"Classic Context Menu\"");
        }
        finally
        {
            File.Delete(profile);
            File.Delete(script);
        }
    }

    // ── Agents ───────────────────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow("EasyAntiCheat_EOS", true)]
    [DataRow("easyanticheat", true)]
    [DataRow("BEService_x64", true)]
    [DataRow("vgtray", true)]
    [DataRow("vgc", true)]
    [DataRow("vgcodec", false)]
    [DataRow("notepad", false)]
    public void AntiCheat_MatchesServiceVariants(string process, bool expected) =>
        Assert.AreEqual(expected, FullscreenPriorityAgent.FindAntiCheat(["explorer", process]) != null);

    [TestMethod]
    public void FullscreenBoost_FollowsTheWindow_AndLeavesProtectedGamesAlone()
    {
        int fullscreen = 0;
        string? antiCheat = null;
        var calls = new List<string>();
        var tracker = new FullscreenBoostTracker(() => fullscreen, () => antiCheat,
            pid => { calls.Add("raise " + pid); return 32; },
            (pid, priority) => calls.Add($"restore {pid} {priority}"),
            () => calls.Add("plan on"), () => calls.Add("plan off"), _ => { }, _ => calls.Add("log"));

        tracker.Evaluate();
        Assert.AreEqual(0, calls.Count);

        fullscreen = 10; // The same window went fullscreen without a new focus change.
        tracker.Evaluate();
        tracker.Evaluate();
        CollectionAssert.AreEqual(new[] { "raise 10", "plan on" }, calls);

        calls.Clear();
        fullscreen = 0;
        tracker.Evaluate();
        CollectionAssert.AreEqual(new[] { "restore 10 32", "plan off" }, calls);

        calls.Clear();
        antiCheat = "EasyAntiCheat_EOS";
        fullscreen = 11;
        tracker.Evaluate();
        tracker.Evaluate();
        CollectionAssert.AreEqual(new[] { "log" }, calls);
        Assert.IsFalse(tracker.IsBoosted);

        calls.Clear();
        antiCheat = null;
        fullscreen = 12;
        tracker.Evaluate();
        antiCheat = "BEService";
        tracker.Release();
        CollectionAssert.AreEqual(new[] { "raise 12", "plan on", "plan off" }, calls);
    }

    [TestMethod]
    public void Maintenance_TrimsMemoryOnlyWhenItIsShortAndNothingIsFullscreen()
    {
        Assert.IsNotNull(ScheduledMaintenance.TrimSkipReason(fullscreenActive: true, memoryLoadPercent: 95));
        Assert.IsNotNull(ScheduledMaintenance.TrimSkipReason(fullscreenActive: false, memoryLoadPercent: 79));
        Assert.IsNull(ScheduledMaintenance.TrimSkipReason(fullscreenActive: false, memoryLoadPercent: 80));
    }

    // ── Startup ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task SecondLaunch_SignalsTheFirst_AndARestartWaitsForItToClose()
    {
        string name = @"Local\ZeroInertia_Test_" + Guid.NewGuid().ToString("N");
        Assert.IsFalse(SingleInstance.SignalExisting(name));

        var first = SingleInstance.TryAcquire(name, TimeSpan.Zero);
        Assert.IsNotNull(first);
        using var shown = new SemaphoreSlim(0);
        first.ListenForShowRequests(() => shown.Release());

        Assert.IsNull(SingleInstance.TryAcquire(name, TimeSpan.Zero));
        for (int i = 0; i < 2; i++)
        {
            Assert.IsTrue(SingleInstance.SignalExisting(name));
            Assert.IsTrue(await shown.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        var restarted = Task.Run(() => SingleInstance.TryAcquire(name, TimeSpan.FromSeconds(20)));
        await Task.Delay(200);
        Assert.IsFalse(restarted.IsCompleted);
        first.Dispose();
        using var second = await restarted;
        Assert.IsNotNull(second);
    }

    [TestMethod]
    [DataRow(false, false, true, true, DisplayName = "Administrator account: asks at start")]
    [DataRow(false, true, true, false, DisplayName = "Already elevated: no prompt")]
    [DataRow(true, false, true, false, DisplayName = "After a restart: no second prompt")]
    [DataRow(false, false, false, false, DisplayName = "Standard account: no prompt")]
    public void Start_AsksForAdministratorRightsOnlyOnce(bool restarted, bool elevated, bool administratorAccount, bool expected) =>
        Assert.AreEqual(expected, ElevationManager.ShouldElevateAtStart(restarted, elevated, administratorAccount));

    [TestMethod]
    public void Manifest_DeclaresPerMonitorDpiAwareness()
    {
        var manifest = XDocument.Load(Path.Combine(RepoRoot(), "SystemOptimizer", "app.manifest"));
        Assert.AreEqual("PerMonitorV2, PerMonitor", manifest.Descendants(XName.Get("dpiAwareness", "http://schemas.microsoft.com/SMI/2016/WindowsSettings")).Single().Value);
        Assert.AreEqual("true/pm", manifest.Descendants(XName.Get("dpiAware", "http://schemas.microsoft.com/SMI/2005/WindowsSettings")).Single().Value);
    }
}
