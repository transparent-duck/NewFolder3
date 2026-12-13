using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt70Encounter() : EncounterModule(new(-300, -300),
    new ArenaBoundsCustom([new Polygon(new(-300, -300), 10.0015f, 72)]))
{
    private static readonly AOEShapeDonut Halo = new(3, 20);
    private static readonly AOEShapeCone Swipe = new(40, 45.Degrees());
    private static readonly AOEShapeDonutSector Eye = new(5, 10, 45.Degrees());
    private static readonly AOEShapeRect Glower = new(5, 5);
    private readonly Dictionary<ulong, EncounterHazard> _rings = [];
    private readonly Queue<EncounterHazard> _swipes = [];
    private const double SwipeInterval = 2.05;
    private DateTime _nextRing, _nextSwipe;

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 43418 or 43423: _nextRing = cast.Finish.AddSeconds(6.7); break;
            case 43406 or 43411: _nextRing = cast.Finish.AddSeconds(8.4); break;
            case >= 43407 and <= 43410 or >= 43412 and <= 43415: cast.BindImpact(Glower.Distance(cast.Location, cast.Rotation)); break;
            case >= 43419 and <= 43422 or >= 43424 and <= 43427: cast.BindImpact(Eye.Distance(cast.Location, cast.Rotation)); break;
            case 43429: cast.BindImpact(new SDCircle(cast.Location, 8)); break;
            case 43431: cast.BindKnockback(context.Player!, 7, DisplacementKind.AwayFromOrigin); break;
            case 43417:
                _rings.Remove(cast.Caster);
                cast.BindImpact(Halo.Distance(cast.Location, default));
                break;
            case 43437:
                if (_swipes.Count == 0) _nextSwipe = cast.Finish.AddSeconds(8.2);
                _swipes.Enqueue(new(Swipe.Distance(cast.Location, cast.Rotation), _nextSwipe,
                    EncounterHazardKind.Impact, cast.Caster, true));
                _nextSwipe = _nextSwipe.AddSeconds(SwipeInterval);
                break;
        }
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        if (signal is EncounterActorSpawned { Actor.OID: 0x484D } spawn && _nextRing != default)
        {
            var actor = spawn.Actor;
            if (!Casts.Any(c => c.Caster == actor.EntityId && c.Action == 43417))
            {
                var pos = new WPos(actor.Position.X, actor.Position.Z).Quantized();
                _rings[actor.EntityId] = new(Halo.Distance(pos, default), _nextRing, EncounterHazardKind.Impact, actor.EntityId, true) { ActionId = 43417 };
            }
            _nextRing = _nextRing.AddSeconds(2.5);
        }
        if (signal is EncounterActorRemoved removed) _rings.Remove(removed.ActorId);
        if (signal is MechanicEventActionEffect { ActionType: 1, ActionId: >= 43433 and <= 43436 })
        {
            _swipes.TryDequeue(out _);
            _nextSwipe = time.AddSeconds(SwipeInterval);
            for (int i = 0, count = _swipes.Count; i < count; ++i)
            {
                _swipes.Enqueue(_swipes.Dequeue() with { Activation = _nextSwipe });
                _nextSwipe = _nextSwipe.AddSeconds(SwipeInterval);
            }
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = base.Capture(context);
        var hazards = new List<EncounterHazard>(basic.Hazards);
        hazards.AddRange(_rings.Values);
        hazards.AddRange(_swipes.Take(2));
        return basic with { Hazards = hazards.ToArray() };
    }
}
