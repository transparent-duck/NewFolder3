using System;
using System.Numerics;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Coord;

/// <summary>One floor work identity. Switching destinations or losing input cannot
/// replenish its failure budget. Route and movement ownership stay in navigation.</summary>
internal sealed class TravelProgress(long id)
{
    internal long Id => id;
    internal Vector3? UnsafeApproach { get; set; }
    internal int Failures { get; private set; }
    private float _best = float.PositiveInfinity;
    private int _expanded;
    private float _stalled;
    private float _failureCooldown;
    private long _lastFailedPlan;
    private long _repositionUntil;

    internal NavigationReceipt Approach(NavigationSurface navigation, Vector3 player, Vector3 target,
        float radius, Vector3? recoveryAnchor = null)
    {
        if (_repositionUntil > Environment.TickCount64 && recoveryAnchor is { } anchor &&
            !new NavigationRange(2.5f).HasArrived(player, anchor))
            return navigation.GoTo(anchor, 2.5f);
        _repositionUntil = 0;
        return navigation.GoTo(target, radius);
    }

    internal void ResetMotion()
    {
        _best = float.PositiveInfinity;
        _expanded = 0;
        _stalled = 0;
    }

    internal float StalledSeconds => _stalled;

    // A new request id isn't progress. Measure high-water marks for this goal,
    // even across handoffs between a background search and a usable approach.
    internal float Measure(in NavigationReceipt receipt, float dt, float distance)
    {
        var remaining = receipt.RemainingDistance ?? distance;
        if (remaining < _best - NavigationRange.MovementTolerance || receipt.SearchExpanded > _expanded)
        {
            _best = Math.Min(_best, remaining);
            _expanded = Math.Max(_expanded, receipt.SearchExpanded);
            _stalled = 0;
        }
        else _stalled += dt;
        return _stalled;
    }

    internal FailureKind? Observe(in NavigationReceipt receipt, float dt, int limit, float distance,
        bool allowReposition = false)
    {
        if (!receipt.OwnsMovement || receipt.Status == NavigationStatus.Blocked || receipt.HazardIntervening)
            return null;
        if (_repositionUntil != 0) return null;
        if (receipt.Status == NavigationStatus.Unreachable) return FailureKind.Unreachable;
        // Do not wait for six copies of an identical, deterministic failure.
        // A passage can still use its existing alternate approach once.
        if (receipt.FixedNoPath && receipt.Status == NavigationStatus.NoPath &&
            (!allowReposition || Failures > 0)) return FailureKind.Unreachable;
        if (receipt.Arrived)
        {
            _stalled = 0;
            return null;
        }
        _failureCooldown -= dt;
        Measure(receipt, dt, distance);

        // An outstanding query can stall before any route exists. A completed
        // failure can be returned on many frames between two planning slices.
        var failed = receipt.Status is NavigationStatus.NoPath or NavigationStatus.Failed &&
            receipt.FailedPlanId != 0 && receipt.FailedPlanId != _lastFailedPlan;
        if ((_stalled < 30 && !failed) || _failureCooldown > 0) return null;
        if (_stalled >= 30 && receipt.Status == NavigationStatus.Unavailable)
            return FailureKind.ObservationUnavailable;
        _stalled = 0;
        _lastFailedPlan = receipt.FailedPlanId;
        _failureCooldown = 1;
        if (++Failures >= limit) return receipt.Status == NavigationStatus.NoPath
            ? FailureKind.Unreachable : FailureKind.Blocked;
        if (allowReposition) _repositionUntil = Environment.TickCount64 + 6000;
        return null;
    }
}
