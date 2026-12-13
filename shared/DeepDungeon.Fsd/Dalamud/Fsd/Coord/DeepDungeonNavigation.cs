using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using Gameplay.Dalamud.Navigation;
using MasterPlayer.MechanicRuntime;

namespace DeepDungeon.Fsd.Dalamud.Coord;

internal static class DeepDungeonNavigation
{
    internal static NavigationRegionGoal CreateAttackRegion() => AttackRegionGoal.Create(
        (map, seed) => CombatPositionNavigation.BitmapGroundPoint(map, seed),
        (stand, target, range, clearance) => CombatPositionNavigation.CheckAttack(stand, target, range, margin: clearance).AvailableResult,
        (stand, target, range, clearance) => CombatPositionNavigation.WithinAttackRange(stand, target, range,
            CombatPositionNavigation.CurrentYOffset, clearance));

    internal static NavigationState NavigateToAttack(this NavigationSurface surface, ulong id, Vector3 target, Vector3 player, float range)
    {
        var ranges = DeepDungeon.Fsd.Core.CombatChaseRanges.ForAction(range);
        return surface.StayInRegion(surface.AttackRegion!, id, target, player, ranges.Approach, ranges.Hold,
            CombatPositionNavigation.CurrentYOffset);
    }

}
