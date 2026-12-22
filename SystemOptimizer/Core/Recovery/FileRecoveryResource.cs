using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SystemOptimizer.Core.Recovery;

internal sealed record FileMetadata(FileAttributes Attributes, DateTime CreationUtc, DateTime WriteUtc, string Security);
internal sealed record FileSnapshot(bool Exists, string? ContentHash, FileMetadata? Metadata);
internal sealed record DirectorySnapshot(bool Exists, string[] Children, FileMetadata? Metadata);

// Future action plans must explicitly declare each file and each directory node. No ZIP extraction or recursive replacement.
internal sealed class FileRecoveryResource(string id, string path, bool directory = false, string[]? dependsOn = null) : IRecoveryResource
{
    private readonly string _path = LocalStorage.ValidatePath(path);
    public string Id => id;
    public RecoveryKind Kind => directory ? RecoveryKind.Directory : RecoveryKind.File;
    public string Target => "FileSystem:" + _path;
    public string[] DependsOn => dependsOn ?? [];
    private const FileAttributes Unsupported = FileAttributes.ReparsePoint | FileAttributes.Encrypted | FileAttributes.Compressed |
        FileAttributes.SparseFile | FileAttributes.Device | FileAttributes.Offline;
    private const FileAttributes Supported = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
        FileAttributes.Directory | FileAttributes.Archive | FileAttributes.Normal | FileAttributes.NotContentIndexed;

    public JsonElement Capture(RecoveryStore store)
    {
        ValidateTarget(store);
        if (directory)
        {
            if (File.Exists(_path)) throw new IOException("A file replaced the declared directory.");
            if (!Directory.Exists(_path)) return RecoveryJson.State(new DirectorySnapshot(false, [], null));
            var info = new DirectoryInfo(_path);
            var children = info.EnumerateFileSystemInfos().Take(257).Select(i => i.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (children.Length > 256) throw new IOException("Directory exceeds the recovery entry limit.");
            return RecoveryJson.State(new DirectorySnapshot(true, children, Metadata(info)));
        }
        if (Directory.Exists(_path)) throw new IOException("A directory replaced the declared file.");
        if (!File.Exists(_path)) return RecoveryJson.State(new FileSnapshot(false, null, null));
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ValidateHandle(stream.SafeFileHandle);
        if (stream.Length > 16 * 1024 * 1024) throw new IOException("File exceeds the recovery limit.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return RecoveryJson.State(new FileSnapshot(true, store.PutBlob(bytes), Metadata(new FileInfo(_path))));
    }

    private void ValidateTarget(RecoveryStore store)
    {
        LocalStorage.ValidatePath(_path);
        if (Path.GetPathRoot(_path) == _path || _path.Equals(store.Root, StringComparison.OrdinalIgnoreCase) ||
            _path.StartsWith(store.Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("A recovery resource cannot replace a volume or its recovery storage.");
        string? parent = Path.GetDirectoryName(_path);
        while (parent != null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
        if (parent == null) throw new IOException("The declared resource has no accessible parent.");
        LocalStorage.ValidatePrivateDirectory(parent);
        RequireOwner(new DirectoryInfo(parent).GetAccessControl(AccessControlSections.Owner));
    }

    private static void RequireOwner(FileSystemSecurity security)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (!Equals(security.GetOwner(typeof(SecurityIdentifier)), user.User))
            throw new NotSupportedException("File recovery is limited to resources owned by the current user; privileged ownership restoration is unsupported.");
    }

    private static FileMetadata Metadata(FileSystemInfo info)
    {
        if ((info.Attributes & Unsupported) != 0 || (info.Attributes & ~Supported) != 0)
            throw new NotSupportedException("Unsupported file attributes; linked, encrypted, compressed, sparse and offline data are excluded.");
        var sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        FileSystemSecurity security = info is DirectoryInfo d ? d.GetAccessControl(sections) : ((FileInfo)info).GetAccessControl(sections);
        RequireOwner(security);
        LocalStorage.ValidatePrivateSecurity(security);
        return new(info.Attributes, info.CreationTimeUtc, info.LastWriteTimeUtc, security.GetSecurityDescriptorSddlForm(sections));
    }

    public void Validate(JsonElement state, RecoveryStore store)
    {
        ValidateTarget(store);
        FileMetadata? metadata;
        bool exists;
        if (directory)
        {
            var value = RecoveryJson.Read<DirectorySnapshot>(state);
            exists = value.Exists; metadata = value.Metadata;
            if (value.Children == null || value.Children.Length > 256 || (!exists && value.Children.Length != 0) ||
                value.Children.Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Children.Length ||
                value.Children.Any(c => string.IsNullOrEmpty(c) || c != Path.GetFileName(c) || c is "." or ".." || c.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("Invalid directory child inventory.");
        }
        else
        {
            var value = RecoveryJson.Read<FileSnapshot>(state);
            exists = value.Exists; metadata = value.Metadata;
            if (exists) _ = store.GetBlob(value.ContentHash ?? throw new InvalidDataException("Missing file content."));
            else if (value.ContentHash != null) throw new InvalidDataException("Absent file contains unexpected content.");
        }
        if (exists != (metadata != null)) throw new InvalidDataException("File metadata is incomplete.");
        if (metadata != null)
        {
            if ((metadata.Attributes & ~Supported) != 0 || metadata.Security == null || metadata.Security.Length > 65536 ||
                metadata.CreationUtc.Kind != DateTimeKind.Utc || metadata.WriteUtc.Kind != DateTimeKind.Utc ||
                metadata.CreationUtc < DateTime.FromFileTimeUtc(0) || metadata.WriteUtc < DateTime.FromFileTimeUtc(0) ||
                ((metadata.Attributes & FileAttributes.Directory) != 0) != directory)
                throw new InvalidDataException("Unsupported file metadata.");
            FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
            security.SetSecurityDescriptorSddlForm(metadata.Security);
            RequireOwner(security);
            LocalStorage.ValidatePrivateSecurity(security);
        }
    }

    public bool Matches(JsonElement current, JsonElement recorded) => RecoveryJson.Equal(current, recorded);

    public bool CanRestore(JsonElement current, JsonElement original, JsonElement expected)
    {
        if (Matches(current, original) || Matches(current, expected)) return true;
        if (directory)
        {
            var c = RecoveryJson.Read<DirectorySnapshot>(current); var o = RecoveryJson.Read<DirectorySnapshot>(original); var e = RecoveryJson.Read<DirectorySnapshot>(expected);
            if (!c.Exists || !o.Exists || c.Metadata == null || o.Metadata == null) return false;
            if (!e.Exists)
                return c.Metadata.Security == o.Metadata.Security && (c.Metadata.Attributes == o.Metadata.Attributes || c.Metadata.Attributes == FileAttributes.Directory) &&
                    c.Children.All(n => o.Children.Contains(n, StringComparer.OrdinalIgnoreCase));
            if (!MetadataBetween(c.Metadata, o.Metadata, e.Metadata)) return false;
            var allowed = o.Children.Union(e.Children, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return c.Children.All(allowed.Contains) && o.Children.Intersect(e.Children, StringComparer.OrdinalIgnoreCase).All(n => c.Children.Contains(n, StringComparer.OrdinalIgnoreCase));
        }
        var cf = RecoveryJson.Read<FileSnapshot>(current); var of = RecoveryJson.Read<FileSnapshot>(original); var ef = RecoveryJson.Read<FileSnapshot>(expected);
        return cf.Exists && of.Exists && ef.Exists && (cf.ContentHash == of.ContentHash || cf.ContentHash == ef.ContentHash) &&
            MetadataBetween(cf.Metadata, of.Metadata, ef.Metadata);
    }

    private static bool MetadataBetween(FileMetadata? current, FileMetadata? original, FileMetadata? expected) =>
        current != null && original != null && expected != null &&
        (current.Attributes == original.Attributes || current.Attributes == expected.Attributes) &&
        (current.Security == original.Security || current.Security == expected.Security) &&
        (current.CreationUtc == original.CreationUtc || current.CreationUtc == expected.CreationUtc) &&
        (current.WriteUtc == original.WriteUtc || current.WriteUtc == expected.WriteUtc);

    public bool PrepareRestore(JsonElement original, RecoveryStore store)
    {
        if (!directory) return false;
        Validate(original, store);
        var snapshot = RecoveryJson.Read<DirectorySnapshot>(original);
        if (!snapshot.Exists || Directory.Exists(_path)) return false;
        string parent = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(parent)) throw new IOException("A declared original parent directory must be materialized first.");
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(snapshot.Metadata!.Security,
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        new DirectoryInfo(_path).Create(security);
        SetMetadata(new DirectoryInfo(_path), snapshot.Metadata);
        return true;
    }

    public void Restore(JsonElement state, RecoveryStore store)
    {
        Validate(state, store);
        if (directory)
        {
            var value = RecoveryJson.Read<DirectorySnapshot>(state);
            if (!value.Exists)
            {
                if (Directory.Exists(_path)) Directory.Delete(_path, recursive: false); // Refuse unrelated/new children.
                return;
            }
            if (!Directory.Exists(_path)) Directory.CreateDirectory(_path);
            LocalStorage.ValidatePath(_path);
            var children = Directory.EnumerateFileSystemEntries(_path).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (!children.SequenceEqual(value.Children, StringComparer.OrdinalIgnoreCase))
                throw new IOException("Directory children differ; restore declared child resources first.");
            SetMetadata(new DirectoryInfo(_path), value.Metadata!);
            return;
        }
        var file = RecoveryJson.Read<FileSnapshot>(state);
        if (!file.Exists)
        {
            if (File.Exists(_path))
            {
                using (var handle = File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read)) ValidateHandle(handle);
                ClearReadOnly(_path);
                File.Delete(_path);
            }
            return;
        }
        string parent = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(parent)) throw new IOException("Restore the declared parent directory first.");
        byte[] content = store.GetBlob(file.ContentHash!);
        string temporary = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".recovery.tmp");
        try
        {
            LocalStorage.RequireFreeSpace(parent, content.LongLength);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(content); stream.Flush(flushToDisk: true); }
            if (Convert.ToHexString(SHA256.HashData(LocalStorage.ReadBounded(temporary, 16 * 1024 * 1024))) != file.ContentHash)
                throw new IOException("Staged file failed checksum verification; the destination was not replaced.");
            ValidateTarget(store);
            if (File.Exists(_path))
            {
                ClearReadOnly(_path);
                File.Replace(temporary, _path, null, ignoreMetadataErrors: false);
            }
            else
            {
                File.Move(temporary, _path);
            }
            SetMetadata(new FileInfo(_path), file.Metadata!);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    ClearReadOnly(temporary);
                    File.Delete(temporary);
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"FileRecoveryResource temp cleanup error: {ex.Message}"); }
        }
    }

    private static void ClearReadOnly(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    private static void SetMetadata(FileSystemInfo info, FileMetadata metadata)
    {
        if ((info.Attributes & FileAttributes.ReadOnly) != 0)
            info.Attributes &= ~FileAttributes.ReadOnly;

        var sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        if (info is DirectoryInfo d)
        {
            var security = new DirectorySecurity(); security.SetSecurityDescriptorSddlForm(metadata.Security, sections); d.SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity(); security.SetSecurityDescriptorSddlForm(metadata.Security, sections); ((FileInfo)info).SetAccessControl(security);
        }
        info.CreationTimeUtc = metadata.CreationUtc;
        info.LastWriteTimeUtc = metadata.WriteUtc;
        info.Attributes = metadata.Attributes;
    }

    private void ValidateHandle(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1)
            throw new IOException("Hard-linked files or unavailable file identity cannot be restored.");
        var final = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(handle, final, (uint)final.Capacity, 0);
        if (length == 0 || length >= final.Capacity || !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !final.ToString()[4..].Equals(_path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The opened file does not match the declared local recovery target.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileIdentity
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentity information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
