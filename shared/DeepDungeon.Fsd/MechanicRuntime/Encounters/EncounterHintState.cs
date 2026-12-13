using System;
using System.Numerics;
using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public enum EncounterMovementMode { Normal, Pyretic, NoMovement, Freezing, Misdirection }

public sealed record EncounterHintTarget(ulong Id, Vector3 Position, float Radius);

/// <summary>
/// A frame-scoped view of encounter navigation policy. Geometry and goal
/// delegates are evaluated synchronously on the framework thread.
/// </summary>
public sealed record EncounterHintState(
    Func<WPos, float>[] Goals,
    EncounterMovementMode Mode, DateTime ModeActivation, DateTime ModeFinish,
    bool ForceCancelCast, float MaxCastTime,
    ulong ForcedTargetId, ulong PreferredTargetId, ulong ClearTargetId,
    ulong InteractTargetId, bool KeepMoving, Vector2 PreferredDirection)
{
    internal static readonly EncounterHintState Empty = new([], EncounterMovementMode.Normal, default, default,
        false, float.MaxValue, 0, 0, 0, 0, false, default);
    public StackPositionGoal[] StackGoals { get; init; } = [];
    public string ModuleName { get; init; } = "";
    // A candidate from the generic enemy list alone does not override FSD targeting.
    public bool HasTargetDirective { get; init; }
    public bool HoldFire => HasTargetDirective && AttackTarget == null;
    public EncounterHintTarget? AttackTarget { get; init; }
    public Vector3? ForcedMovement { get; init; }
    public Angle? LockedFacing { get; init; }
    public DateTime FacingExpire { get; init; }
    public (Angle Center, Angle HalfWidth, DateTime Activation)[] ForbiddenDirections { get; init; } = [];

    public bool ModeActive(DateTime now) =>
        now.AddSeconds(EncounterHintPlanner.ImpactLeadSeconds) >= ModeActivation
        && (ModeFinish == default || now <= ModeFinish);

    public bool HoldMovement(DateTime now) =>
        Mode is EncounterMovementMode.NoMovement or EncounterMovementMode.Pyretic && ModeActive(now);

    public bool RequireMovement(DateTime now) =>
        KeepMoving || Mode == EncounterMovementMode.Freezing && ModeActive(now);
}
