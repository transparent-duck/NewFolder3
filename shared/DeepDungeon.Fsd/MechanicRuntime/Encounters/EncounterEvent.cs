namespace PreEcho;

public enum EncounterControlCategory : ushort
{
    CancelCast = 15, GainEffect = 20, LoseEffect = 21, TargetIcon = 34, Tether = 35, TetherCancel = 47, DirectorUpdate = 109,
    TargetVFX = 184, PlayActionTimeline = 407, EObjSetState = 409, EObjAnimation = 413, ActionRejected = 700
}

public abstract record EncounterEvent
{
    public DateTime ObservedAt { get; init; }
}

public sealed record EncounterActorSpawned(EncounterActor Actor) : EncounterEvent;
public sealed record EncounterActorRemoved(ulong ActorId) : EncounterEvent;
public sealed record EncounterStatusChanged(ulong ActorId, StatusSlot Status, bool Present) : EncounterEvent;
public sealed record EncounterCastStarted(ulong ActorId, CastObservation Cast) : EncounterEvent;
public sealed record EncounterCastCancelled(ulong ActorId, uint ActionId) : EncounterEvent;

// A cue carries the category-specific code and the actors it relates. A cancelled
// tether is distinct from a tether whose target has not been resolved yet.
public sealed record ActorCue(EncounterControlCategory Category, ulong SourceId, uint Code, ulong TargetId = 0) : EncounterEvent
{
    public static ActorCue? Decode(EncounterControlCategory category, ulong source, uint first, uint second, uint third) =>
        category switch
        {
            EncounterControlCategory.TargetIcon or EncounterControlCategory.TargetVFX => new(category, source, first, second),
            EncounterControlCategory.Tether => new(category, source, second, third),
            EncounterControlCategory.TetherCancel => new(category, source, 0),
            EncounterControlCategory.EObjAnimation => new(category, source, (ushort)first | (second << 16)),
            EncounterControlCategory.EObjSetState or EncounterControlCategory.PlayActionTimeline => new(category, source, (ushort)first),
            _ => null
        };
}

public sealed record DutyUpdate(uint Director, uint Update, uint A, uint B, uint C, uint D) : EncounterEvent;
public sealed record ArenaChange(byte Index, uint State) : EncounterEvent;
public readonly record struct EffectRecipient(ulong Id, ulong[] RawEffects);

public sealed record ActionResolution(ulong CasterId, uint ActionId, byte ActionType, EffectRecipient[] Targets) : EncounterEvent
{
    public ulong MainTargetId { get; init; }
    public Vector3 TargetPos { get; init; }
    public ushort RotationInt { get; init; }
    public float AnimationLock { get; init; }
    public uint GlobalSequence { get; init; }
    public uint SourceSequence { get; init; }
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
