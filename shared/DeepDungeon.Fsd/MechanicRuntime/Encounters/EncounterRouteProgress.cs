using System.Numerics;

namespace MasterPlayer.MechanicRuntime;

// Shared, native-free timing rule for a physical waypoint follower. A distance
// tolerance may complete a late segment, but cannot start the next one early.
public static class EncounterRouteProgress
{
    public static bool CanAdvance(Vector2 position, EncounterRoutePoint from, EncounterRoutePoint to,
        double elapsed, float arrival, float maxDeviation)
    {
        if (elapsed < to.Seconds) return false;
        if (to.GameDriven) return true;
        var delta = to.Position - from.Position;
        var lengthSquared = delta.LengthSquared();
        if (lengthSquared < 1e-6f) return true;
        var along = Vector2.Dot(position - from.Position, delta) / lengthSquared;
        var lateral = Vector2.Distance(position, from.Position + delta * along);
        return Vector2.Distance(position, to.Position) <= arrival || along >= 1 && lateral <= maxDeviation;
    }
}
