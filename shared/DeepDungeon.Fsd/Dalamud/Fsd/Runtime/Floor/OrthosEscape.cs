using System.Numerics;
using DeepDungeon.Fsd.Core;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

// Floor-local only. The worker never touches live actors or the encounter buffer.
internal sealed class OrthosEscape
{
    private const float Radius = 30 + EncounterHintPlanner.HintMargin + NavigationRange.MovementTolerance;
    private readonly Dictionary<ulong, DateTime> _ready = [];
    private OrthosAmbientCaster[] _actors = [];
    private readonly List<PotentialImpact> _near = [];
    private Task<(EscapeField Transit, EscapeField Standing)>? _building;
    internal EscapeField? Standing { get; private set; }
    private INavigationBitmap? _map;
    private PotentialImpact[] _inputs = [];
    private PotentialImpact[] _evaluated = [];
    private EscapeField? _field;
    private float _speed;

    private static bool Within(Vector3 a, Vector3 b, float limit)
    {
        var d = a - b;
        return d.X * d.X + d.Z * d.Z <= limit * limit;
    }

    // A distant optional stop must not pull us back into a cluster just
    // because we left the local planning window. Reconsider it on approach.
    internal bool CanRemain(Vector3 point, float radius = 0)
    {
        foreach (var actor in _actors)
        {
            if (!Within(point, actor.Center, Radius + radius)) continue;
            bool covered = false;
            foreach (var source in _evaluated)
                if (Within(point, source.Center, Radius + radius) && Within(actor.Center, source.Center, .5f))
                {
                    covered = true;
                    break;
                }
            if (!covered) return false;
        }
        return Standing?.CanRemain(point, radius) != false;
    }

    public void Observe(EncounterEvent observation)
    {
        switch (observation)
        {
            case ActionResolution { ActionType: 1 } effect when OrthosAmbientCaster.QuietSeconds(effect.ActionId) > 0:
                var at = effect.ReceivedAt != default ? effect.ReceivedAt : effect.ObservedAt;
                if (at != default) _ready[effect.CasterId] = at.AddSeconds(OrthosAmbientCaster.QuietSeconds(effect.ActionId));
                break;
            case EncounterActorRemoved gone:
                _ready.Remove(gone.ActorId);
                break;
            case EncounterCastStarted cast when OrthosAmbientCaster.QuietSeconds(cast.Cast.ActionId) > 0:
                _ready.Remove(cast.ActorId);
                break;
        }
    }

    public EscapeField? Update(INavigationBitmap map, OrthosAmbientCaster[] actors, Vector3 player, float speed, DateTime now)
    {
        // Only the connected union near the player can constrain the
        // escape. Distant patrols must not invalidate the local raster.
        _actors = actors;
        _near.Clear();
        foreach (var actor in actors)
            if (Within(actor.Center, player, Radius + 8)) Include(actor);
        float connected = Radius * 2 + (map.GridToWorld(1, 0).X - map.GridToWorld(0, 0).X) * 1.414214f;
        for (int i = 0; i < _near.Count; ++i)
            foreach (var actor in actors)
                if (Within(actor.Center, _near[i].Center, connected))
                    Include(actor);

        void Include(OrthosAmbientCaster actor)
        {
            var impact = new PotentialImpact(actor.Center, Radius, _ready.GetValueOrDefault(actor.Id), 4.7f);
            if (!_near.Contains(impact)) _near.Add(impact);
        }

        if (_building is { IsCompleted: true } completed)
        {
            _building = null;
            var result = completed.GetAwaiter().GetResult();
            if (_inputs.Length != 0)
            {
                (_field, Standing) = result;
                _evaluated = _inputs;
            }
        }
        if (_near.Count == 0)
        {
            _field = Standing = null;
            _inputs = _evaluated = [];
            return null;
        }
        bool geometry = _map != map || _near.Count != _inputs.Length || Math.Abs(speed - _speed) > .1f;
        bool timing = false;
        for (int i = 0; !geometry && i < _inputs.Length; ++i)
        {
            geometry = Vector3.DistanceSquared(_near[i].Center, _inputs[i].Center) > .5f * .5f;
            timing |= _near[i].ReadyAt != _inputs[i].ReadyAt;
        }
        if (_building == null && (geometry || timing || _field == null || now >= _field.RefreshAt))
        {
            if (_map != map)
            {
                _field = Standing = null;
                _evaluated = [];
            }
            if (!geometry)
                for (int i = 0; i < _near.Count; ++i)
                    _near[i] = _near[i] with { Center = _inputs[i].Center };
            _map = map;
            _speed = speed;
            var inputs = _inputs = _near.ToArray();
            var standing = geometry ? null : Standing;
            _building = Task.Run(() =>
            {
                // A quiet window changes where we can walk, never where we
                // can commit to a stop of unknown duration.
                if (!Array.Exists(inputs, source => source.ReadyAt > now))
                {
                    var shared = standing ?? new EscapeField(map, inputs, now, speed);
                    return (shared, shared);
                }
                standing ??= new EscapeField(map, Array.ConvertAll(inputs, source => source with { ReadyAt = default }), now, speed);
                return (new EscapeField(map, inputs, now, speed), standing);
            });
        }
        return _map == map ? _field : null;
    }
}
