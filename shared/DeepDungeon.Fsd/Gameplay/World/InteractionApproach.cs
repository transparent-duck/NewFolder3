using System;
using System.Numerics;
using Gameplay.Dalamud.Movement;

namespace Gameplay.Dalamud.World;

// Plan against the live target. Try another side if a mesh edge, collision or
// rejected interaction leaves the player stationary outside interaction range.
public sealed class InteractionApproach : IDisposable
{
    private readonly DirectMovementController _walk = new("duty interaction approach");
    private Vector3 _candidate, _lastFeet;
    private int _side;
    private DateTime _lastProgress;
    private bool _rejected;
    public bool Repositioning => _rejected;

    public Vector3? Approach(Vector3 feet, Vector3 target, DateTime now, bool inRange)
    {
        if (_lastProgress == default || Vector3.DistanceSquared(feet, _lastFeet) > .36f)
        {
            _lastProgress = now;
            _lastFeet = feet;
        }
        if (now - _lastProgress > TimeSpan.FromSeconds(2))
        {
            ReleaseInput();
            ++_side;
            _candidate = default;
            _lastProgress = now;
        }
        if (_rejected && Vector3.DistanceSquared(feet, _rejectedAt) > 1 && inRange)
        {
            _rejected = false;
            ReleaseInput();
            return null;
        }
        if (_side == 0 && !_rejected || Vector3.DistanceSquared(feet, target) > 12 * 12)
            return target;

        if (_candidate == default)
        {
            // Probe the surface around the object. A lower reachable floor can
            // provide a valid interaction or a walkable final approach up a slope.
            const int sides = 12;
            var direction = MathF.Atan2(feet.Z - target.Z, feet.X - target.X);
            var nearest = Service.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>(
                "vnavmesh.Query.Mesh.NearestPoint");
            for (int offset = 0; offset < sides; ++offset)
            {
                int sector = (_side + offset) * 5 % sides;
                float angle = direction + sector * MathF.Tau / sides;
                var seed = target + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * 3;
                var ground = nearest.InvokeFunc(seed, 1.5f, 6);
                if (ground == null || Vector3.DistanceSquared(ground.Value, feet) < 1) continue;
                _candidate = ground.Value;
                break;
            }
            if (_candidate == default) return target;
        }
        if (Vector3.DistanceSquared(feet, _candidate) > 2.25f && !_walk.Enabled)
            return _candidate;

        // Ordinary walking input respects the actual slope and physical collision.
        _walk.DesiredPosition = target;
        _walk.Enabled = true;
        return null;
    }

    private Vector3 _rejectedAt;
    public void Rejected(Vector3 feet)
    {
        _rejected = true;
        _rejectedAt = feet;
        ++_side;
        _candidate = default;
        ReleaseInput();
    }
    public void ReleaseInput() { if (_walk.Enabled) _walk.Release(); }
    public void Reset()
    {
        ReleaseInput();
        _lastProgress = default;
        _candidate = default;
        _side = 0;
        _rejected = false;
    }
    public void Dispose() => _walk.Dispose();
}
