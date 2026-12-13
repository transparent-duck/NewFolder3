using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt99Encounter() : EncounterModule(ArenaCenter, EmptyBounds)
{
    internal override void ObserveFrame(EncounterContext context)
    {
        if (context.Player is { } player) context.AreaState<Pt99DamageHistory>().SetPlayer(context.Frame.Territory, player);
    }

    internal override void ObserveEffect(EncounterContext context, MechanicEventActionEffect effect)
    {
        if (context.Player is { } player && effect is { ActionType: 1, ActionId: 44083 or 44084 })
            context.AreaState<Pt99DamageHistory>().Observe(player, context.Frame.Now, effect);
    }

    private static readonly WPos ArenaCenter = new(-600, -300);
    private static readonly ArenaBounds EmptyBounds = new ArenaBoundsRect(20, 15);
    private static readonly ShapeDistance BaitStrips = new SDUnion([
        new SDRect(new(-593, -300), default(Angle), 16, 16, 1),
        new SDRect(new(-607, -300), default(Angle), 16, 16, 1)]);
    private static readonly ShapeDistance BaitOutside = new OutsideRegion(BaitStrips);
    private static readonly AOEShapeCircle PillarCircle = new(3);
    private static readonly ShapeDistance CentralExplosion = new SDCircle(ArenaCenter, 8);
    private const float radius = 2.57745f; // adjusted for hitbox radius

    private static readonly Polygon[] Pillars =
    [
        new(new(-600f, -306.99991f), radius, 64), // ENVC 0x00
        new(new(-596.50012f, -306.06201f), radius, 64, -30f.Degrees()), // ENVC 0x01
        new(new(-593.93793f, -303.49991f), radius, 64, -60f.Degrees()), // ENVC 0x02
        new(new(-592.99988f, -299.99991f), radius, 64, -89.98f.Degrees()), // ENVC 0x03
        new(new(-593.93781f, -296.49991f), radius, 64, -120f.Degrees()), // ENVC 0x04
        new(new(-596.50012f, -293.93771f), radius, 64, -150f.Degrees()), // ENVC 0x05
        new(new(-600f, -293f), radius, 64), // ENVC 0x06
        new(new(-603.5f, -293.93781f), radius, 64, 150f.Degrees()), // ENVC 0x07
        new(new(-606.06219f, -296.5f), radius, 64, 120f.Degrees()), //  ENVC 0x08
        new(new(-607.00012f, -300f), radius, 64, 89.98f.Degrees()), //  ENVC 0x09
        new(new(-606.06219f, -303.5f), radius, 64, 60f.Degrees()), // ENVC 0x0A
        new(new(-603.5f, -306.06219f), radius, 64, 30f.Degrees()) // ENVC 0x0B
    ];

    private ushort _pillars;
    private bool? _pendingColor;
    private DateTime? _chainsAt;
    private DateTime? _centerImpact, _baitAt;
    private ulong _pullCaster, _baitTarget;
    private WDir _blazeAxis;
    private readonly Dictionary<Vector2, WDir> _crystals = [];
    private readonly List<BlazeLine> _lines = [];

    // Median of 266 consecutive four-metre steps in the two PT99 recordings.
    private const double BlazePeriod = 1.083;

    private sealed class BlazeLine(WPos position, WDir step, DateTime at, int count)
    {
        public WPos Position = position;
        public DateTime At = at;
        public int Remaining = count;
        public WDir Step { get; } = step;
        public bool First = true;
        public EncounterHazard[] Forecast = [];
        public void Rebuild(ulong source, bool includeCenter, double period)
        {
            var start = First && !includeCenter ? 1 : 0;
            Forecast = new EncounterHazard[Remaining - start];
            for (var i = start; i < Remaining; ++i)
                Forecast[i-start] = new(new SDCircle(Position + i * Step, 5), At.AddSeconds(i * period),
                    EncounterHazardKind.Impact, source, true) { ActionId = First && i == 0 ? 44079u : 44080u };
        }
    }

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 44064 or 44070: _chainsAt = cast.Finish.AddSeconds(.1); break;
            case 44062 or 45115:
                cast.BindImpact(new SDCircle(cast.Location, 6));
                break;
            case 44073 or 44067:
                cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 30, 0, 7.5f));
                break;
            case 45118:
                _baitTarget = 0;
                cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 60, 0, 2));
                break;
            case 44082:
                _pullCaster = cast.Caster;
                _centerImpact = cast.Start.AddSeconds(11.7);
                // Attract[99] applies to centers and leaves no remaining distance.
                cast.Displacement = Motion(cast, context.Player!, DisplacementKind.TowardsOrigin, 60, 50, 99);
                break;
            case 44083:
                cast.BindImpact(new SDCircle(cast.Location, 3));
                cast.Displacement = Motion(cast, context.Player!, DisplacementKind.AwayFromOrigin, 15, 20, 112, PillarCircle);
                ForecastPillar(cast);
                break;
            case 44079:
                StartBlaze(cast);
                break;
        }
    }

    private void ForecastPillar(EncounterCast cast)
    {
        var nearest = 0;
        var distance = float.PositiveInfinity;
        for (var i = 0; i < Pillars.Length; ++i)
        {
            var candidate = (cast.Location - Pillars[i].Center).LengthSq();
            if (candidate >= distance) continue;
            nearest = i;
            distance = candidate;
        }
        var pillar = Pillars[nearest];
        // All 48 recorded MapEffects land after the nominal cast end.
        cast.TerrainForecast = (nearest, new(new SDCircle(pillar.Center, pillar.Radius),
            cast.Start.AddSeconds(cast.Spell.TotalTime), EncounterHazardKind.Persistent, cast.Caster, true)
        {
            BlocksTerrain = true,
            ClearanceMargin = 0,
            Geometry = new("circle", pillar.Center.X, pillar.Center.Z, OuterRadius: pillar.Radius)
        });
    }

    private static KnockbackPrediction Motion(EncounterCast cast, MechanicActorSnapshot player,
        DisplacementKind kind, float distance, float speed, uint row, AOEShape? shape = null)
    {
        var timeline = KnockbackMotionData.GetTimelineKey(cast.Action, cast.CasterOid);
        var delay = KnockbackMotionData.ApplicationDelay(timeline);
        return new(new DisplacementSource(cast.Location, distance, cast.Finish, shape, cast.Rotation, kind, 0, [],
            cast.Caster, false, cast.Action, true), false, false, player.HitboxRadius, 0)
        {
            Timing = new(delay ?? double.PositiveInfinity, distance / speed, cast.Action, row, TimelineKey: timeline),
            PullSpeed = kind == DisplacementKind.TowardsOrigin ? speed : 0
        };
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time)
    {
        switch (signal)
        {
            case EncounterCastCancelled { ActionId: 44064 or 44070 }:
            case EncounterStatusChanged { Status.Id: 4562, Present: false } lost when lost.ActorId == context.Frame.LocalPlayerId:
                _chainsAt = null;
                break;
            case EncounterStatusChanged { Status.Id: 4562, Present: true } gained when gained.ActorId == context.Frame.LocalPlayerId:
                _chainsAt = null; // Confirmed status now owns the full hold duration.
                break;
            case MechanicEventIcon { IconId: 234 } icon:
                _baitTarget = icon.SourceId;
                _baitAt = time.AddSeconds(6.3);
                break;
            case EncounterCastCancelled { ActionId: 44082 } cancel when cancel.ActorId == _pullCaster:
                _centerImpact = null;
                break;
            case MechanicEventMapEffect { Index: < 12 } map:
                var mask = map.State switch
                {
                    0x00020001 => (ushort)(_pillars | 1 << map.Index),
                    0x00080004 when map.Index == 0 => (ushort)0,
                    _ => _pillars
                };
                if (mask == _pillars) break;
                _pillars = mask;
                Bounds = mask == 0 ? EmptyBounds : new ArenaBoundsCustom([new Rectangle(ArenaCenter, 20, 15)],
                    Pillars.Where((_, i) => (mask & 1 << i) != 0).ToArray());
                break;
            case MechanicEventActionEffect { ActionType: 1 } effect:
                switch (effect.ActionId)
                {
                    case 44064 or 44070:
                        if (!effect.Targets.Any(t => t.Id == context.Frame.LocalPlayerId &&
                            t.RawEffects.Any(raw => (byte)raw == 14 && (ushort)(raw >> 48) == 4562)))
                            _chainsAt = null;
                        break;
                    case 44082:
                        _pullCaster = effect.CasterId;
                        _centerImpact = time.AddSeconds(7.7);
                        break;
                    case 44084:
                        _centerImpact = null;
                        break;
                    case 44074 or 44076: _blazeAxis = new(1, 0); break;
                    case 44075 or 44077: _blazeAxis = new(0, 1); break;
                    case 44078:
                        _crystals[new(effect.TargetPos.X, effect.TargetPos.Z)] = _blazeAxis;
                        break;
                    case 44079 or 44080:
                        AdvanceBlaze(new(effect.TargetPos.X, effect.TargetPos.Z), effect, time);
                        break;
                }
                break;
        }
    }

    private void StartBlaze(EncounterCast cast)
    {
        var point = new Vector2(cast.Location.X, cast.Location.Z);
        if (_crystals.Count == 0) return;
        var crystal = Enumerable.MinBy(_crystals, p => Vector2.DistanceSquared(p.Key, point));
        if (Vector2.DistanceSquared(crystal.Key, point) > 1 || crystal.Value == default) return;
        _crystals.Remove(crystal.Key);
        Add(crystal.Value, true);
        Add(-crystal.Value, false);
        void Add(WDir dir, bool includeCenter)
        {
            var next = cast.Location;
            var count = 1 + (int)(Intersect.RayAABB(next - Center, dir, 18.1f, 14.1f) / 4);
            var line = new BlazeLine(next, 4 * dir, cast.Finish, count);
            line.Rebuild(cast.Caster, includeCenter, BlazePeriod);
            _lines.Add(line);
        }
    }

    private void AdvanceBlaze(WPos point, MechanicEventActionEffect effect, DateTime at)
    {
        var direction = (effect.RotationInt * (MathF.Tau / 65535) - MathF.PI).Radians().ToDirection();
        for (var i = _lines.Count - 1; i >= 0; --i)
        {
            var line = _lines[i];
            if (!line.Position.AlmostEqual(point, .1f) || effect.ActionId == 44080 && line.Step.Dot(direction) <= 0) continue;
            if (--line.Remaining == 0) _lines.RemoveAt(i);
            else
            {
                line.First = false;
                line.Position = point + line.Step;
                line.At = at.AddSeconds(BlazePeriod);
                line.Rebuild(effect.CasterId, true, BlazePeriod);
            }
            if (effect.ActionId == 44080) break;
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var player = context.Player!;
        var boss = context.Boss!;
        var now = context.Frame.Now;
        var hazards = new List<EncounterHazard>();
        var knocks = new List<KnockbackPrediction>();
        EncounterCast? drain = null;
        var chains = _chainsAt;
        foreach (var cast in Casts)
        {
            var terrainOnly = cast.TerrainForecast.HasValue && cast.ObservedCasting && context.Actor(cast.Caster)?.Cast == null;
            if (!terrainOnly && cast.Impact is { } impact)
                hazards.Add(impact.ActionId == 44083
                    ? context.AreaState<Pt99DamageHistory>().Estimate(impact, player, now)
                    : impact);
            if (cast.TerrainForecast is { } terrain && now < cast.Finish && (_pillars & (1 << terrain.Index)) == 0)
                hazards.Add(terrain.Hazard);
            if (!terrainOnly && cast.Displacement is { } motion && !Immune(context, motion)) knocks.Add(motion);
            if (cast.Action is 44088 or 44089 or 44091 or 44093 && (drain == null || cast.Finish < drain.Finish))
                drain = cast;
        }
        if (_centerImpact is { } centerAt)
            hazards.Add(context.AreaState<Pt99DamageHistory>().Estimate(new EncounterHazard(CentralExplosion,
                centerAt, EncounterHazardKind.Impact, _pullCaster, true) { ActionId = 44084 }, player, now));
        foreach (var line in _lines) hazards.AddRange(line.Forecast);

        MechanicActorSnapshot? eater = null, minion = null;
        foreach (var actor in context.Frame.Actors)
        {
            if (actor.OID == Pt99TargetPolicy.EaterBaseId) eater = actor;
            if (actor.OID == Pt99TargetPolicy.MinionBaseId && actor.IsTargetable && !actor.IsDead && actor.CurHp > 1)
                if (minion == null || Vector3.DistanceSquared(player.Position, actor.Position) < Vector3.DistanceSquared(player.Position, minion.Position))
                    minion = actor;
        }
        var lightUntil = Expiration(player, Pt99TargetPolicy.LightStatusId, now);
        var darkUntil = Expiration(player, Pt99TargetPolicy.DarkStatusId, now);
        var decision = Pt99TargetPolicy.Decide(lightUntil > now, darkUntil > now, boss.CurHp, boss.MaxHp,
            eater?.CurHp ?? 0, eater?.MaxHp ?? 0, minion != null);
        var target = decision.Target switch
        {
            Pt99TargetKind.Grief => boss,
            Pt99TargetKind.Eater => eater,
            Pt99TargetKind.Minion => minion,
            _ => null
        };
        PositionGoal? goal = null;
        ShapeDistance[] barriers = [];
        var deadline = drain?.Finish;
        var finished = boss.CurHp <= 1 && eater is { CurHp: <= 1 };
        bool? needLight = drain?.Action switch
        {
            44088 or 44089 => true,
            44091 or 44093 => false,
            _ when eater == null || boss.MaxHp == 0 || eater.MaxHp == 0 => null,
            _ when eater.CurHp <= 1 => true,
            _ when boss.CurHp <= 1 => false,
            _ when Math.Abs(decision.HpDifference) > Pt99TargetPolicy.BalanceThresholdPercent ||
                _pendingColor == null && lightUntil <= now && darkUntil <= now => decision.HpDifference <= 0,
            _ => null
        };
        // An explicit colour requirement supersedes a pending request. Keep
        // pending intent while the balance policy has no current preference.
        if (finished)
            _pendingColor = null;
        else if ((needLight ?? _pendingColor) is { } light)
        {
            if (deadline != null) barriers = [light ? Pt99Pools.Dark : Pt99Pools.Light];
            if ((light ? lightUntil : darkUntil) <= (deadline ?? now))
            {
                _pendingColor = light;
                goal = new(light ? Pt99Pools.Light : Pt99Pools.Dark, deadline) { RequiresStatusReceipt = true };
            }
            else _pendingColor = null;
        }
        if (_baitTarget == player.EntityId && _baitAt is { } baitAt && baitAt >= now)
            hazards.Add(new EncounterHazard(BaitOutside, baitAt, EncounterHazardKind.Impact)
                { ClearanceMargin = NavigationRange.MovementTolerance });
        var chainsExpire = Expiration(player, 4562, now);
        var hold = chains.HasValue || chainsExpire > now;
        var hints = new EncounterHintState([], hold ? EncounterMovementMode.NoMovement : EncounterMovementMode.Normal,
            chainsExpire > now ? now : chains.GetValueOrDefault(), chainsExpire, false, float.MaxValue, 0, target?.EntityId ?? 0,
            0, 0, false, default)
        {
            ModuleName = nameof(Pt99Encounter), HasTargetDirective = true,
            AttackTarget = target is { IsTargetable: true, IsDead: false } ? new(target.EntityId, target.Position, target.HitboxRadius) : null
        };
        knocks.Sort((a, b) => a.Source.Activation.CompareTo(b.Source.Activation));
        return Snapshot(context, hazards.ToArray()) with { PositionGoal = goal, TemporaryObstacles = barriers,
            Knockbacks = knocks.ToArray(), Hints = hints, DamageBudget = player.CurHp > 0 ? player.CurHp : null,
            Vulnerability = Pt99DamageHistory.ReadVulnerability(player, now) };
    }

    private static DateTime Expiration(MechanicActorSnapshot player, uint id, DateTime now)
    {
        foreach (var s in player.Statuses)
            if (s.Id == id) return s.RemainingSeconds == 0 ? DateTime.MaxValue : now.AddSeconds(Math.Abs(s.RemainingSeconds));
        return default;
    }
}
