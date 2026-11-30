using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt90Encounter() : CastEncounter(new(-300, -300), new ArenaBoundsSquare(20, 45.Degrees()), new()
{
    [44250] = new AOEShapeCone(30, 135.Degrees()), [44251] = new AOEShapeCone(30, 135.Degrees()),
    [44262] = new AOEShapeCone(35, 45.Degrees()), [44257] = new AOEShapeRect(50, 5),
    [43796] = new AOEShapeRect(50, 5), [44268] = new AOEShapeCircle(6)
})
{
    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        base.CastStarted(context, cast);
        if (cast.Action == 44266)
        {
            cast.BindKnockback(context.Player!, 30, DisplacementKind.DirForward);
            // Keep the one-metre landing clearance used by this arena.
            cast.Displacement = cast.Displacement!.Value with { UnsafeLanding =
                new SDInvertedRect(Center, 45.Degrees(), 19, 19, 19) };
        }
    }
}
