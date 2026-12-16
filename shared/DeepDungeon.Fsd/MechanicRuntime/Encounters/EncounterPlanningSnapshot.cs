using System;
using System.Numerics;
using PreEcho.Geometry;

namespace PreEcho;

/// <summary>Native-free planning contracts: immutable copies of world
/// state for the encounter planner. No Actor/native pointers in records.</summary>
// Impact is one check at Activation; repeated damage requires repeated entries.
// Persistent remains forbidden until ExpiresAt, or while present if the end is unknown.
public enum EncounterHazardKind { Impact, Persistent }

// Regions use the signed distance convention of the geometry library (inside < 0).
// A receipt goal plans a stationary contact before its deadline. A route may
// reserve an exit; only the encounter observes the state that clears the goal.
public sealed record PositionGoal(ShapeDistance Region, DateTime? Deadline = null)
{
    public bool RequiresStatusReceipt { get; init; }
    internal bool Contains(Vector2 feet) => Region.Distance(new(feet.X, feet.Y)) < 0;
    public float Distance(Vector2 feet) => MathF.Max(0,
        Region.Distance(new(feet.X, feet.Y)) + NavigationRange.MovementTolerance);
}

internal sealed class OutsideRegion(ShapeDistance region) : ShapeDistance
{
    public override float Distance(in WPos point) => -region.Distance(point);
}

/// <summary>Detached geometry provenance for diagnostics/reconstruction.
/// The planner continues to evaluate Shape; these values do not affect scoring.</summary>
public sealed record EncounterHazardGeometry(string Kind, float OriginX, float OriginZ,
    float RotationRadians = 0, float InnerRadius = 0, float OuterRadius = 0,
    float LengthFront = 0, float LengthBack = 0, float HalfWidth = 0,
    float HalfAngleRadians = 0, bool Inverted = false);

public readonly record struct EncounterHazard(ShapeDistance Shape, DateTime Activation,
    EncounterHazardKind Kind, ulong SourceId = 0, bool Predicted = false)
{
    public EncounterHazardGeometry? Geometry { get; init; }
    public uint ActionId { get; init; }
    internal EncounterDamageProfile? Damage { get; init; }
    internal int ObservedVulnerability { get; init; }
    internal uint EstimatedDamage => Damage?.Estimate(ObservedVulnerability).Amount ?? 0;
    // A scheduled footprint blocks movement for its whole active interval.
    public bool BlocksTerrain { get; internal init; }
    internal float ClearanceMargin { get; init; } = EncounterHintPlanner.HintMargin;
    public DateTime? ExpiresAt { get; init; }
}

public readonly record struct EncounterMovingCircle(ulong SourceId, WPos Position,
    WPos OrbitCenter, float Radius, float AngularVelocity, DateTime ObservedAt)
{
    public Vector2 PositionAt(DateTime time) => EncounterOrbit.Center(this, time, 0);
    // A linear mover occupies Position until its recorded departure time.
    public Vector2 LinearVelocity { get; init; }
}

public readonly record struct EncounterChaser(ulong TargetId, WPos TargetPosition,
    WPos PreviousPosition, float Radius, float NextStepDistance, float StepDistance,
    int Remaining, DateTime NextActivation, double Interval);

public sealed record EncounterPlanningSnapshot(ushort Territory, ulong EncounterId,
    uint BossOID, DateTime CapturedAt, Vector3 BossPosition, float BossRadius,
    bool BossTargetable, bool BossDead, WPos ArenaCenter, ArenaBounds Arena,
    EncounterHazard[] Hazards, ShapeDistance[] StaticObstacles,
    EncounterMovingCircle[] MovingObstacles, EncounterChaser[] Chasers)
{
    // A local hazard frame has no encounter actor. Its bounds limit the search
    // window; the duty's navigation map supplies the physical terrain.
    public bool UsesDutyTerrain { get; internal init; }
    internal BossFloorMap? PhysicalBossFloor { get; } = BossOID == 0 ? null : BossFloorMap.For(Territory);

    /// <summary>Frame-scoped navigation hints.
    /// Chasers retain diagnostic provenance; ChasingHazards are the adapted rules.</summary>
    public EncounterHintState? Hints { get; init; }
    public (DateTime Start, DateTime End)? DowntimeWindow { get; init; }
    public PositionGoal? PositionGoal { get; init; }
    // Displacement duration and application timing come from the action motion profile.
    public KnockbackPrediction[] Knockbacks { get; init; } = [];
    public NativeDisplacementObservation? Displacement { get; init; }
    public EncounterChaser[] ChasingHazards { get; init; } = [];
    internal EncounterPathMechanic? PathMechanic { get; init; }
    public EncounterPursuit? Pursuit => PathMechanic as EncounterPursuit;
    internal long? DamageBudget { get; init; }
    internal (int Stacks, DateTime Until) Vulnerability { get; init; }
    // Keep the recorded PT50 shape and the public replay API readable by existing callers.
    public EncounterResidenceHazard? Residence
    {
        get => PathMechanic as EncounterResidenceHazard;
        init => PathMechanic = value;
    }
    // Directed barriers: entry is blocked, an already covered start may escape.
    public ShapeDistance[] TemporaryObstacles { get; init; } = [];

    public bool RequiresTimedPlanning => PositionGoal != null || Hazards.Length != 0 || MovingObstacles.Length != 0 || Knockbacks.Length != 0 ||
        Displacement != null || ChasingHazards.Length != 0 || PathMechanic != null ||
        Hints is { StackGoals.Length: > 0 } or { HasWalkConstraint: true };

    // Compare movement inputs, excluding position and targeting preferences.
    // A new frame alone does not mean the constraints have changed.
    public bool HasSameMovementConstraints(EncounterPlanningSnapshot? previous) =>
        ReferenceEquals(this, previous) ||
        previous != null && PositionGoal == previous.PositionGoal && UsesDutyTerrain == previous.UsesDutyTerrain &&
        ArenaCenter == previous.ArenaCenter && ReferenceEquals(Arena, previous.Arena) &&
        ReferenceEquals(PhysicalBossFloor, previous.PhysicalBossFloor) && Equals(PathMechanic, previous.PathMechanic) &&
        Hazards.SequenceEqual(previous.Hazards) && Knockbacks.SequenceEqual(previous.Knockbacks) &&
        MovingObstacles.SequenceEqual(previous.MovingObstacles) && ChasingHazards.SequenceEqual(previous.ChasingHazards) &&
        NativeDisplacementObservation.SameMotion(Displacement, previous.Displacement) &&
        StaticObstacles.SequenceEqual(previous.StaticObstacles) &&
        TemporaryObstacles.SequenceEqual(previous.TemporaryObstacles) &&
        SameMovementHints(Hints, previous.Hints);

    /// <summary>Check whether a pending plan lacks a current movement event.</summary>
    public bool HasNewMovementEvents(EncounterPlanningSnapshot planned, DateTime now)
    {
        if (ReferenceEquals(this, planned)) return false;
        if (Hints?.WalkLock != planned.Hints?.WalkLock ||
            (Hints?.AwaitingDisplacement == true) != (planned.Hints?.AwaitingDisplacement == true)) return true;
        if (Pursuit is { } pursuit && (planned.Pursuit?.SourceId != pursuit.SourceId ||
            planned.Pursuit.MoveAt != pursuit.MoveAt || planned.Pursuit.DetonateAt != pursuit.DetonateAt)) return true;
        if (PositionGoal != planned.PositionGoal || !ReferenceEquals(Arena, planned.Arena) ||
            ArenaCenter != planned.ArenaCenter || !TemporaryObstacles.SequenceEqual(planned.TemporaryObstacles)) return true;
        foreach (var orbit in MovingObstacles)
        {
            var found = false;
            foreach (var previous in planned.MovingObstacles)
            {
                if (previous.SourceId != orbit.SourceId) continue;
                // A fresh observation on the predicted arc keeps the same constraint.
                var expected = EncounterOrbit.Center(previous, orbit.ObservedAt, 0);
                found = previous.Radius == orbit.Radius && previous.OrbitCenter == orbit.OrbitCenter &&
                    previous.LinearVelocity == orbit.LinearVelocity &&
                    Math.Sign(previous.AngularVelocity) == Math.Sign(orbit.AngularVelocity) &&
                    Vector2.DistanceSquared(expected, orbit.Position.ToVec2()) <= NavigationFollower.Arrival * NavigationFollower.Arrival;
                break;
            }
            if (!found) return true;
        }
        foreach (ref readonly var knockback in Knockbacks.AsSpan())
        {
            var source = knockback.Source;
            if (source.Activation == DateTime.MaxValue) continue;
            var found = false;
            foreach (ref readonly var previous in planned.Knockbacks.AsSpan())
            {
                if (previous.Source.ActorID != source.ActorID || previous.Source.ActionID != source.ActionID
                    || previous.Source.Activation != source.Activation || previous.Timing != knockback.Timing
                    || previous.Source.Origin != source.Origin || previous.Source.Direction != source.Direction
                    || previous.Source.Distance != source.Distance || previous.Source.Kind != source.Kind)
                    continue;
                found = true;
                break;
            }
            if (!found) return true;
        }

        // Hints are a multiset: two simultaneous hazards can share a source,
        // timestamp and shape type. Each planned entry may cover one event.
        Span<bool> matched = planned.Hazards.Length <= 64
            ? stackalloc bool[planned.Hazards.Length]
            : new bool[planned.Hazards.Length];
        matched.Clear();
        foreach (ref readonly var hazard in Hazards.AsSpan())
        {
            if (hazard.Activation == DateTime.MaxValue ||
                (hazard.Kind == EncounterHazardKind.Impact ? hazard.Activation < now : hazard.ExpiresAt <= now))
                continue;
            var i = 0;
            for (; i < matched.Length; ++i)
            {
                if (matched[i] || !SameEvent(hazard, planned.Hazards[i], now)) continue;
                matched[i] = true;
                break;
            }
            if (i == matched.Length) return true;
        }
        return false;

        static bool SameEvent(in EncounterHazard a, in EncounterHazard b, DateTime now)
        {
            if (a.Kind != b.Kind || a.BlocksTerrain != b.BlocksTerrain || a.SourceId != b.SourceId || a.ExpiresAt != b.ExpiresAt ||
                a.ClearanceMargin != b.ClearanceMargin || a.Damage != b.Damage ||
                a.ObservedVulnerability != b.ObservedVulnerability || b.Activation == DateTime.MaxValue ||
                a.Activation != b.Activation && !(a.Kind == EncounterHazardKind.Persistent &&
                    a.Activation <= now && b.Activation <= now))
                return false;
            if (a.Shape is SDCircle circle && b.Shape is SDCircle previous)
                return circle.Center == previous.Center && circle.Radius == previous.Radius;
            if (a.Geometry != null && b.Geometry != null)
                return a.Geometry == b.Geometry;
            // Opaque shapes retain their schedule and type across captures.
            // The actual geometry is checked separately on the live route.
            return a.Shape.GetType() == b.Shape.GetType();
        }
    }

    public bool ChangesSurvivability(EncounterRoute? route, EncounterPlanningSnapshot? planned) =>
        route is { Assessment.KnownDamage: > 0 } &&
        (DamageBudget <= route.Assessment.Value.KnownDamage) != (planned?.DamageBudget <= route.Assessment.Value.KnownDamage);

    private static bool SameMovementHints(EncounterHintState? current, EncounterHintState? previous) =>
        ReferenceEquals(current, previous) || current != null && previous != null &&
        current.Mode == previous.Mode && current.KeepMoving == previous.KeepMoving &&
        current.WalkLock == previous.WalkLock && current.AwaitingDisplacement == previous.AwaitingDisplacement &&
        (current.Mode == EncounterMovementMode.Normal ||
            current.ModeActivation == previous.ModeActivation && current.ModeFinish == previous.ModeFinish) &&
        current.StackGoals.SequenceEqual(previous.StackGoals);
}
