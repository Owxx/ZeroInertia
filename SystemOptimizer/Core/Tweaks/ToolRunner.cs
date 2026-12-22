using System.Diagnostics;

namespace SystemOptimizer.Core.Tweaks;

/// <summary>Runs a Windows command-line tool with a time limit and captures its output.</summary>
internal static class ToolRunner
{
    private const int DrainTimeoutMs = 2_000;

    internal static (int ExitCode, string Stdout, string Stderr) Run(string operation, string fileName, int timeoutMs, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"{operation}: failed to start '{fileName}'.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); }
            catch (Exception killEx) { Debug.WriteLine($"{operation} kill notice: {killEx.Message}"); }
            throw new TimeoutException($"{operation}: '{fileName}' timed out after {timeoutMs / 1000}s.");
        }

        try { Task.WhenAll(stdoutTask, stderrTask).Wait(DrainTimeoutMs); }
        catch (Exception drainEx) { Debug.WriteLine($"{operation} drain notice: {drainEx.Message}"); }

        return (proc.ExitCode,
            stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty,
            stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty);
    }

    internal static void RunChecked(string operation, string fileName, int timeoutMs, params string[] args)
    {
        var (exitCode, stdout, stderr) = Run(operation, fileName, timeoutMs, args);
        if (exitCode == 0) return;
        string detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        throw new InvalidOperationException(
            $"{operation} failed (exit {exitCode}): {(detail.Length == 0 ? "No error output." : detail)}");
    }
}

/// <summary>Shared behaviour of maintenance actions that run once and cannot be undone.</summary>
internal static class OneShotAction
{
    internal static void RejectRevert(string name)
    {
        MutationAvailability.RequireMigrated();
        throw new InvalidOperationException($"{name} runs once and can't be undone.");
    }
}