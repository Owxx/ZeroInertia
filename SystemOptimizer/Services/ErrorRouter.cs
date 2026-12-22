using System;
using SystemOptimizer.Core;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Services
{
    /// <summary>
    /// Centralized error routing. All modules report errors here instead of
    /// using scattered try/catch with Debug.WriteLine. Errors are routed to
    /// AuditLogger so nothing is silently swallowed.
    /// </summary>
    public static class ErrorRouter
    {
        /// <summary>
        /// Reports a non-fatal error that occurred during a named operation.
        /// Logs to AuditLogger so that failures are visible in the audit trail.
        /// </summary>
        public static void Report(string moduleName, string operation, Exception ex)
        {
            try
            {
                SafetyCore.AuditLogger.LogAction(
                    tweakName: $"[{moduleName}] {operation}",
                    tier: RiskTier.Safe,
                    actionDetails: $"ERROR: {ex.GetType().Name}: {ex.Message}",
                    beforeState: "Running",
                    afterState: "Failed");
            }
            catch (Exception logEx)
            {
                // Last resort fallback — never let the error router itself crash the app
                System.Diagnostics.Debug.WriteLine($"[ErrorRouter] Failed to log ({logEx.Message}): {moduleName}/{operation}: {ex}");
            }
        }

        /// <summary>
        /// Executes an action with centralized error handling. If the action
        /// throws, the error is logged and the exception is NOT re-thrown.
        /// Returns true on success, false on failure.
        /// </summary>
        public static bool TryExecute(string moduleName, string operation, Action action)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception ex)
            {
                Report(moduleName, operation, ex);
                return false;
            }
        }

        /// <summary>
        /// Executes a function with centralized error handling. Returns the
        /// result on success or the fallback value on failure.
        /// </summary>
        public static T TryExecute<T>(string moduleName, string operation, Func<T> func, T fallback = default!)
        {
            try
            {
                return func();
            }
            catch (Exception ex)
            {
                Report(moduleName, operation, ex);
                return fallback;
            }
        }
    }
}
