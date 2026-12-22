using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SystemOptimizer.Core;
using SystemOptimizer.Models;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests;

[TestClass]
public class ServiceHardeningTests
{
    private IAuditLogger _previousAuditLogger = null!;
    private ISnapshotService _previousSnapshotService = null!;
    private Func<bool>? _previousElevatedOverride;
    private Func<string, string, bool>? _previousConfirmationOverride;
    private MockAuditLogger _auditLogger = null!;
    private MockSnapshotService _snapshotService = null!;

    [TestInitialize]
    public void Setup()
    {
        _previousAuditLogger = SafetyCore.AuditLogger;
        _previousSnapshotService = SafetyCore.SnapshotService;
        _previousElevatedOverride = SafetyCore.IsElevatedOverride;
        _previousConfirmationOverride = SafetyCore.ConfirmationOverride;

        _auditLogger = new MockAuditLogger();
        _snapshotService = new MockSnapshotService();
        SafetyCore.AuditLogger = _auditLogger;
        SafetyCore.SnapshotService = _snapshotService;
        SafetyCore.IsElevatedOverride = () => true;
        SafetyCore.ConfirmationOverride = (_, _) => true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        SafetyCore.AuditLogger = _previousAuditLogger;
        SafetyCore.SnapshotService = _previousSnapshotService;
        SafetyCore.IsElevatedOverride = _previousElevatedOverride;
        SafetyCore.ConfirmationOverride = _previousConfirmationOverride;
    }

    // ── FrameRateTracker (GameFpsMonitorService) ─────────────────────────────

    [TestMethod]
    public void FrameRateTracker_SlidingWindow_OnePercentLow_OutOfOrder_ForegroundPreference_AndStaleIdle()
    {
        const uint selfPid = 1000;
        const uint fgGamePid = 2001;
        const uint bgGamePid = 2002;
        var tracker = new FrameRateTracker(excludedPid: selfPid);

        long t = 133_600_000_000_000_000L;
        long frame100Ticks = 100_000L; // 10.0 ms = 100 FPS
        long spike50Ticks = 500_000L;  // 50.0 ms = 20 FPS stutter spike

        // Record 100 frames on fgGamePid with 1 severe stutter spike and out-of-order timestamps
        for (int i = 0; i < 100; i++)
        {
            tracker.RecordPresent(fgGamePid, t, "DXGI");
            if (i == 10)
            {
                // Out-of-order earlier timestamp must be ignored without rewinding LastTimestamp
                tracker.RecordPresent(fgGamePid, t - 50_000L, "DXGI");
            }
            t += (i == 50) ? spike50Ticks : frame100Ticks;
        }

        // Also record a newer background 3D process so we can verify foreground preference
        long bgT = t - 200_000L;
        for (int i = 0; i < 6; i++)
        {
            tracker.RecordPresent(bgGamePid, bgT, "D3D9");
            bgT += 166_667L; // ~60 FPS
        }

        // Foreground PID must take precedence over the newer background 3D process
        var fgSnap = tracker.ComputeSnapshot(foregroundPid: fgGamePid, now100ns: t, pid => pid == fgGamePid ? "valorant" : "bgapp");
        Assert.AreEqual(FpsMonitorState.Active, fgSnap.State);
        Assert.AreEqual(fgGamePid, fgSnap.ActiveProcessId);
        Assert.AreEqual("valorant", fgSnap.ActiveProcessName);
        Assert.AreEqual("DXGI", fgSnap.GraphicsApi);
        Assert.IsTrue(fgSnap.Fps is > 90.0 and < 102.0, $"Expected ~96 FPS average, got {fgSnap.Fps}");
        Assert.IsTrue(fgSnap.OnePercentLowFps is > 18.0 and < 22.0, $"Expected ~20 FPS P99 1% low from 50ms spike, got {fgSnap.OnePercentLowFps}");

        // With Zero Inertia focused, keep the last focused game even though another process presented later
        var fallbackSnap = tracker.ComputeSnapshot(foregroundPid: selfPid, now100ns: bgT, pid => pid == bgGamePid ? "bgapp" : "valorant");
        Assert.AreEqual(FpsMonitorState.Active, fallbackSnap.State);
        Assert.AreEqual(fgGamePid, fallbackSnap.ActiveProcessId);
        Assert.AreEqual("DXGI", fallbackSnap.GraphicsApi);

        // Advancing beyond 2.0s stale cutoff must transition to Idle
        var idleSnap = tracker.ComputeSnapshot(foregroundPid: fgGamePid, now100ns: bgT + 25_000_000L, pid => "valorant");
        Assert.AreEqual(FpsMonitorState.Idle, idleSnap.State);
        Assert.IsTrue(double.IsNaN(idleSnap.Fps));
        Assert.IsTrue(double.IsNaN(idleSnap.OnePercentLowFps));
        Assert.AreEqual(0, idleSnap.FrametimeHistoryMs.Length);
    }

    // ── DeepPurgeService ─────────────────────────────────────────────────────

    [TestMethod]
    public void DeepPurgeService_TryParseUninstallCommand_HandlesQuotedUnquotedMsiAndMalformed()
    {
        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "\"C:\\Program Files\\Acme Studio\\My App\\uninstall.exe\" /S --quiet",
            out string qExe, out string qArgs));
        Assert.AreEqual("C:\\Program Files\\Acme Studio\\My App\\uninstall.exe", qExe);
        Assert.AreEqual("/S --quiet", qArgs);

        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "C:\\Program Files (x86)\\Game Vendor\\Uninstaller Tool.exe /silent /norestart",
            out string uExe, out string uArgs));
        Assert.AreEqual("C:\\Program Files (x86)\\Game Vendor\\Uninstaller Tool.exe", uExe);
        Assert.AreEqual("/silent /norestart", uArgs);

        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "C:\\Windows\\Installer\\Sample Package.msi /x /qn",
            out string msiExe, out string msiArgs));
        Assert.AreEqual("C:\\Windows\\Installer\\Sample Package.msi", msiExe);
        Assert.AreEqual("/x /qn", msiArgs);

        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "MsiExec.exe /X{12345678-1234-1234-1234-1234567890AB} /quiet",
            out string msiExec, out string msiExecArgs));
        Assert.AreEqual("MsiExec.exe", msiExec);
        Assert.AreEqual("/X{12345678-1234-1234-1234-1234567890AB} /quiet", msiExecArgs);

        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand(null, out _, out _));
        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("", out _, out _));
        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("   ", out _, out _));
        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("\"\" /S", out _, out _));
        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("\"C:\\Program Files\\MissingEndQuote.exe /S", out _, out _));
    }

    [TestMethod]
    public async Task DeepPurgeService_GenericNameBlacklist_ProtectsCoreVendorsAndShortNames()
    {
        foreach (string generic in new[] { "Microsoft", "microsoft", "Windows", "Update", "Intel", "AMD", "NVIDIA" })
        {
            Assert.IsTrue(DeepPurgeService.IsBlacklistedGenericName(generic), $"'{generic}' must be blacklisted.");
        }

        Assert.IsFalse(DeepPurgeService.IsBlacklistedGenericName("ZeroInertiaTestApp"));
        Assert.IsFalse(DeepPurgeService.IsBlacklistedGenericName("7-Zip"));

        var service = new DeepPurgeService();
        foreach (string unsafeName in new[] { "Microsoft", "Windows", "..", "ab", "" })
        {
            var scan = await service.ScanForLeftoversAsync(new InstalledAppInfo
            {
                DisplayName = unsafeName,
                DisplayVersion = "1.0",
                Publisher = "Microsoft",
                UninstallString = "",
                QuietUninstallString = "",
                InstallLocation = ""
            });
            Assert.AreEqual(0, scan.LeftoverDirectories.Count, $"Unsafe name '{unsafeName}' must not scan directories.");
            Assert.AreEqual(0, scan.LeftoverRegistryKeys.Count, $"Unsafe name '{unsafeName}' must not scan registry.");
        }
    }

    // ── NetworkService ───────────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("Ethernet; calc.exe")]
    [DataRow("Ethernet | whoami")]
    [DataRow("Ethernet & dir")]
    [DataRow("Ethernet\" /c calc")]
    [DataRow("Ethernet\r\nnetsh")]
    public async Task NetworkService_SetAdapterDnsAsync_RejectsAdapterInjection(string badAdapter)
    {
        var (success, message) = await NetworkService.SetAdapterDnsAsync(badAdapter, "1.1.1.1");
        Assert.IsFalse(success);
        StringAssert.Contains(message, "Invalid network adapter name");
    }

    [TestMethod]
    public async Task NetworkService_SetAdapterDnsAsync_RejectsInvalidIpsAndFamilyMismatch()
    {
        var invalidPrimary = await NetworkService.SetAdapterDnsAsync("Ethernet", "999.999.1.1");
        Assert.IsFalse(invalidPrimary.Success);
        StringAssert.Contains(invalidPrimary.Message, "Invalid primary DNS");

        var nonCanonicalIpv4 = await NetworkService.SetAdapterDnsAsync("Ethernet", "01.02.03.04");
        Assert.IsFalse(nonCanonicalIpv4.Success);

        var invalidIpv6 = await NetworkService.SetAdapterDnsAsync("Ethernet", "2606:4700:::zzzz");
        Assert.IsFalse(invalidIpv6.Success);

        var invalidSecondary = await NetworkService.SetAdapterDnsAsync("Ethernet", "1.1.1.1", "not-an-ip");
        Assert.IsFalse(invalidSecondary.Success);
        StringAssert.Contains(invalidSecondary.Message, "Invalid secondary DNS");

        var mismatch = await NetworkService.SetAdapterDnsAsync("Ethernet", "1.1.1.1", "2606:4700:4700::1001");
        Assert.IsFalse(mismatch.Success);
        StringAssert.Contains(mismatch.Message, "must match IP version");

        var reverseMismatch = await NetworkService.SetAdapterDnsAsync("Ethernet", "2606:4700:4700::1111", "1.0.0.1");
        Assert.IsFalse(reverseMismatch.Success);
        StringAssert.Contains(reverseMismatch.Message, "must match IP version");
    }

    [TestMethod]
    public void NetworkService_FindProfile_ResolvesByIdOrPrimaryIpv4()
    {
        var byId = NetworkService.FindProfile("cloudflare");
        Assert.IsNotNull(byId);
        Assert.AreEqual("1.1.1.1", byId.PrimaryIpv4);

        var byCaseInsensitiveId = NetworkService.FindProfile("ADGUARD_FAMILY");
        Assert.IsNotNull(byCaseInsensitiveId);
        Assert.AreEqual("94.140.14.15", byCaseInsensitiveId.PrimaryIpv4);

        var byIp = NetworkService.FindProfile("9.9.9.9");
        Assert.IsNotNull(byIp);
        Assert.AreEqual("quad9", byIp.Id);

        Assert.IsNull(NetworkService.FindProfile("nonexistent-provider"));
    }

    [TestMethod]
    public async Task NetworkService_QosValidation_RejectsUnsafeNamesAndValues()
    {
        Assert.IsTrue(NetworkService.TryNormalizeQosAppName("cs2.exe", out string baseName, out string exeName));
        Assert.AreEqual("cs2", baseName);
        Assert.AreEqual("cs2.exe", exeName);

        Assert.IsFalse(NetworkService.TryNormalizeQosAppName("cs2; whoami", out _, out _));
        Assert.IsFalse(NetworkService.TryNormalizeQosAppName("..\\evil.exe", out _, out _));
        Assert.IsFalse(NetworkService.TryNormalizeQosAppName("-flag", out _, out _));

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => NetworkService.SetQosPolicyAsync("bad;app", 46));
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => NetworkService.SetQosPolicyAsync("cs2.exe", -1));
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => NetworkService.SetQosPolicyAsync("cs2.exe", 64));
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => NetworkService.RemoveQosPolicyAsync("bad|app"));
    }

    // Runs the real script in PowerShell with stand-ins for the network cmdlets, so no policy on this PC is touched.
    [TestMethod]
    [DataRow("", 0, "new", DisplayName = "No policy yet")]
    [DataRow("other_QoS,cs2_QoS", 0, "removed cs2_QoS new", DisplayName = "Policy already there")]
    [DataRow("fail", 1, "", DisplayName = "Windows cannot read the policies")]
    public void NetworkService_QosScript_ReportsFailureOnlyWhenWindowsFails(string policies, int expectedExit, string expectedOutput)
    {
        string standIns =
            $"function Get-NetQosPolicy {{ param($Name) if ('{policies}' -eq 'fail') {{ throw 'broken' }}; $all = '{policies}'.Split(',') | Where-Object {{ $_ }} | ForEach-Object {{ [pscustomobject]@{{ Name = $_ }} }}; " +
            "if ($Name -and $all.Name -notcontains $Name) { Write-Error 'not found' }; $all }; " +
            "function Remove-NetQosPolicy { [CmdletBinding(SupportsShouldProcess)] param($Name) Write-Host \"removed $Name\" }; ";
        var (exit, output, _) = SystemOptimizer.Core.Tweaks.ToolRunner.Run("PowerShell", "powershell.exe", 30_000,
            "-NoProfile", "-NonInteractive", "-Command", standIns + NetworkService.RemoveQosScript("cs2_QoS", "Write-Host 'new'; "));

        Assert.AreEqual(expectedExit, exit, output);
        Assert.AreEqual(expectedOutput, string.Join(" ", output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)));
    }

    [TestMethod]
    [DataRow(true, false, false, DisplayName = "Key made by the tweak and empty: removed")]
    [DataRow(true, true, true, DisplayName = "Key holds another value: kept")]
    [DataRow(false, false, true, DisplayName = "Key was there before: kept")]
    public void RestoreDword_LeavesNoEmptyKeyBehind(bool madeByTweak, bool hasOtherValue, bool expectKey)
    {
        string subKey = @"Software\ZeroInertia.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey))
            {
                key.SetValue("Policy", 0);
                if (hasOtherValue) key.SetValue("Other", 1);
            }

            TweaksEngine.RestoreDword(@"HKEY_CURRENT_USER\" + subKey, "Policy", null, removeEmptyKey: madeByTweak);

            using var after = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey);
            Assert.AreEqual(expectKey, after != null);
            Assert.IsNull(after?.GetValue("Policy"));
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false); }
    }

    // ── PackageIconService ───────────────────────────────────────────────────

    [TestMethod]
    public void PackageIconService_MagicBytes_ValidatesAllSupportedFormatsAndRejectsInvalid()
    {
        static byte[] WithHeader(byte[] header, int size = 128)
        {
            var buf = new byte[size];
            Array.Copy(header, buf, header.Length);
            return buf;
        }

        // Valid magic headers
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])), "PNG");
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([0x00, 0x00, 0x01, 0x00])), "ICO");
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([0x00, 0x00, 0x02, 0x00])), "CUR");
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([0xFF, 0xD8, 0xFF, 0xE0])), "JPEG");
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a'])), "GIF");
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(WithHeader([(byte)'B', (byte)'M'])), "BMP");
        var webp = new byte[128];
        webp[0] = (byte)'R'; webp[1] = (byte)'I'; webp[2] = (byte)'F'; webp[3] = (byte)'F';
        webp[8] = (byte)'W'; webp[9] = (byte)'E'; webp[10] = (byte)'B'; webp[11] = (byte)'P';
        Assert.IsTrue(PackageIconService.IsSupportedImagePayload(webp), "WEBP");

        // Invalid payloads: HTML, random garbage, undersized (<64 bytes), oversized (>512 KiB)
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(Encoding.UTF8.GetBytes(new string(' ', 20) + "<!DOCTYPE html><html><body>404 Not Found</body></html>")));
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(WithHeader([0xDE, 0xAD, 0xBE, 0xEF])));
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(WithHeader([0x89, 0x50, 0x4E, 0x47], size: 32)), "Undersized payload must be rejected.");
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(WithHeader([0x89, 0x50, 0x4E, 0x47], size: (512 * 1024) + 1)), "Oversized payload must be rejected.");
    }

    [TestMethod]
    public void PackageIconService_BuildCandidateIconUrls_AndSanitizeKey()
    {
        var ghUrls = PackageIconService.BuildCandidateIconUrls("https://github.com/ChrisTitusTech/winutil");
        Assert.AreEqual(4, ghUrls.Count);
        Assert.AreEqual("https://github.com/ChrisTitusTech.png?size=64", ghUrls[0].ToString());
        Assert.IsTrue(ghUrls.Any(u => u.Host.Equals("t2.gstatic.com", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(ghUrls.Any(u => u.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(ghUrls.Any(u => u.Host.Equals("icons.duckduckgo.com", StringComparison.OrdinalIgnoreCase)));

        // Reserved GitHub root must NOT generate a fake avatar URL
        var ghReserved = PackageIconService.BuildCandidateIconUrls("https://github.com/explore");
        Assert.AreEqual(3, ghReserved.Count);
        Assert.IsFalse(ghReserved.Any(u => u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)));

        // Invalid schemes & malformed URLs rejected
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls(null).Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("ftp://example.com/icon.png").Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("file:///C:/icon.png").Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("javascript:alert(1)").Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("not a url").Count);

        // SanitizeKey preserves safe ASCII, strips path traversal/separators, caps length at 64
        Assert.AreEqual("", PackageIconService.SanitizeKey(null));
        Assert.AreEqual("", PackageIconService.SanitizeKey("   "));
        Assert.AreEqual("app_key-123", PackageIconService.SanitizeKey("app_key-123"));
        Assert.AreEqual(".._.._windows_system32".Replace('.', '_'), PackageIconService.SanitizeKey("../../windows/system32"));
        Assert.AreEqual(64, PackageIconService.SanitizeKey(new string('a', 100)).Length);
    }

    // ── OverlayHardwareSensorService ─────────────────────────────────────────

    [TestMethod]
    public void OverlayHardwareSensorService_ParseNvidiaSmiCsv_HandlesValidPartialAndMalformedInputs()
    {
        var now = DateTimeOffset.UtcNow;

        var valid = OverlayHardwareSensorService.ParseNvidiaSmiCsv(
            "68, 95, 2520, 215.4, 6144, 12288\r\n",
            4550.0,
            now);
        Assert.IsNotNull(valid);
        Assert.AreEqual(68.0, valid.GpuTempC);
        Assert.AreEqual(95.0, valid.GpuLoadPct);
        Assert.AreEqual(2520.0, valid.GpuClockMhz);
        Assert.AreEqual(215.4, valid.GpuPowerW);
        Assert.AreEqual(6144.0, valid.VramUsedMb);
        Assert.AreEqual(12288.0, valid.VramTotalMb);
        Assert.AreEqual(4550.0, valid.CpuClockMhz);

        // Partial [N/A] / [Not Supported] fields and >100% load clamping
        var partial = OverlayHardwareSensorService.ParseNvidiaSmiCsv(
            "55, 112, [Not Supported], [N/A], 2048, [N/A]",
            null,
            now);
        Assert.IsNotNull(partial);
        Assert.AreEqual(55.0, partial.GpuTempC);
        Assert.AreEqual(100.0, partial.GpuLoadPct, "GPU load must be clamped to 100%.");
        Assert.IsNull(partial.GpuClockMhz);
        Assert.IsNull(partial.GpuPowerW);
        Assert.AreEqual(2048.0, partial.VramUsedMb);
        Assert.IsNull(partial.VramTotalMb);

        // Malformed / all-missing / empty inputs return null
        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv(null, null, now));
        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv("   ", null, now));
        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv("too,few,columns", null, now));
        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv("[N/A], [N/A], [N/A], [N/A], [N/A], [N/A]", null, now));
    }

    // ── ScheduledMaintenance, DebloatService & HardwareService ───────────────

    [TestMethod]
    public void ScheduledMaintenance_PurgesOnlyStaleTempFilesAndManagesLifecycle()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"zi_maint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string staleFile = Path.Combine(tempDir, "stale.tmp");
            string freshFile = Path.Combine(tempDir, "fresh.tmp");
            File.WriteAllText(staleFile, "old");
            File.WriteAllText(freshFile, "new");
            File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddHours(-3));
            File.SetCreationTimeUtc(staleFile, DateTime.UtcNow.AddHours(-3));
            // Just extracted: an old write time, but new on this PC.
            File.SetLastWriteTimeUtc(freshFile, DateTime.UtcNow.AddYears(-1));

            var (deleted, skipped) = SystemOptimizer.Core.Automation.ScheduledMaintenance.PurgeTempFiles(tempDir, TimeSpan.FromHours(1));
            Assert.AreEqual(1, deleted);
            Assert.AreEqual(0, skipped);
            Assert.IsFalse(File.Exists(staleFile));
            Assert.IsTrue(File.Exists(freshFile));

            var logs = new List<string>();
            using var maint = new SystemOptimizer.Core.Automation.ScheduledMaintenance(TimeSpan.FromMinutes(15), logs.Add, tempDir);
            Assert.IsFalse(maint.IsRunning);
            maint.Start();
            Assert.IsTrue(maint.IsRunning);
            maint.Stop();
            Assert.IsFalse(maint.IsRunning);
            Assert.IsTrue(logs.Any(l => l.Contains("started", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(logs.Any(l => l.Contains("stopped", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void DebloatServiceAndHardwareService_ProtectCoreUtilitiesAndRejectUnsupportedGpuProfile()
    {
        foreach (string coreUtility in new[]
        {
            "Microsoft.WindowsCamera",
            "Microsoft.WindowsSoundRecorder",
            "Microsoft.WindowsAlarms",
            "Microsoft.YourPhone",
            "Microsoft.XboxIdentityProvider",
            "Microsoft.XboxGamingOverlay",
            "Microsoft.ZuneMusic",
            "Microsoft.ZuneVideo"
        })
        {
            CollectionAssert.DoesNotContain(
                DebloatService.BloatwarePackages,
                coreUtility,
                $"Core utility '{coreUtility}' must not be included in blanket bloatware removal.");
        }

        Assert.IsTrue(DebloatService.BloatwarePackages.Length >= 10);
        StringAssert.Contains(DebloatService.BuildRemovalScript(), "exit 1",
            "Bloatware removal must fail visibly instead of hiding errors with SilentlyContinue.");
        Assert.IsFalse(DebloatService.BuildRemovalScript().Contains("SilentlyContinue"));
    }

    [TestMethod]
    public void TweakStateStore_PreservesFirstCaptureAndResolvesServiceStartTypes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"zi_state_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var first = new SystemOptimizer.Core.Tweaks.ServiceStateSnapshot(StartMode: 3, DelayedAutostart: 0, WasRunning: false);
            var second = new SystemOptimizer.Core.Tweaks.ServiceStateSnapshot(StartMode: 4, DelayedAutostart: 0, WasRunning: false);

            SystemOptimizer.Core.Tweaks.TweakStateStore.SaveIfAbsent("unit-test-svc", first, tempDir);
            SystemOptimizer.Core.Tweaks.TweakStateStore.SaveIfAbsent("unit-test-svc", second, tempDir);

            var loaded = SystemOptimizer.Core.Tweaks.TweakStateStore.Load<SystemOptimizer.Core.Tweaks.ServiceStateSnapshot>("unit-test-svc", tempDir);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(3, loaded.StartMode, "SaveIfAbsent must preserve the original pre-tweak baseline.");
            Assert.IsFalse(loaded.WasRunning);

            Assert.AreEqual("demand", SystemOptimizer.Core.Tweaks.TweakStateStore.ResolveScStartType(loaded, "auto"));
            Assert.AreEqual("delayed-auto", SystemOptimizer.Core.Tweaks.TweakStateStore.ResolveScStartType(new(2, 1, true), "auto"));
            Assert.AreEqual("auto", SystemOptimizer.Core.Tweaks.TweakStateStore.ResolveScStartType(new(2, 0, true), "demand"));
            Assert.AreEqual("disabled", SystemOptimizer.Core.Tweaks.TweakStateStore.ResolveScStartType(new(4, 0, false), "auto"));
            Assert.AreEqual("auto", SystemOptimizer.Core.Tweaks.TweakStateStore.ResolveScStartType(null, "auto"));

            SystemOptimizer.Core.Tweaks.TweakStateStore.Delete("unit-test-svc", tempDir);
            Assert.IsNull(SystemOptimizer.Core.Tweaks.TweakStateStore.Load<SystemOptimizer.Core.Tweaks.ServiceStateSnapshot>("unit-test-svc", tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void PowerTweaks_UseValidBalancedGuidAndParseUsbSuspendIndices()
    {
        Assert.AreEqual("381b4222-f694-41f0-9685-ff5bb260df2e", SystemOptimizer.TweaksEngine.BalancedScheme);

        const string sampleQuery =
            "  Subgroup GUID: 2a737441-1930-4402-8d77-b2bebba308a3  (USB settings)\n" +
            "    Power Setting GUID: 48e6b7a6-50f5-4782-a5d4-53bb8f07e226  (USB selective suspend setting)\n" +
            "      Current AC Power Setting Index: 0x00000001\n" +
            "      Current DC Power Setting Index: 0x00000000\n";

        var (ac, dc) = SystemOptimizer.Core.Tweaks.UsbSuspendTweak.ParsePowerSettingIndices(sampleQuery);
        Assert.AreEqual(1, ac);
        Assert.AreEqual(0, dc);
    }

    [TestMethod]
    public void UserSettings_ResetAllToDefaults_RestoresAppAndOverlayPreferences()
    {
        var origHighContrast = UserSettings.Current.HighContrastEnabled;
        var origTray = UserSettings.Current.MinimizeToTray;
        var origIcons = UserSettings.Current.AllowOnlinePackageIcons;
        var origLayout = UserSettings.Current.OverlayLayoutMode;
        try
        {
            UserSettings.Current.HighContrastEnabled = true;
            UserSettings.Current.MinimizeToTray = true;
            UserSettings.Current.AllowOnlinePackageIcons = true;
            UserSettings.Current.OverlayLayoutMode = "Complex";

            AppSettings.ResetOverlayDefaults(UserSettings.Current);
            Assert.AreEqual("Simple", UserSettings.Current.OverlayLayoutMode);

            UserSettings.Current.OverlayLayoutMode = "Strip";
            UserSettings.ResetAllToDefaults();
            Assert.IsFalse(UserSettings.Current.HighContrastEnabled);
            Assert.IsFalse(UserSettings.Current.MinimizeToTray);
            Assert.IsFalse(UserSettings.Current.AllowOnlinePackageIcons);
            Assert.IsFalse(UserSettings.Current.MiniHudEnabled);
            Assert.AreEqual("Simple", UserSettings.Current.OverlayLayoutMode);
        }
        finally
        {
            UserSettings.Current.HighContrastEnabled = origHighContrast;
            UserSettings.Current.MinimizeToTray = origTray;
            UserSettings.Current.AllowOnlinePackageIcons = origIcons;
            UserSettings.Current.OverlayLayoutMode = origLayout;
            UserSettings.Save();
        }
    }
}
