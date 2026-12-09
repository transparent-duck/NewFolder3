using System.Collections.Generic;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.Map;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.GameState
{
	internal sealed record NormalFloorGraphSnapshot(
		int HomeRoomIndex,
		int InitialPlayerRoomIndex,
		IReadOnlyList<int> ReachableRooms,
		int[,] RoomDistances)
	{
		private Dictionary<int, Vector3>? _centers;

		internal unsafe Dictionary<int, Vector3>? GetCompleteCenters(InstanceContentDeepDungeon* dd)
		{
			if (_centers != null) return _centers;
			if (dd == null || ReachableRooms.Count == 0 || FloorMapKey.For(dd) is not { } key ||
			    FloorMap.Get(key, dd->Floor) is not { } map) return null;

			foreach (int room in ReachableRooms)
				if ((uint)room >= map.Centers.Length || !map.Centers[room].HasValue) return null;

			var centers = new Dictionary<int, Vector3>(ReachableRooms.Count);
			foreach (int room in ReachableRooms)
				centers.Add(room, map.Centers[room]!.Value);
			return _centers = centers;
		}
	}
}
