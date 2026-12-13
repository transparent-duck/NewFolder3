using System;
using System.Numerics;
using MasterPlayer.MechanicRuntime;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using NativeActionManager = FFXIVClientStructs.FFXIV.Client.Game.ActionManager;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Combat;

/// <summary>
/// Shared combat-assist policy used by both manual banded farming and FullSelfDelving controllers.
/// Encapsulates target selection. Attacks are owned by the selected rotation plugin.
/// Run-scoped state is maintained between calls.
/// </summary>
internal sealed class CombatAssistPolicy
{
    private readonly ICombatTargetProvider _encounter = new EncounterTargetProvider();
    private readonly ICombatTargetProvider _default = new DefaultTargetProvider();
    private CombatTargetChoice _decision;
    private DateTime _decisionFrame;
    internal string? TargetSource => _decision.Source;
    internal ulong SelectedId { get; private set; }
    internal Floor.OrthosGroundPull? GroundPull { get; set; }

    internal void Suspend()
    {
        GroundPull?.Interrupt();
        // Release only our last selection; a user's unrelated target is not ours.
        if (SelectedId != 0 && Service.TargetManager.Target?.GameObjectId == SelectedId)
            Service.TargetManager.Target = null;
        SelectedId = 0;
        _decision = default;
        _decisionFrame = default;
    }

    // Cache the navigation decision once per frame. Attack-side sight filtering
    // must not replace it, so navigation can still approach an obstructed target.
    private CombatTargetChoice Select(in CombatTargetRequest request)
    {
        var frame = Service.Framework.LastUpdateUTC;
        if (_decisionFrame == frame) return _decision;
        _decisionFrame = frame;
        _decision = Choose(request);
        SelectedId = _decision.Target?.GameObjectId ?? 0;
        return _decision;
    }

    private CombatTargetChoice Choose(in CombatTargetRequest request) =>
        _encounter.TrySelect(request, out var choice) || _default.TrySelect(request, out choice)
            ? choice
            : default;

    // Filter the attack sidecar only. Navigation can still approach its
    // independently selected target when that target is behind a wall.
    private CombatTargetChoice SelectAttack(in CombatTargetRequest request, Vector3 position)
    {
        if (GroundPull is { } pull)
        {
            // Never substitute a nearby target while the player's height is changing.
            if (pull.Ready && request.Context?.ClearingTargetId == pull.TargetId &&
                Service.GameObjects.SearchById(pull.TargetId) is IBattleChara { IsDead: false, IsTargetable: true } enemy)
                return new(enemy, "ground-pull");
            return new(null, "ground-pull", HoldFire: true);
        }
        if (!request.BossFloor && request.Context?.ClearingTargetId is { } targetId)
        {
            var selected = Service.GameObjects.SearchById(targetId) as IBattleChara;
            if (selected is { IsDead: false, IsTargetable: true, CurrentHp: > 0 } &&
                request.Allowed(selected) &&
                CombatPositionNavigation.CheckAttack(position, selected.Position, request.Range).Allowed)
                return new(selected, "clearing-target");
            // An obstructed chase target does not own the attack channel.
            var nearby = Choose(request with { SightOrigin = position });
            return nearby.Target == null ? nearby with { HoldFire = true } : nearby;
        }

        var choice = Select(request);
        if (choice.Target is not { } target || !CombatTargetRequest.IsSightBlocked(position, target.Position))
            return choice;
        choice = Choose(request with { SightOrigin = position });
        return choice.Target == null ? choice with { HoldFire = true } : choice;
    }

    private static void Apply(in CombatTargetChoice decision)
    {
        if (decision.Target is { IsDead: false, IsTargetable: true } target)
        {
            if (Service.TargetManager.Target?.GameObjectId != target.GameObjectId)
                Service.TargetManager.Target = target;
        }
        else if (decision.HoldFire && Service.TargetManager.Target is IBattleNpc)
            Service.TargetManager.Target = null;
    }

    internal (Vector3 Position, float Radius)? SelectForNavigation(RunContext ctx, EncounterPlanningSnapshot snapshot)
    {
        var choice = Select(new(ctx, true, Service.Condition[ConditionFlag.InCombat], ctx.Duty.PassageOpen,
            GetEngageRange(), snapshot));
        Apply(choice);
        return choice.Target is { } target ? (target.Position, target.HitboxRadius) : null;
    }

    private uint _rangeJob;
    private float _engageRange;
    private DateTime _nextDiagnosticAt;
    private string _lastDiagnosticStatus = string.Empty;
    private ulong _lastDiagnosticTarget;

    public unsafe void Tick(RunContext context, bool isBossFloor, bool passageOpen, bool allowSelection, out string status)
    {
        status = "Select: idle";
        try
        {
            var player = Service.LocalPlayer;
            if (player == null || player.IsDead)
            {
                GroundPull?.Interrupt();
                return;
            }
            if (GroundPull is { OwnsFrame: false }) GroundPull.Interrupt();
            var frame = context.Encounters.Read();
            var now = DateTime.UtcNow;
            var gaze = !isBossFloor ? frame.LocalHazards?.Hints : null;
            if (gaze is { LockedFacing: { } facing } && gaze.FacingExpire >= now)
            {
                GroundPull?.Interrupt();
                // A rotation can turn back toward any selected enemy. Keep
                // navigation's target intact but release the attack channel.
                var targetBefore = Service.TargetManager.Target;
                if (targetBefore is IBattleNpc) Service.TargetManager.Target = null;
                SelectedId = 0;
                var before = player.Rotation;
                var manager = NativeActionManager.Instance();
                if (manager == null) throw new InvalidOperationException("ActionManager unavailable during gaze.");
                // Deselecting doesn't cancel a queued attack. A hard cast takes
                // over facing on dispatch, before the actor's cast bar appears.
                // Use the native cast and lock, keeping the final second for gaze.
                bool queued = manager->ActionQueued && manager->QueuedTargetId.Id != player.GameObjectId;
                bool casting = manager->CastActionId != 0 && manager->CastTimeElapsed < manager->CastTimeTotal &&
                    manager->CastTargetId.Id != player.GameObjectId;
                bool pending = manager->AnimationLock > 0 &&
                    manager->LastUsedActionSequence != manager->LastHandledActionSequence;
                bool waiting = (queued || casting || pending) && gaze.FacingExpire - now > TimeSpan.FromSeconds(1);
                if (!waiting && MathF.Abs(MathF.IEEERemainder(before - facing.Rad, MathF.Tau)) > .01f)
                {
                    // Replace an action's ongoing auto-face with a world point.
                    // Setting rotation alone leaves the old turn active next frame.
                    var (x, z) = MathF.SinCos(facing.Rad);
                    var point = player.Position + new Vector3(x, 0, z);
                    manager->AutoFaceTargetPosition(&point);
                    ((NativeGameObject*)player.Address)->SetRotation(facing.Rad);
                }
                status = waiting ? "gaze: waiting for action" : "gaze: face away";
                if (_lastDiagnosticStatus != status || targetBefore is IBattleNpc || now >= _nextDiagnosticAt)
                {
                    _lastDiagnosticStatus = status;
                    _nextDiagnosticAt = now.AddSeconds(1);
                    context.RecordDiagnostic?.Invoke("combat-gaze", new {
                        floor = context.Duty.Floor, gaze.FacingExpire, targetBefore = targetBefore?.GameObjectId,
                        currentTargetId = Service.TargetManager.Target?.GameObjectId,
                        before, desired = facing.Rad, after = player.Rotation, waiting,
                        queuedAction = queued ? manager->QueuedActionId : (uint?)null,
                        castingAction = casting ? manager->CastActionId : (uint?)null,
                        usedSequence = manager->LastUsedActionSequence, handledSequence = manager->LastHandledActionSequence
                    });
                }
                return;
            }
            if (!allowSelection)
            {
                GroundPull?.Interrupt();
                if (context.OrthosPull.Enabled && SelectedId != 0 &&
                    Service.TargetManager.Target is IBattleChara held && held.GameObjectId == SelectedId &&
                    context.OrthosPull.IsHeavy(held.NameId) && !Service.Condition[ConditionFlag.InCombat])
                    Suspend();
                return;
            }
            bool inCombat = Service.Condition[ConditionFlag.InCombat];
            float range = GetEngageRange();
            var choice = SelectAttack(new(context, isBossFloor, inCombat, passageOpen, range,
                frame.Encounter), player.Position);
            var target = choice.Target;
            SelectedId = target?.GameObjectId ?? 0;
            Apply(choice);
            if (target == null)
            {
                if (!inCombat && !passageOpen && Service.TargetManager.Target is IBattleChara previous &&
                    !context.IsAttackTargetAllowed(previous, inCombat))
                    Service.TargetManager.Target = null;
                status = $"{choice.Source}: {(choice.HoldFire ? "hold fire" : "no target")}";
            }
            else
            {
                status = $"{choice.Source} →{target.Name.TextValue}";
                if (!inCombat && !passageOpen && Vector2.DistanceSquared(new(player.Position.X, player.Position.Z),
                    new(target.Position.X, target.Position.Z)) <= range * range)
                    context.PrepareCombat(target.GameObjectId);
            }
            if (now < _nextDiagnosticAt && status == _lastDiagnosticStatus && SelectedId == _lastDiagnosticTarget) return;
            _nextDiagnosticAt = now.AddSeconds(5);
            _lastDiagnosticStatus = status;
            _lastDiagnosticTarget = SelectedId;
            context.RecordDiagnostic?.Invoke("combat-assist-state", new {
                floor = context.Duty.Floor, status, autoSelect = true,
                inCombat, passageOpen, engageRange = range,
                currentTargetId = Service.TargetManager.Target?.GameObjectId,
                selectedTargetId = SelectedId, targetHp = target?.CurrentHp,
                clearingTargetId = context.ClearingTargetId
            });
        }
        catch (Exception ex)
        {
            status = "Select: error";
            context.RecordDiagnostic?.Invoke("combat-assist-error", new { error = ex.ToString() });
            Service.Log.Error($"[CombatAssistPolicy] Tick error: {ex}");
        }
    }

    internal float GetEngageRange()
    {
        var job = Service.LocalPlayer?.ClassJob;
        uint id = job?.RowId ?? 0;
        if (id != _rangeJob || _engageRange == 0)
        {
            _rangeJob = id;
            _engageRange = job?.Value.Role is 3 or 4 or 5 ? 25f : 3f;
        }
        return _engageRange;
    }
}
