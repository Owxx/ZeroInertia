using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Tweaks
{
    /// <summary>
    /// Temporary boost used by the Fullscreen Priority Agent while a fullscreen app has focus: switches to the
    /// High Performance plan (when the machine has one) and restores the previous plan afterwards. The previous
    /// plan is stored on disk before the switch, so a crash during a game can be repaired at the next start.
    /// </summary>
    public class GameBoostProfile : ITweakAction
    {
        private const string Owner = "game-boost";
        private readonly PowerPlanLedger _plans;

        public GameBoostProfile() : this(PowerPlanLedger.Default) { }
        internal GameBoostProfile(PowerPlanLedger plans) => _plans = plans;

        public string Name => "Game Boost Profile";
        public string Description => "Temporarily switches to the High Performance power plan while a fullscreen app has focus.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => _plans.Has(Owner);
        public bool HasRecordedState => IsApplied;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "powercfg /GETACTIVESCHEME", "powercfg /SETACTIVE" };

        /// <summary>Leaves the plan alone when it is already High Performance or this PC does not have that plan.</summary>
        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            var powercfg = _plans.PowerCfg;
            if (powercfg.GetActive().Equals(TweaksEngine.HighPerformanceScheme, StringComparison.OrdinalIgnoreCase)) return;
            if (!powercfg.Exists(TweaksEngine.HighPerformanceScheme)) return;
            _plans.Activate(Owner, TweaksEngine.HighPerformanceScheme);
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            _plans.Release(Owner);
        }
    }
}