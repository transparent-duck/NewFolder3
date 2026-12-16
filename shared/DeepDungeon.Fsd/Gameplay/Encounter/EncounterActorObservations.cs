using System;
using System.Collections.Generic;
using PreEcho;

namespace Gameplay.Dalamud.Encounter;

// Compare only consecutive samples in the same world. Packet order takes
// precedence over table changes discovered at the end of this framework tick.
internal static class EncounterActorObservations
{
    internal static EncounterEvent[] Append(EncounterActors? previous, EncounterActors current,
        EncounterEvent[] packets, DateTime now)
    {
        List<EncounterEvent>? changes = null;
        foreach (ref readonly var actor in current.Rows)
        {
            var id = actor.EntityId;
            var old = previous?.Find(id);
            if (old?.OID != actor.OID)
            {
                if (old.HasValue) Add(new EncounterActorRemoved(id));
                Add(new EncounterActorSpawned(actor));
                old = null;
            }

            // Native slots are sparse and ordered. A new source replaces the
            // old effect, whereas changing stacks only refreshes the effect.
            var before = old.GetValueOrDefault().Statuses.Span;
            var after = actor.Statuses.Span;
            while (!before.IsEmpty || !after.IsEmpty)
            {
                if (after.IsEmpty || !before.IsEmpty && before[0].Slot < after[0].Slot)
                {
                    Add(new EncounterStatusChanged(id, before[0], false));
                    before = before[1..];
                    continue;
                }
                var next = after[0];
                after = after[1..];
                if (!before.IsEmpty && before[0].Slot == next.Slot)
                {
                    var prior = before[0];
                    before = before[1..];
                    if (prior.Id != next.Id || prior.SourceId != next.SourceId)
                        Add(new EncounterStatusChanged(id, prior, false));
                    else if (prior.Extra == next.Extra) continue;
                }
                Add(new EncounterStatusChanged(id, next, true));
            }
        }
        if (previous != null)
            foreach (var id in previous.Ids)
                if (!current.Contains(id)) Add(new EncounterActorRemoved(id));
        return changes?.ToArray() ?? packets;

        void Add(EncounterEvent signal)
        {
            changes ??= [.. packets];
            changes.Add(signal with { ObservedAt = now });
        }
    }
}
