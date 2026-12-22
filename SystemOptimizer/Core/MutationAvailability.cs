namespace SystemOptimizer.Core;

public static class MutationAvailability
{
    public const string Message = "This operation is currently locked by runtime policy.";

    public static bool IsUnlocked { get; set; } = true;

    public static void RequireMigrated()
    {
        if (!IsUnlocked)
            throw new NotSupportedException(Message);
    }
}
