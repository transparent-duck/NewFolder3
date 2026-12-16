using PreEcho.Geometry;

namespace PreEcho;

internal sealed class DeepDungeonFloorEncounter : EncounterModule
{
    private static readonly ArenaBounds LocalBounds = new ArenaBoundsSquare(30);
    private readonly CastStatusHandoff _heat = new(43322, 960, ExecutionRestrictions.StopAll);
    internal override ExecutionRestrictions Restrictions(EncounterContext context) => _heat.Current(context);
    private readonly Dictionary<ulong, (AOEShape Shape, int Remaining, DateTime Expires)> _followups = [];
    private readonly Dictionary<ulong, (uint Action, AOEShape Shape, bool FollowTarget)> _gazes = [];

    internal DeepDungeonFloorEncounter() : base(default, LocalBounds) { }
    internal static bool Supports(ushort content) => content is >= 174 and <= 178 or >= 204 and <= 218 or >= 540 and <= 549
        or >= 897 and <= 906 or >= 1032 and <= 1041;

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        if (context.Actor(cast.Caster) is not { ObjectKind: 2, SubKind: 5 or 11, IsAlly: false } actor) return;
        _heat.Start(cast);
        _gazes.Remove(cast.Caster);
        if (cast.Action is 6365 or 27503 or 33626) return;
        AOEShape? gaze = cast.Action switch
        {
            6351 => new AOEShapeCircle(100), 6953 or 12442 => new AOEShapeCircle(30),
            6356 => new AOEShapeCone(8.2f, 45.Degrees()), 12174 => new AOEShapeCircle(25),
            12322 or 12357 => new AOEShapeCircle(35), 12261 or 12416 => new AOEShapeCircle(40), _ => null
        };
        if (gaze != null)
        {
            _gazes[cast.Caster] = (cast.Action, gaze, false);
            return;
        }
        // Replace the Inhale prediction with the actual sneeze direction and snapshot time.
        if (cast.Action == 32749) _followups.Remove(cast.Caster);
        AOEShape? explicitShape = cast.Action switch
        {
            12415 => new AOEShapeDonut(9.5f, 41), 12432 => new AOEShapeDonut(8, 30),
            32444 or 32910 => new AOEShapeDonut(8, 30), // The Dragon's Voice
            32979 => new AOEShapeDonut(8, 44), // Electric Cachexia
            33186 => new AOEShapeDonut(8, 60), // Electric Whorl, circle cast with gl_sircle_6008tf
            32876 => new AOEShapeDonut(8, 40), // Ring Cannon, omen gl_sircle_4008_y10at
            32749 => new AOEShapeCone(6, 45.Degrees()), // Moldy Sneeze has no cone omen.
            42091 => new AOEShapeDonutSector(3, 30, 135.Degrees()), 44758 => new AOEShapeDonut(5, 60),
            44732 => new AOEShapeDonut(5, 30), 41427 => new AOEShapeCircle(15),
            42523 => new AOEShapeCircle(45), 43133 => new AOEShapeCircle(46), _ => null
        };
        if (explicitShape != null) { cast.BindImpact(explicitShape.Distance(cast.Location, cast.Rotation)); return; }
        var shape = LuminaTelegraphReader.Read(cast.Action, actor.HitboxRadius, out var charge, out var tableGaze);
        if (shape == null) return;
        if (tableGaze) _gazes[cast.Caster] = (cast.Action, shape, true);
        else if (charge) cast.BindCharge(cast.Origin, ((AOEShapeRect)shape).HalfWidth);
        else cast.BindImpact(shape.Distance(cast.Location, cast.Rotation));
    }

    protected override void Observe(EncounterContext context, EncounterEvent signal, DateTime time)
    {
        _heat.Observe(signal, time);
        if (signal is EncounterActorRemoved removed)
        {
            _followups.Remove(removed.ActorId);
            _gazes.Remove(removed.ActorId);
        }
        if (signal is not ActionResolution { ActionType: 1 } effect) return;
        AOEShape? shape = effect.ActionId switch
        {
            // Sewer Water immediately sweeps the opposite half after the first hit.
            32491 => new AOEShapeCone(12, 90.Degrees(), 180.Degrees()),
            32492 => new AOEShapeCone(12, 90.Degrees()),
            32748 => new AOEShapeCone(6, 45.Degrees()), // Inhale -> Moldy Sneeze
            42748 => new AOEShapeCircle(10), 42578 => new AOEShapeDonut(10, 40), 42516 => new AOEShapeDonut(5, 10),
            42214 => new AOEShapeCone(30, 90.Degrees(), 90.Degrees()), 42216 => new AOEShapeCone(30, 90.Degrees(), (-90).Degrees()),
            44759 => new AOEShapeCone(8, 90.Degrees()), _ => null
        };
        if (shape != null)
        {
            var flurry = effect.ActionId == 44759;
            _followups[effect.CasterId] = (shape, flurry ? 3 : 1, time.AddSeconds(flurry ? 8 : 4));
        }
        if (effect.ActionId is 32493 or 32494 or 32749 or 42746 or 42749 or 42517 or 42215 or 42217 or 44760 &&
            _followups.TryGetValue(effect.CasterId, out var entry))
        {
            if (entry.Remaining <= 1) _followups.Remove(effect.CasterId);
            else _followups[effect.CasterId] = (entry.Shape, entry.Remaining - 1, entry.Expires);
        }
    }

    internal override EncounterPlanningSnapshot Capture(EncounterContext context)
    {
        var player = context.LocalPlayer;
        var feet = EncounterChaseSequence.Position(player);
        var hazards = new List<EncounterHazard>();
        var gazes = new List<(Angle, Angle, DateTime)>();
        Angle? lockedFacing = null;
        DateTime facingExpire = default;
        foreach (var cast in Casts)
        {
            if (cast.CaptureImpact(context.Actor(cast.Caster)) is { } impact && (cast.Action != 41427 || !ImmuneThrough(player, cast.Finish, context.Frame.Now)))
                hazards.Add(impact);
            if (!_gazes.TryGetValue(cast.Caster, out var gaze) || gaze.Action != cast.Action || context.Actor(cast.Caster) is not { } actor) continue;
            var source = gaze.FollowTarget ? context.Actor(cast.Spell.TargetId) : actor;
            var origin = source == null ? cast.Location : EncounterChaseSequence.Position(source.Value);
            if (!gaze.Shape.Check(feet, origin, cast.Rotation)) continue;
            gazes.Add((Angle.FromDirection(origin - feet), 45.Degrees(), cast.Finish));
            // In Orthos the earliest in-range gaze controls facing, even
            // when another enemy is targeted or the caster is not in combat.
            if (context.Frame.ContentFinderConditionId is >= 897 and <= 906 &&
                (lockedFacing == null || cast.Finish < facingExpire))
            {
                lockedFacing = Angle.FromDirection(feet - origin);
                facingExpire = cast.Finish;
            }
        }
        foreach (var (id, entry) in _followups)
            if (entry.Expires <= context.Frame.Now || context.Actor(id) is not { IsDead: false })
                _followups.Remove(id);
            else if (context.Actor(id) is { } source)
                hazards.Add(new(entry.Shape.Distance(EncounterChaseSequence.Position(source).Quantized(), source.Rotation.Radians()),
                    default, EncounterHazardKind.Persistent, id));
        foreach (ref readonly var a in context.Frame.Actors)
            if (a.OID == 0x491B && !a.IsDead && a.TargetId == player.EntityId && (a.Cast == null || a.Cast.TotalTime - a.Cast.ElapsedTime < 1))
                hazards.Add(new(new SDCircle(EncounterChaseSequence.Position(a), a.HitboxRadius + 5.5f), default, EncounterHazardKind.Persistent, a.EntityId));
        var center = feet.Rounded(15);
        // Remote casts (e.g. Orthos Noise) need not interrupt a spatial route.
        // Recheck against the moving local window every capture. Keep the full
        // set for mixed mechanics, which can expand the search beyond it.
        if (hazards.Count > 0 && AllOutsideWindow(hazards, center)) hazards.Clear();
        return new(context.Frame.Territory, 0, 0, context.Frame.Now, default, 0, false, false, center, LocalBounds, hazards.ToArray(), [], [], [])
        { UsesDutyTerrain = true, Hints = EncounterHintState.Empty with
            { ForbiddenDirections = gazes.ToArray(), LockedFacing = lockedFacing, FacingExpire = facingExpire } };
    }

    private static bool AllOutsideWindow(List<EncounterHazard> hazards, WPos center)
    {
        foreach (var hazard in hazards)
        {
            if (hazard is not { Kind: EncounterHazardKind.Impact, Shape: SDCircle circle }) return false;
            var closest = center + LocalBounds.ClampToBounds(circle.Center - center);
            if (circle.Distance(closest) <= hazard.ClearanceMargin + EncounterHazardRules.PreferredImpactClearance
                + NavigationRange.MovementTolerance) return false;
        }
        return true;
    }
}
