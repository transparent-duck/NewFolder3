using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt80Encounter() : EncounterModule(new(-600, -300),
    new ArenaBoundsCustom([new Polygon(new(-600, -300), 19.5f, 40)]))
{
    private static readonly AOEShapeCone Waul = new(40, 90.Degrees());
    private readonly Dictionary<ulong, WPos> _orbs = [];
    private readonly Queue<EncounterHazard> _shocks = [];

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        if (cast.Action == 43468) cast.BindImpact(new SDDonut(cast.Location, 8, 40));
        if (cast.Action == 44060) cast.BindImpact(new SDCircle(cast.Location, 30));
        if (cast.Action == 43472) cast.BindImpact(new SDCircle(cast.Location, 12));
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        if (signal is EncounterActorRemoved removed) _orbs.Remove(removed.ActorId);
        if (signal is MechanicEventActionEffect { ActionType: 1, ActionId: 43795 or 44060 }) _shocks.TryDequeue(out _);
        if (signal is not EncounterActorSpawned { Actor.OID: 0x485E } spawn) return;
        var actor = spawn.Actor;
        _orbs[actor.EntityId] = new(actor.Position.X, actor.Position.Z);
        if (_orbs.Count != 9) return;
        var path = _orbs.OrderByDescending(p => p.Key).ToArray();
        for (var i = 0; i < 8; ++i)
        {
            var delta = path[i + 1].Value.Quantized() - path[i].Value;
            var shape = new AOEShapeRect(delta.Length(), 2);
            _shocks.Enqueue(new(shape.Distance(path[i].Value, Angle.FromDirection(delta)), time.AddSeconds(7.5 + .4 * i),
                EncounterHazardKind.Impact, path[i].Key, true) { ActionId = 43795 });
        }
        _shocks.Enqueue(new(new SDCircle(path[8].Value.Quantized(), 30), time.AddSeconds(11.7),
            EncounterHazardKind.Impact, path[8].Key, true) { ActionId = 44060 });
        _orbs.Clear();
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = base.Capture(context);
        var hazards = new List<EncounterHazard>(basic.Hazards);
        var finalCast = Casts.Any(c => c.Action == 44060);
        foreach (var shock in _shocks)
            if (!finalCast || shock.ActionId != 44060) hazards.Add(shock);
        bool doomed = false, hold = false;
        foreach (var status in context.Player!.Statuses)
        {
            doomed |= status.Id == 4518;
            hold |= status is { Id: 4519, Extra: >= 6 };
        }
        foreach (var cast in Casts)
            if (cast.Action == 43473)
                hazards.Add(new(doomed ? Waul.InvertedDistance(cast.Location, cast.Rotation) : Waul.Distance(cast.Location, cast.Rotation),
                    cast.Finish, EncounterHazardKind.Impact, cast.Caster) { ActionId = cast.Action });
        return basic with { Hazards = hazards.ToArray(),
            Hints = hold ? basic.Hints! with { Mode = EncounterMovementMode.NoMovement, ModeActivation = context.Frame.Now } : basic.Hints };
    }
}
