using System;
using System.Numerics;
using DeepDungeon.MechanicGeometry;
using DeepDungeon.Fsd.Core;

namespace MasterPlayer.MechanicRuntime;

public readonly record struct EncounterTransitionResult(
    bool GeometryValid, int Hits, float Exposure, bool StartsExposed, double ImpactMarginSquared = 0, double ImpactMarginShortfall = 0);

/// <summary>Shared arena and static-obstacle checks for search and prediction.</summary>
public static class EncounterGeometry
{
    public const float SegmentSpacing = .25f;
    public const float CollisionMargin = .35f;

    internal static bool HasStopClearance(in EncounterPlanningSnapshot snapshot, Vector3 position)
    {
        const float radius = NavigationRange.MovementTolerance;
        var world = new WPos(position.X, position.Z);
        var feet = new Vector2(position.X, position.Z);
        if (snapshot.PhysicalBossFloor is { } floor && !floor.CanTraverse(feet, feet)) return false;
        if (!ArenaHasClearance(snapshot, world, radius)) return false;

        foreach (var obstacle in snapshot.StaticObstacles)
            if (obstacle.Distance(world) < CollisionMargin + radius) return false;
        return true;
    }

    public static bool GeometryLegal(in EncounterPlanningSnapshot snapshot, Vector2 from, Vector2 to)
    {
        if (snapshot.PhysicalBossFloor is { } physicalFloor && !physicalFloor.CanTraverse(from, to)) return false;
        if (!ArenaSegmentLegal(snapshot, from, to)) return false;
        foreach (var obstacle in from == to ? Array.Empty<ShapeDistance>() : snapshot.TemporaryObstacles)
        {
            var samples = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to) / .25f));
            // Clearance is part of this barrier too, so its own margin cannot
            // strand a player who starts inside it. Once outside, no re-entry.
            var start = obstacle.Distance(new(from.X, from.Y));
            var floor = Math.Clamp(start, 0, EncounterHintPlanner.HintMargin);
            var escaped = start >= floor;
            for (var i = 1; i <= samples; ++i)
            {
                var p = Vector2.Lerp(from, to, (float)i / samples);
                var d = obstacle.Distance(new(p.X, p.Y));
                if (!float.IsFinite(d)) return false;
                var inside = d < floor;
                if (escaped && inside) return false;
                escaped |= !inside;
            }
        }
        return true;
    }

    internal static bool HasDisplacementClearance(EncounterPlanningSnapshot snapshot,
        Vector2 from, Vector2 to, float startRadius, float endRadius)
    {
        return IsClear(from, startRadius) && IsClear(to, endRadius) && ClearBetween(from, to, startRadius, endRadius);

        bool IsClear(Vector2 center, float radius)
        {
            var world = new WPos(center.X, center.Y);
            if (!ArenaHasClearance(snapshot, world, radius)) return false;
            foreach (var obstacle in snapshot.StaticObstacles)
                if (!(obstacle.Distance(world) >= CollisionMargin + radius)) return false;
            foreach (var obstacle in snapshot.TemporaryObstacles)
                if (!(obstacle.Distance(world) >= EncounterHintPlanner.HintMargin + radius)) return false;
            return snapshot.PhysicalBossFloor?.HasClearance(center, radius) != false;
        }

        // The disk at the midpoint encloses a whole tapered slice. A failed
        // coarse check can be subdivided without inflating the launch to the landing radius.
        bool ClearBetween(Vector2 start, Vector2 end, float firstRadius, float lastRadius)
        {
            var center = (start + end) * .5f;
            var length = Vector2.Distance(start, end);
            if (IsClear(center, lastRadius + length * .5f)) return true;
            var middleRadius = (firstRadius + lastRadius) * .5f;
            return length > SegmentSpacing && IsClear(center, middleRadius) &&
                ClearBetween(start, center, firstRadius, middleRadius) && ClearBetween(center, end, middleRadius, lastRadius);
        }
    }

    private static bool ArenaHasClearance(in EncounterPlanningSnapshot snapshot, WPos point, float radius)
    {
        if (snapshot.UsesDutyTerrain) return true;
        var offset = point - snapshot.ArenaCenter;
        return snapshot.Arena switch
        {
            ArenaBoundsCircle circle => offset.Length() + radius <= circle.Radius,
            ABRect rect => MathF.Abs(offset.Dot(rect.Orientation.OrthoL())) + radius <= rect.HalfWidth &&
                MathF.Abs(offset.Dot(rect.Orientation)) + radius <= rect.HalfHeight,
            ArenaBoundsCustom custom => custom.Polygon.PolygonCircleIntersection(offset, radius) == PolygonShapeRelation.Inside,
            _ => false
        };
    }

    internal static bool ArenaSegmentLegal(in EncounterPlanningSnapshot snap, Vector2 from, Vector2 to)
    {
        var edgeLen = (to - from).Length();
        var samples = Math.Max(1, (int)Math.Ceiling(edgeLen / SegmentSpacing));
        var initialOffset = new WPos(from.X, from.Y) - snap.ArenaCenter;
        var entered = snap.Arena.Contains(initialOffset);
        if (entered && edgeLen > 0 && snap.Arena is ArenaBoundsCustom custom)
        {
            var direction = new WDir(to.X - from.X, to.Y - from.Y) / edgeLen;
            if (custom.Polygon.PolygonCapsuleIntersection(initialOffset, direction, edgeLen, 0)
                != PolygonShapeRelation.Inside) return false;
            if (snap.StaticObstacles.Length == 0) return true;
        }
        var lastOutsideDistance = entered ? 0 : (initialOffset - snap.Arena.ClampToBounds(initialOffset)).Length();
        for (var s = 0; s <= samples; ++s)
        {
            var p = Vector2.Lerp(from, to, s / (float)samples);
            var wp = new WPos(p.X, p.Y);
            var offset = wp - snap.ArenaCenter;
            if (snap.Arena.Contains(offset)) entered = true;
            else
            {
                if (entered) return false;
                var distance = (offset - snap.Arena.ClampToBounds(offset)).Length();
                if (distance > lastOutsideDistance + .001f) return false;
                lastOutsideDistance = distance;
            }
            var st = snap.StaticObstacles ?? [];
            for (var k = 0; k < st.Length; ++k)
            {
                if (st[k].Distance(wp) < CollisionMargin)
                    return false;
            }
        }
        return true;
    }
}
