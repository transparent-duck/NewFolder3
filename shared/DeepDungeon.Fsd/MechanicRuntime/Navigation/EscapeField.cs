using System.Numerics;

namespace PreEcho;

/// <summary>Earliest credible impact at a location, before a real cast exists.</summary>
public readonly record struct PotentialImpact(Vector3 Center, float Radius, DateTime ReadyAt, float WarningSeconds);

/// <summary>Latest safe departure on a walkable raster. The exit may be shared
/// by several circles. Each cell constrains only the time spent inside it.</summary>
public sealed class EscapeField
{
    private readonly INavigationBitmap _map;
    private readonly int _left, _top, _width, _height;
    private readonly float[] _slack;
    private readonly int[] _exit;
    private readonly DateTime _built;
    public DateTime RefreshAt { get; }
    private readonly bool _cooling;
    private readonly DateTime _lastReady;
    private readonly float _warning = float.PositiveInfinity;

    public EscapeField(INavigationBitmap map, ReadOnlySpan<PotentialImpact> sources, DateTime now, float speed)
    {
        if (sources.IsEmpty) throw new ArgumentException("An escape field requires a source.", nameof(sources));
        if (!(speed > 0) || !float.IsFinite(speed)) throw new ArgumentOutOfRangeException(nameof(speed));
        _map = map;
        _built = now;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool ready = false;
        DateTime first = DateTime.MaxValue;
        var limits = new float[sources.Length];
        for (int k = 0; k < sources.Length; ++k)
        {
            var source = sources[k];
            limits[k] = source.WarningSeconds + Math.Max(0, (float)(source.ReadyAt - now).TotalSeconds);
            min = Vector3.Min(min, source.Center - new Vector3(source.Radius));
            max = Vector3.Max(max, source.Center + new Vector3(source.Radius));
            _warning = Math.Min(_warning, source.WarningSeconds);
            if (source.ReadyAt > _lastReady) _lastReady = source.ReadyAt;
            if (source.ReadyAt <= now) ready = true;
            else if (source.ReadyAt < first) first = source.ReadyAt;
        }
        // With all sources cooling the entire field ages at one second per
        // second. With all ready it is static. Mixed deadlines need resampling.
        _cooling = first != DateTime.MaxValue;
        RefreshAt = ready && _cooling ? now.AddMilliseconds(300) : first;
        var (x0, y0) = map.WorldToGrid(min);
        var (x1, y1) = map.WorldToGrid(max);
        _left = x0 - 2;
        _top = y0 - 2;
        _width = x1 - x0 + 5;
        _height = y1 - y0 + 5;
        int size = checked(_width * _height);
        _slack = new float[size];
        _exit = new int[size];
        var deadline = new float[size];
        Array.Fill(deadline, float.PositiveInfinity);
        var queue = new PriorityQueue<int, float>();
        float step = (map.GridToWorld(1, 0).X - map.GridToWorld(0, 0).X) / speed;

        for (int y = 0; y < _height; ++y)
        for (int x = 0; x < _width; ++x)
        {
            int i = y * _width + x;
            int gx = x + _left, gy = y + _top;
            if ((uint)gx >= map.Width || (uint)gy >= map.Height || !map.IsFree(gx, gy))
            {
                deadline[i] = float.NegativeInfinity;
                _slack[i] = float.PositiveInfinity;
                continue;
            }
            Vector3 point = map.GridToWorld(gx, gy);
            for (int k = 0; k < sources.Length; ++k)
            {
                ref readonly var source = ref sources[k];
                Vector3 d = point - source.Center;
                if (d.X * d.X + d.Z * d.Z <= source.Radius * source.Radius)
                    deadline[i] = Math.Min(deadline[i], limits[k]);
            }
            _slack[i] = float.IsPositiveInfinity(deadline[i]) ? float.PositiveInfinity : float.NegativeInfinity;
        }

        // Seed the inner boundary from every safe exit. Never cut blocked corners.
        for (int i = _width + 1; i < size - _width - 1; ++i)
        {
            if (!float.IsFinite(deadline[i])) continue;
            foreach (var (dx, dy) in NavigationGrid.Directions)
            {
                int n = i + dx + dy * _width;
                if (float.IsPositiveInfinity(deadline[n]) && Clear(i, dx, dy))
                    Relax(i, n, dx, dy);
            }
        }
        while (queue.TryDequeue(out int i, out float key))
        {
            if (-key != _slack[i]) continue;
            foreach (var (dx, dy) in NavigationGrid.Directions)
            {
                int n = i + dx + dy * _width;
                if (float.IsFinite(deadline[n]) && Clear(i, dx, dy))
                    Relax(n, i, dx, dy);
            }
        }

        bool Clear(int i, int dx, int dy) => dx == 0 || dy == 0 ||
            !float.IsNegativeInfinity(deadline[i + dx]) && !float.IsNegativeInfinity(deadline[i + dy * _width]);

        void Relax(int cell, int next, int dx, int dy)
        {
            float cost = dx == 0 || dy == 0 ? step : step * 1.41421356f;
            float latest = Math.Min(deadline[cell], _slack[next]) - cost;
            if (latest <= _slack[cell]) return;
            _slack[cell] = latest;
            _exit[cell] = float.IsPositiveInfinity(_slack[next]) ? next : _exit[next];
            queue.Enqueue(cell, -latest);
        }
    }

    private int Index(Vector3 p)
    {
        var (x, y) = _map.WorldToGrid(p);
        if (!_map.IsFree(x, y)) (x, y) = GridAStar.NearestFree(_map, x, y, 2);
        x -= _left;
        y -= _top;
        return (uint)x < _width && (uint)y < _height ? y * _width + x : -1;
    }

    public float Slack(Vector3 p, DateTime now)
    {
        int i = Index(p);
        return i < 0 ? float.PositiveInfinity :
            _slack[i] - (_cooling ? (float)(now - _built).TotalSeconds : 0);
    }

    private const float StandReserve = 1.25f;

    // Evaluate the whole footprint of an optional stop. The actual interaction
    // point can change with line of sight, approach direction and prior replies.
    public bool CanRemain(Vector3 center, float radius = 0)
    {
        if (_cooling) throw new InvalidOperationException("A stop requires an all-ready field.");
        if (radius <= 0) return Slack(center, _built) >= StandReserve;
        var (x0, y0) = _map.WorldToGrid(center - new Vector3(radius));
        var (x1, y1) = _map.WorldToGrid(center + new Vector3(radius));
        float half = (_map.GridToWorld(1, 0).X - _map.GridToWorld(0, 0).X) * .5f;
        for (int y = Math.Max(y0, _top); y <= Math.Min(y1, _top + _height - 1); ++y)
        for (int x = Math.Max(x0, _left); x <= Math.Min(x1, _left + _width - 1); ++x)
        {
            if (_slack[(y - _top) * _width + x - _left] >= StandReserve) continue;
            var offset = Vector3.Abs(_map.GridToWorld(x, y) - center);
            float dx = Math.Max(0, offset.X - half), dz = Math.Max(0, offset.Z - half);
            if (dx * dx + dz * dz <= radius * radius) return false;
        }
        return true;
    }

    // Do not interrupt an evacuation to exploit a brief remaining window.
    private float StableReserve(DateTime now) =>
        Math.Min(_warning, StandReserve + Math.Max(0, (float)(_lastReady - now).TotalSeconds));

    public Vector3? Retreat(Vector3 player, DateTime now, bool retreating)
    {
        float reserve = retreating ? StableReserve(now) : .8f;
        if (Slack(player, now) > reserve) return null;
        int i = _exit[Index(player)];
        if (i == 0) return null; // No connected refuge. Live hazards still need ordinary planning.
        return _map.GridToWorld(_left + i % _width, _top + i / _width) with { Y = player.Y };
    }

    // Look ahead along the actual steering segment. Keep a buffer between
    // waiting and retreating so an ordinary approach cannot cause oscillation.
    public bool AllowsStep(Vector3 player, Vector3 target, DateTime now, out Vector3 near)
    {
        var delta = (target - player) with { Y = 0 };
        float length = delta.Length();
        near = length > 1.5f ? player + delta * (1.5f / length) : target;
        float next = Slack(near, now);
        // Deeper travel may spend the quiet window if there is still
        // room for both the approach and a change of direction.
        return next >= Math.Min(2 * StandReserve, StableReserve(now)) || next > Slack(player, now);
    }
}
