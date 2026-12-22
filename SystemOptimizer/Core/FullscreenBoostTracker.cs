namespace SystemOptimizer.Core;

/// <summary>
/// Decides when the Fullscreen Priority Agent boosts or restores an app. Holds no Windows calls, and is used from one
/// thread at a time.
/// </summary>
internal sealed class FullscreenBoostTracker(
    Func<int> fullscreenProcessId,
    Func<string?> runningAntiCheat,
    Func<int, uint?> raisePriority,
    Action<int, uint> restorePriority,
    Action applyProfile,
    Action revertProfile,
    Action<bool> stateChanged,
    Action<string> log)
{
    private int _handledProcessId;
    private uint _previousPriority;
    private bool _boosted;

    internal bool IsBoosted => _boosted;

    internal void Evaluate()
    {
        int processId = fullscreenProcessId();
        if (processId == _handledProcessId) return;
        Release();
        if (processId == 0) return;

        _handledProcessId = processId;
        if (runningAntiCheat() is { } antiCheat)
        {
            log($"Fullscreen boost skipped because anti-cheat process '{antiCheat}' is running.");
            return;
        }
        if (raisePriority(processId) is not { } previous) return;
        _previousPriority = previous;
        _boosted = true;
        applyProfile();
        stateChanged(true);
    }

    internal void Release()
    {
        int processId = _handledProcessId;
        _handledProcessId = 0;
        if (!_boosted) return;
        _boosted = false;
        // Anti-cheat can start after the boost. From then on the game process must be left alone.
        if (runningAntiCheat() == null) restorePriority(processId, _previousPriority);
        revertProfile();
        stateChanged(false);
    }
}
