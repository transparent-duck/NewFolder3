using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

// Boss-specific events describe the arena to FSD. All walking stays in the shared planner.
internal abstract class OrthosEncounter(WPos center, ArenaBounds bounds) : EncounterModule(center, bounds)
{
    protected readonly List<EncounterHazard> Predictions = [];
    protected static WPos Feet(MechanicActorSnapshot actor) => EncounterChaseSequence.Position(actor);
    protected static Angle Facing(MechanicActorSnapshot actor) => actor.Rotation.Radians();
    protected void Predict(uint action, ulong caster, ShapeDistance shape, DateTime activation) =>
        Predictions.Add(new(shape, activation, EncounterHazardKind.Impact, caster, true) { ActionId = action });

    // A preview and the later self-cast describe one impact. Replace only
    // that actor's prediction, preserving simultaneous casts by other actors.
    protected void BindPreviewedImpact(in EncounterCast cast, ShapeDistance shape)
    {
        for (int i = 0; i < Predictions.Count; ++i)
            if (Predictions[i].SourceId == cast.Caster && Predictions[i].ActionId == cast.Action)
            {
                Predictions.RemoveAt(i);
                break;
            }
        cast.BindImpact(shape);
    }

    protected override void FrameEnded(EncounterContext context)
    {
        var now = context.Frame.Now;
        for (var i = Predictions.Count - 1; i >= 0; --i)
            if (Predictions[i].Activation.AddSeconds(.35) < now) Predictions.RemoveAt(i);
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var snapshot = base.Capture(context);
        return Predictions.Count == 0 ? snapshot : snapshot with { Hazards = [..snapshot.Hazards, ..Predictions] };
    }
}

internal sealed class OrthosCloningNode() : OrthosEncounter(new(-300, -300), new ArenaBoundsCircle(19.5f))
{
    private const double BreathCastSeconds = 3.5;
    private EncounterCast? _order;

    protected override void CastStarted(EncounterContext world, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 32543 or 32545:
                _order = cast;
                break;
            case 32864:
                // The preview dragon and the damage helper have different IDs. Match
                // the arena position so a partial wave never consumes another cone.
                for (int i = 0; i < Predictions.Count; ++i)
                {
                    if (Predictions[i].Geometry is not { } cone ||
                        (cast.Location - new WPos(cone.OriginX, cone.OriginZ)).LengthSq() > 1) continue;
                    Predictions.RemoveAt(i);
                    break;
                }
                cast.BindImpact(new SDCone(cast.Location, 50, cast.Rotation, 15f.Degrees()));
                break;
            case 32547:
                cast.BindImpact(new SDRect(cast.Origin, cast.Rotation, 40, 0, 2.5f));
                break;
        }
    }

    protected override void FrameEnded(EncounterContext world)
    {
        base.FrameEnded(world);
        // In a single packet batch the visual can precede the command. Each
        // relay preview is staggered relative to the same command start.
        if (_order == null || world.Frame.Now > _order.Finish) return;
        foreach (var signal in world.Frame.Events)
        {
            if (signal is not MechanicEventActionEffect { ActionId: 32552 } effect ||
                world.Actor(effect.CasterId) is not { } dragon) continue;
            var at = effect.ObservedAt == default ? world.Frame.Now : effect.ObservedAt;
            PreviewBreath(dragon, at.Add(_order.Finish - _order.Start).AddSeconds(BreathCastSeconds));
        }
    }

    private void PreviewBreath(MechanicActorSnapshot dragon, DateTime activation)
    {
        var position = Feet(dragon);
        var facing = Facing(dragon);
        bool outside = (position - Center).LengthSq() > 625;
        if (outside)
        {
            var diagonal = Math.Abs(MathF.IEEERemainder(dragon.Rotation - MathF.PI / 4, MathF.PI / 2)) <= MathF.PI / 180;
            position += (diagonal ? 22.627417f : 22) * facing.ToDirection();
        }
        position = new(MathF.Round(position.X * 2) / 2, MathF.Round(position.Z * 2) / 2);
        if (outside && position == new WPos(-315, -315)) position = new(-315.5f, -315.5f);
        var halfAngle = 15f.Degrees();
        Predictions.Add(new(new SDCone(position, 50, facing, halfAngle), activation,
            EncounterHazardKind.Impact, dragon.EntityId, true)
        {
            ActionId = 32864,
            Geometry = new("cone", position.X, position.Z, facing.Rad, OuterRadius: 50, HalfAngleRadians: halfAngle.Rad)
        });
    }
}

internal sealed class OrthosTiamat() : OrthosEncounter(new(-300, -300), new ArenaBoundsSquare(19.5f))
{
    private readonly EncounterChaseSequence _chase = new(197, 31847, 31848, 31848, 6, 6, 2, 5);
    private readonly record struct Head(Angle Facing, EncounterMovingCircle Motion);
    private readonly Dictionary<ulong, Head> _heads = [];
    private static Head ProjectHead(ulong id, WPos origin, Angle facing, DateTime starts)
    {
        // A head follows one trajectory. Sampling it into many persistent zones
        // would introduce artificial decision times throughout the chase.
        var direction = facing.ToDirection();
        return new(facing, new EncounterMovingCircle(id, origin, default, 2, 0, starts)
            { LinearVelocity = new(direction.X * 3, direction.Z * 3) });
    }
    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        _chase.CastStarted(context, cast);
        if (cast.Action is 31844 or 31846) cast.BindImpact(new SDRect(cast.Origin, cast.Rotation, 40, 0, 8));
        if (cast.Action == 31850) cast.BindImpact(new SDCircle(cast.Location, 6));
    }

    protected override void Observe(EncounterContext world, MechanicFeedEvent signal, DateTime at) => _chase.Observe(world, signal, at);

    protected override void FrameEnded(EncounterContext world)
    {
        var now = world.Frame.Now;
        foreach (var actor in world.Frame.Actors)
        {
            if (actor.OID != 0x3D9B) continue;
            if (actor.AnimState1 != 1) { _heads.Remove(actor.EntityId); continue; }
            var pos = Feet(actor);
            var facing = Facing(actor);
            if (!_heads.TryGetValue(actor.EntityId, out var head))
                _heads[actor.EntityId] = ProjectHead(actor.EntityId, pos, facing, now.AddSeconds(1));
            else
            {
                var expected = EncounterOrbit.Center(head.Motion, now, 0);
                if ((expected - pos.ToVec2()).LengthSquared() > .81f || !head.Facing.AlmostEqual(facing, .05f))
                    _heads[actor.EntityId] = ProjectHead(actor.EntityId, pos, facing, now);
            }
        }
        foreach (var id in _heads.Keys)
            if (world.Actor(id) == null) _heads.Remove(id);
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext world)
    {
        var snapshot = base.Capture(world);
        if (_heads.Count != 0)
        {
            var moving = new EncounterMovingCircle[snapshot.MovingObstacles.Length + _heads.Count];
            snapshot.MovingObstacles.CopyTo(moving, 0);
            int index = snapshot.MovingObstacles.Length;
            foreach (var head in _heads.Values) moving[index++] = head.Motion;
            snapshot = snapshot with { MovingObstacles = moving };
        }
        return _chase.Capture(world, snapshot);
    }
}
