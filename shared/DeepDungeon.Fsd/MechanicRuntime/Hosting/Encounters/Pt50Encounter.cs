using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt50Encounter : EncounterModule
{
    private static readonly WPos WindCenter = new(-300, -300);
    private static readonly ArenaBounds WindArena = new ArenaBoundsCustom([new Polygon(WindCenter, 15, 72)]);
    private static readonly ArenaBounds WindHole = new ArenaBoundsCustom([new Polygon(WindCenter, 15, 72)], [new Polygon(WindCenter.Quantized(), 3, 64)]);
    private readonly EncounterChaseSequence _chase = new(640, 43534, 43535, 43536, 5, 5, 2.1, 4);
    private Pt50Residence _contact = new();
    private PolygonRegion? _sand;
    private EncounterHazard? _windRing;
    public Pt50Encounter() : this(Pt50Terrain.Arena()) { }
    private Pt50Encounter(ArenaBoundsCustom arena) : base(arena.Center, arena) { }

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        _chase.CastStarted(context, cast);
        switch (cast.Action)
        {
            case 43531:
                _sand = Pt50Terrain.Sand(Center);
                _contact = new();
                break;
            case 43532: cast.BindImpact(new SDCircle(cast.Location, 5)); break;
            case 43537:
                _windRing = new(new SDDonut(WindCenter, 15, 20), cast.Finish.AddSeconds(.8), EncounterHazardKind.Impact, cast.Caster, true);
                break;
            case 43538:
                cast.BindKnockback(context.Player!, 20, DisplacementKind.AwayFromOrigin);
                cast.Displacement = cast.Displacement!.Value with { PathDependentImmunityStatus = 4625 };
                break;
        }
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        _chase.Observe(context, signal, time);
        if (signal is MechanicEventMapEffect { Index: 1, State: 0x00100004 or 0x00020001 } map)
        {
            Center = WindCenter;
            Bounds = map.State == 0x00100004 ? WindArena : WindHole;
            _windRing = null;
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = _chase.Capture(context, base.Capture(context));
        if (_windRing is { } ring) basic = basic with { Hazards = [..basic.Hazards, ring] };
        if (_sand == null) return basic;
        DateTime expiry = default;
        bool immune = false;
        foreach (var status in context.Player!.Statuses)
        {
            if (status.Id == 567) expiry = context.Frame.Now.AddSeconds(Math.Abs(status.RemainingSeconds));
            if (status.Id == 4625) immune = true;
        }
        DateTime? windAt = null;
        foreach (var cast in Casts)
            if (cast.Action == 43538) windAt = cast.Finish;
        var rule = _contact.Observe(_sand, EncounterChaseSequence.Position(context.Player), context.Frame.Now, expiry, immune, windAt);
        return basic with { Residence = rule };
    }
}
