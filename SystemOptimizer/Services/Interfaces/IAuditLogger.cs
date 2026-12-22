using System;
using System.Collections.Generic;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services.Interfaces
{
    public record AuditLogEntry(
        DateTime Timestamp,
        string TweakName,
        RiskTier Tier,
        string ActionDetails,
        string BeforeState,
        string AfterState);

    public interface IAuditLogger
    {
        void LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState);
        IEnumerable<AuditLogEntry> GetLogs();
    }
}
