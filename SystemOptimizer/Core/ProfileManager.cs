using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core
{
    public class OptimizationProfile
    {
        public string Name { get; set; } = "Custom Profile";
        public List<string> EnabledTweaks { get; set; } = new List<string>();

        /// <summary>Command-line ids of the recoverable tweaks above, for ZeroInertiaModule.psm1.</summary>
        public List<string> ActionIds { get; set; } = new List<string>();
    }

    public sealed record ProfileImportResult(
        bool Success,
        int Applied,
        int Skipped,
        int Failed,
        string Summary);

    public enum ProfileItemStatus { WillApply, AlreadyApplied, SkippedOneShot, SkippedExpert, Unknown }

    public sealed record ProfilePreviewItem(string Name, RiskTier? RiskLevel, bool IsSecuritySensitive, ProfileItemStatus Status)
    {
        public string Describe()
        {
            string risk = RiskLevel == null ? "" : $" ({RiskLevel} risk{(IsSecuritySensitive ? ", affects security" : "")})";
            return Name + risk + Status switch
            {
                ProfileItemStatus.WillApply => "",
                ProfileItemStatus.AlreadyApplied => ": already applied",
                ProfileItemStatus.SkippedOneShot => ": skipped, cannot be undone",
                ProfileItemStatus.SkippedExpert => ": skipped, apply Expert tweaks one at a time",
                _ => ": skipped, not a tweak in this version"
            };
        }
    }

    /// <summary>What an import would do. <see cref="Summary"/> is ready to show in a confirmation.</summary>
    public sealed record ProfilePreview(bool Success, string Name, IReadOnlyList<ProfilePreviewItem> Items, string Summary)
    {
        public int WillApplyCount => Items.Count(i => i.Status == ProfileItemStatus.WillApply);
    }

    public static class ProfileManager
    {
        private sealed record ResolvedItem(ITweakAction? Tweak, ProfilePreviewItem Info);

        public static void ExportProfile(string filePath)
        {
            var enabled = TweakRegistry.TweakStates
                .Where(kvp => kvp.Value)
                .Select(kvp => (Name: kvp.Key, Tweak: FindTweak(kvp.Key)))
                .Where(t => t.Tweak?.IsOneShot != true)
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var profile = new OptimizationProfile
            {
                Name = Path.GetFileNameWithoutExtension(filePath),
                EnabledTweaks = enabled.Select(t => t.Name).ToList(),
                ActionIds = enabled.Select(t => t.Tweak).OfType<IAsyncTweakAction>().Select(t => t.ActionId).ToList()
            };

            var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(filePath, json);
        }

        private static ITweakAction? FindTweak(string nameOrId) =>
            TweakRegistry.RegisteredTweaks.FirstOrDefault(t =>
                t.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase) ||
                (t is IAsyncTweakAction candidate && candidate.ActionId.Equals(nameOrId, StringComparison.OrdinalIgnoreCase)));

        /// <summary>Reads a profile and lists what an import would do, without changing anything.</summary>
        public static async Task<ProfilePreview> PreviewProfileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            var (profile, error) = await ReadProfileAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (profile == null) return new(false, "", [], error!);

            var items = (await Task.Run(() => Resolve(profile), cancellationToken).ConfigureAwait(false)).Select(i => i.Info).ToList();
            var apply = items.Where(i => i.Status == ProfileItemStatus.WillApply).ToList();
            var others = items.Where(i => i.Status != ProfileItemStatus.WillApply).ToList();
            var lines = new List<string>
            {
                apply.Count == 0 ? "There is nothing to apply." : $"These {apply.Count} tweak(s) will be applied:"
            };
            lines.AddRange(apply.Select(i => "• " + i.Describe()));
            if (others.Count > 0)
            {
                lines.Add("");
                lines.Add("These will not be changed:");
                lines.AddRange(others.Select(i => "• " + i.Describe()));
            }
            return new(true, profile.Name, items, string.Join("\n", lines));
        }

        private static async Task<(OptimizationProfile? Profile, string? Error)> ReadProfileAsync(string filePath, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                string msg = $"Profile file not found: {filePath}";
                ErrorRouter.Report("ProfileManager", "ReadProfile", new FileNotFoundException(msg, filePath));
                return (null, msg);
            }

            OptimizationProfile? profile;
            try
            {
                var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                profile = JsonSerializer.Deserialize<OptimizationProfile>(json);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ErrorRouter.Report("ProfileManager", "DeserializeProfile", ex);
                return (null, $"Invalid profile JSON: {ex.Message}");
            }

            if (profile?.EnabledTweaks == null || profile.ActionIds == null)
            {
                const string msg = "Invalid profile format: the tweak list is missing.";
                ErrorRouter.Report("ProfileManager", "ValidateProfile", new InvalidOperationException(msg));
                return (null, msg);
            }
            if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = Path.GetFileNameWithoutExtension(filePath);
            return (profile, null);
        }

        // The app lists names and the PowerShell module lists ids, so a file can name the same tweak twice.
        private static List<ResolvedItem> Resolve(OptimizationProfile profile)
        {
            if (TweakRegistry.RegisteredTweaks.Count == 0) TweakRegistry.Initialize();

            var items = new List<ResolvedItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? raw in profile.EnabledTweaks.Concat(profile.ActionIds))
            {
                string entry = raw?.Trim() ?? "";
                if (entry.Length == 0) continue;
                var tweak = FindTweak(entry);
                if (!seen.Add(tweak?.Name ?? entry)) continue;
                if (tweak == null)
                {
                    items.Add(new(null, new(entry, null, false, ProfileItemStatus.Unknown)));
                    continue;
                }
                var status = tweak.IsOneShot ? ProfileItemStatus.SkippedOneShot
                    : IsAppliedNow(tweak) ? ProfileItemStatus.AlreadyApplied
                    : tweak.RiskLevel == RiskTier.Expert ? ProfileItemStatus.SkippedExpert
                    : ProfileItemStatus.WillApply;
                items.Add(new(tweak, new(tweak.Name, tweak.RiskLevel, tweak.IsSecuritySensitive, status)));
            }
            return items;
        }

        // Cached states are from startup; the user may have changed the setting in Windows since then.
        private static bool IsAppliedNow(ITweakAction tweak)
        {
            bool applied;
            try { applied = tweak.IsApplied; }
            catch (Exception ex)
            {
                ErrorRouter.Report("ProfileManager", $"ProbeTweak:{tweak.Name}", ex);
                return false;
            }
            TweakRegistry.TweakStates[tweak.Name] = applied;
            return applied;
        }

        /// <summary>
        /// Applies the tweaks in a profile. One-shot and Expert entries are skipped. When a tweak fails or the import is
        /// cancelled, every tweak this import changed is reverted in reverse order.
        /// </summary>
        public static async Task<ProfileImportResult> ImportAndApplyProfileAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            SystemOptimizer.Core.MutationAvailability.RequireMigrated();

            var (profile, error) = await ReadProfileAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (profile == null) return new(false, 0, 0, 1, error!);

            var items = await Task.Run(() => Resolve(profile), cancellationToken).ConfigureAwait(false);
            var changed = new List<ITweakAction>();
            var details = new List<string>();
            int applied = 0, skipped = 0;

            foreach (var (tweak, info) in items)
            {
                if (tweak == null || info.Status != ProfileItemStatus.WillApply)
                {
                    skipped++;
                    details.Add("[SKIPPED] " + info.Describe());
                    continue;
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await ApplyAsync(tweak, profile.Name, changed, cancellationToken).ConfigureAwait(false))
                    {
                        applied++;
                        details.Add($"[APPLIED] {tweak.Name}");
                    }
                    else
                    {
                        skipped++;
                        details.Add($"[UNCHANGED] {tweak.Name}");
                    }
                }
                catch (Exception ex)
                {
                    bool cancelled = ex is OperationCanceledException;
                    if (!cancelled) ErrorRouter.Report("ProfileManager", $"ApplyTweak:{tweak.Name}", ex);
                    string rollback = await RollBackAsync(changed).ConfigureAwait(false);
                    string message = (cancelled
                        ? $"Import of '{profile.Name}' was cancelled before '{tweak.Name}'."
                        : $"Profile '{profile.Name}' failed at '{tweak.Name}': {ex.Message}") + "\n" + rollback;
                    return new(false, 0, skipped, cancelled ? 0 : 1, message);
                }
            }

            string summary = details.Count > 0
                ? $"Profile '{profile.Name}': {applied} applied, {skipped} unchanged or skipped.\n\n" + string.Join("\n", details)
                : $"Profile '{profile.Name}' contained no enabled tweaks to apply.";
            return new(true, applied, skipped, 0, summary);
        }

        /// <summary>Returns false when nothing had to change. Adds the tweak to <paramref name="changed"/> once it may have changed something.</summary>
        private static async Task<bool> ApplyAsync(ITweakAction tweak, string profileName, List<ITweakAction> changed, CancellationToken token)
        {
            if (tweak is IAsyncTweakAction asyncTweak)
            {
                // A failed recoverable tweak has already restored itself, so only a success is added.
                var result = await asyncTweak.ApplyAsync(token).ConfigureAwait(false);
                if (result.Outcome == OperationOutcome.Cancelled) throw new OperationCanceledException(result.Message);
                if (!result.Success)
                    throw new InvalidOperationException(result.Error == null ? result.Message : $"{result.Message} {result.Error}");
                if (result.Outcome == OperationOutcome.NoChange)
                {
                    TweakRegistry.TweakStates[tweak.Name] = asyncTweak.IsApplied;
                    return false;
                }
            }
            else
            {
                bool started = false;
                var safety = await SafetyCore.ExecuteWithSafetyResultAsync(
                    tweak.Name,
                    tweak.RiskLevel,
                    $"Profile import ({profileName}): {tweak.Description}",
                    () => Task.Run(() => { started = true; tweak.Apply(); }, token),
                    dryRunInfo: tweak,
                    requiresElevation: true,
                    skipConfirmation: true).ConfigureAwait(false);
                if (!safety.Success)
                {
                    if (started) changed.Add(tweak);
                    if (safety.Cancelled || safety.Exception is OperationCanceledException)
                        throw new OperationCanceledException(safety.Error);
                    throw new InvalidOperationException(safety.Error ?? safety.Outcome.ToString());
                }
            }
            changed.Add(tweak);
            TweakRegistry.TweakStates[tweak.Name] = true;
            return true;
        }

        private static async Task<string> RollBackAsync(List<ITweakAction> changed)
        {
            if (changed.Count == 0) return "No tweak was changed.";
            var failed = new List<string>();
            foreach (var tweak in Enumerable.Reverse(changed))
            {
                try
                {
                    if (tweak is IAsyncTweakAction asyncTweak)
                    {
                        var result = await asyncTweak.RevertAsync(CancellationToken.None).ConfigureAwait(false);
                        if (!result.Success)
                            throw new InvalidOperationException(result.RecoveryError ?? result.Error ?? result.Message);
                    }
                    else
                    {
                        var result = await SafetyCore.ExecuteWithSafetyResultAsync($"Revert: {tweak.Name}", RiskTier.Safe,
                            "Undoing a profile import that did not finish", () => Task.Run(tweak.Revert),
                            requiresElevation: true, createBackup: false).ConfigureAwait(false);
                        if (!result.Success)
                            throw new InvalidOperationException(result.Error ?? result.Outcome.ToString());
                    }
                    IsAppliedNow(tweak);
                }
                catch (Exception ex)
                {
                    failed.Add(tweak.Name);
                    ErrorRouter.Report("ProfileManager", $"RollbackTweak:{tweak.Name}", ex);
                }
            }
            return failed.Count == 0
                ? $"The {changed.Count} tweak(s) this import had changed were reverted."
                : $"{changed.Count - failed.Count} of {changed.Count} changed tweak(s) were reverted. Check these yourself: {string.Join(", ", failed)}.";
        }
    }
}
