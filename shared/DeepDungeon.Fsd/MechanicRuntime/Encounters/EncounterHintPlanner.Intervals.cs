using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using DeepDungeon.MechanicGeometry;
using DeepDungeon.MechanicPlanning;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    // Numerical separation only, not an assumed duration of a damage effect.
    private const double TimeEpsilon = 0.000001;
    private const int DirectCandidates = 32;
    private double _planningHorizon;
    private bool _allowExposedTerminal;
    private readonly record struct Window(double Start, double End);
    private readonly record struct WindowRange(int Start, int Count);
    private readonly record struct GuideCursor(int Index, int Last, int Direction);
    private readonly record struct TimedTarget(double At, int Phase, bool Launch);
    private enum IntervalStep { Walk, Wait, Displacement }
    private readonly record struct LandingState(Vector2 Position, Window Window, int Phase, bool PositionGoalContact, float Radius);
    private struct SafeState(int node, Window window)
    {
        public int Node = node;
        public Window Window = window;
        public double Arrival = double.PositiveInfinity;
        public double Departure;
        public int Parent = -1;
        public int Knockback;
        public Vector2? ExactPosition;
        public IntervalStep Step;
        public int Interval = -1;
        public bool PositionGoalContact;
        public float LandingRadius;
        public double LandingTravelReserve;
        public double KnockbackSlack = double.PositiveInfinity;
        public int NextLabel = -1;
        public bool Dominated;
        public double Travel, Soft, Margin;
        public float Exposure;
    }

    // Storage survives replans; contacts must not survive a new hint frame.
    private WindowRange[] _nodeIntervals = [];
    private int[] _bestLabels = [];
    private int _intervalCount;
    private Window?[] _windows = [];
    private bool[] _initialExposure = [];
    private float[] _goalCosts = [];
    private byte[] _stopTerrain = [];
    private readonly List<SafeState> _states = new();
    private readonly List<Window> _blocks = new();
    private readonly List<Window> _edgeWindows = new();
    private readonly Dictionary<(int From, int To), WindowRange> _edgeRanges = new();
    private readonly Dictionary<(int From, int To), bool> _edgeGeometry = new();
    private readonly PriorityQueue<int, (double Margin, double Rank, double NegSlack, double Arrival, double Cost, double Travel)> _intervalQueue = new();
    private readonly Dictionary<LandingState, int> _landings = new();
    private bool _prioritizeTimedProgress;
    private bool _preferKnockbackSlack;
    private float _goalTimeFloor, _goalTimeScale;
    private bool _prioritizeGoalTravel;
    private readonly List<TimedTarget> _timedTargets = new();
    private readonly List<List<int>> _guideSites = new();
    private readonly List<List<WindowRange>> _guideRows = new();
    private readonly HashSet<(Vector2 Position, int Event, bool PositionGoalContact, float LandingRadius, double LandingTravelReserve, double Slack, double Exposure)> _eventWaits = new();
    private readonly PriorityQueue<GuideCursor, (float Distance, int Node)> _shortcutCandidates = new();
    private readonly PriorityQueue<int, (float Goal, float Distance)> _directCandidates = new();
    private readonly List<float[]> _directBlockers = new();
    private readonly List<(int Node, float Goal)> _safeLandings = new();
    private readonly List<int> _chain = new();
    private readonly List<EncounterRoutePoint> _routePoints = new();
    public int IntervalExpanded { get; private set; }
    public bool IntervalBudgetReached { get; private set; }

    private void ResetIntervals()
    {
        _states.Clear(); _blocks.Clear(); _edgeWindows.Clear(); _edgeRanges.Clear();
        _edgeGeometry.Clear();
        _intervalQueue.Clear(); _directCandidates.Clear(); _directBlockers.Clear(); _safeLandings.Clear(); _chain.Clear(); _routePoints.Clear();
        _landings.Clear(); _timedTargets.Clear(); _eventWaits.Clear(); _shortcutCandidates.Clear();
        IntervalExpanded = 0; IntervalBudgetReached = false;
    }

    private (EncounterRoute? Route, EncounterRoute? TerrainPrefix) PlanIntervals(EncounterRouteRequest zeroHit,
        CancellationToken token, EncounterForwardProblem problem, PlanScore incumbent, Action<EncounterRoute>? publish)
    {
        var safe = PlanIntervals(zeroHit, token);
        if (safe is { Complete: true, Assessment: { GeometryFailures: 0, Failures: 0,
                RecoveryPending: false, PositionGoalPending: false } })
            return (safe, null);
        if (safe is { Complete: true, Assessment: { } score } && score.CompareTo(incumbent) < 0) incumbent = score;
        if (CandidateBudgetExpired() || incumbent is { GeometryFailures: 0, Failures: 0 })
            return (safe, null);
        var risk = SearchRiskIntervals(problem, incumbent, publish, out var prefix);
        return (risk ?? safe, prefix);
    }

    private EncounterRoute? PlanIntervals(EncounterRouteRequest q, CancellationToken token, bool directOnly = false)
    {
        ResetIntervals();
        if (CandidateBudgetExpired()) return null;
        var knockbacks = q.Snapshot.Knockbacks;
        int firstKnockback = 0;
        while (firstKnockback < knockbacks.Length && knockbacks[firstKnockback].Source.Activation < q.Now) ++firstKnockback;
        bool displaced = firstKnockback < knockbacks.Length;
        var hasPositionGoal = HasPositionGoal(q);
        var regionGoal = q.Snapshot.PositionGoal;
        var deadline = regionGoal?.Deadline is { } at ? (at - q.Now).TotalSeconds : double.PositiveInfinity;
        var stackDeadline = double.PositiveInfinity;
        if (q.Snapshot.Hints is { StackGoals.Length: > 0 } hints)
            foreach (var stack in hints.StackGoals)
                if (stack.Activation > q.Now) stackDeadline = Math.Min(stackDeadline, (stack.Activation - q.Now).TotalSeconds);
        var directDeadline = Math.Min(deadline, stackDeadline);
        // A label rooted in a persistent hazard may leave that exposure.
        // Terrain only allows outward movement plus its initial startup.
        var hasInitialExposure = false;
        _allowExposedTerminal = false;
        if (_initialExposure.Length < q.Snapshot.Hazards.Length)
            Array.Resize(ref _initialExposure, q.Snapshot.Hazards.Length);
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
        {
            var hazard = q.Snapshot.Hazards[h];
            var covered = _distances[h][_count] < 0 && EncounterHintEvaluator.Active(hazard, q.Now, 0);
            if (covered && hazard.Kind == EncounterHazardKind.Impact) return null;
            _initialExposure[h] = covered;
            hasInitialExposure |= covered;
        }
        if (_nodeIntervals.Length != _count + 1) _nodeIntervals = new WindowRange[_count + 1];
        if (_goalCosts.Length != _count + 1) _goalCosts = new float[_count + 1];
        if (_stopTerrain.Length < _count) Array.Resize(ref _stopTerrain, _count);
        Array.Clear(_stopTerrain, 0, _count);
        if (_windows.Length < q.Snapshot.Hazards.Length) Array.Resize(ref _windows, q.Snapshot.Hazards.Length);
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
        {
            var zone = q.Snapshot.Hazards[h];
            var t = (zone.Activation - q.Now).TotalSeconds;
            // Waiting at either end and walking a straight segment all stay
            // inside a convex impact if it covers both endpoints. Exclude
            // just this shortcut, before spending the direct candidate budget.
            if (!displaced && hasPositionGoal && zone.Kind == EncounterHazardKind.Impact &&
                t >= 0 && t <= _planningHorizon && _distances[h][_count] < 0 &&
                zone.Shape is SDCircle or SDRect or SDHalfPlane or SDCone { IsConvex: true })
                _directBlockers.Add(_distances[h]);
            _windows[h] = zone.Activation == DateTime.MaxValue ? null
                : zone.Kind == EncounterHazardKind.Persistent
                    ? new Window(Math.Max(0, t - TimeEpsilon), Math.Min(_planningHorizon, EncounterHintEvaluator.EndSeconds(zone, q.Now) + TimeEpsilon))
                : t < -TimeEpsilon || t > _planningHorizon + TimeEpsilon ? null
                : new Window(Math.Max(0, t - TimeEpsilon), t + TimeEpsilon);
            if (_windows[h] is { } activeWindow && (activeWindow.Start > _planningHorizon || activeWindow.End <= 0 || activeWindow.End < activeWindow.Start)) _windows[h] = null;
        }
        var minimumGoal = float.PositiveInfinity;
        var clearEndpointExists = false;
        var reach = _planningHorizon * q.Speed;
        var reachSquared = reach * reach;
        for (var i = 0; i <= _count; ++i)
        {
            if ((i & 255) == 0)
            {
                token.ThrowIfCancellationRequested();
                if (CandidateBudgetExpired()) return null;
            }
            var start = _states.Count;
            if (_walk[i])
            {
                _blocks.Clear();
                for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
                    if (!_initialExposure[h] && _distances[h][i] < 0 && _windows[h] is { } window) _blocks.Add(window);
                foreach (var orbit in q.Snapshot.MovingObstacles)
                    if (EncounterOrbit.Window(orbit, _positions[i], q.Now, 0, _planningHorizon, HintMargin,
                        out var enter, out var leave, out var period))
                        for (; enter <= _planningHorizon; enter += period, leave += period)
                            _blocks.Add(new(Math.Max(0, enter), Math.Min(_planningHorizon, leave)));
                MergeBlocks();
                double t = 0;
                foreach (var block in _blocks)
                {
                    if (block.Start > t) AddInterval(q, i, t, block.Start, firstKnockback);
                    t = Math.Max(t, block.End);
                }
                if (t < _planningHorizon) AddInterval(q, i, t, _planningHorizon, firstKnockback);
            }
            _nodeIntervals[i] = new(start, _states.Count - start);
            _goalCosts[i] = !_walk[i] ? float.PositiveInfinity : q.Snapshot.Hints is { StackGoals.Length: > 0 }
                    ? EncounterScoring.StackDistance(q, _positions[i])
                    : EncounterScoring.GoalCost(q, _positions[i], lowerBound: true);
            if (_states.Count > start && _states[^1].Window.End == _planningHorizon)
            {
                var distance = Vector2.DistanceSquared(q.Position, _positions[i]);
                if (hasInitialExposure && !clearEndpointExists && distance <= reachSquared)
                    clearEndpointExists = TerminalClear(q, i, _planningHorizon);
                if (!displaced && (!TerminalClear(q, i, 0) || !CanStopOnTerrain(q, i))) continue;
                minimumGoal = Math.Min(minimumGoal, _goalCosts[i]);
            }
        }

        // If no terminal can satisfy all the hazards, preserve every entry
        // restriction and use the original intervals to avoid additional hits.
        // A terminal still covered by the original exposure is incomplete.
        _allowExposedTerminal = hasInitialExposure && !clearEndpointExists && !displaced;

        // Rank cheap endpoint checks first. Bound expensive whole-segment
        // attempts; failure here falls through to the connected-grid search.
        for (var i = 0; !displaced && i <= _count; ++i)
        {
            if ((i & 255) == 0 && CandidateBudgetExpired()) return null;
            var range = _nodeIntervals[i];
            if (range.Count == 0 || !CanStopOnTerrain(q, i)) continue;
            var window = _states[range.Start + range.Count - 1].Window;
            if (window.End != _planningHorizon || window.Start > Math.Min(directDeadline, _planningHorizon)) continue;
            if (!hasPositionGoal && !TerminalClear(q, i, 0)) continue;
            if (DirectSegmentCovered(i)) continue;
            var distance = Vector2.Distance(q.Position, _positions[i]);
            var arrival = distance / q.Speed + (distance > 0 && EncounterRouteRequest.IsStopped(q.Velocity) ? EncounterRouteRequest.StartupSeconds : 0);
            if (arrival > _planningHorizon) continue;
            _directCandidates.Enqueue(i, (hasInitialExposure ? 0 : _goalCosts[i], distance));
        }
        EncounterRoute? safeApproach = null, delayedDirect = null;
        // In a corridor the nearest safe cells can all be across a wall.
        // For a pure dodge, spend at most one grid pass on blocked rays
        // before charging them to the full transition budget.
        var rayCells = !hasPositionGoal && q.Snapshot.UsesDutyTerrain ? _count : 0;
        var origin = rayCells > 0 ? q.Grid!.WorldToGrid(new(q.Position.X, 0, q.Position.Y)) : default;
        for (var attempt = 0; attempt < DirectCandidates && _directCandidates.TryDequeue(out var node, out _);)
        {
            token.ThrowIfCancellationRequested();
            if (CandidateBudgetExpired()) return delayedDirect ?? safeApproach;
            var distance = Vector2.Distance(q.Position, _positions[node]);
            var startup = distance > 0 && EncounterRouteRequest.IsStopped(q.Velocity) ? EncounterRouteRequest.StartupSeconds : 0;
            var target = _positions[node];
            if (distance > 0 && !TerrainLegal(q, q.Position, target))
            {
                if (rayCells > 0)
                    rayCells -= 1 + Math.Abs(node % _width - origin.x) + Math.Abs(node / _width - origin.y);
                else ++attempt;
                continue;
            }
            ++attempt;
            var depart = 0d;
            var travel = distance / q.Speed;
            var duration = startup + travel;
            EncounterTransitionResult check = new(true, 0, 0, false), starting = new(true, 0, 0, false);
            if (distance > 0)
            {
                bool TryWalk(double walkFrom)
                {
                    starting = walkFrom > 0 ? AssessInterval(q, q.Position, q.Position, 0, walkFrom,
                        allowTerrainStartup: walkFrom <= startup + TimeEpsilon) : new(true, 0, 0, false);
                    check = AssessInterval(q, q.Position, target, walkFrom, walkFrom + travel, walkFrom == 0);
                    return starting.GeometryValid && starting.Hits == 0 && check.GeometryValid && check.Hits == 0;
                }
                if (!TryWalk(startup) || !TerminalClear(q, node, duration))
                {
                    if (!hasPositionGoal || starting.Hits != 0) continue;
                    var range = _nodeIntervals[node];
                    var window = _states[range.Start + range.Count - 1].Window;
                    var walkFrom = Math.Max(startup, window.Start + TimeEpsilon - travel);
                    var earliestRestart = EncounterRouteRequest.StartupSeconds + (startup == 0 ? 2 * TimeEpsilon : 0);
                    walkFrom = Math.Max(walkFrom, earliestRestart);
                    // For a blocked direct edge, wait to issue movement until the relevant impact
                    // resolves. The connected search can still approach earlier along a safe route.
                    var blocked = EdgeWindows(q, _count, node, travel, null, directStop: true);
                    walkFrom = NextOpenDeparture(blocked, walkFrom);
                    depart = Math.Max(0, walkFrom - EncounterRouteRequest.StartupSeconds);
                    duration = walkFrom + travel;
                    if (duration > directDeadline || !TryWalk(walkFrom)) continue;
                }
            }
            if (duration > _planningHorizon || !q.CanEndAt(target, _planningHorizon, default) ||
                !TerminalClear(q, node, duration)) continue;
            var tail = TerminalAssessment(q, _positions[node], duration);
            if (!tail.GeometryValid) continue;
            var assessment = EncounterScoring.StaticScore(q, _positions[node], Vector2.Distance(q.Position, _positions[node]),
                EncounterScoring.TransitionCost(starting) + EncounterScoring.TransitionCost(check) + EncounterScoring.TransitionCost(tail),
                Math.Max(starting.ImpactMarginShortfall, Math.Max(check.ImpactMarginShortfall, tail.ImpactMarginShortfall)),
                check.Hits + tail.Hits, starting.Exposure + check.Exposure + tail.Exposure,
                positionGoalContact: q.ContactsPositionGoal(target, duration, _planningHorizon) &&
                    (regionGoal is not { RequiresStatusReceipt: true } ||
                        !EndsExposed(q, node) && (node != _count || NavigationGrid.CanStopAt(q.Grid!, new(target.X, 0, target.Y))))) with
                { RecoveryPending = EndsExposed(q, node) };
            var command = distance > 0 ? (target - q.Position) / distance * q.Speed : Vector2.Zero;
            var arrivalPoint = new EncounterRoutePoint(target, duration) { CommandVelocity = command };
            EncounterRoutePoint[] points = depart > 0 ? [new(q.Position, 0), new(q.Position, depart), arrivalPoint, new(target, _planningHorizon)]
                : duration >= _planningHorizon ? [new(q.Position, 0), arrivalPoint]
                : duration > 0 ? [new(q.Position, 0), arrivalPoint, new(target, _planningHorizon)]
                : [new(q.Position, 0), new(q.Position, _planningHorizon)];
            var route = Route(q, EncounterRouteKind.Ready, points, assessment.Failures, (float)assessment.Exposure, 0, "hint-common-safe") with { Assessment = assessment };
            if (!hasPositionGoal || hasInitialExposure && regionGoal == null ||
                _goalCosts[node] <= minimumGoal && (depart > 0 && double.IsFinite(stackDeadline)
                    ? _goalCosts[node] == 0 && duration <= stackDeadline : EncounterScoring.GoalDistance(q, target) == 0 && duration <= deadline))
            {
                if (depart == 0) return route;
                // An equally valid goal can still have a route that leaves now.
                delayedDirect ??= route;
                continue;
            }
            // A safe direct approach can still be outside range. Keep it
            // while the connected search tries to get to the actual goal.
            safeApproach ??= route;
        }
        if (delayedDirect != null || directOnly) return delayedDirect;

        var initial = _nodeIntervals[_count];
        if (initial.Count == 0 || _states[initial.Start].Window.Start != 0) return safeApproach;
        BuildTimedTargets(q, firstKnockback, token);
        // A launch can put us directly in the final safe region. In that case
        // keep arrival order across the launch, including approaches around
        // obstacles. Preferring later phases can settle a last-moment walk
        // after control returns before the approach has even been expanded.
        _prioritizeTimedProgress = _safeLandings.Count == 0 &&
            (displaced || !hasPositionGoal && _timedTargets.Count != 0);
        var stacks = q.Snapshot.Hints?.StackGoals;
        var hasStacks = stacks is { Length: > 0 };
        _preferKnockbackSlack = knockbacks.Length - firstKnockback >= 2 && regionGoal == null && !hasStacks;
        _prioritizeGoalTravel = hasPositionGoal && !displaced && q.Region == null &&
            (!hasStacks || stacks!.Length == 1 && stacks[0].HasFixedCenter) &&
            q.Snapshot.Hints is not { Goals.Length: > 0 };
        _goalTimeScale = hasStacks ? 1 / q.Speed : 1;
        _goalTimeFloor = float.IsFinite(minimumGoal) ? minimumGoal : 0;
        _intervalCount = _states.Count;
        var labelCount = regionGoal == null ? _intervalCount : 2 * _intervalCount;
        if (_bestLabels.Length < labelCount)
            _bestLabels = new int[Math.Max(labelCount, _bestLabels.Length * 2)];
        Array.Fill(_bestLabels, -1, 0, labelCount);
        var root = _states[initial.Start];
        root.Arrival = 0;
        root.PositionGoalContact = q.ContactsPositionGoal(q.Position, 0, 0);
        root.Interval = initial.Start;
        var rootLabel = _states.Count;
        AddIntervalLabel(root);
        if (_preferKnockbackSlack)
            SeedShortKnockbackBridges(q, rootLabel, root, firstKnockback, token);
        var best = -1;
        var partial = -1;
        var bestGoal = float.PositiveInfinity;
        var bestContactsGoal = false;
        var bestArrival = double.PositiveInfinity;
        var refineUntil = int.MaxValue;
        var slackCeiling = _preferKnockbackSlack ? MaximumBridgeSlack(knockbacks, firstKnockback) : double.PositiveInfinity;
        while (_intervalQueue.TryDequeue(out var id, out _))
        {
            var state = _states[id];
            if (state.Dominated) continue;
            if (state.Step == IntervalStep.Displacement && state.ExactPosition is { } exact &&
                _landings[new(exact, state.Window, state.Knockback, state.PositionGoalContact, state.LandingRadius)] != id) continue;
            if (state.Parent >= 0 && state.Step == IntervalStep.Walk && (partial < 0 || _goalCosts[state.Node] < _goalCosts[_states[partial].Node]
                || _goalCosts[state.Node] == _goalCosts[_states[partial].Node] && state.Arrival > _states[partial].Arrival)
                && CanWaitAt(q, state, state.Arrival))
                partial = id;
            if ((++IntervalExpanded & 127) == 0) token.ThrowIfCancellationRequested();
            // All future constraints at this point are over; remaining here
            // is safe through the horizon, including waits after arrival.
            var receiptUntil = ReceiptWaitUntil(q, state);
            if (state.Knockback == knockbacks.Length && state.Window.End == _planningHorizon && TerminalClear(q, state))
            {
                var position = IntervalPosition(state);
                var contactsGoal = PositionGoalAfterWait(q, state, _planningHorizon, receiptUntil);
                var cost = contactsGoal ? 0 : q.Snapshot.Hints is { StackGoals.Length: > 0 }
                        ? EncounterScoring.StackDistance(q, position) : EncounterScoring.GoalCost(q, position);
                if (best < 0 || contactsGoal && !bestContactsGoal || contactsGoal == bestContactsGoal && BetterTerminal())
                {
                    best = id;
                    bestContactsGoal = contactsGoal;
                    bestGoal = cost;
                    bestArrival = state.Arrival;
                }
                // Continue through safe cells when a wall blocks the direct
                // attack approach. Stopping at the first safe node would hold
                // forever even though a route around that wall exists.
                if (!hasPositionGoal || contactsGoal || regionGoal == null && bestGoal <= minimumGoal)
                {
                    if (!_preferKnockbackSlack) return BuildIntervalRoute(q, best);
                    if (!hasPositionGoal && _states[best].Exposure == 0 && _states[best].KnockbackSlack >= slackCeiling - TimeEpsilon)
                        return BuildIntervalRoute(q, best);
                    // Keep the incumbent while probing the alternative launch
                    // branches in this queue. Allow one pair of direct-guide batches
                    // even when the incumbent came from a single quick branch.
                    if (refineUntil == int.MaxValue)
                        refineUntil = IntervalExpanded + Math.Min(_count, Math.Max(DirectCandidates * DirectCandidates, IntervalExpanded));
                }

                bool BetterTerminal()
                {
                    if (hasPositionGoal && cost != bestGoal) return cost < bestGoal;
                    if (_preferKnockbackSlack)
                    {
                        var previous = _states[best];
                        if (state.Exposure != previous.Exposure) return state.Exposure < previous.Exposure;
                        if (state.KnockbackSlack != previous.KnockbackSlack) return state.KnockbackSlack > previous.KnockbackSlack;
                    }
                    return cost < bestGoal || cost == bestGoal && state.Arrival < bestArrival;
                }
            }
            if (IntervalExpanded >= refineUntil) return BuildIntervalRoute(q, best);
            if (!ConsumeExpansion())
            {
                IntervalBudgetReached = true;
                return best >= 0 ? BuildIntervalRoute(q, best) : safeApproach ?? (partial >= 0 ? BuildIntervalRoute(q, partial, complete: false) : null);
            }
            if (_preferKnockbackSlack && !hasPositionGoal && best >= 0 && !CanImproveBridge(state, _states[best])) continue;
            if (state.Knockback < knockbacks.Length)
            {
                var landing = ExpandKnockback(q, id, state, receiptUntil);
                if (_safeLandings.Count > 0 && (id == rootLabel || landing >= 0))
                {
                    if (landing >= 0 && _states[landing].Window.End == _planningHorizon &&
                        (!hasPositionGoal || EncounterScoring.GoalCost(q, IntervalPosition(_states[landing])) <= minimumGoal) &&
                        TerminalClear(q, _states[landing]))
                        return BuildIntervalRoute(q, landing);
                    if (TryDirectLanding(q, id, firstKnockback, minimumGoal, token) is { } landed)
                        return landed;
                }
            }
            var segment = NextTimedTarget(state);
            if (segment < _timedTargets.Count)
            {
                OfferWait(q, id, state, segment, receiptUntil);
                if (state.Step != IntervalStep.Walk || state.Parent < 0 || NextTimedTarget(_states[state.Parent]) != segment)
                    OfferDirectEdges(q, id, state, segment, receiptUntil, token);
            }
            if (state.Node == _count || state.ExactPosition.HasValue)
            {
                var position = IntervalPosition(state);
                var (x, z) = q.Grid!.WorldToGrid(new(position.X, 0, position.Y));
                if (!q.Grid.IsFree(x, z)) (x, z) = GridAStar.NearestFree(q.Grid, x, z);
                for (var dz = -2; dz <= 2; ++dz)
                    for (var dx = -2; dx <= 2; ++dx)
                        if ((uint)(x + dx) < _width && (uint)(z + dz) < _height)
                            RelaxInterval(q, id, (z + dz) * _width + x + dx, receiptUntil);
            }
            else
                for (var d = 0; d < 8; ++d)
                    if ((_edges[state.Node] & (1 << d)) != 0)
                        RelaxInterval(q, id, state.Node + Directions[d].X + Directions[d].Z * _width, receiptUntil);
        }
        return best >= 0 ? BuildIntervalRoute(q, best) : safeApproach ?? (partial >= 0 ? BuildIntervalRoute(q, partial, complete: false) : null);

        bool CanImproveBridge(in SafeState state, in SafeState incumbent)
        {
            if (state.Exposure != incumbent.Exposure) return state.Exposure < incumbent.Exposure;
            if (state.KnockbackSlack <= incumbent.KnockbackSlack) return false;
            if (state.Knockback <= firstKnockback || state.Knockback >= knockbacks.Length) return true;
            var launch = (knockbacks[state.Knockback].Source.Activation - q.Now).TotalSeconds;
            var reserve = state.LandingRadius == 0 ? state.LandingTravelReserve : 0;
            return launch - state.Arrival - reserve > incumbent.KnockbackSlack;
        }
    }

    private bool DirectSegmentCovered(int node)
    {
        foreach (var distances in _directBlockers)
            if (distances[node] < 0) return true;
        return false;
    }

    private bool TerminalClear(EncounterRouteRequest q, int node, double arrival)
        => StopHazardsClear(q, node, _positions[node], arrival, _planningHorizon,
            node == _count ? 0 : NavigationRange.MovementTolerance, _allowExposedTerminal);

    private bool CanStopOnTerrain(EncounterRouteRequest q, int node)
    {
        if (node == _count) return true;
        ref var cached = ref _stopTerrain[node];
        if (cached == 0)
        {
            var point = _positions[node];
            cached = NavigationGrid.CanStopAt(q.Grid!, new(point.X, 0, point.Y)) ? (byte)1 : (byte)2;
        }
        return cached == 1;
    }

    private bool CanWaitAt(EncounterRouteRequest q, SafeState state, double until, bool allowExposure = true)
    {
        var point = IntervalPosition(state);
        bool exact = state.ExactPosition.HasValue;
        float radius = state.LandingRadius > 0 ? state.LandingRadius : exact || state.Node == _count ? 0 : NavigationRange.MovementTolerance;
        return (exact || radius == 0 || CanStopOnTerrain(q, state.Node)) &&
            StopHazardsClear(q, exact ? -1 : state.Node, point, state.Arrival, until, radius, allowExposure);
    }

    // A route can schedule a stop. The encounter still owns status confirmation.
    private bool PositionGoalAfterWait(EncounterRouteRequest q, SafeState state, double through, double safeUntil) =>
        state.PositionGoalContact || through <= safeUntil &&
        q.ContactsPositionGoal(IntervalPosition(state), state.Arrival, through);

    private double ReceiptWaitUntil(EncounterRouteRequest q, SafeState state)
    {
        var point = IntervalPosition(state);
        if (state.PositionGoalContact || q.Snapshot.PositionGoal is not { RequiresStatusReceipt: true } ||
            !q.CanContactPositionGoal(point, state.Arrival)) return state.Arrival;
        var exact = state.Node == _count || state.ExactPosition.HasValue;
        if (exact ? !NavigationGrid.CanStopAt(q.Grid!, new(point.X, 0, point.Y)) : !CanStopOnTerrain(q, state.Node))
            return state.Arrival;
        var radius = state.LandingRadius > 0 ? state.LandingRadius : exact ? 0 : NavigationRange.MovementTolerance;
        var until = state.Window.End;
        foreach (var orbit in q.Snapshot.MovingObstacles)
            if (EncounterOrbit.Window(orbit, point, q.Now, state.Arrival, until, radius + HintMargin, out var enter, out _, out _))
                until = Math.Min(until, enter);
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
        {
            if (_windows[h] is not { } window || window.End < state.Arrival || window.Start >= until) continue;
            var hazard = q.Snapshot.Hazards[h];
            var clearance = exact ? EncounterHazardRules.Clearance(hazard, point) : _distances[h][state.Node];
            if (!EncounterHazardRules.HasStopClearance(hazard, point, clearance, radius))
                until = Math.Min(until, window.Start);
        }
        return Math.Max(state.Arrival, until);
    }

    private bool StopHazardsClear(EncounterRouteRequest q, int node, Vector2 point, double begin, double end,
        float radius, bool allowExposure)
    {
        foreach (var orbit in q.Snapshot.MovingObstacles)
            if (EncounterOrbit.Window(orbit, point, q.Now, begin, end, radius + HintMargin, out _, out _, out _)) return false;
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
        {
            if (_windows[h] is not { } window || window.End < begin || window.Start > end) continue;
            var hazard = q.Snapshot.Hazards[h];
            var clearance = node < 0 ? EncounterHazardRules.Clearance(hazard, point) : _distances[h][node];
            if (allowExposure && !hazard.BlocksTerrain && _initialExposure[h] && clearance < 0) continue;
            if (!EncounterHazardRules.HasStopClearance(hazard, point, clearance, radius)) return false;
        }
        return true;
    }

    private bool EndsExposed(EncounterRouteRequest q, int node)
    {
        if (!_allowExposedTerminal) return false;
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
            if (_initialExposure[h] && _distances[h][node] < 0 &&
                EncounterHintEvaluator.Active(q.Snapshot.Hazards[h], q.Now, _planningHorizon)) return true;
        return false;
    }

    private EncounterTransitionResult TerminalAssessment(EncounterRouteRequest q, Vector2 position, double arrival) =>
        arrival >= _planningHorizon ? new(true, 0, 0, false)
            : AssessInterval(q, position, position, arrival, _planningHorizon, includeStartImpacts: arrival == 0);

    private void RelaxInterval(EncounterRouteRequest q, int parent, int node, double receiptUntil)
    {
        var range = _nodeIntervals[node];
        if (range.Count == 0) return;
        var source = _states[parent];
        var from = IntervalPosition(source);
        var to = _positions[node];
        var distance = Vector2.Distance(from, to);
        var duration = distance / q.Speed;
        if (duration < TimeEpsilon) return;
        bool geometryLegal;
        if (source.ExactPosition.HasValue) geometryLegal = TerrainLegal(q, from, to);
        else if (!_edgeGeometry.TryGetValue((source.Node, node), out geometryLegal))
        {
            geometryLegal = TerrainLegal(q, from, to);
            // Temporary barriers permit escape but forbid re-entry.
            _edgeGeometry.Add((source.Node, node), geometryLegal);
        }
        if (!geometryLegal) return;
        var stopped = source.Step != IntervalStep.Walk || source.Parent < 0 && EncounterRouteRequest.IsStopped(q.Velocity);
        WindowRange? blockedDepartures = null, receiptExits = null;
        for (var i = range.Start; i < range.Start + range.Count; ++i)
        {
            var dest = _states[i];
            if (dest.Knockback != source.Knockback) continue;
            // A later visit can be useful even when a label that has yet to visit
            // already reached this interval. Compare the matching label after departure.
            var latest = q.Snapshot.PositionGoal != null ? dest.Window.End :
                LatestImprovingArrival(i, source.PositionGoalContact, source, dest.Window.End);
            var earliest = Math.Max(source.Arrival, dest.Window.Start + TimeEpsilon - duration);
            var startup = stopped || earliest > source.Arrival + TimeEpsilon ? EncounterRouteRequest.StartupSeconds : 0;
            if (startup > 0)
                earliest = Math.Max(earliest, source.Arrival + startup + (stopped ? 0 : 2 * TimeEpsilon));
            if (earliest >= source.Window.End || earliest + duration >= latest) continue;

            // Normal earliest arrival and a stop in the source region are separate labels.
            var depart = earliest;
            if (TryWalkAt(depart, startup, out var waiting, out var crossing))
                AddArrival(i, dest, depart, startup, waiting, crossing);
            else
            {
                blockedDepartures ??= EdgeWindows(q, source.Node, node, duration, source.ExactPosition);
                depart = NextOpenDeparture(blockedDepartures.Value, earliest);
                if (depart > earliest + TimeEpsilon)
                {
                    startup = EncounterRouteRequest.StartupSeconds;
                    depart = NextOpenDeparture(blockedDepartures.Value,
                        Math.Max(depart, source.Arrival + startup + (stopped ? 0 : 2 * TimeEpsilon)));
                    if (depart < source.Window.End && depart + duration < latest && TryWalkAt(depart, startup, out waiting, out crossing))
                        AddArrival(i, dest, depart, startup, waiting, crossing);
                }
            }

            OfferWaitThenLeave(i, dest);
        }

        void OfferWaitThenLeave(int interval, SafeState dest)
        {
            if (receiptUntil <= source.Arrival) return;
            // Keep the stop and its outgoing route together. Reserve startup
            // and impact clearance before turning the last legal exit into a label.
            var startup = EncounterRouteRequest.StartupSeconds;
            var exit = Math.Min(receiptUntil, dest.Window.End - duration) - 2 * TimeEpsilon;
            if (exit <= source.Arrival + startup) return;
            receiptExits ??= EdgeWindows(q, source.Node, node, duration, source.ExactPosition, reserveImpactClearance: true);
            exit = PreviousOpenDeparture(receiptExits.Value, exit);
            if (exit - startup <= source.Arrival || exit + duration <= dest.Window.Start ||
                !TryWalkAt(exit, startup, out var waiting, out var crossing)) return;
            AddArrival(interval, dest, exit, startup, waiting, crossing);
        }

        void AddArrival(int interval, SafeState dest, double depart, double startup,
            EncounterTransitionResult waiting, EncounterTransitionResult crossing)
        {
            dest.Travel = source.Travel + distance;
            dest.Soft = source.Soft + EncounterScoring.TransitionCost(waiting) + EncounterScoring.TransitionCost(crossing);
            dest.Margin = Math.Max(source.Margin, Math.Max(waiting.ImpactMarginShortfall, crossing.ImpactMarginShortfall));
            dest.Exposure = source.Exposure + waiting.Exposure + crossing.Exposure;
            dest.Arrival = depart + duration;
            dest.Departure = Math.Max(source.Arrival, depart - startup);
            dest.LandingTravelReserve = source.LandingTravelReserve;
            dest.KnockbackSlack = source.KnockbackSlack;
            dest.PositionGoalContact = source.PositionGoalContact ||
                q.ContactsPositionGoal(to, dest.Arrival, dest.Arrival) && CanStopOnTerrain(q, node) ||
                receiptUntil > source.Arrival && depart < receiptUntil &&
                PositionGoalAfterWait(q, source, dest.Departure, receiptUntil);
            if (q.Snapshot.PositionGoal != null && !dest.PositionGoalContact &&
                dest.Arrival >= LatestImprovingArrival(interval, true, dest, double.PositiveInfinity)) return;
            dest.Parent = parent;
            dest.Interval = interval;
            AddIntervalLabel(dest);
        }

        bool TryWalkAt(double depart, double startup, out EncounterTransitionResult waiting, out EncounterTransitionResult crossing)
        {
            crossing = AssessInterval(q, from, to, depart, depart + duration, source.Parent < 0 && depart == 0);
            waiting = depart > source.Arrival
                ? AssessInterval(q, from, from, source.Arrival, depart, source.Parent < 0,
                    allowTerrainStartup: source.Parent < 0 && depart <= startup + TimeEpsilon)
                : new EncounterTransitionResult(true, 0, 0, false);
            return crossing.GeometryValid && crossing.Hits == 0 && waiting.GeometryValid && waiting.Hits == 0 &&
                (depart - startup <= source.Arrival + TimeEpsilon || CanWaitAt(q, source, depart));
        }
    }

    private EncounterTransitionResult AssessInterval(EncounterRouteRequest q, Vector2 from, Vector2 to,
        double start, double end, bool includeStartImpacts = true, bool allowTerrainStartup = false)
    {
        var result = EncounterHazardRules.Evaluate(q.Snapshot.Hazards, from, to, start, end, q.Now,
            includeStartImpacts, _initialExposure, allowTerrainStartup: allowTerrainStartup);
        if (q.Snapshot.MovingObstacles.Length == 0) return result;
        var orbit = EncounterOrbit.Assess(q.Snapshot.MovingObstacles, q.Now, from, to, start, end);
        return result with { Hits = result.Hits + orbit.Hits, Exposure = result.Exposure + orbit.Exposure };
    }

    private double NextOpenDeparture(WindowRange edges, double earliest)
    {
        for (var i = edges.Start; i < edges.Start + edges.Count; ++i)
        {
            var block = _edgeWindows[i];
            if (earliest < block.Start - TimeEpsilon) break;
            if (earliest <= block.End) earliest = block.End + TimeEpsilon;
        }
        return earliest;
    }

    private double PreviousOpenDeparture(WindowRange edges, double latest)
    {
        for (var i = edges.Start + edges.Count - 1; i >= edges.Start; --i)
        {
            var block = _edgeWindows[i];
            if (latest > block.End) break;
            if (latest >= block.Start) latest = block.Start - TimeEpsilon;
        }
        return latest;
    }

    private Vector2 IntervalPosition(SafeState state) => state.ExactPosition ?? _positions[state.Node];

    private int LabelSlot(int interval, bool positionGoalContact) =>
        positionGoalContact ? interval + _intervalCount : interval;

    private double LatestImprovingArrival(int interval, bool contact, in SafeState source, double latest)
    {
        for (var id = _bestLabels[LabelSlot(interval, contact)]; id >= 0; id = _states[id].NextLabel)
        {
            var existing = _states[id];
            if (CanDominate(existing, source)) latest = Math.Min(latest, existing.Arrival);
        }
        return latest;
    }

    private bool CanDominate(in SafeState first, in SafeState second) =>
        first.LandingTravelReserve <= second.LandingTravelReserve &&
        (!_preferKnockbackSlack || first.KnockbackSlack >= second.KnockbackSlack && first.Exposure <= second.Exposure);

    private bool Dominates(in SafeState first, in SafeState second) => first.Arrival <= second.Arrival && CanDominate(first, second);

    private void AddIntervalLabel(SafeState state)
    {
        var label = _states.Count;
        state.NextLabel = -1;
        if (state.Interval >= 0)
        {
            ref var head = ref _bestLabels[LabelSlot(state.Interval, state.PositionGoalContact)];
            for (var id = head; id >= 0; id = _states[id].NextLabel)
                if (Dominates(_states[id], state)) return;
            var previous = -1;
            // An earlier nominal arrival with a larger landing reserve can
            // still miss the next launch. Keep both when neither dominates.
            for (var id = head; id >= 0;)
            {
                var existing = _states[id];
                var next = existing.NextLabel;
                if (Dominates(state, existing))
                {
                    existing.Dominated = true;
                    _states[id] = existing;
                    if (previous < 0) head = next;
                    else CollectionsMarshal.AsSpan(_states)[previous].NextLabel = next;
                }
                else previous = id;
                id = next;
            }
            state.NextLabel = head;
            head = label;
        }
        _states.Add(state);
        EnqueueInterval(label);
    }

    // Walking, waiting and displacement advance time. Settle earlier arrivals
    // first and compare route costs when landings occur at the same time.
    private void EnqueueInterval(int id)
    {
        var state = _states[id];
        var rank = _preferKnockbackSlack ? 0 : state.Arrival;
        if (_prioritizeTimedProgress)
        {
            // Under a synchronous frame budget, search successors that already
            // cover the next impact before filling every earlier reachable tile.
            // Interval dominance still uses actual arrival, never queue rank.
            var covered = 0;
            foreach (var target in _timedTargets)
            {
                if (target.At >= state.Window.End) break;
                ++covered;
            }
            rank -= (covered + state.Knockback) * _planningHorizon;
        }
        if (_prioritizeGoalTravel && !state.PositionGoalContact)
            rank += Math.Max(0, _goalCosts[state.Node] - _goalTimeFloor) * _goalTimeScale;
        var slack = _preferKnockbackSlack && double.IsFinite(state.KnockbackSlack) ? state.KnockbackSlack : 0;
        _intervalQueue.Enqueue(id, (state.Margin, rank, -slack, state.Arrival, state.Soft, state.Travel));
    }

    private static bool HasPositionGoal(EncounterRouteRequest q) =>
        q.Snapshot.PositionGoal != null || q.Region != null || q.Goal != q.Position ||
        q.Snapshot.Hints is { StackGoals.Length: > 0 } or { Goals.Length: > 0 };

    private int NextTimedTarget(SafeState state)
    {
        for (var i = 0; i < _timedTargets.Count; ++i)
            if (_timedTargets[i].Phase >= state.Knockback && _timedTargets[i].At >= state.Arrival)
                return i;
        return _timedTargets.Count;
    }

    private void BuildTimedTargets(EncounterRouteRequest q, int first, CancellationToken token)
    {
        var phase = first;
        foreach (var time in q.Snapshot.Hazards
            .Select(h => (h.Activation - q.Now).TotalSeconds)
            .Where(at => at > TimeEpsilon && at <= _planningHorizon).Distinct().Order())
        {
            while (phase < q.Snapshot.Knockbacks.Length &&
                (q.Snapshot.Knockbacks[phase].Source.Activation - q.Now).TotalSeconds <= time)
                AddLaunch();
            _timedTargets.Add(new(time, phase, false));
        }
        while (phase < q.Snapshot.Knockbacks.Length) AddLaunch();
        if (q.TimingBoundary is { } boundary)
        {
            var at = (boundary.Source.Activation - q.Now).TotalSeconds;
            if (at > 0 && at <= _planningHorizon)
                _timedTargets.Add(new(at, phase, true));
        }

        // Reuse the projection below while building the launch guide. The
        // ordinary sites still include every legal non-terminal landing.
        var afterLock = double.PositiveInfinity;
        if (q.Snapshot.Knockbacks is [{ Timing.InputLockDuration: > 0 } single] &&
            q.Snapshot.PositionGoal == null && q.Region == null && q.TimingBoundary == null &&
            q.Snapshot.Hints is not { Goals.Length: > 0 } and not { StackGoals.Length: > 0 })
            afterLock = (single.Source.Activation - q.Now).TotalSeconds + single.Timing.ControlDuration(single.Timing.Duration);
        for (var i = 0; i < _timedTargets.Count; ++i)
        {
            var window = _timedTargets[i];
            if (i == _guideSites.Count)
            {
                _guideSites.Add(new());
                _guideRows.Add(new());
            }
            var sites = _guideSites[i];
            var rows = _guideRows[i];
            sites.Clear();
            rows.Clear();
            for (var row = 0; row < _height; ++row)
            {
                token.ThrowIfCancellationRequested();
                if (CandidateBudgetExpired()) return;
                var start = sites.Count;
                var end = (row + 1) * _width;
                for (var node = row * _width; node < end; ++node)
                {
                    if (!SupportsTarget(q, node, window, afterLock)) continue;
                    sites.Add(node);
                }
                if (sites.Count > start) rows.Add(new(start, sites.Count - start));
            }
        }

        void AddLaunch()
        {
            var at = (q.Snapshot.Knockbacks[phase].Source.Activation - q.Now).TotalSeconds;
            _timedTargets.Add(new(at, phase++, true));
        }
    }

    private bool SupportsTarget(EncounterRouteRequest q, int node, TimedTarget target, double afterLock)
    {
        var range = _nodeIntervals[node];
        for (var i = range.Start; i < range.Start + range.Count; ++i)
        {
            var state = _states[i];
            if (state.Knockback != target.Phase || state.Window.Start >= target.At ||
                (target.Launch ? state.Window.End < target.At : state.Window.End <= target.At)) continue;
            if (!target.Launch) return true;
            var prediction = LaunchPrediction(q, target);
            var landing = EncounterDisplacement.Project(q.Snapshot, prediction, _positions[node], default);
            if (!prediction.AllowsLanding(landing) ||
                !q.Snapshot.Arena.Contains(new WPos(landing.X, landing.Y) - q.Snapshot.ArenaCenter)) return false;
            if (afterLock <= _timedTargets[^1].At &&
                StopHazardsClear(q, -1, landing, afterLock, _planningHorizon, NavigationRange.MovementTolerance, false))
                _safeLandings.Add((node, HasPositionGoal(q) ? EncounterScoring.GoalCost(q, landing) : 0));
            return true;
        }
        return false;
    }

    private static KnockbackPrediction LaunchPrediction(EncounterRouteRequest q, TimedTarget target) =>
        target.Phase < q.Snapshot.Knockbacks.Length ? q.Snapshot.Knockbacks[target.Phase] : q.TimingBoundary!.Value;

    private void OfferDirectEdges(EncounterRouteRequest q, int parent, SafeState source, int guide, double receiptUntil, CancellationToken token)
    {
        var from = IntervalPosition(source);
        var reach = (_timedTargets[guide].At - source.Arrival) * q.Speed;
        if (reach <= 0) return;
        _shortcutCandidates.Clear();
        var reachSquared = reach * reach;
        var sites = _guideSites[guide];
        var rows = _guideRows[guide];
        // Each row is sorted by X. Merge only its nearest candidates on either
        // side of the origin, so repeated waits never sort all the guide sites.
        for (var i = 0; i < rows.Count; ++i)
        {
            if ((i & 31) == 0)
            {
                token.ThrowIfCancellationRequested();
                if (CandidateBudgetExpired()) return;
            }
            var row = rows[i];
            if (MathF.Abs(_positions[sites[row.Start]].Y - from.Y) >= reach) continue;
            var lo = row.Start;
            var hi = row.Start + row.Count;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (_positions[sites[mid]].X < from.X) lo = mid + 1;
                else hi = mid;
            }
            Enqueue(lo - 1, row.Start, -1);
            Enqueue(lo, row.Start + row.Count - 1, 1);
        }
        for (var attempt = 0; attempt < DirectCandidates && _shortcutCandidates.TryDequeue(out var head, out var rank);)
        {
            if (CandidateBudgetExpired()) return;
            Enqueue(head.Index + head.Direction, head.Last, head.Direction);
            if (rank.Distance < TimeEpsilon) continue;
            ++attempt;
            RelaxInterval(q, parent, rank.Node, receiptUntil);
        }

        void Enqueue(int index, int last, int direction)
        {
            if (direction < 0 ? index < last : index > last) return;
            var node = sites[index];
            var distance = Vector2.DistanceSquared(from, _positions[node]);
            if (distance < reachSquared)
                _shortcutCandidates.Enqueue(new(index, last, direction), (distance, node));
        }
    }

    private void OfferWait(EncounterRouteRequest q, int parent, SafeState source, int guide, double receiptUntil)
    {
        var target = _timedTargets[guide];
        var release = target.At + 2 * TimeEpsilon;
        if (target.Launch || release >= source.Window.End || source.Arrival >= release) return;
        var position = IntervalPosition(source);
        var wait = AssessInterval(q, position, position, source.Arrival, release, source.Parent < 0);
        if (!wait.GeometryValid || wait.Hits != 0 || !CanWaitAt(q, source, release)) return;
        var contactsGoal = PositionGoalAfterWait(q, source, release, receiptUntil);
        var exposure = source.Exposure + wait.Exposure;
        if (!_eventWaits.Add((position, guide, contactsGoal, source.LandingRadius, source.LandingTravelReserve,
            _preferKnockbackSlack ? source.KnockbackSlack : 0, _preferKnockbackSlack ? exposure : 0))) return;
        AddIntervalLabel(source with
        {
            PositionGoalContact = contactsGoal, Arrival = release, Departure = source.Arrival, Parent = parent, Step = IntervalStep.Wait,
            Interval = -1, Soft = source.Soft + EncounterScoring.TransitionCost(wait),
            Exposure = exposure, Margin = Math.Max(source.Margin, wait.ImpactMarginShortfall)
        });
    }

    private WindowRange EdgeWindows(EncounterRouteRequest q, int from, int to, double duration, Vector2? landing,
        bool directStop = false, bool reserveImpactClearance = false)
    {
        bool cacheable = !landing.HasValue && !directStop && !reserveImpactClearance;
        if (cacheable && _edgeRanges.TryGetValue((from, to), out var cached)) return cached;
        _blocks.Clear();
        var a = landing ?? _positions[from]; var b = _positions[to];
        var length = Vector2.Distance(a, b);
        var steps = Math.Max(2, (int)MathF.Ceiling(length / .0625f));
        for (var h = 0; h < q.Snapshot.Hazards.Length; ++h)
        {
            if (_windows[h] is not { } window) continue;
            var hazard = q.Snapshot.Hazards[h];
            var shape = hazard.Shape;
            var waitForImpact = directStop && hazard.Kind == EncounterHazardKind.Impact;
            var margin = hazard.Kind == EncounterHazardKind.Impact && (directStop || reserveImpactClearance)
                ? Math.Max(0, EncounterHazardRules.PreferredImpactClearance - hazard.ClearanceMargin) : 0;
            var release = waitForImpact ? window.End + EncounterRouteRequest.StartupSeconds : window.End;
            double BlockEnd(double enter) => waitForImpact ? release : release - enter * duration;
            var da = (landing.HasValue ? EncounterHazardRules.Clearance(hazard, a) : _distances[h][from]) - margin;
            var db = _distances[h][to] - margin;
            var exiting = _initialExposure[h] && da < 0;
            if (shape is SDHalfPlane)
            {
                if (exiting || da >= 0 && db >= 0) continue;
                double enter = 0, leave = 1;
                if (da >= 0) enter = da / (da - db);
                else if (db >= 0) leave = da / (da - db);
                _blocks.Add(new(window.Start - leave * duration, BlockEnd(enter)));
                continue;
            }
            if (shape is SDCircle or SDDonut)
            {
                // Only these verified distance fields use a Lipschitz bound.
                if (da > length + .0001f || db > length + .0001f) continue;
                if (da < -length - .0001f || db < -length - .0001f)
                {
                    if (!exiting) _blocks.Add(new(window.Start - duration, release));
                    continue;
                }
            }
            var inside = da < 0;
            double enterAt = 0;
            for (var step = 1; step <= steps; ++step)
            {
                var f = (double)step / steps;
                var next = Distance(hazard, a, b, f) < margin;
                if (next != inside)
                {
                    var low = (double)(step - 1) / steps; var high = f;
                    for (var iteration = 0; iteration < 15; ++iteration)
                    {
                        var mid = (low + high) * .5;
                        if ((Distance(hazard, a, b, mid) < margin) == inside) low = mid;
                        else high = mid;
                    }
                    if (inside)
                    {
                        if (!exiting) _blocks.Add(new(window.Start - high * duration, BlockEnd(enterAt)));
                        exiting = false;
                    }
                    else enterAt = low;
                }
                inside = next;
            }
            if (inside && !exiting) _blocks.Add(new(window.Start - duration, BlockEnd(enterAt)));
        }
        foreach (var orbit in q.Snapshot.MovingObstacles)
        {
            float radialLength = 0;
            double? radialAngle = null;
            if (orbit.LinearVelocity != default)
            {
                var start = EncounterOrbit.Center(orbit, q.Now, 0);
                var end = EncounterOrbit.Center(orbit, q.Now, _planningHorizon + duration);
                var margin = new Vector2(orbit.Radius + HintMargin);
                var lo = Vector2.Max(Vector2.Min(start, end) - margin, Vector2.Min(a, b));
                var hi = Vector2.Min(Vector2.Max(start, end) + margin, Vector2.Max(a, b));
                if (lo.X > hi.X || lo.Y > hi.Y) continue;
            }
            else
            {
                var radial = orbit.Position - orbit.OrbitCenter;
                radialLength = radial.Length();
                radialAngle = Math.Atan2(radial.X, radial.Z);
                var center = orbit.OrbitCenter.ToVec2();
                var closest = Vector2.Clamp(center, Vector2.Min(a, b), Vector2.Max(a, b));
                var outer = radialLength + orbit.Radius + HintMargin;
                var inner = radialLength - orbit.Radius - HintMargin;
                if (Vector2.DistanceSquared(center, closest) > outer * outer + 1e-4f ||
                    inner > 0 && MathF.Max(Vector2.DistanceSquared(center, a), Vector2.DistanceSquared(center, b)) < inner * inner - 1e-4f)
                    continue;
            }
            for (int step = 0; step <= steps; ++step)
            {
                var fraction = (float)step / steps;
                var offset = duration * fraction;
                if (!EncounterOrbit.Window(orbit, Vector2.Lerp(a, b, fraction), q.Now, offset,
                    _planningHorizon + offset, HintMargin, radialLength, radialAngle,
                    out var enter, out var leave, out var period)) continue;
                for (; enter - offset <= _planningHorizon; enter += period, leave += period)
                    _blocks.Add(new(enter - offset, leave - offset));
            }
        }
        MergeBlocks();
        var result = new WindowRange(_edgeWindows.Count, _blocks.Count);
        _edgeWindows.AddRange(_blocks);
        if (cacheable) _edgeRanges.Add((from, to), result);
        return result;
    }

    private static float Distance(in EncounterHazard hazard, Vector2 a, Vector2 b, double fraction)
    {
        var p = Vector2.Lerp(a, b, (float)fraction);
        var d = EncounterHazardRules.Clearance(hazard, p);
        return float.IsFinite(d) ? d : float.NegativeInfinity;
    }

    private void MergeBlocks()
    {
        _blocks.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var used = 0;
        for (var i = 0; i < _blocks.Count; ++i)
        {
            var item = _blocks[i];
            if (used > 0 && item.Start <= _blocks[used - 1].End + TimeEpsilon)
                _blocks[used - 1] = new(_blocks[used - 1].Start, Math.Max(_blocks[used - 1].End, item.End));
            else _blocks[used++] = item;
        }
        if (used < _blocks.Count) _blocks.RemoveRange(used, _blocks.Count - used);
    }

    private EncounterRoute BuildIntervalRoute(EncounterRouteRequest q, int goal, bool complete = true)
    {
        _chain.Clear(); _routePoints.Clear();
        for (var id = goal; id >= 0; id = _states[id].Parent) _chain.Add(id);
        _routePoints.Add(new(q.Position, 0));
        for (var index = _chain.Count - 2; index >= 0; --index)
        {
            var state = _states[_chain[index]];
            if (state.Departure > _routePoints[^1].Seconds)
                _routePoints.Add(new(_routePoints[^1].Position, state.Departure));
            var target = IntervalPosition(state);
            if (state.Step != IntervalStep.Walk)
            {
                if (state.Arrival <= _routePoints[^1].Seconds && target == _routePoints[^1].Position) continue;
                _routePoints.Add(new(target, state.Arrival)
                    { GameDriven = state.Step == IntervalStep.Displacement, CommandVelocity = Vector2.Zero });
                continue;
            }
            var command = Vector2.Normalize(target - _routePoints[^1].Position) * q.Speed;
            _routePoints.Add(new(target, state.Arrival) { CommandVelocity = command });
        }
        if (complete && _routePoints[^1].Seconds < _planningHorizon)
            _routePoints.Add(new(_routePoints[^1].Position, _planningHorizon));
        var final = _states[goal];
        var endpoint = IntervalPosition(final);
        var tail = TerminalAssessment(q, endpoint, final.Arrival);
        var assessment = EncounterScoring.StaticScore(q, endpoint, final.Travel,
            final.Soft + EncounterScoring.TransitionCost(tail), Math.Max(final.Margin, tail.ImpactMarginShortfall), tail.Hits, final.Exposure + tail.Exposure,
            positionGoalContact: final.PositionGoalContact || complete &&
                PositionGoalAfterWait(q, final, _planningHorizon, ReceiptWaitUntil(q, final))) with { RecoveryPending = EndsExposed(q, final.Node) };
        return Route(q, EncounterRouteKind.Ready, _routePoints.ToArray(), tail.Hits, (float)assessment.Exposure, IntervalExpanded,
            complete ? "hint-safe-interval" : "hint-safe-prefix") with
            { Complete = complete, Assessment = assessment, KnockbackSlack = final.KnockbackSlack };
    }
}
