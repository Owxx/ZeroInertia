using SystemOptimizer.Core;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests;

[TestClass]
public class AuditLoggerTests
{
    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia-audit-" + Guid.NewGuid().ToString("N"));
        public string Log => Path.Combine(Directory, "audit_log.json");
        public Fixture() => System.IO.Directory.CreateDirectory(Directory);
        public AuditLogger Logger(int maxEntries = 2000, int maxBytes = 4 * 1024 * 1024) => new(Directory, maxEntries, maxBytes);
        public void Dispose()
        {
            if (System.IO.Directory.Exists(Directory))
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
        }
    }

    private static void Write(AuditLogger logger, string id) => logger.LogAction(id, RiskTier.Safe, "Prepared", "Original", "Prepared");

    [TestMethod]
    public async Task DifferentLoggerInstances_SerializeWritersWithoutLosingEntries()
    {
        using var fixture = new Fixture();
        await Task.WhenAll(Enumerable.Range(0, 24).Select(n => Task.Run(() => Write(fixture.Logger(), n.ToString()))));
        var entries = fixture.Logger().GetLogs().ToArray();
        Assert.AreEqual(24, entries.Length);
        Assert.AreEqual(24, entries.Select(e => e.TweakName).Distinct().Count());
        Assert.AreEqual(0, System.IO.Directory.GetFiles(fixture.Directory, "*.tmp").Length);
    }

    [DataTestMethod]
    [DataRow("{broken")]
    [DataRow("null")]
    [DataRow("[null]")]
    public void CorruptHistory_IsPreservedAndBlocksPreparation(string corrupt)
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Log, corrupt);
        Assert.ThrowsException<InvalidDataException>(() => Write(fixture.Logger(), "new"));
        Assert.AreEqual(corrupt, File.ReadAllText(fixture.Log));
        Assert.ThrowsException<InvalidDataException>(() => fixture.Logger().GetLogs().ToArray());
    }

    [TestMethod]
    public void FailedReplacement_PreservesLastReadableHistoryAndCleansTemporaryFile()
    {
        using var fixture = new Fixture();
        Write(fixture.Logger(), "original");
        var original = File.ReadAllBytes(fixture.Log);
        using (var held = new FileStream(fixture.Log, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Exception? failure = null;
            try { Write(fixture.Logger(), "replacement"); }
            catch (Exception error) { failure = error; }
            Assert.IsTrue(failure is IOException or UnauthorizedAccessException,
                "A destination without delete sharing must reject replacement before success is reported.");
        }
        CollectionAssert.AreEqual(original, File.ReadAllBytes(fixture.Log));
        Assert.AreEqual(0, System.IO.Directory.GetFiles(fixture.Directory, "*.tmp").Length);
        Write(fixture.Logger(), "later");
        Assert.AreEqual(2, fixture.Logger().GetLogs().Count());
    }

    [TestMethod]
    public void Retention_IsBoundedAndRecorded_WithoutTouchingRecoveryJournal()
    {
        using var fixture = new Fixture();
        string journal = Path.Combine(fixture.Directory, "classic-context-menu.json");
        File.WriteAllText(journal, "original recovery fixture");
        var logger = fixture.Logger(maxEntries: 5);
        for (int i = 0; i < 15; i++) Write(logger, i.ToString());
        var entries = logger.GetLogs().ToArray();
        Assert.AreEqual(5, entries.Length);
        Assert.AreEqual("Audit retention", entries[0].TweakName);
        Assert.AreEqual("14", entries[^1].TweakName);
        Assert.AreEqual("original recovery fixture", File.ReadAllText(journal));
    }

    [TestMethod]
    public void OversizedHistoryAndEvent_AreRejectedWithoutReplacingExistingData()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Log, new string(' ', 1025));
        Assert.ThrowsException<InvalidDataException>(() => Write(fixture.Logger(maxBytes: 1024), "new"));
        Assert.AreEqual(1025L, new FileInfo(fixture.Log).Length);
        File.WriteAllText(fixture.Log, "[]");
        Assert.ThrowsException<InvalidDataException>(() => Write(fixture.Logger(maxBytes: 1024), new string('a', 1024)));
        Assert.AreEqual("[]", File.ReadAllText(fixture.Log));
    }
}
