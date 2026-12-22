using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Recovery;

internal sealed class RecoveryStore
{
    internal const int MaxManifestBytes = 1024 * 1024;
    internal const long MaxStorageBytes = 512L * 1024 * 1024;
    internal const int MaxOperations = 256;
    internal const int RetentionThreshold = 200;
    private const int SharingViolation = unchecked((int)0x80070020);
    internal string Root { get; }
    internal string Identity { get; }
    private readonly string _manifests;
    private readonly string _blobs;
    private int _leased;
    internal TimeSpan LeaseWait { get; init; } = TimeSpan.FromSeconds(5);
    private sealed record Envelope(int Version, string Sha256, JsonElement Manifest);

    internal RecoveryStore(string root, string identity)
    {
        Root = LocalStorage.ValidatePath(root);
        Identity = identity;
        _manifests = Path.Combine(Root, "operations");
        _blobs = Path.Combine(Root, "content");
    }

    internal static RecoveryStore CreateDefault()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new(Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "recovery"), Environment.MachineName + ":" + user.User!.Value);
    }

    internal IDisposable AcquireLease()
    {
        if (Interlocked.CompareExchange(ref _leased, 1, 0) != 0) throw new IOException("Recovery store is already leased.");
        FileStream? lease = null;
        try
        {
            LocalStorage.EnsurePrivateDirectory(Root);
            LocalStorage.ValidatePrivateFile(Path.Combine(Root, "writer.lock"));
            lease = OpenLock();
            LocalStorage.EnsurePrivateDirectory(_manifests);
            LocalStorage.EnsurePrivateDirectory(_blobs);
            return new StoreLease(this, lease);
        }
        catch { lease?.Dispose(); Volatile.Write(ref _leased, 0); throw; }
    }

    // Another copy (for example a command-line run) normally holds the lock for well under a second.
    private FileStream OpenLock()
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(Root, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (error.HResult == SharingViolation)
            {
                if (elapsed.Elapsed >= LeaseWait)
                    throw new IOException("Another copy of Zero Inertia is changing or restoring settings. Wait for it to finish, then try again.", error);
                Thread.Sleep(50);
            }
        }
    }

    private sealed class StoreLease(RecoveryStore owner, FileStream stream) : IDisposable
    {
        private FileStream? _stream = stream;
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref _stream, null);
            if (value == null) return;
            value.Dispose();
            Volatile.Write(ref owner._leased, 0);
        }
    }
    internal void RequireLease()
    {
        if (Volatile.Read(ref _leased) != 1) throw new InvalidOperationException("Recovery writes require the store lease.");
    }

    internal RecoveryManifest[] ReadAll()
    {
        LocalStorage.ValidatePath(_manifests);
        if (!Directory.Exists(_manifests)) return [];
        var files = Directory.EnumerateFiles(_manifests, "*.json")
            .Concat(Directory.EnumerateFiles(_manifests, "*.json" + PreviousSuffix).Where(p => !File.Exists(p[..^PreviousSuffix.Length])))
            .Take(MaxOperations + 1).ToArray();
        if (files.Length > MaxOperations) throw new InvalidDataException("Too many operation manifests; preserve recovery data for review.");
        return files.Select(Read).OrderBy(m => m.StartedAt).ThenBy(m => m.OperationId).ToArray();
    }

    // The last good copy stands in when an interrupted write or a cleanup tool left no primary file.
    private const string PreviousSuffix = ".previous";
    private static string? StoredPath(string path) =>
        File.Exists(path) ? path : File.Exists(path + PreviousSuffix) ? path + PreviousSuffix : null;

    private RecoveryManifest Read(string path)
    {
        string name = path.EndsWith(PreviousSuffix, StringComparison.OrdinalIgnoreCase) ? path[..^PreviousSuffix.Length] : path;
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out var id))
            throw new InvalidDataException("Unrecognized operation filename.");
        var envelope = JsonSerializer.Deserialize<Envelope>(LocalStorage.ReadBounded(path, MaxManifestBytes), RecoveryJson.Options)
            ?? throw new InvalidDataException("Empty operation envelope.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(envelope.Manifest, RecoveryJson.Options);
        if (envelope.Version != 1 || envelope.Sha256 != Convert.ToHexString(SHA256.HashData(payload)))
            throw new InvalidDataException("Recovery checksum or envelope version is invalid. Prior data was retained for review.");
        var manifest = RecoveryJson.Read<RecoveryManifest>(envelope.Manifest);
        Validate(manifest);
        if (manifest.OperationId != id) throw new InvalidDataException("Operation filename and identity disagree.");
        return manifest;
    }

    internal void Validate(RecoveryManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || manifest.OperationId == Guid.Empty || manifest.Identity != Identity ||
            string.IsNullOrWhiteSpace(manifest.ActionId) || manifest.ActionId.Length > 128 || manifest.ActionVersion < 1 ||
            !Enum.IsDefined(manifest.Stage) || manifest.StartedAt == default || manifest.UpdatedAt < manifest.StartedAt ||
            manifest.Resources is not { Length: > 0 and <= 256 } ||
            (manifest.PrimaryError?.Length ?? 0) > 8192 || (manifest.RecoveryError?.Length ?? 0) > 8192 ||
            (manifest.LegacyJournalSha256 != null && !ValidHash(manifest.LegacyJournalSha256)))
            throw new InvalidDataException("Operation manifest is incompatible or incomplete.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in manifest.Resources)
        {
            if (resource == null || string.IsNullOrEmpty(resource.Id) || resource.Id.Length > 128 || !seen.Add(resource.Id) ||
                !Enum.IsDefined(resource.Kind) || !Enum.IsDefined(resource.Stage) || string.IsNullOrEmpty(resource.Target) ||
                resource.Target.Length > 4096 || resource.DependsOn == null || resource.DependsOn.Any(d => d == resource.Id || !seen.Contains(d)) ||
                resource.DependsOn.Distinct().Count() != resource.DependsOn.Length ||
                resource.Original.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                resource.Expected.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                throw new InvalidDataException("Invalid or non-topological recovery resource list.");
        }
        if (manifest.Stage == RecoveryStage.Prepared && manifest.Resources.Any(r => r.Stage != ResourceStage.Captured) ||
            manifest.Stage == RecoveryStage.Applied && manifest.Resources.Any(r => r.Stage != ResourceStage.Applied) ||
            manifest.Stage == RecoveryStage.Restored && manifest.Resources.Any(r => r.Stage != ResourceStage.Restored))
            throw new InvalidDataException("Operation and resource progress disagree.");
    }

    internal void Save(RecoveryManifest manifest)
    {
        RequireLease();
        Validate(manifest);
        string path = Path.Combine(_manifests, manifest.OperationId.ToString("N") + ".json");
        if (StoredPath(path) is { } stored)
        {
            var prior = Read(stored); // Never overwrite corrupt bytes or a different original baseline.
            if (prior.ActionId != manifest.ActionId || prior.ActionVersion != manifest.ActionVersion || prior.StartedAt != manifest.StartedAt ||
                prior.Resources.Length != manifest.Resources.Length || prior.LegacyJournalSha256 != manifest.LegacyJournalSha256 ||
                prior.Resources.Where((r, i) => r.Id != manifest.Resources[i].Id || r.Target != manifest.Resources[i].Target ||
                    r.Kind != manifest.Resources[i].Kind || !r.DependsOn.SequenceEqual(manifest.Resources[i].DependsOn) ||
                    !RecoveryJson.Equal(r.Original, manifest.Resources[i].Original) ||
                    !RecoveryJson.Equal(r.Expected, manifest.Resources[i].Expected)).Any())
                throw new InvalidDataException("An operation's original baseline and targets are immutable.");
        }
        else
        {
            var existing = ReadAll();
            if (existing.Length >= MaxOperations) throw new IOException("Recovery history is full; restore some applied tweaks before applying more.");
            bool failedBeforeMutation = manifest.Stage == RecoveryStage.Restored && manifest.PrimaryError != null &&
                manifest.Resources.All(r => r.Stage == ResourceStage.Restored);
            if (manifest.LegacyJournalSha256 == null && manifest.Stage != RecoveryStage.Prepared && !failedBeforeMutation)
                throw new InvalidDataException("A new operation must begin with durable preparation.");
            RecoveryOwnership.RequireUnowned(existing, manifest);
        }
        var element = RecoveryJson.State(manifest);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(element, RecoveryJson.Options);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, Convert.ToHexString(SHA256.HashData(payload)), element), RecoveryJson.Options);
        if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("Operation manifest is too large.");
        RequireCapacity(bytes.Length * 2L);
        LocalStorage.WriteAtomic(path, bytes);
    }

    internal void RequireCapacity(long bytes)
    {
        long total = 0;
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(Root, "*", new EnumerationOptions
            { RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            LocalStorage.ValidatePath(path);
            if (++count > 10000) throw new IOException("Recovery storage contains too many files.");
            total = checked(total + new FileInfo(path).Length);
            if (total + bytes > MaxStorageBytes) throw new IOException("Recovery storage limit reached; active backups were retained.");
        }
        LocalStorage.RequireFreeSpace(Root, bytes);
    }

    internal static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(c => char.IsAsciiHexDigit(c));

    internal string PutBlob(byte[] bytes)
    {
        RequireLease();
        if (bytes.Length > 16 * 1024 * 1024) throw new IOException("A file exceeds the per-resource recovery limit.");
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        string path = Path.Combine(_blobs, hash + ".blob");
        if (File.Exists(path)) { _ = GetBlob(hash); return hash; }
        RequireCapacity(bytes.Length);
        LocalStorage.WriteAtomic(path, bytes, keepPrevious: false);
        _ = GetBlob(hash);
        return hash;
    }

    internal byte[] GetBlob(string hash)
    {
        if (!ValidHash(hash)) throw new InvalidDataException("Invalid content reference.");
        byte[] bytes = LocalStorage.ReadBounded(Path.Combine(_blobs, hash + ".blob"), 16 * 1024 * 1024);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != hash) throw new InvalidDataException("Snapshot content failed checksum validation.");
        return bytes;
    }

    // Completed history is trimmed here so that it can never fill up and block new changes.
    internal void MakeRoom(IAuditLogger audit)
    {
        if (ReadAll().Length >= RetentionThreshold) Retain(audit);
    }

    internal int Retain(IAuditLogger audit, int keepRestored = 32)
    {
        RequireLease();
        if (keepRestored < 1 || keepRestored > 128) throw new ArgumentOutOfRangeException(nameof(keepRestored));
        var all = ReadAll();
        var removable = all.Where(m => m.Stage == RecoveryStage.Restored && m.LegacyJournalSha256 == null)
            .OrderByDescending(m => m.StartedAt).Skip(keepRestored).ToArray();
        foreach (var manifest in removable)
        {
            string path = Path.Combine(_manifests, manifest.OperationId.ToString("N") + ".json");
            audit.LogAction("recovery.retention", RiskTier.Safe, "Removing completed recovery manifest " + manifest.OperationId,
                "Restored; no active recovery ownership", "Deletion authorized; completion is recorded separately");
            // The previous copy goes first: left alone, it would be read back as an unfinished operation.
            LocalStorage.ValidatePath(path + PreviousSuffix);
            if (File.Exists(path + PreviousSuffix)) File.Delete(path + PreviousSuffix);
            LocalStorage.ValidatePath(path);
            if (File.Exists(path)) File.Delete(path);
            audit.LogAction("recovery.retention", RiskTier.Safe, "Removed completed recovery manifest " + manifest.OperationId,
                "Restored manifest", "Removed");
        }
        // Blobs are deliberately retained until a separate verified reachability/GC pass exists.
        return removable.Length;
    }
}
