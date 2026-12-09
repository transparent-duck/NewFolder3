using System;
using System.Collections.Generic;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Map;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.GameState
{
	/// <summary>
	/// Provides Palantir marker data for the current territory.
	/// Wraps the static PalantirData methods.
	/// </summary>
	public sealed class PalantirProvider
	{
		private const float RoomRadius = 30f;
		private const float RoomLayerTolerance = 8f;

		private byte _cachedFloor = 255;
		private FloorMapKey? _cachedKey;
		private readonly Dictionary<int, List<Vector3>> _trapsByRoom = new();

		public unsafe IReadOnlyList<Vector3> GetTrapPositionsForRoom(InstanceContentDeepDungeon* dd, int roomIndex)
		{
			EnsureRoomIndex(dd);
			return _trapsByRoom.TryGetValue(roomIndex, out var positions) ? positions : Array.Empty<Vector3>();
		}

		public unsafe IReadOnlyList<Vector3> GetCandidatePositionsForRoom(InstanceContentDeepDungeon* dd, int roomIndex)
		{
			EnsureRoomIndex(dd);
			return _trapsByRoom.TryGetValue(roomIndex, out var positions) ? positions : Array.Empty<Vector3>();
		}

		private unsafe void EnsureRoomIndex(InstanceContentDeepDungeon* dd)
		{
			var key = dd == null ? null : FloorMapKey.For(dd);
			if (key.HasValue && _cachedKey == key && _cachedFloor == dd->Floor)
				return;
			_trapsByRoom.Clear();
			_cachedKey = null;
			if (key is not { } layout || FloorMap.Get(layout, dd->Floor) is not { } map)
				return;
			IndexPositions(map.Centers, PalantirData.GetCandidatePositionsCurrentTerritory(), _trapsByRoom);
			_cachedFloor = dd->Floor;
			_cachedKey = layout;
		}

		private static void IndexPositions(Vector3?[] centers, IReadOnlyList<Vector3> positions, Dictionary<int, List<Vector3>> target)
		{
			for (int i = 0; i < positions.Count; i++)
			{
				int roomIndex = FindRoomContaining(centers, positions[i]);
				if (roomIndex < 0)
					continue;

				if (!target.TryGetValue(roomIndex, out var list))
				{
					list = new List<Vector3>();
					target[roomIndex] = list;
				}

				bool duplicate = false;
				for (int existingIndex = 0; existingIndex < list.Count; existingIndex++)
				{
					if (Vector3.DistanceSquared(list[existingIndex], positions[i]) <= 0.100001f * 0.100001f)
					{
						duplicate = true;
						break;
					}
				}

				if (!duplicate)
					list.Add(positions[i]);
			}
		}

		private static int FindRoomContaining(Vector3?[] centers, Vector3 position)
		{
			int bestRoom = -1;
			float bestDistance = float.PositiveInfinity;
			for (int roomIndex = 0; roomIndex < centers.Length; roomIndex++)
			{
				if (centers[roomIndex] is not { } center)
				{
					continue;
				}

				float dx = position.X - center.X;
				float dz = position.Z - center.Z;
				float dy = position.Y - center.Y;
				if (MathF.Abs(dy) > RoomLayerTolerance)
					continue;

				float distance = dx * dx + dz * dz;
				if (distance <= RoomRadius * RoomRadius && distance < bestDistance)
				{
					bestRoom = roomIndex;
					bestDistance = distance;
				}
			}

			return bestRoom;
		}
	}
}
