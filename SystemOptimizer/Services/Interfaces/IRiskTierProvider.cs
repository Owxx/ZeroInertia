using SystemOptimizer.Core;

namespace SystemOptimizer.Services.Interfaces
{
    public interface IRiskTierProvider
    {
        RiskTier RiskLevel { get; }
    }
}
