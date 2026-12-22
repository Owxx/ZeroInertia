using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SystemOptimizer.Core
{
    public static class TweakRegistry
    {
        public static List<ITweakAction> RegisteredTweaks { get; } = new List<ITweakAction>();
        public static ConcurrentDictionary<string, bool> TweakStates { get; } = new ConcurrentDictionary<string, bool>();

        public static void Register(ITweakAction tweak)
        {
            RegisteredTweaks.Add(tweak);
            ProbeState(tweak);
        }

        // A one-shot action has no on/off state, so it is never listed as active.
        private static void ProbeState(ITweakAction tweak)
        {
            if (tweak.IsOneShot) return;
            bool isApplied = false;
            try
            {
                isApplied = tweak.IsApplied;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TweakRegistry.IsApplied({tweak.Name}) failed: {ex.Message}");
            }
            TweakStates[tweak.Name] = isApplied;
        }

        public static void Initialize()
        {
            TweakStates.Clear();
            RegisteredTweaks.Clear();
            RegisteredTweaks.AddRange(CreateAll());
            foreach (var tweak in RegisteredTweaks) ProbeState(tweak);
        }

        private static IEnumerable<ITweakAction> CreateAll()
        {

            // Storage Tweaks
            yield return new Tweaks.NvmeTrimTweak();
            yield return new Tweaks.PrefetchTweak();
            yield return new Tweaks.DisableIndexingTweak();

            // Audio Tweaks
            yield return new Tweaks.AudioLatencyTweak();
            yield return new Tweaks.AudioPriorityTweak();

            // Power Tweaks
            yield return new Tweaks.UltimatePerformanceTweak();
            yield return new Tweaks.UsbSuspendTweak();
            yield return new Tweaks.AutoGameTweak();

            // Shell Tweaks
            yield return new Tweaks.ClassicContextMenuTweak();
            yield return new Tweaks.TaskbarClutterTweak();
            yield return new Tweaks.DisableStickyKeysTweak();

            // Security Tweaks
            yield return new Tweaks.HostsBlockTweak();
            yield return new Tweaks.AppThrottlerTweak();

            // Stage 3 Tweaks
            yield return new Tweaks.NetworkQosTweak();
            yield return new Tweaks.DisableCopilotRecallTweak();
            yield return new Tweaks.PauseWindowsUpdatesTweak();

            // Engine Wrapper & Debloater Tweaks
            yield return new Tweaks.GameModeTweak();
            yield return new Tweaks.DisableTelemetryTweak();
            yield return new Tweaks.FlushNetworkCacheTweak();
            yield return new Tweaks.PurgeCachesTweak();
            yield return new Tweaks.OptimizeVisualEffectsTweak();
            yield return new Tweaks.HighPrecisionTimerTweak();
            yield return new Tweaks.NetworkBandwidthGuardTweak();
            yield return new Tweaks.UwpBloatwareTweak();
            yield return new Tweaks.EdgeBackgroundTweak();
            yield return new Tweaks.StartupAppsTweak();

            // WinUtil Offline Recoverable Registry Tweaks, Preferences & Update Policies
            foreach (var action in Tweaks.WinUtilCatalog.CreateActions())
            {
                yield return action;
            }
        }
    }
}
