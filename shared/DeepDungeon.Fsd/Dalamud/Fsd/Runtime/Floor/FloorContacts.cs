using System;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Coord;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

/// <summary>Only continuous physical contact survives a frame. Completion needs a
/// scan taken after dwell, at the same site, or the actual hoard reveal.</summary>
internal sealed class ProbeContact
{
    private float _seconds;
    private long? _sequence;

    internal void Reset() { _seconds = 0; _sequence = null; }

    internal WorkResult Update(NavigationSurface nav, TravelProgress travel, in ObjectiveSite site,
        Vector3 player, FloorObjectEvidenceSnapshot? evidence, float dt, bool revealed)
    {
        bool exact = site.Kind is ObjectiveSiteKind.Hoard or ObjectiveSiteKind.HoardIndicator;
        if (exact && revealed) return WorkResult.Completed;
        bool room = site.Kind is ObjectiveSiteKind.RoomProbe or ObjectiveSiteKind.PassageSearch;
        var range = new NavigationRange(room ? 2.5f : 1.4f);
        var receipt = nav.GoTo(site.Position, range.Radius);
        if (travel.Observe(receipt, dt, 6, Vector3.Distance(player, site.Position)) is { } failed)
            return WorkResult.Failed(failed);
        if (!range.HasArrived(player, site.Position) || !receipt.OwnsMovement)
        {
            Reset();
            return WorkResult.Travel(travel);
        }
        if (receipt.Arrived) _seconds += dt;
        if (_seconds >= (room ? 1f : 3f))
        {
            _sequence ??= evidence?.RefreshSequence ?? -1;
            if (!exact && evidence is { Available: true, PlayerPosition: { } observed } &&
                evidence.RefreshSequence > _sequence && range.HasArrived(observed, site.Position))
                return WorkResult.Completed;
            if (_seconds >= 30) return WorkResult.Failed(FailureKind.ObservationUnavailable);
        }
        return _seconds > 0 ? WorkResult.Wait(exact ? "hoard-reveal" : "probe-scan", _seconds, true)
            : WorkResult.Travel(travel);
    }
}

internal sealed class PassageContact
{
    private static readonly NavigationRange Trigger = new(1.5f);
    private float _seconds;
    private long? _missingSince;
    private bool _entered;

    internal void Reset() { _seconds = 0; _missingSince = null; _entered = false; }

    internal WorkResult Update(NavigationSurface nav, TravelProgress travel, in ObjectiveSite site,
        Vector3 player, FloorObjectEvidenceSnapshot? evidence, bool inCombat, float dt,
        Vector3? center, Vector3 walking)
    {
        Vector3? actor = null;
        if (evidence is { Available: true })
            foreach (var obj in evidence.PassageActors)
            {
                if (obj.GameObjectId != site.ActorId) continue;
                if (NativePassageAvailability.IsRemoved(obj.BaseId, obj.SharedTimelineState))
                    return WorkResult.Failed(FailureKind.PassageRemoved);
                if (NativePassageAvailability.IsAvailable(obj.BaseId, obj.SharedTimelineState))
                    actor = obj.Position;
                break;
            }

        var receipt = travel.Approach(nav, player, walking, NavigationRange.MovementTolerance, center);
        if (travel.Observe(receipt, dt, 8, Vector3.Distance(player, walking), center.HasValue) is { } failed)
            return WorkResult.Failed(failed);
        return Observe(travel, receipt, player, actor, walking, evidence is { Available: true } ? evidence.RefreshSequence : null,
            inCombat, dt);
    }

    internal WorkResult Observe(TravelProgress travel, in NavigationReceipt receipt, Vector3 player,
        Vector3? actor, Vector3 walking, long? sequence, bool inCombat, float dt)
    {
        if (!receipt.OwnsMovement || !Trigger.Contains(player, actor ?? walking))
        {
            Reset();
            return WorkResult.Travel(travel);
        }
        if (!_entered && !receipt.Arrived) return WorkResult.Travel(travel);
        _entered = true;
        if (inCombat || receipt.Status == NavigationStatus.Blocked || receipt.HazardIntervening)
            return WorkResult.Wait("passage-clear", _seconds, true);

        // Time spent observing an absent beacon cannot count as time on a live one.
        bool previouslyMissing = _missingSince.HasValue;
        if (previouslyMissing != (actor == null)) _seconds = 0;
        _seconds += dt;
        if (actor.HasValue)
        {
            _missingSince = null;
            if (_seconds >= 8) return WorkResult.Failed(FailureKind.PassageNoTransfer);
        }
        else
        {
            _missingSince ??= sequence ?? -1;
            if (_seconds >= 8 && sequence > _missingSince)
                return WorkResult.Failed(FailureKind.PassageUnobserved);
            if (_seconds >= 30) return WorkResult.Failed(FailureKind.ObservationUnavailable);
        }
        return WorkResult.Wait(actor.HasValue ? "floor-change" : "passage-observation", _seconds, true);
    }
}

internal sealed class QuotaSearch
{
    private QuotaSearchRoom? _room;
    private TravelProgress? _travel;
    private float _seconds;
    private long _nextSearch;

    internal void BreakContact() => _seconds = 0;
    internal void Reset() { _room = null; _travel = null; BreakContact(); }

    internal WorkResult Update(SiteSearchBoundary search, NavigationSurface nav, Vector3 player, float dt)
    {
        if (!_room.HasValue && Environment.TickCount64 >= _nextSearch)
        {
            _nextSearch = Environment.TickCount64 + 500;
            var result = search.NextQuotaSearchRoom(player);
            _room = result.Room;
            if (result.Available) _seconds = 0;
        }
        if (_room is not { } room)
        {
            var idle = nav.AvoidOnly();
            if (!idle.HazardIntervening && idle.Status != NavigationStatus.Blocked && !Gameplay.Dalamud.Movement.UserMovementInput.IsActive)
                _seconds += dt;
            // A normal patrol wrap clears this on the next 500 ms rescan.
            return _seconds >= 30 ? WorkResult.Failed(FailureKind.ObservationUnavailable)
                : WorkResult.Wait("quota-room-rescan-or-spawn", _seconds);
        }
        _travel ??= new(room.RoomIndex);
        var receipt = nav.GoTo(room.Center, 2.5f);
        _seconds = receipt.Arrived ? _seconds + dt : 0;
        if (_seconds < 1 && _travel.Observe(receipt, dt, 4, Vector3.Distance(player, room.Center)) == null)
            return WorkResult.Travel(_travel);
        search.CompleteQuotaSearchRoom(room.RoomIndex, _seconds >= 1);
        Reset();
        return WorkResult.Wait("next-quota-room");
    }
}
