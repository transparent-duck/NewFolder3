using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

// Complex regions use the same signed distance as planning, including holes.
// Cache contours while their shape and arena are unchanged.
public sealed class EncounterDrawing
{
    private const uint Danger = 0xff5050ef, Goal = 0xff70d060;
    private Dictionary<(ShapeDistance Shape, uint Color), MechanicDrawCommand> _previous = [], _current = [];
    private ArenaBounds? _arena;
    private WPos _center;

    public void Clear()
    {
        _previous.Clear();
        _current.Clear();
        _arena = null;
    }

    public IReadOnlyList<MechanicDrawCommand> Capture(EncounterPlanningSnapshot? snapshot)
    {
        if (snapshot == null) { Clear(); return []; }
        if (!ReferenceEquals(_arena, snapshot.Arena) || _center != snapshot.ArenaCenter)
        {
            Clear();
            _arena = snapshot.Arena;
            _center = snapshot.ArenaCenter;
        }
        var result = new List<MechanicDrawCommand>();
        foreach (var h in snapshot.Hazards) Add(h.Shape, Danger);
        foreach (var obstacle in snapshot.TemporaryObstacles) Add(obstacle, Danger);
        if (snapshot.PositionGoal is { } goal) Add(goal.Region, Goal);
        foreach (var orbit in snapshot.MovingObstacles)
        {
            var center = orbit.LinearVelocity == default ? orbit.Position.ToVec2()
                : EncounterOrbit.Center(orbit, snapshot.CapturedAt, 0);
            result.Add(new MechanicDrawZoneCircle(new(center.X, center.Y), orbit.Radius, Danger, true));
        }
        foreach (var chaser in snapshot.ChasingHazards)
            result.Add(new MechanicDrawZoneCircle(chaser.PreviousPosition, chaser.Radius, Danger, true));
        if (snapshot.Pursuit is { } pursuit)
            result.Add(new MechanicDrawZoneCircle(new(pursuit.Center.X, pursuit.Center.Y), pursuit.Radius, Danger, true));
        (_previous, _current) = (_current, _previous);
        _current.Clear();
        return result;

        void Add(ShapeDistance shape, uint color)
        {
            var key = (shape, color);
            if (_current.ContainsKey(key)) return;
            if (!_previous.TryGetValue(key, out var cmd))
                cmd = shape is SDCircle circle ? new MechanicDrawZoneCircle(circle.Center, circle.Radius, color)
                    : Contour(shape, color, _center, snapshot.Arena.Radius * snapshot.Arena.ScaleFactor);
            _current.Add(key, cmd);
            result.Add(cmd);
        }
    }

    // Interpolate boundary crossings on a triangular grid. Sampling identical
    // shared vertices once keeps both sides of each edge connected.
    private static MechanicDrawSegments Contour(ShapeDistance shape, uint color, WPos center, float radius)
    {
        var cells = Math.Clamp((int)MathF.Ceiling(2 * radius), 1, 128);
        var size = 2 * radius / cells;
        var edges = new List<WPos>();
        Span<float> first = stackalloc float[cells + 1], second = stackalloc float[cells + 1];
        WPos Point(int x, int z) => center + new WDir(x * size - radius, z * size - radius);
        for (int z = 0; z <= cells; ++z)
        {
            for (int x = 0; x <= cells; ++x) second[x] = shape.Distance(Point(x, z));
            if (z > 0)
                for (int x = 0; x < cells; ++x)
                {
                    var a = Point(x, z - 1); var b = Point(x + 1, z - 1);
                    var c = Point(x + 1, z); var d = Point(x, z);
                    Triangle(a, first[x], b, first[x + 1], c, second[x + 1]);
                    Triangle(c, second[x + 1], d, second[x], a, first[x]);
                }
            var swap = first; first = second; second = swap;
        }
        return new([.. edges], color);

        void Triangle(WPos a, float da, WPos b, float db, WPos c, float dc)
        {
            if ((da < 0) == (db < 0) && (da < 0) == (dc < 0)) return;
            Edge(a, da, b, db); Edge(b, db, c, dc); Edge(c, dc, a, da);
        }

        void Edge(WPos a, float da, WPos b, float db)
        {
            if ((da < 0) != (db < 0)) edges.Add(a + (b - a) * (da / (da - db)));
        }
    }
}

public sealed record MechanicDrawSegments(WPos[] Points, uint Color) : MechanicDrawCommand(Color);
