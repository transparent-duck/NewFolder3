using System.Numerics;

namespace PreEcho;

public enum NavigationCommandKind { Move, Wait, Complete, Replan }
public readonly record struct NavigationCommand(NavigationCommandKind Kind, Vector2 Target,
    Vector2? Correction = null)
{
    internal bool WaitingForReceipt { get; init; }
}

/// <summary>One native-free follower for spatial and timed plans. No terrain, mechanic or score queries.</summary>
public sealed class NavigationFollower
{
    public const float Arrival = NavigationRange.MovementTolerance;
    public const float CorrectionLimit = .15f;
    private EncounterRoute? _plan;
    private int _index;
    private int _correctedEnd = -1;
    private bool _waitedForReceipt;
    private Vector2? _lastCorrection;
    public int Index => _index;
    public EncounterRoute? Plan => _plan;
    public NavigationFollower CopyForPrediction() => (NavigationFollower)MemberwiseClone();

    // An offline continuation can change its suffix while the current phase
    // and the waypoints already observed by the follower remain the same.
    internal void ReplacePredictionSuffix(EncounterRoute plan) => _plan = plan;
    internal void AdoptForPrediction(EncounterRoute route, int index)
    {
        Adopt(route);
        _index = Math.Clamp(index, 0, route.Points.Length - 1);
    }

    internal bool MatchPredictedLanding(Vector2 position, double elapsed)
    {
        if (_plan is not { } route) return false;
        var points = route.Points;
        var next = _index + 1;
        if (next + 1 < points.Length && !points[next].GameDriven && next != route.ReceiptStop &&
            points[next].Seconds <= elapsed && points[next + 1].GameDriven) ++next;
        if (next >= points.Length || !points[next].GameDriven || Math.Abs(points[next].Seconds - elapsed) > 1e-5 ||
            Vector2.DistanceSquared(position, points[next].Position) > Arrival * Arrival) return false;
        _index = next;
        return true;
    }
    internal bool WalkingToStop => _plan is { } route && _index + 1 < route.Points.Length
        && (_index + 1 == route.ReceiptStop || _index + 2 == route.Points.Length ||
            route.Points[_index + 2].Position == route.Points[_index + 1].Position);
    internal bool ReceiptRequiresEntry(Vector2 position) =>
        _plan is { ReceiptGoal: { } goal } route && _index + 1 == route.ReceiptStop &&
        !goal.Contains(position);
    public void Reset() { _plan = null; _index = 0; _correctedEnd = -1; _waitedForReceipt = false; _lastCorrection = null; }
    public void Adopt(EncounterRoute? plan)
    {
        if (plan == null || plan.Kind == EncounterRouteKind.NoRoute || ReferenceEquals(plan, _plan)) return;
        if (_plan is { } previous && ReferenceEquals(previous.Points, plan.Points) && previous.OriginUtc == plan.OriginUtc &&
            previous.EncounterId == plan.EncounterId && previous.Timed == plan.Timed && previous.ReplanAtEnd == plan.ReplanAtEnd &&
            previous.AllowCorrection == plan.AllowCorrection && previous.ReceiptStop == plan.ReceiptStop && previous.ReceiptGoal == plan.ReceiptGoal)
        {
            _plan = plan;
            return;
        }
        _plan = plan; _index = 0; _correctedEnd = -1; _waitedForReceipt = false;
    }
    public NavigationCommand Step(in NavigationObservation observation) => Step(observation, null);

    internal NavigationCommand Step(in NavigationObservation observation, SpatialJoin? spatial)
    {
        if (observation.MovementLocked || observation.ForcedMovement)
            return new(NavigationCommandKind.Wait, observation.Position);
        if (_plan is not { Points.Length: > 1 } route)
            return new(NavigationCommandKind.Complete, observation.Position);
        var points = route.Points; var elapsed = (observation.At - route.OriginUtc).TotalSeconds;
        if (route.ReplanAtEnd && (elapsed >= points[^1].Seconds ||
            Vector2.DistanceSquared(observation.Position, points[^1].Position) <= Arrival * Arrival))
            return new(NavigationCommandKind.Replan, observation.Position);
        // Replacing the plan does not grant another correction at the same stop.
        // A subsequent actual walking displacement begins a new walking episode.
        if (_lastCorrection is { } previous && observation.Velocity.LengthSquared() > .01f
            && Vector2.DistanceSquared(observation.Position, previous) > CorrectionLimit * CorrectionLimit)
            _lastCorrection = null;
        // The aim can lie inside a segment. Only the actual destination
        // has arrival tolerance, correction and completion semantics.
        if (spatial is { } join)
        {
            _index = join.SegmentEnd - 1;
            if (join.Next < points.Length)
                return new(NavigationCommandKind.Move, new(join.Aim.X, join.Aim.Z));
        }
        Vector2? correction = null;
        for (; _index + 1 < points.Length; ++_index)
        {
            var a = points[_index]; var b = points[_index + 1];
            if (b.GameDriven)
                return new(elapsed < b.Seconds ? NavigationCommandKind.Wait : NavigationCommandKind.Replan,
                    observation.Position);
            // A mechanic handoff cannot authorize walking to the projected landing.
            if (_index + 2 < points.Length && points[_index + 2].GameDriven && elapsed >= points[_index + 2].Seconds)
                return new(NavigationCommandKind.Replan, observation.Position);
            if (_index == route.ReceiptStop && route.ReceiptGoal is { } receipt)
            {
                if (!receipt.Contains(observation.Position) || elapsed >= b.Seconds && !_waitedForReceipt)
                    return new(NavigationCommandKind.Replan, observation.Position);
                if (elapsed < b.Seconds)
                {
                    _waitedForReceipt = true;
                    return new(NavigationCommandKind.Wait, observation.Position, correction) { WaitingForReceipt = true };
                }
            }
            if (b.CommandVelocity == Vector2.Zero && elapsed < b.Seconds)
                return new(NavigationCommandKind.Wait, observation.Position, correction);
            if (Vector2.DistanceSquared(a.Position, b.Position) < 1e-8f)
            {
                if (elapsed < b.Seconds)
                    return new(NavigationCommandKind.Wait, observation.Position, correction);
                continue;
            }
            var end = _index + 1;
            var stopping = WalkingToStop;
            var distance = Vector2.Distance(observation.Position, b.Position);
            var onTime = !route.Timed || elapsed >= b.Seconds;
            if (stopping && distance <= Arrival)
            {
                if (ReceiptRequiresEntry(observation.Position))
                    return new(NavigationCommandKind.Move, b.Position, correction);
                // A timed moving leg may reach waypoint tolerance before its
                // deadline. Finish the walking command without correcting or pausing.
                if (!onTime && b.KeepMovingToEnd && b.CommandVelocity is { } velocity)
                    return new(NavigationCommandKind.Move, observation.Position + Vector2.Normalize(velocity) * Arrival);
                if (_correctedEnd != end && _lastCorrection == null && observation.CanCorrect && route.AllowCorrection
                    && distance <= CorrectionLimit)
                { correction = b.Position; _correctedEnd = end; _lastCorrection = b.Position; }
                if (!onTime)
                {
                    var receiptWait = end == route.ReceiptStop;
                    _waitedForReceipt |= receiptWait;
                    return new(NavigationCommandKind.Wait, observation.Position, correction) { WaitingForReceipt = receiptWait };
                }
                continue;
            }
            if (!stopping && onTime && EncounterRouteProgress.CanAdvance(observation.Position, a, b,
                    double.PositiveInfinity, Arrival, Arrival)) continue;
            // Ordinary input selects a heading, not a fractional walking speed.
            return new(NavigationCommandKind.Move, b.Position, correction);
        }
        return new(NavigationCommandKind.Complete, points[^1].Position, correction);
    }
}
