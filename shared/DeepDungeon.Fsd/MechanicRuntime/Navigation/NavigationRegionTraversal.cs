using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Candidate = MasterPlayer.MechanicRuntime.GridAStar.Search.Candidate;

namespace MasterPlayer.MechanicRuntime;

/// <summary>Filter reachable positions by an XZ disk. The disk constrains
/// endpoints only. A route can leave the disk and come back.</summary>
internal sealed class NavigationRegionTraversal(GridAStar.Search tree, INavigationGrid map,
    Vector3 start, Vector3 target, float approach, float radius)
{
    // A completed component belongs to this bitmap and door layout, not to
    // a target. It remains valid from any cell inside it.
    private sealed class Connectivity { public volatile BitArray? Cells; }
    private static readonly ConditionalWeakTable<INavigationBitmap, Connectivity> Components = new();

    private readonly ConcurrentQueue<Candidate> _ready = new();
    private readonly float _radiusSquared = radius * radius;
    private readonly Vector2 _center = new(target.X, target.Z);
    private IEnumerator<Candidate>? _positions;
    private volatile bool _cancelled, _initialized;
    private Task? _worker;
    private int _remaining;
    private bool _done;
    private BitArray? _cells;
    private Connectivity? _cache;
    public bool Busy => _worker is { IsCompleted: false };
    public int Expanded => _initialized ? tree.Expanded : 0;
    public double? WorkerMs { get; private set; }
    public bool ReusedComponent { get; private set; }
    public BitArray Cells => _cells ?? throw new InvalidOperationException("Region connectivity unavailable");
    public void Cancel() => _cancelled = true;

    public void Start(Func<Action, Task>? schedule)
    {
        // Live encounter geometry is advanced by the caller in TryRead.
        if (map is not INavigationBitmap bitmap) return;
        ArgumentNullException.ThrowIfNull(schedule);
        _worker = schedule(() => Run(bitmap));
    }

    private void Run(INavigationBitmap bitmap)
    {
        var stamp = Stopwatch.GetTimestamp();
        _cache = Components.GetOrCreateValue(bitmap);
        while (!_cancelled && !_done) Advance();
        WorkerMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
    }

    // Read completion before checking the queue so the last publication
    // cannot be missed. The caller never waits for the background worker.
    public bool TryRead(out Candidate candidate, out bool finished)
    {
        if (_worker == null && !_done) Advance();
        var complete = _worker?.IsCompleted ?? _done;
        if (complete) _worker?.GetAwaiter().GetResult();
        bool read = _ready.TryDequeue(out candidate);
        finished = complete && !read;
        return read;
    }

    private bool InBounds(Vector3 p) => Vector2.DistanceSquared(new(p.X, p.Z), _center) <= _radiusSquared;

    private int CountCandidates(BitArray component)
    {
        var extent = new Vector3(radius, 0, radius);
        var (left, top) = map.WorldToGrid(target - extent);
        var (right, bottom) = map.WorldToGrid(target + extent);
        int count = 0;
        for (int y = Math.Max(0, top - 1); y <= Math.Min(map.Height - 1, bottom + 1) && !_cancelled; ++y)
        for (int x = Math.Max(0, left - 1); x <= Math.Min(map.Width - 1, right + 1); ++x)
            if (component[y * map.Width + x] && InBounds(map.GridToWorld(x, y))) ++count;
        return count;
    }

    private void Advance()
    {
        _positions ??= tree.Reachable(map, start, p => Vector2.Distance(new(p.X, p.Z), _center) - approach).GetEnumerator();
        if (!_positions.MoveNext())
        {
            if (ReusedComponent && _remaining != 0)
                throw new InvalidOperationException("Cached reachable cells disagree with the bitmap traversal.");
            if (!ReusedComponent && _cache != null && tree.Status == GridSearchStatus.Exhausted)
                _cache.Cells = _cells;
            _done = true;
            return;
        }

        var candidate = _positions.Current;
        var (x, y) = map.WorldToGrid(candidate.Position);
        int cell = y * map.Width + x;
        if (!_initialized)
        {
            _initialized = true;
            if (_cache?.Cells is { } component && component[cell])
            {
                _cells = component;
                ReusedComponent = true;
                _remaining = CountCandidates(component);
                if (_remaining == 0) { _done = true; return; }
            }
            else _cells = new BitArray(checked(map.Width * map.Height));
        }
        if (!ReusedComponent) Cells[cell] = true;
        if (!InBounds(candidate.Position)) return;
        _ready.Enqueue(candidate);
        if (ReusedComponent && --_remaining == 0) _done = true;
    }
}
