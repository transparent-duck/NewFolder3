using MasterPlayer.MechanicRuntime;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Runtime;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class FloorExplorationController
{
    internal unsafe bool PrepareHohPassage(InstanceContentDeepDungeon* dd)
    {
        const uint safety = 0, concealment = 12, concealedStatus = 1496;
        if (dd->DeepDungeonId != 2 || FloorTerrainProfile.LayoutIndex(dd->LayoutInitializationType) != 2 ||
            _siteDriver?.Head?.Kind is not (Coord.ObjectiveSiteKind.Passage or Coord.ObjectiveSiteKind.PassageSearch) ||
            !DeepDungeonFloorItemUsePolicy.CanUsePomanders(dd->DeepDungeonBanId))
            return false;

        if (_pomanderManager.IsActive(safety) || _ctx?.Knowledge.Floor?.WasPomanderUseConfirmed(safety) == true)
            return false;

        uint slot = IsPomanderAvailableForFloorUse(safety) ? safety : concealment;
        if (slot == concealment && (HasLocalPlayerStatus(concealedStatus) || !IsPomanderAvailableForFloorUse(slot)))
            return ItemUse.Pending?.Purpose == FloorItemUsePurpose.HohPassage;

        return !CanAttemptPomanderUse() || TryUsePomander(slot, dd,
            slot == safety ? "HoH passage safety" : "HoH passage concealment",
            FloorItemUsePurpose.HohPassage);
    }

    internal void ObserveFalsePassage()
    {
        if (IsDisposed || DungeonId != 2 || _ctx?.Duty.IsTransitioning != false ||
            _ctx.Duty.Floor != Floor) return;
        // Message 9217 is an observation edge, not a floor-local identity blacklist.
        // Eligibility always comes from the next native object-state observation.
        ObjectEvidence.Invalidate();
        if (ObjectEvidence.Current is not { Available: true } evidence ||
            Service.LocalPlayer is not { } player) return;
        ulong actorId = 0;
        var triggerRange = new NavigationRange(1.5f);
        foreach (var actor in evidence.PassageActors)
        {
            if (!triggerRange.Contains(player.Position, actor.Position)) continue;
            // The native message names no actor. Associate only an unambiguous
            // nearby trigger; do not reject an unrelated committed destination.
            if (actorId != 0) return;
            actorId = actor.GameObjectId;
        }
        RecordReplayEvent("false-passage-observed", new { floor = Floor, actorId, logMessageId = 9217, player.Position,
            sceneObservation = DeepDungeon.Fsd.Dalamud.GameState.DeepDungeonSceneObservation.CaptureCurrent() });
    }
}
