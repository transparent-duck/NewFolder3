using MasterPlayer.MechanicRuntime;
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
    internal sealed class FsdChestInteraction(FsdSettings configuration, IRunOptionsProvider options,
        ChatWatchers? messages, Action<string, object> record)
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
        internal NavigationRegionGoal Region { get; } = new(
            static (map, seed) => CombatPositionNavigation.BitmapGroundPoint(map, seed),
            static (stand, target, radius, clearance) =>
            {
                var range = new NavigationRange(radius);
                return clearance == 0 ? range.Contains(stand, target) : range.CanStandAt(stand, target);
            });

        private readonly record struct Attempt(ulong Id, Vector3 Target, Vector3 Origin, DateTime At,
            bool InView, uint LocalBlock);
        private Attempt? _pending;

        internal unsafe bool TryDispatch(FloorObjectEvidence target, FloorChestKind? kind, DateTime now, ref DateTime lastDispatch)
        {
            bool aggressive = configuration.AggressiveChestInteraction;
            bool ready = now - lastDispatch >= InteractionTiming.GetRetryInterval(aggressive);
            if (!ready && (_pending is not { } pending ||
                pending.LocalBlock == 0 && messages?.LastInteractionBlock.At < pending.At)) return false;
            if (!DeepDungeonHelper.IsInDeepDungeon() || Service.Condition[ConditionFlag.BetweenAreas] ||
                Service.Condition[ConditionFlag.BetweenAreas51] || (!aggressive && Service.Condition[ConditionFlag.Casting]) ||
                Service.LocalPlayer is not { IsDead: false } player) return false;
            var opts = options.Current;
            bool allowed = kind switch
            {
                FloorChestKind.Bronze => opts.OpenBronze,
                FloorChestKind.Silver => opts.OpenSilver && SilverSafe,
                FloorChestKind.Gold => opts.OpenGold,
                _ => opts.BandedEnabled
            };
            var obj = Service.GameObjects[target.ObjectIndex];
            if (!allowed || obj is not { IsTargetable: true } || obj.GameObjectId != target.GameObjectId ||
                obj.EntityId != target.EntityId || obj.BaseId != target.BaseId ||
                !Range.Contains(player.Position, obj.Position)) return false;
            var origin = player.Position;
            if (RecoverBlockedInteraction(obj, origin, now) || !ready) return false;

            bool inView = InView(obj);
            var log = RaptureLogModule.Instance();
            int before = log == null ? 0 : log->LogMessageQueue.Count;
            var issued = DateTime.UtcNow;
            GameInteraction.InteractWith(obj, Range.Radius,
                kind == null, out _, out bool dispatched, out _);
            if (!dispatched) return false;
            lastDispatch = now;
            uint localBlock = 0;
            if (log != null)
                for (int i = before; i < log->LogMessageQueue.Count; ++i)
                    if (log->LogMessageQueue[i].LogMessageId is 1308 or 1315)
                        localBlock = log->LogMessageQueue[i].LogMessageId;
            _pending = new(target.GameObjectId, target.Position, origin, issued, inView, localBlock);
            return true;
        }

        private bool RecoverBlockedInteraction(IGameObject obj, Vector3 player, DateTime now)
        {
            if (_pending is not { } sent) return false;
            // Log messages carry no target. Correlate a delayed message only
            // while this same live chest is still awaiting an interaction.
            if (sent.Id != obj.GameObjectId || sent.Target != obj.Position ||
                Region.TargetId != sent.Id || !Region.Holding || !NavigationRange.Point.Contains(sent.Origin, player) ||
                messages?.LastChestOvercap >= sent.At)
            {
                _pending = null;
                return false;
            }

            var block = messages?.LastInteractionBlock ?? default;
            var id = sent.LocalBlock;
            if (id == 0 && block.At >= sent.At && block.At - sent.At <= FloorChestLedger.ReplyWindow)
                id = block.Id;
            if (id == 0) return false;

            // The existing camera controller is already tracking the chest.
            // Let it bring an off-screen object into view before moving.
            bool visible = id == 1315 && InView(obj);
            if (id == 1315 && !visible && now - sent.At < FloorChestLedger.ReplyWindow)
                return true;

            // If the target was already in view when a delayed 1315 was
            // issued, the same camera state gives us no evidence of recovery.
            bool reframed = visible && (!sent.InView || sent.LocalBlock == 1315);
            _pending = null;
            record("chest-sight-blocked", new
            {
                targetId = sent.Id, obj.BaseId, message = id, sent.At,
                timing = sent.LocalBlock != 0 ? "during-call" : "reply-window",
                sent.InView, response = reframed ? "back-on-screen" : "change-stand",
                player = new { player.X, player.Y, player.Z },
                chest = new { sent.Target.X, sent.Target.Y, sent.Target.Z }
            });
            if (reframed) return false;
            Region.Reject(sent.Origin);
            return true;
        }

        private static unsafe bool InView(IGameObject obj)
        {
            var system = TargetSystem.Instance();
            return system != null && system->IsObjectInViewRange(
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address);
        }
    }
}
