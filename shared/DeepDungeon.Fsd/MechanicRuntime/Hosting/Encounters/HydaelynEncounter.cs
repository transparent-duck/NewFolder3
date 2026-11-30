using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class HydaelynEncounter() : EncounterModule(new(100, 100),
    new ArenaBoundsCustom([new Polygon(new(100, 100), 20, 48)]))
{
    private readonly LightwaveForecast _waves = new();
    private readonly List<EncounterHazard> _refulgence = [];
    private EncounterHazard? _weapon;
    private DateTime _mantleAt;
    private ulong _echoTarget;
    private DateTime _echoAt;
    private int _echoCount;

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        switch (cast.Action)
        {
            case 26062:
                var charge = cast.Location - cast.Origin;
                cast.BindImpact(new SDRect(cast.Origin.Quantized(), Angle.FromDirection(charge), charge.Length(), 0, 3));
                break;
            case 26063: cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 45, 0, 3)); break;
            case 26060: cast.BindImpact(new SDRect(cast.Location, cast.Rotation, 45, 0, 15)); break;
        }
    }

    protected override void Observe(EncounterContext context, MechanicFeedEvent signal, DateTime at)
    {
        switch (signal)
        {
            case EncounterStatusChanged { Status.Id: 2273 } change when context.Actor(change.ActorId) is { } actor:
                if (_mantleAt != default) SetWeapon(actor);
                break;
            case MechanicEventIcon { IconId: 305 } echo:
                _echoTarget = echo.SourceId;
                _echoAt = at.AddSeconds(5);
                _echoCount = 0;
                break;
            case EncounterActorSpawned { Actor.OID: 0x1EB24C or 0x1EB24D } spawn:
                bool hexagon = spawn.Actor.OID == 0x1EB24C;
                var axis = Center + (hexagon ? 17 : 8) * spawn.Actor.Rotation.Radians().ToDirection();
                if (hexagon) AddCircle(Center.Quantized());
                for (var i = 1; i <= (hexagon ? 6 : 3); ++i)
                    AddCircle(WPos.RotateAroundOrigin(hexagon ? i * 60 : i * 120 - 60, Center, axis.Quantized()));
                void AddCircle(WPos pos) => _refulgence.Add(new(new SDCircle(pos, 6), at.AddSeconds(7.6),
                    EncounterHazardKind.Impact, spawn.Actor.EntityId, true) { ActionId = 26061 });
                break;
            case EncounterActorRemoved removed:
                _waves.Remove(removed.ActorId);
                break;
            case MechanicEventActionEffect { ActionType: 1 } effect:
                switch (effect.ActionId)
                {
                    case 26058 when context.Actor(effect.CasterId) is { } caster:
                        _waves.PulseObserved(caster.EntityId, EncounterChaseSequence.Position(caster), caster.Rotation.Radians(), at);
                        break;
                    case 27660 when context.Actor(effect.CasterId) is { } mantle:
                        _mantleAt = at;
                        SetWeapon(mantle);
                        break;
                    case 26055 or 26056 or 26255:
                        _weapon = null;
                        _mantleAt = default;
                        break;
                    case 26061: _refulgence.Clear(); break;
                    case 26065 when ++_echoCount >= 5: _echoTarget = 0; break;
                }
                break;
        }
    }

    private void SetWeapon(MechanicActorSnapshot actor)
    {
        // The switch animation starts the delay. A subsequent status update
        // identifies the weapon without moving its resolution clock.
        var extra = actor.Statuses.FirstOrDefault(s => s.Id == 2273)?.Extra;
        var origin = EncounterChaseSequence.Position(actor).Quantized();
        var (shape, seconds, action) = extra switch
        {
            0x1b4 => ((ShapeDistance)new SDCircle(origin, 10), 6.29, 26055u),
            0x1b5 => (new SDDonut(origin, 5, 40), 6.29, 26056u),
            _ => (new SDCross(origin, actor.Rotation.Radians(), 40, 5), 7.09, 26255u)
        };
        _weapon = new(shape, _mantleAt.AddSeconds(seconds), EncounterHazardKind.Impact, actor.EntityId, true) { ActionId = action };
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var basic = base.Capture(context);
        var zones = new List<EncounterHazard>(basic.Hazards);
        zones.AddRange(_refulgence);
        _waves.Capture(zones, context.Frame.Now);
        if (_weapon is { } weapon) zones.Add(weapon);
        var party = context.Frame.Party.Select(p => context.Actor(p.InstanceId)).OfType<MechanicActorSnapshot>().Where(p => !p.IsDead).ToArray();
        var goals = new List<StackPositionGoal>();
        var spread = Casts.Where(c => c.Action == 27738).Select(c => c.Spell.TargetId).ToHashSet();
        foreach (var cast in Casts)
        {
            if (context.Actor(cast.Spell.TargetId) is not { } target) continue;
            var pos = EncounterChaseSequence.Position(target);
            var self = target.EntityId == context.Frame.LocalPlayerId;
            switch (cast.Action)
            {
                case 27737: Stack(target, cast.Finish); break;
                case 27738 when party.Length > 1:
                    if (!self) zones.Add(new(new SDCircle(pos.Quantized(), 6), cast.Finish, EncounterHazardKind.Impact, cast.Caster) { ActionId = 27738 });
                    else foreach (var member in party)
                        if (!spread.Contains(member.EntityId))
                            zones.Add(new(new SDCircle(EncounterChaseSequence.Position(member).Quantized(), 6), cast.Finish,
                                EncounterHazardKind.Impact, cast.Caster) { ActionId = 27738 });
                    break;
                case 26070:
                    if (!self) zones.Add(new(IsTank(context.Player!) ? new SDInvertedCircle(pos, 4) : new SDCircle(pos, 4), cast.Finish, EncounterHazardKind.Impact));
                    else foreach (var member in party)
                        if (member.EntityId != target.EntityId && !IsTank(member))
                            zones.Add(new(new SDCircle(EncounterChaseSequence.Position(member), 4), cast.Finish, EncounterHazardKind.Impact));
                    break;
                case 26069 when !self:
                    zones.Add(new(new AOEShapeCone(40, 45.Degrees()).Distance(cast.Origin, Angle.FromDirection(pos - cast.Origin)), cast.Finish,
                        EncounterHazardKind.Impact, cast.Caster) { ActionId = 26069 });
                    break;
            }
        }
        if (_echoTarget != 0 && context.Actor(_echoTarget) is { IsDead: false } echo) Stack(echo, _echoAt);
        var hints = basic.Hints! with { StackGoals = goals.ToArray() };
        return basic with { Hazards = zones.ToArray(), Hints = hints };

        void Stack(MechanicActorSnapshot target, DateTime at)
        {
            if (party.Length < 2) return;
            if (target.EntityId == context.Frame.LocalPlayerId)
            {
                var members = party.Where(p => p.EntityId != target.EntityId && !spread.Contains(p.EntityId)).Select(EncounterChaseSequence.Position).ToArray();
                if (members.Length == 0) return;
                goals.Add(new(members, 6, 8, at, true));
                zones.Add(new(new SDIntersection(members.Select(p => (ShapeDistance)new SDInvertedCircle(p, 3)).ToArray()), at, EncounterHazardKind.Impact));
            }
            else
            {
                var pos = EncounterChaseSequence.Position(target).Quantized();
                goals.Add(new([pos], 6, 8, at, false));
                zones.Add(new(new SDInvertedCircle(pos, 6), at, EncounterHazardKind.Impact));
            }
        }
    }

    private static bool IsTank(MechanicActorSnapshot actor) => actor.ClassJobId is 1 or 3 or 19 or 21 or 32 or 37;
}
