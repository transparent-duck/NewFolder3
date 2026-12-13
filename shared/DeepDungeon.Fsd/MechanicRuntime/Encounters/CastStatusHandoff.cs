namespace MasterPlayer.MechanicRuntime;

// Passion's Heat suppresses input while the local player is targeted or in
// the target circle. Its effect packet identifies who was actually hit.
internal sealed class CastStatusHandoff(uint action, uint status, ExecutionRestrictions restriction)
{
    private sealed record Pending(ulong Target, Vector2 Location, DateTime Until, ulong[]? Affected);
    private readonly Dictionary<ulong, Pending> _pending = [];
    private float? _radius;

    internal void Start(EncounterCast cast)
    {
        if (cast.Action != action) return;
        _radius ??= MechanicRuntimeEnvironment.GameData.GetExcelSheet<Lumina.Excel.Sheets.Action>()?.GetRowOrDefault(action)?.EffectRange
            ?? throw new System.IO.InvalidDataException($"Missing action {action} in client game data.");
        _pending[cast.Caster] = new(cast.Spell.TargetId, cast.Location.ToVec2(), cast.Finish.AddSeconds(2), null);
    }

    internal void Observe(MechanicFeedEvent signal, DateTime at)
    {
        switch (signal)
        {
            case EncounterCastCancelled cancel when cancel.ActionId == action: _pending.Remove(cancel.ActorId); break;
            case EncounterActorRemoved remove when _pending.GetValueOrDefault(remove.ActorId)?.Affected == null:
                _pending.Remove(remove.ActorId); break;
            case MechanicEventActionEffect { ActionType: 1 } e when e.ActionId == action:
                _pending[e.CasterId] = new(e.MainTargetId, new(e.TargetPos.X, e.TargetPos.Z), at.AddSeconds(2),
                    e.Targets.Select(t => t.Id).ToArray());
                break;
        }
    }

    internal ExecutionRestrictions Current(EncounterContext context)
    {
        var player = context.Player;
        if (player == null || player.IsDead) { _pending.Clear(); return default; }
        var result = ExecutionRestrictions.None;
        var feet = new Vector2(player.Position.X, player.Position.Z);
        foreach (var (id, p) in _pending)
        {
            if (context.Frame.Now >= p.Until || p.Affected == null && context.Actor(id) is not { IsDead: false }
                || p.Affected != null && player.Statuses.Any(s => s.Id == status && s.SourceId == id))
            {
                _pending.Remove(id);
                continue;
            }
            if (p.Affected != null)
            {
                if (Array.IndexOf(p.Affected, player.EntityId) >= 0) result |= restriction;
                continue;
            }
            var center = context.Actor(p.Target) is { } target ? new Vector2(target.Position.X, target.Position.Z) : p.Location;
            if (p.Target == player.EntityId || _radius is > 0 && Vector2.DistanceSquared(feet, center) <= _radius * _radius)
                result |= restriction;
        }
        return result;
    }
}
