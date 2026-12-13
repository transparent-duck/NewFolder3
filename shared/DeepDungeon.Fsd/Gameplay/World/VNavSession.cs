namespace Gameplay.Dalamud.World;

public static class VNavSession
{
    private static bool issued;
    private static object? owner;
    internal static bool NavigationOwnsMovement => owner != null;
    internal static void RecordDispatch(bool success) => issued |= success;
    public static void ClaimNavigation(object executor)
    {
        if (issued && (owner != executor || VNav.Path.IsRunning())) VNav.Path.Stop();
        owner = executor;
    }
    public static void ReleaseNavigation(object executor)
    {
        if (owner == executor) owner = null;
    }
}
