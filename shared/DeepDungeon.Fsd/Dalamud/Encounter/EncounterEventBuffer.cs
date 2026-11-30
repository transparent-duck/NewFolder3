using System;
using System.Collections.Generic;
using MasterPlayer.MechanicRuntime;

namespace DeepDungeon.Fsd.Dalamud.Encounter;

// All packet observers publish here at receipt. Draining individual event
// categories at frame end would reorder casts, effects and director changes.
internal sealed class EncounterEventBuffer
{
    private readonly List<MechanicFeedEvent> _events = [];
    private readonly object _gate = new();
    private (ushort Territory, ulong Player)? _world;
    private int _lost;
    public bool Faulted { get { lock (_gate) return _lost != 0; } }

    public void Add(MechanicFeedEvent observation)
    {
        lock (_gate)
        {
            if (_events.Count >= 1024) { ++_lost; return; }
            _events.Add(observation.ObservedAt == default
                ? observation with { ObservedAt = DateTime.UtcNow } : observation);
        }
    }

    public MechanicFeedEvent[] Drain(ushort territory, ulong player)
    {
        lock (_gate)
        {
            var current = (territory, player);
            if (_world != current || player == 0)
            {
                _world = current;
                _lost = 0;
                _events.Clear();
                return [];
            }
            if (_lost != 0) throw new InvalidOperationException($"Encounter input lost {_lost} observations.");
            var result = _events.ToArray();
            _events.Clear();
            return result;
        }
    }

    public void Reset()
    {
        lock (_gate) { _events.Clear(); _lost = 0; _world = null; }
    }
}
