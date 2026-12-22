using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core
{
    public interface ITweakAction : IRiskTierProvider, IDryRunResolver
    {
        string Name { get; }
        string Description { get; }
        bool IsSecuritySensitive { get; }
        void Apply();
        void Revert();

        /// <summary>
        /// Returns true if this tweak is currently applied/active on the system.
        /// Used by TweakRegistry to synchronize UI state and by ProfileManager
        /// to verify post-apply correctness.
        /// </summary>
        bool IsApplied { get; }

        /// <summary>
        /// True for maintenance actions with nothing to undo (cache purge, TRIM, app removal). They never report
        /// as "applied", never offer Revert, and are never written to an exported profile.
        /// </summary>
        bool IsOneShot => false;

        /// <summary>
        /// True only when Zero Inertia itself applied this tweak and still holds what it needs to undo it
        /// (a captured prior state, or an artefact only this app creates). "Revert All" uses this so it never
        /// changes a setting that Windows, another tool or the user configured. A true <see cref="IsApplied"/>
        /// alone does not prove this app made the change.
        /// </summary>
        bool HasRecordedState => false;
    }
}
