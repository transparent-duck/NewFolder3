using DeepDungeon.MechanicPlanning;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    private static EncounterRoute TryPullSegments(EncounterRoute original, EncounterForwardProblem problem)
    {
        var q = problem.Request;
        if (!original.Complete || original.PredictedHits != 0 || original.Points.Length < 3 || q.Observation == null)
            return original;
        var route = original;
        // Blocks are processed backwards. An accepted shortcut keeps every
        // waypoint through its start, so earlier checkpoint indices stay valid.
        var checkpoints = new FollowCheckpoint?[original.Points.Length];
        EncounterRoute? baselineRoute = null;
        double baselineCut = -1;
        (PlanScore? Score, WalkAnchor Anchor) baseline = default;
        int end = original.Points.Length - 1;
        while (end > 0)
        {
            if (!Walk(route, end)) { --end; continue; }
            int start = end - 1;
            while (start > 0 && start != route.ReceiptStop && Walk(route, start)) --start;
            if (end - start > 1)
            {
                var candidate = Try(start, end, late: false);
                if (candidate == null && (start > 0 || EncounterRouteRequest.IsStopped(q.Velocity)))
                    candidate = Try(start, end, late: true);
                // Keep a difficult opening intact and try its longest remaining suffix.
                for (int suffix = start + (end - start) / 2; candidate == null && end - suffix >= 2;
                    suffix += Math.Max(1, (end - suffix) / 2))
                    candidate = Try(suffix, end, late: false);
                if (candidate != null) route = candidate;
            }
            end = start;
        }
        return ReferenceEquals(original, route) ? route : route with { Reason = route.Reason + "-segment-pull" };

        EncounterRoute? Try(int start, int end, bool late)
        {
            var points = route.Points;
            var block = new List<EncounterRoutePoint>(end - start + 1);
            var startup = (start > 0 ? !Walk(route, start) : EncounterRouteRequest.IsStopped(q.Velocity))
                ? EncounterRouteRequest.StartupSeconds : 0;
            int anchor = late ? end : start;
            var cursor = points[anchor].Seconds;
            block.Add(points[anchor]);
            var sign = late ? -1 : 1;
            var limit = late ? start : end;
            while (anchor != limit)
            {
                var previousAnchor = anchor;
                int index = limit;
                for (; index != anchor; index -= sign)
                {
                    var a = points[late ? index : anchor].Position;
                    var b = points[late ? anchor : index].Position;
                    var d = Vector2.Distance(a, b);
                    if (d <= 1e-5f || !TerrainLegal(q, a, b)) continue;
                    var boot = (late ? index == start : anchor == start) ? startup : 0;
                    var first = late ? cursor - d / q.Speed : cursor + boot;
                    var last = late ? cursor : first + d / q.Speed;
                    if (first - boot < points[start].Seconds - TimeEpsilon || last > points[end].Seconds + TimeEpsilon) continue;
                    if (EncounterHazardRules.Evaluate(q.Snapshot.Hazards, a, b, first, last, q.Now) is not { GeometryValid: true, Hits: 0 } ||
                        EncounterOrbit.Assess(q.Snapshot.MovingObstacles, q.Now, a, b, first, last).Hits != 0) continue;
                    var command = (b - a) * (q.Speed / d);
                    if (late) block[^1] = block[^1] with { CommandVelocity = command };
                    cursor = late ? first - boot : last;
                    block.Add(new(points[index].Position, cursor) { CommandVelocity = late ? Vector2.Zero : command });
                    anchor = index;
                    break;
                }
                if (anchor == previousAnchor) return null;
            }
            if (block.Count >= end - start + 1) return null;
            if (late) block.Reverse();
            else if (Math.Abs(block[^1].Seconds - points[end].Seconds) <= TimeEpsilon)
                block[^1] = block[^1] with { Seconds = points[end].Seconds };
            var changed = new List<EncounterRoutePoint>(points.Length);
            changed.AddRange(points.Take(start + 1));
            if (late && block[0].Seconds > points[start].Seconds + TimeEpsilon)
                changed.Add(block[0]);
            changed.AddRange(block.Skip(1));
            if (!late && block[^1].Seconds < points[end].Seconds - TimeEpsilon)
                changed.Add(points[end] with { CommandVelocity = Vector2.Zero });
            changed.AddRange(points.Skip(end + 1));
            var receipt = route.ReceiptStop < 0 ? -1 : changed.FindIndex(point =>
                point.Position == points[route.ReceiptStop].Position && point.Seconds == points[route.ReceiptStop].Seconds);
            if (route.ReceiptStop >= 0 && (receipt < 0 || receipt + 1 >= changed.Count ||
                changed[receipt + 1] != points[route.ReceiptStop + 1])) return null;
            var candidate = route with { Points = changed.ToArray(), ReceiptStop = receipt };
            var from = points[start].Seconds;
            if (!ReferenceEquals(baselineRoute, route) || baselineCut != from)
            {
                baselineRoute = route;
                baselineCut = from;
                var valid = Follow(route, problem, start, checkpoints, capture: true, requiredPrefix: null,
                    out var actual, out var baselineAnchor);
                baseline = (valid ? actual : route.Assessment, baselineAnchor);
            }
            if (baseline.Score is not { } baselineScore ||
                !Follow(candidate, problem, start, checkpoints, capture: false, from > 0 ? baseline.Anchor : null,
                    out var score, out var prefix)) return null;
            if (from > 0 && prefix != baseline.Anchor) return null;
            if (score.GeometryFailures != 0 || score.Failures > prefix.Failures || score.RecoveryPending || score.PositionGoalPending ||
                score.Exposure > Math.Max(prefix.Exposure, baselineScore.Exposure) + 1e-6) return null;
            return candidate with { Assessment = score, Exposure = (float)score.Exposure, PredictedHits = score.Failures };
        }
    }

    private static bool Walk(EncounterRoute route, int end) => end - 1 != route.ReceiptStop &&
        !route.Points[end].GameDriven && route.Points[end].CommandVelocity != Vector2.Zero &&
        route.Points[end].Position != route.Points[end - 1].Position;

    private readonly record struct WalkAnchor(Vector2 Position, Vector2 Velocity, double Startup, int Failures, float Exposure);
    private sealed record FollowCheckpoint(EncounterForecastState State, NavigationFollower Follower, int PhaseStart);

    private static bool Follow(EncounterRoute route, EncounterForwardProblem problem, int cut,
        FollowCheckpoint?[] checkpoints, bool capture, WalkAnchor? requiredPrefix, out PlanScore score, out WalkAnchor prefix)
    {
        score = default;
        prefix = default;
        var q = problem.Request;
        var observation = q.Observation!.Value;
        var points = route.Points;
        var start = problem.StartTime;
        var auditFrom = points[cut].Seconds;
        var auditAt = start + auditFrom;
        // WalkToStop inspects the waypoint after the target. Resume before the
        // incoming leg and recheck the splice with both followers.
        FollowCheckpoint? saved = null;
        for (int p = cut - 1; p > 0; --p)
            if (checkpoints[p] is { } checkpoint &&
                checkpoint.State.Time < auditAt && checkpoint.PhaseStart + checkpoint.Follower.Index < cut - 1)
            { saved = checkpoint; break; }
        var follower = saved?.Follower.CopyForPrediction() ?? q.Follower?.CopyForPrediction() ?? new NavigationFollower();
        var state = saved != null ? problem.Copy(saved.State) : problem.CreateState();
        var walkedPrefix = auditFrom <= 0;
        int first = saved?.PhaseStart ?? 0;
        var captureAt = 1;
        while (captureAt < cut && start + points[captureAt].Seconds <= state.Time + 1e-8) ++captureAt;
        for (int i = first + 1; i <= points.Length; ++i)
        {
            if (i < points.Length && !points[i].GameDriven) continue;
            var receipt = route.ReceiptStop >= first && route.ReceiptStop < i - 1 ? route.ReceiptStop - first : -1;
            var phaseRoute = first == 0 && i == points.Length ? route : route with { Points = points[first..i], ReceiptStop = receipt };
            if (saved != null)
            {
                follower.ReplacePredictionSuffix(phaseRoute);
                saved = null;
            }
            else follower.Adopt(phaseRoute);
            var end = i < points.Length ? start + points[i].Seconds : problem.End;
            end = Math.Min(end, problem.End);
            while (state.Time < end - 1e-8)
            {
                var until = !walkedPrefix && auditAt > state.Time ? Math.Min(end, auditAt) : end;
                if (!problem.AdvanceFollower(state, follower, observation, 0, until)) return false;
                if (state.GeometryFailures != 0) return false;
                while (capture && captureAt < cut && start + points[captureAt].Seconds <= state.Time + 1e-8)
                {
                    checkpoints[captureAt] ??= new(problem.Copy(state), follower.CopyForPrediction(), first);
                    ++captureAt;
                }
                if (!walkedPrefix && state.Time >= auditAt - 1e-8)
                {
                    prefix = new(state.P, state.Velocity, state.StartupRemaining, state.Failures, (float)state.Exposure);
                    if (requiredPrefix is { } expectedPrefix && prefix != expectedPrefix) return false;
                    walkedPrefix = true;
                }
                if (walkedPrefix && state.Failures > prefix.Failures) return false;
            }
            var expected = points[Math.Min(i, points.Length - 1)].Position;
            if (Vector2.DistanceSquared(expected, state.P) > (NavigationFollower.Arrival + 1e-4f) * (NavigationFollower.Arrival + 1e-4f))
                return false;
            first = i;
        }
        score = problem.Score(state, true);
        return !state.TimingUnresolved;
    }
}
