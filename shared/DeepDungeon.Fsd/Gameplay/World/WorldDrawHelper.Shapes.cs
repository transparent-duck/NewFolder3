using System;
using System.Numerics;

namespace Gameplay.Dalamud.World;

// Half axes include orientation and scale. All edges use the same near-plane clipping as DrawWorldLine.
public static partial class WorldDrawHelper
{
    public static void DrawWorldEllipse(Vector3 center, Vector3 u, Vector3 v, uint color, int segments = 32, float thickness = 2f)
    {
        if (segments < 3) return;
        var previous = center + u;
        for (var i = 1; i < segments; ++i)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / segments);
            var point = center + u * cos + v * sin;
            DrawWorldLine(previous, point, color, thickness);
            previous = point;
        }
        DrawWorldLine(previous, center + u, color, thickness);
    }

    /// <summary>Sector on the XZ plane. Facing and full angle are radians, with zero facing +Z.</summary>
    public static void DrawWorldSector(Vector3 center, float radius, float facing, float angle, uint color, int segments = 32, float thickness = 2f)
    {
        if (segments < 1 || radius <= 0 || angle <= 0) return;
        if (angle >= MathF.Tau)
        {
            DrawWorldCircle(center, radius, color, Math.Max(3, segments), thickness);
            return;
        }

        var previous = center;
        for (int i = 0; i <= segments; ++i)
        {
            var (sin, cos) = MathF.SinCos(facing + angle * ((float)i / segments - 0.5f));
            var point = center + new Vector3(sin * radius, 0, cos * radius);
            DrawWorldLine(previous, point, color, thickness);
            previous = point;
        }
        DrawWorldLine(previous, center, color, thickness);
    }

    public static void DrawWorldPlane(Vector3 center, Vector3 u, Vector3 v, uint color, float thickness = 2f)
    {
        DrawWorldLine(center - u - v, center + u - v, color, thickness);
        DrawWorldLine(center + u - v, center + u + v, color, thickness);
        DrawWorldLine(center + u + v, center - u + v, color, thickness);
        DrawWorldLine(center - u + v, center - u - v, color, thickness);
    }

    public static void DrawWorldBox(Vector3 center, Vector3 x, Vector3 y, Vector3 z, uint color, float thickness = 2f)
    {
        DrawWorldPlane(center + y, x, z, color, thickness);
        DrawWorldPlane(center - y, x, z, color, thickness);
        for (int i = -1; i <= 1; i += 2)
        for (int j = -1; j <= 1; j += 2)
        {
            var edge = center + i * x + j * z;
            DrawWorldLine(edge - y, edge + y, color, thickness);
        }
    }

    public static void DrawWorldCylinder(Vector3 center, Vector3 x, Vector3 y, Vector3 z, uint color, float thickness = 2f)
    {
        DrawWorldEllipse(center + y, x, z, color, thickness: thickness);
        DrawWorldEllipse(center - y, x, z, color, thickness: thickness);
        foreach (var offset in (ReadOnlySpan<Vector3>)[x, -x, z, -z])
            DrawWorldLine(center + offset - y, center + offset + y, color, thickness);
    }

    public static void DrawWorldSphere(Vector3 center, float radius, uint color, float thickness = 2f)
    {
        var x = Vector3.UnitX * radius;
        var y = Vector3.UnitY * radius;
        var z = Vector3.UnitZ * radius;
        DrawWorldEllipse(center, x, y, color, thickness: thickness);
        DrawWorldEllipse(center, y, z, color, thickness: thickness);
        DrawWorldEllipse(center, z, x, color, thickness: thickness);
    }
}
