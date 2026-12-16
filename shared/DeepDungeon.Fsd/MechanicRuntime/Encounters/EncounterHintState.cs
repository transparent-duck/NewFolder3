using System;
using System.Numerics;
using PreEcho.Geometry;

namespace PreEcho;

public enum EncounterMovementMode { Normal, Pyretic, NoMovement, Freezing, Misdirection }

public sealed record EncounterHintTarget(ulong Id, Vector3 Position, float Radius);

/// <summary>
/// A frame-scoped view of encounter navigation policy. Geometry and goal
/// delegates are evaluated synchronously on the framework thread.
/// </summary>
public sealed record EncounterHintState(
    EncounterMovementMode Mode, DateTime ModeActivation, DateTime ModeFinish, ulong PreferredTargetId)
{
    internal static readonly EncounterHintState Empty = new(EncounterMovementMode.Normal, default, default, 0);
    public bool KeepMoving { get; init; }
    // A physical loss of control has exact interval semantics. A voluntary
    // stop (NoMovement/Pyretic) still uses the normal pre-impact lead.
    public (DateTime Start, DateTime End)? WalkLock { get; init; }
    public bool AwaitingDisplacement { get; init; }
    internal bool HasWalkConstraint => WalkLock != null || AwaitingDisplacement ||
        KeepMoving || Mode != EncounterMovementMode.Normal;
    public StackPositionGoal[] StackGoals { get; init; } = [];
    public string ModuleName { get; init; } = "";
    // A candidate from the generic enemy list alone does not override FSD targeting.
    public bool HasTargetDirective { get; init; }
    public bool HoldFire => HasTargetDirective && AttackTarget == null;
    public EncounterHintTarget? AttackTarget { get; init; }
    public Angle? LockedFacing { get; init; }
    public DateTime FacingExpire { get; init; }
    public (Angle Center, Angle HalfWidth, DateTime Activation)[] ForbiddenDirections { get; init; } = [];

    public bool ModeActive(DateTime now) =>
        now.AddSeconds(EncounterHintPlanner.ImpactLeadSeconds) >= ModeActivation
        && (ModeFinish == default || now <= ModeFinish);

    public bool HoldMovement(DateTime now) =>
        AwaitingDisplacement || WalkLock is { } span && now >= span.Start && now < span.End ||
        Mode is EncounterMovementMode.NoMovement or EncounterMovementMode.Pyretic && ModeActive(now);

    public bool RequireMovement(DateTime now) =>
        KeepMoving || Mode == EncounterMovementMode.Freezing && ModeActive(now);
}
