using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class PolygonRegion(WPos center, RelSimplifiedComplexPolygon polygon) : ShapeDistance, IResidenceBoundary
{
    public float DistanceLowerBound(Vector2 position) => MathF.Max(0, -Distance(new(position.X, position.Y)));
    public override bool Contains(in WPos p) => polygon.Contains(p - center);
    public override float Distance(in WPos p)
    {
        var local = p - center;
        var distance = (local - polygon.ClosestPointOnBoundary(local)).Length();
        return polygon.Contains(local) ? -distance : distance;
    }
}

internal sealed record EncounterCast(ulong Caster, uint CasterOid, MechanicCastSnapshot Spell,
    WPos Origin, DateTime Start, DateTime Finish)
{
    public uint Action => Spell.ActionId;
    public WPos Location => new(Spell.Location.X, Spell.Location.Z);
    public Angle Rotation => Spell.Rotation.Radians();
    public EncounterHazard? Impact { get; private set; }
    public bool ObservedCasting { get; set; }
    public KnockbackPrediction? Displacement { get; set; }
    public (int Index, EncounterHazard Hazard)? TerrainForecast { get; set; }
    public void BindImpact(ShapeDistance shape, EncounterHazardKind kind = EncounterHazardKind.Impact) =>
        Impact = new EncounterHazard(shape, Finish, kind, Caster) { ActionId = Action };
    private (WPos Origin, float Width)? _charge;
    public void BindCharge(WPos origin, float halfWidth)
    {
        var start = origin.Quantized();
        if (_charge == (start, halfWidth)) return;
        _charge = (start, halfWidth);
        BindImpact(start == Location ? new SDRect(start, Rotation, 0, 0, halfWidth) : new SDRect(start, Location, halfWidth));
    }

    public EncounterHazard? CaptureImpact(MechanicActorSnapshot? actor)
    {
        if (_charge is { } charge && actor != null)
            BindCharge(EncounterChaseSequence.Position(actor), charge.Width);
        return Impact;
    }

    public void BindKnockback(MechanicActorSnapshot player, float distance, DisplacementKind kind, bool stopAtWall = false,
        bool originFollowsCaster = false)
    {
        var source = new DisplacementSource(originFollowsCaster ? Origin : Location, distance, Finish,
            null, Rotation, kind, 0, [], Caster, false, Action, true);
        Displacement = new(source, stopAtWall, false, player.HitboxRadius, 0)
        { OriginFollowsCaster = originFollowsCaster, Timing = KnockbackMotionData.Resolve(Action, CasterOid, distance, kind, true) };
    }
}

// One instance per encounter actor. Packet order controls mechanic transitions.
// The observation at frame end supplies position, HP and confirmed status durations.
internal abstract class EncounterModule(WPos center, ArenaBounds bounds)
{
    internal virtual void ObserveFrame(EncounterContext context) { }
    internal virtual void ObserveEffect(EncounterContext context, MechanicEventActionEffect effect) { }
    internal virtual ulong DisplacementForecastActor(MechanicEventActionEffect effect) => effect.CasterId;
    internal virtual ExecutionRestrictions Restrictions(EncounterContext context) => ExecutionRestrictions.None;

    protected WPos Center { get; set; } = center;
    protected ArenaBounds Bounds { get; set; } = bounds;
    private readonly Dictionary<ulong, EncounterCast> _casts = [];
    private readonly Dictionary<ulong, uint> _ended = [];
    protected IEnumerable<EncounterCast> Casts => _casts.Values;
    protected virtual void CastStarted(EncounterContext context, in EncounterCast cast) { }
    protected virtual void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime time) { }

    protected virtual void FrameEnded(EncounterContext context) { }

    internal void Apply(EncounterContext context)
    {
        foreach (var signal in context.Frame.Events)
        {
            var time = signal.ObservedAt == default ? context.Frame.Now : signal.ObservedAt;
            switch (signal)
            {
                case EncounterCastStarted started when started.Cast.IsSpell && context.Actor(started.ActorId) is { } caster:
                    _ended.Remove(caster.EntityId);
                    Start(context, caster, started.Cast, time);
                    break;
                case EncounterCastCancelled cancel:
                    EndCast(cancel.ActorId, cancel.ActionId);
                    break;
                case MechanicEventActionEffect effect when effect.ActionType == 1:
                    EndCast(effect.CasterId, effect.ActionId);
                    break;
            }
            Observe(context, signal, time);
        }

        // A module can be acquired mid-cast. Sampled cast progress only seeds a
        // missing start. The packet timestamp wins for the ordinary path.
        // An enemy can start and finish a cast at zero HP (e.g. Orthos
        // Drone). A matching active CastInfo still identifies a live spell.
        foreach (var actor in context.Frame.Actors)
        {
            if (actor.Cast is not { IsSpell: true } spell || actor.IsAlly) continue;
            if (!_casts.TryGetValue(actor.EntityId, out var current) || current.Action != spell.ActionId && current.ObservedCasting)
            {
                if (current != null) RetireCast(context, current);
                if (_ended.GetValueOrDefault(actor.EntityId) != spell.ActionId)
                {
                    Start(context, actor, spell, context.Frame.Now.AddSeconds(-spell.ElapsedTime));
                    _casts[actor.EntityId].ObservedCasting = true;
                }
            }
            else if (current.Action == spell.ActionId)
                current.ObservedCasting = true;
        }
        foreach (var pair in _ended)
            if (context.Actor(pair.Key)?.Cast?.ActionId != pair.Value) _ended.Remove(pair.Key);
        foreach (var pair in _casts)
        {
            var caster = context.Actor(pair.Key);
            var cast = pair.Value;
            // Keep only the handoff between the nominal cast end and the
            // existing completion deadline when CastInfo disappears first.
            if (caster is { IsDead: false, Cast: null } && cast.TerrainForecast is { } terrain &&
                context.Frame.Now >= terrain.Hazard.Activation && context.Frame.Now < cast.Finish) continue;
            if (caster == null || caster.Cast?.ActionId != cast.Action &&
                (caster.IsDead || cast.ObservedCasting || context.Frame.Now > cast.Finish))
                RetireCast(context, cast);
        }
        FrameEnded(context);
    }

    private void Start(EncounterContext context, MechanicActorSnapshot caster, MechanicCastSnapshot spell, DateTime at)
    {
        // NPC cast packets omit the last 0.3 seconds of the visible cast.
        var cast = new EncounterCast(caster.EntityId, caster.OID, spell, new(caster.Position.X, caster.Position.Z),
            at, at.AddSeconds(spell.TotalTime + .3));
        _casts[caster.EntityId] = cast;
        CastStarted(context, cast);
    }

    private void RetireCast(EncounterContext context, EncounterCast cast)
    {
        _casts.Remove(cast.Caster);
        if (context.Frame.Now < cast.Finish)
            Observe(context, new EncounterCastCancelled(cast.Caster, cast.Action), context.Frame.Now);
    }

    private void EndCast(ulong source, uint action)
    {
        if (_casts.TryGetValue(source, out var cast) && cast.Action == action)
        {
            _ended[source] = action;
            _casts.Remove(source);
        }
    }

    internal virtual EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var impacts = new List<EncounterHazard>();
        var motions = new List<KnockbackPrediction>();
        foreach (var cast in Casts)
        {
            if (cast.Impact is { } impact) impacts.Add(impact);
            if (cast.Displacement is { } motion && !Immune(context, motion))
            {
                if (motion.OriginFollowsCaster && context.Actor(cast.Caster) is { } source)
                    motion = motion with { Source = motion.Source with { Origin = EncounterChaseSequence.Position(source) } };
                motions.Add(motion);
            }
        }
        motions.Sort((a, b) => a.Source.Activation.CompareTo(b.Source.Activation));
        return Snapshot(context, impacts.ToArray()) with { Knockbacks = motions.ToArray() };
    }

    protected static bool Immune(EncounterContext context, KnockbackPrediction motion)
    {
        if (motion.Source.IgnoreImmunes) return false;
        return ImmuneThrough(context.Player!, motion.Source.Activation, context.Frame.Now);
    }

    protected static bool ImmuneThrough(MechanicActorSnapshot player, DateTime activation, DateTime now)
    {
        foreach (var status in player.Statuses)
            if (status.Id is 3054 or 160 or 1209 or 1722 or 2663 or 2345 &&
                (status.RemainingSeconds == 0 || now.AddSeconds(Math.Abs(status.RemainingSeconds)) > activation))
                return true;
        return false;
    }

    protected EncounterHintState PrioritizeAdd(EncounterContext context, uint oid)
    {
        var target = context.Boss!;
        foreach (var a in context.Frame.Actors)
            if (a.OID == oid && a.IsTargetable && !a.IsDead) { target = a; break; }
        return EncounterHintState.Empty with { ModuleName = GetType().Name, HasTargetDirective = true, PreferredTargetId = target.EntityId,
            AttackTarget = target.IsTargetable && !target.IsDead ? new(target.EntityId, target.Position, target.HitboxRadius) : null };
    }

    internal EncounterPlanningSnapshot Snapshot(EncounterContext context, EncounterHazard[] hazards)
    {
        var boss = context.Boss!;
        return new(context.Frame.Territory, boss.EntityId, boss.OID, context.Frame.Now, boss.Position,
            boss.HitboxRadius, boss.IsTargetable, boss.IsDead, Center, Bounds, hazards, [], [], [])
        { Displacement = context.Frame.Displacement, Hints = EncounterHintState.Empty with { ModuleName = GetType().Name,
                PreferredTargetId = boss.IsTargetable && !boss.IsDead ? boss.EntityId : 0,
                AttackTarget = boss.IsTargetable && !boss.IsDead ? new(boss.EntityId, boss.Position, boss.HitboxRadius) : null } };
    }
}

public sealed class EncounterContext
{
    private readonly Dictionary<ulong, MechanicActorSnapshot> _actors = [];
    private EncounterModule? _module;
    private EncounterModule? _ordinary;
    private (ushort Zone, ulong Player, ulong Boss) _identity;
    internal EncounterWorldFrame Frame { get; private set; } = null!;
    internal MechanicActorSnapshot? Boss { get; private set; }
    public DisplacementTimingTracker Displacements { get; } = new();
    private readonly Dictionary<Type, object> _areaState = new();
    internal T AreaState<T>() where T : class, new() =>
        _areaState.TryGetValue(typeof(T), out var state) ? (T)state : (T)(_areaState[typeof(T)] = new T());
    public EncounterStrategyConfig? Strategy { get; init; }
    public string? AreaModuleName => _ordinary?.GetType().Name;
    public ulong BossId => Boss?.EntityId ?? 0;
    public bool OrdinaryActive => _ordinary != null;
    public bool Active { get; private set; }
    internal MechanicActorSnapshot? Player { get; private set; }
    internal MechanicActorSnapshot? Actor(ulong id) => _actors.GetValueOrDefault(id);

    public void Update(EncounterWorldFrame frame)
    {
        if (_identity.Zone != frame.Territory) _areaState.Clear();
        Frame = frame;
        _actors.Clear();
        Boss = null;
        foreach (var actor in frame.Actors)
        {
            _actors[actor.EntityId] = actor;
            if (EncounterCatalog.Supports(frame.Territory, actor.OID) &&
                (Boss == null || Boss.IsDead && !actor.IsDead || !Boss.InCombat && actor.InCombat && !actor.IsDead))
                Boss = actor;
        }
        Player = Actor(frame.LocalPlayerId);
        var identity = (frame.Territory, frame.LocalPlayerId, Boss?.EntityId ?? 0);
        if (identity != _identity)
        {
            _identity = identity;
            Active = false;
            _module = null;
            _ordinary = null;
        }
        if (Active && (Boss == null || Boss.IsDead || Player == null || Player.IsDead || !Boss.InCombat && !Player.InCombat))
        {
            Active = false;
            _module = null;
        }
        if (_module == null && Boss != null && Player != null) _module = EncounterCatalog.Create(Boss.OID);
        if (Boss is { IsDead: false, IsTargetable: true, InCombat: true }) Active = true;
        if (Boss == null || Boss.IsDead || Player == null || Player.IsDead) Active = false;
        Displacements.ObserveFrame(frame, frame.Now);
        _module?.ObserveFrame(this);
        if (Player != null)
        {
            foreach (var signal in frame.Events)
                if (signal is MechanicEventActionEffect effect && Actor(effect.CasterId) is { } caster)
                {
                    _module?.ObserveEffect(this, effect);
                    KnockbackMotionData.Observe(effect);
                    Displacements.ObserveEffect(effect, caster, EncounterChaseSequence.Position(Player).ToVec2(),
                        _module?.DisplacementForecastActor(effect) ?? effect.CasterId);
                }
        }
        if (_module != null && Player is { IsDead: false }) _module.Apply(this);
        if (_module == null && Player != null)
            (_ordinary ??= EncounterCatalog.CreateArea(frame.ContentFinderConditionId))?.Apply(this);
    }

    public ExecutionRestrictions Restrictions(EncounterHintState? hints)
    {
        if (Player == null || Player.IsDead || (_module == null && _ordinary == null)) return ExecutionRestrictions.None;
        var restrictions = (_module?.Restrictions(this) ?? ExecutionRestrictions.None)
            | (_ordinary?.Restrictions(this) ?? ExecutionRestrictions.None);
        foreach (var status in Player.Statuses) restrictions |= MechanicExecutionState.ForStatus(status.Id);
        if (hints?.ForceCancelCast == true) restrictions |= ExecutionRestrictions.CancelCast;
        if (hints != null && hints.ModeActive(Frame.Now))
            restrictions |= hints.Mode switch
            {
                EncounterMovementMode.Pyretic => ExecutionRestrictions.StopAll,
                EncounterMovementMode.NoMovement => ExecutionRestrictions.Movement,
                _ => ExecutionRestrictions.None
            };
        return restrictions;
    }

    public EncounterPlanningSnapshot? CaptureOrdinary()
    {
        if (_module != null || Player == null || _ordinary == null) return null;
        var snapshot = _ordinary.Capture(this);
        return snapshot.Hazards.Length > 0 || snapshot.Hints is { ForbiddenDirections.Length: > 0 } ? snapshot : null;
    }

    public EncounterPlanningSnapshot? Capture()
    {
        if (Player == null || _module == null) return null;
        if (!Active) return _module.Snapshot(this, []);
        var snapshot = _module.Capture(this);
        var motion = Displacements.Capture(snapshot, Frame.PendingDisplacements);
        return snapshot with { Knockbacks = motion.Forecasts, Displacement = motion.Current };
    }
}

public sealed record EncounterStrategyConfig(string? Role, string? Variant);
