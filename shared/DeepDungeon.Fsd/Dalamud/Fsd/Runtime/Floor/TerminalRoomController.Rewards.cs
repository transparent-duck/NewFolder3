using PreEcho;
using Gameplay.Dalamud.World;
using System;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class TerminalRoomController
{
    private ulong _rewardId;
    private uint _rewardEntityId;
    private TerminalRewardProfile _rewardProfile;
    private Vector3 _rewardPosition;
    private int? _rewardCountBefore;
    private long _rewardCompletionBefore;
    private DateTime _rewardApproachStarted, _rewardBoundAt, _rewardDispatchedAt, _atRewardRegion;

    private void UpdateTerminalRewards(TerminalRewardRoom room, DateTime now)
    {
        var player = Service.LocalPlayer;
        if (player == null) return;
        IGameObject? reward = null;
        ulong exitId = 0;
        float nearest = float.MaxValue;
        foreach (var obj in Service.GameObjects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj) continue;
            if (obj.BaseId == ResultAltarPolicy.ExitBaseId && obj.IsTargetable) exitId = obj.GameObjectId;
            if (_rewardId != 0)
            {
                if (obj.GameObjectId == _rewardId && obj.EntityId == _rewardEntityId &&
                    obj.BaseId == _rewardProfile.BaseId) reward = obj;
            }
            else if (room.TryGetReward(obj.BaseId, out var profile) &&
                obj.IsTargetable && !_resultOpened.Contains(obj.GameObjectId))
            {
                float distance = Vector3.DistanceSquared(player.Position, obj.Position);
                if (distance < nearest) { nearest = distance; reward = obj; _rewardProfile = profile; }
            }
        }
        if (_rewardDispatchedAt != default)
        {
            ObserveRewardReceipt(reward, exitId, now);
            return;
        }
        if (_rewardId == 0 && reward == null)
        {
            if (_resultOpened.Count > 0) FinishResult();
            else ApproachRewardRegion(room, player.Position, now);
            return;
        }
        if (_rewardId == 0 && reward != null)
        {
            // NavigationHelper waits for a running path to finish, even if its destination changed.
            // Hand off from the loading region to the actual actor as soon as it becomes available.
            if (_navHelper.HasActiveTarget) _navHelper.Cancel();
            _rewardId = reward.GameObjectId;
            _rewardEntityId = reward.EntityId;
            _rewardPosition = reward.Position;
            _rewardBoundAt = now;
            RecordReplayEvent?.Invoke("result-reward-bound", new
            {
                reward.GameObjectId, reward.EntityId, reward.BaseId, _rewardProfile.ItemId,
                player = new { player.Position.X, player.Position.Y, player.Position.Z },
                position = new { reward.Position.X, reward.Position.Y, reward.Position.Z }
            });
        }
        if ((now - _rewardBoundAt).TotalSeconds > 180)
        {
            StopResultReview($"{_ctx.Duty.Floor}層：獎勵物件接近逾時，已保留現場。", now);
            return;
        }
        // Preserve a real observed target through streaming loss; forgetting
        // it could wrongly complete collection after an earlier reward.
        if (reward != null) _rewardPosition = reward.Position;
        var nav = _navHelper.Navigate(ResolvePassageWalkingPosition(_rewardPosition), player.Position, 2.5f);
        Status = _ctx.StatusLine = $"{_ctx.Duty.Floor}層：前往獎勵 {_rewardProfile.BaseId}";
        if (nav is NavigationState.Failed or NavigationState.StuckGiveUp)
        {
            StopResultReview($"{_ctx.Duty.Floor}層：獎勵導航失敗，已保留現場。", now);
            return;
        }
        if (reward == null || !reward.IsTargetable || nav != NavigationState.Arrived || now < _resultNextInteract ||
            Service.Condition[ConditionFlag.OccupiedInEvent] ||
            Service.Condition[ConditionFlag.OccupiedInQuestEvent] ||
            Service.Condition[ConditionFlag.OccupiedInCutSceneEvent]) return;
        int? before = DeepDungeonLootTracker.TryGetItemCount(_rewardProfile.ItemId, out int itemCount, out _)
            ? itemCount : null;
        long completionBefore = _ctx.DutyCompletionSequence;
        _resultNextInteract = now.Add(InteractionTiming.GetRetryInterval());
        GameInteraction.InteractWith(reward, 3f, false, out var failure, out bool sent);
        if (sent)
        {
            _rewardCountBefore = before;
            _rewardCompletionBefore = completionBefore;
            _resultExitBefore = exitId;
            _rewardDispatchedAt = now;
            _navHelper.Cancel();
            Status = _ctx.StatusLine = $"{_ctx.Duty.Floor}層：等待領獎確認";
        }
        RecordReplayEvent?.Invoke("result-reward-interaction", new
        { reward.GameObjectId, reward.BaseId, _rewardProfile.ItemId, before, completionBefore, exitId, sent, failure });
    }

    private void ObserveRewardReceipt(IGameObject? reward, ulong exitId, DateTime now)
    {
        bool countKnown = DeepDungeonLootTracker.TryGetItemCount(_rewardProfile.ItemId, out var count, out _);
        bool inventoryReceived = countKnown && _rewardCountBefore is int before && count > before;
        // The game can accept the reward before the in-duty inventory reflects it.
        bool rewardConsumed = reward is { IsTargetable: false } &&
            _ctx.DutyCompletionSequence > _rewardCompletionBefore;
        if (!_ctx.DutyFailureObserved && (inventoryReceived || rewardConsumed))
        {
            _resultOpened.Add(_rewardId);
            RecordReplayEvent?.Invoke("result-reward-received", new
            {
                actorId = _rewardId, _rewardProfile.BaseId, _rewardProfile.ItemId,
                before = _rewardCountBefore, after = countKnown ? (int?)count : null,
                completionBefore = _rewardCompletionBefore, completionNow = _ctx.DutyCompletionSequence,
                targetable = reward?.IsTargetable, exitBefore = _resultExitBefore, exitNow = exitId,
                evidence = inventoryReceived ? "inventory-increase" : "duty-completion-and-reward-consumed"
            });
            _rewardId = 0;
            _rewardDispatchedAt = default;
        }
        else if ((now - _rewardDispatchedAt).TotalSeconds > 60)
        {
            StopResultReview($"{_ctx.Duty.Floor}層：尚未確認獎勵領取，已保留現場。", now);
        }
    }

    private void ApproachRewardRegion(TerminalRewardRoom room, Vector3 position, DateTime now)
    {
        // The approach can take longer than the entire actor-loading timeout.
        if (_rewardApproachStarted == default)
        {
            _rewardApproachStarted = now;
            RecordReplayEvent?.Invoke("result-reward-approach", new
            {
                floor = _ctx.Duty.Floor, dungeonId = _ctx.Duty.DungeonId,
                player = new { position.X, position.Y, position.Z },
                destination = new { room.Approach.X, room.Approach.Y, room.Approach.Z }
            });
        }
        var navigation = _navHelper.Navigate(room.Approach, position,
            new NavigationRange(8f, NavigationDistanceMetric.Spatial));
        Status = _ctx.StatusLine = $"{_ctx.Duty.Floor}層：沿終局通道前往獎勵區，等待物件載入";
        if (navigation is NavigationState.Failed or NavigationState.StuckGiveUp)
        {
            StopResultReview($"{_ctx.Duty.Floor}層：終局通道導航失敗，已保留現場。", now);
            return;
        }
        if (navigation != NavigationState.Arrived) { _atRewardRegion = default; return; }
        if (_atRewardRegion == default)
        {
            _atRewardRegion = now;
            RecordReplayEvent?.Invoke("result-reward-region-arrived", new
            {
                player = new { position.X, position.Y, position.Z },
                elapsedSeconds = (now - _rewardApproachStarted).TotalSeconds
            });
        }
        if ((now - _atRewardRegion).TotalSeconds > 45)
            StopResultReview($"{_ctx.Duty.Floor}層：已到獎勵區，仍未觀察到可領取獎勵，已保留現場。", now);
    }
}
