using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed class ChestEntry(uint entityId, FloorChestKind kind)
{
    internal uint EntityId { get; } = entityId;
    internal FloorChestKind Kind { get; } = kind;
    internal FloorObjectEvidence Object;
    internal Vector3 Position => Object.Position;
    internal int RoomIndex;
    internal long SeenSequence;
    internal bool SeenTargetable;
    internal bool Resolved;
    internal uint? PendingGoldOvercapSlotIndex;
    internal uint? PendingSilverOvercapStoneRowId;
    internal bool CapacityBlocked;
    internal readonly ChestAttempts Attempts = new();
    internal float InventoryWait;

    internal void CapacityFreed()
    {
        PendingGoldOvercapSlotIndex = PendingSilverOvercapStoneRowId = null;
        CapacityBlocked = false;
        InventoryWait = Attempts.BlockedSeconds = 0;
    }
}

internal readonly record struct LastDispatchedChestInteraction(FloorChestKind Kind, uint EntityId, DateTime DispatchedAtUtc);

internal sealed class FloorChestLedger
{
    internal readonly Dictionary<uint, ChestEntry> Entries = new();
    internal static readonly TimeSpan ReplyWindow = TimeSpan.FromSeconds(1);
    internal LastDispatchedChestInteraction? LastDispatch;
    internal long Sequence { get; private set; }

    internal void Observe(FloorChestEvidence chest, int room, long sequence)
    {
        var obj = chest.Object;
        if (!Entries.TryGetValue(obj.EntityId, out var entry) || entry.Object.GameObjectId != obj.GameObjectId ||
            entry.Kind != chest.Kind)
            Entries[obj.EntityId] = entry = new(obj.EntityId, chest.Kind);
        entry.Object = obj;
        entry.RoomIndex = room;
        entry.SeenSequence = sequence;
        entry.SeenTargetable |= obj.IsTargetable;
        entry.Resolved |= chest.Kind == FloorChestKind.Bronze
            ? chest.State != Treasure.TreasureState.Unopened || (chest.Flags & Treasure.TreasureFlags.Opened) != 0
            : entry.SeenTargetable && !obj.IsTargetable;
    }

    internal bool FinishScan(FloorObjectEvidenceSnapshot evidence)
    {
        Sequence = evidence.RefreshSequence;
        bool removed = false;
        if (evidence.PlayerPosition is { } player)
            foreach (var (id, entry) in Entries)
                if (!entry.Resolved && entry.SeenSequence != Sequence &&
                    Vector3.DistanceSquared(entry.Position, player) < 225f)
                    removed |= Entries.Remove(id);
        return removed;
    }

    internal ChestEntry? Recent(FloorChestKind kind, DateTime now) =>
        LastDispatch is { } last && last.Kind == kind && now - last.DispatchedAtUtc <= ReplyWindow
            ? Entries.GetValueOrDefault(last.EntityId) : null;
}
