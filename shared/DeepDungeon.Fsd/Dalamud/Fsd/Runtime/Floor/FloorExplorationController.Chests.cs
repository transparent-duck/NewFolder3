using System;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Coord;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class FloorExplorationController
{
    private readonly ChestAttempts _bandedAttempts = new();
    // The selected site can change before a dispatched item resolves.
    private (PendingFloorItemUse Request, SiteWorkToken Token, ObjectiveSite Site)? _reliefOrigin;

    private WorkResult WorkChest(in ObjectiveSite site, Vector3 player, FloorObjectEvidenceSnapshot? evidence,
        TravelProgress travel, float dt, DateTime now)
    {
        var floor = _siteSearch!.Floor;
        var ledger = floor.ChestLedger;
        var nav = _navigation!;
        ChestEntry? entry = null;
        if (site.Kind == ObjectiveSiteKind.BandedHoard)
        {
            if (floor.HoardProjection.Fact == HoardFact.Acquired) return WorkResult.Completed;
        }
        else
        {
            if (!ledger.Entries.TryGetValue((uint)site.ActorId, out entry))
                return new(SiteWorkOutcome.Cancelled);
            if (entry.Resolved) return WorkResult.Completed;
            if (entry.CapacityBlocked || entry.Kind == FloorChestKind.Silver && !FsdChestInteraction.SilverSafe)
                return new(SiteWorkOutcome.PolicySkipped);
        }

        var attempts = entry?.Attempts ?? _bandedAttempts;
        FloorObjectEvidence? seen = null;
        if (evidence is { Available: true })
        {
            if (entry != null && entry.SeenSequence == evidence.RefreshSequence) seen = entry.Object;
            if (entry == null && evidence.BandedChests.Count > 0) seen = evidence.BandedChests[0];
        }
        if (seen is not { IsTargetable: true } target)
        {
            var point = entry?.Position ?? floor.ObservedBandedChest?.Position ?? floor.ExactHoardPosition ?? site.Position;
            var approach = nav.GoTo(point, entry == null ? 3f : _chests!.Range.Radius);
            if (travel.Observe(approach, dt, 6, Vector3.Distance(player, point)) is { } reason)
                return WorkResult.Failed(reason);
            if (approach.Arrived && !approach.HazardIntervening && (attempts.MissingSeconds += dt) >= ChestAttempts.Limit)
                return WorkResult.Failed(FailureKind.ObservationUnavailable);
            return approach.Arrived ? WorkResult.Wait("chest-observation", attempts.MissingSeconds)
                : WorkResult.Travel(travel);
        }

        attempts.MissingSeconds = 0;
        if (attempts.ReplySeconds >= ChestAttempts.Limit)
            return WorkResult.Failed(FailureKind.InteractionUnconfirmed);
        var receipt = _chests!.Approach(nav, target, attempts);
        if (travel.Observe(receipt, dt, 6, Vector3.Distance(player, target.Position)) is { } failed)
            return attempts.AlternateFrom.HasValue && failed == FailureKind.Unreachable
                ? WorkResult.Failed(FailureKind.InteractionUnconfirmed)
                : WorkResult.Failed(failed, receipt.Exhaustion);

        bool pending = _chests.Awaiting(attempts);
        if (!receipt.Arrived || receipt.HazardIntervening || MechanicExecutionState.ActionsBlocked)
            return pending ? WorkResult.Wait("chest-reply", attempts.ReplySeconds, true) : WorkResult.Travel(travel);

        if (entry != null)
        {
            var before = ItemUse.Pending;
            var relief = ResolveCoordChestOvercap(entry);
            if (before == null && ItemUse.Pending is { } request)
                _reliefOrigin = (request, _executing, site);
            if (relief == ChestOvercapProgress.PolicySkipped) return new(SiteWorkOutcome.PolicySkipped);
            if (relief == ChestOvercapProgress.Waiting)
            {
                // A dispatched item has its own confirmation and retry policy.
                if (ItemUse.Pending != null) return WorkResult.Wait("inventory-change", protect: true);
                entry.InventoryWait += dt;
                return entry.InventoryWait >= ChestAttempts.Limit
                    ? WorkResult.Failed(FailureKind.InventoryUnconfirmed)
                    : WorkResult.Wait("inventory-dispatch", entry.InventoryWait, true);
            }
            if (ledger.LastDispatch is { } last && last.Kind == entry.Kind && last.EntityId != entry.EntityId &&
                now - last.DispatchedAtUtc <= FloorChestLedger.ReplyWindow) return WorkResult.Wait("prior-chest-reply");
        }

        if (!_chests.RetryDue(attempts, now))
            return WorkResult.Wait(pending ? "chest-reply" : "chest-retry", attempts.ReplySeconds, pending);
        if (_chests.TryDispatch(target, entry?.Kind, now, attempts, evidence!.RefreshSequence, ledger) || pending)
            return WorkResult.Wait(attempts.LastBlock ?? "chest-reply", attempts.ReplySeconds, true);
        attempts.BlockedSeconds += dt;
        return attempts.BlockedSeconds >= ChestAttempts.Limit
            ? WorkResult.Failed(FailureKind.Blocked)
            : WorkResult.Wait(attempts.LastBlock ?? "chest-dispatch", attempts.BlockedSeconds);
    }
}
