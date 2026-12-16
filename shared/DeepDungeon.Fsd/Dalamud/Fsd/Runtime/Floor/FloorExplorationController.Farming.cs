using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class FloorExplorationController
{
    private unsafe bool ShouldFinishHarvest(InstanceContentDeepDungeon* dd)
    {
        if (_ctx.FarmingPlan?.ReusesSave != true || _ctx.AttemptAborted) return false;
        if (_ctx.HarvestComplete) return true;
        if (_ctx.FarmingPlan.Mode == FarmingMode.HoardDiscovery)
            return _ctx.Knowledge.Floor?.HoardProjection.Fact is
                HoardFact.Revealed or HoardFact.Acquired or HoardFact.ConfirmedAbsent;

        bool canSkip = EntryIncenseWindowOpen() &&
            DeepDungeonFloorItemUsePolicy.CanUsePtIncense(dd->DeepDungeonBanId) &&
            !Survey.NaturalPoisonfruitAttempted && !Survey.NaturalMazerootAttemptedOrAdopted &&
            (GetStoneCountAvailableForFloorUse(1) > 0 || GetStoneCountAvailableForFloorUse(2) > 0);
        bool passageItemPending = ItemUse.Pending is
            { Key: { Kind: FloorItemUseKind.Stone, ItemId: 1 or 2 } };
        return FarmingHarvestPolicy.ShouldLeave(_siteDriver?.Work?.HarvestReady == true, canSkip,
            passageItemPending, FarmingPassageItemConfirmed);
    }

    private void FinishHarvest()
    {
        if (_ctx.HarvestComplete) return;
        if (_ctx.FarmingPlan?.Mode == FarmingMode.HoardDiscovery &&
            _ctx.Knowledge.Floor?.HoardProjection.Fact is HoardFact.Revealed or HoardFact.Acquired)
            _ctx.HoardDiscoveries++;
        _ctx.HarvestComplete = true;
        CancelActiveMovement();
        Objectives.ClearObjectiveDecision();
        _ctx.RunOptions.Update(o => o.LeaveMode = LeaveMode.Immediate);
        _status = "本次採集完成；退本並驗證準備存檔。";
        RecordReplayEvent?.Invoke("floor-work-completed", new { floor = Floor, _ctx.HoardDiscoveries });
    }
}
