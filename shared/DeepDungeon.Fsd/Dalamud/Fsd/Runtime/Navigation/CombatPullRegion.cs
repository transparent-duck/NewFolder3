using System.Numerics;
using DeepDungeon.Fsd.Core;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Navigation;

/// <summary>When a stationary enemy has no attack region, move the fight.
/// A pursuing enemy stops short of the player. Check the pair of ground
/// positions, not just the destination of the player.</summary>
internal sealed class CombatPullRegion
{
    // Observed initial stop after pursuing a stationary player, measured
    // edge to edge. The current gap may still include the entire chase.
    private const float PursuitStopGap = 2f;
    // The goal is reset on navigation handoff. Keep only the search evidence
    // and the two extra inputs to the predicted stopping geometry.
    internal readonly record struct Miss(NavigationRegionExhaustion Area, float Hold, float Separation)
    {
        internal bool AppliesTo(INavigationGrid map, Vector3 player, Vector3 enemy, float offset,
            float range, float playerRadius, float enemyRadius) =>
            Hold == CombatChaseRanges.ForAction(range).Hold &&
            Separation == playerRadius + enemyRadius + PursuitStopGap &&
            Area.AppliesTo(map, player, enemy, offset);
    }

    internal Miss Exhausted(NavigationRegionExhaustion area) => new(area, _holdRange, Separation);

    private readonly INavigationGrid _terrain;
    private readonly float _holdRange;
    private readonly float _offset;
    internal Vector3 Origin { get; }
    internal float Separation { get; }
    internal float SearchRadius { get; }
    internal NavigationRegionGoal Goal { get; }

    internal CombatPullRegion(INavigationGrid terrain, Vector3 enemy, float playerRadius, float enemyRadius,
        float range, float offset)
    {
        _terrain = terrain;
        _holdRange = CombatChaseRanges.ForAction(range).Hold;
        _offset = offset;
        Origin = enemy;
        Separation = playerRadius + enemyRadius + PursuitStopGap;
        SearchRadius = new Vector2(terrain.Width, terrain.Height).Length() *
            Vector3.Distance(terrain.GridToWorld(0, 0), terrain.GridToWorld(1, 0));
        Goal = new((map, seed) => CombatPositionNavigation.BitmapGroundPoint(map, seed),
            (stand, _, _, margin) => CanPullTo(stand, margin));
    }

    internal bool AppliesTo(INavigationGrid? terrain, float range, float offset, float playerRadius, float enemyRadius) =>
        Separation == playerRadius + enemyRadius + PursuitStopGap &&
        ReferenceEquals(terrain?.Topology, _terrain.Topology) &&
        CombatChaseRanges.ForAction(range).Hold == _holdRange && offset == _offset;

    private bool? CanPullTo(Vector3 stand, float margin)
    {
        var inward = new Vector2(Origin.X - stand.X, Origin.Z - stand.Z);
        float distance = inward.Length();
        if (distance <= Separation + NavigationRange.MovementTolerance) return false;
        var delta = inward * (Separation / distance);
        var seed = stand + new Vector3(delta.X, 0, delta.Y);
        if (!_terrain.CanTraverse(stand, seed)) return false;
        if (CombatPositionNavigation.BitmapGroundPoint(_terrain, seed) is not { } ground) return null;
        return CombatPositionNavigation.CheckAttack(stand, ground, _holdRange, _offset, margin, margin).AvailableResult;
    }
}
