using Gameplay.Dalamud.World;
using System;
using System.Collections.Generic;
using System.Numerics;
using PreEcho.Geometry;
using Dalamud.Bindings.ImGui;
using PreEcho;

namespace Gameplay.Dalamud.Encounter;

public sealed partial class EncounterMechanicHost
{
    private const int CircleSegments = 128;
    private static readonly Vector2[] CircleDirections = BuildCircleDirections();
    private static Vector2[] BuildCircleDirections()
    {
        var result = new Vector2[CircleSegments];
        for (var i = 0; i < result.Length; ++i)
        {
            var angle = i * MathF.Tau / CircleSegments;
            result[i] = new(MathF.Sin(angle), MathF.Cos(angle));
        }
        return result;
    }

    private const uint Danger = 0xff5050ef, Goal = 0xff70d060;
    private Dictionary<(ShapeDistance Shape, uint Color), WPos[]> _contours = [], _spare = [];
    private EncounterPlanningSnapshot? _rendered;

    private void ClearContours()
    {
        _contours.Clear();
        _spare.Clear();
        _rendered = null;
    }

    // Only sample geometry on demand. Keep at most one publication of contours.
    private void PrepareContours(EncounterPlanningSnapshot snapshot)
    {
        if (ReferenceEquals(snapshot, _rendered)) return;
        if (!ReferenceEquals(snapshot.Arena, _rendered?.Arena) || snapshot.ArenaCenter != _rendered.ArenaCenter)
            ClearContours();
        _spare.Clear();
        foreach (var hazard in snapshot.Hazards) Include(hazard.Shape, Danger);
        foreach (var obstacle in snapshot.TemporaryObstacles) Include(obstacle, Danger);
        if (snapshot.PositionGoal is { } goal) Include(goal.Region, Goal);
        (_contours, _spare) = (_spare, _contours);
        _spare.Clear();
        _rendered = snapshot;

        void Include(ShapeDistance shape, uint color)
        {
            var key = (shape, color);
            if (_spare.ContainsKey(key)) return;
            if (!_contours.TryGetValue(key, out var points))
                points = shape is SDCircle ? [] : Contour(shape, snapshot.ArenaCenter,
                    snapshot.Arena.Radius * snapshot.Arena.ScaleFactor);
            _spare.Add(key, points);
        }
    }

    public void DrawOverlay()
    {
        if (_encounterSnapshot is not { } snapshot || Service.LocalPlayer is not { } player) return;
        PrepareContours(snapshot);
        var y = player.Position.Y + 0.15f;
        var draw = ImGui.GetBackgroundDrawList();
        foreach (var ((shape, color), points) in _contours)
        {
            if (shape is SDCircle circle)
                EmitCircle(draw, circle.Center, circle.Radius, y, color, true, 1f);
            else
                for (var i = 0; i + 1 < points.Length; i += 2)
                    EmitEdge(draw, ToV3(points[i], y), ToV3(points[i + 1], y), color, 1.5f);
        }
        foreach (var orbit in snapshot.MovingObstacles)
        {
            var center = orbit.LinearVelocity == default ? orbit.Position.ToVec2() : orbit.PositionAt(snapshot.CapturedAt);
            EmitCircle(draw, new(center.X, center.Y), orbit.Radius, y, Danger, false, 1f);
        }
        foreach (var chaser in snapshot.ChasingHazards)
            EmitCircle(draw, chaser.PreviousPosition, chaser.Radius, y, Danger, false, 1f);
        if (snapshot.Pursuit is { } pursuit)
            EmitCircle(draw, new(pursuit.Center.X, pursuit.Center.Y), pursuit.Radius, y, Danger, false, 1f);
    }

    private static void EmitCircle(ImDrawListPtr draw, WPos center, float radius, float y, uint color, bool fill, float thickness)
    {
        Span<Vector3> ring = stackalloc Vector3[CircleSegments];
        for (var i = 0; i < CircleSegments; ++i)
        {
            var direction = CircleDirections[i];
            ring[i] = new Vector3(center.X + radius * direction.X, y, center.Z + radius * direction.Y);
        }
        if (fill)
        {
            var c = ToV3(center, y);
            for (var i = 0; i < CircleSegments; ++i)
                FillTriangle(draw, c, ring[i], ring[(i + 1) % CircleSegments], WithAlpha(color, 0.35f));
        }
        for (var i = 0; i < CircleSegments; ++i)
            EmitEdge(draw, ring[i], ring[(i + 1) % CircleSegments], WithAlpha(color, 0.9f), thickness);
    }

    /// <summary>Stroke one ORIGINAL edge — clipped against the front
    /// half-space by the shared world-draw helper; a fully-behind
    /// segment emits nothing.</summary>
    private static void EmitEdge(ImDrawListPtr draw, Vector3 a, Vector3 b, uint color, float thickness)
    {
        if (WorldDrawHelper.TryClipWorldLineToScreen(
                Service.GameGui, a, b, out var sa, out var sb))
            draw.AddLine(sa, sb, color, thickness);
    }

    /// <summary>Clip a world-space triangle to the front half-space and
    /// fill the visible portion — the shared helper owns the crossing
    /// search, 3-argument projection and whole-triangle rejection.</summary>
    private static void FillTriangle(ImDrawListPtr draw, Vector3 a, Vector3 b, Vector3 c, uint color) =>
        WorldDrawHelper.DrawWorldTriangleFilled(
            draw, Service.GameGui, a, b, c, color);

    private static Vector3 ToV3(WPos p, float y) => new(p.X, y, p.Z);

    private static uint WithAlpha(uint color, float a)
    {
        var ab = (uint)(a * 255f) << 24;
        return (color & 0x00FFFFFFu) | ab;
    }

    // Interpolate boundary crossings on a triangular grid. Sampling identical
    // shared vertices once keeps both sides of each edge connected.
    private static WPos[] Contour(ShapeDistance shape, WPos center, float radius)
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
        return edges.ToArray();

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
