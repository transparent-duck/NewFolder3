using System.Numerics;

namespace PreEcho;

/// <summary>Attack range must hold at both supported action origins.</summary>
public static class AttackRegionGoal
{
    public static NavigationRegionGoal Create(Func<INavigationGrid, Vector3, Vector3?> ground,
        Func<Vector3, Vector3, float, float, bool?> checkAttack,
        Func<Vector3, Vector3, float, float, bool> withinRange) =>
        new(ground, checkAttack, HorizontalRadiusSquared, withinRange) { TrackMovingTarget = true };

    private static float HorizontalRadiusSquared(Vector3 player, Vector3 target, float range)
    {
        var dy = player.Y - target.Y;
        return range * range - Math.Max(dy * dy, (dy - 7) * (dy - 7));
    }
}
