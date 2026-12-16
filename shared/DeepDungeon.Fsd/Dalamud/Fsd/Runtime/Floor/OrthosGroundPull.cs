using System.Diagnostics;
using System.Numerics;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Coord;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using Gameplay.Dalamud.Encounter;
using PreEcho;
using ActionManager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

/// <summary>One ranged opener at ground height after ordinary Orthos targets run out.</summary>
internal sealed class OrthosGroundPull(RunContext context, Action<string, object>? record)
{
    private const float GuardDistance = 15f;
    private const float PreferredRange = 20f;
    private const float CastWindow = 3f;
    private const float Tolerance = NavigationRange.MovementTolerance;
    private readonly record struct FailedSearch(NavigationRegionExhaustion Area, float Offset, float Range)
    {
        internal bool AppliesTo(INavigationGrid map, Vector3 player, Vector3 enemy, float range, float offset) =>
            range == Range && Area.AppliesTo(map, player, enemy, offset);
    }
    private readonly record struct Motion(Vector2 Position, Vector2 Velocity, float Radius, DateTime At);
    private readonly Dictionary<ulong, FailedSearch> _failed = new();
    private readonly Dictionary<ulong, Motion> _mobs = new();
    private DateTime _sampleAt, _started, _exposedAt;
    private FailedSearch _search;
    private GroundPullHeight? _height;
    private Vector3? _stand;
    private IEnumerator<Vector3>? _scan;
    private float _bestMargin, _bestTravel;
    private bool _preferred;
    private int _groundShots;
    private bool _motionKnown;
    internal bool HasWork => TargetId != 0 || _failed.Count != 0;
    internal ulong TargetId { get; private set; }
    internal bool Ready { get; private set; }
    internal bool OwnsFrame => _lastStep == Service.Framework.LastUpdateUTC;
    private DateTime _lastStep;

    private bool Eligible => context.FarmingPlan is { DungeonId: 3, Mode: FarmingMode.DeepProgression }
        && context.Duty is { IsBossFloor: false, PassageOpen: false, IsTransitioning: false }
        && Service.PartyList.Length <= 1 && !DutyState.IsClientTransitioning
        && !Service.Condition[ConditionFlag.InCombat] && !context.Token.IsCancellationRequested
        && CombatPositionNavigation.HasYOffset(CombatPositionNavigation.ConfiguredYOffset);

    internal void Remember(ulong id, float range, NavigationRegionExhaustion area)
    {
        if (range >= PreferredRange && Eligible)
            _failed[id] = new(area, CombatPositionNavigation.ConfiguredYOffset, range);
    }

    // Do not filter the danger set through the pull allowlist. Excluded mobs
    // and temporarily suppressed targets can still acquire the player.
    private static Vector2 XZ(Vector3 p) => new(p.X, p.Z);

    private void Sample(DateTime now)
    {
        if ((now - _sampleAt).TotalMilliseconds < 100) return;
        var previous = _sampleAt;
        _sampleAt = now;
        float dt = (float)(now - previous).TotalSeconds;
        _motionKnown = dt <= .5f;
        foreach (var obj in Service.GameObjects)
        {
            if (obj is not IBattleNpc { IsDead: false, IsTargetable: true } enemy ||
                (BattleNpcSubKind)enemy.SubKind != BattleNpcSubKind.Combatant) continue;
            var p = XZ(enemy.Position);
            Vector2 velocity = default;
            if (dt <= .5f && _mobs.TryGetValue(enemy.GameObjectId, out var old) && old.At == previous)
                velocity = (p - old.Position) / dt;
            else _motionKnown = false;
            _mobs[enemy.GameObjectId] = new(p, velocity, enemy.HitboxRadius, now);
        }
    }

    private float Clearance(Vector3 point, ulong target, float window)
    {
        var p = XZ(point);
        float nearest = float.PositiveInfinity;
        foreach (var (id, mob) in _mobs)
        {
            if (id == target || mob.At != _sampleAt) continue;
            var toPlayer = p - mob.Position;
            float speedSq = mob.Velocity.LengthSquared();
            float at = speedSq > 0 ? Math.Clamp(Vector2.Dot(toPlayer, mob.Velocity) / speedSq, 0, window) : 0;
            nearest = MathF.Min(nearest, (toPlayer - at * mob.Velocity).Length() - mob.Radius);
        }
        return nearest;
    }

    internal EnemyChaseTarget? Select(EnemyChaseTarget? normal, bool allowNew, Vector3 player,
        INavigationGrid? map, float range)
    {
        if (TargetId == 0 && normal is { } ordinary)
        {
            _failed.Remove(ordinary.GameObjectId);
            return normal;
        }
        if (TargetId != 0 && EnemyChaseHelper.ReadAggro(TargetId) == true)
        {
            Finish("engaged", release: true);
            return normal;
        }
        if (TargetId != 0 && Service.Condition[ConditionFlag.InCombat])
        {
            // Combat can precede the hate list. Restore immediately and let
            // the ordinary combat selector resolve who actually engaged.
            Finish("combat-started", release: true);
            return normal;
        }
        if (!allowNew || !Eligible || range < PreferredRange || map == null ||
            _height == null && normal is { } next && next.GameObjectId != TargetId)
        {
            Interrupt();
            return normal;
        }
        var now = DateTime.UtcNow;
        var offset = CombatPositionNavigation.ConfiguredYOffset;
        Sample(now);
        if (TargetId != 0)
        {
            if (Service.GameObjects.SearchById(TargetId) is IBattleNpc { IsDead: false, IsTargetable: true } actor &&
                !context.IsPullExcluded(actor) && now - _started < CombatPositionPolicy.AttemptLimit)
            {
                // Once exposed, live shot safety and the actual reply own the handoff.
                if (_height != null ? _search.Offset == offset && _search.Range == range
                    : _search.AppliesTo(map, player, actor.Position, range, offset))
                    return new(TargetId, actor.Position);
                Finish("ordinary-search-changed", release: true);
                return null;
            }
            Interrupt();
            return null;
        }

        // Only a currently suppressed, fully exhausted goal qualifies. A new
        // ordinary target or an expired suppression gets the normal search first.
        float best = float.NegativeInfinity;
        EnemyChaseTarget? chosen = null;
        foreach (var (id, failed) in _failed)
        {
            if (!context.IsCombatTargetSuppressed(id))
            {
                _failed.Remove(id);
                continue;
            }
            if (!_mobs.TryGetValue(id, out var mob) || mob.At != _sampleAt ||
                Service.GameObjects.SearchById(id) is not IBattleNpc { IsDead: false, IsTargetable: true } actor ||
                context.IsPullExcluded(actor)) continue;
            if (!failed.AppliesTo(map, player, actor.Position, range, offset))
            {
                _failed.Remove(id);
                context.ReleaseCombatTarget(id);
                continue;
            }
            float separation = Clearance(actor.Position, id, CastWindow);
            if (separation <= best) continue;
            best = separation;
            chosen = new(id, actor.Position);
            _search = failed;
        }
        if (chosen is not { } target) return null;
        TargetId = target.GameObjectId;
        _failed.Remove(TargetId);
        _started = now;
        context.CombatAssist.GroundPull = this;
        record?.Invoke("ground-pull-search", new { targetId = TargetId, offset = _search.Offset });
        return target;
    }

    // The original exhausted search visited the whole connected component.
    // Only rescore its cells near the target, in small main-thread slices.
    private IEnumerable<Vector3> Cells(INavigationGrid map, Vector3 enemy, float range)
    {
        var extent = new Vector3(range, 0, range);
        var (left, top) = map.WorldToGrid(enemy - extent);
        var (right, bottom) = map.WorldToGrid(enemy + extent);
        for (int y = Math.Max(0, top); y <= Math.Min(bottom, map.Height - 1); y++)
        for (int x = Math.Max(0, left); x <= Math.Min(right, map.Width - 1); x++)
        {
            var cell = map.GridToWorld(x, y);
            if (_search.Area.AppliesTo(map, cell, enemy, _search.Offset)) yield return cell;
        }
    }

    private bool SafeShot(Vector3 stand, Vector3 enemy, float range, float margin, float window)
    {
        if (!_mobs.TryGetValue(TargetId, out var motion) || motion.At != _sampleAt ||
            Clearance(stand, TargetId, window) < GuardDistance + margin) return false;
        var future = enemy + new Vector3(motion.Velocity.X, 0, motion.Velocity.Y) * window;
        return CombatPositionPolicy.WithinRange(stand, future, range, 0, margin)
            && CombatPositionNavigation.CheckAttack(stand, enemy, range, yOffset: 0, margin: margin, sightClearance: margin).Allowed;
    }

    private void Score(INavigationGrid map, Vector3 player, Vector3 cell, Vector3 enemy, float range)
    {
        float distance = Vector2.Distance(XZ(cell), XZ(enemy));
        if (distance < GuardDistance + Tolerance || distance > range - Tolerance) return;
        bool preferred = distance <= PreferredRange;
        if (!preferred && _preferred) return;
        // Treat sub-metre differences as a tie so tiny patrol movements
        // don't send the player to the far side of an otherwise safe room.
        float clearance = Clearance(cell, TargetId, CastWindow);
        float travel = Vector2.DistanceSquared(XZ(cell), XZ(player));
        if (clearance < GuardDistance + Tolerance) return;
        clearance = MathF.Floor(clearance);
        if (preferred == _preferred && (clearance < _bestMargin || clearance == _bestMargin && travel >= _bestTravel))
            return;
        if (CombatPositionNavigation.BitmapGroundPoint(map, cell) is not { } candidate ||
            !map.HasStopClearance(candidate) || !SafeShot(candidate, enemy, range, Tolerance, CastWindow)) return;
        _groundShots++;
        _stand = candidate;
        _bestMargin = clearance;
        _bestTravel = travel;
        _preferred = preferred;
    }

    private static unsafe bool CastingOrQueued(IBattleChara player)
    {
        var manager = ActionManager.Instance();
        return manager == null || player.IsCasting || manager->ActionQueued || manager->AnimationLock > 0;
    }

    internal void Navigate(NavigationSurface surface, IBattleChara player, IBattleChara target, float range,
        CombatActionEvidence evidence)
    {
        _lastStep = Service.Framework.LastUpdateUTC;
        var now = DateTime.UtcNow;
        var p = player.Position;
        var enemy = target.Position;
        if (surface.DutyTerrain is not { } map || surface.NeedsSafetyPlan || MechanicExecutionState.ActionsBlocked ||
            !Eligible || target.GameObjectId != TargetId || EnemyChaseHelper.ReadAggro(TargetId) != false)
        {
            Finish("interrupted");
            return;
        }

        if (_height != null)
        {
            if (evidence.TakeReply(TargetId) is { } reply && reply.Action.At >= _exposedAt)
            {
                Finish(reply.SightRejected ? "sight-rejected" : "action-effect", release: !reply.SightRejected);
                return;
            }
            float elapsed = (float)(now - _exposedAt).TotalSeconds;
            float window = player.IsCasting ? Math.Max(0, player.TotalCastTime - player.CurrentCastTime) : CastWindow;
            if (elapsed >= 6 || !_height.Observed && elapsed >= 1)
            {
                Finish(_height.Observed ? "opener-timeout" : "position-update-timeout");
                return;
            }
            if (!_motionKnown || _stand is not { } origin || !NavigationRange.Point.Contains(p, origin) ||
                !SafeShot(p, enemy, range, 0, window) ||
                player.IsCasting && player.CastTargetObjectId != TargetId)
            {
                Finish("unsafe");
                return;
            }
            _height.Renew();
            Ready = _height.Observed;
            return;
        }

        if (_scan == null && _stand == null)
        {
            surface.Cancel();
            _scan = Cells(map, enemy, range).GetEnumerator();
        }
        if (_scan != null)
        {
            if (!_motionKnown) return;
            var stamp = Stopwatch.GetTimestamp();
            while (_scan.MoveNext())
            {
                Score(map, p, _scan.Current, enemy, range);
                if (Stopwatch.GetElapsedTime(stamp).TotalMilliseconds >= 2) return;
            }
            _scan.Dispose();
            _scan = null;
        }
        if (_stand is not { } stand) { Finish("no-safe-stand"); return; }
        var receipt = surface.GoTo(stand, Tolerance);
        if (receipt.Status is NavigationStatus.Failed or NavigationStatus.NoPath) { Finish("navigation-failed"); return; }
        if (!receipt.Arrived || !NavigationRange.Point.HasArrived(p, stand)) return;
        surface.Cancel();
        if (!_motionKnown || CastingOrQueued(player)) return;
        if (!SafeShot(p, enemy, range, 0, CastWindow)) { Finish("stand-changed"); return; }
        var adjusted = CombatPositionNavigation.CheckAttack(p, enemy, range, yOffset: _search.Offset);
        if (adjusted.Allowed) { Finish("normal-shot-available", release: true); return; }
        if (adjusted.AvailableResult == null) { Finish("sight-unavailable"); return; }
        if (Service.TargetManager.Target is IBattleNpc) Service.TargetManager.Target = null;
        _stand = p;
        _exposedAt = now;
        _height = GroundPullHeight.Begin(p, player.GameObjectId, Interrupt);
        record?.Invoke("ground-pull-exposed", new { targetId = TargetId, p.X, p.Y, p.Z, range, adjusted.InRange,
            sight = adjusted.Sight.ToString(), offsetSight = adjusted.OffsetSight.ToString() });
    }

    internal void Interrupt()
    {
        if (TargetId != 0) Finish("interrupted");
    }

    private void Finish(string reason, bool release = false)
    {
        var id = TargetId;
        Ready = false;
        _height?.Restore();
        _height = null;
        context.CombatAssist.GroundPull = null;
        TargetId = 0;
        if (release || Service.Condition[ConditionFlag.InCombat] || EnemyChaseHelper.IsAggroedToPlayer(id))
            context.ReleaseCombatTarget(id);
        else
        {
            if (Service.TargetManager.Target?.GameObjectId == id) Service.TargetManager.Target = null;
            context.SuppressCombatTarget(id);
        }
        _scan?.Dispose();
        _scan = null;
        _search = default;
        _stand = null;
        _preferred = false;
        _bestMargin = _bestTravel = 0;
        record?.Invoke("ground-pull-ended", new { targetId = id, reason, groundShots = _groundShots });
        _groundShots = 0;
    }
}
