namespace DeepDungeon.Fsd.Runtime;

public static class DeepDungeonFloorPresentation
{
    public static float? AutomaticYOffset(in DeepDungeonStateSnapshot state) => state switch
    {
        { IsValid: false } or { IsTransitioning: true } => null,
        { IsInDeepDungeonTerritory: false } => 0f,
        { IsInDuty: true, FloorKind: DeepDungeonFloorKind.Mob } => -7f,
        { IsInDuty: true, FloorKind: DeepDungeonFloorKind.Boss or DeepDungeonFloorKind.Result } => 0f,
        _ => null
    };
}
