using System;
using System.Collections.Generic;
using DeepDungeon.Fsd.Core;
using System.Numerics;
using MasterPlayer.MechanicRuntime;
using DeepDungeon.Fsd.Dalamud.Map;
using DeepDungeon.Fsd.Dalamud.Runtime.Floor;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;

namespace DeepDungeon.Fsd.Dalamud.Coord;

/// <summary>Unsafe pointer accessors can't be generic args — plain delegate.</summary>
internal unsafe delegate InstanceContentDeepDungeon* DdAccessor();

/// <summary>
/// Real boundary: routes claims through the existing NavigationHelper so the
/// pipeline exercises the same IPC path the legacy engine used.
/// </summary>
internal sealed class RealNativeBoundary : INativeBoundary
{
    private readonly Func<NavigationSurface> _surface;
    private readonly Func<Vector3> _playerPos;
    private readonly FsdChestInteraction _chest;
    private readonly Func<SiteSearchBoundary?> _search;
    private readonly Func<Vector3, bool, EnemyChaseTarget?> _chase;
    private readonly Func<ChestEntry, ChestOvercapProgress> _chestOvercap;
    private readonly Func<EncounterPlanningSnapshot, (Vector3 Position, float Radius)?>? _selectEncounter;
    private readonly Func<AttackTargetVerb, NavOutcome> _attack;

    public RealNativeBoundary(
        Func<NavigationSurface> surface,
        Func<Vector3> playerPos,
        FsdChestInteraction chest,
        Func<SiteSearchBoundary?> search,
        Func<Vector3, bool, EnemyChaseTarget?> chase,
        Func<AttackTargetVerb, NavOutcome> attack,
        Func<ChestEntry, ChestOvercapProgress> chestOvercap,
        Func<EncounterPlanningSnapshot, (Vector3 Position, float Radius)?>? selectEncounter = null)
    {
        _surface = surface;
        _playerPos = playerPos;
        _chest = chest;
        _search = search;
        _chase = chase;
        _chestOvercap = chestOvercap;
        _selectEncounter = selectEncounter;
        _attack = attack;
    }

    public (Vector3 Position, float Radius)? SelectEncounterTarget(EncounterPlanningSnapshot snapshot) => _selectEncounter?.Invoke(snapshot);
    public float EncounterAttackRange => CombatPositionPolicy.DefaultAttackRange(Service.LocalPlayer?.ClassJob.RowId ?? 0);

    public EnemyChaseTarget? ChaseTarget(Vector3 playerPos, bool allowNewTargets) =>
        _chase(playerPos, allowNewTargets);

    public NavigationReceipt Receipt => _surface().Receipt;
    public SiteSearchBoundary? Search => _search();

    // Claim-dispatch channel: shared verbs interpreted here; anything else
    // is a profile verb this boundary doesn't speak — fail, never pretend.
    public NavResult Execute(IClaimVerb? verb) => verb switch
    {
        null or HoldVerb => new(CancelMovementOutcome()),
        ChestTargetVerb chest => NavigateChest(chest),
        AttackTargetVerb attack => new(_attack(attack)),
        GoToVerb { EncounterId: not 0 } g => new(ToOutcome(_surface().PositionForEncounter(
            g.EncounterId, g.Dest, _playerPos(), g.Radius))),
        GoToVerb g => new(Navigate(g.Dest, g.Radius, g.Path)),
        _ => new(NavOutcome.Failed)
    };

    private NavigationState NavigateToChest(NavigationSurface surface, ChestTargetVerb chest, Vector3 player,
        out NavigationRegionExhaustion? exhaustion)
    {
        var result = surface.StayInRegion(_chest.Region, chest.TargetId, chest.Position, player,
            chest.Range.Radius, chest.Range.Radius, yOffset: 0f);
        exhaustion = _chest.Region.Exhaustion is { } exhausted &&
            exhausted.AppliesTo(surface.DutyTerrain, player, chest.Position, offset: 0f)
            ? exhausted : null;
        return result;
    }

    private NavResult NavigateChest(ChestTargetVerb chest)
    {
        var state = NavigateToChest(_surface(), chest, _playerPos(), out var exhausted);
        return exhausted != null ? new(NavOutcome.Unreachable, exhausted) : new(ToOutcome(state));
    }

    private NavOutcome CancelMovementOutcome()
    {
        _surface().Cancel();
        return NavOutcome.Pending;
    }

    // The surface impl owns data+pathfinder+follower — which impl serves a
    // floor is decided once at assembly; the func reads that decision, ops
    // never see or choose the backend themselves.
    public float? RemainingDistance(Vector3 destination, float arrivalRadius) =>
        _surface().RemainingDistance(destination, arrivalRadius, _playerPos());

    public NavOutcome Navigate(Vector3 dest, float arrivalRadius) => Navigate(dest, arrivalRadius, null);
    private NavOutcome Navigate(Vector3 dest, float arrivalRadius, NavigationPath? path) =>
        ToOutcome(_surface().Navigate(dest, _playerPos(), arrivalRadius, path));

    private static NavOutcome ToOutcome(NavigationState state) => state switch
        {
            NavigationState.Arrived => NavOutcome.Arrived,
            NavigationState.Failed or NavigationState.StuckGiveUp => NavOutcome.Failed,
            NavigationState.StuckRepathing => NavOutcome.Pending,
            _ => NavOutcome.Moving
        };

    public void CancelMovement() => _surface().Cancel();

    public string? LastNavFailure => _surface().Failure;

    public NavigationRange ChestRange => _chest.Range;
    public bool DispatchChest(FloorObjectEvidence target, FloorChestKind? kind, DateTime now, ref DateTime lastDispatch) =>
        _chest.TryDispatch(target, kind, now, ref lastDispatch);
    public ChestOvercapProgress ResolveChestOvercap(ChestEntry entry) => _chestOvercap(entry);
}
