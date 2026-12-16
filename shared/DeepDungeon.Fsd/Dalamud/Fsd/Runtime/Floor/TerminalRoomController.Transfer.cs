using Gameplay.Dalamud.World;
using DeepDungeon.Fsd.Core;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class TerminalRoomController
{
    private DateTime _terminalTransferStarted, _terminalTransferNextTick, _terminalTransferNextInteract;
    // PT99 live observation on the boss side, doc/DeepDungeon-Validation.md.
    private static readonly Vector3 Pt99PortalApproach = new(-600, 0, -311);
    private bool _terminalTransferLandingObserved;
    private bool _terminalEntrySeen;

    public unsafe bool TryUpdateResultTransfer(InstanceContentDeepDungeon* dd)
    {
        if (dd->Floor != 99 || Service.ClientState.TerritoryType == EncounterCatalog.StandalonePt99Territory) return false;
        bool orthos = dd->DeepDungeonId == DungeonCatalog.EurekaOrthos.DutyDungeonId;
        bool inCombat = Service.Condition[ConditionFlag.InCombat];
        if (orthos ? inCombat || !_ctx.Duty.PassageOpen :
            !Pt99TransitionPolicy.CanApproach(dd->DeepDungeonId, dd->Floor, inCombat, _ctx.Duty.PassageOpen)) return false;
        var now = DateTime.UtcNow;
        if (now < _terminalTransferNextTick) return _terminalTransferStarted != default;
        _terminalTransferNextTick = now.AddMilliseconds(500);
        IGameObject? portal = null;
        IGameObject? passage = null;
        var passageId = orthos ? PassageLocator.OrthosPassageBaseId : Pt99TransitionPolicy.PassageBaseId;
        foreach (var obj in Service.GameObjects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj) continue;
            if (!orthos && obj.BaseId == Pt99TransitionPolicy.ResultPortalBaseId && obj.IsTargetable)
                portal = obj;
            else if (obj.BaseId == passageId)
                passage = obj;
        }
        var player = Service.LocalPlayer;
        if (player == null) return false;
        if (_terminalTransferStarted == default)
        {
            DestroyFloorRuntime(dd->Floor, orthos ? "eo99-result-transfer" : "pt99-result-transfer");
            _terminalTransferStarted = now;
            RecordReplayEvent?.Invoke("result-transfer-start", new { floor = dd->Floor, orthos });
        }
        if (!_terminalEntrySeen && (orthos ? passage : portal) is { } entry)
        {
            _terminalEntrySeen = true;
            RecordReplayEvent?.Invoke(orthos ? "eo99-result-passage-observed" : "pt99-result-portal-observed", new
            {
                floor = dd->Floor, entry.GameObjectId, entry.BaseId,
                position = new { entry.Position.X, entry.Position.Y, entry.Position.Z }
            });
        }
        if ((now - _terminalTransferStarted).TotalSeconds > 60)
        {
            StopResultReview(_terminalEntrySeen || _terminalTransferLandingObserved
                ? "99層轉場逾時，已保留副本，請檢查傳送物件。"
                : "99層開門後未能觀測傳送物件，已保留副本。", now);
            return true;
        }
        if (player.IsCasting || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            Service.Condition[ConditionFlag.OccupiedInEvent] || Service.Condition[ConditionFlag.Jumping] ||
            Service.Condition[ConditionFlag.Jumping61])
        {
            _navHelper.Cancel();
            return true;
        }
        if (passage != null && (orthos || _terminalTransferLandingObserved || Pt99TransitionPolicy.OnPassageSide(
            portal == null ? float.PositiveInfinity : Vector3.Distance(player.Position, portal.Position),
            Vector3.Distance(player.Position, passage.Position))))
        {
            if (!orthos && !_terminalTransferLandingObserved)
            {
                _terminalTransferLandingObserved = true;
                _navHelper.Cancel();
                Service.Log.Info($"[PT99.Transfer] Jump landing observed at {player.Position}; approaching passage {passage.GameObjectId} at {passage.Position}.");
                RecordReplayEvent?.Invoke("pt99-result-jump-landing", new
                {
                    passage.GameObjectId, passage.BaseId,
                    player = new { player.Position.X, player.Position.Y, player.Position.Z },
                    passage = new { passage.Position.X, passage.Position.Y, passage.Position.Z }
                });
            }
            var passageNavigation = _navHelper.Navigate(ResolvePassageWalkingPosition(passage.Position), player.Position, 0.5f);
            Status = _ctx.StatusLine = "99層已通關，前往傳送裝置，等待100層";
            if (passageNavigation is NavigationState.Failed or NavigationState.StuckGiveUp)
                StopResultReview("99層傳送裝置導航失敗，已保留副本。", now);
            return true;
        }
        if (portal == null || _terminalTransferLandingObserved)
        {
            if (!orthos && !_terminalEntrySeen && !_terminalTransferLandingObserved &&
                passage == null && Vector3.DistanceSquared(player.Position, Pt99PortalApproach) > 8 * 8)
            {
                Status = _ctx.StatusLine = "99層已通關，靠近已知的傳送物件位置";
                if (_navHelper.Navigate(Pt99PortalApproach, player.Position, 5f) is
                    NavigationState.Failed or NavigationState.StuckGiveUp)
                    StopResultReview("無法靠近99層傳送物件位置，已保留副本。", now);
            }
            else
            {
                _navHelper.Cancel();
                Status = _ctx.StatusLine = orthos && !_terminalEntrySeen
                    ? "正統優雷卡99層已通關，尚無可靠的出口座標，等待傳送裝置載入"
                    : "99層已通關，等待傳送物件載入";
            }
            return true;
        }
        var navigation = _navHelper.Navigate(portal.Position, player.Position, 2.5f);
        Status = _ctx.StatusLine = "99層已通關：前往終局房間傳送物件";
        if (navigation is NavigationState.Failed or NavigationState.StuckGiveUp)
        {
            StopResultReview("99層終局房間傳送物件導航失敗；已保留副本。", now);
            return true;
        }
        if (navigation != NavigationState.Arrived || now < _terminalTransferNextInteract) return true;
        _terminalTransferNextInteract = now.Add(InteractionTiming.GetRetryInterval());
        GameInteraction.InteractWith(portal, 3f, false, out var failure, out bool dispatched);
        if (dispatched) _navHelper.Cancel();
        Service.Log.Info($"[PT99.Transfer] Portal interaction: id={portal.GameObjectId}, dispatched={dispatched}, reason={failure}; waiting for native result floor.");
        RecordReplayEvent?.Invoke("pt99-result-portal-interaction", new { portal.GameObjectId, portal.BaseId, dispatched, failure });
        return true;
    }
}
