using PreEcho;
using Gameplay.Dalamud.World;
using System;
using System.Collections.Generic;
using System.Numerics;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Floor;
using DeepDungeon.Fsd.Dalamud.Runtime.Helpers;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using DeepDungeon.Fsd.Dalamud;
using DeepDungeon.Fsd.Runtime;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DeepDungeon.Fsd.Dalamud
{
    // Per observed chest. Losing the active navigation region drops its route,
    // never the evidence that a particular sight line was rejected.
    internal sealed class ChestAttempts
    {
        internal DateTime LastDispatch;
        internal Vector3? Target;
        internal readonly List<Vector3> Rejected = new();
        internal const float Limit = 30;
        internal float BlockedSeconds;
        internal float ReplySeconds;
        internal float MissingSeconds;
        internal int Dispatches;
        internal string? LastBlock;
        private int _silentWindows;
        private Vector3 _origin;
        internal Vector3? AlternateFrom => _silentWindows >= 3 ? _origin : null;

        // Only an expired, unanswered call is negative evidence. One alternate
        // stand per chest. Never add this origin to the LOS rejection list.
        internal void NoReply(Vector3 origin)
        {
            if (AlternateFrom.HasValue) return;
            if (_silentWindows == 0 || !NavigationRange.Point.Contains(_origin, origin))
            {
                _origin = origin;
                _silentWindows = 0;
            }
            ++_silentWindows;
        }

        internal void ObserveTarget(Vector3 target)
        {
            if (Target == target) return;
            Target = target;
            Rejected.Clear();
            _silentWindows = 0;
        }
    }

    internal sealed class FsdChestInteraction(FsdSettings configuration, IRunOptionsProvider options,
        ChatWatchers? messages, Action<string, object>? record)
    {
        // Known Deep Dungeon treasure object DataIds
        private const uint SilverCoffer = 0x1EA13D;
        private const uint GoldCoffer = 0x1EA13E;
        private const uint BandedCoffer = 0x1EA1F7;

        // Bronze variants by territory (from BossMod)
        private static readonly HashSet<uint> BronzeChestIDs = new()
        {
            // PotD
            782, 783, 784, 785, 786, 787, 788, 789, 790, 802, 803, 804, 805,
            // HoH
            1036, 1037, 1038, 1039, 1040, 1041, 1042, 1043, 1044, 1045, 1046, 1047, 1048, 1049,
            // EO
            1541, 1542, 1543, 1544, 1545, 1546, 1547, 1548, 1549, 1550, 1551, 1552, 1553, 1554,
            // PT
            1881, 1882, 1883, 1884, 1885, 1886, 1887, 1888, 1889, 1890, 1891, 1892, 1893, 1906, 1907, 1908
        };

		internal static bool IsGold(IGameObject obj) => obj.BaseId == GoldCoffer;
		internal static bool IsSilver(IGameObject obj) => obj.BaseId == SilverCoffer;
		internal static bool IsBanded(IGameObject obj) => obj.BaseId == BandedCoffer;
		internal static bool IsBronze(IGameObject obj) => BronzeChestIDs.Contains(obj.BaseId);
		internal static bool TryClassify(IGameObject obj, out FloorChestKind kind)
		{
			if (IsGold(obj))
			{
				kind = FloorChestKind.Gold;
				return true;
			}
			if (IsSilver(obj))
			{
				kind = FloorChestKind.Silver;
				return true;
			}
			if (IsBronze(obj))
			{
				kind = FloorChestKind.Bronze;
				return true;
			}

			kind = default;
			return false;
		}

        internal NavigationRange Range => new(Math.Clamp(configuration.NecromancerChestInteractDistance, 0.5f, 2f));
        internal static bool SilverSafe => Service.LocalPlayer is { } player && player.CurrentHp >= player.MaxHp * 0.85;

        // A candidate stand has no active camera. The native interaction checks
        // visibility from the actual camera once the player is in range.
        private NavigationRegionGoal Region = CreateRegion(null);
        private Vector3? _alternateFrom;

        private static NavigationRegionGoal CreateRegion(Vector3? alternative) => new(
            static (map, seed) => CombatPositionNavigation.BitmapGroundPoint(map, seed),
            (stand, target, radius, clearance) =>
            {
                if (alternative is { } origin && new NavigationRange(.5f).Contains(origin, stand)) return false;
                var range = new NavigationRange(radius);
                return clearance == 0 ? range.Contains(stand, target) : range.CanStandAt(stand, target);
            });

        private readonly record struct Attempt(ulong Id, Vector3 Target, Vector3 Origin, DateTime At,
            bool InView, uint LocalBlock, ushort ObjectIndex, ChestAttempts History, DateTime FirstCall, bool WaitingCamera = false);
        private Attempt? _pending;

        internal NavigationReceipt Approach(NavigationSurface nav, FloorObjectEvidence target, ChestAttempts attempts)
        {
            attempts.ObserveTarget(target.Position);
            if (Region.TargetId != target.GameObjectId || _alternateFrom != attempts.AlternateFrom)
            {
                nav.Cancel();
                if (_alternateFrom != attempts.AlternateFrom)
                {
                    _alternateFrom = attempts.AlternateFrom;
                    Region = CreateRegion(_alternateFrom);
                }
                Region.Observe(target.GameObjectId, target.Position, Range.Radius, Range.Radius);
                foreach (var rejected in attempts.Rejected) Region.Reject(rejected);
            }
            return nav.StayInRegion(Region, target.GameObjectId, target.Position, Range.Radius, Range.Radius);
        }

        internal bool Awaiting(ChestAttempts attempts) => _pending?.History == attempts;

        internal bool RetryDue(ChestAttempts attempts, DateTime now) =>
            now - attempts.LastDispatch >= InteractionTiming.GetRetryInterval(configuration.AggressiveChestInteraction);

        internal unsafe bool TryDispatch(FloorObjectEvidence target, FloorChestKind? kind, DateTime now,
            ChestAttempts attempts, long sequence, FloorChestLedger ledger)
        {
            bool aggressive = configuration.AggressiveChestInteraction;
            bool Block(string reason)
            {
                if (attempts.LastBlock != reason)
                    record?.Invoke("chest-dispatch-blocked", new { target.GameObjectId, reason, sequence });
                attempts.LastBlock = reason;
                return false;
            }
            if (!DeepDungeonHelper.IsInDeepDungeon() || Service.Condition[ConditionFlag.BetweenAreas] ||
                Service.Condition[ConditionFlag.BetweenAreas51] || Service.LocalPlayer is not { IsDead: false } player)
                return Block("player-unavailable");
            if (!aggressive && Service.Condition[ConditionFlag.Casting]) return Block("casting");
            if (MechanicExecutionState.ActionsBlocked) return Block("mechanic");
            var opts = options.Current;
            bool allowed = kind switch
            {
                FloorChestKind.Bronze => opts.OpenBronze,
                FloorChestKind.Silver => opts.OpenSilver && SilverSafe,
                FloorChestKind.Gold => opts.OpenGold,
                _ => opts.BandedEnabled
            };
            var obj = Service.GameObjects[target.ObjectIndex];
            if (!allowed) return Block("policy");
            if (obj is not { IsTargetable: true } || obj.GameObjectId != target.GameObjectId ||
                obj.EntityId != target.EntityId || obj.BaseId != target.BaseId ||
                obj.Position != target.Position) return Block("object-changed");
            if (!Range.Contains(player.Position, obj.Position)) return Block("distance");
            var origin = player.Position;
            if (_pending is { } last)
            {
                // Aggressive repeats can share a response only at the same
                // object and stand. Leave the last call its full reply window.
                if (last.History != attempts || last.Id != target.GameObjectId || last.Target != target.Position ||
                    !NavigationRange.Point.Contains(last.Origin, origin)) return Block("prior-reply");
                if (last.WaitingCamera) return Block("awaiting-camera");
                if (!aggressive || now - last.FirstCall >= FloorChestLedger.ReplyWindow) return false;
            }
            bool inView = InView(obj);
            var log = RaptureLogModule.Instance();
            int before = log == null ? 0 : log->LogMessageQueue.Count;
            var issued = DateTime.UtcNow;
            var first = _pending?.FirstCall ?? issued;
            // A native message can arrive synchronously inside InteractWithObject.
            var prior = ledger.LastDispatch;
            if (kind.HasValue) ledger.LastDispatch = new(kind.Value, target.EntityId, issued);
            GameInteraction.InteractWith(obj, Range.Radius,
                kind == null, out var failure, out bool dispatched, out var trace);
            if (!dispatched) ledger.LastDispatch = prior;
            // The synchronous queue delta is diagnostic evidence. An unrelated
            // message can arrive during the call. Only known ids affect policy.
            uint localBlock = 0;
            int after = log == null ? 0 : log->LogMessageQueue.Count;
            uint[]? messageIds = null;
            if (after > before)
            {
                messageIds = new uint[after - before];
                for (int i = before; i < after; ++i)
                {
                    uint id = log->LogMessageQueue[i].LogMessageId;
                    messageIds[i - before] = id;
                    if (id is 1308 or 1315) localBlock = id;
                }
            }
            if (dispatched) ++attempts.Dispatches;
            record?.Invoke("chest-dispatch", new { target.GameObjectId, kind, sequence, origin.X, origin.Y, origin.Z,
                dispatched, failure, trace, issued, attempts.Dispatches, attempts.ReplySeconds, attempts.BlockedSeconds,
                queueAvailable = log != null, messageIds });
            if (!dispatched) return Block(failure);
            attempts.LastBlock = null;
            attempts.LastDispatch = issued;
            _pending = new(target.GameObjectId, target.Position, origin, issued, inView, localBlock, target.ObjectIndex, attempts, first);
            return true;
        }

        // Reconcile the original request even while another site is selected.
        // No later action may inherit its rejection or control rights.
        internal void ObserveReply(DateTime now)
        {
            if (_pending is not { } sent) return;
            var block = messages?.LastInteractionBlock ?? default;
            var id = sent.WaitingCamera ? 1315u : sent.LocalBlock;
            if (id == 0 && block.At >= sent.At && block.At - sent.At <= FloorChestLedger.ReplyWindow)
                id = block.Id;
            if (messages?.LastChestOvercap >= sent.FirstCall)
            {
                _pending = null;
                return;
            }
            var window = FloorChestLedger.ReplyWindow;
            if (id == 0 && now - sent.At <= window) return;
            _pending = null;
            // Charge the actual reply window once, even if the active site
            // changed or no decision tick occurred before the window closed.
            var spent = (float)((sent.At - sent.FirstCall) + window).TotalSeconds;
            if (id == 0)
            {
                sent.History.ReplySeconds += spent;
                if (sent.History.Target == sent.Target)
                {
                    bool alternate = sent.History.AlternateFrom.HasValue;
                    sent.History.NoReply(sent.Origin);
                    record?.Invoke("chest-reply-expired", new { sent.Id, sent.At, sent.History.ReplySeconds,
                        tryAlternate = !alternate && sent.History.AlternateFrom.HasValue });
                }
                return;
            }
            if (Service.GameObjects[sent.ObjectIndex] is not { IsTargetable: true } obj ||
                sent.Id != obj.GameObjectId || sent.Target != obj.Position || sent.History.Target != sent.Target)
            {
                record?.Invoke("chest-reply-unmatched", new { sent.Id, sent.At, message = id });
                return;
            }

            // The existing camera controller is already tracking the chest.
            // Let it bring an off-screen object into view before moving.
            bool visible = id == 1315 && InView(obj);
            if (id == 1315 && !visible && now - sent.At < FloorChestLedger.ReplyWindow)
            {
                _pending = sent with { WaitingCamera = true };
                return;
            }

            sent.History.ReplySeconds += Math.Clamp((float)(now - sent.FirstCall).TotalSeconds, 0, spent);
            // If the target was already in view when a delayed 1315 was
            // issued, the same camera state gives us no evidence of recovery.
            bool reframed = visible && (!sent.InView || sent.LocalBlock == 1315);
            record?.Invoke("chest-sight-blocked", new
            {
                targetId = sent.Id, obj.BaseId, message = id, sent.At,
                timing = sent.LocalBlock != 0 ? "during-call" : "reply-window",
                sent.InView, response = reframed ? "back-on-screen" : "change-stand",
                player = new { sent.Origin.X, sent.Origin.Y, sent.Origin.Z },
                chest = new { sent.Target.X, sent.Target.Y, sent.Target.Z }
            });
            if (reframed) return;
            sent.History.Rejected.Add(sent.Origin);
            if (Region.TargetId == sent.Id && Region.Target == sent.Target)
                Region.Reject(sent.Origin);
        }

        private static unsafe bool InView(IGameObject obj)
        {
            var system = TargetSystem.Instance();
            return system != null && system->IsObjectInViewRange(
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address);
        }
    }
}
