using System.Collections.Generic;
using MasterPlayer.MechanicRuntime;

namespace DeepDungeon.Fsd.Dalamud.Encounter;

// The object table and status slots are sampled together on the framework thread.
// Publish changes at sample time, following packet observations already received.
internal sealed class EncounterActorObservations
{
    private Dictionary<ulong, MechanicActorSnapshot> _previous = [];
    private Dictionary<ulong, MechanicActorSnapshot> _current = [];
    private (ushort, ulong) _world;

    internal void Reset()
    {
        _previous.Clear();
        _current.Clear();
        _world = default;
    }

    internal MechanicFeedEvent[] Append(EncounterWorldFrame frame, MechanicFeedEvent[] packets)
    {
        var world = (frame.Territory, frame.LocalPlayerId);
        if (_world != world) _previous.Clear();
        _world = world;
        List<MechanicFeedEvent>? changes = null;
        foreach (var actor in frame.Actors)
        {
            _current[actor.EntityId] = actor;
            _previous.TryGetValue(actor.EntityId, out var old);
            if (old?.OID != actor.OID)
            {
                if (old != null) Add(new EncounterActorRemoved(old.EntityId));
                Add(new EncounterActorSpawned(actor));
                old = null;
            }
            var before = old?.Statuses ?? [];
            var after = actor.Statuses;
            // Both arrays retain native slot order and can have gaps.
            int i = 0, j = 0;
            while (i < before.Length || j < after.Length)
            {
                var a = i < before.Length ? before[i] : null;
                var b = j < after.Length ? after[j] : null;
                if (a != null && (b == null || a.Slot < b.Slot)) { Add(new EncounterStatusChanged(actor.EntityId, a, false)); ++i; }
                else if (b != null && (a == null || b.Slot < a.Slot)) { Add(new EncounterStatusChanged(actor.EntityId, b, true)); ++j; }
                else
                {
                    bool replaced = a!.Id != b!.Id || a.SourceId != b.SourceId;
                    if (replaced) Add(new EncounterStatusChanged(actor.EntityId, a, false));
                    if (replaced || a.Extra != b.Extra) Add(new EncounterStatusChanged(actor.EntityId, b, true));
                    ++i; ++j;
                }
            }
        }
        foreach (var id in _previous.Keys)
            if (!_current.ContainsKey(id)) Add(new EncounterActorRemoved(id));
        (_current, _previous) = (_previous, _current);
        _current.Clear();
        return changes?.ToArray() ?? packets;

        void Add(MechanicFeedEvent signal)
        {
            changes ??= [.. packets];
            changes.Add(signal with { ObservedAt = frame.Now });
        }
    }
}
