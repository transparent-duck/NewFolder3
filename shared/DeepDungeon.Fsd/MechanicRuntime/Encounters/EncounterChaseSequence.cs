using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

// The first impact is fixed at the cast target. Subsequent impacts move towards
// the marked actor, including along a counterfactual local-player trajectory.
internal sealed class EncounterChaseSequence(uint icon, uint first, uint rest, uint last, float radius, float step, double interval, int count)
{
    private readonly HashSet<ulong> _marked = [];
    private readonly List<EncounterChaser> _active = [];

    internal void CastStarted(EncounterContext world, EncounterCast cast)
    {
        if (cast.Action != first) return;
        var best = float.PositiveInfinity;
        MechanicActorSnapshot? target = null;
        foreach (var id in _marked)
        {
            if (world.Actor(id) is not { IsDead: false } a) continue;
            var distance = (Position(a) - cast.Location).LengthSq();
            if (distance < best) { best = distance; target = a; }
        }
        if (target == null) return;
        _marked.Remove(target.EntityId);
        _active.Add(new(target.EntityId, Position(target), cast.Location, radius, 0, step, count, cast.Finish, interval));
    }

    internal void Observe(EncounterContext world, MechanicFeedEvent signal, DateTime at)
    {
        if (signal is MechanicEventIcon mark && mark.IconId == icon) _marked.Add(mark.SourceId);
        if (signal is not MechanicEventActionEffect { ActionType: 1 } effect ||
            (effect.ActionId != first && effect.ActionId != rest && effect.ActionId != last) || _active.Count == 0) return;
        var impact = world.Actor(effect.MainTargetId) is { } actor ? Position(actor) : new(effect.TargetPos.X, effect.TargetPos.Z);
        if (effect.MainTargetId == effect.CasterId) impact = impact.Quantized();
        var best = float.PositiveInfinity;
        var index = -1;
        for (var i = 0; i < _active.Count; ++i)
        {
            var c = _active[i];
            var target = world.Actor(c.TargetId);
            var next = EncounterChaseRules.Landing(c.PreviousPosition, target == null ? c.TargetPosition : Position(target), c.NextStepDistance);
            var distance = (next - impact).LengthSq();
            if (distance < best) { best = distance; index = i; }
        }
        var current = _active[index];
        if (current.Remaining == 1) _active.RemoveAt(index);
        else _active[index] = current with { PreviousPosition = impact, Remaining = current.Remaining - 1,
            NextActivation = at.AddSeconds(interval), NextStepDistance = step };
        if (_active.Count == 0) _marked.Clear();
    }

    internal EncounterPlanningSnapshot Capture(EncounterContext world, EncounterPlanningSnapshot snapshot)
    {
        if (_active.Count == 0) return snapshot;
        var observed = new List<EncounterChaser>();
        var local = new List<EncounterChaser>();
        var zones = new List<EncounterHazard>(snapshot.Hazards);
        foreach (var entry in _active)
        {
            if (world.Actor(entry.TargetId) is not { IsDead: false } actor) continue;
            var c = entry with { TargetPosition = Position(actor) };
            observed.Add(c);
            if (c.TargetId == world.Frame.LocalPlayerId) local.Add(c);
            else zones.Add(new(new SDCircle(EncounterChaseRules.Landing(c.PreviousPosition, c.TargetPosition, c.NextStepDistance), radius + 1),
                c.NextActivation, EncounterHazardKind.Persistent));
        }
        return snapshot with { Chasers = observed.ToArray(), ChasingHazards = local.ToArray(), Hazards = zones.ToArray() };
    }

    internal static WPos Position(MechanicActorSnapshot actor) => new(actor.Position.X, actor.Position.Z);
}
