using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal static class EncounterOrbit
{
    internal static Vector2 Center(in EncounterMovingCircle orbit, DateTime now, double seconds)
    {
        if (orbit.LinearVelocity != default)
            return orbit.Position.ToVec2() + orbit.LinearVelocity * (float)Math.Max(0, (now - orbit.ObservedAt).TotalSeconds + seconds);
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

    // With constant relative velocity the interval of contact is the chord
    // cut out by |separation - closingVelocity * t| <= radius.
    private static bool Contact(Vector2 separation, Vector2 closingVelocity, float radius,
        out double enter, out double leave)
    {
        var speed2 = closingVelocity.LengthSquared();
        enter = double.NegativeInfinity;
        leave = double.PositiveInfinity;
        if (speed2 == 0) return separation.LengthSquared() <= radius * radius;
        var nearest = Vector2.Dot(separation, closingVelocity) / speed2;
        var chord2 = radius * radius - (separation - nearest * closingVelocity).LengthSquared();
        if (chord2 < 0) return false;
        var halfTime = Math.Sqrt(chord2 / speed2);
        enter = nearest - halfTime;
        leave = nearest + halfTime;
        return true;
    }

    // Time intervals in which a moving circle covers a stationary point.
    internal static bool Window(in EncounterMovingCircle orbit, Vector2 p, DateTime now, double from, double until,
        float margin, out double enter, out double leave, out double period)
    {
        float radial = orbit.LinearVelocity == default ? (orbit.Position - orbit.OrbitCenter).Length() : 0;
        return Window(orbit, p, now, from, until, margin, radial, null, out enter, out leave, out period);
    }

    // Long candidate edges can reuse the radial length and angle for all samples.
    internal static bool Window(in EncounterMovingCircle orbit, Vector2 p, DateTime now, double from, double until,
        float margin, float a, double? radialAngle, out double enter, out double leave, out double period)
    {
        var radius = orbit.Radius + margin;
        enter = from; leave = until; period = double.PositiveInfinity;
        if (orbit.LinearVelocity != default)
        {
            if (!Contact(p - orbit.Position.ToVec2(), orbit.LinearVelocity, radius,
                out var first, out var last) || last < 0) return false;
            var departure = (orbit.ObservedAt - now).TotalSeconds;
            // Inside at launch includes the stationary interval before departure.
            if (first > 0) enter = departure + first;
            leave = departure + last;
            return enter <= until && leave >= from;
        }
        var target = p - orbit.OrbitCenter.ToVec2();
        var b = target.Length();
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
            if (orbit.LinearVelocity != default && end > start)
            {
                // One walking leg can straddle the head's launch. On each
                // side the relative trajectory is a single straight line.
                var split = Math.Clamp((orbit.ObservedAt - now).TotalSeconds, start, end);
                var velocity = (to - from) / (float)(end - start);
                if (split > start)
                    Segment(from - orbit.Position.ToVec2(), -velocity, radius, split - start);
                if (end > split)
                    Segment(from + velocity * (float)(split - start) - Center(orbit, now, split),
                        orbit.LinearVelocity - velocity, radius, end - split);
                continue;
            }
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

        void Segment(Vector2 offset, Vector2 closing, float radius, double duration)
        {
            if (!Contact(offset, closing, radius, out var enter, out var leave)) return;
            var overlap = Math.Min(leave, duration) - Math.Max(enter, 0);
            if (overlap <= 0) return;
            if (enter > 0) ++hits;
            exposure += overlap;
        }
    }
}
