using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class LightwaveForecast
{
    private const float Front = 4.5f, HalfWidth = 8.5f, Back = 11;
    private static readonly AOEShapeRect Pulse = new(Front, HalfWidth, Back);
    private static readonly int[] LastPulse = [1, 4, 9, 18];
    private readonly Dictionary<ulong, Track> _tracks = new(4);

    private sealed record Track(DateTime At, WPos Origin, Angle Rotation, ShapeDistance Shape,
        WDir Step, double Period, EncounterHazard[] Forecast);

    internal void PulseObserved(ulong id, WPos pos, Angle rotation, DateTime now)
    {
        var step = default(WDir);
        double period = 0;
        if (_tracks.TryGetValue(id, out var last))
        {
            var dt = (now - last.At).TotalSeconds;
            var delta = pos - last.Origin;
            if (dt is > 0.25 and < 0.85 && delta.LengthSq() is > 0.25f and < 9f
                && delta.Dot(rotation.ToDirection()) > 0)
            {
                period = last.Period > 0 ? (last.Period * 2 + dt) / 3 : dt;
                step = last.Period > 0 ? (last.Step * 2 + delta) / 3 : delta;
            }
        }
        var shape = Pulse.Distance(pos, rotation);
        var forecast = period > 0 ? Forecast(id, pos, now, step, period) : [];
        _tracks[id] = new(now, pos, rotation, shape, step, period, forecast);
    }

    private static EncounterHazard[] Forecast(ulong source, WPos origin, DateTime now, WDir step, double period)
    {
        // Envelope consecutive pulses within each window. Longer windows far
        // ahead reserve time to escape without rasterizing every pulse.
        var direction = step.Normalized();
        var result = new EncounterHazard[LastPulse.Length];
        var first = 1;
        for (var i = 0; i < result.Length; ++i)
        {
            var last = LastPulse[i];
            var shape = new SDRect(origin + step * first, direction,
                Front + step.Length() * (last - first), Back, HalfWidth);
            result[i] = new(shape, now.AddSeconds(first * period - 0.1), EncounterHazardKind.Persistent, source)
                { ExpiresAt = now.AddSeconds(last * period + 0.1) };
            first = last + 1;
        }
        return result;
    }

    internal void Remove(ulong id) => _tracks.Remove(id);

    internal void Capture(List<EncounterHazard> zones, DateTime now)
    {
        foreach (var (id, track) in _tracks)
        {
            if ((now - track.At).TotalSeconds > 1.1) { _tracks.Remove(id); continue; }
            if (track.Forecast.Length == 0)
                zones.Add(new(track.Shape, track.At, EncounterHazardKind.Persistent, id) { ActionId = 26058 });
            else
                foreach (var hazard in track.Forecast)
                    if (hazard.ExpiresAt >= now) zones.Add(hazard with { ActionId = 26058 });
        }
    }
}
