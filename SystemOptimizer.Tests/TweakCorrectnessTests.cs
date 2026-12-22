using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Models;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests;

/// <summary>
/// Checks what the tweaks really do, with fakes and temp folders. The only programs started are read-only
/// powercfg queries and mklink inside the test's own temp folder.
/// </summary>
[TestClass]
public class TweakCorrectnessTests
{
    private const string Ultimate = "11111111-2222-3333-4444-555555555555";
    private string _temp = "";

    [TestInitialize]
    public void CreateTemp()
    {
        _temp = Path.Combine(Path.GetTempPath(), $"zi_tweaks_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_temp);
    }

    [TestCleanup]
    public void RemoveTemp() => Directory.Delete(_temp, recursive: true);

    // ── Power ────────────────────────────────────────────────────────────────

    private sealed class FakePowerCfg
    {
        public readonly Dictionary<string, string> Plans = new(StringComparer.OrdinalIgnoreCase)
        {
            [TweaksEngine.BalancedScheme] = "Balanced",
            [TweaksEngine.HighPerformanceScheme] = "High performance"
        };
        public readonly Dictionary<string, (int Ac, int Dc)> Usb = new(StringComparer.OrdinalIgnoreCase);
        public string Active = TweaksEngine.BalancedScheme;
        public Func<string[], bool> Fails = _ => false;

        public PowerCfg Create() => new(Run);

        private (int, string, string) Run(string[] args)
        {
            if (Fails(args)) return (1, "", "Simulated failure");
            string scheme = args.Length > 1 ? args[1] : "";
            switch (args[0])
            {
                case "/GETACTIVESCHEME": return (0, $"Power Scheme GUID: {Active}  ({Plans[Active]})", "");
                case "/LIST": return (0, string.Join("\r\n", Plans.Select(p => $"Power Scheme GUID: {p.Key}  ({p.Value})")), "");
                case "/SETACTIVE" when Plans.ContainsKey(scheme): Active = scheme; return (0, "", "");
                case "/DELETE" when Plans.ContainsKey(scheme) && Active != scheme: Plans.Remove(scheme); return (0, "", "");
                case "/DUPLICATESCHEME": Plans[Ultimate] = "Nihai Performans"; return (0, $"GUID: {Ultimate}  (Nihai Performans)", "");
                case "/QUERY":
                    var (ac, dc) = Usb.GetValueOrDefault(scheme, (1, 1));
                    return (0, $"  Current AC Power Setting Index: 0x{ac:x8}\r\n  Current DC Power Setting Index: 0x{dc:x8}", "");
                case "/SETACVALUEINDEX": Usb[scheme] = (int.Parse(args[4]), Usb.GetValueOrDefault(scheme, (1, 1)).Item2); return (0, "", "");
                case "/SETDCVALUEINDEX": Usb[scheme] = (Usb.GetValueOrDefault(scheme, (1, 1)).Item1, int.Parse(args[4])); return (0, "", "");
                default: return (1, "", $"Unexpected: {string.Join(' ', args)}");
            }
        }
    }

    [TestMethod]
    public void PowerGuids_AreTheOnesWindowsUses()
    {
        string aliases = ToolRunner.Run("powercfg", "powercfg", 15_000, "/aliases").Stdout;
        string Alias(string name) => aliases.Split('\n').Single(l => l.TrimEnd().EndsWith(" " + name, StringComparison.Ordinal)).Trim().Split(' ')[0];
        Assert.AreEqual(Alias("SCHEME_BALANCED"), TweaksEngine.BalancedScheme);
        Assert.AreEqual(Alias("SCHEME_MIN"), TweaksEngine.HighPerformanceScheme);

        var usb = ToolRunner.Run("powercfg", "powercfg", 15_000, "/query", "SCHEME_CURRENT", UsbSuspendTweak.UsbSubgroupGuid, UsbSuspendTweak.UsbSuspendSettingGuid);
        Assert.AreEqual(0, usb.ExitCode, usb.Stderr);
        StringAssert.Contains(usb.Stdout, UsbSuspendTweak.UsbSuspendSettingGuid);
    }

    [DataTestMethod]
    [DataRow("a,b,c")]
    [DataRow("a,c,b")]
    [DataRow("b,a,c")]
    [DataRow("b,c,a")]
    [DataRow("c,a,b")]
    [DataRow("c,b,a")]
    public void PowerPlans_EndOnTheOriginalPlanInAnyRevertOrder(string order)
    {
        var fake = new FakePowerCfg();
        fake.Plans[Ultimate] = "Ultimate Performance";
        var ledger = new PowerPlanLedger(fake.Create(), _temp);
        ledger.Activate("a", TweaksEngine.HighPerformanceScheme);
        ledger.Activate("b", Ultimate);
        ledger.Activate("c", TweaksEngine.HighPerformanceScheme);

        foreach (string owner in order.Split(',')) Assert.IsTrue(ledger.Release(owner));

        Assert.AreEqual(TweaksEngine.BalancedScheme, fake.Active);
        Assert.IsFalse(ledger.Release("a"));
    }

    [TestMethod]
    public void PowerPlans_KeepAPlanTheUserPickedAndKeepTheRecordWhenRevertFails()
    {
        var fake = new FakePowerCfg();
        fake.Plans[Ultimate] = "Mine";
        var ledger = new PowerPlanLedger(fake.Create(), _temp);

        ledger.Activate("a", TweaksEngine.HighPerformanceScheme);
        fake.Fails = args => args[0] == "/SETACTIVE";
        Assert.ThrowsException<InvalidOperationException>(() => ledger.Release("a"));
        Assert.IsTrue(ledger.Has("a"));

        fake.Fails = _ => false;
        fake.Active = Ultimate;
        Assert.IsTrue(ledger.Release("a"));
        Assert.AreEqual(Ultimate, fake.Active);
    }

    [TestMethod]
    public void PowerPlans_GoBackToThePlanSavedByAnOlderVersion()
    {
        var fake = new FakePowerCfg { Active = TweaksEngine.HighPerformanceScheme };
        var ledger = new PowerPlanLedger(fake.Create(), _temp);
        ledger.Activate("a", TweaksEngine.HighPerformanceScheme, earlierRecord: TweaksEngine.BalancedScheme);
        Assert.IsTrue(ledger.Release("a"));
        Assert.AreEqual(TweaksEngine.BalancedScheme, fake.Active);
    }

    [TestMethod]
    public void PowerPlans_RememberAPlanTheUserPickedBetweenTwoSwitches()
    {
        const string mine = "a1841308-3541-4fab-bc81-f71556f20b4a";
        var fake = new FakePowerCfg();
        fake.Plans[Ultimate] = "Ultimate Performance";
        fake.Plans[mine] = "Power saver";
        var ledger = new PowerPlanLedger(fake.Create(), _temp);
        ledger.Activate("a", TweaksEngine.HighPerformanceScheme);
        fake.Active = mine;
        ledger.Activate("b", Ultimate);
        Assert.IsTrue(ledger.Release("a"));
        Assert.IsTrue(ledger.Release("b"));
        Assert.AreEqual(mine, fake.Active);
    }

    [TestMethod]
    public void SavedState_ThatCannotBeRead_IsNotTreatedAsMissing()
    {
        var fake = new FakePowerCfg();
        var tweak = new UsbSuspendTweak(fake.Create(), _temp);
        fake.Usb[TweaksEngine.BalancedScheme] = (1, 0);
        tweak.Apply();
        string file = Directory.GetFiles(_temp, "*.json").Single();
        string saved = File.ReadAllText(file);

        File.WriteAllText(file, "{ damaged");
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(tweak.Revert).Message, "nothing was changed");
        Assert.AreEqual((0, 0), fake.Usb[TweaksEngine.BalancedScheme]);
        Assert.IsTrue(File.Exists(file), "The damaged file is kept for review.");

        File.WriteAllText(file, saved);
        tweak.Revert();
        Assert.AreEqual((1, 0), fake.Usb[TweaksEngine.BalancedScheme]);
    }

    [TestMethod]
    public void GameBoost_RepairsAPlanLeftBehindByACrash()
    {
        var fake = new FakePowerCfg();
        new GameBoostProfile(new PowerPlanLedger(fake.Create(), _temp)).Apply();
        Assert.AreEqual(TweaksEngine.HighPerformanceScheme, fake.Active);

        var afterRestart = new GameBoostProfile(new PowerPlanLedger(fake.Create(), _temp));
        Assert.IsTrue(afterRestart.IsApplied);
        afterRestart.Revert();
        Assert.AreEqual(TweaksEngine.BalancedScheme, fake.Active);
        Assert.IsFalse(afterRestart.HasRecordedState);
    }

    [TestMethod]
    public void UltimatePerformance_RemovesThePlanItCreatedAndReportsTheRealPlan()
    {
        var fake = new FakePowerCfg();
        var tweak = new UltimatePerformanceTweak(new PowerPlanLedger(fake.Create(), _temp), _temp);
        tweak.Apply();
        Assert.AreEqual(Ultimate, fake.Active);
        Assert.IsTrue(tweak.IsApplied, "The translated plan name must not matter.");

        TweakRegistry.TweakStates[tweak.Name] = true;
        try
        {
            fake.Active = TweaksEngine.BalancedScheme;
            Assert.IsFalse(tweak.IsApplied, "A cached state must not override what Windows reports.");
        }
        finally { TweakRegistry.TweakStates.Remove(tweak.Name, out _); }

        fake.Active = Ultimate;
        tweak.Revert();
        Assert.AreEqual(TweaksEngine.BalancedScheme, fake.Active);
        Assert.IsFalse(fake.Plans.ContainsKey(Ultimate));
        Assert.IsFalse(tweak.HasRecordedState);
    }

    [TestMethod]
    public void UltimatePerformance_KeepsAPlanThatWasAlreadyThere()
    {
        var fake = new FakePowerCfg();
        fake.Plans[Ultimate] = "Ultimate Performance";
        var tweak = new UltimatePerformanceTweak(new PowerPlanLedger(fake.Create(), _temp), _temp);
        tweak.Apply();
        tweak.Revert();
        Assert.IsTrue(fake.Plans.ContainsKey(Ultimate));
    }

    [TestMethod]
    public void UsbSuspend_RestoresThePlanItChangedEvenWhenAnotherPlanIsActive()
    {
        var fake = new FakePowerCfg();
        fake.Usb[TweaksEngine.BalancedScheme] = (1, 0);
        var tweak = new UsbSuspendTweak(fake.Create(), _temp);
        tweak.Apply();
        Assert.AreEqual((0, 0), fake.Usb[TweaksEngine.BalancedScheme]);

        fake.Active = TweaksEngine.HighPerformanceScheme;
        tweak.Revert();
        Assert.AreEqual((1, 0), fake.Usb[TweaksEngine.BalancedScheme]);
        Assert.IsFalse(fake.Usb.ContainsKey(TweaksEngine.HighPerformanceScheme));
    }

    [TestMethod]
    public void UsbSuspend_RecordsNothingWhenTheValueCannotBeReadAndUndoesAHalfDoneChange()
    {
        var fake = new FakePowerCfg { Fails = args => args[0] == "/QUERY" };
        var tweak = new UsbSuspendTweak(fake.Create(), _temp);
        Assert.ThrowsException<InvalidOperationException>(tweak.Apply);
        Assert.IsFalse(tweak.HasRecordedState);

        fake.Usb[TweaksEngine.BalancedScheme] = (1, 1);
        fake.Fails = args => args[0] == "/SETDCVALUEINDEX" && args[4] == "0";
        Assert.ThrowsException<InvalidOperationException>(tweak.Apply);
        Assert.AreEqual((1, 1), fake.Usb[TweaksEngine.BalancedScheme]);
        Assert.IsFalse(tweak.HasRecordedState);
    }

    // ── Services ─────────────────────────────────────────────────────────────

    private static ServiceControl FakeService(List<string> calls, Func<string[], (int, string)> answer) =>
        new(args => { calls.Add(string.Join(' ', args)); return answer(args); }, _ => (2, 1), TimeSpan.Zero);

    [TestMethod]
    public void ServiceControl_DisablesBeforeStoppingAndAcceptsOnlyDocumentedCodes()
    {
        var calls = new List<string>();
        var stopped = FakeService(calls, args => args[0] == "stop" ? (1062, "") : (0, "        STATE              : 1  STOPPED"));
        stopped.DisableAndStop("Svc");
        CollectionAssert.AreEqual(new[] { "config Svc start= disabled", "stop Svc", "query Svc" }, calls);

        var denied = FakeService([], args => args[0] == "stop" ? (5, "Access is denied.") : (0, "STATE : 4  RUNNING"));
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => denied.Stop("Svc")).Message, "error 5");

        var stuck = FakeService([], _ => (0, "        DURUM              : 3  STOP_PENDING"));
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => stuck.Stop("Svc")).Message, "STOP_PENDING");
    }

    [TestMethod]
    public void ServiceControl_RestoresTheSavedStartTypeAndOnlyStartsWhatWasRunning()
    {
        var calls = new List<string>();
        var control = FakeService(calls, _ => (0, "STATE : 4  RUNNING"));
        control.Restore("Svc", new ServiceStateSnapshot(2, 1, WasRunning: true), "auto");
        CollectionAssert.AreEqual(new[] { "config Svc start= delayed-auto", "start Svc", "query Svc" }, calls);

        calls.Clear();
        control.Restore("Svc", new ServiceStateSnapshot(3, null, WasRunning: false), "auto");
        CollectionAssert.AreEqual(new[] { "config Svc start= demand" }, calls);
    }

    [TestMethod]
    public void PartialChange_UndoesOnlyWhenThisCallCapturedTheOriginal()
    {
        int undone = 0;
        void Fail() => throw new InvalidOperationException("Step two failed.");
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(() => PartialChange.Run(true, Fail, () => undone++)).Message, "undone");
        Assert.ThrowsException<InvalidOperationException>(() => PartialChange.Run(false, Fail, () => undone++));
        Assert.AreEqual(1, undone);
    }

    [TestMethod]
    public void Timer_ReleasingWhatWasNotHeldIsNotAnError()
    {
        const int notSet = unchecked((int)0xC0000245);
        Assert.IsTrue(TweaksEngine.IsTimerCallAccepted(enable: false, notSet));
        Assert.IsFalse(TweaksEngine.IsTimerCallAccepted(enable: true, notSet));
        Assert.IsFalse(TweaksEngine.IsTimerCallAccepted(enable: false, unchecked((int)0xC0000022)));
    }

    [TestMethod]
    public void GameMode_ApplyingAgainRecordsNewAdaptersAndKeepsTheOldOriginals()
    {
        var saved = new[] { new TweaksEngine.NagleInterfaceState("{A}", null, 2) };
        var merged = TweaksEngine.AddNewAdapters(saved, [new("{a}", 1, 1), new("{B}", null, null)])!;
        CollectionAssert.AreEqual(new[] { saved[0], new TweaksEngine.NagleInterfaceState("{B}", null, null) }, merged);
        Assert.IsNull(TweaksEngine.AddNewAdapters(null, saved));
    }

    [TestMethod]
    public void AudioPriority_FailsWhenTheAudioEngineIsNotRunning()
    {
        var tweak = new AudioPriorityTweak(() => [], _temp);
        StringAssert.Contains(Assert.ThrowsException<InvalidOperationException>(tweak.Apply).Message, "not running");
        Assert.IsFalse(tweak.HasRecordedState);
    }

    [TestMethod]
    public void GamingQos_NamesTheProcessesThatCarryGameTraffic() =>
        CollectionAssert.AreEquivalent(new[] { "cs2", "VALORANT-Win64-Shipping" }, NetworkQosTweak.Games);

    [TestMethod]
    public void MemoryTrim_SkipsEveryProcessOfTheAppInUse()
    {
        Assert.IsFalse(OptimizerEngine.ShouldTrim(5000, "Chrome", "chrome"));
        Assert.IsFalse(OptimizerEngine.ShouldTrim(4, "System", null));
        Assert.IsFalse(OptimizerEngine.ShouldTrim(5000, "dwm", null));
        Assert.IsTrue(OptimizerEngine.ShouldTrim(5000, "Spotify", "chrome"));
    }

    // ── Temp files ───────────────────────────────────────────────────────────

    private string OldFile(params string[] parts)
    {
        string path = Path.Combine([_temp, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        SetAge(path);
        return path;
    }

    private static void SetAge(string path)
    {
        var old = DateTime.UtcNow.AddDays(-3);
        if (Directory.Exists(path)) { Directory.SetCreationTimeUtc(path, old); Directory.SetLastWriteTimeUtc(path, old); }
        else { File.SetCreationTimeUtc(path, old); File.SetLastWriteTimeUtc(path, old); }
    }

    [TestMethod]
    public void TempCleaner_KeepsAFolderWithRecentFilesInsideAndDeletesOldOnes()
    {
        string root = Path.Combine(_temp, "root");
        string oldFile = OldFile("root", "old.tmp");
        string oldNested = OldFile("root", "done", "deep", "old.tmp");
        string activeOld = OldFile("root", "active", "deep", "old.tmp");
        string activeNew = Path.Combine(root, "active", "deep", "new.tmp");
        File.WriteAllText(activeNew, "x");
        foreach (string folder in Directory.GetDirectories(root, "*", SearchOption.AllDirectories)) SetAge(folder);

        Assert.AreEqual(2, TempCleaner.PurgeOldFiles(root, DateTime.UtcNow.AddHours(-24)));

        Assert.IsFalse(File.Exists(oldFile));
        Assert.IsFalse(File.Exists(oldNested));
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "done")));
        Assert.IsTrue(File.Exists(activeOld));
        Assert.IsTrue(File.Exists(activeNew));
    }

    [TestMethod]
    public void TempCleaner_DoesNotFollowLinks()
    {
        string outside = OldFile("outside", "keep.txt");
        string folder = Path.GetDirectoryName(OldFile("root", "folder", "old.tmp"))!;
        string link = Path.Combine(folder, "link");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.GetDirectoryName(outside)}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!)
            mklink.WaitForExit();
        Assert.IsTrue(Directory.Exists(link), "The junction could not be created.");
        try
        {
            TempCleaner.PurgeOldFiles(Path.Combine(_temp, "root"), DateTime.UtcNow.AddDays(1));
            Assert.IsTrue(File.Exists(outside));
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }

    // ── Hosts file ───────────────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow("")]
    [DataRow("127.0.0.1 nas.local")]
    [DataRow("127.0.0.1 nas.local\r\n")]
    [DataRow("# not\u00e9\n10.0.0.1 box\n")]
    public void Hosts_ApplyAndRevertGiveBackTheSameBytes(string text)
    {
        string path = Path.Combine(_temp, "hosts");
        byte[] original = Encoding.Latin1.GetBytes(text);
        File.WriteAllBytes(path, original);
        var tweak = new HostsBlockTweak(path);

        tweak.Apply();
        Assert.IsTrue(tweak.IsApplied);
        Assert.IsTrue(tweak.HasRecordedState);
        CollectionAssert.IsSubsetOf(text.Split('\n').Select(l => l.Trim()).ToArray(), File.ReadAllLines(path, Encoding.Latin1).Append("").ToArray());
        byte[] applied = File.ReadAllBytes(path);
        tweak.Apply();
        CollectionAssert.AreEqual(applied, File.ReadAllBytes(path));

        tweak.Revert();
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.IsFalse(tweak.HasRecordedState);
    }

    [TestMethod]
    public void Hosts_RemovesGluedEntriesButNoOtherLines()
    {
        const string text = "#\t::1             localhost127.0.0.1 telemetry.microsoft.com\r\n" +
            "#127.0.0.1 telemetry.microsoft.com\r\n" +
            "127.0.0.1 telemetry.microsoft.com.example\r\n" +
            "# BEGIN ZeroInertia Telemetry Block\r\n127.0.0.1 telemetry.microsoft.com\r\n# END ZeroInertia Telemetry Block\r\n";
        Assert.AreEqual(text.Replace("localhost127.0.0.1 telemetry.microsoft.com", "localhost"), HostsFileEdit.Remove(text));
    }

    [TestMethod]
    public void Hosts_RefusesUtf16WithoutChangingTheFile()
    {
        string path = Path.Combine(_temp, "hosts");
        File.WriteAllText(path, "127.0.0.1 nas.local", Encoding.Unicode);
        byte[] original = File.ReadAllBytes(path);
        Assert.ThrowsException<InvalidOperationException>(new HostsBlockTweak(path).Apply);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
    }

    // ── One-shot actions and registry ownership ──────────────────────────────

    [TestMethod]
    public void OneShotActions_AreNeverAppliedAndRefuseRevert()
    {
        TweakRegistry.Initialize();
        var oneShots = TweakRegistry.RegisteredTweaks.Where(t => t.IsOneShot).ToArray();
        CollectionAssert.AreEquivalent(
            new[] { "Flush Network Cache", "Purge Temp Caches", "Deep UWP Bloatware Stripper", "NVMe / SSD Force-TRIM" },
            oneShots.Select(t => t.Name).ToArray());
        foreach (var tweak in oneShots)
        {
            Assert.IsFalse(tweak.IsApplied, tweak.Name);
            Assert.IsFalse(tweak.HasRecordedState, tweak.Name);
            Assert.ThrowsException<InvalidOperationException>(tweak.Revert, tweak.Name);
        }
    }

    [TestMethod]
    public void RegistryValues_HaveOneOwnerExceptTheThreeUpdateModes()
    {
        TweakRegistry.Initialize();
        var shared = TweakRegistry.RegisteredTweaks.OfType<RecoverableRegistryTweakAction>()
            .Select(t => t.EffectiveSpec).DistinctBy(s => s.ActionId)
            .SelectMany(s => s.Targets.Select(t => (t.RecoveryTarget, s.ActionId)))
            .GroupBy(x => x.RecoveryTarget, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g.Select(x => x.ActionId)).Distinct().ToArray();
        CollectionAssert.IsSubsetOf(shared, new[] { "core.pause-windows-updates", "winutil.updates.security", "winutil.updates.disable-policy" });
    }

    private static RecoveryManifest Record(string actionId, params string[] targets) =>
        new(1, Guid.NewGuid(), actionId, 1, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, RecoveryStage.Applied,
            targets.Select((t, i) => new RecoveryResourceRecord($"reg-{i}", RecoveryKind.RegistryValue, t, [], default, default, ResourceStage.Applied)).ToArray());

    [TestMethod]
    public void UpdateModes_NameTheTweakThatMustBeRevertedFirst()
    {
        var pause = CoreRegistryCatalog.PauseWindowsUpdatesSpec;
        var security = WinUtilCatalog.FindByActionId("winutil.updates.security")!;
        var active = new[] { Record(pause.ActionId, pause.Targets.Select(t => t.RecoveryTarget).ToArray()) };
        Assert.AreEqual(pause.Name, RecoverableRegistryTweakAction.FindConflict(security, active));
        Assert.IsNull(RecoverableRegistryTweakAction.FindConflict(pause, active));
        Assert.IsNull(RecoverableRegistryTweakAction.FindConflict(CoreRegistryCatalog.EdgeBackgroundSpec, active));
    }

    [TestMethod]
    public void EarlierRecords_StayRestorableAfterATweakChanges()
    {
        string[] old =
        [
            @"Registry64:HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDa",
            @"Registry64:HKCU\Software\Policies\Microsoft\Windows\Explorer\DisableSearchBoxSuggestions",
            @"Registry64:HKCU\Software\Policies\Microsoft\Windows\WindowsCopilot\TurnOffWindowsCopilot"
        ];
        foreach (string target in old) Assert.IsNotNull(SystemOptimizer.Core.Recovery.KnownRegistryTargets.Find(target), target);
        var current = CoreRegistryCatalog.TaskbarClutterSpec;
        Assert.IsTrue(current.Targets.Any(t => t.Hive == RegistryHive.LocalMachine && t.ValueName == "AllowNewsAndInterests" && t.DesiredValue!.Number == 0));
        foreach (var target in current.Targets.Concat(CoreRegistryCatalog.AutoGameSpec.Targets))
            Assert.IsNotNull(SystemOptimizer.Core.Recovery.KnownRegistryTargets.Find(target.RecoveryTarget), target.RecoveryTarget);
    }

    // ── Windows apps ─────────────────────────────────────────────────────────

    [TestMethod]
    public void AppRemoval_NamesEveryAppAndAFailedScanIsNotClean()
    {
        int names = DebloatService.RemovedAppNames.Split(", ").Length;
        Assert.AreEqual(DebloatService.BloatwarePackages.Length, names);
        StringAssert.Contains(new UwpBloatwareTweak().Description, DebloatService.RemovedAppNames);

        Assert.AreEqual(0, DebloatService.ParseScanResult(0, "0\r\n", ""));
        Assert.ThrowsException<InvalidOperationException>(() => DebloatService.ParseScanResult(1, "", "Access denied"));
        Assert.ThrowsException<InvalidOperationException>(() => DebloatService.ParseScanResult(0, "", ""));
    }

    // ── Deep Purge ───────────────────────────────────────────────────────────

    private static InstalledAppInfo App(string name, string location = "", string uninstall = @"C:\Fake\uninstall.exe", string publisher = "") => new()
    {
        DisplayName = name,
        DisplayVersion = "1.0",
        Publisher = publisher,
        UninstallString = uninstall,
        QuietUninstallString = "",
        InstallLocation = location,
        UninstallRegistryKey = $@"HKEY_CURRENT_USER\SOFTWARE\Fake\Uninstall\{name}"
    };

    /// <param name="installed">Entries that exist now. An app that is not in the list counts as removed.</param>
    private DeepPurgeService Purge(List<InstalledAppInfo> installed, Func<string, string, int?>? run = null, bool copyRunning = false) =>
        new([_temp], () => installed.ToArray(), key => installed.Any(a => a.UninstallRegistryKey == key),
            (exe, args, _) => Task.FromResult(run == null ? 0 : run(exe, args)), () => copyRunning, TimeSpan.Zero);

    [TestMethod]
    public async Task DeepPurge_OffersNoLeftoversUntilTheAppIsReallyGone()
    {
        var app = App("ZiFakeApp");
        string folder = Directory.CreateDirectory(Path.Combine(_temp, "ZiFakeApp")).FullName;
        var installed = new List<InstalledAppInfo> { app };
        var service = Purge(installed);

        Assert.AreEqual(UninstallOutcome.StillInstalled, (await service.UninstallAsync(app)).Outcome, "Exit code 0 alone is not proof.");
        var scan = await service.ScanForLeftoversAsync(app);
        Assert.IsTrue(scan.AppStillInstalled);
        Assert.AreEqual(0, scan.LeftoverDirectories.Count);
        Assert.ThrowsException<InvalidOperationException>(new DeepPurgeCleanupAction(app, new() { LeftoverDirectories = [folder] }, () => true).Apply);
        Assert.IsTrue(Directory.Exists(folder));

        installed.Clear();
        CollectionAssert.AreEqual(new[] { folder }, (await service.ScanForLeftoversAsync(app)).LeftoverDirectories);
        new DeepPurgeCleanupAction(app, new() { LeftoverDirectories = [folder] }, () => false).Apply();
        Assert.IsFalse(Directory.Exists(folder));

        app.UninstallRegistryKey = "";
        Assert.IsTrue(service.IsStillInstalled(app), "An unknown entry must count as installed.");
    }

    [TestMethod]
    public async Task DeepPurge_ReportsWhatTheUninstallerDid()
    {
        var app = App("ZiFakeApp");
        var installed = new List<InstalledAppInfo> { app };
        Assert.AreEqual(UninstallOutcome.StillRunning, (await Purge(installed, (_, _) => null).UninstallAsync(app)).Outcome);
        Assert.AreEqual(UninstallOutcome.NotStarted,
            (await Purge(installed, (_, _) => throw new System.ComponentModel.Win32Exception(1223)).UninstallAsync(app)).Outcome);
        Assert.AreEqual(UninstallOutcome.NotStarted, (await Purge(installed).UninstallAsync(App("ZiFakeApp", uninstall: ""))).Outcome);

        var removed = await Purge(installed, (_, _) => { installed.Clear(); return 3010; }).UninstallAsync(app);
        Assert.AreEqual(UninstallOutcome.Removed, removed.Outcome);
        Assert.IsTrue(removed.RestartRequired);
    }

    [TestMethod]
    public async Task DeepPurge_NeverOffersAFolderAnotherAppUses()
    {
        var app = App("ZiFakeApp", publisher: "ZiVendor");
        string shared = Directory.CreateDirectory(Path.Combine(_temp, "ZiFakeApp", "plugins")).Parent!.FullName;
        string own = Directory.CreateDirectory(Path.Combine(_temp, "ZiVendor", "ZiFakeApp")).FullName;

        async Task<List<string>> Scan(params InstalledAppInfo[] others) => (await Purge([.. others]).ScanForLeftoversAsync(app)).LeftoverDirectories;

        CollectionAssert.AreEquivalent(new[] { shared, own }, await Scan());
        CollectionAssert.AreEqual(new[] { own }, await Scan(App("Other", Path.Combine(shared, "plugins"))));
        CollectionAssert.AreEqual(new[] { own }, await Scan(App("Other", uninstall: $"\"{Path.Combine(shared, "unins.exe")}\" /S")));
        CollectionAssert.AreEqual(new[] { shared }, await Scan(App("Other", Path.Combine(_temp, "ZiVendor"))));
        CollectionAssert.AreEquivalent(new[] { shared, own }, await Scan(App("Other", _temp)), "A whole root is not one app's folder.");
        Assert.AreEqual(0, (await Scan(App("ZiFakeApp 2"))).Count);
    }

    [TestMethod]
    public async Task DeepPurge_KnowsSharedFolders_WhenThePublisherIsACompanyName()
    {
        var suite = App("ZiSuite", publisher: "ZiVendor Inc.");
        string folder = Directory.CreateDirectory(Path.Combine(_temp, "ZiVendor Inc", "ZiSuite", "Plugin")).FullName;
        Assert.AreEqual(0, (await Purge([App("Plugin", folder)]).ScanForLeftoversAsync(suite)).LeftoverDirectories.Count);

        Directory.CreateDirectory(Path.Combine(_temp, "ZiVendor"));
        var shared = await Purge([App("Other product", publisher: "ZiVendor Inc.")]).ScanForLeftoversAsync(App("ZiVendor"));
        Assert.AreEqual(0, shared.LeftoverDirectories.Count);
        StringAssert.Contains(shared.SkippedReason!, "Other product");
    }

    [TestMethod]
    public async Task DeepPurge_NoticesTheAppIsGone_WhileTheUninstallerStaysOpen()
    {
        var app = App("ZiFakeApp");
        bool present = true;
        var neverEnds = new TaskCompletionSource<int?>();
        var service = new DeepPurgeService([_temp], () => [], _ => present,
            (_, _, _) => { present = false; return neverEnds.Task; }, () => false, TimeSpan.Zero);
        var result = await service.UninstallAsync(app).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(UninstallOutcome.Removed, result.Outcome);
    }

    [TestMethod]
    public void DeepPurge_UninstallsMsiAppsInsteadOfRepairingThem()
    {
        const string code = "{23170F69-40C1-2702-2201-000001000000}";
        Assert.AreEqual("/X" + code, DeepPurgeService.ToUninstallArguments("MsiExec.exe", "/I" + code));
        Assert.AreEqual("/X " + code + " /qb", DeepPurgeService.ToUninstallArguments(@"C:\Windows\System32\msiexec.exe", "/i " + code + " /qb"));
        Assert.AreEqual("/X" + code, DeepPurgeService.ToUninstallArguments("msiexec", "/X" + code));
        Assert.AreEqual("/I" + code, DeepPurgeService.ToUninstallArguments(@"C:\App\setup.exe", "/I" + code));
    }

    [TestMethod]
    public void DeepPurge_FindsARealUninstallEntryAndMissesAMadeUpOne()
    {
        const string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        Assert.IsFalse(DeepPurgeService.UninstallEntryExists($@"HKEY_LOCAL_MACHINE\{root}\{Guid.NewGuid():N}"));
        Assert.IsTrue(DeepPurgeService.UninstallEntryExists("not a registry path"));
        using var key = Registry.LocalMachine.OpenSubKey(root);
        string? real = key?.GetSubKeyNames().FirstOrDefault(n => { using var k = key.OpenSubKey(n); return k?.GetValue("DisplayName") is string s && s.Trim().Length > 0; });
        if (real != null) Assert.IsTrue(DeepPurgeService.UninstallEntryExists($@"HKEY_LOCAL_MACHINE\{root}\{real}"));
    }
}
