using Gameplay.Dalamud.Navigation;
using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using PreEcho;
using NativeActionManager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager;
using NativeBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Gameplay.Dalamud.Encounter;

// One sampler per host. The two banks are owned by the framework thread.
// Planning and rendering retain derived geometry, never live actor storage.
internal sealed unsafe class EncounterSampler
{
    private sealed class Bank
    {
        internal readonly EncounterActors Objects = new();
        private StatusSlot[] _slots = new StatusSlot[128];
        private int _used;

        internal void Clear()
        {
            _used = 0;
            Objects.Clear();
        }

        internal ReadOnlyMemory<StatusSlot> ReadStatuses(NativeBattleChara* character)
        {
            var manager = character->GetStatusManager();
            if (manager == null || manager->NumValidStatuses == 0) return default;
            var start = _used;
            var slots = manager->Status;
            for (int i = 0; i < slots.Length; i++)
            {
                ref readonly var effect = ref slots[i];
                if (effect.StatusId == 0) continue;
                // Earlier ranges keep the original array alive through this publication.
                if (_used == _slots.Length) Array.Resize(ref _slots, _used * 2);
                _slots[_used++] = new(i, effect.StatusId, effect.Param, (uint)effect.SourceObject.Id, effect.RemainingTime);
            }
            return _slots.AsMemory(start, _used - start);
        }
    }

    private Bank _last = new(), _next = new();
    private (ushort Zone, ulong Player)? _world;
    private (byte[] Bytes, string Text)[] _names = [];
    private readonly Dictionary<uint, bool> _ground = [];
    private ushort _zone, _content;

    public void Reset()
    {
        _world = null;
        _last.Clear();
        _next.Clear();
        _names = [];
    }

    private static ulong Identity(IGameObject? obj)
    {
        if (obj == null) return 0;
        ulong key = obj.EntityId;
        if (key is 0 or 0xE0000000) key = obj.GameObjectId;
        return key is 0xE0000000 or >= 0xFF00000000000000UL ? 0 : key;
    }

    public EncounterWorldFrame Capture(MechanicCastLocationCache? locations, DateTime now,
        DisplacementTimingTracker displacements, EncounterEventBuffer buffer)
    {
        var zone = (ushort)Service.ClientState.TerritoryType;
        var local = Service.LocalPlayer;
        var player = Identity(local);
        var packets = buffer.Drain(zone, player);
        var pending = local != null && (displacements.HasPendingReceipts || HasLocalDisplacement(packets, player))
            ? CapturePendingDisplacements((NativeCharacter*)local.Address) : [];

        SampleObjects(locations, now);
        List<MechanicTimelineObservation>? clocks = null;
        if (pending.Length > 0)
            foreach (ref readonly var actor in _next.Objects.Rows)
                if (displacements.TryGetTimelineAction(pending, packets, player, actor.EntityId, out var action, out var sequence)
                    && Service.GameObjects.SearchByEntityId((uint)actor.EntityId) is { } source
                    && MechanicTimelineReader.Capture((NativeCharacter*)source.Address, actor.EntityId, action, sequence, now) is { } clock)
                    (clocks ??= []).Add(clock);

        if (zone != _zone)
        {
            _content = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                .GetRowOrDefault(zone)?.ContentFinderCondition.ValueNullable?.RowId is { } row ? (ushort)row : (ushort)0;
            _zone = zone;
        }
        var frame = new EncounterWorldFrame(now, zone, _content, player, Identity(Service.TargetManager.Target),
            Party(player, zone), _next.Objects)
        {
            Events = EncounterActorObservations.Append(_world == (zone, player) ? _last.Objects : null, _next.Objects, packets, now),
            PendingDisplacements = pending, ActionTimelines = clocks?.ToArray() ?? [],
            Displacement = local == null ? null : NativeDisplacementReader.Capture((NativeCharacter*)local.Address, now)
        };
        _world = (zone, player);
        (_last, _next) = (_next, _last);
        return frame;
    }

    private void SampleObjects(MechanicCastLocationCache? locations, DateTime now)
    {
        _next.Clear();
        var table = Service.GameObjects;
        if (_names.Length < table.Length) Array.Resize(ref _names, table.Length);
        for (int slot = 0; slot < table.Length; slot++)
        {
            if (table[slot] is not { Address: not 0 } obj) continue;
            var key = Identity(obj);
            if (key == 0) continue;
            var native = (NativeGameObject*)obj.Address;
            // Decode SeString only on a byte change, including same-slot replacements.
            ref var cached = ref _names[slot];
            var bytes = native->GetName().AsSpan();
            if (cached.Bytes == null || !bytes.SequenceEqual(cached.Bytes))
                cached = (bytes.ToArray(), obj.Name.TextValue);

            var actor = new EncounterActor(key, obj.BaseId)
            {
                SpawnIndex = slot, LayoutID = native->LayoutId, Name = cached.Text,
                ObjectKind = (byte)obj.ObjectKind, SubKind = obj.SubKind,
                Position = obj.Position, Rotation = obj.Rotation, HitboxRadius = obj.HitboxRadius,
                OwnerId = obj.OwnerId, TargetId = obj.TargetObjectId,
                IsDead = obj.IsDead, IsTargetable = obj.IsTargetable,
                IsAlly = !native->IsCharacter() || NativeActionManager.ClassifyTarget((NativeCharacter*)native) != NativeActionManager.TargetCategory.Enemy,
                FateId = native->FateId, EventState = native->EventState, Renderflags = (int)native->RenderFlags
            };
            if (obj is IBattleChara battle)
            {
                var character = (NativeBattleChara*)native;
                ref readonly var link = ref character->Vfx.Tethers[0];
                actor = actor with
                {
                    ClassJobId = battle.ClassJob.RowId, Level = battle.Level, NameID = battle.NameId,
                    CurHp = battle.CurrentHp, MaxHp = battle.MaxHp, ShieldPercent = battle.ShieldPercentage,
                    CurMp = battle.CurrentMp, MaxMp = battle.MaxMp, InCombat = character->InCombat,
                    TetherId = link.Id, TetherTargetId = link.Id == 0 ? 0 : link.TargetId,
                    ModelState = character->Timeline.ModelState, AnimState1 = character->Timeline.AnimationState[0],
                    AnimState2 = character->Timeline.AnimationState[1], Statuses = _next.ReadStatuses(character),
                    Cast = ReadCast(character, battle, locations, now)
                };
            }
            _next.Objects.Add(actor);
        }
    }

    private CastObservation? ReadCast(NativeBattleChara* character, IBattleChara actor,
        MechanicCastLocationCache? locations, DateTime now)
    {
        var info = character->GetCastInfo();
        if (info == null || !info->IsCasting || info->ActionId == 0 ||
            !float.IsFinite(info->CurrentCastTime) || !float.IsFinite(info->TotalCastTime))
        {
            locations?.Forget(actor.EntityId);
            return null;
        }
        var action = info->ActionId;
        var spell = info->ActionType == SpellActionType;
        var elapsed = Math.Clamp(info->CurrentCastTime, 0, Math.Max(0, info->TotalCastTime));
        if (locations == null || !locations.TryGet(actor.EntityId, action, info->ActionType, now, elapsed, out var point, out var facing))
        {
            if (spell && !_ground.ContainsKey(action))
                _ground[action] = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(action)?.TargetArea ?? false;
            point = spell && _ground[action] ? info->TargetLocation : Service.GameObjects.SearchById(info->TargetId)?.Position ?? actor.Position;
            facing = float.IsFinite(character->CastRotation) ? character->CastRotation : 0;
            locations?.RememberFallback(actor.EntityId, action, info->ActionType, now, elapsed, info->TotalCastTime, point, facing);
        }
        return new(action, info->TargetId, point, facing, info->TotalCastTime)
        {
            IsSpell = spell, ElapsedTime = elapsed, Interruptible = info->Interruptible
        };
    }

    private static ulong[] Party(ulong player, ushort zone)
    {
        if (player == 0) return [];
        Span<ulong> ids = stackalloc ulong[8];
        ids[0] = player;
        int used = 1;
        var party = Service.PartyList;
        for (int i = 0; i < party.Length && used < ids.Length; i++)
            if (party[i]?.EntityId is { } member && member is not (0 or 0xE0000000) && member != player)
                ids[used++] = member;

        if (zone is 1038 or 995 && used < ids.Length)
        {
            var ui = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
            if (ui != null && ui->Buddy.DutyHelperInfo.HasHelpers && ui->Buddy.DutyHelperInfo.DutyHelpers != null)
                for (int i = 0; i < 7 && used < ids.Length; i++)
                {
                    ulong helper = ui->Buddy.DutyHelperInfo.DutyHelpers[i].EntityId;
                    if (helper is not (0 or 0xE0000000) && !ids[..used].Contains(helper) && Service.GameObjects.SearchById(helper) != null)
                        ids[used++] = helper;
                }
        }
        return ids[..used].ToArray();
    }

    private const byte SpellActionType = 1;
    private static bool HasLocalDisplacement(ReadOnlySpan<EncounterEvent> events, ulong player)
    {
        foreach (var signal in events)
            if (signal is ActionResolution effect && effect.Displaces(player)) return true;
        return false;
    }

    private static unsafe MechanicPendingDisplacement[] CapturePendingDisplacements(NativeCharacter* player)
    {
        var handler = player->GetActionEffectHandler();
        if (handler == null) return [];
        List<MechanicPendingDisplacement>? pending = null;
        foreach (ref readonly var entry in handler->IncomingEffects)
        {
            if (entry.GlobalSequence == 0 || entry.TargetConfirmed || entry.ActionType != SpellActionType)
                continue;
            var copy = entry.Effects;
            var effects = (ulong*)&copy;
            for (var i = 0; i < 8; ++i)
            {
                if ((byte)effects[i] is not (31 or 32 or 33)) continue;
                (pending ??= new()).Add(new(entry.GlobalSequence, entry.ActionId, entry.Source.ObjectId));
                break;
            }
        }
        return pending?.ToArray() ?? [];
    }
}
