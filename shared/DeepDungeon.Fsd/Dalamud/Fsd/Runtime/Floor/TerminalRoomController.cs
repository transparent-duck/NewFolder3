using Gameplay.Dalamud.World;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;
using Treasure = FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class TerminalRoomController
{
    private readonly RunContext _ctx;
    private readonly NavigationHelper _navHelper;
    private readonly Action<string> _setStatus;
    private readonly Action<string, object> RecordReplayEvent;
    private readonly Action<byte, string> DestroyFloorRuntime;
    private readonly Func<Vector3, Vector3> ResolvePassageWalkingPosition;
    private string Status { set => _setStatus(value); }

    public TerminalRoomController(RunContext context, NavigationHelper navigation, Action<string> setStatus, Action<string, object> record,
        Action<byte, string> endFloor, Func<Vector3, Vector3> walkingPosition)
    {
        _ctx = context;
        _navHelper = navigation;
        _setStatus = setStatus;
        RecordReplayEvent = record;
        DestroyFloorRuntime = endFloor;
        ResolvePassageWalkingPosition = walkingPosition;
    }

    private readonly HashSet<ulong> _resultOpened = new();
    private IGameObject? _resultChest;
    private DateTime _resultNextTick, _resultStarted, _resultChestStarted, _resultNextInteract, _resultInteractedAt;
    private bool _resultEntered;
    private ulong _resultAltarInteractedId;
    private long _resultAltarCompletionBefore;
    private ulong _resultExitBefore;
    private bool _resultFinished;

    // Each observed altar uses its own completion evidence; earlier boss events cannot skip it.
    // The explicit diagnostic boundary still retains the room before interaction.
    public unsafe void UpdateResultRoom()
    {
        if (_resultFinished) return;
        var context = _ctx;
        var player = Service.LocalPlayer;
        if (player == null) return;
        var now = DateTime.UtcNow;
        if (now < _resultNextTick) return;
        _resultNextTick = now.AddMilliseconds(500);
        if (!_resultEntered)
        {
            DestroyFloorRuntime(context.Duty.Floor, "result-room");
            _resultEntered = true;
            context.TerminalRoomObserved = true;
            _resultStarted = now;
            RecordReplayEvent("result-room-entered", new
            {
                floor = context.Duty.Floor, dungeonId = context.Duty.DungeonId,
                player = new { player.Position.X, player.Position.Y, player.Position.Z },
                objects = Service.GameObjects.Select(obj => new
                {
                    obj.GameObjectId, obj.BaseId, kind = obj.ObjectKind.ToString(),
                    obj.IsTargetable, name = obj.Name.TextValue,
                    position = new { obj.Position.X, obj.Position.Y, obj.Position.Z }
                }).ToArray()
            });
            Service.Log.Info("[ResultRoom] Native result floor entered; random-room graph, combat and passage disabled.");
        }
        if (context.FarmingPlan?.StopsForTerminalReview == true)
        {
            _navHelper.Cancel();
            context.Navigator.CancelAll();
            context.TerminalReviewRequested = true;
            context.StatusLine = Status = $"已到達{context.Duty.Floor}層；停止並保留終局房間，等待地圖／獎勵物件驗收。";
            RecordReplayEvent("result-room-diagnostic-stop", new { floor = context.Duty.Floor, opened = _resultOpened.Count });
            Service.Log.Info($"[ResultRoom] Diagnostic boundary reached: floor={context.Duty.Floor}; retained room before reward navigation/interaction.");
            return;
        }
        if (Service.Condition[ConditionFlag.InCombat] || player.IsCasting) return;

        if (TerminalRewardRoom.Find(context.Duty.DungeonId, context.Duty.Floor) is { } rewardRoom)
        {
            UpdateTerminalRewards(rewardRoom, now);
            return;
        }

        if (ResultAltarPolicy.TryGet(context.Duty.DungeonId, context.Duty.Floor, out var altarProfile))
        {
            UpdateResultAltar(altarProfile, now);
            return;
        }

        // ObjectKind.Treasure is authoritative independently of translated names.
        // Event-object reward coffers need their first live identity/state capture.
        if (_resultChest != null)
        {
            var live = Service.GameObjects.FirstOrDefault(obj => obj.GameObjectId == _resultChest.GameObjectId &&
                obj.EntityId == _resultChest.EntityId && obj.BaseId == _resultChest.BaseId);
            if (live == null)
            {
                StopResultReview("獎勵箱在確認原生開啟狀態前消失；請驗收100層物件與獎勵。", now);
                return;
            }
            var treasure = (Treasure*)live.Address;
            if (_resultInteractedAt != default &&
                treasure->State >= Treasure.TreasureState.Opened)
            {
                _resultOpened.Add(live.GameObjectId);
                RecordReplayEvent("result-chest-opened", new { live.GameObjectId, live.BaseId,
                    state = (byte)treasure->State, flags = (byte)treasure->Flags });
                Service.Log.Info($"[ResultRoom] Reward coffer opened id={live.GameObjectId}, baseId={live.BaseId}, state={treasure->State}; inventory receipt/exit still require live verification");
                _resultChest = null;
                _resultInteractedAt = default;
                _resultStarted = now; // Allow subsequently spawned coffers a full quiet window.
            }
            else if ((now - (_resultInteractedAt == default ? _resultChestStarted : _resultInteractedAt)).TotalSeconds > 60)
            {
                StopResultReview("獎勵箱導航／開啟逾時；已保留100層現場。", now);
                return;
            }
        }
        if (_resultChest == null)
        {
            float nearest = float.MaxValue;
            foreach (var obj in Service.GameObjects)
            {
                if (obj.ObjectKind != ObjectKind.Treasure || !obj.IsTargetable ||
                    _resultOpened.Contains(obj.GameObjectId)) continue;
                var treasure = (Treasure*)obj.Address;
                if (treasure->State != Treasure.TreasureState.Unopened) continue;
                float distance = Vector3.DistanceSquared(player.Position, obj.Position);
                if (distance < nearest) { nearest = distance; _resultChest = obj; }
            }
            if (_resultChest == null)
            {
                Status = "100層：等待獎勵箱物件";
                if ((now - _resultStarted).TotalSeconds >= 10)
                    StopResultReview($"100層已確認開啟 {_resultOpened.Count} 個獎勵箱；請驗收獎勵與出口，FSD 已停止並保留現場。", now);
                return;
            }
            _resultChestStarted = now;
        }
        var navigation = _navHelper.Navigate(_resultChest.Position, player.Position, 2.5f);
        Status = $"100層：前往獎勵箱 {_resultChest.BaseId}";
        if (navigation is NavigationState.Failed or NavigationState.StuckGiveUp)
        {
            StopResultReview("獎勵房導航失敗；請驗收100層地圖。", now);
            return;
        }
        if (navigation != NavigationState.Arrived || now < _resultNextInteract) return;
        _resultNextInteract = now.Add(InteractionTiming.GetRetryInterval());
        GameInteraction.InteractWith(_resultChest, 3f, false, out var failure, out bool dispatched);
        if (dispatched && _resultInteractedAt == default) _resultInteractedAt = now;
        RecordReplayEvent("result-chest-interaction", new { _resultChest.GameObjectId,
            _resultChest.BaseId, dispatched, failure });
    }

    private void UpdateResultAltar(ResultAltarProfile profile, DateTime now)
    {
        var context = _ctx;
        var player = Service.LocalPlayer;
        if (player == null) return;
        var altar = Service.GameObjects.FirstOrDefault(obj => obj.ObjectKind == ObjectKind.EventObj &&
            obj.BaseId == profile.BaseId);
        var exit = Service.GameObjects.FirstOrDefault(obj => obj.ObjectKind == ObjectKind.EventObj &&
            obj.BaseId == ResultAltarPolicy.ExitBaseId && obj.IsTargetable);
        if (altar != null && ResultAltarPolicy.CanConfirm(profile, _resultAltarInteractedId, altar.GameObjectId,
            altar.IsTargetable, _resultAltarCompletionBefore, context.DutyCompletionSequence,
            _resultExitBefore, exit?.GameObjectId ?? 0, context.DutyFailureObserved))
        {
            FinishResult();
            RecordReplayEvent("result-altar-completed", new
            {
                altar.GameObjectId, altar.BaseId, before = _resultAltarCompletionBefore,
                after = context.DutyCompletionSequence, evidence = profile.Evidence.ToString(),
                exitBefore = _resultExitBefore, exitNow = exit?.GameObjectId
            });
            Service.Log.Info($"[ResultRoom] Dungeon {context.Duty.DungeonId} altar {altar.BaseId} confirmed by {profile.Evidence}; stayInDuty={context.TerminalStayRequested}.");
            return;
        }
        if ((now - _resultStarted).TotalSeconds > 60)
        {
            StopResultReview("100層祭壇導航／完成確認逾時；已保留現場。", now);
            return;
        }
        if (altar == null || !altar.IsTargetable)
        {
            Status = "100層：等待祭壇物件／完成事件";
            return;
        }
        if (_resultAltarInteractedId != 0 && altar.GameObjectId != _resultAltarInteractedId)
        {
            StopResultReview("100層祭壇身份在互動後改變；已保留現場。", now);
            return;
        }
        if (Service.Condition[ConditionFlag.OccupiedInEvent] ||
            Service.Condition[ConditionFlag.OccupiedInQuestEvent] ||
            Service.Condition[ConditionFlag.OccupiedInCutSceneEvent]) return;
        var navigation = _navHelper.Navigate(ResolvePassageWalkingPosition(altar.Position), player.Position, 2.5f);
        context.StatusLine = Status = "100層：前往小型祭壇";
        if (navigation is NavigationState.Failed or NavigationState.StuckGiveUp)
        {
            StopResultReview("100層祭壇導航失敗；已保留現場。", now);
            return;
        }
        if (navigation != NavigationState.Arrived || now < _resultNextInteract) return;
        _resultNextInteract = now.Add(InteractionTiming.GetRetryInterval());
        long completionBefore = context.DutyCompletionSequence;
        ulong exitBefore = exit?.GameObjectId ?? 0;
        GameInteraction.InteractWith(altar, 3f, false, out var failure, out bool dispatched);
        if (dispatched)
        {
            if (_resultAltarInteractedId == 0)
            {
                _resultAltarInteractedId = altar.GameObjectId;
                _resultAltarCompletionBefore = completionBefore;
                _resultExitBefore = exitBefore;
            }
            _navHelper.Cancel();
        }
        RecordReplayEvent("result-altar-interaction", new { altar.GameObjectId, altar.BaseId,
            dispatched, failure, completionBefore });
        Service.Log.Info($"[ResultRoom] Dungeon {context.Duty.DungeonId} altar interaction: id={altar.GameObjectId}, dispatched={dispatched}, reason={failure}; awaiting {profile.Evidence}.");
    }

    private void FinishResult()
    {
        _resultFinished = true;
        bool stayInDuty = _ctx.Duty.DungeonId == DungeonCatalog.PalaceOfTheDead.DutyDungeonId ||
            _ctx.Duty.DungeonId == DungeonCatalog.HeavenOnHigh.DutyDungeonId || _ctx.FarmingPlan?.HoldAfterClear == true;
        _navHelper.Cancel();
        _ctx.Navigator.CancelAll();
        _ctx.TerminalRewardsRequired = false;
        if (!_ctx.DutyCompletionObserved) _ctx.MarkDutyCompleted();
        _ctx.TerminalStayRequested = stayInDuty;
        _ctx.StatusLine = Status = stayInDuty
            ? $"{_ctx.Duty.Floor} 層獎勵已領取，FSD 結束。"
            : "100層獎勵已確認，正常退本。";
    }

    private void StopResultReview(string message, DateTime now)
    {
        _navHelper.Cancel();
        _ctx.StatusLine = Status = message;
        _ctx.StatusIsError = true;
        RecordReplayEvent("result-room-review-required", new
        {
            message, at = now, opened = _resultOpened.ToArray(),
            objects = Service.GameObjects.Select(obj => new
            { obj.GameObjectId, obj.BaseId, kind = obj.ObjectKind.ToString(), obj.IsTargetable,
                name = obj.Name.TextValue,
                position = new { obj.Position.X, obj.Position.Y, obj.Position.Z } }).ToArray()
        });
        Service.Log.Info("[ResultRoom] " + message);
    }
}
