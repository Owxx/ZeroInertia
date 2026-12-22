using System.IO;

namespace SystemOptimizer.Core.Tweaks;

/// <summary>
/// Removes old files from a temp folder. A subfolder is judged by the newest thing inside it, so a folder a
/// program still works in is left whole. Links to other places are neither followed nor deleted.
/// </summary>
internal static class TempCleaner
{
    internal static int PurgeOldFiles(string root, DateTime cutoffUtc)
    {
        int deleted = 0;
        foreach (var entry in new DirectoryInfo(root).GetFileSystemInfos())
        {
            if (IsLink(entry) || !IsOld(entry, cutoffUtc)) continue;
            if (entry is DirectoryInfo folder) DeleteTree(folder, cutoffUtc, ref deleted);
            else if (TryDelete(entry)) deleted++;
        }
        return deleted;
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    // Extracted and copied files keep their old write time, so the creation time counts too.
    private static bool IsOldItself(FileSystemInfo entry, DateTime cutoffUtc) =>
        entry.LastWriteTimeUtc <= cutoffUtc && entry.CreationTimeUtc <= cutoffUtc;

    private static bool IsOld(FileSystemInfo entry, DateTime cutoffUtc)
    {
        try
        {
            return IsOldItself(entry, cutoffUtc) &&
                (entry is not DirectoryInfo folder || IsLink(folder) || folder.GetFileSystemInfos().All(child => IsOld(child, cutoffUtc)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // Unreadable: age unknown, leave it alone.
        }
    }

    private static void DeleteTree(DirectoryInfo folder, DateTime cutoffUtc, ref int deleted)
    {
        FileSystemInfo[] children;
        try { children = folder.GetFileSystemInfos(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        foreach (var child in children)
        {
            if (IsLink(child)) continue;
            if (child is DirectoryInfo sub) DeleteTree(sub, cutoffUtc, ref deleted);
            else if (IsOldItself(child, cutoffUtc) && TryDelete(child)) deleted++;
        }
        TryDelete(folder); // Fails, as intended, while anything is left inside.
    }

    private static bool TryDelete(FileSystemInfo entry)
    {
        try
        {
            entry.Delete(); // For a folder this is the non-recursive delete.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // In use or protected: expected in temp folders.
        }
    }
}