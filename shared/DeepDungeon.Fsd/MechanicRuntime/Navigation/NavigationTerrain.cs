using System.Numerics;
using PreEcho.Geometry;

namespace PreEcho;

public interface INavigationGrid : INavigationTerrain
{
    INavigationGrid Topology => this;
    int Width { get; }
    int Height { get; }
    (int x, int y) WorldToGrid(Vector3 point);
    Vector3 GridToWorld(int x, int y);
    bool IsFree(int x, int y);
    // Additional stop clearance after the point occupancy check.
    bool HasStopClearance(Vector3 position);
}

/// <summary>Immutable, undirected XZ raster with increasing world X/Z axes.
/// Its topology and cell queries are safe on a worker for the life of the instance.</summary>
public interface INavigationBitmap : INavigationGrid { }

/// <summary>A spatial route already found on this terrain.</summary>
public sealed record NavigationPath(INavigationGrid Terrain, Vector3[] Points)
{
    internal SpatialJoin? Join(INavigationGrid grid, Vector3 player) =>
        new SpatialPolyline(Points).Join(grid, player, 0);
}

// Steering towards a vertex does not consume it. When rebuilding the path,
// retain the segment end only if we joined partway along that segment.
internal readonly record struct SpatialJoin(Vector3 Aim, int SegmentEnd, bool AtVertex)
{
    internal int Next => AtVertex ? SegmentEnd + 1 : SegmentEnd;
}

// Read the search result or its executable XZ route without copying either.
internal readonly struct SpatialPolyline
{
    private readonly Vector3[]? _path;
    private readonly EncounterRoutePoint[]? _route;
    internal SpatialPolyline(Vector3[] path) => _path = path;
    internal SpatialPolyline(EncounterRoutePoint[] route) => _route = route;
    private int Count => _path?.Length ?? _route!.Length;
    private Vector3 this[int index] => _path != null ? _path[index]
        : new(_route![index].Position.X, 0, _route[index].Position.Y);

    internal SpatialJoin? Join(INavigationGrid grid, Vector3 player, int first)
    {
        for (int i = Count - 1; i >= first; --i)
        {
            var end = this[i];
            if (grid.CanTraverse(player, end)) return new(end, i, true);
            if (i == 0) break;
            var start = this[i - 1];
            var leg = new Vector2(end.X - start.X, end.Z - start.Z);
            var along = Vector2.Dot(new(player.X - start.X, player.Z - start.Z), leg);
            if (along <= 0 || along >= leg.LengthSquared()) continue;
            var projected = Vector3.Lerp(start, end, along / leg.LengthSquared());
            if (!grid.CanTraverse(player, projected) || !grid.CanTraverse(projected, end)) continue;
            // Cut the corner where possible. Each accepted shortcut must
            // still connect both sides on the current grid.
            var entry = projected;
            var blocked = end;
            for (int probe = 0; probe < 4; ++probe)
            {
                var mid = (entry + blocked) * .5f;
                if (grid.CanTraverse(player, mid) && grid.CanTraverse(mid, end)) entry = mid;
                else blocked = mid;
            }
            return new(entry, i, false);
        }
        return null;
    }
}

public static class NavigationGrid
{
    public static readonly (int X, int Z)[] Directions =
        [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, 1), (-1, -1), (1, -1)];
    public static bool Connected(INavigationGrid map, int x, int y, int dx, int dy) =>
        map.IsFree(x + dx, y + dy) && (dx == 0 || dy == 0 || map.IsFree(x + dx, y) && map.IsFree(x, y + dy));

    internal static bool CanOccupy(INavigationGrid grid, Vector3 position)
    {
        var (x, y) = grid.WorldToGrid(position);
        return grid.IsFree(x, y) && grid.CanStand(position);
    }

    internal static bool CanStopAt(INavigationGrid grid, Vector3 position) =>
        CanOccupy(grid, position) && grid.HasStopClearance(position);

    /// <summary>Nearest cell centre with room to stop by world XZ distance. This is a point
    /// lookup, not a path query: the starting cell and connecting segment may be blocked.</summary>
    internal static Vector3? NearestStopXZ(INavigationGrid map, Vector3 point, System.Threading.CancellationToken token,
        Func<Vector2, Vector2, bool>? recoverySegment = null)
    {
        if (map.Width <= 0 || map.Height <= 0) return null;
        var (sx, sy) = map.WorldToGrid(point);
        sx = Math.Clamp(sx, 0, map.Width - 1); sy = Math.Clamp(sy, 0, map.Height - 1);
        var centre = map.GridToWorld(sx, sy);
        var stepX = Math.Abs(map.GridToWorld(1, 0).X - map.GridToWorld(0, 0).X);
        var stepZ = Math.Abs(map.GridToWorld(0, 1).Z - map.GridToWorld(0, 0).Z);
        var offsetX = Math.Abs(point.X - centre.X); var offsetZ = Math.Abs(point.Z - centre.Z);
        Vector3? best = null;
        var bestDistance = float.PositiveInfinity;
        void Check(int x, int y)
        {
            if (!map.IsFree(x, y)) return;
            var p = map.GridToWorld(x, y);
            var dx = p.X - point.X; var dz = p.Z - point.Z;
            var distance = dx * dx + dz * dz;
            if (distance < bestDistance && CanStopAt(map, p) &&
                (recoverySegment == null || recoverySegment(new(point.X, point.Z), new(p.X, p.Z))))
            { bestDistance = distance; best = p; }
        }
        Check(sx, sy);
        var maximum = Math.Max(Math.Max(sx, map.Width - 1 - sx), Math.Max(sy, map.Height - 1 - sy));
        for (var radius = 0; radius <= maximum; ++radius)
        {
            token.ThrowIfCancellationRequested();
            if (radius > 0)
            {
                var left = Math.Max(0, sx - radius); var right = Math.Min(map.Width - 1, sx + radius);
                if (sy - radius >= 0) for (var x = left; x <= right; ++x) Check(x, sy - radius);
                if (sy + radius < map.Height) for (var x = left; x <= right; ++x) Check(x, sy + radius);
                for (var y = Math.Max(0, sy - radius + 1); y <= Math.Min(map.Height - 1, sy + radius - 1); ++y)
                {
                    if (sx - radius >= 0) Check(sx - radius, y);
                    if (sx + radius < map.Width) Check(sx + radius, y);
                }
            }
            // All unvisited centres lie beyond this distance on at least one
            // grid axis. Finish only when none can beat the best Euclidean distance.
            var lowerBound = Math.Min((radius + 1) * stepX - offsetX, (radius + 1) * stepZ - offsetZ);
            if (best != null && lowerBound >= 0 && bestDistance <= lowerBound * lowerBound) break;
        }
        return best;
    }
}

/// <summary>Local planning lattice backed by the duty's physical cells.</summary>
internal sealed class LocalNavigationGrid : INavigationGrid
{
    private readonly INavigationGrid _map;
    private readonly Vector2 _min, _max;
    private readonly int _left, _top;
    public int Width { get; }
    public int Height { get; }

    public static LocalNavigationGrid For(INavigationGrid map, EncounterPlanningSnapshot scene,
        Vector2 position, DateTime now, LocalNavigationGrid? previous)
    {
        var center = scene.ArenaCenter.ToVec2();
        var extent = new Vector2(scene.Arena.Radius);
        var min = center - extent;
        var max = center + extent;
        // The local crop is a performance bound, not a wall. A large circle
        // can cover every stop in it. Include the rim on every side so a
        // corridor can lead out even when the nearest exit is behind a wall.
        foreach (var h in scene.Hazards)
        {
            if (h.Kind != EncounterHazardKind.Impact || h.Activation < now ||
                h.Shape is not SDCircle circle || circle.Radius < scene.Arena.Radius ||
                EncounterHazardRules.Clearance(h, position) >= NavigationRange.MovementTolerance) continue;
            var edge = new Vector2(circle.Radius + h.ClearanceMargin +
                EncounterHazardRules.PreferredImpactClearance + NavigationRange.MovementTolerance);
            min = Vector2.Min(min, circle.Center.ToVec2() - edge);
            max = Vector2.Max(max, circle.Center.ToVec2() + edge);
        }
        return previous != null && ReferenceEquals(map, previous._map) && min == previous._min && max == previous._max
            ? previous : new(map, min, max);
    }

    private LocalNavigationGrid(INavigationGrid map, Vector2 min, Vector2 max)
    {
        _map = map;
        _min = min;
        _max = max;
        var (x0, z0) = map.WorldToGrid(new(min.X, 0, min.Y));
        var (x1, z1) = map.WorldToGrid(new(max.X, 0, max.Y));
        _left = Math.Max(0, Math.Min(x0, x1));
        _top = Math.Max(0, Math.Min(z0, z1));
        Width = Math.Max(0, Math.Min(map.Width - 1, Math.Max(x0, x1)) - _left + 1);
        Height = Math.Max(0, Math.Min(map.Height - 1, Math.Max(z0, z1)) - _top + 1);
    }

    public (int x, int y) WorldToGrid(Vector3 point)
    {
        var (x, y) = _map.WorldToGrid(point);
        return (x - _left, y - _top);
    }
    public Vector3 GridToWorld(int x, int y) => _map.GridToWorld(x + _left, y + _top);
    public bool IsFree(int x, int y) =>
        (uint)x < Width && (uint)y < Height && _map.IsFree(x + _left, y + _top);
    public bool CanStand(Vector3 position) => _map.CanStand(position);
    public bool HasStopClearance(Vector3 position) => _map.HasStopClearance(position);
    public bool CanTraverse(Vector3 from, Vector3 to) => _map.CanTraverse(from, to);
}

internal sealed class EncounterTerrain(EncounterPlanningSnapshot snapshot) : INavigationTerrain
{
    public bool CanStand(Vector3 position) => snapshot.Arena.Contains(new PreEcho.Geometry.WPos(position.X, position.Z) - snapshot.ArenaCenter)
        && CanTraverse(position, position);
    public bool CanTraverse(Vector3 from, Vector3 to) =>
        EncounterGeometry.GeometryLegal(snapshot, new(from.X, from.Z), new(to.X, to.Z));
}

/// <summary>Cached static arena topology. Dynamic obstacles are queried against the current observation.</summary>
internal sealed class EncounterTerrainGrid : INavigationGrid
{
    private readonly EncounterPlanningSnapshot _topology;
    public int Width { get; }
    public int Height => Width;
    public float Resolution { get; }
    public float OriginX { get; }
    public float OriginZ { get; }
    public Vector2[] Positions { get; }
    public bool[] Walkable { get; }
    public byte[] Edges { get; }
    public bool Matches(EncounterPlanningSnapshot other) =>
        ReferenceEquals(_topology.Arena, other.Arena) && _topology.ArenaCenter == other.ArenaCenter &&
        ReferenceEquals(_topology.PhysicalBossFloor, other.PhysicalBossFloor);
    public EncounterTerrainGrid(EncounterPlanningSnapshot snapshot, System.Threading.CancellationToken token)
    {
        _topology = snapshot with { StaticObstacles = [], TemporaryObstacles = [], Hints = null };
        Resolution = MathF.Max(.5f, 2 * snapshot.Arena.Radius / 256);
        Width = (int)MathF.Ceiling(2 * snapshot.Arena.Radius / Resolution) + 3;
        OriginX = snapshot.ArenaCenter.X - (Width - 1) * Resolution * .5f;
        OriginZ = snapshot.ArenaCenter.Z - (Width - 1) * Resolution * .5f;
        var count = Width * Height;
        Positions = new Vector2[count + 1]; Walkable = new bool[count + 1]; Edges = new byte[count];
        for (var i = 0; i < count; ++i)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var p = Positions[i] = new(OriginX + i % Width * Resolution, OriginZ + i / Width * Resolution);
            Walkable[i] = snapshot.Arena.Contains(new PreEcho.Geometry.WPos(p.X, p.Y) - snapshot.ArenaCenter)
                && EncounterGeometry.GeometryLegal(_topology, p, p);
        }
        for (var i = 0; i < count; ++i)
        {
            if (!Walkable[i]) continue;
            for (var d = 0; d < NavigationGrid.Directions.Length; ++d)
            {
                var (dx, dz) = NavigationGrid.Directions[d];
                var x = i % Width; var z = i / Width;
                if (NavigationGrid.Connected(this, x, z, dx, dz)
                    && CanTraverse(GridToWorld(x, z), GridToWorld(x + dx, z + dz)))
                    Edges[i] |= (byte)(1 << d);
            }
        }
    }
    public (int x, int y) WorldToGrid(Vector3 point) =>
        ((int)MathF.Round((point.X - OriginX) / Resolution), (int)MathF.Round((point.Z - OriginZ) / Resolution));
    public Vector3 GridToWorld(int x, int y) => new(OriginX + x * Resolution, 0, OriginZ + y * Resolution);
    public bool IsFree(int x, int y) => (uint)x < Width && (uint)y < Height && Walkable[y * Width + x];
    public bool CanStand(Vector3 position) => _topology.Arena.Contains(new PreEcho.Geometry.WPos(position.X, position.Z) - _topology.ArenaCenter)
        && CanTraverse(position, position);
    public bool CanTraverse(Vector3 from, Vector3 to) =>
        EncounterGeometry.GeometryLegal(_topology, new(from.X, from.Z), new(to.X, to.Z));
    public bool HasStopClearance(Vector3 position) => EncounterGeometry.HasStopClearance(_topology, position);
}
