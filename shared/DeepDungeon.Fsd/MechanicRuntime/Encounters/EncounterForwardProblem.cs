using DeepDungeon.MechanicPlanning;
using DeepDungeon.MechanicGeometry;
using System.Threading;

namespace MasterPlayer.MechanicRuntime;

internal sealed class EncounterForwardProblem : PlanningProblem<EncounterForecastState>, IStateSearchGuidance<EncounterForecastState>
{
    internal readonly EncounterRouteRequest Request;
    internal readonly CancellationToken Cancellation;
    private readonly EncounterSimulation _simulation;
    private readonly double _start;
    public override double StartTime => _start;
    public override float Speed => Request.Speed;
    public override double[] Ends => _simulation.Ends;
    public override bool RequiresHistory => _simulation.RequiresHistory;
    internal IEnumerable<double> DecisionTimes => _simulation.DecisionTimes;
    internal bool RequiresMovement(double from, double until) => _simulation.RequiresMovement(from, until);
    internal (WPos Previous, float Step, float Radius)? ChaseAt(EncounterForecastState s, double at) => _simulation.ChaseAt(s, at);
    public ReadOnlySpan<Vector2> ControlTargets => [];
    internal EncounterForwardProblem(EncounterRouteRequest request, double start, double horizon, CancellationToken token)
    { Request = request; Cancellation = token; _start = start; _simulation = new(request, start, horizon, token); }
    public override PlanningProblem<EncounterForecastState> WithResolution(double integrationStep, double layerStep = 0) => this;
    public override EncounterForecastState CreateState() => _simulation.CreateState();
    public override EncounterForecastState Copy(EncounterForecastState source) => _simulation.Copy(source);
    public override void CopyFrom(EncounterForecastState target, EncounterForecastState source) => _simulation.CopyFrom(target, source);
    public override Vector2 Position(EncounterForecastState state) => state.P;
    public override void Advance(EncounterForecastState state, Vector2 velocity, double until) => _simulation.Advance(state, velocity, until);
    public override PlanScore Score(EncounterForecastState state, bool terminal)
    {
        var score = EncounterScoring.Score(Request, state, terminal, RequiresHistory);
        if (!terminal) return score;
        if (_simulation.IsExposed(state)) score = score with { RecoveryPending = true };
        return !Request.CanEndAt(state.P, state.Time - _start, state.Mechanic)
            ? score with { GeometryFailures = score.GeometryFailures + 1 } : score;
    }
    public override bool CanHold(PlanScore score) => Request.Snapshot.Hints is not { Goals.Length: > 0 }
        && score.GeometryFailures == 0 && score.Failures == 0 && !score.RecoveryPending && !score.PositionGoalPending && score.Soft < 1e-9 && score.StackDistance == 0;
    public override bool CanReuse(ControlPlan plan, PlanScore score) =>
        base.CanReuse(plan, score) && !score.RecoveryPending && !score.PositionGoalPending && score.ResidenceMarginShortfall == 0 && score.StackDistance == 0;

    internal PlanScore EvaluateRoute(EncounterRoute route)
    {
        var state = CreateState();
        for (var i = 1; i < route.Points.Length && state.Time < End; ++i)
        {
            var (a, b) = (route.Points[i - 1], route.Points[i]);
            if (b.Seconds <= a.Seconds) continue;
            var velocity = b.CommandVelocity ?? (b.Position - a.Position) / (float)(b.Seconds - a.Seconds);
            Advance(state, ControlMath.Project(velocity, Speed), Math.Min(End, _start + b.Seconds));
        }
        if (state.Time < End) Advance(state, Vector2.Zero, End);
        return Score(state, true);
    }

    internal PlanScore? EvaluateContinuation(EncounterRoute route)
    {
        var q = Request;
        var elapsed = (q.Now - route.OriginUtc).TotalSeconds;
        var escaping = route is { PredictedHits: 0, Exposure: > 0, Assessment.RecoveryPending: true };
        var awaitingGoal = route is { ReplanAtEnd: false, Assessment:
            { GeometryFailures: 0, ProjectedDeath: false, RecoveryPending: false, PositionGoalPending: true } };
        if ((!route.Complete && !escaping && !awaitingGoal) || !route.Timed || route.Points.Length < 2 || elapsed < 0
            || q.Observation is not { } observation || q.Displacement != null)
            return null;

        var follower = PredictFollower(route);
        var confirmedUntil = _simulation.ConfirmedContactUntil;
        var state = CreateState();
        while (state.Time < End - 1e-8)
        {
            if (state.Forced is { } motion)
            {
                var before = state.Time;
                Advance(state, Vector2.Zero, Math.Min(End, motion.End));
                if (state.Time <= before || state.TimingUnresolved || state.Forced == null &&
                    !follower.MatchPredictedLanding(state.P, elapsed + state.Time - _start)) return null;
            }
            else if (!AdvanceFollower(state, follower, observation, elapsed, Math.Min(End, _simulation.NextLaunch(state)), confirmedUntil))
                return null;
            if (state.GeometryFailures != 0) return null;
        }
        var score = Score(state, true);
        if (score.GeometryFailures != 0) return null;
        return !score.RecoveryPending || escaping && state.Travel > 0 && score.ResidenceMarginShortfall == 0 && score.StackDistance == 0
            ? score : null;
    }

    internal NavigationFollower PredictFollower(EncounterRoute route)
    {
        var q = Request;
        if (ReferenceEquals(q.Follower?.Plan, route)) return q.Follower!.CopyForPrediction();
        var follower = new NavigationFollower();
        follower.AdoptForPrediction(route, ReferenceEquals(q.Continuation, route) ? q.ContinuationIndex : 0);
        return follower;
    }
    // Step the actual follower to its next switch, arrival or validation boundary.
    internal bool AdvanceFollower(EncounterForecastState state, NavigationFollower follower,
        in NavigationObservation observation, double elapsed, double until, double confirmedContactUntil = double.NegativeInfinity)
    {
        var q = Request;
        var seconds = state.Time - _start;
        var at = q.Now.AddSeconds(seconds);
        var command = follower.Step(observation with
        {
            At = at, Position = state.P, Velocity = state.Velocity,
            ForcedMovement = observation.ForcedMovement || state.Forced.HasValue
        });
        if (command.Kind == NavigationCommandKind.Replan || state.Time < confirmedContactUntil && command.Kind == NavigationCommandKind.Move)
            return false;
        if (state.Time < confirmedContactUntil) until = Math.Min(until, confirmedContactUntil);
        if (command.Correction is { } corrected && corrected != state.P)
        {
            var from = new Vector3(state.P.X, 0, state.P.Y);
            var to = new Vector3(corrected.X, 0, corrected.Y);
            if (!q.Terrain!.CanTraverse(from, to) || EncounterHazardRules.Evaluate(q.Snapshot.Hazards,
                state.P, corrected, seconds, seconds + 1e-7, q.Now, allowExistingExposure: true)
                is not { GeometryValid: true, Hits: 0 }) return false;
            state.P = corrected;
        }
        if (follower.Plan is { } route && follower.Index + 1 < route.Points.Length)
        {
            // The follower reads a DateTime. A switch reached in double time
            // can still be one tick ahead on its clock. Do not skip that wait
            // boundary and simulate the same command through the entire plan.
            var next = route.Points[follower.Index + 1].Seconds;
            if ((at - route.OriginUtc).TotalSeconds < next)
                until = Math.Min(until, state.Time + Math.Max(1d / TimeSpan.TicksPerSecond, next - elapsed - seconds));
        }
        var velocity = Vector2.Zero;
        var delta = command.Target - state.P;
        var distance = delta.Length();
        if (command.Kind == NavigationCommandKind.Move && distance > 1e-6f)
        {
            velocity = delta * (q.Speed / distance);
            var travel = follower.WalkingToStop && !follower.ReceiptRequiresEntry(state.P)
                ? Math.Max(0, distance - NavigationFollower.Arrival) : distance;
            var arrival = q.IntervalTiming
                ? travel / q.Speed + (EncounterRouteRequest.IsStopped(state.Velocity)
                    ? EncounterRouteRequest.StartupSeconds : state.StartupRemaining)
                : q.Motion.TravelSeconds(travel, state.Velocity.Length(), q.Speed);
            until = Math.Min(until, state.Time + Math.Max(1e-5, arrival));
        }
        var before = state.Time;
        Advance(state, velocity, until);
        return state.Time > before && !state.TimingUnresolved;
    }

    public override bool CanExpand(EncounterForecastState state) => state.GeometryFailures == 0 && !state.TimingUnresolved;
    public void SampleTarget(EncounterForecastState s, Random random, bool perturbHistory)
    {
        var center = Request.Snapshot.ArenaCenter; var radius = Request.Snapshot.Arena.Radius;
        s.P = new(center.X + ((float)random.NextDouble() * 2 - 1) * radius,
            center.Z + ((float)random.NextDouble() * 2 - 1) * radius);
        Request.Snapshot.PathMechanic?.Sample(ref s.Mechanic, s.Time, random);
        if (perturbHistory)
            for (var i = 0; i < s.Centers.Length; ++i)
                s.Centers[i] += new Vector2((float)(random.NextDouble() * 6 - 3), (float)(random.NextDouble() * 6 - 3));
    }
    public double Distance(EncounterForecastState a, EncounterForecastState b)
    {
        if (a.Outside != b.Outside || a.PositionGoalContact != b.PositionGoalContact) return double.PositiveInfinity;
        if (a.Forced.HasValue != b.Forced.HasValue) return double.PositiveInfinity;
        double d = Vector2.DistanceSquared(a.P, b.P) + Vector2.DistanceSquared(a.Velocity, b.Velocity);
        if (a.Forced is { } first && b.Forced is { } second)
            d += Vector2.DistanceSquared(first.From, second.From) + Vector2.DistanceSquared(first.To, second.To)
                + Math.Pow(first.MovementStart - second.MovementStart, 2) + Math.Pow(first.End - second.End, 2);
        if (Request.Snapshot.PathMechanic is { } mechanic) d = mechanic.AddDistance(d, a.Mechanic, b.Mechanic);
        for (var i = 0; i < a.Centers.Length; ++i) d += Vector2.DistanceSquared(a.Centers[i], b.Centers[i]);
        return d;
    }
    public ulong Label(EncounterForecastState s) => (ulong)(uint)HashCode.Combine(s.P, s.EventIndex, s.Forced, s.PositionGoalContact, Request.Snapshot.PathMechanic?.BranchDeadline(s.Mechanic) ?? double.PositiveInfinity);
    public double Heuristic(EncounterForecastState s) => EncounterScoring.GoalDistance(Request, s.P);
}
