using PreEcho.Geometry;

namespace PreEcho;

internal sealed class OrthosTwintania() : OrthosEncounter(new(-600, -300), new ArenaBoundsCircle(20))
{
    private DateTime _lockAt, _moveUntil;
    private bool _sampled, _preparingDive;
    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        if (cast.Action is 31468 or 31471)
        {
            _lockAt = cast.Finish.AddSeconds(-.25);
            _moveUntil = cast.Finish.AddSeconds(.4);
            _sampled = false;
        }
        if (cast.Action == 31471) BindPreviewedImpact(cast, new SDRect(cast.Origin, cast.Rotation, 50, 0, 7.5f));
        if (cast.Action is 31463 or 31466) cast.BindImpact(new SDCircle(cast.Location, 5));
        if (cast.Action == 31467)
        {
            cast.BindKnockback(world.LocalPlayer, 15, DisplacementKind.AwayFromOrigin);
            var turbine = cast.Displacement!.Value;
            cast.Displacement = turbine with { Source = turbine.Source with { IgnoreImmunes = true } };
        }
    }

    protected override void Observe(EncounterContext world, EncounterEvent signal, DateTime at)
    {
        if (signal is ActorCue { Category: EncounterControlCategory.PlayActionTimeline } timeline && world.Boss is { } boss && timeline.SourceId == boss.EntityId)
        {
            if (timeline.Code == 0x1E3A) _preparingDive = true;
            if (_preparingDive && timeline.Code == 0x1E43)
            {
                _preparingDive = false;
                Predict(31471, boss.EntityId, new SDRect(Feet(boss), Facing(boss), 50, 0, 7.5f), at.AddSeconds(6.9));
            }
        }
    }

    protected override void FrameEnded(EncounterContext world)
    {
        base.FrameEnded(world);
        if (_sampled || world.Frame.Now < _lockAt || world.Frame.Now > _moveUntil) return;
        _sampled = true;
        foreach (var slot in world.Frame.Party)
            if (world.Actor(slot) is { IsDead: false } player)
                Predict(31470, player.EntityId, new SDCircle(Feet(player), 1.5f), _moveUntil);
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext world)
    {
        var snapshot = base.Capture(world);
        var obstacles = new List<ShapeDistance>();
        foreach (ref readonly var actor in world.Frame.Actors)
            if (actor.EventState != 7 && actor.OID is 0x1E8910 or 0x3D1E)
                obstacles.Add(new SDCircle(Feet(actor), actor.OID == 0x3D1E ? 5 : 1.5f));
        var move = _moveUntil >= world.Frame.Now && world.Frame.Now >= _lockAt.AddSeconds(-1);
        var hazards = new List<EncounterHazard>(snapshot.Hazards);
        foreach (var obstacle in obstacles) hazards.Add(new(obstacle, world.Frame.Now, EncounterHazardKind.Persistent));
        return snapshot with { TemporaryObstacles = obstacles.ToArray(), Hazards = hazards.ToArray(),
            Hints = snapshot.Hints! with { KeepMoving = move } };
    }
}

internal sealed class OrthosChimera() : OrthosEncounter(new(-300, -300), new ArenaBoundsCircle(19.5f))
{
    private readonly record struct ChargeVoices(DateTime Charge, bool IceFirst, bool FirstResolved = false)
    {
        // 15 recorded charges. The first position update arrives 0.839–0.913s
        // after impact. Before landing, a donut around the OLD center pulls us back.
        public DateTime Landing => Charge.AddSeconds(.92);
        public DateTime First => Charge.AddSeconds(3.1);
        public DateTime Second => Charge.AddSeconds(6.17);
    }
    private ChargeVoices? _chargeVoices;
    private const float OrbRadius = 6;
    private ulong _orb, _detonated;
    private DateTime _moveAt, _detonateAt;
    private static ShapeDistance Voice(WPos origin, bool ice) => ice ? new SDCircle(origin, 9) : new SDDonut(origin, 8, 40);

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        if (cast.Action is 31851 or 31852)
        {
            bool ice = cast.Action == 31851;
            cast.BindImpact(Voice(cast.Location, ice));
            Predict(ice ? 31853u : 31854u, cast.Caster, Voice(cast.Location, !ice), cast.Finish.AddSeconds(3.1));
        }
        if (cast.Action is 31861 or 31863) cast.BindImpact(new SDCone(cast.Location, 40, cast.Rotation, 90f.Degrees()));
        if (cast.Action is 31855 or 31856)
        {
            if (cast.Spell.TargetId == world.Frame.LocalPlayerId) cast.BindImpact(new SDCircle(cast.Origin, 15));
            else cast.BindCharge(cast.Origin, 4);
        }
    }

    protected override void Observe(EncounterContext world, EncounterEvent signal, DateTime at)
    {
        // Model states 4/5 announce individual voices, including the second
        // voice of a normal song. Only a resolved charge starts a new pair.
        if (signal is ActionResolution { ActionType: 1 } effect && effect.CasterId == world.BossId)
        {
            switch (effect.ActionId)
            {
                case 31853 or 31854:
                    Predictions.RemoveAll(h => h.ActionId == effect.ActionId);
                    break;
                case 31855 or 31856:
                    _chargeVoices = new(at, effect.ActionId == 31855);
                    break;
                case 32807 or 32806 when _chargeVoices is { } pair:
                    bool first = effect.ActionId == (pair.IceFirst ? 32807u : 32806u);
                    _chargeVoices = first ? pair with { FirstResolved = true } : null;
                    break;
            }
        }
        if (signal is ActorCue { Category: EncounterControlCategory.Tether, Code: 17 } tether && tether.TargetId == world.Frame.LocalPlayerId &&
            tether.SourceId != _orb)
        {
            _orb = tether.SourceId;
            _detonated = 0;
            // Six recorded tethers. Motion begins at 3.06–3.10s. Without
            // early contact the last explosion arrived at 12.164s.
            _moveAt = at.AddSeconds(3);
            _detonateAt = at.AddSeconds(12.2);
        }
        if (signal is ActionResolution { ActionId: 31865 } hit && hit.CasterId == _orb)
            _detonated = hit.CasterId;
        if (signal is EncounterActorRemoved removed && removed.ActorId == _orb)
            _orb = 0;
    }

    protected override void FrameEnded(EncounterContext world)
    {
        base.FrameEnded(world);
        if (_chargeVoices is { } pair && world.Frame.Now > pair.Second)
            _chargeVoices = null;
        if (_orb != 0) return;
        foreach (ref readonly var orb in world.Frame.Actors)
        {
            if (orb is not { OID: 0x3D9D, IsDead: false, TetherId: 17 } ||
                orb.TetherTargetId != world.Frame.LocalPlayerId || orb.EntityId == _detonated) continue;
            // A tether already on screen when attaching has no known grace period.
            _orb = orb.EntityId;
            _moveAt = world.Frame.Now;
            _detonateAt = world.Frame.Now.AddSeconds(12.2);
            break;
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext world)
    {
        var snapshot = base.Capture(world);
        var zones = new List<EncounterHazard>(snapshot.Hazards);
        if (_chargeVoices is { } pair && world.Frame.Now >= pair.Landing)
        {
            // The charge effect still reports the departure point. Follow
            // the boss to its actual landing, not the target's cast-start feet.
            var position = Feet(world.RequiredBoss);
            if (!pair.FirstResolved && world.Frame.Now <= pair.First)
                AddVoice(pair.IceFirst, pair.First);
            AddVoice(!pair.IceFirst, pair.Second);

            void AddVoice(bool ice, DateTime activation) =>
                zones.Add(new(Voice(position, ice), activation, EncounterHazardKind.Impact, world.BossId, true)
                    { ActionId = ice ? 32807u : 32806u });
        }
        EncounterPursuit? pursuit = null;
        foreach (ref readonly var orb in world.Frame.Actors)
        {
            if (orb.OID != 0x3D9D || orb.IsDead || orb.EntityId == _detonated) continue;
            // The client renders this orb up to 1.33m behind the movement
            // stream at 3m/s. Only the local tether follows our proposed path.
            if (orb.EntityId == _orb)
                pursuit = new(orb.EntityId, Feet(orb).ToVec2(), 3, OrbRadius, _moveAt, _detonateAt, .45f);
            else if (orb.TetherId == 17)
                zones.Add(new(new SDCircle(Feet(orb), OrbRadius), world.Frame.Now,
                    EncounterHazardKind.Persistent, orb.EntityId));
        }
        return snapshot with { Hazards = zones.ToArray(), PathMechanic = pursuit };
    }
}

internal sealed class OrthosMinotaur() : OrthosEncounter(new(-600, -300), new ArenaBoundsCircle(20))
{
    // All eight previews occur during one cast. Only the boss resolves the
    // swipes, including the instant follow-ups with no victims.
    private const double SwipeInterval = 2.1;
    private DateTime _nextSwipe;
    private int _previews;
    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 31872:
                Predictions.RemoveAll(static h => h.ActionId == 31872);
                _nextSwipe = cast.Finish;
                _previews = 0;
                break;
            case 31867:
                Predict(31872, cast.Caster, new SDCone(cast.Origin, 40, cast.Rotation, 45f.Degrees()),
                    _nextSwipe.AddSeconds(SwipeInterval * _previews++));
                break;
            case 32795: cast.BindImpact(new SDCone(cast.Origin, 40, cast.Rotation, 45f.Degrees())); break;
            case 31875: cast.BindImpact(new SDCircle(cast.Origin, 13)); break;
            case 31874: BindPreviewedImpact(cast, new SDCircle(cast.Origin, 5)); break;
            case 31876: cast.BindKnockback(world.LocalPlayer, 15, DisplacementKind.AwayFromOrigin); break;
        }
    }
    protected override void Observe(EncounterContext world, EncounterEvent signal, DateTime at)
    {
        if (signal is EncounterActorSpawned { Actor.OID: 0x3DA2 } spawn)
            Predict(31874, spawn.Actor.EntityId, new SDCircle(Feet(spawn.Actor), 5), at.AddSeconds(13));
        if (signal is not ActionResolution { ActionType: 1, ActionId: >= 31868 and <= 31872 } hit ||
            hit.CasterId != world.BossId) return;

        // Resynchronize on each receipt. A late packet may arrive after the
        // resolved preview expired, so never pop the next cone by index.
        var next = (hit.ReceivedAt == default ? at : hit.ReceivedAt).AddSeconds(hit.AnimationLock);
        int index = 0;
        for (int i = 0; i < Predictions.Count; ++i)
        {
            var swipe = Predictions[i];
            if (swipe.ActionId != 31872) continue;
            if (swipe.Activation == _nextSwipe) Predictions.RemoveAt(i--);
            else Predictions[i] = swipe with { Activation = next.AddSeconds(SwipeInterval * index++) };
        }
        _nextSwipe = next;
    }
}

internal sealed class OrthosAeturna() : OrthosEncounter(new(-300, -300), new ArenaBoundsCircle(20))
{
    private bool _charged;

    // Shatter is a type 3 cone. The crystal casts it, so the range
    // extends from the crystal's hitbox even during the boss's preview.
    private static SDCone ShatterCone(EncounterActor crystal, WPos origin, Angle facing) =>
        new(origin, 18 + crystal.HitboxRadius, facing, 75f.Degrees());

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 31442:
                _charged = true;
                if (world.RequiredBoss.TetherTargetId == world.Frame.LocalPlayerId || world.LocalPlayer.TetherTargetId == cast.Caster ||
                    cast.Spell.TargetId == world.Frame.LocalPlayerId || world.Frame.Party.Length <= 1)
                    cast.BindImpact(new SDCircle(cast.Origin, 15));
                break;
            case 31436: case 31437:
                bool circle = cast.Action == 31436;
                cast.BindImpact(circle ? new SDCircle(cast.Origin, 15) : new SDDonut(cast.Origin, 6, 30));
                if (!_charged)
                {
                    // Both crystal casts begin two seconds before the boss finishes.
                    // Shatter takes 2.5s for the cone and 3s for the circle.
                    var shatter = cast.Finish.AddSeconds(circle ? .5 : 1);
                    foreach (ref readonly var crystal in world.Frame.Actors)
                        if (crystal.OID == 0x3D1C)
                            Predict(circle ? 31440u : 31439u, crystal.EntityId,
                                circle ? ShatterCone(crystal, Feet(crystal), Facing(crystal)) : new SDCircle(Feet(crystal), 8),
                                shatter);
                }
                _charged = false;
                break;
            case 31441: case 31438: cast.BindImpact(new SDCircle(cast.Location, cast.Action == 31441 ? 3 : 5)); break;
            case 31439: BindPreviewedImpact(cast, new SDCircle(cast.Location, 8)); break;
            case 31440: BindPreviewedImpact(cast, ShatterCone(world.Actor(cast.Caster)!.Value, cast.Location, cast.Rotation)); break;
        }
    }
}
