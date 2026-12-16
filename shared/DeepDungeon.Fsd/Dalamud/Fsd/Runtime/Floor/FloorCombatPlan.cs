using System.Numerics;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Enums;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Runtime.Combat;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal enum PullScope { Any, SelectedOnly, None }

// A frame-local view of combat. Movement can approach an obstructed
// threat while the rotation attacks a different visible enemy.
internal readonly record struct FloorCombatPlan(bool InCombat, bool PassageOpen, EnemyChaseTarget? Pursuit,
    IBattleNpc? Attack, bool Urgent, bool NeedsProtection, bool Productive, ulong? Preference = null)
{
    internal PullScope Pulls { get; init; }
    internal bool AllowPull => !InCombat && !PassageOpen && Pulls != PullScope.None;

    internal static unsafe FloorCombatPlan Observe(RunContext context, ulong sticky, ulong blocked,
        (ulong Id, DateTime At) damage, FloorObjectEvidenceSnapshot? evidence = null)
    {
        var player = Service.LocalPlayer;
        bool combat = Service.Condition[ConditionFlag.InCombat];
        bool open = context.Duty.PassageOpen;
        var ui = UIState.Instance();
        if (player == null || ui == null) return new(combat, open, null, null, false, false, false);

        var hate = &ui->Hater;
        int count = Math.Clamp(hate->HaterCount, 0, 32);
        if (count == 0)
        {
            // Remove a source from range before walking past it for another kill.
            // No extra pull for an open passage, no chase to acquire a distant caster.
            var source = !combat && !open && !GroundPullHeight.Suspended && evidence?.AmbientCasters is { Length: > 0 } casters
                ? AvailableCaster(context, casters, player.Position, sticky) : null;
            return new(combat, open, source == null ? null : new(source.GameObjectId, source.Position),
                source, false, false, false);
        }
        var position = player.Position;
        float range = context.CombatAssist.GetEngageRange();
        var actual = Service.TargetManager.Target?.GameObjectId ?? 0;
        bool output = FloorAttackPriority.HasOutput(actual, damage.Id, DateTime.UtcNow - damage.At);
        IBattleNpc? focus = null, visible = null;
        FloorAttackPriority best = default;
        bool urgent = false, protect = false;
        float nearest = float.MaxValue;
        for (int i = 0; i < count; ++i)
        {
            var id = hate->Haters[i].EntityId;
            if (id == 0 || Service.GameObjects.SearchByEntityId(id) is not IBattleNpc npc || !Candidate(npc)) continue;
            var key = npc.GameObjectId;
            bool danger = context.IsPullExcluded(npc);
            protect |= context.OrthosPull.Blocks(npc.NameId);
            var d = DistanceSquared(position, npc.Position);
            // Retain ordinary pursuit across small distance changes. Resolve
            // multiple dangerous pulls by finishing the lowest-HP one first.
            bool prefer = focus == null || danger && !urgent;
            if (focus != null && danger == urgent)
                prefer = danger
                    ? npc.CurrentHp < focus.CurrentHp || npc.CurrentHp == focus.CurrentHp && key < focus.GameObjectId
                    : focus.GameObjectId != sticky && (key == sticky || d < nearest);
            if (prefer)
            {
                focus = npc;
                nearest = d;
                urgent = danger;
            }

            var rank = new FloorAttackPriority(key, danger, output && actual == key,
                d <= range * range, blocked != 0 ? key != blocked : key == sticky, npc.CurrentHp, d);
            if ((visible == null || rank.Precedes(best)) && !CombatTargetRequest.IsSightBlocked(position, npc.Position))
            {
                visible = npc;
                best = rank;
            }
        }
        // Never abandon the only attacker. A blocked stance may yield to
        // another immediate opportunity of the same urgency.
        if (visible != null && best.Urgent == urgent &&
            (best.Productive || focus?.GameObjectId == blocked && best.Near))
            focus = visible;
        return new(combat || focus != null, open, focus == null ? null : new(focus.GameObjectId, focus.Position),
            visible, urgent, protect, best.Productive && best.Urgent == urgent);
    }

    private static IBattleNpc? AvailableCaster(RunContext context, OrthosAmbientCaster[] casters, Vector3 player, ulong sticky)
    {
        float range = context.CombatAssist.GetEngageRange();
        IBattleNpc? best = null;
        float nearest = float.PositiveInfinity;
        foreach (var caster in casters)
        {
            if (Service.GameObjects.SearchById(caster.Id) is not IBattleNpc npc || !Candidate(npc) ||
                !OrthosAmbientCaster.IsSource(npc.NameId)) continue;
            float d = DistanceSquared(player, npc.Position);
            if (d > range * range || d >= nearest && caster.Id != sticky ||
                context.IsPullExcluded(npc) || context.IsCombatTargetSuppressed(caster.Id) ||
                !CombatPositionNavigation.CheckAttack(player, npc.Position, range).Allowed) continue;
            if (caster.Id == sticky) return npc;
            best = npc;
            nearest = d;
        }
        return best;
    }

    internal CombatTargetChoice ChooseAttack(RunContext context, Vector3 player, float range)
    {
        if (InCombat)
            return new(Attack, Urgent ? "threat" : "aggro", HoldFire: Attack == null);
        if (!AllowPull) return new(null, Pulls == PullScope.None ? "retreat" : "passage", HoldFire: true);
        // A necessary pull may use the quiet window. Do not start an
        // unrelated fight mid-crossing, even if another target is visible.
        if (Pulls == PullScope.SelectedOnly && Preference == null)
            return new(null, "transit", HoldFire: true);
        if (Attack != null && (Preference == null || Preference == Attack.GameObjectId) &&
            !context.IsCombatTargetSuppressed(Attack.GameObjectId))
            return new(Attack, "ambient-caster");

        IBattleNpc? selected = null;
        FloorAttackPriority best = default;
        foreach (var obj in Service.GameObjects)
        {
            if (obj is not IBattleNpc npc || !Candidate(npc)) continue;
            var id = npc.GameObjectId;
            var d = DistanceSquared(player, npc.Position);
            if (Pulls == PullScope.SelectedOnly && id != Preference) continue;
            var rank = FloorAttackPriority.Pull(id, Preference, d, range);
            if (selected != null && !rank.Precedes(best)) continue;
            if (context.IsPullExcluded(npc) || context.IsCombatTargetSuppressed(id) ||
                context.OrthosPull.IsHeavy(npc.NameId) && id != Preference ||
                CombatTargetRequest.IsSightBlocked(player, npc.Position)) continue;
            selected = npc;
            best = rank;
        }
        return new(selected, selected == null ? "no-pull" : best.Preferred ? "pursuit" : "opportunity",
            HoldFire: selected == null);
    }

    private static bool Candidate(IBattleNpc npc) =>
        (BattleNpcSubKind)npc.SubKind == BattleNpcSubKind.Combatant &&
        npc is { IsTargetable: true, IsDead: false, CurrentHp: > 0 };

    private static float DistanceSquared(Vector3 a, Vector3 b) =>
        Vector2.DistanceSquared(new(a.X, a.Z), new(b.X, b.Z));
}
