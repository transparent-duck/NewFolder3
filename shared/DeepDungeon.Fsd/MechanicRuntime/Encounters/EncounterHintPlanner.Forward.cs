using DeepDungeon.MechanicGeometry;
using DeepDungeon.MechanicPlanning;
using System.Threading;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    private DateTime _planningEpoch;
    private EncounterRoute? _deliveredRoute;
    private PositionGoal? _plannedGoal;
    private IResearchPlanner<EncounterForecastState>? _forwardSearch;
    private readonly EncounterPlannerMethod _method;
    private readonly int _searchBudget, _searchRounds, _seed;
    public EncounterHintPlanner(EncounterPlannerMethod method = EncounterPlannerMethod.Auto,
        int searchBudget = 512, int searchRounds = 2, int seed = 1)
    {
        _method = method; _searchBudget = searchBudget; _searchRounds = searchRounds; _seed = seed;
    }
    public string Solver { get; private set; } = "none";
    public string Work { get; private set; } = "none";
    public int SearchEvaluations { get; private set; }
    public int SearchExtensions { get; private set; }
    public string? SearchExit { get; private set; }

    private static bool ExcludedByImpact(KnockbackPrediction prediction, EncounterPlanningSnapshot snapshot)
    {
        if (prediction.Source.Shape is not AOEShapeCircle footprint) return false;
        foreach (var hazard in snapshot.Hazards)
            if (hazard.Kind == EncounterHazardKind.Impact && hazard.Activation == prediction.Source.Activation &&
                hazard.Shape is SDCircle impact && impact.Center == prediction.Source.Origin && impact.Radius >= footprint.Radius)
                return true;
        return false;
    }

    private void ResetForward()
    {
        _forwardSearch = null;
        _deliveredRoute = null;
        _plannedGoal = null;
        _planningEpoch = default; Solver = Work = "none";
    }

    private EncounterRoute PlanAutomatic(EncounterRouteRequest request, CancellationToken token)
    {
        if (_plannedGoal != request.Snapshot.PositionGoal)
        {
            ResetForward();
            _plannedGoal = request.Snapshot.PositionGoal;
            request = request with { Continuation = null };
        }
        if (_planningEpoch == default) _planningEpoch = request.Now;
        var start = (request.Now - _planningEpoch).TotalSeconds;
        var history = EncounterSimulation.NeedsHistory(request.Snapshot);
        Solver = _method == EncounterPlannerMethod.Auto ? history ? "forward" : "sipp" : _method.ToString().ToLowerInvariant();
        request = request with { IntervalTiming = Solver == "sipp" };
        var problem = new EncounterForwardProblem(request, start, _routeHorizon, token);
        _routeHorizon = _planningHorizon = problem.End - start;

        var hold = problem.Evaluate([Vector2.Zero], [problem.End]);
        SearchEvaluations = 1;
        if (problem.CanHold(hold))
            return Finish(Hold(), "hold");

        var previous = request.Continuation ?? _deliveredRoute;
        if (previous is not { Kind: EncounterRouteKind.Ready } || previous.EncounterId != request.Snapshot.EncounterId)
            previous = null;
        var continuation = previous != null ? problem.EvaluateContinuation(previous) : null;
        if (continuation is { Failures: 0 } safeTail && (problem.CanReuse(default, safeTail) || safeTail.RecoveryPending))
        {
            Work = "keep";
            return previous!.PredictedHits == 0 ? previous : Retain(previous, safeTail);
        }

        if (Solver != "sipp")
        {
            _forwardSearch ??= CreateOverride() ??
                new EncounterEventSearch(Math.Max(1, _searchBudget) * Math.Max(1, _searchRounds));
            var controls = _forwardSearch.Plan(problem);
            SearchEvaluations += _forwardSearch.Evaluations;
            var diagnostics = (_forwardSearch as ITreeDiagnostics)?.SearchDiagnostics;
            SearchExtensions = diagnostics?.Extensions ?? 0;
            SearchExit = diagnostics?.Exit;
            var assessment = controls.Assessment ?? problem.Evaluate(controls.Velocities, controls.Ends);
            if (continuation is { } forwardTail && forwardTail.CompareTo(assessment) <= 0 && forwardTail.CompareTo(hold) <= 0)
                return Retain(previous!, forwardTail);
            if (assessment.CompareTo(hold) > 0) return Finish(Hold(), "search-hold");
            return Finish(FromControls(controls with { Assessment = assessment }), "search");
        }

        if (_intervalBudget.HasValue) _planStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (request.Continuation is { } active && continuation is { Failures: > 0 } failed &&
            ExtendSafePrefix(request, active, failed.FirstViolation, problem, token) is { Assessment: { } verified } extended &&
            verified.CompareTo(hold) <= 0)
            return Finish(extended, "extend");
        EncounterRoute? candidate = null;
        EncounterRoute? terrainPrefix = null;
        if (request.Displacement != null)
            candidate = PlanAfterObservedDisplacement(request, token);
        else if (Prepare(request, token))
        {
            // An impact-covered local knockback has no effect on the zero-hit graph.
            // The damage-bearing labels use the unfiltered snapshot.
            var safeRequest = request;
            if (request.Snapshot.Knockbacks.Any(k => ExcludedByImpact(k, request.Snapshot)))
                safeRequest = request with { Snapshot = request.Snapshot with { Knockbacks =
                    request.Snapshot.Knockbacks.Where(k => !ExcludedByImpact(k, request.Snapshot)).ToArray() } };
            var incumbent = continuation is { } tail && tail.CompareTo(hold) <= 0 ? tail : hold;
            Action<EncounterRoute>? publish = request.PublishRiskIncumbent == null || request.TimingBoundary.HasValue
                ? null : PublishRiskRoute;
            (candidate, terrainPrefix) = PlanIntervals(safeRequest, token, problem, incumbent, publish);
        }
        if (candidate is { } found && (found.Assessment == null || !found.Complete || history
            || request.Snapshot.Hints is { StackGoals.Length: > 0 }))
            candidate = found with { Assessment = problem.EvaluateRoute(found) };

        if (candidate is { Complete: true, Assessment: { Failures: 0, GeometryFailures: 0 } safe }
            && safe.CompareTo(hold) <= 0)
            return Finish(candidate, "search", smooth: !history && request.Displacement == null &&
                request.Snapshot.Hints is not { StackGoals.Length: > 0 });

        var best = candidate?.Assessment is { } graph && graph.CompareTo(hold) <= 0 ? candidate : null;
        var work = "search-hold";
        if (best != null) work = best.PredictedHits > 0 ? "min-hit" : "search";
        best ??= Hold();
        if (continuation is { } remaining && remaining.CompareTo(best.Assessment!.Value) <= 0)
            return Retain(previous!, remaining) with { Recovery = Trace(remaining) };
        if (terrainPrefix is { } prefix && best.Assessment!.Value.GeometryFailures != 0)
        {
            Work = "terrain-escape-prefix";
            return prefix;
        }
        return Finish(best with { Recovery = Trace(best.Assessment!.Value) }, work);

        RecoveryComparison? Trace(PlanScore score) => request.TraceRecovery ?
            new(hold.Failures, hold.Exposure, score.Failures, score.Exposure,
                score.Failures > 0 ? score.FirstViolation : null) : null;

        void PublishRiskRoute(EncounterRoute route)
        {
            var score = route.Assessment!.Value;
            var completed = Finish(route with { Recovery = Trace(score) }, score.Failures > 0 ? "min-hit" : "search");
            if (completed.Kind == EncounterRouteKind.Ready)
                request.PublishRiskIncumbent!(completed);
        }

        EncounterRoute FromControls(ControlPlan controls) =>
            Route(request, EncounterRouteKind.Ready, ToPoints(controls, request, start, token), 0, 0, 0, "controls")
                with { Assessment = controls.Assessment };

        EncounterRoute Hold() => FromControls(new([Vector2.Zero], [problem.End], hold));

        EncounterRoute Retain(EncounterRoute route, PlanScore score)
        {
            Work = "keep";
            return route with
            {
                Reason = $"auto-{Solver}-keep",
                Assessment = score,
                Recovery = null,
                PredictedHits = score.Failures,
                Exposure = (float)score.Exposure,
                Complete = route.Complete && !score.RecoveryPending && !score.PositionGoalPending,
                CompletionSlack = score.CompletionSlack
            };
        }

        EncounterRoute Finish(EncounterRoute route, string work, bool smooth = false)
        {
            Work = work;
            var assessment = route.Assessment!.Value;
            if (assessment.GeometryFailures != 0)
                return Route(request, EncounterRouteKind.NoRoute, [], assessment.Failures, (float)assessment.Exposure,
                    _totalExpanded, "auto-invalid-geometry") with { Complete = false };
            var receiptStop = request.Snapshot.PositionGoal is { RequiresStatusReceipt: true } &&
                assessment.Failures == 0 && !assessment.PositionGoalPending ? ReceiptStop(request, route.Points) : -1;
            route = route with
            {
                Reason = $"auto-{Solver}-{work}",
                PredictedHits = assessment.Failures,
                Exposure = (float)assessment.Exposure,
                IntervalTiming = request.IntervalTiming,
                Complete = route.Complete && !assessment.RecoveryPending && !assessment.PositionGoalPending &&
                    (request.Snapshot.PositionGoal is not { RequiresStatusReceipt: true } || receiptStop >= 0),
                ReceiptGoal = receiptStop >= 0 ? request.Snapshot.PositionGoal : null,
                ReceiptStop = receiptStop,
                CompletionSlack = assessment.CompletionSlack
            };
            return smooth ? TryPullSegments(route, problem) : route;
        }
    }

    // A later telegraph can invalidate the final hold without changing any
    // movement up to it. Try a direct continuation from that stop, then verify
    // the whole route with the follower before deciding to skip a fresh search.
    private EncounterRoute? ExtendSafePrefix(EncounterRouteRequest q, EncounterRoute previous,
        double violation, EncounterForwardProblem problem, CancellationToken token)
    {
        if (!previous.Complete || previous.PredictedHits != 0 || previous.ReplanAtEnd ||
            previous.ReceiptGoal != null || q.Region != null || q.Snapshot.PositionGoal != null ||
            q.Snapshot.Hints is { StackGoals.Length: > 0 } or { Goals.Length: > 0 } ||
            q.Snapshot.Knockbacks.Length != 0 || q.TimingBoundary != null || q.Displacement != null)
            return null;
        var points = previous.Points;
        var elapsed = (q.Now - previous.OriginUtc).TotalSeconds;
        var end = points[^1];
        var join = end.Seconds - elapsed;
        int start = q.ContinuationIndex + 1;
        // Once only the final wait remains, planning directly from the
        // observed feet already includes every possible departure from it.
        if (start >= points.Length - 1 || points[start].Seconds <= elapsed || end.Position != points[^2].Position ||
            violation <= join + EncounterRouteRequest.StartupSeconds || join >= _planningHorizon)
            return null;

        var horizon = _planningHorizon;
        try
        {
            var at = q.Now.AddSeconds(join);
            var future = q with
            {
                Now = at, Position = end.Position, Goal = q.Goal == q.Position ? end.Position : q.Goal,
                Observation = new(end.Position, Vector2.Zero, at, q.Motion), Continuation = null
            };
            _planningHorizon = horizon - join;
            _positions[_count] = end.Position;
            if (!Prepare(future, token) || PlanIntervals(future, token, directOnly: true) is not
                { Complete: true, PredictedHits: 0 } tail) return null;
            var combined = new EncounterRoutePoint[points.Length - start + tail.Points.Length];
            combined[0] = new(q.Position, 0);
            int next = 1;
            foreach (var point in points.AsSpan(start))
                combined[next++] = point with { Seconds = point.Seconds - elapsed };
            foreach (var point in tail.Points.AsSpan(1))
                combined[next++] = point with { Seconds = point.Seconds + join };
            var candidate = tail with { OriginUtc = q.Now, Points = combined };
            return problem.EvaluateContinuation(candidate) is { } score && problem.CanReuse(default, score)
                ? candidate with { Assessment = score } : null;
        }
        finally { _planningHorizon = horizon; _positions[_count] = q.Position; }
    }

    private static int ReceiptStop(EncounterRouteRequest request, EncounterRoutePoint[] points)
    {
        // Bind the verified stationary control to its incoming waypoint.
        for (var i = 0; i + 1 < points.Length; ++i)
            if (!points[i + 1].GameDriven && (points[i + 1].CommandVelocity ?? Vector2.Zero) == Vector2.Zero &&
                points[i].Position == points[i + 1].Position &&
                request.ContactsPositionGoal(points[i].Position, points[i].Seconds, points[i + 1].Seconds))
                return i;
        return -1;
    }

    private IResearchPlanner<EncounterForecastState>? CreateOverride() => _method switch
    {
        EncounterPlannerMethod.Beam => new LayerSearchPlanner<EncounterForecastState>(_searchBudget, _searchRounds, _seed, true),
        EncounterPlannerMethod.LayerTree => new LayerSearchPlanner<EncounterForecastState>(_searchBudget, _searchRounds, _seed, false),
        EncounterPlannerMethod.ICem => new ICemPlanner<EncounterForecastState>(_searchBudget, _searchRounds, _seed),
        EncounterPlannerMethod.Shooting => new ShootingPlanner<EncounterForecastState>(_searchBudget, _searchRounds, _seed, SeedControls),
        _ => null,
    };

    private static IEnumerable<Vector2[]> SeedControls(PlanningProblem<EncounterForecastState> problem)
    {
        for (var i = 0; i < 24; ++i)
        {
            var angle = i * MathF.PI / 12;
            var velocity = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * problem.Speed;
            yield return Enumerable.Repeat(velocity, problem.Knots).ToArray();
        }
    }

    private static EncounterRoutePoint[] ToPoints(ControlPlan plan, EncounterRouteRequest request, double time, CancellationToken token)
    {
        var origin = time;
        var simulation = new EncounterSimulation(request, origin, plan.Ends[^1] - origin, token);
        var state = simulation.CreateState();
        var points = new List<EncounterRoutePoint> { new(request.Position, 0) };
        var knockbacks = request.Snapshot.Knockbacks;
        var k = 0;
        while (k < knockbacks.Length && knockbacks[k].Source.Activation < request.Now) ++k;
        for (var i = 0; i < plan.Ends.Length; ++i)
        {
            var command = plan.Velocities[i];
            while (state.Time < plan.Ends[i] - 1e-8)
            {
                while (k < knockbacks.Length && origin + (knockbacks[k].Source.Activation - request.Now).TotalSeconds <= state.Time + 1e-8) ++k;
                var at = k < knockbacks.Length
                    ? origin + (knockbacks[k].Source.Activation - request.Now).TotalSeconds : double.PositiveInfinity;
                var motion = state.Forced;
                var end = Math.Min(plan.Ends[i], Math.Min(at, motion?.End ?? double.PositiveInfinity));
                simulation.Advance(state, command, end);
                if (motion.HasValue)
                {
                    if (end >= motion.Value.End - 1e-8)
                        points.Add(new(state.P, end - origin) { CommandVelocity = Vector2.Zero, GameDriven = true });
                }
                else if (state.Forced.HasValue || end >= plan.Ends[i] - 1e-8 &&
                    (i + 1 == plan.Ends.Length || command != plan.Velocities[i + 1]))
                    points.Add(new(state.P, end - origin)
                    {
                        CommandVelocity = command,
                        KeepMovingToEnd = command != Vector2.Zero && simulation.RequiresMovement(end - 1e-6, end)
                    });
            }
        }
        return points.ToArray();
    }

}
