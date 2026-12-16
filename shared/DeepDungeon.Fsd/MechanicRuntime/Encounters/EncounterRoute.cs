using System;
using System.Numerics;

namespace PreEcho;

public enum NavigationPlanResult { None, SpatialPath, AttackApproach, Reentry, Searching, Unavailable, NoPath, Fault }
public enum EncounterRouteKind { Ready, Approach, NoRoute }

public readonly record struct IntervalSearchBudget(int MaxExpansions, TimeSpan MaxDuration)
{
    public static readonly IntervalSearchBudget Synchronous = new(9_000, TimeSpan.FromMilliseconds(15));
}

public readonly record struct EncounterRoutePoint(Vector2 Position, double Seconds)
{
    public Vector2? CommandVelocity { get; init; }
    public bool GameDriven { get; init; }
    internal bool KeepMovingToEnd { get; init; }
}

public readonly record struct RecoveryComparison(int HoldHits, double HoldExposure,
    int? CandidateHits, double? CandidateExposure, double? CandidateFirstViolation);

public sealed record EncounterRoute(ulong EncounterId, DateTime OriginUtc,
    EncounterRouteKind Kind, EncounterRoutePoint[] Points,
    int PredictedHits, float Exposure, int Expanded, string? Reason)
{
    public NavigationPlanResult PlanResult { get; init; }
    internal bool IntervalTiming { get; init; }
    public double? CompletionSlack { get; init; }
    public RecoveryComparison? Recovery { get; init; }
    public bool Timed { get; init; } = true;
    public bool AllowCorrection { get; init; } = true;
    public bool Complete { get; init; } = true;
    public bool ReplanAtEnd { get; init; }
    internal PositionGoal? ReceiptGoal { get; init; }
    internal int ReceiptStop { get; init; } = -1;
    internal PreEcho.Planning.PlanScore? Assessment { get; init; }
    public bool ProjectedDeath => Assessment?.ProjectedDeath == true;
    public long PredictedDamage => Assessment?.KnownDamage ?? 0;
    public int UnknownDamageHits => Assessment?.UnknownDamageHits ?? 0;
    internal double KnockbackSlack { get; init; } = double.PositiveInfinity;
}

/// <summary>One frozen planning request — the surface captures everything
/// on the framework thread; the worker never touches game APIs. OriginUtc
/// for any accepted route is THIS request's Now, never the wall clock.</summary>
public readonly record struct EncounterRouteRequest(
    EncounterPlanningSnapshot Snapshot, DateTime Now, ulong PlayerId,
    Vector2 Position, Vector2 Goal, float GoalRadius, float Speed,
    Vector2 PreviousDirection)
{
    public DateTime? PreferredCastHoldUntil { get; init; }
    public NavigationRegionGoal? Region { get; init; }
    public EncounterRoute? Continuation { get; init; }
    public int ContinuationIndex { get; init; }
    public NavigationFollower? Follower { get; init; }
    public bool TraceRecovery { get; init; }
    public NavigationObservation? Observation { get; init; }
    public INavigationTerrain? Terrain { get; init; }
    public INavigationGrid? Grid { get; init; }
    public IntervalSearchBudget? IntervalBudget { get; init; } = IntervalSearchBudget.Synchronous;
    internal TimeSpan RiskHandoffAllowance { get; init; }
    internal Action<EncounterRoute>? PublishRiskIncumbent { get; init; }
    public NavigationPlanResult PlanResult { get; init; }
    internal bool IntervalTiming { get; init; }
    internal KnockbackPrediction? TimingBoundary { get; init; }

    // Convert independent control and motion facts into the existing timed
    // edges, once per query. Never change the effect time used for receipts.
    internal EncounterRouteRequest ForSimulation()
    {
        var events = Snapshot.Knockbacks;
        // The owner still reports a pending effect. Its nominal time may
        // have passed between capture and planning. It can fire immediately.
        if (events.Length != 0 && events[0].Source.Activation < Now)
        {
            events = (KnockbackPrediction[])events.Clone();
            for (int i = 0; i < events.Length && events[i].Source.Activation < Now; ++i)
                events[i] = events[i] with { Source = events[i].Source with { Activation = Now } };
        }
        if (Snapshot.Hints is not { WalkLock: { } span } hints || span.End <= span.Start || span.End <= Now)
            return ReferenceEquals(events, Snapshot.Knockbacks) ? this : this with { Snapshot = Snapshot with { Knockbacks = events } };
        var start = span.Start < Now ? Now : span.Start;
        int first = 0;
        while (first < events.Length && events[first].Source.Activation < start) ++first;
        KnockbackPrediction[] edges;
        if (first == events.Length || events[first].Source.Activation >= span.End)
        {
            // A stationary forced segment still advances time and hazards.
            var stay = new KnockbackPrediction(new(default, 0, start, null, default,
                DisplacementKind.None, 0, [], 0, true, 0, false), false, false, 0, 0)
                { Timing = new(0, 0) { InputLockDuration = (span.End - start).TotalSeconds } };
            edges = [..events.AsSpan(0, first), stay, ..events.AsSpan(first)];
        }
        else
        {
            edges = (KnockbackPrediction[])events.Clone();
            for (int i = first; i < events.Length && events[i].Source.Activation < span.End; ++i)
            {
                ref readonly var effect = ref events[i];
                var at = i == first ? start : effect.Source.Activation;
                var until = i + 1 < events.Length && events[i + 1].Source.Activation < span.End
                    ? events[i + 1].Source.Activation : span.End;
                edges[i] = effect with
                {
                    Source = effect.Source with { Activation = at },
                    Timing = effect.Timing with
                    {
                        EffectDelay = (effect.Source.Activation - at).TotalSeconds,
                        InputLockDuration = (until - at).TotalSeconds
                    }
                };
            }
        }
        return this with { Snapshot = Snapshot with { Knockbacks = edges, Hints = hints with { WalkLock = null } } };
    }

    internal bool CanContactPositionGoal(Vector2 position, double seconds) =>
        Snapshot.PositionGoal is { } goal && goal.Distance(position) == 0 &&
        (goal.Deadline == null || seconds <= (goal.Deadline.Value - Now).TotalSeconds + 1e-7);

    internal bool ContactsPositionGoal(Vector2 position, double from, double until) =>
        CanContactPositionGoal(position, from) && (Snapshot.PositionGoal is not { RequiresStatusReceipt: true } goal ||
            Math.Min(until, (goal.Deadline - Now)?.TotalSeconds ?? double.PositiveInfinity) > from);

    internal bool CanEndAt(Vector2 position, double seconds, in MechanicBranchState branch)
    {
        if (TimingBoundary is not { } boundary || seconds + 1e-6 < (boundary.Source.Activation - Now).TotalSeconds)
            return true;
        var landing = EncounterDisplacement.Project(Snapshot, boundary, position, branch);
        return boundary.AllowsLanding(landing) &&
            Terrain!.CanTraverse(new(position.X, 0, position.Y), new(landing.X, 0, landing.Y));
    }

    internal const double StartupSeconds = .1;
    internal static bool IsStopped(Vector2 velocity) => velocity.LengthSquared() < .0001f;
    // Startup consumes predicted travel time while walking input is already held.
    internal Vector2 AdvanceWalking(ref Vector2 velocity, ref double startupRemaining, Vector2 command, double seconds)
    {
        if (!IntervalTiming) return Motion.Advance(ref velocity, command, seconds);
        if (command == Vector2.Zero) startupRemaining = 0;
        else if (IsStopped(velocity)) startupRemaining = StartupSeconds;
        velocity = command;
        var delay = Math.Min(startupRemaining, seconds);
        startupRemaining -= delay;
        return command * (float)(seconds - delay);
    }
    public NavigationMotion Motion => Observation?.Motion ?? NavigationMotion.Instant;
    public NativeDisplacementObservation? Displacement => (Observation?.Displacement ?? Snapshot.Displacement) is { } motion
        && motion.End > Now && (motion.Native || motion.MovementStart > Now) ? motion : null;
    public Vector2 Velocity => Observation?.Velocity ?? Vector2.Zero;
}

