using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using Gameplay.Dalamud.Navigation;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Coord;

internal static class DeepDungeonNavigation
{
    internal static NavigationRegionGoal CreateAttackRegion() => AttackRegionGoal.Create(
        (map, seed) => CombatPositionNavigation.BitmapGroundPoint(map, seed),
        (stand, target, range, clearance) => CombatPositionNavigation.CheckAttack(stand, target, range, margin: clearance).AvailableResult,
        (stand, target, range, clearance) => CombatPositionNavigation.WithinAttackRange(stand, target, range,
            CombatPositionNavigation.CurrentYOffset, clearance));

    internal static NavigationReceipt NavigateToAttack(this NavigationSurface surface, ulong id, Vector3 target, Vector3 player, float range)
    {
        var ranges = DeepDungeon.Fsd.Core.CombatChaseRanges.ForAction(range);
        // In a threatened room, stop at the first legal line instead of
        // spending the escape margin approaching a preferred shorter range.
        float approach = surface.Escape == null ? ranges.Approach : ranges.Hold;
        return surface.StayInRegion(surface.AttackRegion!, id, target, player, approach, ranges.Hold,
            CombatPositionNavigation.CurrentYOffset);
    }

}
