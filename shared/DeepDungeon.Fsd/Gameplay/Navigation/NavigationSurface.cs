using System.Numerics;
using Gameplay.Dalamud.World;
using Gameplay.Dalamud.Movement;
using PreEcho;

namespace Gameplay.Dalamud.Navigation;

/// <summary>One observation, planner and follower for every navigation request.</summary>
public sealed partial class NavigationSurface : INavSurface, IDisposable
{
    private static readonly TimeSpan ReplanInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromMilliseconds(500);
    private Func<INavigationGrid?> _mapProvider;
    private Func<EncounterPlanningSnapshot?> _snapshotProvider;
    private readonly Func<ulong> _playerId;
    private readonly Func<float> _movementSpeed;
    private Action<string, object>? _record;
    private readonly DirectMovementController _direct = new("navigation");
    // Candidate traversal and the provisional approach can run concurrently.
    // Reset cancels the traversal before its search workspace is reused.
    private readonly NavigationPlanner _regionPlanner = new() { ScheduleRegion = Task.Run };
    private readonly NavigationFollower _follower = new();
    private readonly NativeNavigationObservation _observation = new();
    private readonly List<Vector3> _displayPath = new();
    private float[] _remainingAtPoint = [];
    private NavigationObservation _observed;
    private EncounterPlanningSnapshot? _snapshot;
    private EncounterPlanningSnapshot? _completedTerrain;
    private EncounterRoute? _route;
    private EncounterPlanningSnapshot? _routeSnapshot;
    private NavigationPath? _preparedPath;
    private DateTime _nextReplan;
    private NativeDisplacementObservation? _recentNativeMotion;
    private DateTime? _motionAbsentAt, _inputDeniedAt;
    private int _generation, _routeIndex;
    private Vector2 _lastDirection;
    private DateTime _lastDiag;
    private string _lastDiagState = "";
    private bool _disposed, _inputLocked;
    private NavigationGoal _goal;
    private Vector3 _commandedTarget;

    internal NavigationSurface(Func<INavigationGrid?> mapProvider, Action<string, object>? record,
        Func<EncounterPlanningSnapshot?> snapshotProvider,
        Func<ulong>? playerId = null, Func<float>? movementSpeed = null)
    {
        _mapProvider = mapProvider;
        _record = record;
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _playerId = playerId ?? (() => (ulong)(Service.LocalPlayer?.GameObjectId ?? 0));
        _direct.ObserveUserInput = true;
        _direct.YieldToPlayer = true;
        _movementSpeed = movementSpeed ?? (() => DirectMovementController.TryReadNativeMotion(out var m)
            ? m.TargetSpeed > 0 ? m.TargetSpeed : m.BaseSpeed > 0 ? m.BaseSpeed : 6 : 6);
        _direct.ClampFinalStep = false;
        NativeNavigationOutput.GuardWalkInput(_direct);
        _direct.AfterWalkInput = OnNativeWrite;
    }
    internal float MovementSpeed => _movementSpeed();
    internal EscapeField? Escape { get; set; }
    internal Vector3? UnsafeStep { get; private set; }
    internal bool NeedsSafetyPlan => MechanicExecutionState.MovementBlocked
        || _snapshotProvider() is { RequiresTimedPlanning: true, BossDead: false } snap
        && snap.Territory == (ushort)Service.ClientState.TerritoryType;

    internal string? Failure => _failure.Reason;
    internal string Status => _lastDiagState;
    internal string Solver => _planDiagnostics.Solver ?? "none";
    internal INavigationGrid? DutyTerrain => _mapProvider();
    internal INavigationGrid? CurrentTerrain => _currentTerrain;
    internal IReadOnlyList<Vector3> RawPath => _rawPath;
    internal IReadOnlyList<Vector3> SmoothedPath => _displayPath;
    internal int LegIndex => Math.Max(0, _follower.Index - 1);
    internal Vector3 CommandedTarget => _commandedTarget;
    internal Vector3 FinalDestination => _goal.Position;
    internal float ArrivalRadius => _goal.Radius;
    internal bool InputEnabled => _direct.Enabled;
    internal bool PlanningPending => _pendingPlan != null;

    internal float? RemainingDistance(Vector3 destination, float arrivalRadius, Vector3 player)
    {
        if (_activeRegion != null || destination != _goal.Position || arrivalRadius != _goal.Radius ||
            _route is not { Points.Length: > 0 } route) return null;
        int index = Math.Min(_follower.Index + 1, route.Points.Length - 1);
        var from = new Vector2(player.X, player.Z);
        var next = route.Points[index].Position;
        if (index == 0) return Vector2.Distance(from, next) + _remainingAtPoint[index];
        var leg = route.Points[index - 1].Position - next;
        var length = leg.Length();
        var left = length > 0 ? Math.Clamp(Vector2.Dot(from - next, leg) / length, 0, length) : 0;
        return left + _remainingAtPoint[index];
    }

    internal Action? AttackSuspended { get; set; }
    internal NavigationRegionGoal? AttackRegion { get; set; }
    private NavigationRegionGoal? _activeRegion;
    private bool _attackRangeCovered;
    internal void Configure(Func<INavigationGrid?> terrain, Func<EncounterPlanningSnapshot?> snapshot, Action<string, object>? record)
    {
        Cancel();
        _mapProvider = terrain;
        _snapshotProvider = snapshot;
        _record = record;
    }

    public NavigationReceipt StayInRegion(NavigationRegionGoal region, ulong targetId, Vector3 targetPos,
        float approachRadius, float holdRadius, float sightOffset = 0)
    {
        return StayInRegion(region, targetId, targetPos, PlayerPosition, approachRadius, holdRadius, sightOffset);
    }

    internal NavigationReceipt StayInRegion(NavigationRegionGoal region, ulong id, Vector3 target,
        Vector3 player, float approach, float hold, float yOffset)
    {
        if (_activeRegion != region || region.TargetId != id) Cancel();
        _activeRegion = region;
        region.Observe(id, target, approach, hold, yOffset);
        NavigateCore(new(target, approach), player, null, region);
        return Receipt;
    }

    public NavigationState Navigate(Vector3 dest, Vector3 playerPos, float arrivalRadius, NavigationPath? path = null)
    {
        if (_activeRegion != null) Cancel();
        return NavigateCore(new(dest, arrivalRadius), playerPos, path, null);
    }

    internal NavigationState NavigateOnTerrain(Vector3 destination, Vector3 player, float radius, INavigationGrid? terrain)
    {
        if (_activeRegion != null) Cancel();
        return NavigateCore(new(destination, radius), player, null, null, terrain);
    }

    internal NavigationState PositionForEncounter(ulong encounterId, Vector3 position, Vector3 playerPos, float attackRange)
    {
        if (_activeRegion != null) Cancel();
        return NavigateCore(new(position, attackRange, encounterId), playerPos, null, null);
    }

    public DateTime? PreferredCastHoldUntil { get; set; }
    private bool _movingNow, _manualInput;
    public CombatTacticalSnapshot TacticalSnapshot
    {
        get
        {
            var snapshot = _snapshotProvider();
            DateTime? next = null;
            double? duration = null;
            if (Receipt.OwnsMovement && _route is { } route)
            {
                for (int i = Math.Max(0, _follower.Index); i + 1 < route.Points.Length; ++i)
                {
                    var a = route.Points[i];
                    var b = route.Points[i + 1];
                    if (a.Position == b.Position || b.GameDriven) continue;
                    next = route.OriginUtc.AddSeconds(a.Seconds);
                    duration = b.Seconds - a.Seconds;
                    break;
                }
            }
            return new(MechanicExecutionState.Restrictions, Receipt.OwnsMovement && _observed.ForcedMovement ||
                snapshot?.Displacement is { } displacement && displacement.End > DateTime.UtcNow,
                snapshot?.Hints is { HasTargetDirective: true } hints ? hints.PreferredTargetId : null,
                snapshot?.PositionGoal?.Deadline, snapshot?.DowntimeWindow, Receipt.OwnsMovement,
                _movingNow && Receipt.OwnsMovement, next, duration, _route?.CompletionSlack);
        }
    }

    public NavigationReceipt Receipt { get; private set; }

    public NavigationReceipt GoTo(Vector3 dest, float radius, NavigationPath? path = null)
    {
        Navigate(dest, PlayerPosition, radius, path);
        return Receipt;
    }
    public NavigationReceipt Hold(Vector3 anchor) => GoTo(anchor, NavigationRange.MovementTolerance);

    private static Vector3 PlayerPosition => Service.LocalPlayer?.Position ?? throw new InvalidOperationException("Navigation requires a local player.");
    private Vector3? _avoidAnchor;
    public NavigationReceipt AvoidOnly(bool keepAttackRange = false, Vector3? targetPos = null, float attackRange = 0)
    {
        var snap = _snapshotProvider();
        if (Service.LocalPlayer is not { IsDead: false } player || snap == null || snap.BossDead ||
            snap.Territory != Service.ClientState.TerritoryType ||
            Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.DutyRecorderPlayback] ||
            !(MechanicExecutionState.MovementBlocked || BossDodgeNavigation.HasMovementHints(snap) || keepAttackRange && snap.BossTargetable &&
                Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]))
        {
            if (Receipt.Status != NavigationStatus.Idle) Cancel();
            return Receipt;
        }
        // The previous input sample also covers the frame the player releases movement.
        if (_manualInput || !_avoidAnchor.HasValue) _avoidAnchor = player.Position;
        if (keepAttackRange && snap.BossTargetable)
            PositionForEncounter(snap.EncounterId, targetPos ?? snap.BossPosition, player.Position, attackRange + snap.BossRadius);
        else Navigate(_avoidAnchor.Value, player.Position, NavigationRange.MovementTolerance);
        return Receipt;
    }

    private NavigationState NavigateCore(NavigationGoal goal, Vector3 playerPos, NavigationPath? path, NavigationRegionGoal? region, INavigationGrid? terrain = null)
    {
        VNavSession.ClaimNavigation(this);
        _movingNow = false;
        var manual = UserMovementInput.IsActive;
        if (manual != _manualInput)
        {
            _manualInput = manual;
            InvalidatePlanning(DateTime.UtcNow);
            DropRoute();
        }
        UnsafeStep = null;
        var state = Step(goal, playerPos, path, region, terrain);
        // Classify only current, usable evidence. A rejected replacement can coexist
        // with a valid route, and a region scan may span many planning slices.
        var exhausted = region?.ApplicableExhaustion(terrain ?? _observedMap, playerPos);
        Receipt = NavigationReceipt.FromStep(state, manual, _observed.ForcedMovement || _inputLocked,
            UnsafeStep.HasValue || _snapshot?.RequiresTimedPlanning == true, RemainingDistance(goal.Position, goal.Radius, playerPos),
            exhausted, _failure.Result, region?.SearchProgress.Expanded ?? 0, Failure, _failure.Id)
            with { PendingPlanId = _pendingPlan?.Generation == _generation ? _pendingPlan.Id : null,
                FixedNoPath = _fixedMiss.HasValue && state == NavigationState.StuckRepathing };
        return state;
    }

    private NavigationState Step(NavigationGoal goal, Vector3 playerPos,
        NavigationPath? path, NavigationRegionGoal? region, INavigationGrid? terrain)
    {
        if (_disposed) return NavigationState.Failed;
        var (dest, arrivalRadius, _) = goal;
        var now = DateTime.UtcNow;
        var speed = _movementSpeed();
        CaptureDiagnosticContext(now, dest, playerPos, arrivalRadius, speed);
        var snap = _snapshotProvider();
        if (snap?.Territory != (ushort)Service.ClientState.TerritoryType) snap = null;
        if (snap is { BossDead: true })
        {
            // The encounter has ended, but its terrain still connects the player to the exit.
            if (!snap.Arena.Contains(new PreEcho.Geometry.WPos(playerPos.X, playerPos.Z) - snap.ArenaCenter)) snap = null;
            else
            {
                if (_completedTerrain?.EncounterId != snap.EncounterId)
                    _completedTerrain = snap with { Hazards = [], MovingObstacles = [], Chasers = [],
                        ChasingHazards = [], Knockbacks = [], Displacement = null, TemporaryObstacles = [],
                        Residence = null, Hints = null };
                snap = _completedTerrain;
            }
        }
        else if (snap != null) _completedTerrain = null;
        _diagnosticSnapshot = snap;
        if (snap is { BossDead: false } && now - snap.CapturedAt > MaxSnapshotAge)
        { InvalidatePlanning(now); ReleaseDirect(); Diag(now, "waiting-snapshot"); return NavigationState.StuckRepathing; }
        if (snap?.EncounterId != _snapshot?.EncounterId || snap?.Territory != _snapshot?.Territory)
        {
            _recentNativeMotion = null;
            _motionAbsentAt = _inputDeniedAt = null;
            InvalidatePlanning(now);
            // On the first hazard frame the timed solver can assess the remaining
            // spatial route against the new hazards before searching for a detour.
            if (!(snap is { UsesDutyTerrain: true } && _snapshot == null && _route is { PlanResult: NavigationPlanResult.SpatialPath }))
                DropRoute();
        }
        var constraintsChanged = snap != null && (!snap.HasSameMovementConstraints(_snapshot) ||
            snap.ChangesSurvivability(_route, _routeSnapshot));
        var previousDisplacement = _observed.Displacement ?? _snapshot?.Displacement;
        var handoffAllowance = _observed.At != default && now > _observed.At ? now - _observed.At : TimeSpan.Zero;
        _snapshot = snap;
        var held = MechanicExecutionState.MovementBlocked || snap?.Hints?.HoldMovement(now) == true;
        _observed = _observation.Capture(playerPos, now, held);
        var observedRelease = ObserveDisplacementRelease(now, snap);
        var heldForDisplacement = _observed.ForcedMovement;
        if (!NativeDisplacementObservation.SameMotion(previousDisplacement, _observed.Displacement ?? snap?.Displacement))
        {
            InvalidatePlanning(now);
            DropRoute();
        }
        var inputLocked = _observed.MovementLocked && !heldForDisplacement;
        var inputResumed = observedRelease || _inputLocked && !inputLocked;
        _inputLocked = inputLocked;
        var targetChanged = goal.Replaces(_goal);
        _goal = goal;
        if ((targetChanged && region == null) || !ReferenceEquals(path, _preparedPath))
        {
            InvalidatePlanning(now);
            if (region == null) DropRoute();
        }
        _preparedPath = path;
        var map = terrain ?? _mapProvider();

        if (!ReferenceEquals(map, _observedMap))
        {
            _observedMap = map;
            InvalidatePlanning(now);
            DropRoute();
        }
        if (inputLocked)
        {
            ReleaseDirect();
            Diag(now, "movement-locked");
            return NavigationState.Moving;
        }
        if (constraintsChanged || inputResumed)
        {
            _nextReplan = now;
            if (constraintsChanged && snap != null) CancelSupersededEncounterPlan(snap, now);
            if (!NavigationPlanner.ArenaChanged(_routeSnapshot, snap) && _route is { } route && !NavigationPlanner.CanStart(route, _observed,
                NavigationPlanner.Follow(_follower.CopyForPrediction(), _observed, _currentTerrain),
                snap, _currentTerrain, speed, ReplanInterval.TotalSeconds, _routeSnapshot))
                DropRoute();
        }
        // Keep ownership of the enemy, but suspend the approach while every
        // attack stand is inside a pending impact. With no native region
        // queries, evacuation can use the background planner like any dodge.
        bool covered = region != null && ReferenceEquals(region, AttackRegion) &&
            snap is { UsesDutyTerrain: true } && region.CoveredByImpact(snap, now);
        if (_attackRangeCovered != covered)
        {
            _attackRangeCovered = covered;
            InvalidatePlanning(now);
        }
        if (covered) region = null;
        bool canApproach = region != null && ReferenceEquals(region, AttackRegion) && map != null
            && snap == null && !heldForDisplacement
            && !new NavigationRange(arrivalRadius).Contains(playerPos, dest);
        if (_route is { PlanResult: NavigationPlanResult.AttackApproach } approach && (!canApproach ||
            !AttackApproachMakesProgress(approach, new(dest.X, dest.Z))))
            DropRoute();
        CompleteBackgroundPlan(now, speed, snap, canApproach);
        if (_fixedMiss is { } miss)
        {
            if (snap == null && region == null && path == null && goal.EncounterId == 0 &&
                miss.Matches(map, new(playerPos.X, playerPos.Z), new(dest.X, dest.Z), arrivalRadius))
            {
                ReleaseDirect();
                Diag(now, "fixed-no-path");
                return NavigationState.StuckRepathing;
            }
            _fixedMiss = null;
            _failure = default;
            _nextReplan = now;
        }
        if ((region != null || _pendingPlan == null)
            && (now >= _nextReplan || (region is { Searching: true } && snap == null)))
        {
            _nextReplan = now + ReplanInterval;
            var request = new NavigationRequest(now, new(playerPos.X, playerPos.Z), new(dest.X, dest.Z),
                arrivalRadius, speed, map, snap)
            { PreferredCastHoldUntil = PreferredCastHoldUntil, Region = region, PlayerHeight = playerPos.Y, PlayerId = _playerId(), Observation = _observed, Continuation = _route, ContinuationIndex = _follower.Index, Follower = _follower, PreparedPath = path,
                RiskHandoffAllowance = handoffAllowance };
            if (covered) request = request with { Goal = request.Position, GoalRadius = NavigationFollower.Arrival };
            if (region == null) StartBackgroundPlan(request);
            else
            {
                PlanRegion(request);
                if (canApproach && _pendingPlan == null && _route == null && region.Searching &&
                    (_lastAttackApproachGoal is not { } previous || Vector2.DistanceSquared(request.Goal, previous) > .01f))
                {
                    _lastAttackApproachGoal = request.Goal;
                    StartBackgroundPlan(request with { Region = null, AttackApproachTarget = region.TargetId });
                }
            }
        }
        if (_route == null)
        { ReleaseDirect(); Diag(now, Failure ?? "planning"); return NavigationState.StuckRepathing; }
        var command = NavigationPlanner.Follow(_follower, _observed, _currentTerrain);
        if (!_route.Timed && command.Kind == NavigationCommandKind.Replan ||
            (NavigationPlanner.ArenaChanged(_routeSnapshot, snap) || _route.ReplanAtEnd && command.Kind == NavigationCommandKind.Move) &&
            !NavigationPlanner.CanStart(_route, _observed, command, snap, _currentTerrain, speed, ReplanInterval.TotalSeconds, _routeSnapshot))
        {
            DropRoute(); ReleaseDirect(); _nextReplan = now;
            Diag(now, "route-start-changed"); return NavigationState.StuckRepathing;
        }
        _routeIndex = _follower.Index;
        _commandedTarget = new(command.Target.X, playerPos.Y, command.Target.Y);
        try
        {
            if (UserMovementInput.IsActive) { ReleaseDirect(); return NavigationState.Moving; }
            // A live timed route already accounts for actual impacts. Apply
            // prospective risk only to voluntary steps on the spatial route.
            if (Escape is { } field && !_route.Timed && command.Kind == NavigationCommandKind.Move &&
                !field.AllowsStep(playerPos, _commandedTarget, now, out var step))
            {
                UnsafeStep = step;
                ReleaseDirect();
                Diag(now, "waiting-for-escape-window");
                return NavigationState.Moving;
            }
            NativeNavigationOutput.Apply(_direct, command, playerPos);
            _movingNow = command.Kind == NavigationCommandKind.Move;
            _issuedPlanId = _adoptedPlanId;
        }
        catch (Exception ex)
        {
            _failure = (NavigationPlanResult.Unavailable, 0, ex.Message); ReleaseDirect(); _nextReplan = now;
            Diag(now, "controller-unavailable"); return NavigationState.StuckRepathing;
        }
        if (command.Kind == NavigationCommandKind.Replan)
        {
            _nextReplan = now;
            Diag(now, _route.ReplanAtEnd ? "escape-prefix-ended" : "game-driven-handoff");
            return NavigationState.StuckRepathing;
        }
        if (command.Correction is { } corrected)
        {
            _observation.CorrectPosition(corrected);
            _record?.Invoke("coord-endpoint-correction", new { planId = _adoptedPlanId,
                fromX = playerPos.X, fromZ = playerPos.Z, toX = corrected.X, toZ = corrected.Y });
        }
        if (command.Kind == NavigationCommandKind.Move)
        {
            var direction = command.Target - _observed.Position;
            if (direction.LengthSquared() > 1e-6f) _lastDirection = Vector2.Normalize(direction);
            Diag(now, "moving"); return NavigationState.Moving;
        }
        if (_observed.MovementLocked || _observed.ForcedMovement)
        { Diag(now, _observed.ForcedMovement ? "native-displacement" : "movement-locked"); return NavigationState.Moving; }
        var inside = snap == null || snap.Arena.Contains(new PreEcho.Geometry.WPos(playerPos.X, playerPos.Z) - snap.ArenaCenter);
        var arrived = !covered && (region?.Holding ?? (inside && new NavigationRange(arrivalRadius).HasArrived(playerPos, dest)));
        Diag(now, arrived ? "holding-in-range" : command.Kind == NavigationCommandKind.Complete ? "replanning" : "waiting-seg");
        if (command.Kind == NavigationCommandKind.Complete && !arrived)
        {
            // A partial walk to a snapped endpoint cannot continue once the
            // follower has finished it. Let the next fixed query stand on its own.
            if (_route is { PlanResult: NavigationPlanResult.AttackApproach } ||
                snap == null && region == null && _route is { PlanResult: NavigationPlanResult.SpatialPath })
                DropRoute();
            _nextReplan = now;
            return NavigationState.StuckRepathing;
        }
        return arrived ? NavigationState.Arrived : NavigationState.Moving;
    }

    private void DropRoute()
    {
        _route = null;
        _routeSnapshot = null;
        _currentTerrain = null;
        _follower.Reset();
        _routeIndex = 0;
        _displayPath.Clear();
    }

    private void ReleaseDirect() { if (_direct.Enabled) _direct.Release(); }
    private void Diag(DateTime now, string state) => RecordDiagnosticState(now, state);

    private bool ObserveDisplacementRelease(DateTime now, EncounterPlanningSnapshot? snapshot)
    {
        if (snapshot is not { BossDead: false } ||
            _recentNativeMotion.HasValue && Service.LocalPlayer is not { IsDead: false })
        {
            _recentNativeMotion = null;
            _motionAbsentAt = _inputDeniedAt = null;
            return false;
        }
        if (_observed.Displacement is { Native: true } active)
        {
            // The host can bind a packet identity to the same native target.
            // Keep the newer movement progress from the input observation.
            var identity = snapshot.Displacement is { Native: true } bound && bound.Target == active.Target ? bound :
                _recentNativeMotion is { } prior && prior.Target == active.Target ? prior : active;
            _recentNativeMotion = active with
            { ReceivedAt = identity.ReceivedAt, ActionId = identity.ActionId, GlobalSequence = identity.GlobalSequence };
            _motionAbsentAt = _inputDeniedAt = null;
            return false;
        }
        if (_recentNativeMotion is not { } previous) return false;
        _motionAbsentAt ??= now;
        if (_observed.NativeInputAllowed == false) _inputDeniedAt = now;
        if (_observed.MovementLocked || _observed.NativeInputAllowed != true) return false;

        _record?.Invoke("coord-displacement-walk-release", new
        {
            previous.ActionId, previous.GlobalSequence,
            receivedAt = previous.ReceivedAt == default ? (DateTime?)null : previous.ReceivedAt,
            estimatedMotionEnd = previous.End, firstMotionAbsent = _motionAbsentAt,
            lastInputDenied = _inputDeniedAt, firstWalkAllowed = now,
            x = _observed.Position.X, z = _observed.Position.Y
        });
        _recentNativeMotion = null;
        _motionAbsentAt = _inputDeniedAt = null;
        return true;
    }
    internal void CancelAttack(ulong targetId)
    {
        if (AttackRegion is { } attack && _activeRegion == attack && attack.TargetId == targetId) Cancel();
    }

    // Temporarily stop approaching A to sustain damage on B. The next
    // observation still validates A's rejected lines against both endpoints.
    internal void PauseAttack()
    {
        if (_activeRegion == null || _activeRegion != AttackRegion) return;
        _activeRegion.Invalidate();
        _activeRegion = null;
        AttackSuspended?.Invoke();
        Cancel();
    }

    public void Cancel()
    {
        _avoidAnchor = null;
        _attackRangeCovered = false;
        _manualInput = false;
        Receipt = default;
        UnsafeStep = null;
        VNavSession.ReleaseNavigation(this);
        if (_activeRegion is { } active)
        {
            active.Reset();
            if (active == AttackRegion) AttackSuspended?.Invoke();
            _activeRegion = null;
        }
        if (_route != null || _direct.Enabled) Diag(DateTime.UtcNow, "cancel-requested");
        InvalidatePlanning(default);
        _preparedPath = null; _observedMap = null;
        DropRoute();
        // Keep observation history through claim changes and pending-effect gaps.
        ReleaseDirect();
    }
    public void Dispose()
    {
        if (_disposed) return;
        Cancel(); DrainOnDispose(); _observation.Reset(); _disposed = true;
        _direct.AfterWalkInput = null; _direct.Dispose();
    }
}
