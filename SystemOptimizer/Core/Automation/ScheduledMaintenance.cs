using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SystemOptimizer.Core.Automation
{
    public sealed class ScheduledMaintenance : IDisposable
    {
        private const uint MinMemoryLoadPercent = 80;

        private readonly TimeSpan _interval;
        private readonly Action<string>? _onLog;
        private readonly string? _tempDirectoryOverride;
        private Timer? _timer;
        private int _isRunning;
        private bool _disposed;

        public bool IsRunning => _timer != null;

        public ScheduledMaintenance(TimeSpan interval, Action<string>? onLog = null, string? tempDirectoryOverride = null)
        {
            _interval = interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(15);
            _onLog = onLog;
            _tempDirectoryOverride = tempDirectoryOverride;
        }

        public void Start()
        {
            if (_disposed || _timer != null) return;
            _timer = new Timer(_ => _ = RunTickAsync(), null, _interval, _interval);
            _onLog?.Invoke($"Scheduled Maintenance started (every {(int)_interval.TotalMinutes}m).");
        }

        public void Stop()
        {
            var t = Interlocked.Exchange(ref _timer, null);
            if (t != null)
            {
                t.Dispose();
                _onLog?.Invoke("Scheduled Maintenance stopped.");
            }
        }

        internal static (int DeletedFiles, int SkippedFiles) PurgeTempFiles(string tempDirectory, TimeSpan minFileAge)
        {
            if (string.IsNullOrWhiteSpace(tempDirectory) || !Directory.Exists(tempDirectory))
                return (0, 0);

            int deleted = 0;
            int skipped = 0;
            DateTime cutoffUtc = DateTime.UtcNow - minFileAge;

            try
            {
                foreach (string file in Directory.EnumerateFiles(tempDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            skipped++;
                            continue;
                        }
                        // Extracted and copied files keep their old write time, so the creation time counts too.
                        if (info.LastWriteTimeUtc > cutoffUtc || info.CreationTimeUtc > cutoffUtc)
                            continue;

                        info.Delete();
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        skipped++;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ScheduledMaintenance.PurgeTempFiles enumeration notice: {ex.Message}");
            }

            return (deleted, skipped);
        }

        /// <summary>
        /// Trimming makes every process read its memory back in, so it is only worth it when memory is short and never
        /// while a fullscreen app would stutter. Returns null when trimming is reasonable.
        /// </summary>
        internal static string? TrimSkipReason(bool fullscreenActive, uint memoryLoadPercent) =>
            fullscreenActive ? "a fullscreen app is active" :
            memoryLoadPercent < MinMemoryLoadPercent ? $"only {memoryLoadPercent}% is in use" : null;

        private static uint ReadMemoryLoadPercent()
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref status) ? status.dwMemoryLoad : 0;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        private async Task RunTickAsync()
        {
            if (_disposed || Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return;

            try
            {
                string memSummary;
                if (TrimSkipReason(ForegroundFullscreen.GetProcessId() != 0, ReadMemoryLoadPercent()) is { } reason)
                {
                    memSummary = $"memory was left alone because {reason}";
                }
                else
                {
                    var report = await OptimizerEngine.RunOneClickBoostAsync().ConfigureAwait(false);
                    double movedMb = report.MemoryFreedBytes / (1024.0 * 1024.0);
                    memSummary = movedMb > 1
                        ? $"trimmed {report.ProcessesTrimmed} processes ({movedMb:F0} MB moved to standby)"
                        : $"trimmed {report.ProcessesTrimmed} processes";
                }

                string tempRoot = _tempDirectoryOverride ?? Path.GetTempPath();
                var (deletedFiles, _) = await Task.Run(() => PurgeTempFiles(tempRoot, TimeSpan.FromHours(1))).ConfigureAwait(false);
                if (deletedFiles > 0)
                {
                    SafetyCore.AuditLogger.LogAction("Scheduled temp cleanup", RiskTier.Safe,
                        $"Deleted {deletedFiles} file(s) older than 1 hour from {tempRoot}", "Present", "Deleted");
                }

                string tempSummary = deletedFiles > 0 ? $", removed {deletedFiles} stale temp file(s)" : "";
                _onLog?.Invoke($"Scheduled maintenance completed: {memSummary}{tempSummary}.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ScheduledMaintenance tick failed: {ex.Message}");
                _onLog?.Invoke($"Scheduled maintenance skipped: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _isRunning, 0);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
