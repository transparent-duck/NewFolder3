using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public static partial class EncounterCatalog
{
    public static ReadOnlySpan<uint> Bosses(ushort territory)
    {
        var bosses = DeepBosses(territory);
#if !FSD_DEEP_DUNGEON_ONLY
        if (bosses.IsEmpty) bosses = ExtendedBosses(territory);
#endif
        return bosses;
    }

    public static bool Supports(ushort territory, uint oid) => Bosses(territory).Contains(oid);

    internal static EncounterModule Create(uint oid) => CreateDeep(oid)
#if !FSD_DEEP_DUNGEON_ONLY
        ?? CreateExtended(oid)
#endif
        ?? throw new ArgumentOutOfRangeException(nameof(oid));
}

internal class CastEncounter(WPos center, ArenaBounds arena, Dictionary<uint, AOEShape> shapes)
    : EncounterModule(center, arena)
{
    internal static CastEncounter Custom(ArenaBoundsCustom arena, Dictionary<uint, AOEShape> shapes) =>
        new(arena.Center, arena, shapes);

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        if (shapes.TryGetValue(cast.Action, out var shape)) cast.BindImpact(shape.Distance(cast.Location, cast.Rotation));
    }
}
