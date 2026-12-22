using System.Threading.Tasks;

namespace SystemOptimizer.Services.Interfaces
{
    public interface ISnapshotService
    {
        /// <summary>Returns true only when Windows actually created a restore point.</summary>
        Task<bool> CreateRestorePoint(string description);
        /// <summary>Returns true when the key was exported, or does not exist (nothing to lose).</summary>
        bool BackupRegistryKey(string keyPath);
        /// <summary>Returns true only when every file was copied, or when the path does not exist.</summary>
        bool BackupDirectory(string sourceFolderPath);
    }
}
