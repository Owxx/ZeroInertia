using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace SystemOptimizer.Core.Tweaks;

internal sealed record ServiceStateSnapshot(int? StartMode, int? DelayedAutostart, bool WasRunning);

/// <summary>
/// Stops, starts and configures Windows services through sc.exe, using its documented exit codes and then
/// checking the state the service really reached.
/// </summary>
internal sealed partial class ServiceControl(
    Func<string[], (int ExitCode, string Output)> sc,
    Func<string, (int? StartMode, int? Delayed)> readStart,
    TimeSpan? stateTimeout = null)
{
    private const int AlreadyRunning = 1056;
    private const int CannotAcceptControlNow = 1061; // already stopping
    private const int NotStarted = 1062;
    private readonly TimeSpan _stateTimeout = stateTimeout ?? TimeSpan.FromSeconds(30);

    internal static ServiceControl Default { get; } = new(RunSc, ReadStart);

    // sc.exe translates the labels but not the state names.
    [GeneratedRegex(@"\b[1-7]\s+(STOPPED|START_PENDING|STOP_PENDING|RUNNING|CONTINUE_PENDING|PAUSE_PENDING|PAUSED)\b")]
    private static partial Regex StatePattern();

    /// <summary>Reads the state to restore later. Throws when it cannot be read, so nothing is changed blindly.</summary>
    internal ServiceStateSnapshot Capture(string service)
    {
        var (startMode, delayed) = readStart(service);
        if (startMode == null)
            throw new InvalidOperationException($"The {service} service was not found. Nothing was changed.");
        return new(startMode, delayed, GetState(service) is "RUNNING" or "START_PENDING");
    }

    /// <summary>Disables first, so Windows cannot restart the service between the two steps.</summary>
    internal void DisableAndStop(string service)
    {
        SetStartType(service, "disabled");
        Stop(service);
    }

    internal void Restore(string service, ServiceStateSnapshot? saved, string fallbackStartType)
    {
        string startType = TweakStateStore.ResolveScStartType(saved, fallbackStartType);
        SetStartType(service, startType);
        if ((saved == null || saved.WasRunning) && startType != "disabled")
            Start(service);
    }

    internal void Stop(string service)
    {
        Run(service, "stop", [0, NotStarted, CannotAcceptControlNow], "stop", service);
        WaitFor(service, "STOPPED", "stop");
    }

    internal void Start(string service)
    {
        Run(service, "start", [0, AlreadyRunning], "start", service);
        WaitFor(service, "RUNNING", "start");
    }

    private void SetStartType(string service, string startType) =>
        Run(service, "configure", [0], "config", service, "start=", startType);

    private void Run(string service, string verb, int[] allowed, params string[] args)
    {
        var (exitCode, output) = sc(args);
        if (!allowed.Contains(exitCode))
            throw new InvalidOperationException($"Windows could not {verb} the {service} service (error {exitCode}). {output.Trim()}".TrimEnd());
    }

    private string GetState(string service)
    {
        var (exitCode, output) = sc(["query", service]);
        var match = StatePattern().Match(output);
        if (exitCode != 0 || !match.Success)
            throw new InvalidOperationException($"The state of the {service} service could not be read (error {exitCode}).");
        return match.Groups[1].Value;
    }

    private void WaitFor(string service, string expected, string verb)
    {
        var watch = Stopwatch.StartNew();
        string state;
        while ((state = GetState(service)) != expected)
        {
            if (watch.Elapsed >= _stateTimeout)
                throw new InvalidOperationException($"The {service} service did not {verb}. Its state is {state}.");
            Thread.Sleep(250);
        }
    }

    private static (int? StartMode, int? Delayed) ReadStart(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}", writable: false);
        return (key?.GetValue("Start") as int?, key?.GetValue("DelayedAutostart") as int?);
    }

    private static (int ExitCode, string Output) RunSc(string[] args)
    {
        var (exitCode, stdout, stderr) = ToolRunner.Run("Service control", "sc.exe", 15_000, args);
        return (exitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }
}

internal static class PartialChange
{
    /// <summary>
    /// Runs a multi-step change. When a step fails and this call captured the original state, the steps already
    /// done are undone before the error is passed on.
    /// </summary>
    internal static void Run(bool undoOnFailure, Action change, Action undo)
    {
        try { change(); }
        catch (Exception error) when (undoOnFailure)
        {
            try { undo(); }
            catch (Exception undoError)
            {
                throw new InvalidOperationException(
                    $"{error.Message} Undoing the partial change also failed: {undoError.Message} The original settings are still saved, so you can revert later.", error);
            }
            throw new InvalidOperationException($"{error.Message} The partial change was undone.", error);
        }
    }
}