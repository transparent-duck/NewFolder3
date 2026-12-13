using System.Numerics;
using System.Threading;
using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    // When control stays locked past landing, first try the inverse image
    // of the terminal safe region. No further walking is needed on release.
    // Keep the normal graph intact for detours and post-landing corrections.
    private EncounterRoute? TryDirectLanding(EncounterRouteRequest q, int parent, int first, float minimumGoal,
        CancellationToken token)
    {
        var launch = (q.Snapshot.Knockbacks[first].Source.Activation - q.Now).TotalSeconds;
        var reach = (launch - _states[parent].Arrival) * q.Speed;
        if (reach <= 0 || CandidateBudgetExpired()) return null;
        var from = IntervalPosition(_states[parent]);
        _directCandidates.Clear();
        foreach (var (node, goal) in _safeLandings)
        {
            var distance = Vector2.DistanceSquared(from, _positions[node]);
            if (distance <= reach * reach && goal <= minimumGoal) _directCandidates.Enqueue(node, (goal, distance));
        }
        var receiptUntil = ReceiptWaitUntil(q, _states[parent]);
        for (var attempt = 0; attempt < DirectCandidates && _directCandidates.TryDequeue(out var node, out _); ++attempt)
        {
            token.ThrowIfCancellationRequested();
            if (CandidateBudgetExpired()) break;
            RelaxInterval(q, parent, node, receiptUntil);
            var range = _nodeIntervals[node];
            for (var i = range.Start; i < range.Start + range.Count; ++i)
            {
                var label = _bestLabels[LabelSlot(i, false)];
                if (label < 0 || _states[label].Knockback != first) continue;
                var next = ExpandKnockback(q, label, _states[label], ReceiptWaitUntil(q, _states[label]));
                if (next >= 0 && _states[next].Window.End == _planningHorizon && TerminalClear(q, _states[next]))
                    return BuildIntervalRoute(q, next);
            }
        }
        return null;
    }

    private static double MaximumBridgeSlack(KnockbackPrediction[] events, int first)
    {
        var ceiling = double.PositiveInfinity;
        for (var next = first + 1; next < events.Length; ++next)
        {
            var previous = events[next - 1];
            var gap = (events[next].Source.Activation - previous.Source.Activation).TotalSeconds;
            if (previous.Source.Shape == null && (previous.Source.IgnoreImmunes || previous.PathDependentImmunityStatus == 0))
                gap -= previous.Timing.ControlDuration(previous.PullSpeed > 0 ? 0 : previous.Timing.Duration);
            ceiling = Math.Min(ceiling, gap);
        }
        return ceiling;
    }

    // Reuse the launch guide sites to try promising direct approaches before
    // filling the early phase's lattice. The distance is only an ordering hint.
    private void SeedShortKnockbackBridges(EncounterRouteRequest q, int rootLabel, SafeState root, int first,
        CancellationToken token)
    {
        if (CandidateBudgetExpired()) return;
        var launch = _timedTargets.FindIndex(t => t.Launch && t.Phase == first);
        var nextLaunch = _timedTargets.FindIndex(t => t.Launch && t.Phase == first + 1);
        if (launch < 0 || nextLaunch < 0 || first + 1 >= q.Snapshot.Knockbacks.Length) return;
        var receiptUntil = ReceiptWaitUntil(q, root);
        ExpandKnockback(q, rootLabel, root, receiptUntil);
        var reach = (float)_timedTargets[launch].At * q.Speed;
        var prediction = q.Snapshot.Knockbacks[first];
        var sites = _guideSites[nextLaunch];
        if (sites.Count == 0) return;
        var candidates = new List<(double Bridge, float Approach, int Node)>();
        foreach (var node in _guideSites[launch])
        {
            token.ThrowIfCancellationRequested();
            if (CandidateBudgetExpired()) return;
            var position = _positions[node];
            var approach = Vector2.DistanceSquared(q.Position, position);
            if (approach >= reach * reach || !EncounterDisplacement.TryRadialErrorRadius(prediction, position,
                NavigationFollower.Arrival, out var errorRadius)) continue;
            var landing = EncounterDisplacement.Project(q.Snapshot, prediction, position, default);
            candidates.Add((NearestLaunchDistance(landing, nextLaunch, sites) + errorRadius, approach, node));
        }
        candidates.Sort();
        foreach (var (_, _, node) in candidates.Take(DirectCandidates))
        {
            if (CandidateBudgetExpired()) return;
            token.ThrowIfCancellationRequested();
            RelaxInterval(q, rootLabel, node, receiptUntil);
            var range = _nodeIntervals[node];
            for (var interval = range.Start; interval < range.Start + range.Count; ++interval)
            {
                var label = _bestLabels[LabelSlot(interval, root.PositionGoalContact)];
                if (label >= 0 && _states[label].Knockback == first)
                    ExpandKnockback(q, label, _states[label], ReceiptWaitUntil(q, _states[label]));
            }
        }
    }

    private double NearestLaunchDistance(Vector2 point, int launch, List<int> sites)
    {
        var best = float.PositiveInfinity;
        foreach (var row in _guideRows[launch])
        {
            var dz = _positions[sites[row.Start]].Y - point.Y;
            if (dz * dz >= best) continue;
            var lo = row.Start;
            var hi = row.Start + row.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (_positions[sites[mid]].X < point.X) lo = mid + 1;
                else hi = mid;
            }
            if (lo < row.Start + row.Count) best = MathF.Min(best, Vector2.DistanceSquared(point, _positions[sites[lo]]));
            if (lo > row.Start) best = MathF.Min(best, Vector2.DistanceSquared(point, _positions[sites[lo - 1]]));
        }
        return Math.Sqrt(best);
    }

    // A known native prefix has no input choices. Check it once, then let the
    // same SIPP solver plan from its observed landing/release. This does not
    // turn ordinary knockbacks into a history/tree-search problem.
    private EncounterRoute? PlanAfterObservedDisplacement(EncounterRouteRequest q, CancellationToken token)
    {
        var observed = q.Displacement!.Value;
        var motion = observed.Transition(q.Position, q.Now, 0);
        if (!TerrainLegal(q, q.Position, motion.To)) return null;
        var forced = EncounterDisplacement.Assess(q.Snapshot, motion, q.Now);
        if (!forced.GeometryValid || forced.Hits != 0) return null;
        if (q.TimingBoundary is { } boundary && boundary.Source.Activation < observed.End)
            return null; // The known motion does not release control before the next launch.
        foreach (var prediction in q.Snapshot.Knockbacks)
            if (prediction.Source.Activation >= q.Now && prediction.Source.Activation < observed.End)
                return null; // unresolved native overlap semantics
        var horizon = _planningHorizon;
        try
        {
            _planningHorizon = Math.Max(.001, horizon - motion.End);
            var future = q with
            {
                Now = observed.End, Position = motion.To,
                Snapshot = q.Snapshot with { Displacement = null },
                Observation = new(motion.To, Vector2.Zero, observed.End, q.Motion),
                Continuation = null,
            };
            _positions[_count] = future.Position;
            if (!Prepare(future, token)) return null;
            var tail = PlanIntervals(future, token);
            if (tail == null) return null;
            var points = new List<EncounterRoutePoint>(tail.Points.Length + 1)
            { new(q.Position, 0), new(motion.To, motion.End) { GameDriven = true, CommandVelocity = Vector2.Zero } };
            foreach (var point in tail.Points.AsSpan(1))
                points.Add(point with { Seconds = point.Seconds + motion.End });
            return tail with { OriginUtc = q.Now, Points = points.ToArray(), Assessment = null };
        }
        finally { _planningHorizon = horizon; _positions[_count] = q.Position; }
    }

    // Each launch separates two phases. A walking edge cannot cross the launch
    // time, even if both endpoints remain inside one ordinary safe interval.
    private void AddInterval(EncounterRouteRequest q, int node, double start, double end, int phase)
    {
        var events = q.Snapshot.Knockbacks;
        for (; phase < events.Length; ++phase)
        {
            var at = (events[phase].Source.Activation - q.Now).TotalSeconds;
            if (at >= end) break;
            if (at >= start)
            {
                _states.Add(new(node, new(start, at)) { Knockback = phase });
                start = at;
            }
        }
        _states.Add(new(node, new(start, end)) { Knockback = phase });
    }

    private bool TerminalClear(EncounterRouteRequest q, SafeState state)
        => q.CanEndAt(IntervalPosition(state), _planningHorizon, default)
            && CanWaitAt(q, state, _planningHorizon, _allowExposedTerminal);

    private int ExpandKnockback(EncounterRouteRequest q, int parent, SafeState source, double receiptUntil)
    {
        var events = q.Snapshot.Knockbacks;
        var eventIndex = source.Knockback;
        var at = (events[eventIndex].Source.Activation - q.Now).TotalSeconds;
        var slack = at - source.Arrival - (source.LandingRadius == 0 ? source.LandingTravelReserve : 0);
        if (slack < 0 || at > source.Window.End) return -1;
        // The first forecast launch has no preceding displacement bridge.
        var afterLanding = eventIndex > 0 && events[eventIndex - 1].Source.Activation >= q.Now;
        var from = IntervalPosition(source);
        var waiting = at > source.Arrival
            ? AssessInterval(q, from, from, source.Arrival, at, source.Parent < 0)
            : new EncounterTransitionResult(true, 0, 0, false);
        if (!waiting.GeometryValid || waiting.Hits != 0 || !CanWaitAt(q, source, at)
            || EncounterHintEvaluator.Violations(q.Snapshot, from, q.Now, at, out _) != 0) return -1;
        if (EncounterDisplacement.Transition(q.Snapshot, events[eventIndex], from, default, at) is not { } motion) return -1;
        var landing = motion.To;
        var next = eventIndex + 1;
        var end = next < events.Length ? (events[next].Source.Activation - q.Now).TotalSeconds : _planningHorizon;
        if (motion.End > end || !events[eventIndex].AllowsLanding(landing) || !TerrainLegal(q, from, landing)) return -1;
        var launchRadius = source.LandingRadius > 0 ? source.LandingRadius :
            source.Node == _count && EncounterRouteRequest.IsStopped(q.Velocity) ? 0 : NavigationFollower.Arrival;
        if (!EncounterDisplacement.TryBoundRadialLanding(q.Snapshot, events[eventIndex], motion, q.Now, launchRadius, out var landingRadius)) return -1;
        var forced = EncounterDisplacement.Assess(q.Snapshot, motion, q.Now);
        if (!forced.GeometryValid || forced.Hits != 0) return -1;
        foreach (var hazard in q.Snapshot.Hazards)
        {
            if (hazard.Activation == DateTime.MaxValue || EncounterHazardRules.HasStopClearance(hazard,
                landing, EncounterHazardRules.Clearance(hazard, landing), landingRadius)) continue;
            var begin = (hazard.Activation - q.Now).TotalSeconds;
            if (hazard.Kind == EncounterHazardKind.Persistent && begin <= motion.End && EncounterHintEvaluator.EndSeconds(hazard, q.Now) > motion.End) return -1;
            if (begin > motion.End) end = Math.Min(end, begin - TimeEpsilon);
        }
        var (x, z) = q.Grid!.WorldToGrid(new(landing.X, 0, landing.Y));
        if ((uint)x >= _width || (uint)z >= _height) return -1;
        var state = new SafeState(z * _width + x, new(motion.End, end))
        {
            Arrival = motion.End, Departure = at, Parent = parent, Knockback = next, ExactPosition = landing, Step = IntervalStep.Displacement,
            Travel = source.Travel, Soft = source.Soft + EncounterScoring.TransitionCost(waiting) + EncounterScoring.TransitionCost(forced),
            Exposure = source.Exposure + waiting.Exposure + forced.Exposure,
            Margin = Math.Max(source.Margin, Math.Max(waiting.ImpactMarginShortfall, forced.ImpactMarginShortfall)),
            LandingRadius = landingRadius,
            LandingTravelReserve = next < events.Length ? landingRadius / q.Speed : 0,
            KnockbackSlack = afterLanding ? Math.Min(source.KnockbackSlack, slack) : source.KnockbackSlack,
        };
        state.PositionGoalContact = source.PositionGoalContact ||
            q.ContactsPositionGoal(landing, state.Arrival, state.Arrival) ||
            PositionGoalAfterWait(q, source, at, receiptUntil);
        var key = new LandingState(landing, state.Window, next, state.PositionGoalContact, landingRadius);
        if (_landings.TryGetValue(key, out var previous))
        {
            var existing = _states[previous];
            var quality = _preferKnockbackSlack ? existing.Exposure.CompareTo(state.Exposure) : 0;
            if (_preferKnockbackSlack && quality == 0) quality = state.KnockbackSlack.CompareTo(existing.KnockbackSlack);
            if (quality < 0 || quality == 0 &&
                (existing.Soft < state.Soft || existing.Soft == state.Soft && existing.Travel <= state.Travel)) return -1;
        }
        var id = _states.Count;
        _landings[key] = id;
        _states.Add(state);
        EnqueueInterval(id);
        return id;
    }
}
