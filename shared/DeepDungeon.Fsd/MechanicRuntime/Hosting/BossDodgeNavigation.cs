using System.Numerics;
using DeepDungeon.MechanicGeometry;
namespace MasterPlayer.MechanicRuntime;

// Ordinary duty navigation only controls the character during a boss telegraph.
public sealed class BossDodgeNavigation
{
    private readonly NavigationPlanner _planner = new();
    private readonly NavigationFollower _follower = new();
    private EncounterPlanningSnapshot? _planned;
    private DateTime _plannedAt;
    public bool TraceRecovery { get; init; }
    public IntervalSearchBudget? IntervalBudget { get; init; } = IntervalSearchBudget.Synchronous;
    public EncounterRoute? LastDecision { get; private set; }
    public string? RouteReason => LastDecision?.Reason;
    public string? SearchExit => _planner.SearchExit;
    public double? RiskIncumbentMilliseconds { get; private set; }
    internal bool? RiskIncumbentPositionGoalPending { get; private set; }
    public bool HasRoute => LastDecision?.Kind == EncounterRouteKind.Ready;

    public static bool HasMovementHints(EncounterPlanningSnapshot s) =>
        s.PositionGoal != null || s.MovingObstacles.Length != 0 || s.Hazards.Length != 0 || s.Knockbacks.Length != 0 || s.ChasingHazards.Length != 0
        || s.Displacement != null || s.PathMechanic != null || s.Hints is { KeepMoving: true } or { Goals.Length: > 0 }
        or { Mode: not EncounterMovementMode.Normal };

    public void Reset()
    {
        if (_planned == null) return;
        _planned = null;
        _planner.Reset();
        _follower.Reset();
        LastDecision = null;
    }

    public NavigationCommand Step(EncounterPlanningSnapshot? snapshot, in NavigationObservation observation,
        ulong playerId, float height, float speed, INavigationGrid? terrain = null)
    {
        var pos = observation.Position;
        var now = observation.At;
        if (snapshot == null || !HasMovementHints(snapshot)
            || snapshot.BossDead || observation.MovementLocked
            || now < snapshot.CapturedAt || (now - snapshot.CapturedAt).TotalSeconds > .5
            || snapshot.PhysicalBossFloor == null && !snapshot.Arena.Contains(new WPos(pos.X, pos.Y) - snapshot.ArenaCenter))
        {
            Reset();
            return new(NavigationCommandKind.Wait, pos);
        }
        if (_planned?.EncounterId != snapshot.EncounterId) Reset();
        if ((now - _plannedAt).TotalMilliseconds >= 100 || !snapshot.HasSameMovementConstraints(_planned) ||
            snapshot.ChangesSurvivability(_follower.Plan, _planned))
        {
            RiskIncumbentMilliseconds = null;
            RiskIncumbentPositionGoalPending = null;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var route = _planner.Plan(new(now, pos, pos, NavigationFollower.Arrival, speed, terrain, snapshot)
            {
                TraceRecovery = TraceRecovery, PlayerId = playerId, PlayerHeight = height, Observation = observation,
                Continuation = _follower.Plan, ContinuationIndex = _follower.Index, Follower = _follower,
                IntervalBudget = IntervalBudget,
                PublishRiskIncumbent = TraceRecovery ? (incumbent, _) =>
                {
                    RiskIncumbentMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    RiskIncumbentPositionGoalPending = incumbent.Assessment?.PositionGoalPending;
                } : null
            }, default);
            _plannedAt = now;
            LastDecision = route;
            _follower.Adopt(route);
        }
        _planned = snapshot;
        return _follower.Step(observation);
    }
}
