using System;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.Coord;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Map;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using PreEcho;
using WaitFor = DeepDungeon.Fsd.Dalamud.Coord.ObjectiveSiteDriver.WaitFor;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal sealed partial class FloorExplorationController
{
    private SiteWorkToken _executing;

    // Logging only. Navigation and work decisions never read these samples.
    private readonly record struct TraceDecision(SiteWorkToken Token, ObjectiveSiteKind? Kind,
        NavigationStatus Navigation, string? Failure, bool Hazard, bool Safety, bool Combat,
        int StableRoom, string? Wait, SiteWorkOutcome? Outcome);
    private TraceDecision? _logged;
    private (int X, int Z, int Room) _lastPosition;
    private long _lastSummaryMs;
    private int _repeatTicks;

    private long _lastWorkMs;
    private Vector3? _idleAnchor;
    // Only the observation history survives. Switching wait reasons cannot
    // spend time accumulated under another precondition.
    private (WaitFor Reason, float Seconds, float BestHealth) _wait;

    private enum DecisionKind { Execute, Waiting, Blocked, Completed }

    // Derived each frame. Harvest completion can supersede an otherwise
    // necessary passage, but a deferred or failed required chest cannot.
    internal unsafe bool FinishFloorDecision(InstanceContentDeepDungeon* dd)
    {
        if (!UsesSiteCoordination || _phase != FloorPhase.FloorActive || _siteDriver is not { } driver ||
            Service.LocalPlayer is not { IsDead: false } player) return false;
        if (_ctx.AttemptAborted) return true;
        var decision = ShouldFinishHarvest(dd) ? DecisionKind.Completed
            : driver.Head.HasValue || _normalActivity.InCombat ? DecisionKind.Execute
            : driver.Work is { RequiredFailure: not null } ? DecisionKind.Blocked
            : DecisionKind.Waiting;
        if (decision == DecisionKind.Completed)
        {
            FinishHarvest();
            return true;
        }
        if (decision == DecisionKind.Execute)
        {
            _wait = default;
            return false;
        }
        string reason;
        if (decision == DecisionKind.Blocked)
        {
            _wait = default;
            reason = driver.Work!.Value.RequiredFailure!;
        }
        else
        {
            var wait = driver.Work?.Waiting ?? WaitFor.Map;
            float health = wait == WaitFor.SilverHealth ? player.CurrentHp / (float)Math.Max(1u, player.MaxHp) : 0;
            if (_wait.Reason != wait || health > _wait.BestHealth) _wait = (wait, 0, health);
            if (wait != WaitFor.None && _wait.Seconds < 30) return false;
            reason = wait == WaitFor.None ? $"沒有可執行的工作或可等待的條件。{driver.Status}"
                : $"{driver.Status} 此條件已 30 秒沒有進展。";
        }

        RecordReplayEvent?.Invoke("floor-work-stopped", new { floor = Floor, reason, wait = _wait.Reason.ToString(), seconds = _wait.Seconds });
        CancelActiveMovement();
        Objectives.ClearObjectiveDecision();
        if (_ctx.FarmingPlan?.ReusesSave == true)
        {
            _ctx.AttemptAborted = true;
            _ctx.AttemptAbortReason = reason;
            _status = _ctx.StatusLine = $"{reason} 本次採集未完成，保留準備存檔。";
            // FarmingScenario owns hold-on-failure vs. leave-and-verify.
        }
        else
        {
            _ctx.StatusLine = reason;
            _ctx.StatusIsError = true;
        }
        return true;
    }

    private readonly ProbeContact _probe = new();
    private readonly PassageContact _passage = new();
    private readonly QuotaSearch _quota = new();

    private FloorObjectiveKind CurrentObjective => _siteDriver?.Head?.Kind switch
    {
        null => FloorObjectiveKind.None,
        ObjectiveSiteKind.ConfirmedChest => FloorObjectiveKind.OpenPlannedChest,
        ObjectiveSiteKind.BandedHoard => FloorObjectiveKind.OpenVisibleBandedChest,
        ObjectiveSiteKind.Passage => FloorObjectiveKind.EnterPassage,
        ObjectiveSiteKind.Quota => FloorObjectiveKind.FinishCombatBeforePassage,
        ObjectiveSiteKind.Hoard or ObjectiveSiteKind.HoardIndicator => FloorObjectiveKind.CompleteKnownHoard,
        ObjectiveSiteKind.PassageSearch => FloorObjectiveKind.FindPassage,
        _ => FloorObjectiveKind.DiscoverHoard
    };

    private void BreakContact()
    {
        _probe.Reset();
        _passage.Reset();
        _quota.BreakContact();
        _idleAnchor = null;
        _lastWorkMs = 0;
        _executing = default;
        if (_siteDriver != null) _siteDriver.CommitProtected = false;
    }

    private void MaintainSafety(Vector3 player)
    {
        if (_navigation!.NeedsSafetyPlan)
            _navigation.Hold(_idleAnchor ??= player);
        else
        {
            _idleAnchor = null;
            if (_navigation.Receipt.Status != NavigationStatus.Idle) _navigation.Cancel();
        }
    }

    private bool PrioritizeThreat(in FloorCombatPlan plan) =>
        plan.Urgent && _ctx.FarmingPlan?.ReusesSave != true;

    private bool UpdateEscape(NavigationSurface nav, Vector3 player, DateTime now)
    {
        if (nav.Escape is not { } field || field.Retreat(player, now, Retreating) is not { } exit)
            return false;
        nav.Escape = null;

        // Keep the site and its budget. A real cast still owns the timed route.
        _groundPull.Interrupt();
        _coordRecoveryController?.Suspend();
        nav.GoTo(exit, NavigationRange.MovementTolerance);
        _status = $"預留退路 · 撤離餘裕 {field.Slack(player, now):0.0}s";
        return true;
    }

    private unsafe ulong? ExecuteFloorWork(InstanceContentDeepDungeon* dd, Vector3 player, bool dead, in FloorCombatPlan combat)
    {
        var search = _siteSearch!;
        // Interrupt execution, never retire the route's chest/probe as combat work.
        bool defend = PrioritizeThreat(combat);
        var head = defend ? null : search.Head;
        var token = defend ? default : search.HeadToken;
        var objective = defend ? FloorObjectiveKind.FinishCombatBeforePassage : CurrentObjective;
        var nav = _navigation!;
        var now = DateTime.UtcNow;
        var ms = Environment.TickCount64;
        bool continuing = _executing == token && !Retreating;
        if (_executing != token || dead)
        {
            nav.Cancel();
            BreakContact();
            _executing = token;
        }
        var dt = _lastWorkMs == 0 ? 0 : Math.Clamp((ms - _lastWorkMs) / 1000f, 0, .5f);
        _lastWorkMs = ms;
        if (dead) return null;
        Retreating = UpdateEscape(nav, player, now);
        if (Retreating && continuing) _siteDriver!.ObserveUnsafeApproach(token, player);
        if (Retreating) return null;
        WorkResult result;
        if (defend)
        {
            result = WorkQuota(player, dt, combat);
            _status = $"優先處理高危仇恨 · {_status}";
        }
        else if (head is not { } site)
        {
            MaintainSafety(player);
            if (_wait.Reason != WaitFor.None && !_normalActivity.InCombat && !nav.NeedsSafetyPlan &&
                !Gameplay.Dalamud.Movement.UserMovementInput.IsActive &&
                (_wait.Reason is not (WaitFor.Inventory or WaitFor.Intuition) || ItemUse.Pending == null))
                _wait.Seconds += dt;
            result = WorkResult.Wait(_siteDriver!.Status, _wait.Seconds);
        }
        else
        {
            var travel = _siteDriver!.HeadTravel;
            var evidence = ObjectEvidence.Current;
            result = site.Kind switch
            {
                ObjectiveSiteKind.ConfirmedChest or ObjectiveSiteKind.BandedHoard =>
                    WorkChest(site, player, evidence, travel, dt, now),
                ObjectiveSiteKind.Passage => _passage.Update(nav, travel, site, player, evidence,
                    _normalActivity.InCombat, dt, MapPos.TryGetRoomCenter(dd, site.RoomIndex, out var center) ? center : null,
                    site.ActorId != 0 ? ResolvePassageWalkingPosition(site.Position) : site.Position),
                ObjectiveSiteKind.Quota => WorkQuota(player, dt, combat),
                _ => _probe.Update(nav, travel, site, player, evidence, dt,
                    search.Floor.HoardProjection.Fact is HoardFact.Revealed or HoardFact.Acquired)
            };
            search.CommitProtected = result.Protect;
            if (result.WaitingFor is { } waiting && site.Kind != ObjectiveSiteKind.Quota)
                _status = $"{site.Kind} · {waiting} · {result.Seconds:0.0}s";
            if (result.Outcome is { } outcome)
            {
                search.ReportWorkOutcome(token, site, outcome, result.Failure, result.Exhaustion);
                RecordReplayEvent?.Invoke("coord-op-retired", new
                {
                    op = site.Kind.ToString(), objective = objective.ToString(), status = outcome.ToString(),
                    failure = result.Failure?.ToString(), attempts = travel.Failures, key = token.Key,
                    attempt = token.Attempt, reason = nav.Receipt.FailureReason
                });
                BreakContact();
                MaintainSafety(player);
            }
        }

        if (nav.Escape is { } field && float.IsNegativeInfinity(field.Slack(player, now)))
            _status = "目前沒有通往圈外的退路，等待範圍變化或實際讀條";
        else if (nav.UnsafeStep is { } step)
        {
            _siteDriver!.ObserveUnsafeApproach(token, step);
            _status = "等待安全通行空窗";
        }
        var rawRoom = RoomGraph.GetLocalPlayerRoomIndex(dd);
        var sample = ((int)Math.Round(player.X * 10d, MidpointRounding.AwayFromZero),
            (int)Math.Round(player.Z * 10d, MidpointRounding.AwayFromZero), rawRoom);
        bool moved = _lastPosition != sample;
        _lastPosition = sample;
        var receipt = nav.Receipt;
        var decision = new TraceDecision(token, head?.Kind, receipt.Status, receipt.FailureReason,
            receipt.HazardIntervening, nav.NeedsSafetyPlan, _normalActivity.InCombat, _siteDriver!.StableRoom,
            result.WaitingFor, result.Outcome);
        if (decision == _logged && ms - _lastSummaryMs < 5000)
        {
            ++_repeatTicks;
            if (moved)
                RecordReplayEvent?.Invoke("coord-pos", new { pos = FormattableString.Invariant($"{player.X:0.0},{player.Z:0.0}"), room = rawRoom });
            return result.ClearingTarget;
        }

        RecordReplayEvent?.Invoke("coord-tick", new
        {
            floor = Floor, objective = objective.ToString(), op = defend ? "Defend" : head?.Kind.ToString(),
            pos = FormattableString.Invariant($"{player.X:0.0},{player.Z:0.0}"),
            head = head is { } h ? $"{h.Kind}:{h.Key} @{h.Position.X:0.0},{h.Position.Z:0.0} d={Vector3.Distance(player, h.Position):0.0}" : null,
            wait = result.WaitingFor, seconds = result.Seconds, outcome = result.Outcome?.ToString(),
            navFailure = receipt.FailureReason, navigation = receipt.Status.ToString(),
            receipt.PendingPlanId, receipt.FailedPlanId, receipt.SearchExpanded, receipt.FixedNoPath,
            receipt.HazardIntervening, mechanicEngaged = decision.Safety,
            room = decision.StableRoom, rawRoom, inCombat = decision.Combat,
            previousTicks = _repeatTicks, previousMs = _logged.HasValue ? ms - _lastSummaryMs : 0
        });
        _logged = decision;
        _lastSummaryMs = ms;
        _repeatTicks = 0;
        return result.ClearingTarget;
    }

    private WorkResult WorkQuota(Vector3 player, float dt, in FloorCombatPlan combat)
    {
        if (combat.PassageOpen && !combat.InCombat) return WorkResult.Completed;
        if (combat.Productive && combat.Attack is { } enemy)
        {
            _quota.Reset();
            _groundPull.Interrupt();
            _coordRecoveryController?.ObserveOutput(_navigation!, enemy.GameObjectId);
            MaintainSafety(player);
            _status = "持續輸出，等待下一次傷害或戰況改變";
            return WorkResult.Wait("sustaining-damage");
        }
        if (SelectClearingTarget(player, combat) is { } target)
        {
            _quota.Reset();
            _idleAnchor = null;
            _status = "取得攻擊站位";
            var id = NavigateToAttack(target);
            return WorkResult.Wait(_groundPull.TargetId != 0 ? "ground-pull" :
                _coordRecoveryController?.WaitingFor ?? "attack-or-target-change", _coordRecoveryController?.StalledSeconds ?? 0)
                with { ClearingTarget = id };
        }
        if (_normalActivity.InCombat || _normalActivity.PassageOpen)
        {
            _quota.BreakContact();
            _navigation!.Hold(_idleAnchor ??= player);
            return WorkResult.Wait("aggro-or-combat-end");
        }
        _idleAnchor = null;
        return _quota.Update(_siteSearch!, _navigation!, player, dt);
    }
}

internal readonly record struct WorkResult(SiteWorkOutcome? Outcome, FailureKind? Failure = null,
    NavigationRegionExhaustion? Exhaustion = null, bool Protect = false,
    string? WaitingFor = null, float Seconds = 0, ulong? ClearingTarget = null)
{
    internal static WorkResult Completed => new(SiteWorkOutcome.Completed);
    internal static WorkResult Wait(string reason, float seconds = 0, bool protect = false) =>
        new(null, Protect: protect, WaitingFor: reason, Seconds: seconds);
    internal static WorkResult Travel(TravelProgress progress) => Wait("navigation", progress.StalledSeconds);
    internal static WorkResult Failed(FailureKind reason, NavigationRegionExhaustion? proof = null) =>
        new(SiteWorkOutcome.Failed, reason, proof);
}
