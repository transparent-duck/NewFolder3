using System.Numerics;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DeepDungeon.Fsd.Dalamud.GameState;

internal static unsafe class DeepDungeonReplayReader
{
    internal static object Capture(float probeYOffset)
    {
        if (!Service.Condition[ConditionFlag.DutyRecorderPlayback] || Service.Condition[ConditionFlag.BetweenAreas] ||
            Service.Condition[ConditionFlag.BetweenAreas51] || Service.LocalPlayer is not { } player)
            throw new InvalidOperationException("A loaded duty recorder playback is required.");
        var replay = ContentsReplayManager.Instance();
        var framework = EventFramework.Instance();
        var dd = framework == null ? null : framework->GetInstanceContentDeepDungeon();
        var ui = UIState.Instance();
        if (replay == null || dd == null || dd->Floor == 0 || ui == null)
            throw new InvalidOperationException("Deep dungeon playback state is unavailable.");

        var party = new List<object>();
        foreach (var member in dd->Party)
            party.Add(new { id = member.EntityId, room = member.RoomIndex });
        var chests = new List<object>();
        foreach (var chest in dd->Chests)
            chests.Add(new { type = chest.ChestType, room = chest.RoomIndex });
        var haters = new List<object>();
        if ((uint)ui->Hater.HaterCount > ui->Hater.Haters.Length)
            throw new InvalidOperationException("Invalid playback enmity list.");
        foreach (var hater in ui->Hater.Haters[..ui->Hater.HaterCount])
            haters.Add(new { id = hater.EntityId, enmity = hater.Enmity });

        var actors = new List<object>();
        var origin = player.Position;
        foreach (var actor in Service.GameObjects)
        {
            if (actor.ObjectKind is not (ObjectKind.BattleNpc or ObjectKind.EventObj or ObjectKind.Treasure)) continue;
            var npc = actor as IBattleNpc;
            actors.Add(new
            {
                id = actor.EntityId, objectId = actor.GameObjectId, baseId = actor.BaseId, kind = actor.ObjectKind.ToString(),
                nameId = npc?.NameId, position = Point(actor.Position), radius = actor.HitboxRadius,
                targetable = actor.IsTargetable, battle = npc == null ? null : Battle(npc),
                sight = npc is { IsTargetable: true, IsDead: false } ? Sight(origin, npc.Position, probeYOffset) : null
            });
        }
        return new
        {
            // PositionMs on the manager advances in seconds, unlike chapter offsets.
            positionSeconds = replay->PositionMs, build = replay->Header.GameBuildRevision,
            timestamp = replay->Header.Timestamp, content = replay->Header.ContentFinderConditionId,
            territory = Service.ClientState.TerritoryType, scene = DeepDungeonSceneObservation.Capture(dd),
            roomFlags = dd->MapData.ToArray().Select(flag => (ushort)flag).ToArray(),
            party, chests, magicite = dd->Magicite.ToArray().Select(value => (int)value).ToArray(),
            status = dd->DeepDungeonStatusId, ban = dd->DeepDungeonBanId, danger = dd->DeepDungeonDangerId,
            hoardCount = dd->HoardCount, returnProgress = dd->ReturnProgress,
            conditionInCombat = Service.Condition[ConditionFlag.InCombat], haters,
            player = new { id = player.EntityId, position = Point(origin), battle = Battle(player),
                ground = CombatPositionNavigation.TryRaycastGround(origin + 1.6f * Vector3.UnitY, 3.2f, out var ground)
                    ? Point(ground) : null },
            probeYOffset, actors
        };
    }

    private static object Battle(IBattleChara actor) => new
    {
        hp = actor.CurrentHp, maxHp = actor.MaxHp, inCombat = ((Character*)actor.Address)->InCombat,
        target = actor.TargetObjectId, cast = actor.IsCasting ? actor.CastActionId : (uint?)null,
        statuses = actor.StatusList.Select(s => new { id = s.StatusId, remaining = s.RemainingTime }).ToArray()
    };

    private static object Sight(Vector3 origin, Vector3 target, float offset)
    {
        var sample = CombatPositionNavigation.SampleSight(origin, target, 0, offset);
        return new
        {
            normal = sample.Normal.ToString(), offset = sample.Offset.ToString(),
            normalHit = sample.Normal == CombatSight.Blocked ? Point(sample.NormalHit) : null,
            offsetHit = sample.Offset == CombatSight.Blocked ? Point(sample.OffsetHit) : null
        };
    }

    private static object Point(Vector3 p) => new { x = p.X, y = p.Y, z = p.Z };
}
