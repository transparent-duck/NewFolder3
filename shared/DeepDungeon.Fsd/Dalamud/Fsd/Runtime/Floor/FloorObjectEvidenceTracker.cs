using System;
using System.Collections.Generic;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor
{
	internal enum FloorChestKind
	{
		Bronze,
		Silver,
		Gold
	}

	internal readonly record struct FloorObjectEvidence(
		ushort ObjectIndex,
		ulong GameObjectId,
		uint EntityId,
		uint BaseId,
		Vector3 Position,
		bool IsTargetable,
		string ObjectKind,
		byte NativeCurrentDistance,
        ushort SharedTimelineState = 0);

	internal readonly record struct FloorChestEvidence(
		FloorObjectEvidence Object,
		FloorChestKind Kind,
		Treasure.TreasureState State,
		Treasure.TreasureFlags Flags);

	internal readonly record struct FloorHoardIndicatorEvidence(
		FloorObjectEvidence Object,
		string Name,
		string ObjectKind,
		byte SubKind,
		string Address);

	internal sealed record FloorObjectEvidenceSnapshot(
		bool Available,
		long Version,
		long RefreshSequence,
		DateTime CapturedAtUtc,
		Vector3? PlayerPosition,
		int ScannedObjectCount,
		IReadOnlyList<FloorChestEvidence> Chests,
		IReadOnlyList<FloorObjectEvidence> BandedChests,
		IReadOnlyList<FloorHoardIndicatorEvidence> HoardIndicators,
		IReadOnlyList<FloorObjectEvidence> SightTrapIndicators,
		IReadOnlyList<FloorObjectEvidence> PassageActors,
        bool UneiPresent = false)
    {
        internal OrthosAmbientCaster[] AmbientCasters { get; init; } = [];
    }

	internal readonly record struct FloorObjectEvidenceRefreshResult(
		bool Attempted,
		bool WasInvalidated,
		bool MaterialChanged,
		bool ScanCompleted,
		FloorObjectEvidenceSnapshot? Snapshot);

	internal sealed class FloorObjectEvidenceTracker : IDisposable
	{
		private const long RefreshIntervalMs = 100;
		private long _lastRefreshAtMs;
		private long _invalidationVersion;
		private long _consumedInvalidationVersion;
		private long _lastErrorAtMs;

		public FloorObjectEvidenceSnapshot? Current { get; private set; }
		public long RefreshCount { get; private set; }
		public long FullScanCount { get; private set; }
		public long InvalidationCount => _invalidationVersion;
		public bool IsDisposed { get; private set; }

		public void Invalidate()
		{
			if (!IsDisposed)
				_invalidationVersion++;
		}

		public unsafe FloorObjectEvidenceRefreshResult RefreshIfDue(uint dungeonId)
		{
			if (IsDisposed)
				return default;

			long nowMs = Environment.TickCount64;
			var decision = FloorObjectEvidenceRefreshPlanner.Decide(new FloorObjectEvidenceRefreshSnapshot(
				nowMs,
				_lastRefreshAtMs,
				_invalidationVersion,
				_consumedInvalidationVersion,
				Current != null,
				RefreshIntervalMs));
			if (!decision.ShouldRefresh)
				return default;

			_lastRefreshAtMs = nowMs;
			_consumedInvalidationVersion = _invalidationVersion;
			RefreshCount++;
			int scannedObjectCount = 0;
			Vector3? playerPosition = Service.LocalPlayer?.Position;
			try
			{
				var banded = new List<FloorObjectEvidence>();
				var chests = new List<FloorChestEvidence>();
				var hoardIndicators = new List<FloorHoardIndicatorEvidence>();
				var sightTrapIndicators = new List<FloorObjectEvidence>();
				var passageActors = new List<FloorObjectEvidence>();
                bool uneiPresent = false;
                List<OrthosAmbientCaster>? ambient = null;
				foreach (var obj in Service.GameObjects)
				{
					if (obj == null)
						continue;
					scannedObjectCount++;
                    if (dungeonId == 3 && obj is global::Dalamud.Game.ClientState.Objects.Types.IBattleNpc
                        { IsDead: false, CurrentHp: > 0 } npc)
                    {
                        if (npc.NameId == OrthosDemiclones.UneiNameId) uneiPresent = true;
                        else if (npc.IsTargetable && OrthosAmbientCaster.IsSource(npc.NameId))
                            (ambient ??= []).Add(new(npc.GameObjectId, npc.Position));
                    }
					var evidence = new FloorObjectEvidence(
						obj.ObjectIndex,
						obj.GameObjectId,
						obj.EntityId,
						obj.BaseId,
						obj.Position,
						obj.IsTargetable,
						obj.ObjectKind.ToString(),
						obj.CurrentDistance,
                        obj.ObjectKind == global::Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj &&
                            PassageLocator.IsPassageBase(obj.BaseId)
                            ? ((EventObject*)obj.Address)->SharedTimelineState : (ushort)0);

					if (FsdChestInteraction.IsBanded(obj)) banded.Add(evidence);
					else if (FsdChestInteraction.TryClassify(obj, out var chestKind))
					{
						bool isTreasureObject = obj.ObjectKind == global::Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Treasure;
						var treasure = isTreasureObject ? (Treasure*)obj.Address : null;
						chests.Add(new FloorChestEvidence(
							evidence,
							chestKind,
							treasure != null ? treasure->State : Treasure.TreasureState.Unopened,
							treasure != null ? treasure->Flags : Treasure.TreasureFlags.None));
					}
					if (obj.BaseId == BandedChestLocator.HoardIndicatorBaseId)
					{
						hoardIndicators.Add(new FloorHoardIndicatorEvidence(
							evidence,
							obj.Name.ToString(),
							obj.ObjectKind.ToString(),
							obj.SubKind,
							$"0x{obj.Address.ToInt64():X}"));
					}
					if (IsSightTrapIndicatorBaseId(dungeonId, obj.BaseId))
						sightTrapIndicators.Add(evidence);
					if (PassageLocator.IsPassageBase(obj.BaseId))
						passageActors.Add(evidence);

				}
				FullScanCount = FloorObjectEvidenceRefreshPlanner.NextCompletedScanCount(FullScanCount, scanCompleted: true);

				bool changed = Current == null ||
				               !Current.Available ||
                               Current.UneiPresent != uneiPresent ||
                               Current.AmbientCasters.Length != (ambient?.Count ?? 0) ||
				               !ObjectSequenceEqual(Current.BandedChests, banded) ||
				               !ChestSequenceEqual(Current.Chests, chests) ||
				               !HoardIndicatorSequenceEqual(Current.HoardIndicators, hoardIndicators) ||
				               !ObjectSequenceEqual(Current.SightTrapIndicators, sightTrapIndicators) ||
				               !ObjectSequenceEqual(Current.PassageActors, passageActors);
				long version = FloorObjectEvidenceRefreshPlanner.NextMaterialVersion(Current?.Version ?? 0, Current != null, changed);
				Current = new FloorObjectEvidenceSnapshot(
					true,
					version,
					RefreshCount,
					DateTime.UtcNow,
					playerPosition,
					scannedObjectCount,
					chests.ToArray(),
					banded.ToArray(),
					hoardIndicators.ToArray(),
					sightTrapIndicators.ToArray(),
					passageActors.ToArray(), uneiPresent) { AmbientCasters = ambient?.ToArray() ?? [] };
				return new FloorObjectEvidenceRefreshResult(true, decision.WasInvalidated, changed, true, Current);
			}
			catch (Exception ex)
			{
				bool changed = Current == null || Current.Available;
				long version = FloorObjectEvidenceRefreshPlanner.NextMaterialVersion(Current?.Version ?? 0, Current != null, changed);
				Current = new FloorObjectEvidenceSnapshot(
					false,
					version,
					RefreshCount,
					DateTime.UtcNow,
					playerPosition,
					scannedObjectCount,
					Array.Empty<FloorChestEvidence>(),
					Array.Empty<FloorObjectEvidence>(),
					Array.Empty<FloorHoardIndicatorEvidence>(),
					Array.Empty<FloorObjectEvidence>(),
					Array.Empty<FloorObjectEvidence>());
				if (changed || _lastErrorAtMs == 0 || nowMs - _lastErrorAtMs >= 2000)
				{
					_lastErrorAtMs = nowMs;
					Service.Log.Error($"[FloorObjectEvidence] Refresh failed: {ex}");
				}
				return new FloorObjectEvidenceRefreshResult(true, decision.WasInvalidated, changed, false, Current);
			}
		}

		internal static bool IsSightTrapIndicatorBaseId(uint dungeonId, uint baseId)
		{
			// Shared Sight trap indicator BaseIds across Deep Dungeons.
			if (baseId >= 2007182 && baseId <= 2007185)
				return true;

			// Dungeon-specific Sight indicators. The hoard indicator (2007542) is separate.
			return dungeonId switch
			{
				1 => baseId == 2007186, // Palace of the Dead
				2 => baseId == 2009504, // Heaven on High
				3 => baseId == 2013284, // Orthos F27 ARR: spawned with 2007182 after Sight (6260).
				4 => baseId == 2014939, // Pilgrim's Traverse
				_ => false
			};
		}

		public void Dispose()
		{
			IsDisposed = true;
			Current = null;
		}

		private static bool ObjectSequenceEqual(
			IReadOnlyList<FloorObjectEvidence> left,
			IReadOnlyList<FloorObjectEvidence> right)
		{
			if (left.Count != right.Count)
				return false;
			for (int i = 0; i < left.Count; i++)
			{
				if (!MaterialEquals(left[i], right[i]))
					return false;
			}
			return true;
		}

		private static bool ChestSequenceEqual(
			IReadOnlyList<FloorChestEvidence> left,
			IReadOnlyList<FloorChestEvidence> right)
		{
			if (left.Count != right.Count)
				return false;
			for (int i = 0; i < left.Count; i++)
			{
				if (!MaterialEquals(left[i].Object, right[i].Object) ||
				    left[i].Kind != right[i].Kind ||
				    left[i].State != right[i].State ||
				    left[i].Flags != right[i].Flags)
				{
					return false;
				}
			}
			return true;
		}

		private static bool HoardIndicatorSequenceEqual(
			IReadOnlyList<FloorHoardIndicatorEvidence> left,
			IReadOnlyList<FloorHoardIndicatorEvidence> right)
		{
			if (left.Count != right.Count)
				return false;
			for (int i = 0; i < left.Count; i++)
			{
				if (!MaterialEquals(left[i].Object, right[i].Object) ||
				    left[i].Name != right[i].Name ||
				    left[i].ObjectKind != right[i].ObjectKind ||
				    left[i].SubKind != right[i].SubKind ||
				    left[i].Address != right[i].Address)
				{
					return false;
				}
			}
			return true;
		}

		private static bool MaterialEquals(
			in FloorObjectEvidence left,
			in FloorObjectEvidence right) =>
			left.ObjectIndex == right.ObjectIndex &&
			left.GameObjectId == right.GameObjectId &&
			left.EntityId == right.EntityId &&
			left.BaseId == right.BaseId &&
			left.Position == right.Position &&
			left.IsTargetable == right.IsTargetable &&
			left.ObjectKind == right.ObjectKind &&
            left.SharedTimelineState == right.SharedTimelineState;
	}
}
