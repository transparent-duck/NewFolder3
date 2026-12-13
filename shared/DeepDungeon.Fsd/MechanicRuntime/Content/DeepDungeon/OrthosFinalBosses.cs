using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class OrthosKaliya() : OrthosEncounter(new(-600, -300), new ArenaBoundsCircle(20))
{
    // The field kills on contact but does not stop magnetism. It is a
    // circular obstacle, independent of the wall that clips knockbacks.
    private static readonly ShapeDistance[] Field = [new SDCircle(new(-600, -300), 5)];
    private ulong _magnetDrone;
    private DateTime _stunAt;
    private EncounterHazard? _cannonPreview;
    private EncounterHazard? _ringPreview;

    // The local tether identifies the drone. A helper can deliver its
    // magnetism effect and own the corresponding animation clock.
    internal override ulong DisplacementForecastActor(MechanicEventActionEffect effect) =>
        effect.ActionId is 31430 or 31431 && _magnetDrone != 0 ? _magnetDrone : effect.CasterId;

    protected override void Observe(EncounterContext world, MechanicFeedEvent signal, DateTime at)
    {
        if (signal is MechanicEventTether { TetherId: 38 } tether && tether.TargetId == world.Frame.LocalPlayerId)
        {
            _magnetDrone = tether.SourceId;
            _stunAt = at.AddSeconds(10);
            // The tether already identifies the upcoming ring and volley.
            // Use the first observed time for each until its own cast arrives.
            _cannonPreview = new(new SDCross(Center, default, 20, 2.5f), _stunAt.AddSeconds(4), EncounterHazardKind.Impact, 0, true)
                { ActionId = 31432 };
            _ringPreview = new(new SDDonut(Center, 8, 30), _stunAt.AddSeconds(4.3), EncounterHazardKind.Impact, 0, true)
                { ActionId = 32930 };
        }
        // The tether ends when stun 2656 starts. Retain the origin until the
        // helper's later action effect has been matched to this forecast.
        if (signal is MechanicEventTetherCancel cancel && cancel.SourceId == _magnetDrone)
            _stunAt = default;
        if (signal is MechanicEventActionEffect { ActionId: 31430 or 31431 } effect &&
            effect.Displaces(world.Frame.LocalPlayerId))
        {
            _magnetDrone = 0;
            _stunAt = default;
        }
    }

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 31427: case 31429: Predict(31427, cast.Caster, new SDCircle(Center, 5), cast.Finish.AddSeconds(.7)); break;
            case 32930:
                _ringPreview = null;
                cast.BindImpact(new SDDonut(cast.Location, 8, 30));
                if (_cannonPreview is not { } cannon || cannon.Activation < world.Frame.Now)
                    _cannonPreview = new(new SDCross(Center, default, 20, 2.5f), cast.Finish, EncounterHazardKind.Impact);
                break;
            case 31432:
                // The combined volley crosses the arena. Each weapon drone
                // contributes one forward line extending 41 m past its hitbox.
                if (_ringPreview == null) _cannonPreview = null;
                cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 41 + world.Actor(cast.Caster)!.HitboxRadius, 0, 2.5f));
                break;
            case 32933: case 32934: case 32935:
                cast.BindImpact(new SDCone(cast.Location, 25 + world.Actor(cast.Caster)!.HitboxRadius,
                    cast.Rotation, (cast.Action == 32933 ? 60f : 90f).Degrees())); break;
        }
    }
    internal override EncounterPlanningSnapshot Capture(EncounterContext world)
    {
        var snapshot = base.Capture(world);
        var boss = world.Boss!;
        if (_ringPreview is { } ring && ring.Activation >= world.Frame.Now &&
            _cannonPreview is { } volley && volley.Activation >= world.Frame.Now)
            snapshot = snapshot with { Hazards = [..snapshot.Hazards, ring, volley] };
        else if (_cannonPreview is { } cross && cross.Activation >= world.Frame.Now)
            snapshot = snapshot with { Hazards = [..snapshot.Hazards, cross] };
        bool field = boss.Statuses.Any(s => s.Id == 3420);
        if (field)
            snapshot = snapshot with { StaticObstacles = Field };
        if (!field && boss.TargetId != world.Frame.LocalPlayerId && world.Actor(boss.TargetId) is { } tank)
        {
            var aim = Angle.FromDirection(Feet(tank) - Feet(boss));
            snapshot = snapshot with { Hazards = [..snapshot.Hazards, new(new SDCone(Feet(boss), 11, aim, 45f.Degrees()),
                world.Frame.Now, EncounterHazardKind.Persistent, boss.EntityId) { ActionId = 31421 }] };
        }
        foreach (var cast in Casts)
            if (cast.Action == 31422 && world.Actor(cast.Spell.TargetId == cast.Caster ? boss.TargetId : cast.Spell.TargetId)
                is { } marked && marked.EntityId != world.Frame.LocalPlayerId)
                snapshot = snapshot with { Hazards = [..snapshot.Hazards,
                    new(new SDCone(Feet(boss), 12, Angle.FromDirection(Feet(marked) - Feet(boss)), 45f.Degrees()),
                        cast.Finish, EncounterHazardKind.Impact, boss.EntityId) { ActionId = 31422 }] };
        if (_stunAt < world.Frame.Now || world.Actor(_magnetDrone) is not { } drone) return snapshot;
        var target = world.Player!;
        uint droneCharge = Array.Find(drone.Statuses, s => s.Id is 3416 or 3417)?.Id ?? 0;
        uint playerCharge = Array.Find(target.Statuses, s => s.Id is 3418 or 3419)?.Id ?? 0;
        if (droneCharge == 0 || playerCharge == 0) return snapshot;
        bool repel = droneCharge + 2 == playerCharge;
        var kind = repel ? DisplacementKind.AwayFromOrigin : DisplacementKind.TowardsOrigin;
        uint action = repel ? 31431u : 31430u;
        // The launch is fixed by the three-second stun, 32 frames before
        // the effect. Knockback 66 and Attract 78 both travel 10 m at 20 m/s.
        var timeline = KnockbackMotionData.GetTimelineKey(action, 0x233C);
        var delay = KnockbackMotionData.ApplicationDelay(timeline);
        var timing = new KnockbackMotionTiming(delay ?? double.PositiveInfinity, .5, action, repel ? 66u : 78u,
            TimelineKey: timeline) { EffectDelay = 32d / 30, InputLockDuration = 3 };
        var source = new DisplacementSource(Feet(drone), 10, _stunAt, null, default, kind, 0, [], drone.EntityId, true, action, false);
        return snapshot with { Knockbacks = [new(source, false, true, target.HitboxRadius, 0)
            { Timing = timing, UnsafeLanding = new SDCircle(Center, 5.5f) }] };
    }
}

internal sealed class OrthosAdministrator() : OrthosEncounter(new(-300, -300), new ArenaBoundsSquare(20))
{
    private static ShapeDistance Laser(uint action, WPos origin, Angle facing) => action switch
    {
        31451 or 32832 => new SDCone(origin, 50, facing, 60f.Degrees()),
        31453 => new SDDonut(origin, 8, 40),
        _ => new SDRect(origin, facing, 40, 0, 2.5f)
    };
    protected override void Observe(EncounterContext world, MechanicFeedEvent signal, DateTime at)
    {
        if (signal is not MechanicEventIcon { IconId: >= 390 and <= 392 } icon || world.Actor(icon.SourceId) is not { } actor) return;
        uint action = actor.OID switch { 0x3D24 => 31451, 0x3D25 => 31452, 0x3D26 => 31453, _ => 0 };
        if (action != 0) Predict(action, actor.EntityId, Laser(action, Feet(actor), Facing(actor)), at.AddSeconds(7 + 3.5 * (icon.IconId - 390)));
    }

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 31451: case 31452: case 31453: case 32832: case 32833:
                BindPreviewedImpact(cast, Laser(cast.Action, cast.Location, cast.Rotation)); break;
            case 31447: cast.BindImpact(new SDDonut(cast.Origin, 5, 60)); break;
            case 31448: cast.BindImpact(new SDCross(cast.Origin, cast.Rotation, 60, 5)); break;
            case 31461: cast.BindImpact(new SDCircle(cast.Location, 6)); break;
        }
    }
}

internal sealed class OrthosExcalibur() : OrthosEncounter(new(-600, -300), new ArenaBoundsCircle(19.5f))
{
    // At the strike, take one blade of the required element. Overlapping two
    // nominally correct blades is still a double hit near their intersection.
    private sealed class OneBladeRequired(ShapeDistance[] blades) : ShapeDistance
    {
        public override float Distance(in WPos position)
        {
            float first = float.PositiveInfinity, second = float.PositiveInfinity;
            foreach (var blade in blades)
            {
                float distance = blade.Distance(position);
                if (distance < first) { second = first; first = distance; }
                else second = Math.Min(second, distance);
            }
            return Math.Min(-first, second);
        }
        public override bool Contains(in WPos position) => Distance(position) < 0;
    }
    private const float BladeHalfWidth = 2;
    private const float DivideHalfWidth = 4;
    private const int BladeStep = 10;
    private static readonly float MinAxisDot = MathF.Cos((BladeStep * .5f).Degrees().Rad);

    private sealed class Blade(WPos center, WDir axis)
    {
        public readonly WDir Axis = axis;
        public readonly SDRect Outward = new(center, axis, 20, 0, BladeHalfWidth);
        public SDRect Return = new(center, axis, 20, 20, BladeHalfWidth);
        public ulong Source;
        public bool? Fire;
        public uint ReturnAction;
    }

    private readonly List<Blade> _blades = new(15);
    private bool _first = true, _longBlades;
    private bool? _nextFire;
    private DateTime _strike;
    private (bool FireLeft, Angle Facing, DateTime At)? _divide;

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 31333:
                _blades.Clear();
                for (int group = 0; group < (_first ? 1 : 3); ++group)
                    for (int i = 0; i < (_first ? 10 : 5); ++i)
                    {
                        var angle = cast.Rotation + (group * 120 + (_first ? -45 : -20) + i * BladeStep).Degrees();
                        _blades.Add(new(Center, angle.ToDirection()));
                    }
                _first = false;
                _longBlades = false;
                _strike = cast.Finish.AddSeconds(2.5);
                break;
            case 31329: case 31330: _nextFire = cast.Action == 31329; break;
            case 32701: case 31353:
                _longBlades = true;
                _strike = cast.Finish.AddSeconds(3.4);
                if (cast.Action == 32701) cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 40, 0, DivideHalfWidth));
                break;
            case 31334:
                _strike = cast.Finish;
                // Remember the outgoing sword before it turns around. Its actor
                // can then be recognised even before its new facing is sampled.
                if (cast.CasterOid == 0x3CFD && BladeOnAxis((cast.Location - Center).Normalized()) is { } outward)
                    outward.Source = cast.Caster;
                break;
            case 31335: case 31336: case 31337:
                _longBlades = true;
                _strike = cast.Finish;
                BindReturningBlade(cast);
                break;
            case 31349: case 31350: _divide = (cast.Action == 31350, cast.Rotation, cast.Finish.AddSeconds(1.9)); break;
            case 31339: case 31340: case 31341:
                var (inner, outer) = cast.Action switch { 31339 => (2, 7), 31340 => (7, 12), _ => (17, 22) };
                cast.BindImpact(new AOEShapeDonutSector(inner, outer, 90f.Degrees()).Distance(cast.Location, cast.Rotation)); break;
            case 31342: cast.BindImpact(new SDCone(cast.Origin, 80, cast.Rotation, 22.5f.Degrees())); break;
            case 31346:
                Predict(31348, cast.Caster, new SDCross(cast.Location, 45f.Degrees(), 40, 2.5f), cast.Finish.AddSeconds(5.2));
                Predict(31348, cast.Caster, new SDCross(cast.Location, default, 40, 2.5f), cast.Finish.AddSeconds(5.2));
                goto case 31347;
            case 31347: case 31344: cast.BindImpact(new SDCircle(cast.Location, cast.Action == 31344 ? 8 : 6)); break;
            case 31328: cast.BindImpact(new SDDonut(cast.Location, 5, 40)); break;
            case 31327: cast.BindImpact(new SDCircle(cast.Location, 10)); break;
        }
    }

    // Returning blades cross the centre. Their lines are unique modulo 180 degrees.
    // Require a match within half the minimum separation so adjacent slots cannot alias.
    private Blade? BladeOnAxis(WDir direction)
    {
        foreach (var blade in _blades)
            if (MathF.Abs(direction.Dot(blade.Axis)) > MinAxisDot) return blade;
        return null;
    }

    private Blade? BladeFrom(ulong caster)
    {
        foreach (var blade in _blades)
            if (blade.Source == caster) return blade;
        return null;
    }

    private void BindReturningBlade(in EncounterCast cast)
    {
        // Type 8 charges encode the destination. Keep every other prediction while
        // the individual casts arrive, including the requirement to take one blade.
        var blade = BladeFrom(cast.Caster);
        var from = cast.Origin - Center;
        var to = cast.Location - Center;
        var axis = (cast.Location - cast.Origin).Normalized();
        if (from.Dot(axis) < 0 && to.Dot(axis) > 0 && MathF.Abs(from.Cross(axis)) < BladeHalfWidth &&
            BladeOnAxis(axis) is { } observed && (blade == null || blade == observed))
        {
            blade = observed;
            blade.Return = new SDRect(cast.Origin, cast.Location, BladeHalfWidth);
        }
        // The action identifies the element even if a known caster's position is stale.
        if (blade == null) return;
        blade.ReturnAction = cast.Action;
        blade.Fire = cast.Action switch { 31336 => true, 31337 => false, _ => null };
    }

    protected override void FrameEnded(EncounterContext world)
    {
        base.FrameEnded(world);
        if (!_longBlades || _blades.Count == 0) return;
        // The status and actor orientation can settle on different frames.
        foreach (var actor in world.Frame.Actors)
        {
            if (actor.OID != 0x3CFD) continue;
            foreach (var status in actor.Statuses)
            {
                if (status is not { Id: 2552, Extra: 0x219 or 0x21A }) continue;
                var blade = BladeFrom(actor.EntityId) ?? BladeOnAxis(Facing(actor).ToDirection());
                if (blade is { ReturnAction: 0 }) blade.Fire = status.Extra == 0x219;
            }
        }
    }

    protected override void Observe(EncounterContext world, MechanicFeedEvent signal, DateTime at)
    {
        if (signal is not MechanicEventActionEffect effect) return;
        switch (effect.ActionId)
        {
            case 31334: _strike = default; break;
            case 31335: case 31336: case 31337: _strike = default; _blades.Clear(); break;
            case 31331: case 31332: _nextFire = null; break;
            case 31351: _divide = null; break;
        }
    }
    internal override EncounterPlanningSnapshot Capture(EncounterContext world)
    {
        var snapshot = base.Capture(world);
        bool fire = world.Player!.Statuses.Any(s => s.Id == 3410), ice = world.Player.Statuses.Any(s => s.Id == 3411);
        var zones = new List<EncounterHazard>(snapshot.Hazards);
        if (_divide is { } divide && divide.At >= world.Frame.Now)
        {
            // The central lane and the elemental halves have separate snapshots.
            // At the elemental hit the player must already be beyond the safe edge.
            var left = divide.Facing.ToDirection().OrthoL();
            var safe = divide.FireLeft == fire ? -left : left;
            ShapeDistance forbidden = fire != ice
                ? new SDHalfPlane(Center + DivideHalfWidth * safe, safe)
                : new SDRect(Center, divide.Facing, 20, 20, DivideHalfWidth);
            zones.Add(new(forbidden, divide.At, EncounterHazardKind.Impact) { ActionId = 31351 });
        }
        if (_strike >= world.Frame.Now)
        {
            bool change = _nextFire == true && fire || _nextFire == false && ice;
            List<ShapeDistance> matching = [];
            foreach (var blade in _blades)
            {
                var shape = _longBlades ? blade.Return : blade.Outward;
                if (change && blade.Fire.HasValue && blade.Fire != _nextFire) matching.Add(shape);
                else zones.Add(new(shape, _strike, EncounterHazardKind.Impact)
                    { ActionId = _longBlades ? blade.ReturnAction : 31334u });
            }
            if (matching.Count > 0)
                zones.Add(new(new OneBladeRequired(matching.ToArray()), _strike, EncounterHazardKind.Impact));
        }
        return snapshot with { Hazards = zones.ToArray() };
    }
}
