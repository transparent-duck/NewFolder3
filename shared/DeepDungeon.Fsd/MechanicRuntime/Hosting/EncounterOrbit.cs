using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal static class EncounterOrbit
{
    internal static Vector2 Center(in EncounterMovingCircle orbit, DateTime now, double seconds)
    {
        var offset = orbit.Position - orbit.OrbitCenter;
        var angle = (float)((now - orbit.ObservedAt).TotalSeconds + seconds) * orbit.AngularVelocity;
        var (sin, cos) = MathF.SinCos(angle);
        return orbit.OrbitCenter.ToVec2() + new Vector2(offset.X * cos + offset.Z * sin, offset.Z * cos - offset.X * sin);
    }

    internal static bool Contains(EncounterMovingCircle[] orbits, Vector2 point, DateTime now, double seconds)
    {
        foreach (var orbit in orbits)
        {
            var radius = orbit.Radius + EncounterHintPlanner.HintMargin;
            if (Vector2.DistanceSquared(point, Center(orbit, now, seconds)) < radius * radius) return true;
        }
        return false;
    }

    // Time intervals in which a rotating circle covers a stationary point.
    // Intersect the orbit with the circle around that point and repeat by period.
    internal static bool Window(in EncounterMovingCircle orbit, Vector2 p, DateTime now, double from, double until,
        float margin, out double enter, out double leave, out double period)
    {
        var radial = orbit.Position - orbit.OrbitCenter;
        return Window(orbit, p, now, from, until, margin, radial.Length(), null, out enter, out leave, out period);
    }

    // Long candidate edges can reuse the radial length and angle for all samples.
    internal static bool Window(in EncounterMovingCircle orbit, Vector2 p, DateTime now, double from, double until,
        float margin, float a, double? radialAngle, out double enter, out double leave, out double period)
    {
        var target = p - orbit.OrbitCenter.ToVec2();
        var b = target.Length();
        var radius = orbit.Radius + margin;
        enter = from; leave = until; period = double.PositiveInfinity;
        if (Math.Abs(a - b) > radius) return false;
        if (a + b <= radius) return true;
        if (orbit.AngularVelocity == 0)
            return Vector2.DistanceSquared(p, orbit.Position.ToVec2()) <= radius * radius;
        var half = Math.Acos(Math.Clamp((a*a + b*b - radius*radius) / (2d*a*b), -1, 1)) / Math.Abs(orbit.AngularVelocity);
        var radial = orbit.Position - orbit.OrbitCenter;
        var central = (Math.Atan2(target.X, target.Y) - (radialAngle ?? Math.Atan2(radial.X, radial.Z))) / orbit.AngularVelocity
            + (orbit.ObservedAt - now).TotalSeconds;
        period = Math.Tau / Math.Abs(orbit.AngularVelocity);
        central += Math.Ceiling((from - central - half) / period) * period;
        enter = central - half;
        leave = central + half;
        return enter <= until;
    }

    internal static EncounterTransitionResult Assess(EncounterMovingCircle[] orbits, DateTime now,
        Vector2 from, Vector2 to, double start, double end)
    {
        var hits = 0;
        double exposure = 0;
        foreach (var orbit in orbits)
        {
            if (from == to)
            {
                if (!Window(orbit, from, now, start, end, EncounterHintPlanner.HintMargin, out var a, out var b, out var period)) continue;
                for (; a <= end; a += period, b += period)
                {
                    if (a > start) ++hits;
                    exposure += Math.Max(0, Math.Min(end, b) - Math.Max(start, a));
                }
                continue;
            }
            var radius = orbit.Radius + EncounterHintPlanner.HintMargin;
            var travel = Vector2.Distance(from, to) + (orbit.Position - orbit.OrbitCenter).Length() *
                Math.Abs(orbit.AngularVelocity) * (end - start);
            var samples = Math.Max(1, (int)Math.Ceiling(travel / EncounterGeometry.SegmentSpacing));
            var inside = Vector2.DistanceSquared(from, Center(orbit, now, start)) < radius * radius;
            for (int i = 1; i <= samples; ++i)
            {
                var fraction = (float)i / samples;
                var at = start + fraction * (end - start);
                var next = Vector2.DistanceSquared(Vector2.Lerp(from, to, fraction), Center(orbit, now, at)) < radius * radius;
                if (next && !inside) ++hits;
                if (next || inside) exposure += (end - start) / samples * (inside == next ? 1 : .5);
                inside = next;
            }
        }
        return new(true, hits, (float)exposure, false);
    }
}
