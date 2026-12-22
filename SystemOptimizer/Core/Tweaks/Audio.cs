using System.Diagnostics;

namespace SystemOptimizer.Core.Tweaks
{
    public class AudioLatencyTweak : RecoverableRegistryTweakAction
    {
        public AudioLatencyTweak() : base(CoreRegistryCatalog.AudioLatencySpec) { }
    }

    public class AudioPriorityTweak : ITweakAction
    {
        private const string StateKey = "audio-priority";
        private sealed record AudioPriorityState(string PreviousPriorityClass);

        private readonly Func<Process[]> _findAudioEngine;
        private readonly string? _stateDirectory;

        public AudioPriorityTweak() : this(() => Process.GetProcessesByName("audiodg"), null) { }

        internal AudioPriorityTweak(Func<Process[]> findAudioEngine, string? stateDirectory)
        {
            _findAudioEngine = findAudioEngine;
            _stateDirectory = stateDirectory;
        }

        public string Name => "Audio Service High Priority";
        public string Description => "Give the Windows audio engine (audiodg) high CPU priority. It works only while audio is playing and lasts until the audio engine or Windows restarts.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;

        // A restarted audio engine is back at normal priority, so an old file alone is nothing to undo.
        public bool HasRecordedState => LoadState() != null && IsApplied;

        public bool IsApplied
        {
            get
            {
                try { return WithAudioEngine(procs => procs.Any(p => p.PriorityClass == ProcessPriorityClass.High)); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"AudioPriorityTweak.IsApplied probe notice: {ex.Message}");
                    return TweakRegistry.TweakStates.TryGetValue(Name, out bool v) && v;
                }
            }
        }

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            WithAudioEngine(procs =>
            {
                if (procs.Length == 0)
                    throw new InvalidOperationException("The Windows audio engine is not running. Play some audio, then try again.");
                var current = procs[0].PriorityClass;
                if (current != ProcessPriorityClass.High)
                    TweakStateStore.Save(StateKey, new AudioPriorityState(current.ToString()), _stateDirectory);
                SetPriority(procs, ProcessPriorityClass.High);
                return true;
            });
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            var target = Enum.TryParse<ProcessPriorityClass>(TweakStateStore.Read<AudioPriorityState>(StateKey, _stateDirectory)?.PreviousPriorityClass, out var saved)
                ? saved
                : ProcessPriorityClass.Normal;
            WithAudioEngine(procs => { SetPriority(procs, target); return true; });
            TweakStateStore.Delete(StateKey, _stateDirectory);
        }

        private AudioPriorityState? LoadState() => TweakStateStore.Load<AudioPriorityState>(StateKey, _stateDirectory);

        private T WithAudioEngine<T>(Func<Process[], T> action)
        {
            var procs = _findAudioEngine();
            try { return action(procs); }
            finally { foreach (var proc in procs) proc.Dispose(); }
        }

        private static void SetPriority(Process[] procs, ProcessPriorityClass priority)
        {
            foreach (var proc in procs)
            {
                proc.PriorityClass = priority;
                proc.Refresh();
                if (proc.PriorityClass != priority)
                    throw new InvalidOperationException("Windows did not keep the new audio engine priority.");
            }
        }
    }
}