using System.Numerics;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Types;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Coord;
using Gameplay.Dalamud.Encounter;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

/// <summary>Combat policy for a persistent attack goal. Navigation owns the region,
/// path and hold state. This policy observes damage, requests another stand, or releases a target.</summary>
internal sealed class CombatPositionRecoveryController(RunContext context, EnemyChaseHelper chase,
    RunFloorTelemetryTrace? telemetry, CombatActionEvidence actionEvidence, OrthosGroundPull groundPull,
    Action<string> setStatus,
    Action<string, object>? record)
{
    private ulong _id;
    private uint _entityId;
    private uint _hp;
    private bool _aggroObserved;
    private DateTime _lastUpdate;
    private readonly TravelProgress _travel = new(0);
    internal float StalledSeconds => (float)_attack.Eligible.TotalSeconds + _travel.StalledSeconds;
    internal string WaitingFor => _pull != null ? "enemy-follow" :
        BlockedAggroId != 0 ? "blocked-aggro" :
        _attack.StartedAt != default ? "attack-progress" : "attack-position";
    private bool _recovering;
    private int _failures;
    internal ulong BlockedAggroId { get; private set; }
    private CombatPullRegion? _pull;
    private readonly Dictionary<ulong, CombatPullRegion.Miss> _pullMisses = new();
    private DateTime _nextPullCheck;
    private bool _suspended;
    private AttackWindow _attack;

    // One budget for lack of output at a usable stand. Selection explains
    // what to recover at expiry, never whether the clock runs.
    private struct AttackWindow
    {
        public DateTime StartedAt;
        public TimeSpan Eligible;
        public TimeSpan Selected;
        private bool _ready;

        public void Suspend() => _ready = false;

        public void Observe(DateTime now, TimeSpan elapsed, bool ready, bool selected)
        {
            if (ready && StartedAt == default) StartedAt = now;
            if (ready && _ready)
            {
                Eligible += elapsed;
                if (selected) Selected += elapsed;
            }
            _ready = ready;
        }
    }

    internal void ObserveOutput(NavigationSurface surface, ulong id)
    {
        // Productive fire pays for quota work. Only an actual hit on
        // this enemy explains its position or resolves a blocked approach.
        if (id != _id)
        {
            surface.PauseAttack();
            return;
        }
        _attack = default;
        _travel.ResetMotion();
        BlockedAggroId = 0;
        _pullMisses.Remove(id);
        _pull = null;
        if (_recovering)
        {
            record?.Invoke("sight-recovery-completed", new { targetId = id, reason = "direct-damage" });
            surface.AttackRegion?.ClearRejected();
            _recovering = false;
        }
    }

    internal void Suspend()
    {
        _suspended = true;
        _attack.Suspend();
    }

    internal void ObserveTargetEngagement(NavigationSurface surface)
    {
        if (_id == 0 || _suspended || EnemyChaseHelper.ReadAggro(_entityId) is not bool hasAggro) return;
        if (hasAggro)
        {
            _aggroObserved = true;
            return;
        }
        if (_aggroObserved && Service.GameObjects.SearchById(_id) is IBattleChara { IsDead: false, CurrentHp: > 0 } target)
            FailTarget(surface, "target-disengaged", target.CurrentHp);
    }

    internal ulong? Navigate(NavigationSurface surface, IBattleChara target, IBattleChara character,
        Vector3 targetPosition, float range, DateTime now)
    {
        var player = character.Position;
        var id = target.GameObjectId;
        if (id != _id)
        {
            _pull = null;
            BlockedAggroId = 0;
            _id = id;
            _entityId = target.EntityId;
            _hp = target.CurrentHp;
            _aggroObserved = EnemyChaseHelper.IsAggroedToPlayer(_entityId);
            _lastUpdate = now;
            _attack = default;
            _recovering = false;
            _travel.ResetMotion();
        }
        if (_suspended)
        {
            _lastUpdate = now;
            _suspended = false;
            ObserveTargetEngagement(surface);
            if (_id == 0) return null;
        }
        var elapsed = TimeSpan.FromSeconds(Math.Clamp((now - _lastUpdate).TotalSeconds, 0, .5));
        _lastUpdate = now;
        bool needsSafety = surface.NeedsSafetyPlan;
        bool Stalled(in NavigationReceipt r, float distance, bool pulling = false) =>
            !needsSafety && r.OwnsMovement && !r.HazardIntervening && r.Status != NavigationStatus.Blocked &&
            (r.Status == NavigationStatus.Unreachable || !pulling && r.Status == NavigationStatus.Failed ||
             _travel.Measure(r, (float)elapsed.TotalSeconds, distance) >= CombatPositionPolicy.AttemptLimit.TotalSeconds);

        if (_pull is { } pull && pull.AppliesTo(surface.DutyTerrain, range, CombatPositionNavigation.CurrentYOffset,
            character.HitboxRadius, target.HitboxRadius))
        {
            // The projected pair is only a movement goal. Once the enemy follows,
            // ordinary attack navigation can re-evaluate the changed geometry even
            // if the pursuer has not yet crossed the obstruction.
            bool changed = (pull.Goal.Holding || pull.Goal.Unreachable) && targetPosition != pull.Origin;
            bool clear = false;
            if (changed || now >= _nextPullCheck)
            {
                _nextPullCheck = now.AddMilliseconds(100);
                clear = CombatPositionNavigation.CheckAttack(player, targetPosition,
                    CombatChaseRanges.ForAction(range).Hold).Allowed;
            }
            if (!clear && !changed)
            {
                var move = surface.StayInRegion(pull.Goal, id, pull.Origin, player,
                    pull.SearchRadius, pull.SearchRadius, CombatPositionNavigation.CurrentYOffset);
                _attack.Suspend();
                var destination = pull.Goal.Path is { Points.Length: > 0 } path ? path.Points[^1] : targetPosition;
                if (!Stalled(move, Vector3.Distance(player, destination), pulling: true))
                {
                    setStatus(pull.Goal.Holding ? "已到引怪位置，等待敵人追上" : "引導敵人離開視線遮擋區");
                    return id;
                }
                // Keep an actual negative result across the switch back to attack.
                // Timeouts and missing observations do not prove that no stand exists.
                if (move.Exhaustion is { } proof)
                    _pullMisses[id] = pull.Exhausted(proof);
                record?.Invoke("combat-pull-ended", new { targetId = id, clear, changed, player = Point(player),
                    enemy = Point(targetPosition), reason = move.Exhaustion != null ? "exhausted" : "no-progress" });
                surface.Cancel();
                _pull = null;
                _travel.ResetMotion();
                return id;
            }
            record?.Invoke("combat-pull-ended", new { targetId = id, clear, changed, player = Point(player), enemy = Point(targetPosition) });
        }
        if (_pull != null) _travel.ResetMotion();
        _pull = null;
        var receipt = surface.NavigateToAttack(id, targetPosition, player, range);
        var region = surface.AttackRegion ?? throw new InvalidOperationException("Floor attack region is unavailable.");

        var reply = actionEvidence.TakeReply(id);
        bool landed = reply is { SightRejected: false };
        bool damaged = target.CurrentHp < _hp;
        if (_recovering && (landed || damaged))
        {
            record?.Invoke("sight-recovery-completed", new { targetId = id, reason = landed ? "action-effect" : "target-hp-progress" });
            _recovering = false;
            region.ClearRejected();
        }
        // A non-damaging debuff can prove sight, never sustained output.
        if (damaged)
        {
            ObserveOutput(surface, id);
            elapsed = default;
        }
        _hp = target.CurrentHp;
        if (region.Holding)
            _travel.ResetMotion();
        var actual = Service.TargetManager.Target?.GameObjectId;
        bool selected = actual == id;
        bool ready = region.Holding && target.IsTargetable && !needsSafety &&
            receipt.OwnsMovement && !receipt.HazardIntervening && receipt.Status != NavigationStatus.Blocked &&
            !PreEcho.MechanicExecutionState.ActionsBlocked &&
            !(context.Encounters.Read().LocalHazards?.Hints is { LockedFacing: not null } gaze && gaze.FacingExpire >= now);
        _attack.Observe(now, elapsed, ready, selected);
        var attackLimit = _recovering ? TimeSpan.FromSeconds(6) : CombatPositionPolicy.UnknownNoProgressLimit;
        // A refusal belongs to the shot's original line, even if another
        // position or enemy has been selected by the time it arrives.
        var rejected = reply is { SightRejected: true } denial && denial.Action.At >= _attack.StartedAt &&
            denial.Action.Target == targetPosition &&
            PreEcho.NavigationRange.Point.Contains(denial.Action.Origin, player);
        // A brief target change must neither restart the wait nor by
        // itself classify a long dry spell as a selection conflict.
        bool heldTarget = _attack.Selected > _attack.Eligible - _attack.Selected;
        if (ready && (rejected || heldTarget && _attack.Eligible >= attackLimit))
        {
            if (rejected)
            {
                var sent = reply!.Value.Action;
                record?.Invoke("combat-sight-rejected", new { targetId = id, sent.ActionId, sent.Sequence, sent.At,
                    message = 562, player = Point(sent.Origin), enemy = Point(sent.Target) });
            }
            else if (!_recovering)
            {
                RecordStalledAttack(target, player, region.Holding, now);
                telemetry?.ObserveStalledEngageRecoveryStarted();
            }
            record?.Invoke(_recovering ? "sight-recovery-position-rejected" : "sight-recovery-started",
                new { targetId = id, reason = rejected ? "server-sight" : "no-target-progress", failures = _failures });
            _recovering = true;
            _attack = default;
            region.Reject(rejected ? reply!.Value.Action.Origin : player);
            return id;
        }

        if (ready && _attack.Eligible >= CombatPositionPolicy.UnknownNoProgressLimit)
        {
            // Selection did not stick. Changing stands cannot fix that. Do
            // not initiate another pull while an existing enemy has aggro.
            bool engaged = Service.Condition[ConditionFlag.InCombat] || EnemyChaseHelper.ReadAggro(_entityId) != false;
            if (BlockedAggroId != id)
            {
                RecordStalledAttack(target, player, region.Holding, now);
                Service.Log.Warning($"[FSD] No target progress at attack stand. Wanted {id}, observed {actual}, engaged={engaged}.");
            }
            if (!engaged)
            {
                FailTarget(surface, "selection-not-confirmed", _hp);
                return null;
            }
            BlockedAggroId = id;
            _attack = default;
            setStatus("無法維持選中目標，優先處理其他可攻擊的仇恨目標。");
            return id;
        }

        if (!region.Holding && Stalled(receipt, Vector3.Distance(player, targetPosition)))
        {
            var reason = receipt.Status switch
            {
                NavigationStatus.Unreachable => "no-reachable-standing-position",
                NavigationStatus.Unavailable => "combat-observation-unavailable",
                NavigationStatus.Planning => "combat-search-no-progress",
                NavigationStatus.NoPath => "combat-no-path",
                _ => receipt.FailureReason ?? "combat-position-no-progress"
            };
            if (!EnemyChaseHelper.IsAggroedToPlayer(_entityId))
            {
                if (receipt.Exhaustion is { } exhausted)
                    groundPull.Remember(id, range, exhausted);
                FailTarget(surface, reason, _hp);
                return null;
            }

            var status = $"已交戰，等待可攻擊站位：{reason}";
            if (BlockedAggroId != id)
            {
                BlockedAggroId = id;
                _failures++;
                record?.Invoke("combat-position-blocked", new { targetId = id, reason, hp = _hp, failures = _failures });
            }
            if (receipt.Exhaustion != null && surface.DutyTerrain is { } terrain)
            {
                var offset = CombatPositionNavigation.CurrentYOffset;
                if (_pullMisses.TryGetValue(id, out var miss))
                {
                    if (miss.AppliesTo(terrain, player, targetPosition, offset, range, character.HitboxRadius, target.HitboxRadius))
                    {
                        setStatus("已交戰，攻擊與拖怪站位均已搜完，等待敵人移動或地形改變");
                        return id;
                    }
                    _pullMisses.Remove(id);
                }
                if (CombatPositionNavigation.Sight(player, targetPosition, out _) != CombatSight.Blocked)
                {
                    setStatus(status);
                    return id;
                }
                _pull = new(terrain, targetPosition, character.HitboxRadius, target.HitboxRadius, range, offset);
                _travel.ResetMotion();
                _nextPullCheck = default;
                record?.Invoke("combat-pull-started", new { targetId = id, player = Point(player), enemy = Point(targetPosition),
                    playerRadius = character.HitboxRadius, enemyRadius = target.HitboxRadius,
                    _pull.Separation, region.SearchProgress.Expanded, offset = CombatPositionNavigation.CurrentYOffset });
            }
            if (receipt.Status != NavigationStatus.Unreachable)
            {
                _travel.ResetMotion();
                surface.CancelAttack(id);
            }
            setStatus(status);
            return id;
        }

        return id;
    }

    private static object Point(Vector3 p) => new { p.X, p.Y, p.Z };

    private void RecordStalledAttack(IBattleChara target, Vector3 player, bool holding, DateTime now)
    {
        try
        {
            var position = target.Position;
            record?.Invoke("combat-attack-no-progress", new
            {
                floor = context.Duty.Floor,
                observedAtUtc = now,
                attackWindowStartedAtUtc = _attack.StartedAt,
                eligibleSeconds = _attack.Eligible.TotalSeconds,
                selectedSeconds = _attack.Selected.TotalSeconds,
                inCombat = Service.Condition[ConditionFlag.InCombat],
                fsdTargetId = target.GameObjectId,
                fsdTargetEntityId = target.EntityId,
                gameTargetId = Service.TargetManager.Target?.GameObjectId,
                hp = target.CurrentHp,
                maxHp = target.MaxHp,
                targetable = target.IsTargetable,
                holding,
                playerPosition = new { player.X, player.Y, player.Z },
                targetPosition = new { position.X, position.Y, position.Z },
                native = actionEvidence.Snapshot(_attack.StartedAt),
            });
        }
        catch (Exception ex)
        {
            Service.Log.Warning(ex, "[FSD] Could not record combat attack evidence.");
        }
    }

    private void FailTarget(NavigationSurface surface, string reason, uint hp)
    {
        var id = _id;
        _failures++;
        record?.Invoke("clearing-target-deprioritized", new { targetId = id, reason, hp,
            failures = _failures });
        if (BlockedAggroId == id) BlockedAggroId = 0;
        context.SuppressCombatTarget(id);
        chase.ReleaseTarget(id);
        if (_pull?.Goal.TargetId == id) surface.Cancel();
        else surface.CancelAttack(id);
        _pull = null;
        _id = 0;
        _attack = default;
        setStatus($"暫時改選其他目標（{reason}）");
    }

}
