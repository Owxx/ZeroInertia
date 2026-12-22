using SystemOptimizer.Core;

namespace SystemOptimizer.ViewModels;

/// <summary>Implemented by pages whose buttons must follow the app-wide operation gate.</summary>
internal interface IOperationGateAware
{
    void OnOperationGateChanged();
}

/// <summary>
/// Reads the current state of every tweak in the background. TweakRegistry's list is rebuilt while this runs,
/// so pages must not read it until IsLoading is false.
/// </summary>
internal static class TweakLoader
{
    private static volatile bool _isLoading;

    public static bool IsLoading => _isLoading;

    public static async Task LoadAsync()
    {
        _isLoading = true;
        using var gate = OperationGate.TryEnter("Checking current settings");
        try
        {
            await Task.Run(TweakRegistry.Initialize);
        }
        finally
        {
            _isLoading = false;
        }
    }
}