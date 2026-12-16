using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;

namespace PreEcho;

public enum GridSearchStatus { Running, Found, Exhausted, Cancelled, Unavailable }

/// <summary>One eight-connected A* implementation for fixed destinations and goal regions.</summary>
public static class GridAStar
{
    public static bool TryFindPath(INavigationGrid map, Vector3 start,
        Vector3 end, List<Vector3> path, List<Vector3>? rawPath = null, Search? search = null,
        CancellationToken token = default) =>
        TryFindPath(map, start, end, path, rawPath, search, token, out _);

    internal static bool TryFindPath(INavigationGrid map, Vector3 start, Vector3 end,
        List<Vector3> path, List<Vector3>? rawPath, Search? search, CancellationToken token,
        out GridSearchStatus status)
    {
        token.ThrowIfCancellationRequested();
        status = GridSearchStatus.Unavailable;
        path.Clear(); rawPath?.Clear();
        var (ex, ey) = map.WorldToGrid(end);
        (ex, ey) = NearestFree(map, ex, ey);
        if (ex < 0) return false;
        var snapped = map.GridToWorld(ex, ey);
        search ??= new Search();
        search.Begin(map, start, p => p.X == snapped.X && p.Z == snapped.Z,
            p =>
            {
                float dx = Math.Abs(p.X - snapped.X), dz = Math.Abs(p.Z - snapped.Z);
                return Math.Max(dx, dz) + .4142136f * Math.Min(dx, dz);
            });
        while (search.Status == GridSearchStatus.Running)
            search.Step(int.MaxValue, double.PositiveInfinity, token);
        token.ThrowIfCancellationRequested();
        status = search.Status;
        if (status != GridSearchStatus.Found) return false;
        search.CopyPath(path, rawPath);
        // Keep the reachable grid endpoint if the exact destination is obstructed.
        if (path.Count > 0 && Vector3.DistanceSquared(path[^1], end) > 1e-8f
            && map.CanTraverse(path[^1], end)) path.Add(end);
        return true;
    }

    /// <summary>Eight-connected bitmap traversal. A settled node and its
    /// ancestor chain are immutable until the next Begin.</summary>
    public sealed class Search
    {
        private INavigationGrid? _map;
        private Func<Vector3, bool?>? _goal;
        private Func<Vector3, float>? _estimate;
        private readonly PriorityQueue<int, float> _open = new();
        private readonly List<int> _chain = new();
        private float[] _cost = [];
        private int[] _parent = [];
        private byte[] _state = [];
        private Vector3[] _positions = [];
        private Vector3 _start;
        private float _cellSize;
        private int _endpoint = -1;
        private bool _startChecked, _unresolvedGoal;
        public GridSearchStatus Status { get; private set; } = GridSearchStatus.Cancelled;
        public int Expanded { get; private set; }
        public string? Failure { get; private set; }

        public void Begin(INavigationGrid map, Vector3 start, Func<Vector3, bool?> goal,
            Func<Vector3, float>? estimate = null)
        {
            BeginTraversal(map, start, estimate);
            _goal = goal;
        }

        private void BeginTraversal(INavigationGrid map, Vector3 start, Func<Vector3, float>? estimate)
        {
            _map = map; _start = start; _estimate = estimate; _goal = null;
            _open.Clear(); _endpoint = -1; Expanded = 0;
            _startChecked = _unresolvedGoal = false; Failure = null;
            var count = checked(map.Width * map.Height);
            if (_state.Length != count)
            { _state = new byte[count]; _parent = new int[count]; _cost = new float[count]; _positions = new Vector3[count]; }
            else Array.Clear(_state);
            _cellSize = Vector2.Distance(XZ(map.GridToWorld(0, 0)), XZ(map.GridToWorld(1, 0)));
            if (!float.IsFinite(_cellSize) || _cellSize <= 0)
            { End(GridSearchStatus.Unavailable, "invalid-navigation-grid"); return; }
            var (sx, sy) = map.WorldToGrid(start);
            (sx, sy) = NearestFree(map, sx, sy);
            if (sx < 0)
            { End(GridSearchStatus.Unavailable, "start-outside-navigation-grid"); return; }
            var first = map.GridToWorld(sx, sy); first.Y = start.Y;
            if (!map.CanTraverse(start, first))
            { End(GridSearchStatus.Unavailable, "start-not-connected-to-grid"); return; }
            int index = sy * map.Width + sx;
            _positions[index] = first; _parent[index] = -1; _cost[index] = 0; _state[index] = 1;
            _open.Enqueue(index, Estimate(first));
            Status = GridSearchStatus.Running;
        }

        public GridSearchStatus Step(int maximumExpanded, double milliseconds, CancellationToken token)
        {
            if (Status != GridSearchStatus.Running) return Status;
            if (token.IsCancellationRequested) return End(GridSearchStatus.Cancelled, "cancelled");
            var timeSliced = milliseconds != double.PositiveInfinity;
            var stamp = timeSliced ? Stopwatch.GetTimestamp() : 0;
            if (!_startChecked)
            {
                _startChecked = true;
                var initial = _goal!(_start);
                if (initial == true) return End(GridSearchStatus.Found, null);
                _unresolvedGoal |= initial == null;
            }
            for (int n = 0; n < maximumExpanded && _open.Count != 0; ++n)
            {
                if (timeSliced && Stopwatch.GetElapsedTime(stamp).TotalMilliseconds >= milliseconds) return Status;
                if (token.IsCancellationRequested) return End(GridSearchStatus.Cancelled, "cancelled");
                if (!TryPop(out int current)) break;
                var goal = _goal!(_positions[current]);
                if (goal == true) { _endpoint = current; return End(GridSearchStatus.Found, null); }
                _unresolvedGoal |= goal == null;
                Expand(current);
            }
            if (_open.Count != 0) return Status;
            return _unresolvedGoal
                ? End(GridSearchStatus.Unavailable, "reachable-position-observation-unavailable")
                : End(GridSearchStatus.Exhausted, "no-reachable-goal");
        }

        /// <summary>Stream settled positions in A* order (path cost plus estimate).
        /// Candidates are valid until this search is reused. Their entire path is
        /// already settled, so a reader can follow it while the frontier advances.</summary>
        internal IEnumerable<Candidate> Reachable(INavigationGrid map, Vector3 start, Func<Vector3, float> estimate)
        {
            BeginTraversal(map, start, estimate);
            if (Status != GridSearchStatus.Running) yield break;
            while (TryPop(out int current))
            {
                yield return new Candidate(this, current);
                Expand(current);
            }
            End(GridSearchStatus.Exhausted, "no-more-reachable-cells");
        }

        internal readonly struct Candidate(Search search, int endpoint)
        {
            public Vector3 Position => search._positions[endpoint];
            public float Cost => search._cost[endpoint];

            // Pop the suffix in walking order, starting just past the returned
            // anchor. A null anchor means the entire path is needed.
            public Vector3? CopyPathSuffix(Stack<Vector3> path, Func<Vector3, bool> stopAt)
            {
                path.Clear();
                for (int i = endpoint; i >= 0; i = search._parent[i])
                {
                    var point = search._positions[i];
                    if (stopAt(point)) return point;
                    path.Push(point);
                }
                return null;
            }

            public void CopyPath(List<Vector3> path, Func<Vector3, Vector3> project) =>
                search.CopyPathTo(endpoint, path, null, project);
        }

        private bool TryPop(out int current)
        {
            while (_open.TryDequeue(out current, out _))
            {
                if (_state[current] == 2) continue;
                _state[current] = 2; ++Expanded;
                return true;
            }
            return false;
        }

        private void Expand(int current)
        {
            var map = _map!;
            var point = _positions[current];
            int x = current % map.Width, y = current / map.Width;
            foreach (var (dx, dy) in NavigationGrid.Directions)
            {
                if (!NavigationGrid.Connected(map, x, y, dx, dy)) continue;
                int next = (y + dy) * map.Width + x + dx;
                if (_state[next] == 2) continue;
                float cost = _cost[current] + (dx != 0 && dy != 0 ? 1.4142136f : 1f) * _cellSize;
                if (_state[next] != 0 && cost >= _cost[next]) continue;
                var position = map.GridToWorld(x + dx, y + dy); position.Y = point.Y;
                if (!map.CanTraverse(point, position)) continue;
                _cost[next] = cost; _parent[next] = current; _positions[next] = position; _state[next] = 1;
                _open.Enqueue(next, cost + Estimate(position));
            }
        }

        public void CopyPath(List<Vector3> path, List<Vector3>? rawPath = null)
        {
            if (Status == GridSearchStatus.Found) CopyPathTo(_endpoint, path, rawPath, null);
            else { path.Clear(); rawPath?.Clear(); }
        }

        private void CopyPathTo(int endpoint, List<Vector3> path, List<Vector3>? rawPath, Func<Vector3, Vector3>? project)
        {
            Vector3 Position(int i) => project == null ? _positions[i] : project(_positions[i]);
            path.Clear(); rawPath?.Clear();
            _chain.Clear();
            for (int i = endpoint; i >= 0; i = _parent[i]) _chain.Add(i);
            _chain.Reverse();
            path.Add(_start); rawPath?.Add(_start);
            var anchor = _start;
            for (int i = 0; i < _chain.Count; ++i)
            {
                var point = Position(_chain[i]);
                rawPath?.Add(point);
                if (i > 0 && !_map!.CanTraverse(anchor, point))
                { anchor = Position(_chain[i - 1]); path.Add(anchor); }
            }
            if (endpoint >= 0 && Vector3.DistanceSquared(path[^1], Position(endpoint)) > 1e-8f)
                path.Add(Position(endpoint));
        }

        private float Estimate(Vector3 point) => Math.Max(0, _estimate?.Invoke(point) ?? 0);
        private GridSearchStatus End(GridSearchStatus status, string? failure)
        { Status = status; Failure = failure; return status; }
        private static Vector2 XZ(Vector3 p) => new(p.X, p.Z);
    }

    public static (int x, int y) NearestFree(INavigationGrid map, int x, int y, int maxRadius = 40)
    {
        if (map.IsFree(x, y)) return (x, y);
        for (int r = 1; r <= maxRadius; ++r)
            for (int dy = -r; dy <= r; ++dy)
                for (int dx = -r; dx <= r; ++dx)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == r && map.IsFree(x + dx, y + dy))
                        return (x + dx, y + dy);
        return (-1, -1);
    }
}
