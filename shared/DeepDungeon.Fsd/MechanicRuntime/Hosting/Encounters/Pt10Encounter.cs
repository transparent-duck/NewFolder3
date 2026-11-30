using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt10Encounter() : EncounterModule(new(-300, -300),
    new ArenaBoundsCustom([new Polygon(new(-300, -300), 19.5f, 36)]))
{
    private readonly List<EncounterHazard> _leafmash = [];
    private bool _spread;

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 44854 or 44855: cast.BindImpact(new SDCircle(cast.Location, 14)); break;
            case 44055: _spread = true; break;
            case 44057:
                var location = cast.Location;
                var planned = _leafmash.FindIndex(h => h.Shape is SDCircle circle && (circle.Center - location).LengthSq() <= .04f);
                if (planned >= 0)
                    _leafmash[planned] = _leafmash[planned] with { Activation = cast.Finish, SourceId = cast.Caster, Predicted = false };
                else cast.BindImpact(new SDCircle(location, 15));
                break;
        }
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        if (signal is not MechanicEventActionEffect { ActionType: 1 } effect) return;
        if (effect.ActionId == 44058)
            _leafmash.Add(new EncounterHazard(new SDCircle(new(effect.TargetPos.X, effect.TargetPos.Z), 15),
                time.AddSeconds(8.9 - .3 * _leafmash.Count), EncounterHazardKind.Impact, effect.CasterId, true) { ActionId = 44057 });
        else if (effect.ActionId == 44057 && _leafmash.Count > 0) _leafmash.RemoveAt(0);
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var zones = new List<EncounterHazard>();
        foreach (var cast in Casts)
            if (cast.Impact is { } impact && (impact.Activation - context.Frame.Now).TotalSeconds <= 5) zones.Add(impact);
        for (var i = 0; i < Math.Min(3, _leafmash.Count); ++i) zones.Add(_leafmash[i]);
        if (_spread && context.Frame.Actors.Any(a => a.OID == 0x460E && a.IsTargetable && !a.IsDead))
        {
            foreach (var slot in context.Frame.Party)
                if (slot.InstanceId != context.Frame.LocalPlayerId && context.Actor(slot.InstanceId) is { IsDead: false } member)
                    zones.Add(new(new SDCircle(new(member.Position.X, member.Position.Z), 5), default, EncounterHazardKind.Persistent, member.EntityId));
        }
        else if (_spread && context.Frame.Actors.Any(a => a.OID == 0x460E && a.IsDead)) _spread = false;
        return Snapshot(context, zones.ToArray()) with { Hints = PrioritizeAdd(context, 0x460E) };
    }
}
