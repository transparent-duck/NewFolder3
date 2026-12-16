using System.Numerics;
using System.Threading;
using PreEcho.Geometry;

namespace PreEcho;

/// <summary>A destination or a positioning preference scoped to one encounter.</summary>
public readonly record struct NavigationGoal(Vector3 Position, float Radius, ulong EncounterId = 0)
{
    public bool Replaces(NavigationGoal previous) => EncounterId != previous.EncounterId ||
        EncounterId == 0 && (Radius != previous.Radius || Vector3.DistanceSquared(Position, previous.Position) > .01f);
}

public readonly record struct NavigationRequest(DateTime Now, Vector2 Position, Vector2 Goal,
    float GoalRadius, float Speed, INavigationGrid? Map, EncounterPlanningSnapshot? Encounter = null)
{
    public DateTime? PreferredCastHoldUntil { get; init; }
    public bool TraceRecovery { get; init; }
    public NavigationRegionGoal? Region { get; init; }
    public float PlayerHeight { get; init; }
    public ulong PlayerId { get; init; }
    public NavigationObservation? Observation { get; init; }
    public EncounterRoute? Continuation { get; init; }
    public int ContinuationIndex { get; init; }
    public NavigationFollower? Follower { get; init; }
    public NavigationPath? PreparedPath { get; init; }
    public ulong AttackApproachTarget { get; init; }
    public IntervalSearchBudget? IntervalBudget { get; init; } = IntervalSearchBudget.Synchronous;
    public TimeSpan RiskHandoffAllowance { get; init; }
    public Action<EncounterRoute, INavigationGrid?>? PublishRiskIncumbent { get; init; }
}

/// <summary>One planning entry: spatial A*, safe intervals, or history-dependent search.</summary>
public sealed class NavigationPlanner
{
    private readonly EncounterHintPlanner _timed = new();
    private readonly GridAStar.Search _spatial = new();
    private NavigationRegionSearch? _regionSearch;
    public Func<Action, Task>? ScheduleRegion { get; init; }
    private readonly List<Vector3> _path = new(), _rawPath = new();
    private EncounterTerrainGrid? _arenaGrid;
    private LocalNavigationGrid? _localGrid;
    private INavigationGrid? _lastSpatialGrid;
    private Vector2 _lastGoal;
    private float _lastGoalRadius;
    private NavigationPath? _lastPreparedPath;
    private INavigationGrid? _reentryGrid;
    private EncounterRoute? _reentryRoute;
    private bool UsesSpatialRoute => Solver is "astar" or "direct";
    public INavigationGrid? CurrentTerrain { get; private set; }
    public string Solver { get; private set; } = "none";
    public string Work { get; private set; } = "none";
    public int SearchEvaluations => UsesSpatialRoute ? 1 : _timed.SearchEvaluations;
    public int SearchExtensions => UsesSpatialRoute ? 0 : _timed.SearchExtensions;
    public string? SearchExit => UsesSpatialRoute ? null : _timed.SearchExit;
    public double FirstWaveSeconds => _timed.FirstWaveSeconds;
    public double SecondWaveSeconds => _timed.SecondWaveSeconds;
    public int IntervalExpanded => UsesSpatialRoute ? 0 : _timed.IntervalExpanded;
    public bool IntervalBudgetReached => !UsesSpatialRoute && _timed.IntervalBudgetReached;
    public int CandidateCount => UsesSpatialRoute ? 1 : _timed.CandidateCount;
    public IReadOnlyList<Vector3> RawPath => _rawPath;

    public void Reset()
    {
        _regionSearch?.Synchronize(null);
        _timed.Reset();
        _localGrid = null; _arenaGrid = null;
        ClearRouteState();
    }

    public void ResetRoute()
    {
        _timed.ResetRoute();
        ClearRouteState();
    }

    private void ClearRouteState()
    {
        _path.Clear(); _rawPath.Clear();
        _lastSpatialGrid = null; _lastPreparedPath = null;
        _reentryGrid = null; _reentryRoute = null;
        CurrentTerrain = null; Solver = Work = "none";
    }

    public EncounterRoute Plan(in NavigationRequest request, CancellationToken token)
    {
        var q = request;
        var encounter = q.Encounter;
        var identity = encounter?.EncounterId ?? 0;
        EncounterRoute Empty(string reason, NavigationPlanResult issue = NavigationPlanResult.Fault) =>
            new(identity, q.Now, EncounterRouteKind.NoRoute, [], 0, 0, 0, reason) { PlanResult = issue };
        if (!float.IsFinite(q.Speed) || q.Speed <= 0 || !float.IsFinite(q.GoalRadius) || q.GoalRadius < 0
            || !float.IsFinite(q.Position.X) || !float.IsFinite(q.Position.Y)
            || !float.IsFinite(q.Goal.X) || !float.IsFinite(q.Goal.Y)) return Empty("invalid-navigation-request");
        var displacementKnown = encounter != null && (q.Observation?.Displacement ?? encounter.Displacement) != null;
        if (!displacementKnown && (q.Observation is { MovementLocked: true } or { ForcedMovement: true }) ||
            encounter?.Hints?.HoldMovement(q.Now) == true)
        {
            Solver = "hold"; Work = encounter?.Hints?.AwaitingDisplacement == true ? "awaiting-displacement-timing"
                : q.Observation?.MovementLocked == true || encounter?.Hints?.HoldMovement(q.Now) == true
                ? "movement-locked" : "native-displacement";
            return new(identity, q.Now, EncounterRouteKind.Ready,
                [new(q.Position, 0), new(q.Position, .1) { CommandVelocity = Vector2.Zero }], 0, 0, 0, Work)
                { AllowCorrection = false, Complete = false };
        }
        INavigationGrid? grid = q.Map;
        if (encounter is { UsesDutyTerrain: true })
        {
            // Search a bounded window of the actual duty grid. The cell centers
            // and segment tests include the same walls and doors as ordinary A*.
            if (grid != null)
            {
                _localGrid = LocalNavigationGrid.For(grid, encounter, q.Position, q.Now, _localGrid);
                grid = _localGrid;
            }
        }
        else if (encounter != null)
        {
            if (_arenaGrid == null || !_arenaGrid.Matches(encounter))
                _arenaGrid = new(encounter, token);
            grid = new MechanicNavigationGrid(_arenaGrid, encounter);
        }
        CurrentTerrain = encounter is { UsesDutyTerrain: true } ? q.Map : grid;
        if (encounter?.PositionGoal != null)
            q = q with { Region = null, PreparedPath = null, AttackApproachTarget = 0 };
        var temporal = encounter?.RequiresTimedPlanning == true;
        var player = new Vector3(q.Position.X, q.PlayerHeight, q.Position.Y);
        bool refreshRegion = q.Region?.ObservePlayer(CurrentTerrain, player, q.Now) == true;
        _regionSearch?.Synchronize(q.Region);
        if (!temporal && q.Region is { Holding: true })
        {
            _rawPath.Clear();
            Solver = "astar"; Work = "region-in-range";
            return new(identity, q.Now, EncounterRouteKind.Ready, [new(q.Position, 0)], 0, 0, 0, Work) { Timed = false };
        }
        if (grid == null) { Solver = "none"; Work = "terrain-unavailable"; return Empty(Work, NavigationPlanResult.Unavailable); }
        var start = new Vector3(q.Position.X, 0, q.Position.Y);
        if (!NavigationGrid.CanOccupy(grid, start))
        {
            // The observed position can lie outside the rasterized walkable
            // region. Return to the closest stand with room for the follower's stop.
            Solver = "direct"; Work = "terrain-reentry";
            var bossFloor = encounter?.PhysicalBossFloor;
            if (bossFloor != null && !bossFloor.HasGroundBetween(q.Position, q.Position))
                return Empty("outside-boss-floor");
            var insideTrackingMargin = bossFloor != null && !bossFloor.CanTraverse(q.Position, q.Position);
            Func<Vector2, Vector2, bool>? recoverySegment = bossFloor == null ? null :
                (from, to) => (insideTrackingMargin ? bossFloor.HasGroundBetween(from, to) : bossFloor.CanTraverse(from, to))
                    && EncounterGeometry.ArenaSegmentLegal(encounter!, from, to);
            if (_reentryRoute != null && _reentryRoute.EncounterId == identity
                && ReferenceEquals(_reentryGrid, grid.Topology))
            {
                var end = _reentryRoute.Points[^1].Position;
                if (NavigationGrid.CanStopAt(grid, new(end.X, 0, end.Y)) &&
                    (recoverySegment == null || recoverySegment(q.Position, end))) return _reentryRoute;
            }
            _reentryGrid = grid.Topology;
            _reentryRoute = null;
            _rawPath.Clear();
            if (NavigationGrid.NearestStopXZ(grid, start, token, recoverySegment) is not { } nearest)
                return Empty("terrain-no-reentry-stand", NavigationPlanResult.NoPath);
            var destination = new Vector2(nearest.X, nearest.Z);
            _rawPath.Add(start); _rawPath.Add(nearest);
            return _reentryRoute = new(identity, q.Now, EncounterRouteKind.Ready,
                [new(q.Position, 0), new(destination, Vector2.Distance(q.Position, destination) / q.Speed)],
                0, 0, 0, Work) { Timed = false, Complete = false, AllowCorrection = false, PlanResult = NavigationPlanResult.Reentry };
        }
        if (_reentryRoute != null)
        {
            _reentryRoute = null; _reentryGrid = null;
            _timed.ResetRoute();
            q = q with { Continuation = null, ContinuationIndex = 0 };
        }
        if (q.Region is { } region)
        {
            _regionSearch ??= new(region, ScheduleRegion);
            _regionSearch.Resolve(CurrentTerrain ?? grid, player, refreshRegion, q.Now, token);
            var approach = region.Path;
            if (!region.Holding && approach == null && !temporal)
            {
                Solver = "astar";
                Work = region.Unreachable ? "region-unreachable" :
                    region.SearchProgress.Status == GridSearchStatus.Unavailable ? "region-unavailable" : "region-search";
                return Empty(Work, region.Unreachable ? NavigationPlanResult.NoPath :
                    region.SearchProgress.Status == GridSearchStatus.Unavailable
                        ? NavigationPlanResult.Unavailable : NavigationPlanResult.Searching);
            }
            // With a hazard and no approach path yet the timed solver can still escape.
            var point = approach?.Points[^1];
            q = q with { Goal = point is { } p ? new(p.X, p.Z) : q.Position,
                GoalRadius = NavigationFollower.Arrival, PreparedPath = approach };
        }
        if (temporal)
        {
            _rawPath.Clear();
            var publish = q.PublishRiskIncumbent;
            var timed = new EncounterRouteRequest(encounter!, q.Now, q.PlayerId,
                q.Position, q.Goal, q.GoalRadius, q.Speed, default)
            { PreferredCastHoldUntil = q.PreferredCastHoldUntil, Grid = grid, Terrain = grid, TraceRecovery = q.TraceRecovery, Observation = q.Observation, Region = q.Region,
                Continuation = q.Continuation, ContinuationIndex = q.ContinuationIndex, Follower = q.Follower,
                IntervalBudget = q.IntervalBudget, RiskHandoffAllowance = q.RiskHandoffAllowance,
                PublishRiskIncumbent = publish == null ? null : route => publish(route, grid) };
            var result = _timed.Plan(timed, token);
            Solver = _timed.Solver; Work = _timed.Work;
            return result;
        }
        Solver = "astar"; Work = "search";
        var goal = new Vector3(q.Goal.X, 0, q.Goal.Y);
        var inside = encounter == null || encounter.Arena.Contains(new WPos(q.Position.X, q.Position.Y) - encounter.ArenaCenter);
        var range = new NavigationRange(q.GoalRadius);
        if (inside && range.HasArrived(start, goal))
            return new(identity, q.Now, EncounterRouteKind.Ready, [new(q.Position, 0), new(q.Position, .1)], 0, 0, 0, "astar-arrived") { Timed = false };
        if (ReferenceEquals(_lastSpatialGrid, grid.Topology) && _lastGoal == q.Goal && _lastGoalRadius == q.GoalRadius
            && ReferenceEquals(_lastPreparedPath, q.PreparedPath)
            && q.Continuation is { PlanResult: NavigationPlanResult.SpatialPath } previous
            && q.ContinuationIndex + 1 < previous.Points.Length)
        {
            var first = q.ContinuationIndex + 1;
            var next = previous.Points[first].Position;
            if (grid.CanTraverse(start, new Vector3(next.X, 0, next.Y)) ||
                grid is INavigationBitmap && new SpatialPolyline(previous.Points).Join(grid, start, first) != null)
            { Work = "reuse"; return previous; }
        }
        _lastSpatialGrid = grid.Topology; _lastGoal = q.Goal; _lastGoalRadius = q.GoalRadius; _lastPreparedPath = q.PreparedPath;
        if (TryUsePreparedPath(q.PreparedPath, grid, start, goal, range)) Work = "prepared-path";
        else if (q.Region != null)
        {
            // The local topology or join changed. Reopen the region search so
            // a point-goal nearest-free substitution cannot become a valid stand.
            q.Region.Invalidate();
            return Empty("region-path-disconnected", NavigationPlanResult.Searching);
        }
        else if (q.AttackApproachTarget != 0)
        {
            Work = "attack-approach";
            _path.Clear();
            _rawPath.Clear();
            _spatial.Begin(grid, start, point => range.HasArrived(point, goal),
                point => Math.Max(0, range.Distance(point, goal) - range.StoppingRadius));
            _spatial.Step(int.MaxValue, double.PositiveInfinity, token);
            token.ThrowIfCancellationRequested();
            if (_spatial.Status != GridSearchStatus.Found)
                return _spatial.Status == GridSearchStatus.Exhausted
                    ? Empty("attack-approach-unreachable", NavigationPlanResult.NoPath)
                    : Empty("attack-approach-unavailable", NavigationPlanResult.Unavailable);
            _spatial.CopyPath(_path, _rawPath);
        }
        else if (!GridAStar.TryFindPath(grid, start, goal, _path, _rawPath, _spatial, token, out var searchStatus))
            return searchStatus == GridSearchStatus.Exhausted
                ? Empty("terrain-unreachable", NavigationPlanResult.NoPath)
                : Empty("terrain-unavailable", NavigationPlanResult.Unavailable);
        var points = new List<EncounterRoutePoint> { new(q.Position, 0) };
        double seconds = 0;
        foreach (var point in _path)
        {
            var p2 = new Vector2(point.X, point.Z);
            var distance = Vector2.Distance(points[^1].Position, p2);
            if (distance <= 1e-5f) continue;
            seconds += distance / q.Speed;
            points.Add(new(p2, seconds));
        }
        var endpoint = points[^1].Position;
        var complete = range.HasArrived(new(endpoint.X, 0, endpoint.Y), goal);
        if (points.Count == 1) return Empty("terrain-unreachable", NavigationPlanResult.NoPath);
        bool approachOnly = q.AttackApproachTarget != 0;
        return new(identity, q.Now, EncounterRouteKind.Ready, points.ToArray(), 0, 0, 0, approachOnly ? "attack-approach" : "astar")
        {
            Timed = false, Complete = complete, AllowCorrection = !approachOnly,
            PlanResult = approachOnly ? NavigationPlanResult.AttackApproach : NavigationPlanResult.SpatialPath
        };
    }

    private bool TryUsePreparedPath(NavigationPath? route, INavigationGrid grid,
        Vector3 start, Vector3 goal, NavigationRange range)
    {
        if (route is not { Points.Length: > 0 }
            || !range.HasArrived(route.Points[^1], goal)) return false;
        if (route.Join(grid, start) is not { } join) return false;
        for (int i = join.Next + 1; i < route.Points.Length; ++i)
            if (!grid.CanTraverse(route.Points[i - 1], route.Points[i])) return false;
        _path.Clear(); _rawPath.Clear();
        _path.Add(join.Aim);
        for (int i = join.Next; i < route.Points.Length; ++i) _path.Add(route.Points[i]);
        _rawPath.AddRange(_path);
        return true;
    }
    public static bool ArenaChanged(EncounterPlanningSnapshot? planned, EncounterPlanningSnapshot? current) =>
        planned != null && current != null &&
        (!ReferenceEquals(planned.Arena, current.Arena) || planned.ArenaCenter != current.ArenaCenter);

    // A new damage-bearing route may depend on deliberately making a launch.
    // Even straight travel at full speed must still be able to reach that footpoint.
    public static bool CanReachPlannedLaunch(EncounterRoute route, in NavigationObservation observation, float speed)
    {
        if (!route.IntervalTiming || route.PredictedHits == 0 || observation.ForcedMovement) return true;
        var elapsed = (observation.At - route.OriginUtc).TotalSeconds;
        var points = route.Points;
        for (var i = 1; i < points.Length; ++i)
        {
            if (!points[i].GameDriven || points[i].Seconds <= elapsed) continue;
            var launch = points[i - 1];
            if (launch.GameDriven) continue;
            var startup = EncounterRouteRequest.IsStopped(observation.Velocity) ? EncounterRouteRequest.StartupSeconds : 0;
            var reach = Math.Max(0, launch.Seconds - elapsed - startup) * speed + NavigationFollower.Arrival;
            return Vector2.DistanceSquared(observation.Position, launch.Position) <= reach * reach;
        }
        return true;
    }

    /// <summary>Resolve spatial progress at the observed position, both for a proposed handoff and for execution.</summary>
    public static NavigationCommand Follow(NavigationFollower follower, in NavigationObservation observation,
        INavigationGrid? terrain)
    {
        if (observation.MovementLocked || observation.ForcedMovement ||
            terrain is not INavigationBitmap grid || follower.Plan is not
            { Timed: false, PlanResult: NavigationPlanResult.SpatialPath or NavigationPlanResult.AttackApproach } route ||
            follower.Index + 1 >= route.Points.Length)
            return follower.Step(observation);

        var player = observation.Position;
        var line = new SpatialPolyline(route.Points);
        if (line.Join(grid, new(player.X, 0, player.Y), follower.Index + 1) is not { } join)
            return new(NavigationCommandKind.Replan, player);
        return follower.Step(observation, join);
    }

    /// <summary>Check the next command against the latest movement constraints.</summary>
    public static bool CanStart(EncounterRoute route, in NavigationObservation observation,
        in NavigationCommand command, EncounterPlanningSnapshot? encounter, INavigationGrid? terrain,
        float speed, double untilReplan, EncounterPlanningSnapshot? planned = null)
    {
        if (route.ReplanAtEnd)
        {
            untilReplan = Math.Min(untilReplan, route.Points[^1].Seconds - (observation.At - route.OriginUtc).TotalSeconds);
            if (untilReplan <= 0) return command.Kind != NavigationCommandKind.Move;
        }
        var from = command.Correction ?? observation.Position;
        var to = command.Target;
        if (planned != null && encounter?.PositionGoal != planned.PositionGoal) return false;
        if (encounter?.ChangesSurvivability(route, planned) == true)
            return false;
        var arenaChanged = ArenaChanged(planned, encounter);
        if (arenaChanged && encounter is { } revised)
        {
            if (command.Correction.HasValue && !EncounterGeometry.GeometryLegal(revised, observation.Position, from)) return false;
            if (command.Kind is NavigationCommandKind.Wait or NavigationCommandKind.Complete)
            {
                if (!revised.Arena.Contains(new WPos(from.X, from.Y) - revised.ArenaCenter) ||
                    !EncounterGeometry.GeometryLegal(revised, from, from)) return false;
                if (!command.WaitingForReceipt && EncounterHazardRules.Evaluate(revised.Hazards,
                    from, from, 0, untilReplan, observation.At) is not { GeometryValid: true, Hits: 0 }) return false;
                if (!command.WaitingForReceipt)
                    foreach (var orbit in revised.MovingObstacles)
                        if (EncounterOrbit.Window(orbit, from, observation.At, 0, untilReplan,
                            EncounterHintPlanner.HintMargin, out _, out _, out _)) return false;
            }
        }
        if (command.WaitingForReceipt && encounter is { } current)
        {
            var elapsed = (observation.At - route.OriginUtc).TotalSeconds;
            var remaining = route.Points[route.ReceiptStop + 1].Seconds - elapsed;
            var wait = Math.Min(untilReplan, remaining);
            if (wait <= 0) return false;
            var stationary = EncounterHazardRules.Evaluate(current.Hazards, from, from, 0, wait, observation.At);
            if (!stationary.GeometryValid || stationary.Hits != 0) return false;
            foreach (var orbit in current.MovingObstacles)
                if (EncounterOrbit.Window(orbit, from, observation.At, 0, wait, EncounterHintPlanner.HintMargin,
                    out _, out _, out _)) return false;
        }
        if (command.Kind != NavigationCommandKind.Move) return true;
        var floorFrom = new Vector3(from.X, 0, from.Y);
        var floorTo = new Vector3(to.X, 0, to.Y);
        if (encounter != null && terrain is MechanicNavigationGrid)
            terrain = arenaChanged ? null : new MechanicNavigationGrid(terrain.Topology, encounter);
        // A return from outside the grid can cross its boundary. The target
        // must still be standable in the latest terrain.
        if (route.PlanResult == NavigationPlanResult.Reentry && !arenaChanged)
            return terrain != null && NavigationGrid.CanStopAt(terrain, floorTo);
        if (terrain?.CanTraverse(floorFrom, floorTo) == false) return false;
        if (encounter == null) return true;

        var delta = to - from;
        var distance = delta.Length();
        if (distance <= 1e-6f || speed <= 0) return true;
        var duration = Math.Min(untilReplan, distance / speed);
        if (duration <= 0) return true;
        var end = from + delta * (float)(duration * speed / distance);
        if (!EncounterGeometry.GeometryLegal(encounter, from, end)) return false;
        foreach (var hazard in encounter.Hazards.AsSpan())
        {
            var actual = CheckHazard(hazard, from, end, 0, duration, observation.At, allowTerrainEscape: !command.Correction.HasValue);
            if (!actual.GeometryValid) return false;
            if (actual.Hits == 0) continue;
            if (route.PredictedHits == 0 || planned == null ||
                !WasPlanned(route, planned.Hazards, hazard, observation.At, duration)) return false;
        }
        return true;
    }

    private static EncounterTransitionResult CheckHazard(EncounterHazard hazard, Vector2 from, Vector2 to,
        double begin, double end, DateTime now, bool allowTerrainEscape = false) =>
        EncounterHazardRules.Evaluate(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref hazard, 1),
            from, to, begin, end, now, allowExistingExposure: true, allowTerrainEscape: allowTerrainEscape);

    private static bool WasPlanned(EncounterRoute route, EncounterHazard[] planned,
        EncounterHazard live, DateTime now, double duration)
    {
        var elapsed = (now - route.OriginUtc).TotalSeconds;
        foreach (var hazard in planned)
        {
            if (hazard.Kind != live.Kind || hazard.SourceId != live.SourceId || hazard.Activation != live.Activation ||
                hazard.Damage != live.Damage || hazard.ObservedVulnerability != live.ObservedVulnerability
                || !Equals(hazard.Shape, live.Shape) && (hazard.Geometry == null || hazard.Geometry != live.Geometry))
                continue;
            var points = route.Points;
            for (var i = 1; i < points.Length; ++i)
            {
                var a = points[i - 1];
                var b = points[i];
                if (a.Seconds >= elapsed + duration) break;
                var start = Math.Max(elapsed, a.Seconds);
                var end = Math.Min(elapsed + duration, b.Seconds);
                if (start >= end || b.GameDriven) continue;
                var from = Vector2.Lerp(a.Position, b.Position, (float)((start - a.Seconds) / (b.Seconds - a.Seconds)));
                var to = Vector2.Lerp(a.Position, b.Position, (float)((end - a.Seconds) / (b.Seconds - a.Seconds)));
                if (CheckHazard(hazard, from, to, start - elapsed, end - elapsed, now) is { GeometryValid: true, Hits: > 0 })
                    return true;
            }
        }
        return false;
    }
}

/// <summary>The same directed terrain constraints are queried by all three searchers.</summary>
internal sealed class MechanicNavigationGrid(INavigationGrid grid, EncounterPlanningSnapshot snapshot) : INavigationGrid
{
    public bool HasStopClearance(Vector3 position) => UsesOnlyArenaGeometry
        ? grid.HasStopClearance(position)
        : EncounterGeometry.HasStopClearance(snapshot, position);
    internal bool UsesOnlyArenaGeometry { get; } = grid is EncounterTerrainGrid &&
        snapshot.StaticObstacles.Length == 0 && snapshot.TemporaryObstacles.Length == 0;
    public INavigationGrid Topology => grid.Topology;
    public int Width => grid.Width;
    public int Height => grid.Height;
    public (int x, int y) WorldToGrid(Vector3 p) => grid.WorldToGrid(p);
    public Vector3 GridToWorld(int x, int y) => grid.GridToWorld(x, y);
    public bool IsFree(int x, int y)
    {
        if (!grid.IsFree(x, y)) return false;
        return UsesOnlyArenaGeometry || CanStand(grid.GridToWorld(x, y));
    }
    public bool CanStand(Vector3 position) => grid.CanStand(position) &&
        (UsesOnlyArenaGeometry || EncounterGeometry.GeometryLegal(snapshot, new(position.X, position.Z), new(position.X, position.Z)));
    public bool CanTraverse(Vector3 from, Vector3 to) =>
        grid.CanTraverse(from, to) && (UsesOnlyArenaGeometry || EncounterGeometry.GeometryLegal(snapshot, new(from.X, from.Z), new(to.X, to.Z)));
}
