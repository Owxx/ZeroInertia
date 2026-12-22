using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SystemOptimizer.Core;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests;

/// <summary>Services must report what really happened: no invented readings, no success that did not occur.</summary>
[TestClass]
public class ServiceTruthfulnessTests
{
    private IAuditLogger _previousAuditLogger = null!;
    private MockAuditLogger _audit = null!;
    private string _tempDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _previousAuditLogger = SafetyCore.AuditLogger;
        SafetyCore.AuditLogger = _audit = new MockAuditLogger();
        _tempDir = Path.Combine(Path.GetTempPath(), "zi_truth_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SafetyCore.AuditLogger = _previousAuditLogger;
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    // ── InstallerService ─────────────────────────────────────────────────────

    /// <summary>A fake package manager that starts a fake installer, which needs about two seconds.</summary>
    private string WriteFakePackageManager()
    {
        File.WriteAllText(Path.Combine(_tempDir, "installer.cmd"),
            "@echo started>\"%~dp0started.txt\"\r\n@ping -n 3 127.0.0.1 >nul\r\n@echo done>\"%~dp0done.txt\"\r\n");
        string manager = Path.Combine(_tempDir, "manager.cmd");
        File.WriteAllText(manager, "@cmd /c \"%~dp0installer.cmd\"\r\n");
        return manager;
    }

    private async Task<bool> AppearsAsync(string fileName, int timeoutMs)
    {
        string path = Path.Combine(_tempDir, fileName);
        for (int waited = 0; waited < timeoutMs && !File.Exists(path); waited += 50) await Task.Delay(50);
        return File.Exists(path);
    }

    [TestMethod]
    public async Task Installer_UserCancel_StopsThePackageManager_ButLetsARunningInstallerFinish()
    {
        using var cancel = new CancellationTokenSource();
        var run = InstallerService.RunProcessAsync("cmd.exe", ["/c", WriteFakePackageManager()], timeout: null, cancel.Token);
        Assert.IsTrue(await AppearsAsync("started.txt", 10_000), "The fake installer did not start.");

        cancel.Cancel();
        var result = await run;

        Assert.IsTrue(result.Cancelled);
        Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "done.txt")), "Cancelling should not wait for the installer.");
        Assert.IsTrue(await AppearsAsync("done.txt", 15_000), "The running installer was killed by the cancel.");
    }

    [TestMethod]
    public async Task Installer_QueryTimeout_KillsTheWholeTree()
    {
        var result = await InstallerService.RunProcessAsync("cmd.exe", ["/c", WriteFakePackageManager()], TimeSpan.FromSeconds(1), default);
        Assert.IsFalse(result.Cancelled);
        StringAssert.Contains(result.Output, "Timed out");
        Assert.IsFalse(await AppearsAsync("done.txt", 4_000));
    }

    [TestMethod]
    public async Task Installer_CancelledBeforeStart_StartsNothing()
    {
        var result = await InstallerService.RunPackageActionAsync(
            PackageManagerBackend.Winget, "Vendor.App", "App", uninstall: false, new CancellationToken(canceled: true));
        Assert.IsTrue(result.Cancelled);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, _audit.LogEntries.Count);
    }

    [DataTestMethod]
    [DataRow(PackageManagerBackend.Winget, false, 0, "Succeeded")]
    [DataRow(PackageManagerBackend.Winget, false, unchecked((int)0x8A15002B), "AlreadyDone")]
    [DataRow(PackageManagerBackend.Winget, false, unchecked((int)0x8A150109), "RestartRequired")]
    [DataRow(PackageManagerBackend.Winget, false, unchecked((int)0x8A15010B), "RestartRequired")]
    [DataRow(PackageManagerBackend.Winget, false, unchecked((int)0x8A15010A), "Failed")]
    [DataRow(PackageManagerBackend.Winget, true, unchecked((int)0x8A150014), "Failed")]
    [DataRow(PackageManagerBackend.Chocolatey, false, 3010, "RestartRequired")]
    [DataRow(PackageManagerBackend.Chocolatey, true, 1641, "RestartRequired")]
    [DataRow(PackageManagerBackend.Chocolatey, true, 1605, "AlreadyDone")]
    [DataRow(PackageManagerBackend.Chocolatey, false, 1605, "Failed")]
    [DataRow(PackageManagerBackend.Chocolatey, false, 1, "Failed")]
    public void Installer_ExitCodes_SeparateRestartRequiredFromFailure(PackageManagerBackend backend, bool uninstall, int code, string expected)
        => Assert.AreEqual(expected, InstallerService.ClassifyExitCode(backend, uninstall, code).ToString());

    [TestMethod]
    public void Installer_WingetChanges_NeverWaitForAPrompt()
    {
        foreach (var args in new[]
        {
            InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "Git.Git"),
            InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "msstore:9WZDNCRFJ3TJ"),
            InstallerService.BuildUninstallArgs(PackageManagerBackend.Winget, "Git.Git"),
            InstallerService.BuildUninstallArgs(PackageManagerBackend.Winget, "msstore:9WZDNCRFJ3TJ"),
            InstallerService.BuildUpgradeAllArgs(PackageManagerBackend.Winget)
        })
        {
            CollectionAssert.Contains(args, "--disable-interactivity");
            CollectionAssert.Contains(args, "--accept-source-agreements");
        }
    }

    // ── Frame rate ───────────────────────────────────────────────────────────

    private const uint Self = 1, Game = 100, Browser = 200, OtherApp = 300;
    private const long FrameAt60 = 166_667;

    private static long RecordFrames(FrameRateTracker tracker, uint pid, long start, int count, Func<int, long>? ticks = null)
    {
        long t = start;
        for (int i = 0; i < count; i++)
        {
            tracker.RecordPresent(pid, t);
            t += ticks?.Invoke(i) ?? FrameAt60;
        }
        return t;
    }

    [TestMethod]
    public void Fps_FocusedAppWithoutPresents_NeverShowsAnotherProcess()
    {
        var tracker = new FrameRateTracker(Self);
        long now = RecordFrames(tracker, Browser, 1_000_000_000, 60);

        foreach (uint focused in new[] { OtherApp, Self, 0u })
            Assert.AreEqual(FpsMonitorState.Idle, tracker.ComputeSnapshot(focused, now, _ => "x").State, $"Focused PID {focused}");
    }

    [TestMethod]
    public void Fps_OwnWindowFocused_KeepsTheLastFocusedGame_NotTheNewestPresenter()
    {
        var tracker = new FrameRateTracker(Self);
        long now = RecordFrames(tracker, Game, 1_000_000_000, 60);
        Assert.AreEqual(Game, tracker.ComputeSnapshot(Game, now, _ => "game").ActiveProcessId);

        RecordFrames(tracker, Browser, now - 500_000, 6);
        Assert.AreEqual(Game, tracker.ComputeSnapshot(Self, now + 500_000, _ => "game").ActiveProcessId);
        Assert.AreEqual(FpsMonitorState.Idle, tracker.ComputeSnapshot(OtherApp, now + 500_000, _ => "x").State);
    }

    [TestMethod]
    public void OnePercentLow_UsesThirtySeconds_SoOneHitchDoesNotDecideIt()
    {
        var tracker = new FrameRateTracker(Self);
        // 25 s at 60 FPS with a single 50 ms hitch inside the last second.
        long now = RecordFrames(tracker, Game, 1_000_000_000, 1500, i => i == 1470 ? 500_000 : FrameAt60);
        Assert.AreEqual(60.0, tracker.ComputeSnapshot(Game, now, _ => "game").OnePercentLowFps, 0.2);

        // 2% of the frames at 25 ms must show up as 40 FPS.
        var stutter = new FrameRateTracker(Self);
        now = RecordFrames(stutter, Game, 1_000_000_000, 1500, i => i % 50 == 0 ? 250_000 : FrameAt60);
        Assert.AreEqual(40.0, stutter.ComputeSnapshot(Game, now, _ => "game").OnePercentLowFps, 0.2);
    }

    [TestMethod]
    public void OnePercentLow_IsUnavailable_UntilThereAreEnoughFrames()
    {
        var tracker = new FrameRateTracker(Self);
        long now = RecordFrames(tracker, Game, 1_000_000_000, 60);
        var snapshot = tracker.ComputeSnapshot(Game, now, _ => "game");
        Assert.AreEqual(FpsMonitorState.Active, snapshot.State);
        Assert.AreEqual(60.0, snapshot.Fps, 0.2);
        Assert.IsTrue(double.IsNaN(snapshot.OnePercentLowFps));
    }

    [TestMethod]
    public void EtwSession_UnexpectedEnd_IsExplained_AndARequestedStopIsNot()
    {
        var stoppedByOthers = new EtwSessionState();
        Assert.IsTrue(stoppedByOthers.IsRunning);
        stoppedByOthers.OnEnded(0);
        Assert.IsFalse(stoppedByOthers.IsRunning);
        StringAssert.Contains(stoppedByOthers.EndReason!, "Another program");

        var stoppedByUs = new EtwSessionState();
        stoppedByUs.RequestStop();
        stoppedByUs.OnEnded(1223);
        Assert.IsNull(stoppedByUs.EndReason);
    }

    // ── Sensors ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void CpuClock_IsLiveOrUnavailable_NeverTheNominalValue()
    {
        Assert.AreEqual(4842.0, OverlayHardwareSensorService.ComputeCpuClockMhz(4842, 127, () => 3801));
        Assert.AreEqual(1900.5, OverlayHardwareSensorService.ComputeCpuClockMhz(null, 50, () => 3801)!.Value, 0.01);
        Assert.IsNull(OverlayHardwareSensorService.ComputeCpuClockMhz(null, null, () => 3801));
        Assert.IsNull(OverlayHardwareSensorService.ComputeCpuClockMhz(null, 50, () => null));
    }

    [TestMethod]
    public void CpuPower_CountsOnlyPackageMeters()
    {
        Assert.AreEqual(15.6, OverlayHardwareSensorService.ComputeCpuPackageWatts(
            [("Socket Power", 19_970), ("RAPL_Package0_PKG", 15_600), ("RAPL_Package0_Core0_CORE", 900), ("CPU Power", 0)])!.Value, 0.001);
        Assert.IsNull(OverlayHardwareSensorService.ComputeCpuPackageWatts([("CPU Power", 0), ("_Total", 0)]));
    }

    [TestMethod]
    public void GpuLoad_AddsProcessesPerEngine_AndReportsTheBusiestEngine()
    {
        const string iGpu3D = "luid_0x0_0x1_phys_0_eng_0_engtype_3D", dGpu3D = "luid_0x0_0x2_phys_0_eng_0_engtype_3D";
        Assert.AreEqual(70.0, OverlayHardwareSensorService.ComputeGpuLoadPct(
            [($"pid_10_{dGpu3D}", 40), ($"pid_11_{dGpu3D}", 30), ($"pid_10_{iGpu3D}", 50), ("pid_10_luid_0x0_0x2_phys_0_eng_3_engtype_Copy", 20)]));
        Assert.AreEqual(0.0, OverlayHardwareSensorService.ComputeGpuLoadPct([($"pid_10_{dGpu3D}", 0)]));
        Assert.IsNull(OverlayHardwareSensorService.ComputeGpuLoadPct([]));
    }

    [TestMethod]
    public void Temperature_IgnoresPlaceholderZones_AndTakesTheHottestWorkingOne()
    {
        var selector = new ThermalZoneSelector();
        Assert.IsTrue(double.IsNaN(selector.Select([("TZ01", 2932), ("THRM", 3302)])), "One reading cannot show which zone works.");
        Assert.AreEqual(58.05, selector.Select([("TZ01", 2932), ("THRM", 3312)]), 0.01);
        Assert.AreEqual(58.05, selector.Select([("TZ01", 2932), ("THRM", 3312), ("BAD", 0)]), 0.01);
        Assert.AreEqual(61.05, selector.Select([("TZ01", 2942), ("THRM", 3342)]), 0.01);
    }

    [TestMethod]
    public void DriveHealth_IsTyped_AndTheWorstDriveDecides()
    {
        var healthy = new DriveHealthReport([new("0", "Disk A", HardwareService.ParseHealthStatus("0"), 3)]);
        Assert.AreEqual(DriveHealthStatus.Healthy, healthy.Overall);
        Assert.AreEqual("1 drive healthy", healthy.Summary);
        StringAssert.StartsWith(healthy.Details, "1 drive healthy");
        StringAssert.Contains(healthy.Details, "Wear: 3%");

        var mixed = new DriveHealthReport([new("0", "A", DriveHealthStatus.Healthy, null), new("1", "B", HardwareService.ParseHealthStatus("2"), null)]);
        Assert.AreEqual(DriveHealthStatus.Unhealthy, mixed.Overall);
        Assert.IsFalse(mixed.Summary.Contains("healthy", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(DriveHealthStatus.Unknown, new DriveHealthReport([], "No data.").Overall);
        Assert.AreEqual(DriveHealthStatus.Unknown, HardwareService.ParseHealthStatus("5"));
    }

    // ── Hardware actions ─────────────────────────────────────────────────────

    [TestMethod]
    public void ShaderCachePurge_CountsDeletedBytesAndLockedFiles()
    {
        string nested = Path.Combine(_tempDir, "cache", "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(_tempDir, "cache", "a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(nested, "b.bin"), new byte[50]);
        string locked = Path.Combine(nested, "locked.bin");
        using (new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var counts = HardwareService.DeleteCacheFiles([Path.Combine(_tempDir, "cache"), Path.Combine(_tempDir, "missing")]);
            Assert.AreEqual((2, 150L, 1), counts);
        }
        Assert.IsTrue(File.Exists(locked));

        var ok = new SafetyExecutionResult(true, SafetyExecutionOutcome.Succeeded);
        StringAssert.Contains(new ShaderCachePurgeResult(ok, 2, 3L << 20, 1).Message, "1 in use were skipped");
        StringAssert.Contains(new ShaderCachePurgeResult(ok, 0, 0, 0).Message, "No shader cache files");
    }


    [TestMethod]
    public void Trim_OnlyRetrims_AndNeverStartsADefrag()
        => CollectionAssert.AreEqual(new[] { "C:", "/L" }, HardwareService.BuildTrimArguments("C:"));

    // ── DNS ──────────────────────────────────────────────────────────────────

    private sealed class FakeDnsStore(bool hasIpv6 = true) : IAdapterDnsStore
    {
        private readonly Guid _id = Guid.NewGuid();
        public bool HasIpv6 = hasIpv6;
        public DnsFamilySettings Ipv4 = DnsFamilySettings.Automatic;
        public DnsFamilySettings Ipv6 = DnsFamilySettings.Automatic;
        public Func<bool, DnsFamilySettings, Exception?> FailWrite = (_, _) => null;
        public bool IgnoreWrites;

        public (Guid Id, bool HasIpv6)? Find(string adapterName) => adapterName == "Wi-Fi" ? (_id, HasIpv6) : null;
        public DnsFamilySettings Read(Guid adapterId, bool ipv6) => ipv6 ? Ipv6 : Ipv4;
        public void Write(Guid adapterId, bool ipv6, DnsFamilySettings settings, bool includeProfile)
        {
            if (FailWrite(ipv6, settings) is { } error) throw error;
            if (IgnoreWrites) return;
            var current = ipv6 ? Ipv6 : Ipv4;
            var next = new DnsFamilySettings(settings.NameServer, includeProfile ? settings.ProfileNameServer : current.ProfileNameServer);
            if (ipv6) Ipv6 = next; else Ipv4 = next;
        }
    }

    private static NetworkService.DnsChange Use(string profileId)
    {
        var p = NetworkService.FindProfile(profileId)!;
        return new("network.dns.set", p.Name,
            NetworkService.UseServers(p.PrimaryIpv4, p.SecondaryIpv4), NetworkService.UseServers(p.PrimaryIpv6, p.SecondaryIpv6));
    }

    [TestMethod]
    public void Dns_Profile_SetsBothIpVersions_IncludingTheListThatWins()
    {
        var store = new FakeDnsStore { Ipv4 = new("8.8.8.8,8.8.4.4", ""), Ipv6 = new("", "2001:4860:4860::8888") };
        var (ok, message) = NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("cloudflare_family"));

        Assert.IsTrue(ok, message);
        CollectionAssert.AreEqual(new[] { "1.1.1.3", "1.0.0.3" }, store.Ipv4.Servers.ToArray());
        CollectionAssert.AreEqual(new[] { "2606:4700:4700::1113", "2606:4700:4700::1003" }, store.Ipv6.Servers.ToArray());
        Assert.AreEqual("IPv4: 8.8.8.8, 8.8.4.4; IPv6: 2001:4860:4860::8888", _audit.LogEntries.Single().BeforeState);
    }

    [TestMethod]
    public void Dns_AdapterWithoutIpv6_ChangesIpv4Only_AndSaysSo()
    {
        var store = new FakeDnsStore(hasIpv6: false);
        var (ok, message) = NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("adguard"));
        Assert.IsTrue(ok);
        Assert.IsTrue(store.Ipv6.IsAutomatic);
        Assert.IsFalse(message.Contains("IPv6"));
    }

    [TestMethod]
    public void Dns_FailureHalfway_PutsThePreviousServersBack()
    {
        var original = new DnsFamilySettings("192.168.1.10", "");
        var store = new FakeDnsStore { Ipv4 = original, FailWrite = (ipv6, _) => ipv6 ? new Win32Exception(5) : null };
        var (ok, message) = NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("quad9"));

        Assert.IsFalse(ok);
        Assert.AreEqual(original, store.Ipv4);
        StringAssert.Contains(message, "Administrator rights");
        StringAssert.Contains(message, "previous settings are in place");
        Assert.AreEqual("Error", _audit.LogEntries.Single().AfterState);
    }

    [TestMethod]
    public void Dns_Restore_LeavesOtherSettingsAlone_AndKeepsTheRecord()
    {
        var home = new DnsFamilySettings("192.168.1.10", "");
        var homeIpv6 = new DnsFamilySettings("fd00::10", "");
        var store = new FakeDnsStore { Ipv4 = home, Ipv6 = homeIpv6 };
        Assert.IsTrue(NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("cloudflare")).Success);
        var applied = store.Ipv4;

        var otherNetwork = store.Ipv4 = new DnsFamilySettings("10.0.0.53", "");
        var (ok, message) = NetworkService.RestorePreviousDns(store, "Wi-Fi");
        Assert.IsFalse(ok);
        StringAssert.Contains(message, "192.168.1.10");
        Assert.AreEqual(otherNetwork, store.Ipv4);

        store.Ipv4 = applied;
        store.HasIpv6 = false;
        (ok, message) = NetworkService.RestorePreviousDns(store, "Wi-Fi");
        Assert.IsTrue(ok, message);
        StringAssert.Contains(message, "Turn IPv6 on");
        Assert.AreEqual(home, store.Ipv4);

        store.HasIpv6 = true;
        Assert.IsTrue(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success);
        Assert.AreEqual(homeIpv6, store.Ipv6);
        Assert.IsFalse(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success, "The saved state is used once.");
    }

    [TestMethod]
    public void Dns_SettingThatWindowsDidNotKeep_IsAFailure()
    {
        var (ok, message) = NetworkService.ChangeAdapterDns(new FakeDnsStore { IgnoreWrites = true }, "Wi-Fi", Use("google"));
        Assert.IsFalse(ok);
        StringAssert.Contains(message, "did not keep");
    }

    [TestMethod]
    public void Dns_Restore_ReturnsToTheUsersOwnServers_AfterSeveralChanges()
    {
        var pihole = new DnsFamilySettings("192.168.1.10", "");
        var store = new FakeDnsStore { Ipv4 = pihole };
        Assert.IsFalse(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success, "Nothing to restore yet.");

        Assert.IsTrue(NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("cloudflare")).Success);
        Assert.IsTrue(NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("google")).Success);
        Assert.IsTrue(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success);

        Assert.AreEqual(pihole, store.Ipv4);
        Assert.IsTrue(store.Ipv6.IsAutomatic);
        Assert.IsFalse(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success, "The saved state is used once.");

        // Servers set outside the app between two changes become the new original.
        Assert.IsTrue(NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("cloudflare")).Success);
        var work = store.Ipv4 = new DnsFamilySettings("10.0.0.53", "");
        Assert.IsTrue(NetworkService.ChangeAdapterDns(store, "Wi-Fi", Use("google")).Success);
        Assert.IsTrue(NetworkService.RestorePreviousDns(store, "Wi-Fi").Success);
        Assert.AreEqual(work, store.Ipv4);
    }

    // ── Icons and catalog ────────────────────────────────────────────────────

    private sealed class FakeHttp(byte[] png) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "slow.test") await Task.Delay(Timeout.Infinite, cancellationToken);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(png) };
        }
    }

    [TestMethod]
    public async Task IconDownload_SlowHost_FallsThroughToTheNextOne_ButUserCancelAborts()
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, new byte[16 * 16 * 4], 64)));
        using var png = new MemoryStream();
        encoder.Save(png);
        using var http = new HttpClient(new FakeHttp(png.ToArray()));
        Uri slow = new("https://slow.test/icon"), fast = new("https://fast.test/icon");

        Assert.IsNotNull(await PackageIconService.DownloadFirstUsableAsync(http, [slow, fast], TimeSpan.FromMilliseconds(100), default));

        using var cancel = new CancellationTokenSource(100);
        try
        {
            await PackageIconService.DownloadFirstUsableAsync(http, [slow, fast], TimeSpan.FromMinutes(1), cancel.Token);
            Assert.Fail("The user's cancel must abort.");
        }
        catch (OperationCanceledException) { }
    }

    [TestMethod]
    public void Catalog_OpenCode_UsesTheIdThatWingetHas()
        => Assert.AreEqual("Anomaly.OpenCode", WinUtilAppCatalog.AllApps.Single(a => a.Name == "OpenCode").WingetId);
}
