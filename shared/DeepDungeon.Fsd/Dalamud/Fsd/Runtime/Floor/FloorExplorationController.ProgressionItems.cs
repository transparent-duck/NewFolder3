using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Runtime.Helpers;
using DeepDungeon.Fsd.Runtime;
using global::Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class FloorExplorationController
{
    private bool UsesProgressionItemPolicy => _ctx.FarmingPlan?.Mode == FarmingMode.DeepProgression;
    private DateTime _nextProgressionItemCheck;
    private bool _needsPullProtection;
    private long _pullStatusSample = -1;
    private float _steelSeconds;
    private (ProgressionItemSnapshot Snapshot, ProgressionItemDecision Decision, byte Status, byte Ban,
        byte Danger, byte ClearStone, string Outcome)? _lastProgressionItemTrace;

    private bool UsedCurrentFloorProgressionItem()
    {
        var knowledge = _ctx.Knowledge.Floor;
        if (knowledge == null) return false;
        if (knowledge.WasPomanderUseConfirmed(FloorInitPlanner.SerenityPomanderSlotIndex)) return true;
        return DungeonId switch
        {
            2 => knowledge.WasPomanderUseConfirmed(ProgressionItemPolicy.FrailtySlot) ||
                 knowledge.WasStoneUseConfirmed(1) || knowledge.WasStoneUseConfirmed(2) ||
                 knowledge.WasStoneUseConfirmed(3) || knowledge.WasStoneUseConfirmed(4),
            3 => knowledge.WasPomanderUseConfirmed(ProgressionItemPolicy.StormsSlot),
            4 => knowledge.WasStoneUseConfirmed(1) || knowledge.WasStoneUseConfirmed(2),
            _ => false
        };
    }

    private bool CanSpendProgressionCurrentFloorItem() =>
        ProgressionItemPolicy.CanSpendOnCurrentFloor(_ctx.Duty.PassageOpen, UsedCurrentFloorProgressionItem());

    internal unsafe FloorCombatPlan ObserveCombat(InstanceContentDeepDungeon* dd)
    {
        if (UsesProgressionItemPolicy && DungeonId == 3 && Floor >= 81)
        {
            if (_pullStatusSample != ObjectEvidence.RefreshCount)
            {
                _pullStatusSample = ObjectEvidence.RefreshCount;
                _steelSeconds = FloorItemExecutor.LocalStatusRemaining(SteelStatusId);
            }
            _ctx.OrthosPull = OrthosPullPolicy.Observe(dd->DeepDungeonStatusId, dd->DeepDungeonBanId,
                dd->DeepDungeonDangerId, _steelSeconds, ObjectEvidence.Current?.UneiPresent == true);
        }
        if (_ctx.FarmingPlan?.ReusesSave != true)
            _combatActionEvidence ??= new(_ctx.Encounters as Gameplay.Dalamud.Encounter.EncounterMechanicHost);
        return FloorCombatPlan.Observe(_ctx, _chaseHelper.LastTarget?.GameObjectId ?? 0,
            _coordRecoveryController?.BlockedAggroId ?? 0, _combatActionEvidence?.LastDirectDamage ?? default,
            ObjectEvidence.Current);
    }

    internal unsafe bool UpdateProgressionItems(InstanceContentDeepDungeon* dd, in FloorCombatPlan combat)
    {
        if (!UsesProgressionItemPolicy || Kind != FloorRuntimeKind.Normal ||
            _phase is not (FloorPhase.FloorSetup or FloorPhase.FloorActive) ||
            Service.LocalPlayer is not { IsDead: false })
            return false;

        // Consume only the preceding chase tick's request. Other work (e.g. a coffer)
        // cannot keep a stale request alive. Both combat channels read this same floor observation.
        bool waitingForProtection = _needsPullProtection;
        _needsPullProtection = false;
        if (AwaitingFloorClearRelease()) return true;
        bool passageOpen = combat.PassageOpen;
        // Flight must settle before a floor transition can retire its confirmation.
        bool inCombat = combat.InCombat;
        bool beforeDeparture = passageOpen && !inCombat;
        if (ItemUse.Pending is { } pending)
            return pending.Purpose == FloorItemUsePurpose.Progression &&
                (_phase == FloorPhase.FloorSetup ||
                 beforeDeparture && pending.Key.ItemId == FloorInitPlanner.FlightPomanderSlotIndex);

        var now = DateTime.UtcNow;
        if (now < _nextProgressionItemCheck && _lastProgressionItemTrace?.Snapshot.PassageOpen == passageOpen)
            return false;
        _nextProgressionItemCheck = now + GeneralTickInterval;

        int lastFloor = _ctx.FarmingPlan!.MaxFloor;
        var stage = ProgressionItemPolicy.Stage(Floor, lastFloor);
        var pressure = ProgressionItemPolicy.Pressure(DungeonId, dd->DeepDungeonStatusId, dd->DeepDungeonBanId, dd->DeepDungeonDangerId);
        bool lateOrthos = DungeonId == 3 && stage != ProgressionItemStage.Earlier;
        var pull = _ctx.OrthosPull;
        bool protectionRequested = pull.Restricted && (inCombat
            ? combat.NeedsProtection
            : !passageOpen && waitingForProtection);
        var next = FloorItemExecutor.NextFloorKind(dd);
        int remainingMobFloors = 0;
        int floorsetEnd = Math.Min(lastFloor, (Floor + 9) / 10 * 10);
        for (int floor = Floor; floor <= floorsetEnd; floor++)
            if (DeepDungeonFloorClassifier.Classify(DungeonId, floor) == DeepDungeonFloorKind.Mob)
                remainingMobFloors++;

        byte clearStone = 0;
        int clearStock = 0;
        if (DungeonId == 2)
        {
            clearStock = Coord.SiteSearchBoundary.ReadStoneCount(dd);
            clearStone = FindAvailableHohMagicite(dd);
        }
        else if (DungeonId == 4)
        {
            int poisonfruit = GetStoneCountAvailableForFloorUse(1);
            int mazeroot = GetStoneCountAvailableForFloorUse(2);
            clearStock = _pomanderManager.GetStoneCount(1) + _pomanderManager.GetStoneCount(2);
            if (!passageOpen && clearStock > 0 && !Survey.NaturalPoisonfruitAttempted &&
                !Survey.NaturalMazerootAttemptedOrAdopted &&
                DeepDungeonFloorItemUsePolicy.CanUsePtIncense(dd->DeepDungeonBanId) &&
                Survey.CanDispatchNaturalPassageOpeningStoneSafely(dd))
                clearStone = poisonfruit > 0 ? (byte)1 : mazeroot > 0 ? (byte)2 : (byte)0;
        }

        var snapshot = new ProgressionItemSnapshot(stage, pressure, remainingMobFloors, passageOpen,
            UsedCurrentFloorProgressionItem(), next == DeepDungeonFloorKind.Mob, next == DeepDungeonFloorKind.Result,
            new(clearStock, clearStone != 0),
            ReadProgressionStock(dd, FloorInitPlanner.SerenityPomanderSlotIndex),
            DungeonId == 2 ? ReadProgressionStock(dd, ProgressionItemPolicy.FrailtySlot,
                _pomanderManager.IsActive(ProgressionItemPolicy.FrailtySlot)) : default,
            ReadProgressionStock(dd, FloorInitPlanner.FlightPomanderSlotIndex,
                _pomanderManager.IsActive(FloorInitPlanner.FlightPomanderSlotIndex) ||
                _ctx.Knowledge.Floor?.WasPomanderUseConfirmed(FloorInitPlanner.FlightPomanderSlotIndex) == true),
            ReadProgressionStock(dd, FloorInitPlanner.StrengthPomanderSlotIndex, HasLocalPlayerStatus(StrengthStatusId)),
            DungeonId == 4 ? ReadProgressionStock(dd, FloorInitPlanner.HastePomanderSlotIndex,
                HasLocalPlayerStatus(PtHasteStatusId) || _pomanderManager.IsActive(FloorInitPlanner.HastePomanderSlotIndex)) : default,
            lateOrthos ? ReadProgressionStock(dd, ProgressionItemPolicy.StormsSlot) : default,
            lateOrthos ? ReadProgressionStock(dd, FloorInitPlanner.SteelPomanderSlotIndex,
                _steelSeconds >= OrthosPullPolicy.MinimumSteelSeconds) : default,
            dd->DeepDungeonBanId == ProgressionItemPolicy.NoNaturalRecoveryBanId)
        {
            OrthosPull = pull,
            ProtectionRequested = protectionRequested
        };
        if (lateOrthos && (protectionRequested || !passageOpen &&
            _ctx.Knowledge.Floor?.WasPomanderUseConfirmed(ProgressionItemPolicy.StormsSlot) != true))
        {
            bool survival = OrthosDemiclones.NeedsHealing(dd->DeepDungeonStatusId, dd->DeepDungeonDangerId);
            snapshot = snapshot with
            {
                Demiclone = Items.AvailableDemiclones(dd).ForMobs(snapshot, survival, inCombat)
            };
        }
        var decision = ProgressionItemPolicy.Decide(snapshot);
        if (decision.Item == ProgressionItem.None)
        {
            RecordProgressionItemDecision(dd, snapshot, decision, clearStone, "hold");
            return false;
        }

        if (ActiveChest is { PendingGoldOvercapSlotIndex: not null } or { PendingSilverOvercapStoneRowId: not null })
        {
            RecordProgressionItemDecision(dd, snapshot, decision, clearStone, "chest-overcap-pending");
            return false;
        }
        if (!CanAttemptPomanderUse())
        {
            RecordProgressionItemDecision(dd, snapshot, decision, clearStone, "action-not-ready");
            return false;
        }

        bool dispatched = decision.Item switch
        {
            ProgressionItem.FloorClear => TryUseProgressionFloorClear(dd, clearStone, decision.Reason),
            ProgressionItem.Demiclone => TryDispatchFloorStone(snapshot.Demiclone, dd, decision.Reason, FloorItemUsePurpose.Progression),
            _ => TryUsePomander(decision.Item switch
            {
                ProgressionItem.Serenity => FloorInitPlanner.SerenityPomanderSlotIndex,
                ProgressionItem.Frailty => ProgressionItemPolicy.FrailtySlot,
                ProgressionItem.Storms => ProgressionItemPolicy.StormsSlot,
                ProgressionItem.Steel => FloorInitPlanner.SteelPomanderSlotIndex,
                ProgressionItem.Flight => FloorInitPlanner.FlightPomanderSlotIndex,
                ProgressionItem.Strength => FloorInitPlanner.StrengthPomanderSlotIndex,
                ProgressionItem.Haste => FloorInitPlanner.HastePomanderSlotIndex,
                _ => throw new InvalidOperationException($"Unknown progression item {decision.Item}.")
            }, dd, decision.Reason, FloorItemUsePurpose.Progression)
        };
        RecordProgressionItemDecision(dd, snapshot, decision, clearStone, dispatched ? "dispatched" : "rejected");
        return dispatched && (_phase == FloorPhase.FloorSetup ||
            decision.Item == ProgressionItem.FloorClear || beforeDeparture && decision.Item == ProgressionItem.Flight);
    }

    private unsafe ProgressionItemStock ReadProgressionStock(InstanceContentDeepDungeon* dd, uint slot, bool active = false) =>
        new(_pomanderManager.GetCount(slot), FloorItemExecutor.CanUsePomanderOnFloor(slot, dd) &&
            IsPomanderAvailableForFloorUse(slot), active);

    private unsafe bool TryUseProgressionFloorClear(InstanceContentDeepDungeon* dd, byte stone, string reason)
    {
        var purpose = DungeonId == 2 ? FloorItemUsePurpose.FloorClear :
            stone == 1 ? FloorItemUsePurpose.NaturalPoisonfruit : FloorItemUsePurpose.NaturalPassageMazeroot;
        if (!TryDispatchFloorStone(stone, dd, reason, purpose)) return false;
        _magiciteAwaitingRelease = true;
        return true;
    }

    private unsafe void RecordProgressionItemDecision(InstanceContentDeepDungeon* dd,
        in ProgressionItemSnapshot snapshot, in ProgressionItemDecision decision, byte clearStone, string outcome)
    {
        var trace = (snapshot, decision, dd->DeepDungeonStatusId, dd->DeepDungeonBanId, dd->DeepDungeonDangerId, clearStone, outcome);
        if (_lastProgressionItemTrace == trace && outcome != "dispatched") return;
        _lastProgressionItemTrace = trace;
        RecordReplayEvent?.Invoke("progression-item-decision", new
        {
            floor = Floor,
            dungeonId = DungeonId,
            phase = _phase.ToString(),
            stage = snapshot.Stage.ToString(),
            pressure = snapshot.Pressure.ToString(),
            statusId = dd->DeepDungeonStatusId,
            banId = dd->DeepDungeonBanId,
            dangerId = dd->DeepDungeonDangerId,
            snapshot.RemainingMobFloors,
            snapshot.PassageOpen,
            snapshot.CurrentFloorItemUsed,
            snapshot.NextFloorIsMob,
            snapshot.NextFloorIsResult,
            stocks = new { snapshot.FloorClear, snapshot.Serenity, snapshot.Frailty, snapshot.Flight, snapshot.Strength,
                snapshot.Haste, snapshot.Storms, snapshot.Steel },
            clearStone,
            snapshot.Demiclone,
            snapshot.ProtectionRequested,
            pullRestricted = _ctx.OrthosPull.Restricted,
            potionsBanned = _ctx.OrthosPull.PotionsBanned,
            steelSeconds = _steelSeconds,
            uneiPresent = ObjectEvidence.Current?.UneiPresent == true,
            item = decision.Item.ToString(),
            reason = decision.Reason,
            outcome
        });
    }
}
