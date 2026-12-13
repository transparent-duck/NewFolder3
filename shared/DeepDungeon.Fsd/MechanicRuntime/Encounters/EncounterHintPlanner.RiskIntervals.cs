using System.Diagnostics;
using DeepDungeon.MechanicGeometry;
using DeepDungeon.MechanicPlanning;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    private record struct RiskLabel(EncounterForecastState State, PlanScore Score, int Parent, int Node, Vector2 Command,
        int NextVisit = -1, bool Dominated = false);
    private readonly record struct RiskVisit(int Cell, Vector2 Landing, ForcedDisplacement? Motion, int Phase, int TimeSlot,
        int Event, int Vulnerability, bool Moving, bool Starting, bool HasWalked, bool GoalContact, ulong Exposure);

    // Damage does not disconnect the walkable graph. These labels use the same cells
    // and terrain, but keep simulation state across the damage and launch boundaries.
    private EncounterRoute? SearchRiskIntervals(EncounterForwardProblem problem, PlanScore incumbent, Action<EncounterRoute>? publish,
        out EncounterRoute? terrainPrefix)
    {
        terrainPrefix = null;
        var q = problem.Request;
        var start = problem.StartTime;
        var root = problem.CreateState();
        if (!_walk[_count] || !problem.CanExpand(root)) return null;

        var boundaries = problem.DecisionTimes.Where(t => t > start + TimeEpsilon && t < problem.End)
            .Append(problem.End).Distinct().Order().ToArray();
        var areas = q.Snapshot.Hazards.Where(h => h.BlocksTerrain && h.Predicted &&
            EncounterHintEvaluator.Active(h, q.Now, 0) && EncounterHazardRules.Clearance(h, q.Position) < 0).ToArray();
        var potentiallyLethal = q.Snapshot.Hazards.Where(h => h.EstimatedDamage > 0 &&
                q.Snapshot.DamageBudget <= h.EstimatedDamage)
            .Select(h => (Hazard: h, At: start + (h.Activation - q.Now).TotalSeconds))
            .Where(x => x.At >= start && x.At < problem.End).ToArray();
        var escapeDepth = TerrainDepth(root.P);
        var prefix = default(EncounterRoutePoint);
        var labels = new List<RiskLabel>();
        var visits = new Dictionary<RiskVisit, int>();
        var queue = new PriorityQueue<int, (bool Death, int Hits, int Stage, float Escape, double Time, double Until, double Travel)>();
        var cell = Vector2.Distance(_positions[0], _positions[1]);
        var shortStep = cell / (2 * q.Speed);
        var localLaunches = potentiallyLethal.Length == 0 ? [] : q.Snapshot.Knockbacks
            .Where(k => k.Source.Shape != null && k.Source.Activation > q.Now && k.Source.Activation != DateTime.MaxValue)
            .Select(k => (At: start + (k.Source.Activation - q.Now).TotalSeconds,
                Footprint: k.Source.Shape!.Distance(k.Source.Origin, k.Source.Direction))).ToArray();
        var needsTimeSlots = problem.RequiresHistory || q.Snapshot.MovingObstacles.Length != 0;
        EncounterRoute? best = null;
        var next = problem.Copy(root);
        var ray = problem.Copy(root);
        var waiting = problem.Copy(root);
        var hasViableTerminal = false;
        var refineZero = false;
        var published = false;
        // Stop before the first forecast change the player's reachable area
        // can touch, leaving time for startup and the host's handoff.
        var startupReserve = EncounterRouteRequest.IsStopped(q.Velocity) ? EncounterRouteRequest.StartupSeconds : 0;
        var handoff = q.RiskHandoffAllowance.TotalSeconds;
        var usefulSeconds = UsefulSearchSeconds();
        Offer(root, -1, _count, Vector2.Zero);

        while (queue.TryDequeue(out var id, out _))
        {
            problem.Cancellation.ThrowIfCancellationRequested();
            if (Expired()) break;
            var label = labels[id];
            if (label.Dominated || refineZero && label.State.Failures != 0) continue;
            if (!ConsumeExpansion()) break;
            ++IntervalExpanded;
            var state = label.State;
            if (CannotImprove(state)) continue;
            if (state.Time >= problem.End - TimeEpsilon)
            {
                var score = problem.Score(state, true);
                if (score.CompareTo(incumbent) >= 0) continue;
                var route = BuildRoute(id, score);
                var delivered = problem.EvaluateRoute(route);
                if (delivered.GeometryFailures != 0 || delivered.CompareTo(incumbent) >= 0) continue;
                best = route with { Assessment = delivered };
                incumbent = delivered;
                if (!delivered.ProjectedDeath && !delivered.RecoveryPending)
                {
                    if (delivered.Failures == 0 && !delivered.PositionGoalPending) break;
                    if (!published && delivered.Failures <= 1 && publish != null)
                    {
                        publish(best);
                        published = true;
                    }
                    // A pending floor goal still needs its own search.
                    if (delivered.Failures == 1 && !delivered.PositionGoalPending) refineZero = true;
                }
                continue;
            }
            if (state.Forced is { } displacement)
            {
                Extend(Vector2.Zero, Math.Min(problem.End, displacement.End), -1);
                continue;
            }

            var phase = PhaseAt(state.Time);
            var until = boundaries[phase];
            var current = state.P;
            if (NavigationGrid.CanStopAt(q.Grid!, new(current.X, 0, current.Y)))
            {
                Extend(Vector2.Zero, until, label.Node);
                if (until < problem.End && (label.Parent < 0 || labels[label.Parent].State.Forced.HasValue))
                    Extend(Vector2.Zero, problem.End, label.Node);
            }

            if (label.Node >= 0 && label.Node < _count)
            {
                for (var d = 0; d < Directions.Length; ++d)
                    if ((_edges[label.Node] & (1 << d)) != 0)
                        WalkTo(label.Node + Directions[d].X + Directions[d].Z * _width);
            }
            else
            {
                var (x, z) = q.Grid!.WorldToGrid(new(current.X, 0, current.Y));
                for (var dz = -2; dz <= 2; ++dz)
                    for (var dx = -2; dx <= 2; ++dx)
                        if ((uint)(x + dx) < _width && (uint)(z + dz) < _height)
                            WalkTo((z + dz) * _width + x + dx);
            }

            // Direct interval edges offer progress well beyond an adjacent cell.
            // Retain the short cell edges for turns and escape around obstacles.
            if (label.Parent <= 0 || label.Command == Vector2.Zero ||
                PhaseAt(labels[label.Parent].State.Time) != phase)
            {
                var longEdge = areas.Length == 0 && (label.Parent <= 0 || labels[label.Parent].State.Forced.HasValue);
                foreach (var direction in Directions)
                {
                    var velocity = Vector2.Normalize(new Vector2(direction.X, direction.Z)) * problem.Speed;
                    if (longEdge) OfferStraight(velocity);
                    else Extend(velocity, until, -1, retainPrefix: label.Parent < 0 && areas.Length != 0);
                }
                if (label.Parent < 0 && longEdge && !hasViableTerminal && q.Snapshot.Knockbacks.Length != 0)
                    OfferTurnPoints();
            }

            void OfferTurnPoints()
            {
                var lastLaunch = start + (q.Snapshot.Knockbacks[^1].Source.Activation - q.Now).TotalSeconds;
                var limit = Math.Min(lastLaunch, problem.End);
                var startup = EncounterRouteRequest.IsStopped(state.Velocity) ? EncounterRouteRequest.StartupSeconds : 0;
                // Expose turns inside the interval at the walking grid's scale.
                foreach (var direction in Directions)
                {
                    var velocity = Vector2.Normalize(new Vector2(direction.X, direction.Z)) * problem.Speed;
                    problem.CopyFrom(ray, state);
                    for (var at = start + startup + shortStep; at < limit; at += shortStep)
                    {
                        problem.Advance(ray, velocity, at);
                        ++SearchEvaluations;
                        if (!problem.CanExpand(ray) || CannotImprove(ray) || Expired()) break;
                        Offer(ray, id, -1, velocity);
                        if (ray.Forced.HasValue) break;
                    }
                }
            }

            void OfferStraight(Vector2 velocity)
            {
                problem.CopyFrom(ray, state);
                for (var i = phase; i < boundaries.Length; ++i)
                {
                    problem.Advance(ray, velocity, boundaries[i]);
                    ++SearchEvaluations;
                    if (!problem.CanExpand(ray) || CannotImprove(ray) || Expired()) break;
                    var launchLabel = Offer(ray, id, -1, velocity, direct: true);
                    if (ray.Forced is not { } motion)
                    {
                        if (launchLabel >= 0) OfferStop(ray, launchLabel);
                        continue;
                    }
                    if (launchLabel < 0) break;
                    problem.Advance(ray, Vector2.Zero, Math.Min(motion.End, problem.End));
                    ++SearchEvaluations;
                    if (!problem.CanExpand(ray) || CannotImprove(ray)) break;
                    var landingLabel = Offer(ray, launchLabel, -1, Vector2.Zero);
                    if (landingLabel >= 0) OfferStop(ray, landingLabel);
                    break;
                }
            }

            void OfferStop(EncounterForecastState reached, int parent)
            {
                if (reached.Time >= problem.End - TimeEpsilon ||
                    !NavigationGrid.CanStopAt(q.Grid!, new(reached.P.X, 0, reached.P.Y))) return;
                problem.CopyFrom(waiting, reached);
                problem.Advance(waiting, Vector2.Zero, problem.End);
                ++SearchEvaluations;
                if (problem.CanExpand(waiting) && !CannotImprove(waiting)) Offer(waiting, parent, -1, Vector2.Zero);
            }

            void WalkTo(int node)
            {
                if (!_walk[node]) return;
                var delta = _positions[node] - current;
                var distance = delta.Length();
                if (distance < 1e-5f) return;
                var startup = EncounterRouteRequest.IsStopped(state.Velocity)
                    ? EncounterRouteRequest.StartupSeconds : state.StartupRemaining;
                var arrive = state.Time + startup + distance / q.Speed;
                Extend(delta * (q.Speed / distance), Math.Min(until, arrive),
                    arrive <= until + TimeEpsilon ? node : -1, retainPrefix: label.Parent < 0 && areas.Length != 0);
            }

            void Extend(Vector2 command, double end, int node, bool retainPrefix = false)
            {
                if (end <= state.Time + TimeEpsilon || Expired() && !retainPrefix) return;
                problem.CopyFrom(next, state);
                if (retainPrefix)
                {
                    // Keep a verified exit segment even when holding at its end
                    // would be illegal. Its only terminal is the next replan.
                    var step = Math.Min(shortStep, EncounterSimulation.WalkingSampleSeconds / 2);
                    for (var sample = Math.Min(end, state.Time + step);;
                        sample = Math.Min(end, sample + step))
                    {
                        problem.Advance(next, command, sample);
                        if (!problem.CanExpand(next)) return;
                        RememberPrefix(next, command);
                        if (sample >= end) break;
                    }
                }
                else problem.Advance(next, command, end);
                ++SearchEvaluations;
                if (!problem.CanExpand(next) || CannotImprove(next)) return;
                if (next.Forced.HasValue || label.State.Forced.HasValue) node = -1;
                Offer(next, id, node, command);
            }
        }

        if (prefix.Seconds > 0)
            terrainPrefix = Route(q, EncounterRouteKind.Ready, [new(q.Position, 0), prefix], 0, 0, _totalExpanded,
                "auto-sipp-terrain-escape-prefix") with
            {
                Complete = false, ReplanAtEnd = true, AllowCorrection = false, IntervalTiming = q.IntervalTiming
            };
        return best;

        EncounterRoute BuildRoute(int id, PlanScore score)
        {
            var commands = new List<Vector2>();
            var ends = new List<double>();
            for (var i = id; labels[i].Parent >= 0; i = labels[i].Parent)
            {
                commands.Add(labels[i].Command);
                ends.Add(labels[i].State.Time);
            }
            commands.Reverse();
            ends.Reverse();
            var points = ToPoints(new(commands.ToArray(), ends.ToArray(), score), q, start, problem.Cancellation);
            return Route(q, EncounterRouteKind.Ready, points, score.Failures,
                (float)score.Exposure, _totalExpanded, "interval-risk") with { Assessment = score };
        }

        int PhaseAt(double at)
        {
            var index = Array.BinarySearch(boundaries, at + TimeEpsilon);
            return Math.Min(boundaries.Length - 1, index < 0 ? ~index : index + 1);
        }

        bool Expired()
        {
            if (CandidateBudgetExpired()) return true;
            if (Stopwatch.GetElapsedTime(_planStarted).TotalSeconds < usefulSeconds) return false;
            SearchExit = "risk-handoff-deadline";
            // An outward-only escape from a forecast already covering the
            // player is still checked at the root, even when a long plan expired.
            return areas.Length == 0 || labels.Count > 1 || prefix.Seconds > 0;
        }

        double UsefulSearchSeconds()
        {
            var first = problem.End - start;
            foreach (var hazard in q.Snapshot.Hazards)
            {
                var at = (hazard.Activation - q.Now).TotalSeconds;
                if (at <= 0 || at >= first) continue;
                var reach = Math.Max(0, at - startupReserve) * q.Speed;
                if (EncounterHazardRules.Clearance(hazard, q.Position) <= reach) first = at;
            }
            foreach (var knockback in q.Snapshot.Knockbacks)
            {
                var at = (knockback.Source.Activation - q.Now).TotalSeconds;
                if (at > 0 && at < first && !ExcludedByImpact(knockback, q.Snapshot)) first = at;
            }
            if (q.Snapshot.PositionGoal?.Deadline is { } deadline && deadline > q.Now)
                first = Math.Min(first, (deadline - q.Now).TotalSeconds);
            return Math.Max(0, first - startupReserve - handoff);
        }

        bool CannotImprove(EncounterForecastState state) => refineZero && state.Failures != 0 ||
            incumbent.GeometryFailures == 0 &&
            (state.RemainingHealth is <= 0 && !incumbent.ProjectedDeath ||
                (state.RemainingHealth is <= 0) == incumbent.ProjectedDeath && state.Failures > incumbent.Failures);

        int Offer(EncounterForecastState state, int parent, int node, Vector2 command, bool direct = false)
        {
            ulong exposure = 0;
            if (state.Unsafe.Length <= 64)
                for (var i = 0; i < state.Unsafe.Length; ++i)
                    if (state.Unsafe[i]) exposure |= 1UL << i;
            var (x, z) = q.Grid!.WorldToGrid(new(state.P.X, 0, state.P.Y));
            var hasWalked = double.IsFinite(state.LastWalkAt);
            var landing = state.LandingRadius != 0 && !hasWalked ? state.P : default;
            // Keep exact displacement and landing positions. Ordinary off-grid
            // walks compete for a label in their cell; simulation uses the actual feet.
            var key = new RiskVisit(z * _width + x, landing, state.Forced, PhaseAt(state.Time),
                needsTimeSlots ? (int)Math.Floor((state.Time - start) / shortStep) : 0,
                state.EventIndex, state.VulnerabilityUntil > state.Time ? state.VulnerabilityStacks : 0,
                !EncounterRouteRequest.IsStopped(state.Velocity), state.StartupRemaining > TimeEpsilon, hasWalked,
                state.PositionGoalContact, exposure);
            var score = problem.Score(state, false);
            var canMerge = state.Unsafe.Length <= 64 && !problem.RequiresHistory && state.Time < problem.End - TimeEpsilon;
            var id = labels.Count;
            var head = -1;
            if (canMerge)
            {
                head = visits.GetValueOrDefault(key, -1);
                for (var prior = head; prior >= 0; prior = labels[prior].NextVisit)
                {
                    var old = labels[prior];
                    if (!old.Dominated && Dominates(old.State, old.Score, state, score, key)) return -1;
                }
                for (var prior = head; prior >= 0; prior = labels[prior].NextVisit)
                {
                    var old = labels[prior];
                    if (!old.Dominated && Dominates(state, score, old.State, old.Score, key))
                        labels[prior] = old with { Dominated = true };
                }
                visits[key] = id;
            }
            // Complete a legal direct launch or landing before subdividing the
            // rest of the grid into shorter walks and waits.
            var stage = 3;
            if (state.Time >= problem.End - TimeEpsilon)
            {
                stage = 0;
                hasViableTerminal |= state.RemainingHealth is not <= 0 && state.Failures <= 1;
            }
            else if (state.Forced.HasValue) stage = 0;
            else if (parent == 0) stage = 1;
            else if (direct && CanSteerIntoLaunch(state)) stage = 2;
            var escape = 0f;
            if (stage >= 2)
                foreach (var (hazard, at) in potentiallyLethal)
                    if (at > state.Time)
                        escape = Math.Max(escape, -EncounterHazardRules.Clearance(hazard, state.P));
            queue.Enqueue(id, (score.ProjectedDeath, Math.Max(1, score.Failures), stage, escape,
                -state.Time, -score.FirstViolation, state.Travel));
            labels.Add(new(problem.Copy(state), score, parent, node, command, head));
            return id;
        }

        bool CanSteerIntoLaunch(EncounterForecastState state)
        {
            if (refineZero || EncounterRouteRequest.IsStopped(state.Velocity)) return false;
            foreach (var (at, footprint) in localLaunches)
            {
                var reach = (at - state.Time - state.StartupRemaining) * q.Speed;
                // Same neighborhood exposed for an off-grid point in WalkTo.
                if (reach > 0 && reach <= 2 * Math.Sqrt(2) * cell &&
                    footprint.Distance(new(state.P.X, state.P.Y)) <= reach) return true;
            }
            return false;
        }

        bool Dominates(EncounterForecastState a, PlanScore aScore, EncounterForecastState b, PlanScore bScore, RiskVisit key)
        {
            var comparison = aScore.CompareTo(bScore);
            var sameVulnerability = key.Vulnerability == 0 || a.VulnerabilityUntil == b.VulnerabilityUntil;
            if (a.RemainingHealth == b.RemainingHealth && sameVulnerability)
                return comparison < 0 || comparison == 0 && a.Time <= b.Time + TimeEpsilon;
            if (comparison > 0 || !(a.RemainingHealth >= b.RemainingHealth) || !sameVulnerability ||
                a.P != b.P || a.LandingRadius != b.LandingRadius || a.StartupRemaining != b.StartupRemaining ||
                a.LastWalkAt > b.LastWalkAt || a.Time > b.Time + TimeEpsilon) return false;
            return a.Time >= b.Time - TimeEpsilon ||
                !key.Moving && key.Motion == null && key.Exposure == 0 && !needsTimeSlots &&
                NavigationGrid.CanStopAt(q.Grid!, new(a.P.X, 0, a.P.Y));
        }

        float TerrainDepth(Vector2 point)
        {
            var depth = 0f;
            foreach (var area in areas) depth += Math.Max(0, -EncounterHazardRules.Clearance(area, point));
            return depth;
        }

        void RememberPrefix(EncounterForecastState state, Vector2 command)
        {
            if (state.Failures != 0 || state.Forced.HasValue ||
                Vector2.DistanceSquared(root.P, state.P) <= NavigationFollower.Arrival * NavigationFollower.Arrival) return;
            var depth = TerrainDepth(state.P);
            var seconds = state.Time - start;
            if (depth < escapeDepth || depth == escapeDepth && prefix.Seconds > seconds)
            {
                escapeDepth = depth;
                prefix = new(state.P, seconds) { CommandVelocity = command };
            }
        }
    }
}
