namespace DeepDungeon.MechanicGeometry;

[SkipLocalsInit]
public abstract class AOEShape(bool invertForbiddenZone)
{
    public bool InvertForbiddenZone = invertForbiddenZone;

    public abstract bool Check(WPos position, WPos origin, Angle rotation);
    public abstract ShapeDistance Distance(WPos origin, Angle rotation);
    public abstract ShapeDistance InvertedDistance(WPos origin, Angle rotation);



}

[SkipLocalsInit]
public sealed class AOEShapeCone(float radius, Angle halfAngle, Angle directionOffset = default, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float Radius = radius;
    public readonly Angle HalfAngle = halfAngle;
    public readonly Angle DirectionOffset = directionOffset;

    public override string ToString() => $"Cone: r={Radius:f3}, angle={HalfAngle * 2f}, off={DirectionOffset}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation) => position.InCircleCone(origin, Radius, rotation + DirectionOffset, HalfAngle);
    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDCone(origin, Radius, rotation + DirectionOffset, HalfAngle)
            : new SDInvertedCone(origin, Radius, rotation + DirectionOffset, HalfAngle);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedCone(origin, Radius, rotation + DirectionOffset, HalfAngle);


    private static bool IsBlockedByCone(in WPos actorPos, double angle, float knockbackDist, in WPos apex, in WDir axis, float radius, Angle halfAngle)
    {
        var (sd, cd) = Math.SinCos(angle);
        var kbDir = new WDir((float)sd, (float)cd);
        var finalPos = actorPos + kbDir * knockbackDist;
        return IsInsideCone(finalPos, apex, axis, radius, halfAngle);
    }

    private static bool IsInsideCone(in WPos p, in WPos apex, in WDir axis, float radius, Angle halfAngle)
    {
        var v = p - apex;
        var d2 = v.LengthSq();

        if (d2 > radius * radius + 1e-4f)
        {
            return false;
        }

        if (d2 <= 1e-7f)
        {
            return true;
        }

        var d = MathF.Sqrt(d2);
        return v.Dot(axis) >= d * halfAngle.Cos();
    }

    private static void AddCircleCircleCriticalAngles(in WPos actorPos, in WPos apex, float knockbackDist, float radius, List<double> crit)
    {
        var dx = actorPos.X - apex.X;
        var dz = actorPos.Z - apex.Z;
        var d2 = dx * dx + dz * dz;
        var d = MathF.Sqrt(d2);

        if (d <= 1e-6f)
        {
            return;
        }

        var c = (d2 + knockbackDist * knockbackDist - radius * radius) / (2f * d * knockbackDist);
        if (c is < -1f or > 1f)
        {
            return;
        }

        var delta = MathF.Acos(Math.Clamp(c, -1f, 1f));
        var phi = MathF.Atan2(dx, dz);

        AddCriticalAngle(crit, phi - delta);
        AddCriticalAngle(crit, phi + delta);
    }

    private static void AddRayCircleCriticalAngles(in WPos actorPos, in WPos origin, in WDir boundaryDir, float knockbackDist, List<double> crit)
    {
        var mx = origin.X - actorPos.X;
        var mz = origin.Z - actorPos.Z;

        var bx = boundaryDir.X;
        var bz = boundaryDir.Z;

        var mb = mx * bx + mz * bz;
        var c = mx * mx + mz * mz - knockbackDist * knockbackDist;
        var disc = mb * mb - c;

        if (disc < 0f)
        {
            disc = 0f;
        }

        var s = MathF.Sqrt(disc);

        AddRayIntersection(-mb - s, origin, actorPos);
        AddRayIntersection(-mb + s, origin, actorPos);

        void AddRayIntersection(float t, WPos origin, WPos actorPos)
        {
            if (t < -1e-6f)
            {
                return;
            }

            if (t < 0f)
            {
                t = 0f;
            }

            var px = origin.X + t * bx;
            var pz = origin.Z + t * bz;
            var a = Math.Atan2(px - actorPos.X, pz - actorPos.Z);
            AddCriticalAngle(crit, a);
        }
    }

    private static void AddCriticalAngle(List<double> crit, double a)
    {
        crit.Add(PolygonBoundaryIndex2D.NormalizeAngle(a));
    }

    private static void SortUniqueAngles(List<double> angles)
    {
        angles.Sort();

        var w = 0;
        var count = angles.Count;
        for (var i = 0; i < count; ++i)
        {
            if (w == 0 || PolygonBoundaryIndex2D.AngleDiffCCW(angles[w - 1], angles[i]) > 1e-7)
            {
                angles[w++] = angles[i];
            }
        }

        if (w < count)
        {
            angles.RemoveRange(w, count - w);
        }
    }

    private static void MergeAngleIntervals(List<(double start, double end)> intervals)
    {
        var count = intervals.Count;
        if (count <= 1)
        {
            return;
        }

        intervals.Sort(static (x, y) => x.start.CompareTo(y.start));

        var merged = new List<(double start, double end)>(count);
        var cur = intervals[0];

        for (var i = 1; i < count; ++i)
        {
            var next = intervals[i];

            if (next.start <= cur.end + 1e-7)
            {
                if (next.end > cur.end)
                {
                    cur.end = next.end;
                }
            }
            else
            {
                merged.Add(cur);
                cur = next;
            }
        }

        merged.Add(cur);

        if (merged.Count >= 2 && merged[0].start <= 1e-7 && merged[^1].end >= Math.Tau - 1e-7)
        {
            var first = merged[0];
            var last = merged[^1];

            merged[0] = (last.start, first.end + Math.Tau);
            merged.RemoveAt(merged.Count - 1);
        }

        intervals.Clear();
        intervals.AddRange(merged);
    }
}

[SkipLocalsInit]
public sealed class AOEShapeCircle(float radius, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float Radius = radius;

    public override string ToString() => $"Circle: r={Radius:f3}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation = default) => position.InCircle(origin, Radius);
    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDCircle(origin, Radius)
            : new SDInvertedCircle(origin, Radius);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedCircle(origin, Radius);
}

[SkipLocalsInit]
public sealed class AOEShapeDonut(float innerRadius, float outerRadius, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float InnerRadius = innerRadius;
    public readonly float OuterRadius = outerRadius;

    public override string ToString() => $"Donut: r={InnerRadius:f3}-{OuterRadius:f3}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation = default) => position.InDonut(origin, InnerRadius, OuterRadius);

    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDDonut(origin, InnerRadius, OuterRadius)
            : new SDInvertedDonut(origin, InnerRadius, OuterRadius);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedDonut(origin, InnerRadius, OuterRadius);
}

[SkipLocalsInit]
public sealed class AOEShapeDonutSector(float innerRadius, float outerRadius, Angle halfAngle, Angle directionOffset = default, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float InnerRadius = innerRadius;
    public readonly float OuterRadius = outerRadius;
    public readonly Angle HalfAngle = halfAngle;
    public readonly Angle DirectionOffset = directionOffset;

    public override string ToString() => $"Donut sector: r={InnerRadius:f3}-{OuterRadius:f3}, angle={HalfAngle * 2f}, off={DirectionOffset}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation) => position.InDonutCone(origin, InnerRadius, OuterRadius, rotation + DirectionOffset, HalfAngle);
    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDDonutSector(origin, InnerRadius, OuterRadius, rotation + DirectionOffset, HalfAngle)
            : new SDInvertedDonutSector(origin, InnerRadius, OuterRadius, rotation + DirectionOffset, HalfAngle);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedDonutSector(origin, InnerRadius, OuterRadius, rotation + DirectionOffset, HalfAngle);
}

[SkipLocalsInit]
public sealed class AOEShapeRect(float lengthFront, float halfWidth, float lengthBack = default, Angle directionOffset = default, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float LengthFront = lengthFront;
    public readonly float HalfWidth = halfWidth;
    public readonly float LengthBack = lengthBack;
    public readonly Angle DirectionOffset = directionOffset;

    public override string ToString() => $"Rect: l={LengthFront:f3}+{LengthBack:f3}, w={HalfWidth * 2f}, off={DirectionOffset}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation) => position.InRect(origin, rotation, LengthFront, LengthBack, HalfWidth);
    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDRect(origin, rotation + DirectionOffset, LengthFront, LengthBack, HalfWidth)
            : new SDInvertedRect(origin, rotation + DirectionOffset, LengthFront, LengthBack, HalfWidth);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedRect(origin, rotation + DirectionOffset, LengthFront, LengthBack, HalfWidth);

}

[SkipLocalsInit]
public sealed class AOEShapeCross(float length, float halfWidth, Angle directionOffset = default, bool invertForbiddenZone = false) : AOEShape(invertForbiddenZone)
{
    public readonly float Length = length;
    public readonly float HalfWidth = halfWidth;
    public readonly Angle DirectionOffset = directionOffset;

    public override string ToString() => $"Cross: l={Length:f3}, w={HalfWidth * 2f}, off={DirectionOffset}, ifz={InvertForbiddenZone}";
    public override bool Check(WPos position, WPos origin, Angle rotation) => position.InCross(origin, rotation + DirectionOffset, Length, HalfWidth);

    private WPos[] ContourPoints(WPos origin, Angle rotation, float offset = default)
    {
        var dx = (rotation + DirectionOffset).ToDirection();
        var dy = dx.OrthoL();

        var lengthOffset = Length + offset;
        var halfWidthOffset = HalfWidth + offset;

        var dxLength = dx * lengthOffset;
        var dxWidth = dx * halfWidthOffset;
        var dyLength = dy * lengthOffset;
        var dyWidth = dy * halfWidthOffset;

        return
        [
            origin + dxLength - dyWidth,
            origin + dxWidth - dyWidth,
            origin + dxWidth - dyLength,
            origin - dxWidth - dyLength,
            origin - dxWidth - dyWidth,
            origin - dxLength - dyWidth,
            origin - dxLength + dyWidth,
            origin - dxWidth + dyWidth,
            origin - dxWidth + dyLength,
            origin + dxWidth + dyLength,
            origin + dxWidth + dyWidth,
            origin + dxLength + dyWidth
        ];
    }

    public override ShapeDistance Distance(WPos origin, Angle rotation) => !InvertForbiddenZone
            ? new SDCross(origin, rotation + DirectionOffset, Length, HalfWidth)
            : new SDInvertedCross(origin, rotation + DirectionOffset, Length, HalfWidth);
    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation) => new SDInvertedCross(origin, rotation + DirectionOffset, Length, HalfWidth);
}




public enum OperandType
{
    Union,
    Xor,
    Intersection,
    Difference
}

// shapes1 for unions, shapes 2 for shapes for XOR/intersection with shapes1, differences for shapes that get subtracted after previous operations
// always create a new instance of AOEShapeCustom if something other than the invertforbiddenzone changes
// if the origin of the AOE can change, edit the origin default value to prevent cache issues
[SkipLocalsInit]
public sealed class AOEShapeCustom : AOEShape
{
    private readonly IReadOnlyList<Shape> Shapes1;
    private readonly IReadOnlyList<Shape> DifferenceShapes;
    private readonly IReadOnlyList<Shape> Shapes2;
    private readonly int hashkey;
    private RelSimplifiedComplexPolygon? Polygon;
    private SDPolygonWithHolesBase shapeDistance;
    private bool isShapeDistanceInitialized;
    private readonly OperandType Operand;
    private readonly WPos Origin;

    public AOEShapeCustom(IReadOnlyList<Shape> shapes1, IReadOnlyList<Shape>? differenceShapes = null, IReadOnlyList<Shape>? shapes2 = null, OperandType operand = OperandType.Union, WPos origin = default, bool invertForbiddenZone = false) : base(invertForbiddenZone)
    {
        Shapes1 = shapes1;
        DifferenceShapes = differenceShapes ?? [];
        Shapes2 = shapes2 ?? [];
        Origin = origin;
        Operand = operand;
        hashkey = CreateCacheKey(Shapes1, Shapes2, DifferenceShapes, Operand, Origin);
    }

    private static readonly Dictionary<int, RelSimplifiedComplexPolygon> cache = [];
    private static readonly LinkedList<int> cacheOrder = [];

    private void AddToCache(RelSimplifiedComplexPolygon value)
    {
        if (cache.Count >= 50)
        {
            var lruKey = cacheOrder.Last?.Value;
            if (lruKey != null)
            {
                cache.Remove(lruKey.Value);
                cacheOrder.RemoveLast();
            }
        }
        cache[hashkey] = value;
        cacheOrder.Remove(hashkey);
        cacheOrder.AddFirst(hashkey);
    }

    public override string ToString() => $"Custom AOE shape: hashkey={hashkey}, ifz={InvertForbiddenZone}";

    public RelSimplifiedComplexPolygon GetCombinedPolygon(WPos origin)
    {
        if (cache.TryGetValue(hashkey, out var cachedResult))
        {
            cacheOrder.Remove(hashkey);
            cacheOrder.AddFirst(hashkey);
            return Polygon = cachedResult;
        }

        var shapes1 = CreateOperandFromShapes(Shapes1, origin);

        var clipper = new PolygonClipper();
        if (Shapes2 == null)
        {
            if (DifferenceShapes != null)
            {
                Polygon = clipper.Difference(shapes1, CreateOperandFromShapes(DifferenceShapes, origin));
                AddToCache(Polygon);
                return Polygon;
            }
            else
            {
                Polygon = clipper.Simplify(shapes1);
                AddToCache(Polygon);
                return Polygon;
            }
        }
        else
        {
            Polygon = clipper.Simplify(shapes1);
            if (Operand is OperandType.Intersection or OperandType.Xor)
            {
                var count = Shapes2.Count;
                for (var i = 0; i < count; ++i)
                {
                    var shape = Shapes2[i];
                    var singleShapeOperand = CreateOperandFromShape(shape, origin);
                    var operand = new PolygonClipper.Operand(Polygon);
                    switch (Operand)
                    {
                        case OperandType.Intersection:
                            Polygon = clipper.Intersect(operand, singleShapeOperand);
                            break;
                        case OperandType.Xor:
                            Polygon = clipper.Xor(operand, singleShapeOperand);
                            break;
                    }
                }
            }
            Polygon = DifferenceShapes != null ? clipper.Difference(new PolygonClipper.Operand(Polygon), CreateOperandFromShapes(DifferenceShapes, origin)) : Polygon;
            if (Operand == OperandType.Union)
            {
                Polygon = clipper.Union(CreateOperandFromShapes(Shapes2, origin), new PolygonClipper.Operand(Polygon));
            }
            AddToCache(Polygon);
            return Polygon;
        }
    }

    private static PolygonClipper.Operand CreateOperandFromShape(Shape shape, WPos origin)
    {
        var operand = new PolygonClipper.Operand();
        operand.AddPolygon(shape.ToPolygon(origin));
        return operand;
    }

    private static PolygonClipper.Operand CreateOperandFromShapes(IReadOnlyList<Shape>? shapes, WPos origin)
    {
        var operand = new PolygonClipper.Operand();
        if (shapes != null)
        {
            var count = shapes.Count;
            for (var i = 0; i < count; ++i)
            {
                operand.AddPolygon(shapes[i].ToPolygon(origin));
            }
        }
        return operand;
    }

    public override bool Check(WPos position, WPos origin, Angle rotation) => (Polygon ?? GetCombinedPolygon(origin)).Contains(position - origin);

    private static int CreateCacheKey(IReadOnlyList<Shape> shapes1, IReadOnlyList<Shape> shapes2, IReadOnlyList<Shape> differenceShapes, OperandType operand, WPos origin)
    {
        var hashCode = new HashCode();
        var count1 = shapes1.Count;
        var count2 = shapes2.Count;
        var count3 = differenceShapes.Count;
        for (var i = 0; i < count1; ++i)
        {
            hashCode.Add(shapes1[i].GetHashCode());
        }
        for (var i = 0; i < count2; ++i)
        {
            hashCode.Add(shapes2[i].GetHashCode());
        }
        for (var i = 0; i < count3; ++i)
        {
            hashCode.Add(differenceShapes[i].GetHashCode());
        }
        hashCode.Add(operand);
        hashCode.Add(origin);
        return hashCode.ToHashCode();
    }



    public override ShapeDistance Distance(WPos origin, Angle rotation)
    {
        if (!isShapeDistanceInitialized)
        {
            shapeDistance = new SDPolygonWithHolesBase(origin, Polygon ?? GetCombinedPolygon(origin));
            isShapeDistanceInitialized = true;
        }
        return InvertForbiddenZone ? new SDInvertedPolygonWithHoles(shapeDistance) : new SDPolygonWithHoles(shapeDistance);
    }

    public override ShapeDistance InvertedDistance(WPos origin, Angle rotation)
    {
        if (!isShapeDistanceInitialized)
        {
            shapeDistance = new SDPolygonWithHolesBase(origin, Polygon ?? GetCombinedPolygon(origin));
            isShapeDistanceInitialized = true;
        }
        return new SDInvertedPolygonWithHoles(shapeDistance);
    }

    public AOEShapeCustom Clone() => (AOEShapeCustom)MemberwiseClone();
}
