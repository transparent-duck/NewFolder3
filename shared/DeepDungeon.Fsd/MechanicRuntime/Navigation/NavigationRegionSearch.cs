using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Candidate = PreEcho.GridAStar.Search.Candidate;

namespace PreEcho;

public readonly record struct NavigationRegionProgress(long Id, DateTime StartedUtc, Vector3 Target,
    int Slices, double ComputeMs, int Expanded, int Projections, int MissingGround, GridSearchStatus Status,
    string? Failure, int Candidates, double? WorkerMs, bool ReusedComponent);

/// <summary>Owns one region's route, search and native observation budget.
/// Only the geometric traversal may leave the caller's thread.</summary>
internal sealed class NavigationRegionSearch
{
    private const float StandClearance = NavigationRange.MovementTolerance;
    private const double SearchSliceMilliseconds = 5;
    private readonly GridAStar.Search _tree = new();
    private NavigationRegionTraversal? _traversal;
    private readonly Dictionary<Vector3, (Vector3 Point, bool Valid)> _grounded = new();
    private readonly Stack<Vector3> _pendingGround = new();
    private GridSearchStatus _status = GridSearchStatus.Cancelled;
    private string? _failure;
    private Vector3 _searchStart;
    private Candidate? _candidate, _fallbackCandidate;
    private float _groundHeight;
    private int _checked;
    private float _fallbackCost;
    private bool _unresolved, _usedFallback;
    private readonly List<Vector3> _points = new();
    private Vector3 _searchTarget;
    private Vector3 _candidateTarget;
    private bool _targetMoved;
    private readonly Func<Vector3, bool> _sampled;
    private readonly Func<Action, Task>? _schedule;
    private NavigationRegionGoal _goal;

    internal NavigationRegionSearch(NavigationRegionGoal goal, Func<Action, Task>? schedule)
    {
        _goal = goal;
        _sampled = _grounded.ContainsKey;
        _schedule = schedule;
    }

    // The planner owns one reusable search. A goal retains only its result.
    internal void Synchronize(NavigationRegionGoal? goal)
    {
        if (goal is { Searching: true } && ReferenceEquals(goal, _goal)) return;
        Cancel();
        if (goal != null) _goal = goal;
    }

    private NavigationRegionProgress Progress => new(_searchId, _searchStarted, _searchTarget,
        _slices, _computeMs, _traversal?.Expanded ?? 0, _projections, _missingGround, _status, _failure, _checked,
        _traversal is { Busy: false } t ? t.WorkerMs : null, _traversal?.ReusedComponent == true);
    private long _searchId;
    private DateTime _searchStarted;
    private int _slices, _projections, _missingGround;
    private double _computeMs;

    // Resolve against the full physical map even when the timed solver uses a local window.
    internal void Resolve(INavigationGrid map, Vector3 player, bool refresh, DateTime now, CancellationToken token)
    {
        if (_goal.Holding || _goal.Exhaustion != null) return;
        if (refresh)
        {
            if (_goal.Path is { } path)
            {
                var end = path.Points[^1];
                if (!NavigationRange.Point.HasArrived(player, end))
                {
                    if (_goal.Accept(end, _goal.Target, _goal.UsingFallback ? _goal.Hold : _goal.Approach, StandClearance) == true)
                    {
                        Cancel();
                        return;
                    }
                    // A still-usable fallback stand buys time for the incremental
                    // search. If both ranges fail, connect the remaining corridor to
                    // a verified live stand before discarding its traversable prefix.
                    if (_goal.Hold <= _goal.Approach || _goal.Accept(end, _goal.Target, _goal.Hold, StandClearance) != true)
                    {
                        if (_goal.Target != _goal.PathTarget && TryReconnect(map, player, path, _goal.PathTarget))
                        {
                            Cancel();
                            return;
                        }
                        _goal.SetPath(null);
                    }
                }
                else _goal.SetPath(null);
            }
            if (TryDirect(map, player))
            {
                Cancel();
                return;
            }
            if (_status != GridSearchStatus.Running) Begin(map, player, now);
        }
        if (_status != GridSearchStatus.Running) return;
        var stamp = Stopwatch.GetTimestamp();
        GridSearchStatus status;
        try { status = Step(map, token); }
        catch (Exception error)
        {
            _failure = error.Message;
            _status = GridSearchStatus.Unavailable;
            StopSearch();
            throw;
        }
        _computeMs += Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
        _status = status;
        if (status == GridSearchStatus.Running)
        {
            _goal.SearchProgress = Progress;
            return;
        }
        StopSearch();
        if (status == GridSearchStatus.Found)
        {
            _points.Clear();
            if ((_usedFallback ? _fallbackCandidate : _candidate) is { } chosen)
                chosen.CopyPath(_points, p => _grounded[p].Point);
            else _points.Add(_searchStart);
            var end = _points[^1];
            var range = _usedFallback ? _goal.Hold : _goal.Approach;
            if (_goal.Accept(player, _goal.Target, range, 0) == true)
            {
                _goal.HoldPosition();
            }
            else if (!NavigationRange.Point.HasArrived(player, end)
                && _goal.Accept(end, _goal.Target, range, StandClearance) == true)
            {
                _goal.SetPath(new(map, _points.ToArray()), _usedFallback);
            }
            else if (_goal.Target != _searchTarget)
            {
                // A time-sliced search can finish after its target has moved.
                TryReconnect(map, player, new(map, _points.ToArray()), _searchTarget);
            }
        }
        if (status == GridSearchStatus.Exhausted && _goal.Target == _searchTarget && _goal.Path == null)
        {
            var exhausted = new NavigationRegionExhaustion(map, _searchTarget, _goal.SightOffset, _traversal!.Cells);
            if (exhausted.AppliesTo(map, player, _goal.Target, _goal.SightOffset)) _goal.Exhaustion = exhausted;
        }
    }

    private bool TryReconnect(INavigationGrid map, Vector3 player, NavigationPath path, Vector3 previousTarget)
    {
        var points = path.Points;
        var seed = points[^1] + (_goal.Target - previousTarget);
        if (_goal.Project(map, seed) is not { } stand || _goal.Accept(stand, _goal.Target, _goal.Approach, StandClearance) != true)
            return false;

        // Only reuse the part ahead of the player. Prefer the shortest retained
        // prefix, so a patrol never leaves a growing trail of obsolete endpoints.
        if (map.CanTraverse(player, stand))
        {
            _goal.SetPath(new(map, [player, stand]));
        }
        else
        {
            if (path.Join(map, player) is not { } join) return false;
            var tail = join.Aim;
            int next = join.Next;
            int exit = next;
            while (!map.CanTraverse(tail, stand))
            {
                if (exit == points.Length || !map.CanTraverse(tail, points[exit])) return false;
                tail = points[exit++];
            }
            var route = new Vector3[exit - next + 3];
            route[0] = player;
            route[1] = join.Aim;
            Array.Copy(points, next, route, 2, exit - next);
            route[^1] = stand;
            _goal.SetPath(new(map, route));
        }
        return true;
    }

    private bool TryDirect(INavigationGrid map, Vector3 player)
    {
        var delta = new Vector2(player.X - _goal.Target.X, player.Z - _goal.Target.Z);
        var range = _goal.Approach - StandClearance;
        var radiusSquared = _goal.ApproachRadiusSquared(player, range);
        if (radiusSquared <= 0 || delta.LengthSquared() <= radiusSquared) return false;
        // Follow a clear lane into the region. The player's own range check
        // stops the follower at entry, even when this interior waypoint is farther away.
        var offset = Vector2.Normalize(delta) * (MathF.Sqrt(radiusSquared) * .5f);
        var seed = new Vector3(_goal.Target.X + offset.X, player.Y, _goal.Target.Z + offset.Y);
        if (_goal.Project(map, seed) is not { } end || !map.CanTraverse(player, end)
            || _goal.Accept(end, _goal.Target, _goal.Approach, StandClearance) != true) return false;
        _goal.SetPath(new(map, [player, end]));
        return true;
    }

    private void Cancel()
    {
        if (_status == GridSearchStatus.Running) StopSearch();
    }

    private void StopSearch()
    {
        if (_traversal == null) return;
        _traversal.Cancel();
        if (_status == GridSearchStatus.Running)
        {
            _status = GridSearchStatus.Cancelled;
            _goal.RefreshNextObservation();
        }
        _goal.Searching = false;
        _goal.SearchProgress = Progress;
    }

    private void Begin(INavigationGrid map, Vector3 player, DateTime now)
    {
        // A cancelled traversal may still be draining. Its arrays cannot be
        // reused until the worker exits, even if the target already changed.
        if (_traversal is { Busy: true }) { _goal.RefreshNextObservation(); return; }
        var stamp = Stopwatch.GetTimestamp();
        _searchStart = player;
        _candidateTarget = _searchTarget = _goal.Target;
        _targetMoved = false;
        _searchId = _goal.SearchProgress.Id + 1;
        _searchStarted = now;
        _slices = _projections = _missingGround = _checked = 0;
        _grounded.Clear();
        _pendingGround.Clear();
        _candidate = _fallbackCandidate = null;
        _fallbackCost = float.PositiveInfinity;
        _unresolved = _usedFallback = false;
        _failure = null;
        float radius = Math.Max(_goal.Approach, _goal.Hold) + NavigationRegionGoal.GroundProjectionTolerance;
        _traversal = new(_tree, map, player, _goal.Target, _goal.Approach, radius);
        _traversal.Start(_schedule);
        _status = GridSearchStatus.Running;
        _goal.Searching = true;
        _computeMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
    }

    // The worker never invokes these callbacks. Preserve the original Y seed
    // at each step, including uphill approaches from outside the target disk.
    private GridSearchStatus Step(INavigationGrid map, CancellationToken token)
    {
        var stamp = Stopwatch.GetTimestamp();
        // Keep the worker's original disk and ordering. Only the native checks
        // on this slice need the latest observed enemy position.
        if (_goal.TrackMovingTarget && _candidateTarget != _goal.Target)
        {
            _targetMoved = true;
            _candidateTarget = _goal.Target;
            if (float.IsFinite(_fallbackCost))
            {
                var stand = _fallbackCandidate is { } c ? _grounded[c.Position].Point : _searchStart;
                if (_goal.Accept(stand, _candidateTarget, _goal.Hold, _fallbackCandidate == null ? 0 : StandClearance) != true)
                {
                    _fallbackCandidate = null;
                    _fallbackCost = float.PositiveInfinity;
                }
            }
        }
        // The exact player position is not a cell centre. It can be the
        // cheapest valid outer stand even if every nearby centre fails.
        if (++_slices == 1 && Consider(null, _searchStart)) return GridSearchStatus.Found;
        while (Stopwatch.GetElapsedTime(stamp).TotalMilliseconds < SearchSliceMilliseconds)
        {
            if (token.IsCancellationRequested) return GridSearchStatus.Cancelled;
            if (_candidate == null)
            {
                if (!_traversal!.TryRead(out var next, out bool finished))
                {
                    if (finished) return FinishTraversal();
                    if (_traversal.Busy) return GridSearchStatus.Running;
                    continue;
                }
                // An outer stand only improves the result at lower cost.
                // Skipped cells can still seed later candidates on a slope.
                if (next.Cost >= _fallbackCost)
                {
                    var p = next.Position;
                    float limit = _goal.Approach + NavigationRegionGoal.GroundProjectionTolerance;
                    if (Vector2.DistanceSquared(new(p.X, p.Z), new(_candidateTarget.X, _candidateTarget.Z)) > limit * limit)
                        continue;
                }
                _candidate = next;
                var anchor = next.CopyPathSuffix(_pendingGround, _sampled);
                _groundHeight = anchor is { } previous ? _grounded[previous].Point.Y : _searchStart.Y;
            }
            if (_pendingGround.TryPop(out var cell))
            {
                var seed = cell with { Y = _groundHeight };
                var projected = _goal.Project(map, seed);
                ++_projections;
                if (projected == null) ++_missingGround;
                else _groundHeight = projected.Value.Y;
                _grounded.Add(cell, (projected ?? seed, projected != null));
                if (_pendingGround.Count != 0) continue;
            }
            var (point, valid) = _grounded[_candidate.Value.Position];
            if (valid && Consider(_candidate, point)) return GridSearchStatus.Found;
            if (!valid && Vector2.Distance(new(point.X, point.Z), new(_candidateTarget.X, _candidateTarget.Z)) <= _goal.Hold)
                _unresolved = true;
            _candidate = null;
        }
        return GridSearchStatus.Running;
    }

    private bool Consider(Candidate? candidate, Vector3 point)
    {
        float cost = candidate?.Cost ?? 0;
        bool current = NavigationRange.Point.HasArrived(_searchStart, point);
        var stand = current ? _searchStart : point;
        float clearance = current ? 0 : StandClearance;
        if (candidate != null) ++_checked;
        var inner = _goal.Accept(stand, _candidateTarget, _goal.Approach, clearance);
        if (inner == true) return true;
        _unresolved |= inner == null;
        // Extending the range cannot clear the same blocked sight line.
        if (cost < _fallbackCost && _goal.CanExtendRange(stand, _candidateTarget, clearance))
        {
            var outer = _goal.Accept(stand, _candidateTarget, _goal.Hold, clearance);
            if (outer == true) { _fallbackCandidate = candidate; _fallbackCost = cost; }
            _unresolved |= outer == null;
        }
        return false;
    }

    private GridSearchStatus FinishTraversal()
    {
        if (_tree.Status == GridSearchStatus.Unavailable)
        {
            _failure = _tree.Failure;
            return GridSearchStatus.Unavailable;
        }
        // Unknown observations prevent declaring exhaustion, but never
        // invalidate a verified outer stand when no inner stand was found.
        if (float.IsFinite(_fallbackCost))
        {
            _usedFallback = true;
            return GridSearchStatus.Found;
        }
        // Mixed observations cannot prove exhaustion, even if the enemy returned.
        if (_targetMoved) return GridSearchStatus.Cancelled;
        _failure = _unresolved ? "reachable-position-observation-unavailable" : "no-reachable-goal";
        return _unresolved ? GridSearchStatus.Unavailable : GridSearchStatus.Exhausted;
    }
}
