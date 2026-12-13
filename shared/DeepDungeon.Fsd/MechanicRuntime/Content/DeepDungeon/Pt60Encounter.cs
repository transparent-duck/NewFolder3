using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt60Encounter() : EncounterModule(new(-600, -300), new ArenaBoundsSquare(19.5f))
{
    private static readonly AOEShapeCone Cone = new(60, 30.Degrees());
    private static readonly AOEShapeRect Small = new(10, 5), Large = new(30, 15);
    private static readonly (int X, int Z)[] Inner = [(-1,-1),(1,-1),(1,1),(-1,1)];
    private static readonly (int X, int Z)[] Outer = [(-3,-3),(-1,-3),(1,-3),(3,-3),(3,-1),(3,1),(3,3),(1,3),(-1,3),(-3,3),(-3,1),(-3,-1)];
    private readonly Dictionary<ulong, EncounterCast> _cacti = [];
    private Dictionary<ulong, EncounterHazard> _march = [];
    private readonly List<EncounterHazard> _spines = [];
    private readonly List<Sweep> _sweeps = [];
    private int _steps, _clockwise;
    private DateTime _marchAt;
    private sealed record Sweep(WPos Origin, Angle Facing, Angle Delta, DateTime Next, int Left, ulong Source);

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 44862 or 44863:
                _steps = cast.Action == 44862 ? 1 : 2;
                PredictMarch();
                break;
            case 44864 or 44865:
                _cacti[cast.Caster] = cast;
                PredictMarch();
                break;
            case 44858 or 44859 or 44860 or 44861:
                if (cast.Action is 44860 or 44861) _march.Remove(cast.Caster);
                cast.BindImpact((cast.Action is 44858 or 44860 ? Small : Large).Distance(cast.Location, cast.Rotation));
                break;
            case 44866:
                for (var i = 0; i < 2; ++i)
                    _spines.Add(new(Cone.Distance(cast.Location, cast.Rotation + (180*i).Degrees()),
                        cast.Finish, EncounterHazardKind.Impact, cast.Caster, true) { ActionId = 44872 });
                break;
            case 44867 or 44868:
                for (var i = 0; i < 2; ++i)
                    _sweeps.Add(new(cast.Location, cast.Rotation + (180*i).Degrees(),
                        (cast.Action == 44867 ? 60 : -60).Degrees(), cast.Finish.AddSeconds(.5), 10, cast.Caster));
                break;
        }
    }

    private void PredictMarch()
    {
        if (_steps == 0 || _clockwise == 0 || _cacti.Count != 8) return;
        // Publish a phase only once all observed start positions were decoded.
        var march = new Dictionary<ulong, EncounterHazard>(_cacti.Count);
        foreach (var cast in _cacti.Values)
        {
            var offset = cast.Origin - Center;
            var tile = ((int)MathF.Round(offset.X / 5), (int)MathF.Round(offset.Z / 5));
            var ring = Math.Abs(tile.Item1) == 1 && Math.Abs(tile.Item2) == 1 ? Inner : Outer;
            var start = Array.IndexOf(ring, tile);
            if (start < 0) throw new System.IO.InvalidDataException($"PT60 cactus {cast.Caster:X} at {cast.Origin} lies outside its march ring.");
            var end = ring[(start + _clockwise * _steps + ring.Length) % ring.Length];
            bool small = cast.CasterOid == 0x49DF;
            var origin = Center + new WDir(5 * end.X, 5 * end.Z - (small ? 5 : 15));
            march[cast.Caster] = new((small ? Small : Large).Distance(origin, cast.Rotation), _marchAt,
                EncounterHazardKind.Impact, cast.Caster, true) { ActionId = small ? 44860u : 44861u };
        }
        _march = march;
        _cacti.Clear();
        _steps = _clockwise = 0;
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        if (signal is MechanicEventMapEffect { Index: 0, State: 0x00020001 or 0x00200010 } map)
        {
            _clockwise = map.State == 0x00020001 ? 1 : -1;
            _marchAt = time.AddSeconds(16.2);
            PredictMarch();
        }
        if (signal is not MechanicEventActionEffect { ActionType: 1 } effect) return;
        if (effect.ActionId == 44872) _spines.Clear();
        if (effect.ActionId != 44909 || _sweeps.Count == 0) return;
        var angle = (effect.RotationInt * (MathF.Tau / 65535) - MathF.PI).Radians();
        var idx = _sweeps.FindIndex(s => s.Facing.AlmostEqual(angle, .1f));
        if (idx < 0) return;
        var sweep = _sweeps[idx];
        if (sweep.Left == 1) _sweeps.RemoveAt(idx);
        else _sweeps[idx] = sweep with { Left = sweep.Left - 1, Next = time.AddSeconds(1.1), Facing = sweep.Facing + sweep.Delta };
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = base.Capture(context);
        var hazards = new List<EncounterHazard>(basic.Hazards);
        hazards.AddRange(_spines);
        hazards.AddRange(_march.Values);
        if (_march.Count == 0 && _sweeps.Count != 0)
        {
            foreach (var sweep in _sweeps)
            {
                if (sweep.Left > 1)
                    hazards.Add(new(Cone.Distance(sweep.Origin, sweep.Facing + sweep.Delta), sweep.Next.AddSeconds(1.1),
                        EncounterHazardKind.Impact, sweep.Source, true) { ActionId = 44909 });
                hazards.Add(new(Cone.Distance(sweep.Origin, sweep.Facing), sweep.Next, EncounterHazardKind.Impact,
                    sweep.Source, true) { ActionId = 44909 });
            }
        }
        return basic with { Hazards = hazards.ToArray() };
    }
}
