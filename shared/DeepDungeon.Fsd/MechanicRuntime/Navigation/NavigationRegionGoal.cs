using System.Collections;
using System.Numerics;
using PreEcho.Geometry;

namespace PreEcho;

/// <summary>The cells examined by a completed search that found no valid stand.</summary>
public sealed class NavigationRegionExhaustion
{
    private readonly INavigationGrid _grid;
    private readonly Vector3 _target;
    private readonly float _sightOffset;
    private readonly BitArray _examined;

    internal NavigationRegionExhaustion(INavigationGrid grid, Vector3 target, float sightOffset, BitArray examined)
    {
        _grid = grid;
        _target = target;
        _sightOffset = sightOffset;
        _examined = examined;
    }

    public bool AppliesTo(INavigationGrid? map, Vector3 player, Vector3 destination, float offset)
    {
        if (!ReferenceEquals(map?.Topology, _grid.Topology) || destination != _target || offset != _sightOffset)
            return false;
        var (x, y) = _grid.WorldToGrid(player);
        return (uint)x < (uint)_grid.Width && (uint)y < (uint)_grid.Height &&
            _examined[y * _grid.Width + x] && _grid.CanStand(player);
    }
}

/// <summary>A persistent arrival region for one observed target. The host supplies
/// ground and sight observations. Both spatial and timed plans use the same arrival rules.</summary>
public sealed class NavigationRegionGoal(
    Func<INavigationGrid, Vector3, Vector3?> ground,
    Func<Vector3, Vector3, float, float, bool?> canStand,
    Func<Vector3, Vector3, float, float>? horizontalRadiusSquared = null,
    Func<Vector3, Vector3, float, float, bool>? withinRange = null)
{
    // Keep the XZ filter conservative for every accepted ground projection.
    public const float GroundProjectionTolerance = .4f;
    private const float StandClearance = NavigationRange.MovementTolerance;
    private readonly List<Vector3> _rejected = new();
    private INavigationGrid? _terrain;
    private Vector3 _player;
    private readonly Dictionary<Vector2, bool> _accepted = new();

    private DateTime _nextCheck;
    internal float Approach { get; private set; }
    internal float Hold { get; private set; }
    internal float SightOffset { get; private set; }
    internal bool TrackMovingTarget { get; init; }
    internal bool UsingFallback { get; private set; }
    internal Vector3 PathTarget { get; private set; }
    private float CurrentRange => Holding || UsingFallback ? Hold : Approach;
    public ulong TargetId { get; private set; }
    public Vector3 Target { get; private set; }
    public bool Holding { get; private set; }
    public bool Searching { get; internal set; }
    public NavigationRegionExhaustion? ApplicableExhaustion(INavigationGrid? map, Vector3 player) =>
        Exhaustion is { } proof && proof.AppliesTo(map, player, Target, SightOffset) ? proof : null;
    public bool Unreachable => Exhaustion != null;
    public NavigationRegionExhaustion? Exhaustion { get; internal set; }
    public NavigationPath? Path { get; private set; }
    public NavigationRegionProgress SearchProgress { get; internal set; }

    internal Vector3? Project(INavigationGrid map, Vector3 seed) => ground(map, seed);
    internal float ApproachRadiusSquared(Vector3 player, float range) =>
        horizontalRadiusSquared?.Invoke(player, Target, range) ?? range * range;

    internal bool CanExtendRange(Vector3 stand, Vector3 target, float clearance) =>
        Hold > Approach && withinRange?.Invoke(stand, target, Approach, clearance) != true;

    // Both approach and hold stands lie inside this disk. If the whole
    // disk is hit together, no sight or ground query can find a safe one.
    public bool CoveredByImpact(EncounterPlanningSnapshot scene, DateTime now)
    {
        var center = new WPos(Target.X, Target.Z);
        var range = Math.Max(Approach, Hold);
        foreach (var hazard in scene.Hazards)
            if (hazard.Kind == EncounterHazardKind.Impact && hazard.Activation >= now &&
                hazard.Shape is SDCircle circle && circle.Distance(center) + range <= 0)
                return true;
        return false;
    }

    // The interval lattice ranks cells by a cheap lower bound. Only reachable
    // finalists and simulated endpoints request ground and sight observations.
    internal float Distance(Vector2 point, float distanceToApproach, bool lowerBound)
    {
        var range = CurrentRange;
        float outside = Math.Max(0, Vector2.Distance(point, new(Target.X, Target.Z)) - range);
        if (lowerBound) return outside;
        if (outside > 0) return Math.Max(outside, distanceToApproach);
        if (!_accepted.TryGetValue(point, out var accepted))
        {
            var current = point == new Vector2(_player.X, _player.Z);
            var stand = current ? _player : ground(_terrain!, new(point.X, _player.Y, point.Y));
            accepted = stand is { } p && Accept(p, Target, range, current ? 0 : StandClearance) == true;
            _accepted.Add(point, accepted);
        }
        return accepted ? 0 : Math.Max(distanceToApproach, NavigationFollower.Arrival);
    }

    public void Observe(ulong id, Vector3 target, float approach, float hold, float sightOffset = 0)
    {
        if (TargetId != id || approach != Approach || hold != Hold) Reset();
        // A rejected sight line is specific to both endpoints and the current height.
        else if (sightOffset != SightOffset || _rejected.Count != 0 && target != Target) ClearRejected();
        else if (target != Target) Exhaustion = null;
        TargetId = id;
        Target = target;
        Approach = approach;
        Hold = hold;
        SightOffset = sightOffset;
    }

    public void Reset()
    {
        TargetId = 0;
        _terrain = null;
        _rejected.Clear();
        Invalidate();
    }

    /// <summary>Release movement, retaining rejected stands until the observed geometry changes.</summary>
    public void Invalidate()
    {
        ClearRoute();
        Holding = false;
        _nextCheck = default;
    }

    public void Reject(Vector3 stand)
    {
        _rejected.Add(stand);
        Invalidate();
    }

    public void ClearRejected()
    {
        _rejected.Clear();
        Invalidate();
    }

    internal bool? Accept(Vector3 point, Vector3 target, float range, float clearance)
    {
        foreach (var rejected in _rejected)
            if (NavigationRange.Point.Contains(rejected, point)) return false;
        if (clearance > 0 && _terrain is { } terrain && !NavigationGrid.CanStopAt(terrain, point))
            return false;
        return canStand(point, target, range, clearance);
    }

    // Check the actual position first: an already satisfied goal needs no terrain search.
    internal bool ObservePlayer(INavigationGrid? map, Vector3 player, DateTime now)
    {
        _accepted.Clear();
        _player = player;
        if (!ReferenceEquals(map?.Topology, _terrain?.Topology))
        {
            Invalidate();
        }
        _terrain = map;
        if (Exhaustion is { } exhausted && !exhausted.AppliesTo(map, player, Target, SightOffset))
        {
            Exhaustion = null;
            _nextCheck = default;
        }
        bool atEnd = Path is { } pending && NavigationRange.Point.HasArrived(player, pending.Points[^1]);
        if (now < _nextCheck && !atEnd) return false;
        _nextCheck = now.AddMilliseconds(100);
        float range = CurrentRange;
        Holding = Accept(player, Target, range, 0) ?? Holding;
        if (Holding) ClearRoute();
        return true;
    }

    internal void SetPath(NavigationPath? path, bool fallback = false)
    {
        Path = path;
        PathTarget = Target;
        UsingFallback = path != null && fallback;
    }

    private void ClearRoute()
    {
        if (Searching) SearchProgress = SearchProgress with { Status = GridSearchStatus.Cancelled };
        Searching = false;
        SetPath(null);
        Exhaustion = null;
    }

    internal void RefreshNextObservation() => _nextCheck = default;

    internal void HoldPosition()
    {
        Holding = true;
        ClearRoute();
    }
}
