using Microsoft.Win32;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core.Tweaks
{
    public class NetworkQosTweak : ITweakAction
    {
        private const string QosPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\QoS";
        private const string StateKey = "gaming-qos";
        private sealed record QosState(string[] Games);

        internal static readonly string[] Games = ["cs2", "VALORANT-Win64-Shipping"];
        // Policy made by older versions. It named the launcher, which carries no game traffic.
        private const string OldValorantPolicy = "valorant";

        public string Name => "Gaming QoS Traffic Shaping";
        public string Description => "Mark Counter-Strike 2 and VALORANT traffic as high priority (DSCP 46). It helps only when your router or network honours that mark.";
        public RiskTier RiskLevel => RiskTier.Advanced;
        public bool IsSecuritySensitive => false;
        public bool HasRecordedState => TweakStateStore.Load<QosState>(StateKey) != null || HasPolicy([.. Games, OldValorantPolicy]);

        public bool IsApplied => ErrorRouter.TryExecute("NetworkQosTweak", "IsApplied", () => HasPolicy(Games), false);

        private static bool HasPolicy(string[] games)
        {
            using var qosKey = Registry.LocalMachine.OpenSubKey(QosPolicyKey, writable: false);
            var names = qosKey?.GetSubKeyNames() ?? [];
            return games.Any(game => names.Contains(game + "_QoS", StringComparer.OrdinalIgnoreCase));
        }

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            TweakStateStore.Save(StateKey, new QosState(Games));
            PartialChange.Run(undoOnFailure: true, () =>
            {
                NetworkService.RemoveQosPolicyAsync(OldValorantPolicy).GetAwaiter().GetResult();
                foreach (string game in Games)
                    NetworkService.SetQosPolicyAsync(game, 46).GetAwaiter().GetResult();
            }, Revert);
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            foreach (string game in Games.Append(OldValorantPolicy))
                NetworkService.RemoveQosPolicyAsync(game).GetAwaiter().GetResult();
            TweakStateStore.Delete(StateKey);
        }

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() =>
            Games.Select(game => $"New-NetQosPolicy -Name {game}_QoS -AppPathNameMatchCondition {game}.exe -DSCPAction 46");
    }

    public class DisableCopilotRecallTweak : RecoverableRegistryTweakAction
    {
        public DisableCopilotRecallTweak() : base(CoreRegistryCatalog.DisableCopilotRecallSpec) { }
    }

    public class PauseWindowsUpdatesTweak : RecoverableRegistryTweakAction
    {
        public PauseWindowsUpdatesTweak() : base(CoreRegistryCatalog.PauseWindowsUpdatesSpec) { }
    }
}