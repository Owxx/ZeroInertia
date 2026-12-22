using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SystemOptimizer.Core.Tweaks
{
    public class UltimatePerformanceTweak : ITweakAction
    {
        private const string StateKey = "ultimate-performance";
        private const string UltimatePerformanceTemplateGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";

        // PreviousSchemeGuid is only present in files written before the power plan ledger existed.
        internal sealed record UltimatePerformanceState(string? PreviousSchemeGuid, string? TargetSchemeGuid, bool CreatedPlan = false);

        private readonly PowerPlanLedger _plans;
        private readonly PowerCfg _powercfg;
        private readonly string? _stateDirectory;

        public UltimatePerformanceTweak() : this(PowerPlanLedger.Default, null) { }

        internal UltimatePerformanceTweak(PowerPlanLedger plans, string? stateDirectory)
        {
            _plans = plans;
            _powercfg = plans.PowerCfg;
            _stateDirectory = stateDirectory;
        }

        public string Name => "Ultimate Performance Plan";
        public string Description => "Switch to the Ultimate Performance power plan, adding it if this PC does not list it. Revert returns to the previous plan and removes the added one.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool HasRecordedState => LoadState() != null || _plans.Has(StateKey);

        public bool IsApplied
        {
            get
            {
                try { return IsUltimate(_powercfg.GetActiveLine(), LoadState()); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"UltimatePerformanceTweak.IsApplied probe notice: {ex.Message}");
                    return TweakRegistry.TweakStates.TryGetValue(Name, out bool v) && v;
                }
            }
        }

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[]
        {
            "powercfg /LIST",
            $"powercfg /DUPLICATESCHEME {UltimatePerformanceTemplateGuid} (only when the plan is missing)",
            "powercfg /SETACTIVE <UltimatePerformanceGuid>"
        };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            var saved = ReadState();
            string plans = _powercfg.List();
            bool savedPlanExists = saved?.TargetSchemeGuid is string savedTarget && plans.Contains(savedTarget, StringComparison.OrdinalIgnoreCase);

            // The plan name is translated on non-English Windows, so the recorded GUID is the reliable match.
            string? target = savedPlanExists ? saved!.TargetSchemeGuid : TryFindUltimatePerformanceGuid(plans)?.ToString("D");
            bool created = target == null;
            target ??= _powercfg.Duplicate(UltimatePerformanceTemplateGuid);

            try
            {
                if (!savedPlanExists)
                    TweakStateStore.Save(StateKey, new UltimatePerformanceState(null, target, created), _stateDirectory);
                _plans.Activate(StateKey, target, saved?.PreviousSchemeGuid);
            }
            catch
            {
                if (!savedPlanExists) TweakStateStore.Delete(StateKey, _stateDirectory);
                if (created) _powercfg.Delete(target);
                throw;
            }
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            var saved = ReadState();
            if (!_plans.Release(StateKey))
            {
                if (saved is { TargetSchemeGuid: string target, PreviousSchemeGuid: string previous })
                    _plans.SwitchBack(target, previous);
                else if (saved == null && IsUltimate(_powercfg.GetActiveLine(), null))
                    _powercfg.SetActive(TweaksEngine.BalancedScheme);
            }

            if (saved is { CreatedPlan: true, TargetSchemeGuid: string createdPlan } && _powercfg.Exists(createdPlan) &&
                !_powercfg.GetActive().Equals(createdPlan, StringComparison.OrdinalIgnoreCase))
                _powercfg.Delete(createdPlan);
            TweakStateStore.Delete(StateKey, _stateDirectory);
        }

        private UltimatePerformanceState? LoadState() => TweakStateStore.Load<UltimatePerformanceState>(StateKey, _stateDirectory);
        private UltimatePerformanceState? ReadState() => TweakStateStore.Read<UltimatePerformanceState>(StateKey, _stateDirectory);

        private static bool IsUltimate(string activeLine, UltimatePerformanceState? saved) =>
            TryFindUltimatePerformanceGuid(activeLine) != null ||
            (saved?.TargetSchemeGuid is string target && activeLine.Contains(target, StringComparison.OrdinalIgnoreCase));

        internal static Guid? TryFindUltimatePerformanceGuid(string powerCfgListOutput)
        {
            if (string.IsNullOrWhiteSpace(powerCfgListOutput))
                return null;

            string[] lines = powerCfgListOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains(UltimatePerformanceTemplateGuid, StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = TryExtractFirstGuid(line);
                    if (parsed != null)
                        return parsed;
                }
            }
            return null;
        }

        internal static Guid? TryExtractFirstGuid(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string[] parts = text.Split([' ', '\t', '\r', '\n', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                if (Guid.TryParse(part, out Guid guid))
                    return guid;
            }
            return null;
        }
    }

    public class UsbSuspendTweak : ITweakAction
    {
        private const string StateKey = "usb-selective-suspend";
        internal const string UsbSubgroupGuid = "2a737441-1930-4402-8d77-b2bebba308a3";
        internal const string UsbSuspendSettingGuid = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";

        internal sealed record UsbSuspendState(int? PreviousAcIndex, int? PreviousDcIndex, string? SchemeGuid = null);

        private readonly PowerCfg _powercfg;
        private readonly string? _stateDirectory;

        public UsbSuspendTweak() : this(PowerCfg.Default, null) { }

        internal UsbSuspendTweak(PowerCfg powercfg, string? stateDirectory)
        {
            _powercfg = powercfg;
            _stateDirectory = stateDirectory;
        }

        public string Name => "Disable USB Selective Suspend";
        public string Description => "Keep USB devices such as mice and keyboards from being put to sleep, in the current power plan. Revert restores that plan's exact values.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool HasRecordedState => LoadState() != null;

        public bool IsApplied
        {
            get
            {
                try { return _powercfg.ReadIndices(_powercfg.GetActive(), UsbSubgroupGuid, UsbSuspendSettingGuid) == (0, 0); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"UsbSuspendTweak.IsApplied probe notice: {ex.Message}");
                    return TweakRegistry.TweakStates.TryGetValue(Name, out bool v) && v;
                }
            }
        }

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[]
        {
            $"powercfg /SETACVALUEINDEX <current plan> {UsbSubgroupGuid} {UsbSuspendSettingGuid} 0",
            $"powercfg /SETDCVALUEINDEX <current plan> {UsbSubgroupGuid} {UsbSuspendSettingGuid} 0"
        };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            string scheme = _powercfg.GetActive();
            var saved = WithValues(TweakStateStore.Read<UsbSuspendState>(StateKey, _stateDirectory));
            // One plan is tracked at a time: put an earlier plan back before changing the current one.
            if (saved != null && !scheme.Equals(saved.SchemeGuid ?? scheme, StringComparison.OrdinalIgnoreCase))
            {
                Restore(saved);
                saved = null;
            }
            if (saved == null)
            {
                var (ac, dc) = _powercfg.ReadIndices(scheme, UsbSubgroupGuid, UsbSuspendSettingGuid);
                TweakStateStore.Save(StateKey, new UsbSuspendState(ac, dc, scheme), _stateDirectory);
            }
            PartialChange.Run(saved == null,
                () => _powercfg.WriteIndices(scheme, UsbSubgroupGuid, UsbSuspendSettingGuid, 0, 0),
                Revert);
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            // 1 = enabled, the Windows default, used only when nothing was recorded.
            Restore(WithValues(TweakStateStore.Read<UsbSuspendState>(StateKey, _stateDirectory)) ?? new UsbSuspendState(1, 1));
        }

        private void Restore(UsbSuspendState state)
        {
            string scheme = state.SchemeGuid ?? _powercfg.GetActive();
            if (_powercfg.Exists(scheme))
                _powercfg.WriteIndices(scheme, UsbSubgroupGuid, UsbSuspendSettingGuid, state.PreviousAcIndex!.Value, state.PreviousDcIndex!.Value);
            TweakStateStore.Delete(StateKey, _stateDirectory);
        }

        private UsbSuspendState? LoadState() => WithValues(TweakStateStore.Load<UsbSuspendState>(StateKey, _stateDirectory));

        /// <summary>Older versions could save a file with no values in it. That is not a record.</summary>
        private static UsbSuspendState? WithValues(UsbSuspendState? state) =>
            state is { PreviousAcIndex: not null, PreviousDcIndex: not null } ? state : null;

        internal static (int? AcIndex, int? DcIndex) ParsePowerSettingIndices(string queryOutput)
        {
            if (string.IsNullOrWhiteSpace(queryOutput)) return (null, null);
            int? ac = null;
            int? dc = null;
            var values = new List<int>();
            foreach (string rawLine in queryOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                int idx = line.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                string hex = line[(idx + 2)..].Trim();
                int end = 0;
                while (end < hex.Length && Uri.IsHexDigit(hex[end])) end++;
                if (end == 0 || !int.TryParse(hex[..end], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int val))
                    continue;
                values.Add(val);
                if (line.Contains("AC", StringComparison.OrdinalIgnoreCase) && !ac.HasValue)
                    ac = val;
                else if (line.Contains("DC", StringComparison.OrdinalIgnoreCase) && !dc.HasValue)
                    dc = val;
            }
            // Some languages translate AC and DC. The last two values are always AC, then DC.
            if ((ac == null || dc == null) && values.Count >= 2)
                (ac, dc) = (values[^2], values[^1]);
            return (ac, dc);
        }
    }

    public class AutoGameTweak : RecoverableRegistryTweakAction
    {
        public AutoGameTweak() : base(CoreRegistryCatalog.AutoGameSpec) { }
    }
}
