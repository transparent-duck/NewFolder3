using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt20Encounter() : EncounterModule(new(-300, -300),
    new ArenaBoundsCustom([new Polygon(new(-300, -300), 14.709f, 72)]))
{
    private static readonly Angle[] RootDirections = [Angle.AnglesCardinals[1], Angle.AnglesIntercardinals[1]];
    private readonly List<EncounterHazard> _bursts = [];
    private readonly List<EncounterHazard> _stars = [];
    private ShapeDistance[] _growing = [];
    private ShapeDistance? _smallPockets;
    private DateTime _nextBurst, _baitAt;
    private WPos? _root;
    private int _pulses;

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        if (cast.Action is >= 43456 and <= 43459)
        {
            // Each helper confirms one of the four status-announced positions.
            // Replace that forecast with the observed origin and finish time.
            var origin = cast.Location;
            var shape = new SDCircle(origin, 11);
            _bursts.RemoveAll(h => h.Shape is SDCircle old && (old.Center - origin).LengthSq() <= EncounterGeometry.SegmentSpacing * EncounterGeometry.SegmentSpacing);
            cast.BindImpact(shape);
        }
        if (cast.Action == 43455) cast.BindKnockback(context.Player!, 10, DisplacementKind.AwayFromOrigin, originFollowsCaster: true);
        if (cast.Action is 43461 or 43464) cast.BindImpact(new SDCircle(cast.Location, 6));
        if (cast.Action != 43461) return;
        _baitAt = default;
        _root ??= cast.Location;
        foreach (var direction in RootDirections)
            _stars.Add(new(new SDCross(cast.Location, direction, 30, 3), cast.Finish.AddSeconds(4.4),
                EncounterHazardKind.Persistent, cast.Caster, true) { ActionId = 43462 });
        _smallPockets = SmallSafeRegions.Build(Bounds, Center, _stars.Select(h => h.Shape).ToArray());
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        switch (signal)
        {
            case MechanicEventIcon { IconId: 23 } mark when mark.SourceId == context.Frame.LocalPlayerId:
                _baitAt = time.AddSeconds(5.2);
                break;
            case EncounterStatusChanged { Present: true, Status.Id: 2056 } gain:
                WPos location = gain.Status.Extra switch
                {
                    0x395 => new(-293.65f, -306.365f), 0x396 => new(-306.365f, -306.365f),
                    0x397 => new(-293.365f, -293.365f), 0x398 => new(-306.365f, -293.365f), _ => default
                };
                if (location == default) break;
                if (_bursts.Count == 0) _nextBurst = time.AddSeconds(14.7);
                _bursts.Add(new(new SDCircle(location, 11), _nextBurst, EncounterHazardKind.Impact, gain.ActorId, true));
                _nextBurst = _nextBurst.AddSeconds(1.3);
                break;
            case EncounterStatusChanged { Present: true, Status.Id: 1909 } gain when context.Actor(gain.ActorId) is { } actor:
                var origin = _root ?? EncounterChaseSequence.Position(actor).Quantized();
                _growing = RootDirections.Select(d => (ShapeDistance)new SDCross(origin, d, 3 + 3 * gain.Status.Extra, 3)).ToArray();
                break;
            case MechanicEventActionEffect { ActionType: 1, ActionId: 43462 } when ++_pulses == 30:
                _stars.Clear();
                _growing = [];
                _smallPockets = null;
                _root = null;
                _pulses = 0;
                break;
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = base.Capture(context);
        var hazards = new List<EncounterHazard>(basic.Hazards);
        hazards.AddRange(_bursts);
        hazards.AddRange(_stars);
        if (_smallPockets != null && _stars[0].Activation > context.Frame.Now)
            hazards.Add(new(_smallPockets, default, EncounterHazardKind.Persistent));
        foreach (var shape in _growing) hazards.Add(new(shape, default, EncounterHazardKind.Persistent));
        if (_baitAt != default) hazards.Add(new(new SDCircle(Center, 13.5f), _baitAt, EncounterHazardKind.Persistent));
        return basic with { Hazards = hazards.ToArray(), TemporaryObstacles = _growing };
    }
}
