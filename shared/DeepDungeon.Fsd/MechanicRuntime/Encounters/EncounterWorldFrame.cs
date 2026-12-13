namespace MasterPlayer.MechanicRuntime;

public sealed record MechanicCastSnapshot(uint ActionId, bool IsSpell, ulong TargetId, float Rotation, Vector3 Location, float TotalTime, bool Interruptible)
{
    public const float ProgressResetTolerance = .1f;
    public float ElapsedTime { get; init; }
}
public sealed record MechanicStatusDto(int Slot, uint Id, ushort Extra, ulong SourceId, float RemainingSeconds);
public sealed record MechanicActorSnapshot(ulong EntityId, uint OID, int SpawnIndex, uint LayoutID, string Name, uint NameID,
    byte ObjectKind, byte SubKind, uint ClassJobId, int Level, Vector3 Position, float Rotation, float HitboxRadius,
    uint CurHp, uint MaxHp, byte ShieldPercent, uint CurMp, uint MaxMp,
    bool IsTargetable, bool IsAlly, bool IsDead, bool InCombat,
    ulong OwnerId, ulong TargetId, uint FateId, int Renderflags, byte EventState,
    byte ModelState, byte AnimState1, byte AnimState2,
    uint TetherId, ulong TetherTargetId, MechanicCastSnapshot? Cast, MechanicStatusDto[] Statuses);
public sealed record MechanicPartySlotDto(int Slot, ulong ContentId, ulong InstanceId, string Name);
public readonly record struct MechanicPendingDisplacement(uint GlobalSequence, uint ActionId, ulong SourceId);
public sealed record EncounterWorldFrame(DateTime Now, ushort Territory, ushort ContentFinderConditionId, ulong LocalPlayerId, ulong TargetId,
    MechanicPartySlotDto[] Party, (byte Id, Vector3? Pos)[] Waymarks, MechanicActorSnapshot[] Actors)
{
    public MechanicFeedEvent[] Events { get; init; } = [];
    // 本地待套用位移的原生識別，只供已接收效果與動畫預報配對。
    public MechanicPendingDisplacement[] PendingDisplacements { get; init; } = [];
    public NativeDisplacementObservation? Displacement { get; init; }
    public MechanicTimelineObservation[] ActionTimelines { get; init; } = [];
}

public readonly record struct MechanicTimelineObservation(ulong CasterId, uint ActionId, uint GlobalSequence,
    ushort TimelineId, DateTime ObservedAt, float Timestamp, float Speed);

public enum EncounterControlCategory : ushort
{
    CancelCast = 15, GainEffect = 20, LoseEffect = 21, TargetIcon = 34, Tether = 35, TetherCancel = 47, DirectorUpdate = 109,
    TargetVFX = 184, PlayActionTimeline = 407, EObjSetState = 409, EObjAnimation = 413, ActionRejected = 700
}

public abstract record MechanicFeedEvent
{
    public DateTime ObservedAt { get; init; }
}

public sealed record EncounterActorSpawned(MechanicActorSnapshot Actor) : MechanicFeedEvent;
public sealed record EncounterActorRemoved(ulong ActorId) : MechanicFeedEvent;
public sealed record EncounterStatusChanged(ulong ActorId, MechanicStatusDto Status, bool Present) : MechanicFeedEvent;
public sealed record EncounterCastStarted(ulong ActorId, MechanicCastSnapshot Cast) : MechanicFeedEvent;
public sealed record EncounterCastCancelled(ulong ActorId, uint ActionId) : MechanicFeedEvent;
public sealed record MechanicEventTether(ulong SourceId, uint TetherId, ulong TargetId) : MechanicFeedEvent;
public sealed record MechanicEventTetherCancel(ulong SourceId) : MechanicFeedEvent;
public sealed record MechanicEventIcon(uint IconId, ulong TargetId, ulong SourceId) : MechanicFeedEvent;
public sealed record MechanicEventVfx(uint VfxId, ulong TargetId, ulong SourceId) : MechanicFeedEvent;
public sealed record MechanicEventHeadMarker(byte SignId, ulong TargetId) : MechanicFeedEvent;
public sealed record MechanicEventMapEffect(byte Index, uint State) : MechanicFeedEvent;
public sealed record MechanicEventDirectorUpdate(uint DirectorID, uint UpdateID, uint Param1, uint Param2, uint Param3, uint Param4) : MechanicFeedEvent;
public sealed record MechanicEventEObjAnimation(ulong SourceId, ushort Param1, ushort Param2) : MechanicFeedEvent;
public sealed record MechanicEventEObjSetState(ulong SourceId, ushort State) : MechanicFeedEvent;
public sealed record MechanicEventNpcYell(ulong SourceId, ushort Message) : MechanicFeedEvent;
public sealed record MechanicEventSystemLog(uint MessageId, int[] Args) : MechanicFeedEvent;
public sealed record MechanicEventPlayActionTimeline(ulong SourceId, ushort TimelineId) : MechanicFeedEvent;
public sealed record MechanicActionEffectTarget(ulong Id, ulong[] RawEffects);
public sealed record MechanicEventActionEffect(ulong CasterId, byte ActionType, uint ActionId, ulong MainTargetId, float AnimationLock,
    Vector3 TargetPos, uint GlobalSequence, uint SourceSequence, ushort RotationInt, MechanicActionEffectTarget[] Targets) : MechanicFeedEvent
{
    public DateTime ReceivedAt { get; init; }
    public MechanicTimelineObservation? Timeline { get; init; }
    public Vector2? LocalPosition { get; init; }

    public bool Displaces(ulong player)
    {
        if (ActionType != 1 || player == 0) return false;
        foreach (var target in Targets)
            if (target.Id == player)
                foreach (var raw in target.RawEffects)
                    if ((byte)raw is 31 or 32 or 33) return true;
        return false;
    }
}
