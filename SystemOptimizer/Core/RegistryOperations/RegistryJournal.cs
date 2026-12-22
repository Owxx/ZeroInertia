using System.Security.Principal;
using System.IO;
using System.Text.Json;

namespace SystemOptimizer.Core.RegistryOperations;

public enum RegistryOperationStage { Prepared, Applying, Applied, Restoring, Restored, RecoveryRequired }

public sealed record RegistryJournal(Guid OperationId, string ActionId, string Identity,
    DateTimeOffset StartedAt, RegistryValueState Original, RegistryOperationStage Stage,
    string? Error = null, int SchemaVersion = 1, string? PrimaryError = null, string? RecoveryError = null);

public interface IRegistryJournalStore
{
    IDisposable AcquireLock();
    RegistryJournal? Load();
    void Save(RegistryJournal journal);
    string Identity { get; }
}

public sealed class FileRegistryJournalStore : IRegistryJournalStore
{
    private readonly string _directory;
    private readonly string _path;
    public string Identity { get; }
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public FileRegistryJournalStore(string directory, string identity)
    {
        _directory = Path.GetFullPath(directory);
        if (_directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Operation journals require a local directory.", nameof(directory));
        _path = Path.Combine(_directory, "classic-context-menu.json");
        Identity = identity;
    }

    public static FileRegistryJournalStore CreateDefault()
    {
        using var user = WindowsIdentity.GetCurrent();
        string identity = Environment.MachineName + ":" + user.User!.Value;
        return new(Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "operations"), identity);
    }

    private void ValidateDirectory()
    {
        for (DirectoryInfo? d = new(_directory); d != null; d = d.Parent)
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Operation storage cannot traverse a reparse point.");
    }

    public IDisposable AcquireLock()
    {
        ValidateDirectory();
        Directory.CreateDirectory(_directory);
        ValidateDirectory();
        string lockPath = Path.Combine(_directory, "classic-context-menu.lock");
        RejectReparsePoint(lockPath);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void RejectReparsePoint(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Operation files cannot be reparse points.");
    }

    public RegistryJournal? Load()
    {
        ValidateDirectory();
        RejectReparsePoint(_path);
        if (!File.Exists(_path)) return null;
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 65536) throw new InvalidDataException("Operation journal exceeds the size limit.");
        var journal = JsonSerializer.Deserialize<RegistryJournal>(stream, Options)
            ?? throw new InvalidDataException("Empty operation journal.");
        Validate(journal);
        return journal;
    }

    public void Save(RegistryJournal journal)
    {
        Validate(journal);
        ValidateDirectory();
        RejectReparsePoint(_path);
        string temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, journal, Options);
                if (stream.Length > 65536) throw new InvalidDataException("Operation journal exceeds the size limit.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void Validate(RegistryJournal journal)
    {
        if (journal.SchemaVersion != 1 || journal.OperationId == Guid.Empty ||
            journal.ActionId != ClassicMenuTarget.ActionId || journal.Identity != Identity ||
            journal.Original == null || journal.Original.MissingKeys == null ||
            !Enum.IsDefined(journal.Stage))
            throw new InvalidDataException("Unrecognized or incompatible operation journal; no changes were made.");
        if (journal.Original.Exists != (journal.Original.Data != null))
            throw new InvalidDataException("Original value data is incomplete.");
        _ = journal.Original.Data?.ToObject();
        string? previous = null;
        foreach (string key in journal.Original.MissingKeys)
        {
            if (string.IsNullOrEmpty(key) ||
                !(key == ClassicMenuTarget.Key || ClassicMenuTarget.Key.StartsWith(key + "\\", StringComparison.Ordinal)) ||
                (previous != null && !key.StartsWith(previous + "\\", StringComparison.Ordinal)))
                throw new InvalidDataException("Invalid original key hierarchy.");
            previous = key;
        }
        if (journal.Original.Exists && journal.Original.MissingKeys.Length != 0)
            throw new InvalidDataException("An existing value cannot have missing parent keys.");
    }
}
