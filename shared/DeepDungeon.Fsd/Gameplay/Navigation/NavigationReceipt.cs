using MasterPlayer.MechanicRuntime;
namespace Gameplay.Dalamud.Navigation;

public enum NavigationStatus { Idle, Planning, Moving, Arrived, Blocked, Unreachable, Failed }
public readonly record struct NavigationReceipt(NavigationStatus Status, bool OwnsMovement,
    bool HazardIntervening, float? RemainingDistance, NavigationRegionExhaustion? Exhaustion, string? FailureReason);

public readonly record struct CombatTacticalSnapshot(ExecutionRestrictions Restrictions, bool ForcedMovement,
    ulong? PreferredTargetId, DateTime? PositionDeadline, (DateTime Start, DateTime End)? DowntimeWindow,
    bool AutoMoveActive, bool IsMovingNow, DateTime? NextPlannedMoveAt, double? PlannedMoveDurationSeconds,
    double? CompletionSlackSeconds);
