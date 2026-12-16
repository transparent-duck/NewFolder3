namespace PreEcho;

public sealed record CastObservation(uint ActionId, ulong TargetId, Vector3 Location, float Rotation, float TotalTime)
{
    public const float ProgressResetTolerance = .1f;
    public bool IsSpell { get; init; }
    public bool Interruptible { get; init; }
    public float ElapsedTime { get; init; }
}

public readonly record struct StatusSlot(int Slot, uint Id, ushort Extra, ulong SourceId, float RemainingSeconds);

// Value copy of one object. Status storage belongs to the frame. Retain individual
// StatusSlot values or a CastObservation across updates, never the borrowed range.
public readonly record struct EncounterActor(ulong EntityId, uint OID)
{
    public Vector3 Position { get; init; }
    public float Rotation { get; init; }
    public float HitboxRadius { get; init; }
    public bool IsTargetable { get; init; }
    public bool IsAlly { get; init; }
    public bool IsDead { get; init; }
    public bool InCombat { get; init; }
    public ulong OwnerId { get; init; }
    public ulong TargetId { get; init; }
    public CastObservation? Cast { get; init; }
    public ReadOnlyMemory<StatusSlot> Statuses { get; init; }

    public uint CurHp { get; init; }
    public uint MaxHp { get; init; }
    public uint CurMp { get; init; }
    public uint MaxMp { get; init; }
    public byte ShieldPercent { get; init; }
    public uint ClassJobId { get; init; }
    public int Level { get; init; }
    public uint TetherId { get; init; }
    public ulong TetherTargetId { get; init; }
    public byte ModelState { get; init; }
    public byte AnimState1 { get; init; }
    public byte AnimState2 { get; init; }

    public int SpawnIndex { get; init; }
    public uint LayoutID { get; init; }
    public string Name { get; init; } = "";
    public uint NameID { get; init; }
    public byte ObjectKind { get; init; }
    public byte SubKind { get; init; }
    public uint FateId { get; init; }
    public int Renderflags { get; init; }
    public byte EventState { get; init; }

    public StatusSlot? Status(uint id, ulong? source = null)
    {
        foreach (var status in Statuses.Span)
            if (status.Id == id && (source == null || status.SourceId == source)) return status;
        return null;
    }
}

// Ordered iteration and ID lookup share the same storage. The live host alternates
// two tables so the previous frame remains readable during change detection.
public sealed class EncounterActors
{
    private readonly List<EncounterActor> _rows = [];
    private readonly Dictionary<ulong, int> _index = [];
    public ReadOnlySpan<EncounterActor> Rows => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_rows);
    public Dictionary<ulong, int>.KeyCollection Ids => _index.Keys;
    public bool Contains(ulong id) => _index.ContainsKey(id);
    public EncounterActor? Find(ulong id) => _index.TryGetValue(id, out var i) ? _rows[i] : null;
    public void Clear()
    {
        _rows.Clear();
        _index.Clear();
    }
    public void Add(in EncounterActor actor)
    {
        _index[actor.EntityId] = _rows.Count;
        _rows.Add(actor);
    }
}

public readonly record struct MechanicPendingDisplacement(uint GlobalSequence, uint ActionId, ulong SourceId);
public sealed record EncounterWorldFrame(DateTime Now, ushort Territory, ushort ContentFinderConditionId, ulong LocalPlayerId, ulong TargetId,
    ulong[] Party, EncounterActors Objects)
{
    // Borrowed until the next update. A published plan must own its data.
    public ReadOnlySpan<EncounterActor> Actors => Objects.Rows;
    public EncounterEvent[] Events { get; init; } = [];
    // 本地待套用位移的原生識別，只供已接收效果與動畫預報配對。
    public MechanicPendingDisplacement[] PendingDisplacements { get; init; } = [];
    public NativeDisplacementObservation? Displacement { get; init; }
    public MechanicTimelineObservation[] ActionTimelines { get; init; } = [];
}

public readonly record struct MechanicTimelineObservation(ulong CasterId, uint ActionId, uint GlobalSequence,
    ushort TimelineId, DateTime ObservedAt, float Timestamp, float Speed);
