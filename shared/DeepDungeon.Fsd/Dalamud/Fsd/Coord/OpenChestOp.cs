using System;
using DeepDungeon.Fsd.Core;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Runtime.Floor;
using MasterPlayer.MechanicRuntime;

namespace DeepDungeon.Fsd.Dalamud.Coord;

internal sealed class OpenChestOp(uint entityId, FloorChestLedger ledger, Vector3 position)
    : FloorOperation(FloorObjectiveKind.OpenPlannedChest, 10, 6)
{
    internal uint EntityId => entityId;
    private ChestTargetVerb? _arrived;
    internal override void OnPreempted() => _arrived = null;
    internal override Vector3? ChestPosition => position;
    internal override void OnNavArrived() => _arrived = Claim.Verb as ChestTargetVerb?;
    internal override bool ProtectsCommit => ledger.LastDispatch is { } last && last.EntityId == entityId &&
        DateTime.UtcNow - last.DispatchedAtUtc <= FloorChestLedger.ReplyWindow;

    internal override OpStatus Tick(in FloorFacts facts, INativeBoundary native, DateTime now, in OpAuthority authority)
    {
        var arrived = _arrived;
        _arrived = null;
        Claim = MoveClaim.Hold(Priority);
        if (!ledger.Entries.TryGetValue(entityId, out var entry) || entry.Resolved) return OpStatus.Succeeded;
        if (Failure.HasValue) return OpStatus.Failed;
        if (entry.Kind == FloorChestKind.Silver && !FsdChestInteraction.SilverSafe || entry.CapacityBlocked)
            return OpStatus.PolicySkipped;
        if (facts.PlayerDead || facts.Evidence is not { Available: true } evidence) return OpStatus.Running;
        if (entry.SeenSequence != evidence.RefreshSequence)
        {
            Claim = MoveClaim.To(Priority, entry.Position);
            return OpStatus.Running;
        }
        if (!entry.Object.IsTargetable) return OpStatus.Running;
        var target = new ChestTargetVerb(entry.Object.GameObjectId, entry.Position, native.ChestRange);
        Claim = new(Priority, target);
        if (authority.MaskedDt > 0 || arrived != target) return OpStatus.Running;
        var overcap = native.ResolveChestOvercap(entry);
        if (overcap == ChestOvercapProgress.PolicySkipped) return OpStatus.PolicySkipped;
        if (overcap == ChestOvercapProgress.Ready &&
            !(ledger.LastDispatch is { } previous && previous.Kind == entry.Kind && previous.EntityId != entityId &&
              now - previous.DispatchedAtUtc <= FloorChestLedger.ReplyWindow) &&
            native.DispatchChest(entry.Object, entry.Kind, now, ref entry.LastDispatch))
            ledger.LastDispatch = new(entry.Kind, entityId, now);
        return OpStatus.Running;
    }
}
