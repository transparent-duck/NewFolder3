using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt30Encounter : EncounterModule
{
    private static readonly AOEShapeCone Reach = new(30, 110.Degrees());
    private static readonly AOEShapeRect Grip = new(60, 15);
    private readonly EncounterChaseSequence _chase = new(197, 44918, 44919, 44919, 4, 3.5f, .6, 8);
    // 11/27 PT30 ARR (12.47.35 and 13.38.58): the second 39876 batch
    // arrived 4.212–4.264 s after timeline 7750, at most 0.166 rad from spawn.
    private const double MovingPulseEarliest = 4.21, MovingPulseLatest = 4.27;
    private const float MovingPulseSweep = .17f;
    private readonly record struct Ring(EncounterMovingCircle Orbit, bool Moving);
    private readonly Dictionary<ulong, Ring> _voids = [];
    private DateTime _waveStarted;
    private EncounterHazard? _followup;
    public Pt30Encounter() : this(new ArenaBoundsCustom([new DonutV(new(-300, -300), 14, 19, 128),
        new Polygon(new(-283.51849f, -300), 7.5f, 64), new Polygon(new(-316.48102f, -300), 7.5f, 64),
        new Rectangle(new(-300, -281.5f), 5, 9.5f), new Rectangle(new(-300, -318.5f), 5, 9.5f)], AdjustForHitboxInwards: true)) { }
    private Pt30Encounter(ArenaBoundsCustom arena) : base(arena.Center, arena) { }

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        _chase.CastStarted(context, cast);
        var inner = cast.Action switch { 39642 => 9, 39643 => 14, 39674 => 19, 39743 => 24, _ => 0 };
        if (inner != 0) cast.BindImpact(new SDDonut(cast.Location, inner, inner + 5));
        if (cast.Action is 40551 or 44927)
        {
            cast.BindImpact(Grip.Distance(cast.Location, cast.Rotation));
            var sign = cast.Action == 40551 ? 1 : -1;
            var facing = cast.Rotation + (sign * 70).Degrees();
            var origin = EncounterChaseSequence.Position(context.Boss!).Quantized();
            _followup = new(Reach.Distance(origin, facing), cast.Finish.AddSeconds(7.5),
                EncounterHazardKind.Impact, cast.Caster, true) { ActionId = cast.Action == 40551 ? 40552u : 40553u };
        }
        if (cast.Action is 40552 or 40553)
        {
            _followup = null;
            cast.BindImpact(Reach.Distance(cast.Location, cast.Rotation));
        }
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime at)
    {
        _chase.Observe(context, signal, at);
        if (signal is MechanicEventPlayActionTimeline timeline && context.Actor(timeline.SourceId) is { OID: 0x460A } actor)
        {
            if (timeline.TimelineId == 0x1E46)
            {
                if (_voids.Count == 0) _waveStarted = at;
                _voids[timeline.SourceId] = new(new(timeline.SourceId, EncounterChaseSequence.Position(actor), Center, 4, 0, at), false);
            }
            if (timeline.TimelineId == 0x1E3C) _voids.Remove(timeline.SourceId);
        }
        if (signal is EncounterActorRemoved removed) _voids.Remove(removed.ActorId);
        if (signal is EncounterCastCancelled { ActionId: 40551 or 44927 or 40552 or 40553 }) _followup = null;
    }

    protected override void FrameEnded(EncounterContext world)
    {
        foreach (var (id, ring) in _voids)
        {
            if (world.Actor(id) is not { } actor) continue;
            var previous = ring.Orbit;
            var position = EncounterChaseSequence.Position(actor);
            if (position == previous.Position) continue;
            var dt = (world.Frame.Now - previous.ObservedAt).TotalSeconds;
            if (dt <= 0) continue;
            var before = previous.Position - Center;
            var after = position - Center;
            var delta = Math.Atan2(before.Z * after.X - before.X * after.Z, before.Dot(after));
            var facing = actor.Rotation.Radians().ToDirection();
            var tangent = after.Z * facing.X - after.X * facing.Z;
            if (!ring.Moving && MathF.Abs(tangent) <= MathF.Abs(after.Dot(facing)))
            {
                // Before the orbit starts, radial placement updates do not
                // supply a direction or a useful velocity sample.
                _voids[id] = new(previous with { Position = position, ObservedAt = world.Frame.Now }, false);
                continue;
            }
            // The timeline starts before the balls turn. The first changed
            // position must not divide its angular step by that idle time.
            // Median active angular speed by orbit radius (12.5, 20.5, 28.5 m)
            // from consecutive moving samples in the same two recordings.
            var initialSpeed = after.Length() switch { < 16.5f => .165f, < 24.5f => .163f, _ => .164f };
            var speed = ring.Moving ? (float)(delta / dt) : MathF.CopySign(initialSpeed, tangent);
            _voids[id] = new(previous with { Position = position, ObservedAt = world.Frame.Now, AngularVelocity = speed }, true);
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var zones = new List<EncounterHazard>();
        foreach (var cast in Casts)
            if (cast.Impact is { } hazard) zones.Add(hazard);
        if (_followup is { } next) zones.Add(next);
        AddPendingPulse(zones, context.Frame.Now);
        return _chase.Capture(context, Snapshot(context, zones.ToArray()) with { MovingObstacles = _voids.Values.Select(ring => ring.Orbit).ToArray() });
    }

    private void AddPendingPulse(List<EncounterHazard> zones, DateTime now)
    {
        if (_voids.Count == 0) return;
        var earliest = _waveStarted.AddSeconds(MovingPulseEarliest);
        var latest = _waveStarted.AddSeconds(MovingPulseLatest);
        if (latest < now) return;
        var (sin, cos) = MathF.SinCos(MovingPulseSweep);
        foreach (var (id, ring) in _voids)
        {
            if (ring.Moving) continue;
            // The pending facing is radial. Both directions are possible until movement.
            var offset = ring.Orbit.Position - Center;
            var start = Center + new WDir(offset.X * cos - offset.Z * sin, offset.Z * cos + offset.X * sin);
            zones.Add(new(new SDArcCapsule(start, Center, (2 * MovingPulseSweep).Radians(), ring.Orbit.Radius),
                earliest, EncounterHazardKind.Persistent, id, true) { ActionId = 39876, ExpiresAt = latest });
        }
    }
}
