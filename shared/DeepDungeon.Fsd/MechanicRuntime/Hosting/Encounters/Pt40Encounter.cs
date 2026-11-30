using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt40Encounter() : CastEncounter(new(-600, -300),
    new ArenaBoundsCustom([new Polygon(new(-600, -300), 16.777f, 64)]), new()
    {
        [42129] = new AOEShapeCircle(20), [45169] = new AOEShapeCircle(13), [45170] = new AOEShapeDonut(8, 60),
        [42131] = new AOEShapeCircle(5), [44047] = new AOEShapeCircle(5)
    })
{
    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        base.CastStarted(context, cast);
        if (cast.Action == 42128) cast.BindKnockback(context.Player!, 21, DisplacementKind.AwayFromOrigin, originFollowsCaster: true);
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context) =>
        base.Capture(context) with { Hints = PrioritizeAdd(context, 0x460C) };
}
