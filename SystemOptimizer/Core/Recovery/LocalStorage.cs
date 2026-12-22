using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SystemOptimizer.Core.Recovery;

internal static class LocalStorage
{
    internal static string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Recovery requires an absolute local path.");
        string full = Path.GetFullPath(path);
        if (full.AsSpan(2).Contains(':') || full.Split(Path.DirectorySeparatorChar).Skip(1)
            .Any(p => p.EndsWith(' ') || p.EndsWith('.') || p.Contains('*') || p.Contains('?')))
            throw new IOException("Alternate streams and ambiguous recovery paths are not supported.");
        string? current = full;
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Recovery paths cannot traverse reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
        return full;
    }

    internal static void EnsurePrivateDirectory(string path)
    {
        path = ValidatePath(path);
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new IOException("Recovery storage requires a local NTFS volume with Windows access controls.");
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Current user identity is unavailable.");
        var directory = Directory.CreateDirectory(path);
        ValidatePath(path);
        var existing = directory.GetAccessControl(AccessControlSections.Owner);
        var owner = (SecurityIdentifier?)existing.GetOwner(typeof(SecurityIdentifier));
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (owner != user && owner != system && owner != administrators)
            throw new IOException("Recovery directory ownership is incompatible with this account.");
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { user, system, administrators }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    internal static byte[] ReadBounded(string path, int maximum)
    {
        ValidatePath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ValidatePrivateFile(path);
        if (stream.Length > maximum) throw new InvalidDataException("Local recovery data exceeds its size limit.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static void ValidatePrivateFile(string path)
    {
        ValidatePath(path);
        if (!File.Exists(path)) return;
        ValidatePrivateSecurity(new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
    }

    internal static void ValidatePrivateDirectory(string path)
    {
        ValidatePath(path);
        if (!Directory.Exists(path)) return;
        ValidatePrivateSecurity(new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
    }

    internal static void ValidatePrivateSecurity(FileSystemSecurity security)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Current user identity is unavailable.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
        if (owner != user && owner != system && owner != administrators)
            throw new IOException("Recovery file has an untrusted owner. Existing data was not changed.");
        const FileSystemRights writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writes) != 0 &&
                rule.IdentityReference != user && rule.IdentityReference != system && rule.IdentityReference != administrators)
                throw new IOException("Recovery file grants write access to another principal. Review its permissions before recovery.");
    }

    internal static void RequireFreeSpace(string directory, long bytes)
    {
        if (new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < checked(bytes + 16 * 1024 * 1024))
            throw new IOException("Insufficient free space to prepare durable recovery data.");
    }

    // Retain the last usable primary. A corrupt existing primary must be rejected by the caller first.
    internal static void WriteAtomic(string path, byte[] bytes, bool keepPrevious = true)
    {
        path = ValidatePath(path);
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        ValidatePath(directory);
        RequireFreeSpace(directory, bytes.LongLength * 2);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            ValidatePath(path);
            ValidatePrivateFile(temporary);
            ValidatePrivateFile(path);
            if (File.Exists(path))
            {
                string? previous = keepPrevious ? path + ".previous" : null;
                if (previous != null) ValidatePrivateFile(previous);
                File.Replace(temporary, path, previous, ignoreMetadataErrors: false);
            }
            else File.Move(temporary, path);
            ValidatePrivateFile(path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
