using Gameplay.Dalamud.World;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Navigation;

internal sealed class LosMapOverlay
{
    private const int Radius = 25;
    private const int Width = Radius * 2 + 1;
    private const int SamplesPerUpdate = 64;
    private const float GroundProbeAboveTarget = 4f;
    private const float GroundProbeBelowTarget = 8f;
    private const float ResampleDistance = 0.5f;
    private const uint BlockedFill = 0x604040FF;
    private const uint ClearOutline = 0xD0A6F568;
    private const uint MapOutline = 0xA0FFFFFF;

    private static readonly (int X, int Z)[] SampleOffsets =
        (from z in Enumerable.Range(-Radius, Width)
         from x in Enumerable.Range(-Radius, Width)
         where x * x + z * z <= Radius * Radius
         select (x, z)).ToArray();

    private readonly CombatSight[] _samples = new CombatSight[Width * Width];
    private readonly List<(int StartX, int EndX, int Z)> _blockedRuns = [];
    private readonly List<(Vector2 A, Vector2 B)> _clearEdges = [];
    private Query? _pending;
    private Query? _published;
    private int _nextSample;
    private int _pendingGroundMisses;
    private int _groundMisses;
    private int _clear;
    private int _blocked;
    private long _refreshAt;
    private string _state = "waiting-for-target";

    public void Update()
    {
        var target = Service.TargetManager.Target;
        if (target == null || DutyState.IsClientTransitioning)
        {
            _state = "waiting-for-target";
            _pending = _published = null;
            return;
        }

        var current = new Query(Service.ClientState.TerritoryType, target.GameObjectId, target.Position,
            CombatPositionNavigation.CurrentYOffset);
        if (!CombatPositionPolicy.IsFinite(current.Target))
        {
            _state = "invalid-position";
            _pending = _published = null;
            return;
        }

        if (_published is { } published && !published.SameTarget(current))
            _published = null;
        long now = Environment.TickCount64;
        if (_pending is not { } pending || !pending.SameTarget(current))
        {
            if (_published is { } previous && now < _refreshAt && previous.SameSampleGeometry(current))
                return;
            _state = "sampling";
            _pending = pending = current;
            _nextSample = 0;
            _pendingGroundMisses = 0;
        }

        int limit = Math.Min(SampleOffsets.Length, _nextSample + SamplesPerUpdate);
        for (; _nextSample < limit; ++_nextSample)
        {
            var (x, z) = SampleOffsets[_nextSample];
            var probeOrigin = new Vector3(pending.Target.X + x, pending.Target.Y + GroundProbeAboveTarget,
                pending.Target.Z + z);
            int index = SampleIndex(x, z);
            if (!CombatPositionNavigation.TryRaycastGround(probeOrigin,
                    GroundProbeAboveTarget + GroundProbeBelowTarget, out var ground))
            {
                _samples[index] = CombatSight.Unknown;
                ++_pendingGroundMisses;
                continue;
            }

            var from = probeOrigin with { Y = ground.Y };
            _samples[index] = CombatPositionNavigation.Sight(from, pending.Target, pending.YOffset, out _);
        }

        if (_nextSample != SampleOffsets.Length)
            return;
        BuildDrawing();
        _published = pending;
        _pending = null;
        _refreshAt = now + 2000;
        _groundMisses = _pendingGroundMisses;
        _state = _groundMisses == SampleOffsets.Length ? "ground-unobserved"
            : _clear + _blocked == 0 ? "collision-unavailable" : "ready";
    }

    public object Status() => new
    {
        ok = _state is not ("invalid-position" or "ground-unobserved" or "collision-unavailable"),
        enabled = true,
        state = _state,
        radius = Radius,
        spacing = 1,
        targetId = (_pending ?? _published)?.Id,
        groundMisses = _published.HasValue ? _groundMisses : (int?)null,
        yOffset = _published?.YOffset,
        clear = _published.HasValue ? _clear : (int?)null,
        blocked = _published.HasValue ? _blocked : (int?)null,
        unknown = _published.HasValue ? SampleOffsets.Length - _clear - _blocked : (int?)null,
    };

    public void Draw()
    {
        var player = Service.LocalPlayer;
        if (_published is not { } map || player == null || DutyState.IsClientTransitioning ||
            map.Territory != Service.ClientState.TerritoryType || map.Id != Service.TargetManager.Target?.GameObjectId)
            return;
        float y = player.Position.Y;
        if (!float.IsFinite(y))
            return;

        Vector3 center = new(map.Target.X, y, map.Target.Z);
        foreach (var (start, end, z) in _blockedRuns)
        {
            var a = At(start - 0.5f, z - 0.5f);
            var b = At(end + 0.5f, z - 0.5f);
            var c = At(end + 0.5f, z + 0.5f);
            var d = At(start - 0.5f, z + 0.5f);
            WorldDrawHelper.DrawWorldTriangleFilled(a, b, c, BlockedFill);
            WorldDrawHelper.DrawWorldTriangleFilled(a, c, d, BlockedFill);
        }
        foreach (var (a, b) in _clearEdges)
            WorldDrawHelper.DrawWorldLine(At(a.X, a.Y), At(b.X, b.Y), ClearOutline, 1.4f);
        WorldDrawHelper.DrawWorldCircle(center, Radius, MapOutline, segments: 64, thickness: 1f);
        WorldDrawHelper.DrawWorldCircle(center, 0.45f, MapOutline, segments: 12);

        Vector3 At(float x, float z) => new(center.X + x, y, center.Z + z);
    }

    private void BuildDrawing()
    {
        _blockedRuns.Clear();
        _clearEdges.Clear();
        _clear = _blocked = 0;
        for (int z = -Radius; z <= Radius; ++z)
        {
            for (int x = -Radius; x <= Radius; ++x)
            {
                var sight = SampleAt(x, z);
                if (sight == CombatSight.Blocked)
                {
                    int start = x;
                    while (SampleAt(x + 1, z) == CombatSight.Blocked)
                        ++x;
                    _blockedRuns.Add((start, x, z));
                    _blocked += x - start + 1;
                }
                else if (sight == CombatSight.Clear)
                {
                    ++_clear;
                    Vector2 a = new(x - 0.5f, z - 0.5f);
                    Vector2 b = new(x + 0.5f, z - 0.5f);
                    Vector2 c = new(x + 0.5f, z + 0.5f);
                    Vector2 d = new(x - 0.5f, z + 0.5f);
                    if (SampleAt(x, z - 1) != CombatSight.Clear) _clearEdges.Add((a, b));
                    if (SampleAt(x + 1, z) != CombatSight.Clear) _clearEdges.Add((b, c));
                    if (SampleAt(x, z + 1) != CombatSight.Clear) _clearEdges.Add((c, d));
                    if (SampleAt(x - 1, z) != CombatSight.Clear) _clearEdges.Add((d, a));
                }
            }
        }
    }

    private static int SampleIndex(int x, int z) => (z + Radius) * Width + x + Radius;

    private CombatSight SampleAt(int x, int z) => x * x + z * z <= Radius * Radius
        ? _samples[SampleIndex(x, z)]
        : CombatSight.Unknown;

    private readonly record struct Query(uint Territory, ulong Id, Vector3 Target, float YOffset)
    {
        public bool SameTarget(Query other) => Territory == other.Territory && Id == other.Id;

        public bool SameSampleGeometry(Query other) =>
            Vector3.DistanceSquared(Target, other.Target) < ResampleDistance * ResampleDistance &&
            !CombatPositionNavigation.HasYOffset(YOffset - other.YOffset);
    }
}
