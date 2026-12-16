using PreEcho;
namespace Gameplay.Dalamud.Navigation;

public enum NavigationStatus { Idle, Planning, Moving, Arrived, Blocked, Unreachable, Failed, NoPath, Unavailable }
public readonly record struct NavigationReceipt(NavigationStatus Status, bool OwnsMovement,
    bool HazardIntervening, float? RemainingDistance, NavigationRegionExhaustion? Exhaustion, string? FailureReason)
{
    public int SearchExpanded { get; init; }
    public long? PendingPlanId { get; init; }
    public bool FixedNoPath { get; init; }
    public long FailedPlanId { get; init; }
    public bool Arrived => OwnsMovement && Status == NavigationStatus.Arrived;

    internal static NavigationReceipt FromStep(NavigationState state, bool manual, bool locked, bool hazard,
        float? remaining, NavigationRegionExhaustion? exhaustion, NavigationPlanResult issue, int expanded,
        string? failure, long failedPlanId)
    {
        var status = manual || locked ? NavigationStatus.Blocked :
            exhaustion != null ? NavigationStatus.Unreachable :
            state == NavigationState.Arrived ? NavigationStatus.Arrived :
            state == NavigationState.Moving ? NavigationStatus.Moving :
            state == NavigationState.Failed ? NavigationStatus.Failed :
            issue switch
            {
                NavigationPlanResult.Unavailable => NavigationStatus.Unavailable,
                NavigationPlanResult.NoPath => NavigationStatus.NoPath,
                NavigationPlanResult.Fault => NavigationStatus.Failed,
                _ => NavigationStatus.Planning
            };
        return new(status, !manual, hazard, remaining, exhaustion, failure)
        {
            SearchExpanded = expanded,
            FailedPlanId = issue is NavigationPlanResult.None or NavigationPlanResult.Searching ? 0 : failedPlanId
        };
    }
}

public readonly record struct CombatTacticalSnapshot(ExecutionRestrictions Restrictions, bool ForcedMovement,
    ulong? PreferredTargetId, DateTime? PositionDeadline, (DateTime Start, DateTime End)? DowntimeWindow,
    bool AutoMoveActive, bool IsMovingNow, DateTime? NextPlannedMoveAt, double? PlannedMoveDurationSeconds,
    double? CompletionSlackSeconds);
