using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Map;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Floor;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using PreEcho;

namespace DeepDungeon.Fsd.Dalamud.Coord;

/// <summary>
/// The site-pool decision driver — owns the site ledger, the intent
/// (committed head + advisory tail) and, in knowledge-driven mode, the
/// shared room-route selection. Navigation is deliberately not owned: the
/// caller reads Head, drives movement however the layer requires
/// (NavigationSurface, GoToVerb claims, ops), then reports the typed
/// outcome back through the captured work token.
///
/// Knowledge mode is the normal-floor path: candidates come from the
/// calibrated yield model (legacy fixed selection as the per-room
/// fallback), work completes through probe/chest/intel postconditions in
/// FloorKnowledge, and route order — not reward argmax — decides the head.
/// </summary>
internal sealed class ObjectiveSiteDriver : IDisposable
{
    private readonly List<ObjectiveSite> _sites = new();
    private string _committedKey = "";
    private SiteWorkToken _committedToken;
    private long _lastRebuildMs;
    // ---- knowledge-driven mode ----
    private DetailedMapRunSnapshot? _map;
    private RunKnowledge? _knowledge;
    private Func<FloorWorkPolicy>? _policy;
    private Action<string, object>? _record;
    private FloorWorkPolicy _workPolicy;
    private bool _routeDirty = true;
    private long _seenKnowledgeRevision = -1;
    private long _seenInventoryRevision = -1;
    private long _seenEvidenceVersion = -1;
    private long _nextAttempt;
    private readonly Dictionary<string, TravelProgress> _attempts = new();
    private readonly List<RoomSitePlanner.RouteWorkItem> _routeWork = new();
    private readonly List<(int Room, Vector3 Pos)> _anchors = new();
    private readonly List<int> _rooms = new();
    private readonly PalantirProvider _palantir = new();
    private NormalFloorGraphSnapshot? _normalGraph;
    private FloorActivity _activity;
    // Floor-level geometry: anchors, legal rooms, pairwise room paths and
    // the distance estimator are built ONCE per floor — never per rebuild.
    private long _geometryGeneration = -1;
    private long _retryRoomPathsAtMs;
    private RoomSitePlanner.RoomDistanceEstimator? _dist;
    private readonly Dictionary<(int From, int To), List<int>?> _roomPaths = new();
    private bool _routePassageOpen;
    private bool _routeRebuilt;
    private string _routeState = "";
    private string _routeSource = "";
    private double? _routeRate;
    private string _routeSkipped = "";
    private int _routeProductive;
    private bool _routeResolved;
    private RoomSitePlanner.CandidateModel? _model;
    private FloorKnowledge? _modelFloor;
    private int _modelSightCount = -1;
    private int _modelProbeCount = -1;
    // Shared floor-pooled profile — built once per pinned catalog+floor;
    // the structural rank mapping is cached here, never per frame.
    private RoomSitePlanner.FloorProbeProfile? _floorProfile;
    private DetailedMapCatalog? _profileCatalog;
    private int _profileFloor = -1;
    /// <summary>Pipeline→scheduler channel: true while the bound op has a
    /// meaningful action in progress (dwell/interaction), false during
    /// plain travel.</summary>
    // Null means no decision yet. Empty candidate lists alone cannot confirm a harvest.
    internal enum WaitFor { None, Map, Passage, SilverHealth, Inventory, Chest, Intuition, Hoard }
    internal readonly record struct FloorWorkSummary(int DeferredChests, bool HarvestReady,
        string? RequiredFailure, WaitFor Waiting);
    internal FloorWorkSummary? Work { get; private set; }
    internal int StableRoom => _room.Current.Value;

    internal bool CommitProtected { get; set; }
    internal FloorKnowledge Floor => _knowledge!.Floor!;
    private bool _silverSafe;
    private string? _lastBlock;

    internal void SetNavigationMap(NavBitmap? map)
    {
        if (ReferenceEquals(_navigationMap, map)) return;
        _navigationMap = map;
        _observedPassageWork.Clear();
        foreach (var key in _failedWorkKeys.Where(pair => pair.Value.Failure == FailureKind.Unreachable)
                     .Select(pair => pair.Key).ToArray())
            _failedWorkKeys.Remove(key);
        _routeDirty = true;
    }

    /// <summary>The most recently ticking driver — read by the world
    /// overlay. Self-registered in TickDecision, cleared on Dispose.</summary>
    internal static ObjectiveSiteDriver? Active { get; private set; }


    internal ObjectiveSite? Head { get; private set; }
    internal TravelProgress HeadTravel => _attempts[_committedKey];
    internal SiteWorkToken HeadToken => _committedToken;

    /// <summary>Chase-position sampler for the quota site — injected by the
    /// host; frozen at each rebuild.</summary>
    internal Func<Vector3?>? ChasePositionProvider;
    internal IReadOnlyList<ObjectiveSite> Sites => _sites;
    internal IReadOnlyList<RoomSitePlanner.RouteWorkItem> RouteWork => _routeWork;
    internal string Status { get; private set; } = "idle";

    internal int OpenCount
    {
        get
        {
            var n = 0;
            foreach (var s in _sites)
                if (s.Status == ObjectiveSiteStatus.Open)
                    n++;
            return n;
        }
    }

    /// <summary>Drop the committed head without an outcome — the boundary's
    /// context-clear semantic.</summary>
    internal void ClearCommit()
    {
        _committedKey = "";
        _committedToken = default;
        Head = null;
    }

    /// <summary>Bind the knowledge-driven normal path: the run-pinned map
    /// snapshot (never DetailedMapCatalogManager.Active), the shared run
    /// knowledge, the mode policy, the authoritative passage-open state
    /// (duty flag, not object-range actors), and decision telemetry.</summary>
    private Func<ChestEntry, bool>? _canClearChestOvercap;

    internal void ConfigureWork(
        DetailedMapRunSnapshot map,
        RunKnowledge knowledge,
        Func<FloorWorkPolicy> policy,
        Action<string, object>? record,
        Func<ChestEntry, bool> canClearChestOvercap)
    {
        _map = map;
        _knowledge = knowledge;
        _policy = policy;
        _record = record;
        _canClearChestOvercap = canClearChestOvercap;
        _lastBlock = null;
        _routeDirty = true;
    }

    /// <summary>Force the next decision tick to rebuild the route —
    /// RequestPlanRefresh's only effect in the normal path.</summary>
    internal void MarkRouteDirty() => _routeDirty = true;

    internal Func<Vector3, bool>? OptionalStopAllowed { get; set; }

    // Evidence from the actual approach, not a straight line to the site.
    // The same attempt can resume when that position becomes viable again.
    internal void ObserveUnsafeApproach(SiteWorkToken token, Vector3 point)
    {
        if (_workPolicy.HarvestChests || Head?.Kind != ObjectiveSiteKind.ConfirmedChest ||
            token != HeadToken || OptionalStopAllowed?.Invoke(point) != false) return;
        HeadTravel.UnsafeApproach = point;
        _routeDirty = true;
    }

    internal void SetNormalGraph(NormalFloorGraphSnapshot? graph)
    {
        if (ReferenceEquals(_normalGraph, graph))
            return;
        _normalGraph = graph;
        _retryRoomPathsAtMs = 0;
        _geometryGeneration = -1;   // legal rooms re-derive on next build
        _modelFloor = null;         // and the model shares that universe
    }

    /// <summary>The floor's live activity pair, sampled once by the
    /// controller after ingest — a passage/combat transition invalidates
    /// the route immediately instead of waiting for the next cadence.</summary>
    internal void SetActivity(in FloorActivity activity)
    {
        if (_activity == activity)
            return;
        _activity = activity;
        _routeDirty = true;
    }

    /// <summary>Floor-level geometry cache: anchors + legal rooms + all
    /// pairwise room paths + the distance estimator, built once per floor
    /// generation. Saved paths live in a dictionary — no dd pointer is
    /// captured by the cached estimator.</summary>
    private unsafe string? GeometryUnavailable(InstanceContentDeepDungeon* dd, FloorKnowledge fk)
    {
        if (_geometryGeneration == fk.Generation && _dist != null)
            return null;
        var centers = _normalGraph?.GetCompleteCenters(dd);
        if (centers == null)
        {
            _dist = null;
            return "等待本層可達房間中心齊備。";
        }
        const string missingPath = "等待本層可達房間之間的連接資料。";
        if (Environment.TickCount64 < _retryRoomPathsAtMs) return missingPath;
        _anchors.Clear();
        _rooms.Clear();
        // Geometry universe = this floor's actual room graph — the layout
        // centers table spans more rooms than the generated floor has.
        foreach (var (room, center) in centers)
        {
            _anchors.Add((room, center));
            _rooms.Add(room);
        }
        _roomPaths.Clear();
        foreach (var a in _rooms)
            foreach (var b in _rooms)
            {
                if (a == b)
                    continue;
                var route = new List<int>();
                if (!RoomGraph.TryBuildRoomRoute(dd, a, b, route))
                {
                    _dist = null;
                    _retryRoomPathsAtMs = Environment.TickCount64 + 1500;
                    return missingPath;
                }
                _roomPaths[(a, b)] = route;
            }
        _geometryGeneration = fk.Generation;
        _dist = new RoomSitePlanner.RoomDistanceEstimator(centers,
            (a, b) => _roomPaths.TryGetValue((a, b), out var p) ? p : null);
        return null;
    }

    internal static string SiteKey(in ObjectiveSite s) =>
        s.Key.Length > 0
            ? s.Key
            : $"{(int)s.Kind}:{(int)(s.Position.X * 2f)}:{(int)(s.Position.Z * 2f)}";

    /// <summary>Per-frame decision tick. Evidence is injected — the driver
    /// never owns an observation scan.</summary>
    internal unsafe void TickDecision(
        InstanceContentDeepDungeon* dd,
        Vector3 playerPos,
        FloorObjectEvidenceSnapshot? evidence)
    {
        Active = this;
        if (dd == null || evidence?.PlayerPosition == null)
        {
            Status = evidence == null ? "no-evidence" : "no-dd";
            Work = null;
            ClearCommit();
            return;
        }
        TickKnowledgeDecision(dd, playerPos, evidence);
    }

    private unsafe void TickKnowledgeDecision(
        InstanceContentDeepDungeon* dd,
        Vector3 playerPos,
        FloorObjectEvidenceSnapshot evidence)
    {
        var fk = _knowledge!.Floor;
        if (fk == null)
        {
            Status = "no-floor-knowledge";
            Work = null;
            ClearCommit();
            return;
        }

        if (GeometryUnavailable(dd, fk) is { } reason)
        {
            _routeDirty = true;
            _routeWork.Clear();
            _sites.Clear();
            Work = null;
            CommitHead(null);
            _lastBlock = Status = reason;
            return;
        }
        var nowMs = Environment.TickCount64;
        bool silverSafe = FsdChestInteraction.SilverSafe;
        if (_silverSafe != silverSafe) { _silverSafe = silverSafe; _routeDirty = true; }
        foreach (var entry in fk.ChestLedger.Entries.Values)
        {
            if (entry.PendingGoldOvercapSlotIndex is { } slot && _knowledge.GetPomanderStock(slot) < 3 ||
                entry.PendingSilverOvercapStoneRowId.HasValue && SiteSearchBoundary.ReadStoneCount(dd) is >= 0 and < 3)
            {
                entry.CapacityFreed();
                var chestKey = $"chest:{entry.EntityId}";
                if (_failedWorkKeys.TryGetValue(chestKey, out var prior) && prior.Failure == FailureKind.InventoryUnconfirmed)
                    _failedWorkKeys.Remove(chestKey);
                _routeDirty = true;
            }
            bool blocked = (entry.PendingGoldOvercapSlotIndex.HasValue || entry.PendingSilverOvercapStoneRowId.HasValue) &&
                _canClearChestOvercap?.Invoke(entry) != true;
            if (blocked != entry.CapacityBlocked) { entry.CapacityBlocked = blocked; _routeDirty = true; }
        }
        var playerRoom = RoomGraph.GetLocalPlayerRoomIndex(dd);
        var dirty = _routeDirty
            || fk.Revision != _seenKnowledgeRevision
            || _knowledge.InventoryRevision != _seenInventoryRevision
            || evidence.Version != _seenEvidenceVersion
            || nowMs - _lastRebuildMs > 1500;
        // Crossing a doorway can flip the raw room id without changing reachability.
        if (playerRoom >= 0) _room.Sample(playerRoom, DateTime.UtcNow);
        if (dirty && _room.Current.Value >= 0 && _failedWorkKeys.Count != 0)
        {
            // Compare with the position at failure, not the room entrance. A small
            // step across the boundary is not evidence of a new approach.
            List<string>? recovered = null;
            foreach (var (key, failure) in _failedWorkKeys)
                if (failure is { Failure: FailureKind.Unreachable, Exhaustion: null, Origin: { } origin } &&
                    failure.Kind != ObjectiveSiteKind.Passage && failure.Room >= 0 &&
                    _room.Current.Value != failure.Room && Vector3.DistanceSquared(playerPos, origin) >= 9f)
                    (recovered ??= new()).Add(key);
            if (recovered != null)
                foreach (var key in recovered) dirty |= _failedWorkKeys.Remove(key);
        }
        if (dirty)
        {
            _lastRebuildMs = nowMs;
            RebuildWorkRoute(dd, evidence, fk, playerPos, playerRoom);
        }
        if (_routeWork.Count == 0)
        {
            // Non-route work may still exist (quota/passage sites are
            // route-independent commitments).
            ObjectiveSite? lone = null;
            foreach (var s in _sites)
                if (s.Status == ObjectiveSiteStatus.Open &&
                    s.Kind is ObjectiveSiteKind.Quota or ObjectiveSiteKind.Passage or ObjectiveSiteKind.PassageSearch)
                { lone = s; break; }
            CommitHead(lone);
            Status = lone.HasValue ? $"head={lone.Value.Kind} route=empty" : _lastBlock ?? "work-resolved";
            EmitRouteRecord(fk);
            return;
        }

        // Head = the first item on the selected route. The committed head
        // survives only while the pipeline reports a meaningful action in
        // progress (probe dwell awaiting postcondition, dispatched chest
        // interaction) — plain travel does not protect it, so work
        // discovered on route can become head without thrashing mid-
        // interaction. Work no longer needed is removed regardless.
        ObjectiveSite? head = _routeWork[0].Site;
        if (CommitProtected && _committedKey.Length > 0)
        {
            for (var i = 0; i < _routeWork.Count; i++)
                if (SiteKey(_routeWork[i].Site) == _committedKey &&
                    _routeWork[i].Site.Status == ObjectiveSiteStatus.Open)
                {
                    head = _routeWork[i].Site;
                    break;
                }
        }
        CommitHead(head);
        EmitRouteRecord(fk);

        Status = head.HasValue
            ? $"head={head.Value.Kind}@{head.Value.RoomIndex} route={_routeWork.Count} " +
              $"rate={(fk.ActiveHoardRate?.ToString("0.000") ?? fk.SelectionSource)}"
            : "route-empty";
    }

    /// <summary>site-route telemetry — emitted only after CommitHead so
    /// the record carries the real committed head and its work token,
    /// the actually selected/skipped keys, and the mode inputs.</summary>
    private void EmitRouteRecord(FloorKnowledge fk)
    {
        if (!_routeRebuilt)
            return;
        _routeRebuilt = false;
        var p = _workPolicy;
        _record?.Invoke("site-route", new
        {
            floor = fk.Floor,
            state = _routeState,
            source = _routeSource,
            rate = _routeRate,
            mode = $"hoard={p.SearchHoard} discovery={p.DiscoveryOnly} " +
                   $"harvest={p.HarvestChests}",
            token = !string.IsNullOrEmpty(_committedToken.Key)
                ? $"{_committedToken.Key}#{_committedToken.Attempt}"
                : null,
            head = Head is { } h ? $"{h.Kind}:{SiteKey(h)}" : null,
            route = _routeWork.Count,
            selected = SelectedKeys(),
            skipped = _routeSkipped,
            productive = _routeProductive,
            passageOpen = _routePassageOpen,
            resolved = _routeResolved,
            hoardFact = fk.HoardProjection.Fact.ToString(),
            hoardSearch = fk.HoardProjection.SearchStatus.ToString(),
            deferredRequiredChests = Work?.DeferredChests, requiredFailure = Work?.RequiredFailure,
            waitingFor = Head == null ? _lastBlock : null,
            // pooled-profile telemetry: membership availability, the
            // deterministic unranked fill count and whether point
            // probabilities carry a real floor estimate.
            profileAvailable = _floorProfile?.Available == true,
            unrankedSlots = _model?.UnrankedSlotCount ?? 0,
            probabilityAvailable = _model?.ProbabilityAvailable == true,
        });
    }

    private void CommitHead(ObjectiveSite? head)
    {
        Head = head;
        if (head.HasValue)
        {
            var key = SiteKey(head.Value);
            if (key != _committedKey)
            {
                _committedKey = key;
                // Rebind the already-registered attempt for this floor+key
                // — a suspend/resume or route re-selection is NOT a fresh
                // execution; a new attempt exists only for first commit.
                var generation = _knowledge!.Floor?.Generation ?? 0;
                if (!_attempts.TryGetValue(key, out var attempt))
                    _attempts[key] = attempt = new(++_nextAttempt);
                _committedToken = new SiteWorkToken(generation, key, attempt.Id);
            }
        }
        else
        {
            _committedKey = "";
            _committedToken = default;
        }
    }

    private unsafe void RebuildWorkRoute(
        InstanceContentDeepDungeon* dd,
        FloorObjectEvidenceSnapshot evidence,
        FloorKnowledge fk,
        Vector3 playerPos,
        int playerRoom)
    {
        _routeDirty = false;
        _seenKnowledgeRevision = fk.Revision;
        _seenInventoryRevision = _knowledge!.InventoryRevision;
        _seenEvidenceVersion = evidence.Version;
        var policy = _policy?.Invoke() ?? default;
        _workPolicy = policy;

        // Floor geometry (anchors, legal rooms, pairwise paths, distance
        // estimator) is built once per floor generation, not per rebuild.
        var dist = _dist!;
        List<int>? roomRoute(int a, int b) => dist.RouteBetween(a, b);

        // Exact reveal position through the existing resolver — not
        // GeneratePlan: only the state is needed here.
        var exact = fk.ExactHoardPosition;
        int? exactRoom = fk.ExactHoardRoomIndex is >= 0 ? fk.ExactHoardRoomIndex : null;
        if (exact.HasValue && exactRoom == null && dist.RoomOf(exact.Value) is var er0 && er0 >= 0)
            exactRoom = er0;

        // Cached calibrated candidate model — rebuilt only when the Sight
        // or completed-probe inputs change (or the floor's knowledge
        // object did), never just because the player/evidence moved.
        var rate = _knowledge!.ObservedHoardRate();
        fk.ActiveHoardRate = rate;
        var observedSight = fk.ObservedSightPositions;
        var spawnRoom = fk.SpawnRoom >= 0 ? fk.SpawnRoom : playerRoom;
        // Shared floor-pooled profile — built ONCE per pinned
        // catalog+floor before completion/Sight filtering, cached on the
        // driver so the structural mapping runs once, not per frame.
        if (_profileFloor != dd->Floor ||
            !ReferenceEquals(_profileCatalog, _map?.Catalog))
        {
            _floorProfile = _map?.Catalog != null
                ? RoomSitePlanner.BuildFloorProfile(_map.Catalog, dd->Floor)
                : null;
            _profileFloor = dd->Floor;
            _profileCatalog = _map?.Catalog;
        }
        if (_modelFloor != fk || _modelSightCount != observedSight.Count ||
            _modelProbeCount != fk.CompletedProbeCount)
        {
            _model = RoomSitePlanner.BuildCandidateModel(
                _map?.Catalog, _map?.HoardYield, dd->ActiveLayoutIndex,
                dd->Floor, spawnRoom, _rooms, observedSight,
                (room, pos) => fk.GetProbeKey(room, pos), fk.IsProbeCompleted,
                _floorProfile);
            _modelFloor = fk;
            _modelSightCount = observedSight.Count;
            _modelProbeCount = fk.CompletedProbeCount;
        }
        var model = _model!;
        // Model availability alone gates model selection — the observed
        // current-run rate is telemetry, never an admission threshold.
        var useModelSelection = model.ModelAvailable;

        DeepDungeonFloorsetTracker.TryGetCurrentFloorsetState(
            dd->Floor, out var floorsetState);
        var opportunity = FloorsetHoardDistributionPolicy.Decide(floorsetState, dd->Floor);
        var evidenceState = HoardEvidencePolicy.Resolve(new HoardEvidenceSnapshot
        {
            BandedEnabled = policy.SearchHoard,
            HoardOpenedThisFloor = fk.HoardAcquired,
            ChatSaysNoHoard = fk.ChatSaysNoHoard,
            ExactHoardObserved = exact.HasValue || fk.HoardRevealed,
            InheritedNoHoardInferred = fk.InheritedNoHoardInferred,
            CachedHoardIndicatorRoomIndex = exactRoom,
            ChatSaysHoard = fk.ChatSaysHoard,
            UsedIntuitionThisFloor = fk.UsedIntuitionThisFloor,
            AwaitingIntuitionResult = fk.IntuitionUsePendingThisFloor,
            IntuitionActive = fk.NativeIntuitionActive,
            FloorsetHoardOpportunity = opportunity,
        });
        // FloorsetDistributionExcluded is terminal no-search handling —
        // never masqueraded back as BlindSearch for cost selection.
        fk.EvidenceState = evidenceState;

        // ---- candidate pool: calibrated model OR the fixed fallback ----
        var candidates = new List<(int Room, string Key, Vector3 Pos, float P)>();
        var optionalProb = new Dictionary<string, double>();
        var fact = FloorHoardProjection.ReadFact(fk, policy.SearchHoard, opportunity);
        bool searchUnknown = fact == HoardFact.Unknown && !fk.IntuitionUsePendingThisFloor;
        bool hasIntuition = fk.NativeIntuitionActive || fk.UsedIntuitionThisFloor;
        bool probeUnknownRooms = searchUnknown && hasIntuition;
        bool blindSearch = searchUnknown && !hasIntuition;
        if (blindSearch)
        {
            if (useModelSelection)
            {
                // The shared floor-pooled initial set ∪ genuine Sight
                // directs is the admission; every model point still
                // contributes its pooled probability to route scoring.
                foreach (var pt in model.Points)
                {
                    optionalProb[pt.Key] = pt.Probability;
                    if (model.InitialProbeKeys.Contains(pt.Key) ||
                        model.DirectProbeKeys.Contains(pt.Key))
                        candidates.Add((pt.RoomIndex, pt.Key,
                            new Vector3(pt.Position.X, pt.Position.Y, pt.Position.Z),
                            (float)pt.Probability));
                }
                fk.SelectionSource = "floor-coverage-95";
            }
            else
            {
                // Fixed selection = the existing per-room K/Direct set with
                // Palantir fallback — never the full calibrated universe.
                fk.SelectionSource = "fallback";
                foreach (var room in _rooms)
                {
                    if (room == spawnRoom)
                        continue;
                    var added = false;
                    if (_map?.Catalog != null &&
                        _map.Catalog.TryGetRoom(dd->ActiveLayoutIndex, room, out var catRoom))
                    {
                        var plan = DetailedMapRoomCandidatePlanner.BuildPriorityOrder(
                            _map.Catalog, catRoom, dd->Floor, observedSight);
                        if (!plan.UsePalantirFallback)
                        {
                            added = true;
                            foreach (var c in plan.DirectCandidates)
                            {
                                var key = fk.GetProbeKey(room, c.Position);
                                candidates.Add((room, key,
                                    new Vector3(c.Position.X, c.Position.Y, c.Position.Z), 0f));
                            }
                            foreach (var c in plan.OrdinaryCandidates)
                            {
                                var key = fk.GetProbeKey(room, c.Position);
                                candidates.Add((room, key,
                                    new Vector3(c.Position.X, c.Position.Y, c.Position.Z), 0f));
                            }
                        }
                    }
                    if (!added)
                        foreach (var p in _palantir.GetCandidatePositionsForRoom(dd, room, _map?.Catalog))
                            candidates.Add((room,
                                fk.GetProbeKey(room, new RawWorldPosition(p.X, p.Y, p.Z)),
                                p, 0f));
                }
            }
        }

        // ---- room intel work (purpose-scoped, never every room) ----
        // Only HOARD candidates and the Intuition-position search are
        // excluded from the spawn room (spawn-no-hoard rule);
        // harvest intel legitimately includes it.
        var intel = new List<(int Room, Vector3 Pos, string Purpose)>();
        void AddIntel(RoomIntelPurpose purpose, bool excludeSpawn)
        {
            var name = purpose.ToString();
            foreach (var (room, pos) in _anchors)
            {
                if ((excludeSpawn && room == spawnRoom) ||
                    fk.IsIntelCompleted(room, purpose))
                    continue;
                intel.Add((room, pos, name));
            }
        }
        if (fact == HoardFact.ConfirmedPresent || probeUnknownRooms)
            AddIntel(RoomIntelPurpose.IntuitionPosition, true);
        if (policy.HarvestChests)
            AddIntel(RoomIntelPurpose.Discovery, false);

        // ---- produce the legal possibility pool ----
        var produced = ObjectiveSiteSource.Produce(
            spawnRoom, candidates, intel);
        int deferredChests = 0;
        var waiting = WaitFor.None;
        foreach (var entry in fk.ChestLedger.Entries.Values)
        {
            bool enabled = entry.Kind switch
            {
                FloorChestKind.Gold => policy.OpenGold,
                FloorChestKind.Silver => policy.OpenSilver,
                _ => policy.OpenBronze
            };
            if (!enabled || entry.Resolved) continue;
            if (entry.CapacityBlocked || entry.Kind == FloorChestKind.Silver && !_silverSafe ||
                entry.SeenSequence == evidence.RefreshSequence && !entry.Object.IsTargetable)
            {
                if (policy.HarvestChests)
                {
                    deferredChests++;
                    if (entry.Kind == FloorChestKind.Silver && !_silverSafe) waiting = WaitFor.SilverHealth;
                    else if (waiting == WaitFor.None) waiting = entry.CapacityBlocked ? WaitFor.Inventory : WaitFor.Chest;
                }
                continue;
            }
            // Keep the observation and all reply/attempt evidence. Only
            // admission to this route changes when the threat moves or dies.
            var key = $"chest:{entry.EntityId}";
            if (!policy.HarvestChests && OptionalStopAllowed is { } allowed)
            {
                if (!allowed(entry.Position)) continue;
                if (_attempts.TryGetValue(key, out var attempt) && attempt.UnsafeApproach is { } via)
                {
                    if (!allowed(via)) continue;
                    attempt.UnsafeApproach = null;
                }
            }
            produced.Add(new ObjectiveSite(-3, ObjectiveSiteKind.ConfirmedChest, entry.RoomIndex, entry.Position,
                ObjectiveSiteSource.RewardOf(ObjectiveSiteKind.ConfirmedChest, entry.Kind), 3f, ObjectiveSiteStatus.Open,
                Chest: entry.Kind, Key: key, ActorId: entry.EntityId));
        }
        if (fact == HoardFact.Located && exact is { } point)
            produced.Add(new ObjectiveSite(-2, ObjectiveSiteKind.Hoard, exactRoom ?? -1, point,
                1f, 3f, ObjectiveSiteStatus.Open,
                Key: $"hoard:{point.X:0.###}:{point.Y:0.###}:{point.Z:0.###}"));
        if (fact == HoardFact.Revealed && !policy.DiscoveryOnly)
        {
            var seen = fk.ObservedBandedChest;
            produced.Add(new ObjectiveSite(-2, ObjectiveSiteKind.BandedHoard, seen is { RoomIndex: >= 0 } chest ? chest.RoomIndex : exactRoom ?? playerRoom,
                seen?.Position ?? exact ?? playerPos, 10f, 3f, ObjectiveSiteStatus.Open, Key: "banded-hoard"));
        }

        // Work failures stay scoped to the observation that produced them —
        // excluded AFTER live/remembered/exact generation, BEFORE the
        // completion merge and admission/required counts; never recorded
        // as completed.
        var requiredFailure = ExcludeFailedWork(produced, playerPos, evidence, policy);
        bool blindCoverageGap = blindSearch &&
            candidates.Any(candidate => _failedWorkKeys.ContainsKey(candidate.Key) &&
                !fk.IsProbeCompleted(candidate.Key));

        // Status merge: completion truth lives in knowledge, not in the
        // previous pool, so an omitted-then-reproduced site cannot revive
        // (no permanent Retryable carryover on the normal path).
        for (var i = 0; i < produced.Count; i++)
        {
            var s = produced[i];
            var key = SiteKey(s);
            if (s.Kind == ObjectiveSiteKind.Candidate && fk.IsProbeCompleted(key))
                produced[i] = s with { Status = ObjectiveSiteStatus.Done, Reason = "probed" };
            else if (s.Kind == ObjectiveSiteKind.RoomProbe &&
                     TryIntelPurpose(key, out var pr, out var room) &&
                     fk.IsIntelCompleted(room, pr))
                produced[i] = s with { Status = ObjectiveSiteStatus.Done, Reason = "intel" };
        }

        // Authoritative activity — the captured normal-decision sample,
        // not an independent Service.Condition read.
        var passageOpen = _activity.PassageOpen;
        _routePassageOpen = passageOpen;
        var inCombatNow = _activity.InCombat;
        var passage = SelectPassageGoal(dd, evidence, playerPos, dist, out bool searchExhausted);
        _selectedPassage = passage;
        var passageRoom = passage?.Room ?? -1;
        var passagePos = MapPos.TryGetRoomCenter(dd, passageRoom, out var passageAnchor)
            ? passageAnchor : passage?.Position ?? playerPos;

        // ---- required goal work vs optional ordinary chests ----
        // Required: exact reveal work, purpose intel, and the chests the
        // MODE makes required — Banded and harvest-mode chests.
        // Ordinary chests are never a
        // destination — admitted only inside rooms already on the route.
        var requiredSites = new List<ObjectiveSite>();
        var chestSites = new List<ObjectiveSite>();
        var candidateSites = new List<ObjectiveSite>();
        foreach (var s in produced)
        {
            if (s.Status != ObjectiveSiteStatus.Open)
                continue;
            switch (s.Kind)
            {
                case ObjectiveSiteKind.BandedHoard:
                case ObjectiveSiteKind.Hoard:
                case ObjectiveSiteKind.HoardIndicator:
                case ObjectiveSiteKind.RoomProbe:
                    requiredSites.Add(s);
                    break;
                case ObjectiveSiteKind.ConfirmedChest:
                    if (policy.HarvestChests)
                        requiredSites.Add(s);
                    else
                        chestSites.Add(s);
                    break;
                case ObjectiveSiteKind.Candidate:
                    candidateSites.Add(s);
                    break;
            }
        }

        Vector3 CenterOf(int room) =>
            MapPos.TryGetRoomCenter(dd, room, out var c) ? c : playerPos;

        // ---- whole-room route ordering ----
        // candidateSites is already the admitted set — the model pool was
        // restricted to the initial-policy + Sight-direct keys at produce
        // time and the fallback produces the fixed per-room set. Required
        // and roomless authoritative work never disappears.
        var selectedCandidates = candidateSites;

        var workByRoom = new Dictionary<int, List<ObjectiveSite>>();
        var roomlessRequired = new List<ObjectiveSite>();
        void AddWork(in ObjectiveSite s)
        {
            if (s.RoomIndex < 0) { roomlessRequired.Add(s); return; }
            if (!workByRoom.TryGetValue(s.RoomIndex, out var list))
                workByRoom[s.RoomIndex] = list = new();
            list.Add(s);
        }
        foreach (var s in requiredSites) AddWork(s);
        foreach (var s in selectedCandidates) AddWork(s);

        var chestByRoom = new Dictionary<int, List<ObjectiveSite>>();
        foreach (var c in chestSites)
            if (c.RoomIndex >= 0)
            {
                if (!chestByRoom.TryGetValue(c.RoomIndex, out var list))
                    chestByRoom[c.RoomIndex] = list = new();
                list.Add(c);
            }

        // Per-room interior preplanned ONCE per rebuild: cheapest
        // insertion evaluated by the expected-search score over the
        // room's work AND ordinary chests; the anchor is the player
        // position in the current room, the room center elsewhere.
        List<ObjectiveSite> OrderRoomItems(int room, List<ObjectiveSite> items)
        {
            var anchor = room == playerRoom ? playerPos : CenterOf(room);
            var order = new List<ObjectiveSite>(items.Count);
            var pool = items.OrderBy(x => x.Key ?? string.Empty,
                StringComparer.Ordinal).ToList();
            foreach (var s in pool)
            {
                var bestPos = order.Count;
                var bestScore = double.MaxValue;
                for (var i = 0; i <= order.Count; i++)
                {
                    var trial = new List<ObjectiveSite>(order.Count + 1);
                    trial.AddRange(order);
                    trial.Insert(i, s);
                    var sc = RoomSitePlanner.ExpectedSearchSeconds(
                        anchor, trial, (a, b) => dist.Meters(a, b), optionalProb);
                    if (sc < bestScore) { bestScore = sc; bestPos = i; }
                }
                order.Insert(bestPos, s);
            }
            return order;
        }
        var interior = new Dictionary<int, List<ObjectiveSite>>();
        List<ObjectiveSite> InteriorFor(int room)
        {
            if (!interior.TryGetValue(room, out var items))
            {
                var pool = new List<ObjectiveSite>();
                if (workByRoom.TryGetValue(room, out var w)) pool.AddRange(w);
                if (chestByRoom.TryGetValue(room, out var ch)) pool.AddRange(ch);
                interior[room] = items = pool.Count > 0
                    ? OrderRoomItems(room, pool) : pool;
            }
            return items;
        }
        var destRooms = new List<int>(workByRoom.Keys);
        destRooms.Sort();

        // Expand a room order along the real RoomDistanceEstimator paths:
        // every visited room is processed at its FIRST traversal —
        // corridor work and chests are served en route, never duplicated.
        List<int> ExpandVisit(IReadOnlyList<int> roomOrder)
        {
            var visit = new List<int>();
            var seen = new HashSet<int>();
            var from = playerRoom;
            foreach (var dest in roomOrder)
            {
                // A destination already served en route is skipped
                // WITHOUT moving the virtual cursor back to it — that
                // would admit chests on a leg the flat route never takes.
                if (seen.Contains(dest))
                    continue;
                var path = roomRoute(from, dest);
                if (path != null)
                    foreach (var r in path)
                        if (seen.Add(r)) visit.Add(r);
                if (seen.Add(dest)) visit.Add(dest);
                from = dest;
            }
            if (playerRoom >= 0 && seen.Add(playerRoom))
                visit.Insert(0, playerRoom);
            return visit;
        }
        List<ObjectiveSite> FlattenVisit(IReadOnlyList<int> visit)
        {
            var flat = new List<ObjectiveSite>();
            foreach (var room in visit)
                flat.AddRange(InteriorFor(room));
            return flat;
        }
        float RouteMeters(IReadOnlyList<ObjectiveSite> flat, Vector3 terminalPos)
        {
            var meters = 0f;
            var prev = playerPos;
            foreach (var s in flat)
            {
                meters += dist.Meters(prev, s.Position);
                prev = s.Position;
            }
            return meters + dist.Meters(prev, terminalPos);
        }
        Vector3 RouteTerminal(List<int> order) =>
            passageOpen ? passagePos
                : (order.Count > 0 ? CenterOf(order[^1]) : playerPos);

        // Destination-room ordering: full permutations up to 6 rooms
        // (720), nearest-room seed + bounded single-room relocations
        // above — computational bounds, not admission limits.
        List<int> bestOrder = new(destRooms);
        List<ObjectiveSite>? bestFlat = null;
        double bestScore = double.MaxValue;
        float bestMeters = float.MaxValue;
        var bestSignature = "";
        void Evaluate(List<int> order, out List<ObjectiveSite> flat,
            out double score, out float meters, out string signature)
        {
            flat = FlattenVisit(ExpandVisit(order));
            score = RoomSitePlanner.ExpectedSearchSeconds(
                playerPos, flat, (a, b) => dist.Meters(a, b), optionalProb);
            meters = RouteMeters(flat, RouteTerminal(order));
            signature = string.Join('>', flat.Select(s => s.Key));
        }
        bool Better(double score, float meters, string signature) =>
            score < bestScore - 1e-9 ||
            (Math.Abs(score - bestScore) <= 1e-9 &&
                (meters < bestMeters - 1e-6f ||
                 (Math.Abs(meters - bestMeters) <= 1e-6f &&
                  string.CompareOrdinal(signature, bestSignature) < 0)));
        void Consider(List<int> order)
        {
            Evaluate(order, out var flat, out var score, out var meters,
                out var signature);
            if (bestFlat == null || Better(score, meters, signature))
            {
                bestScore = score;
                bestMeters = meters;
                bestSignature = signature;
                bestOrder = new List<int>(order);
                bestFlat = flat;
            }
        }
        if (destRooms.Count <= 6)
        {
            void Permute(List<int> items, int k)
            {
                if (k == items.Count) { Consider(items); return; }
                for (var i = k; i < items.Count; i++)
                {
                    (items[k], items[i]) = (items[i], items[k]);
                    Permute(items, k + 1);
                    (items[k], items[i]) = (items[i], items[k]);
                }
            }
            Permute(new List<int>(destRooms), 0);
            if (destRooms.Count == 0)
                Consider(new List<int>());
        }
        else
        {
            var order = new List<int>();
            var rest = new List<int>(destRooms);
            var from = playerRoom;
            while (rest.Count > 0)
            {
                var bi = 0;
                var bd = int.MaxValue;
                for (var i = 0; i < rest.Count; i++)
                {
                    var d = NormalGraphDistance(from, rest[i]);
                    if (d < bd) { bd = d; bi = i; }
                }
                from = rest[bi];
                order.Add(rest[bi]);
                rest.RemoveAt(bi);
            }
            Consider(order);
            var improved = true;
            for (var pass = 0; improved && pass < destRooms.Count; pass++)
            {
                improved = false;
                for (var i = 0; i < order.Count; i++)
                    for (var j = 0; j < order.Count; j++)
                    {
                        if (i == j) continue;
                        var moved = order[i];
                        var trial = new List<int>(order);
                        trial.RemoveAt(i);
                        trial.Insert(j > i ? j - 1 : j, moved);
                        Evaluate(trial, out var flat2, out var sc2,
                            out var m2, out var sig2);
                        if (sc2 < bestScore - 1e-9 ||
                            (Math.Abs(sc2 - bestScore) <= 1e-9 &&
                             m2 < bestMeters - 1e-6f))
                        {
                            order = trial;
                            bestScore = sc2;
                            bestMeters = m2;
                            bestSignature = sig2;
                            bestOrder = new List<int>(trial);
                            bestFlat = flat2;
                            improved = true;
                        }
                    }
            }
        }
        var visit = ExpandVisit(bestOrder);
        var flatWork = bestFlat ?? new List<ObjectiveSite>();

        // Ordinary chests are admitted only on actual routes — they
        // never add a destination. With no work destinations, keep the
        // existing current-room to passage-room admission route; when
        // passage is open, the leg toward it admits chests en route.
        var ordinaryChestKeys = new HashSet<string>();
        foreach (var c in chestSites) ordinaryChestKeys.Add(SiteKey(c));
        var admittedChests = 0;
        foreach (var s in flatWork)
            if (s.Kind == ObjectiveSiteKind.ConfirmedChest &&
                ordinaryChestKeys.Contains(SiteKey(s)))
                admittedChests++;
        if (passageRoom >= 0 && (destRooms.Count == 0 || passageOpen && visit.Count > 0))
        {
            var seen = new HashSet<int>(visit);
            var leg = new List<int>();
            int legStart = destRooms.Count == 0 ? playerRoom : visit[^1];
            foreach (var r in roomRoute(legStart, passageRoom) ??
                new List<int>())
                if (seen.Add(r)) leg.Add(r);
            if (seen.Add(passageRoom)) leg.Add(passageRoom);
            foreach (var room in leg)
            {
                if (!chestByRoom.ContainsKey(room)) continue;
                foreach (var c in InteriorFor(room))
                    if (c.Kind == ObjectiveSiteKind.ConfirmedChest)
                    { flatWork.Add(c); ++admittedChests; }
            }
        }
        flatWork.AddRange(roomlessRequired);

        // HOARD search obligation — separate from ordinary admitted work.
        // Factual terminal states and a discovered coffer resolve it;
        // pending/known-present/exact states never do; in blind search
        // "no selected hoard-oriented work" is a policy conclusion.
        var hoardWorkRemaining = selectedCandidates.Count;
        foreach (var s in requiredSites)
            if (s.Kind is ObjectiveSiteKind.Hoard or ObjectiveSiteKind.HoardIndicator ||
                (s.Kind == ObjectiveSiteKind.RoomProbe &&
                 s.Key.EndsWith(":IntuitionPosition", StringComparison.Ordinal)))
                hoardWorkRemaining++;
        bool blindExhausted = blindSearch && hoardWorkRemaining == 0 && !blindCoverageGap;
        bool roomsExhausted = probeUnknownRooms && _anchors.Count != 0 &&
            _anchors.All(anchor => anchor.Room == spawnRoom ||
                fk.IsIntelCompleted(anchor.Room, RoomIntelPurpose.IntuitionPosition));
        bool exhausted = evidence.Available && (blindExhausted || roomsExhausted);
        bool unobserved = exhausted && (roomsExhausted || fk.CompletedProbeCount > 0);
        bool incompleteBlindSearch = blindCoverageGap && hoardWorkRemaining == 0;
        string? observationResult = unobserved ? "unobserved" : incompleteBlindSearch ? "incomplete" : null;
        if (observationResult != _hoardObservationResult && observationResult != null)
            _record?.Invoke($"hoard-{observationResult}", new { floor = dd->Floor, state = evidenceState,
                completedProbes = fk.CompletedProbeCount, evidence.RefreshSequence });
        _hoardObservationResult = observationResult;
        fk.HoardProjection = FloorHoardProjection.Resolve(fact, policy.DiscoveryOnly,
            evidence.BandedChests.Count > 0 && evidence.BandedChests[0].IsTargetable,
            _failedWorkKeys.ContainsKey("banded-hoard"), hoardWorkRemaining > 0, fk.IntuitionUsePendingThisFloor, blindCoverageGap,
            exhausted);
        bool hoardResolved = fk.HoardProjection.SearchStatus is HoardSearchStatus.Done or HoardSearchStatus.Exhausted;


        // Losing the final legal action is not evidence of an empty floor.
        if (fk.HoardProjection.SearchStatus == HoardSearchStatus.Blocked)
            requiredFailure ??= incompleteBlindSearch ? "部分寶藏候選點探查失敗，無法完成本層搜尋。"
                : "尚有寶藏工作，但沒有可繼續探查的位置。";
        if (policy.DiscoveryOnly && fk.HoardProjection is { Fact: HoardFact.Unknown, SearchStatus: HoardSearchStatus.Exhausted })
            requiredFailure ??= "寶藏檢查沒有取得可靠結果。";

        // Keep admitted chests on the route while combat runs alongside travel.
        // Only chase actively when there is no useful room work left.
        var useful = requiredSites.Count + selectedCandidates.Count + admittedChests;
        if (!passageOpen && _failedWorkKeys.TryGetValue("quota", out var quotaFailure))
            requiredFailure ??= $"無法取得清怪房間資料（{quotaFailure.Failure}）。";
        if (useful == 0 && (inCombatNow || !passageOpen && deferredChests == 0 && requiredFailure == null))
            produced.Add(new ObjectiveSite(
                -1, ObjectiveSiteKind.Quota, -1,
                ChasePositionProvider?.Invoke() ?? playerPos,
                ObjectiveSiteSource.RewardOf(ObjectiveSiteKind.Quota, 0), 10f,
                ObjectiveSiteStatus.Open, Key: "quota"));

        // Passage: open, out of combat, hoard resolved, and no required
        // work left — admitted on-route chests may precede it.
        ObjectiveSite? passageSite = null;
        bool readyForPassage = requiredFailure == null && deferredChests == 0 && passageOpen && !inCombatNow && hoardResolved &&
            requiredSites.Count == 0 && selectedCandidates.Count == 0;
        bool harvestReady = useful == 0 && deferredChests == 0 && hoardResolved && requiredFailure == null;
        if (readyForPassage && useful == 0 && passage == null)
        {
            if (searchExhausted)
                requiredFailure = "已完成地圖標記的出口探查，找不到尚可嘗試的燈籠。";
            else waiting = WaitFor.Passage;
        }
        else if (waiting == WaitFor.None && fk.HoardProjection.SearchStatus == HoardSearchStatus.Waiting)
            waiting = fk.IntuitionUsePendingThisFloor ? WaitFor.Intuition : WaitFor.Hoard;

        if (flatWork.Count == 0 && useful != 0)
            requiredFailure = "仍有必要工作，但房間路線沒有可執行的目標。";
        var blockedReason = flatWork.Count != 0 || inCombatNow ? null : requiredFailure ?? (waiting switch
        {
            WaitFor.SilverHealth => "等待生命值恢復到 85% 以開啟必要銀箱。",
            WaitFor.Inventory => "等待必要寶箱的庫存空位或可用道具。",
            WaitFor.Chest => "等待必要寶箱可交互。",
            WaitFor.Passage => DescribePassageBlock(evidence),
            WaitFor.Intuition => "等待感知道具結果。",
            WaitFor.Hoard => "等待本層寶藏觀測。",
            _ => null
        });
        if (blockedReason != _lastBlock)
        {
            _lastBlock = blockedReason;
            _record?.Invoke("floor-work-block", new { floor = dd->Floor, reason = blockedReason,
                failed = _failedWorkKeys.Select(item => new { item.Key, reason = item.Value.Failure?.ToString() }).ToArray(),
                observedPassagePoints = _observedPassageWork.ToArray() });
        }
        if (readyForPassage && passage is { } goal)
        {
            passageSite = new ObjectiveSite(
                -100, goal.IsSearch ? ObjectiveSiteKind.PassageSearch : ObjectiveSiteKind.Passage,
                goal.Room, goal.Position, ObjectiveSiteSource.RewardOf(ObjectiveSiteKind.Passage, 0), 4f,
                ObjectiveSiteStatus.Open, Key: goal.Key, ActorId: goal.ActorId);
            produced.Add(passageSite.Value);
        }

        _sites.Clear();
        _sites.AddRange(produced);

        // ---- flattened route assembly ----
        _routeWork.Clear();
        foreach (var s in flatWork)
        {
            var key = SiteKey(s);
            _routeWork.Add(new RoomSitePlanner.RouteWorkItem(s, 0f,
                optionalProb.TryGetValue(key, out var wprob) ? wprob : 0d));
        }
        // Admitted on-route chests order before actual passage traversal —
        // the passage site is the terminal item.
        if (passageSite is { } terminal)
            _routeWork.Add(new RoomSitePlanner.RouteWorkItem(terminal, 0f, 0d));

        // Publish effective progress from the SELECTED work — quota and
        // passage are progression-only and never count as pending work.
        Work = new(deferredChests, harvestReady, requiredFailure, waiting);
        _routeRebuilt = true;
        _routeState = evidenceState.ToString();
        _routeSource = fk.SelectionSource;
        _routeRate = rate;
        _routeProductive = useful;
        _routePassageOpen = passageOpen;
        _routeResolved = hoardResolved;
        _routeSkipped = "";
        {
            var skipped = new List<string>();
            var routed = new HashSet<string>();
            foreach (var w in _routeWork)
                routed.Add(SiteKey(w.Site));
            foreach (var s in produced)
                if (s.Status == ObjectiveSiteStatus.Open &&
                    s.Kind is not ObjectiveSiteKind.Quota && !routed.Contains(SiteKey(s)))
                    skipped.Add(SiteKey(s));
            _routeSkipped = string.Join(",", skipped);
        }
    }

    private int NormalGraphDistance(int from, int to)
    {
        if (from < 0 || to < 0)
            return 999;
        if (from == to)
            return 0;
        var g = _normalGraph;
        return g != null ? g.RoomDistances[from, to] : 999;
    }

    private string SelectedKeys()
    {
        var keys = new List<string>(_routeWork.Count);
        foreach (var w in _routeWork)
            keys.Add(SiteKey(w.Site));
        return string.Join(",", keys);
    }

    private static bool TryIntelPurpose(string key, out RoomIntelPurpose purpose, out int room)
    {
        purpose = default;
        room = -1;
        if (!key.StartsWith("probe:", StringComparison.Ordinal))
            return false;
        var parts = key.Split(':');
        return parts.Length == 3 && int.TryParse(parts[1], out room) &&
            Enum.TryParse(parts[2], out purpose);
    }

    /// <summary>Typed outcome for the captured work token — the only write
    /// path from execution back to work truth. A late result updates its
    /// original floor work, never a different head or floor.</summary>
    private readonly record struct WorkFailure(ObjectiveSiteKind Kind, FailureKind? Failure,
        FloorObjectEvidence? ActorObservation, NavigationRegionExhaustion? Exhaustion, int Room, Vector3? Origin);
    private readonly Dictionary<string, WorkFailure> _failedWorkKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _observedPassageWork = new(StringComparer.Ordinal);
    private NavBitmap? _navigationMap;
    private readonly Sustained<int> _room = new(-1);
    private string? _hoardObservationResult;
    private PassageGoal? _selectedPassage;

    internal (RunFloorRoutePointFact[] Route, string? Unavailable) BuildNonHoardRoute(
        Vector3 origin, int originRoom)
    {
        if (_dist is not { } dist || _selectedPassage is not { } goal)
            return ([], "no reachable passage objective is available");
        if (originRoom < 0 || goal.Room < 0 ||
            (originRoom != goal.Room && dist.RouteBetween(originRoom, goal.Room) == null))
            return ([], "origin and passage objective have no room route");

        var route = new List<RunFloorRoutePointFact>
        {
            new(originRoom, new(origin.X, origin.Y, origin.Z), RunFloorRoutePointKind.Origin)
        };
        var rooms = new List<int> { originRoom };
        foreach (var room in dist.RouteBetween(originRoom, goal.Room) ?? [])
            if (rooms[^1] != room) rooms.Add(room);
        if (rooms[^1] != goal.Room) rooms.Add(goal.Room);
        foreach (var room in rooms)
        {
            var anchor = _anchors.Find(a => a.Room == room).Pos;
            var position = route.Count == 1 && room == originRoom ? origin : anchor;
            var chests = _sites.Where(s => s.Kind == ObjectiveSiteKind.ConfirmedChest &&
                s.Status == ObjectiveSiteStatus.Open && s.RoomIndex == room).ToList();
            while (chests.Count > 0)
            {
                var next = chests.MinBy(c => dist.Meters(position, c.Position));
                chests.Remove(next);
                position = next.Position;
                route.Add(new(room, new(position.X, position.Y, position.Z), RunFloorRoutePointKind.RetainedVisibleChest));
            }
        }
        route.Add(new(goal.Room, new(goal.Position.X, goal.Position.Y, goal.Position.Z), RunFloorRoutePointKind.Passage));
        return (route.ToArray(), null);
    }

    private unsafe PassageGoal? SelectPassageGoal(InstanceContentDeepDungeon* dd,
        FloorObjectEvidenceSnapshot evidence, Vector3 player, RoomSitePlanner.RoomDistanceEstimator distance,
        out bool exhausted)
    {
        exhausted = false;
        var beacons = new List<PassageBeacon>(evidence.PassageActors.Count);
        foreach (var actor in evidence.PassageActors)
        {
            var key = $"pass:{actor.GameObjectId}";
            // A completed contact wait excludes this actor ID for the floor.
            if (_failedWorkKeys.TryGetValue(key, out var failure) && failure.Failure != FailureKind.PassageNoTransfer)
            {
                bool changed = failure.ActorObservation is not { } previous ||
                    previous.Position != actor.Position || previous.SharedTimelineState != actor.SharedTimelineState;
                if (changed && NativePassageAvailability.IsAvailable(actor.BaseId, actor.SharedTimelineState) ||
                    failure.Failure == FailureKind.PassageUnobserved &&
                    NativePassageAvailability.IsRemoved(actor.BaseId, actor.SharedTimelineState))
                    _failedWorkKeys.Remove(key);
            }
            beacons.Add(new(actor.GameObjectId, actor.BaseId, actor.SharedTimelineState, actor.Position));
        }

        var points = new List<PassageSearchPoint>();
        var flags = dd->MapData;
        int mappedPassageRooms = 0;
        foreach (var (room, center) in _anchors)
            if ((flags[room] & InstanceContentDeepDungeon.RoomFlags.Passage) != 0)
            {
                mappedPassageRooms++;
                points.Add(new(room, center));
                if (_navigationMap != null)
                    foreach (var point in _navigationMap.PassageObservationPoints)
                        if (point.Room == room) points.Add(point);
            }

        ulong committed = CommitProtected && Head is { Kind: ObjectiveSiteKind.Passage } head ? head.ActorId : 0;
        if (committed != 0 && _selectedPassage is { } prior && prior.ActorId == committed &&
            !evidence.PassageActors.Any(a => a.GameObjectId == committed))
            return prior;
        var selected = PassageGoalPolicy.Select(beacons, points,
            point => distance.Meters(player, point),
            goal => !_failedWorkKeys.ContainsKey(goal.Key) && !_observedPassageWork.Contains(goal.Key),
            committed);
        if (committed != 0 && selected is { } observed && observed.ActorId == committed &&
            _selectedPassage is { } previousGoal && previousGoal.ActorId == committed)
            return observed with { Room = previousGoal.Room };
        if (selected != null || !_activity.PassageOpen || !evidence.Available ||
            evidence.ScannedObjectCount == 0 || mappedPassageRooms == 0) return selected;

        // A failed approach is not a completed scan. Verify coverage against the
        // native flags so an omitted room or a transitional actor cannot stop the run.
        int markedRooms = 0;
        foreach (var roomFlags in flags)
            if ((roomFlags & InstanceContentDeepDungeon.RoomFlags.Passage) != 0) markedRooms++;
        exhausted = markedRooms == mappedPassageRooms &&
            !_failedWorkKeys.Values.Any(failed => failed.Kind == ObjectiveSiteKind.Passage &&
                failed.Failure == FailureKind.PassageUnobserved) &&
            points.All(point => _observedPassageWork.Contains(new PassageGoal(point.Room, point.Position, SearchDoor: point.Door).Key)) &&
            beacons.All(beacon => NativePassageAvailability.IsRemoved(beacon.BaseId, beacon.State) ||
                NativePassageAvailability.IsAvailable(beacon.BaseId, beacon.State) &&
                _failedWorkKeys.TryGetValue($"pass:{beacon.ActorId}", out var failed) &&
                failed.Failure is FailureKind.PassageNoTransfer or FailureKind.Unreachable);
        return null;
    }

    private static FloorObjectEvidence? ObserveChestTarget(ObjectiveSite site, FloorObjectEvidenceSnapshot evidence)
    {
        if (site.Kind == ObjectiveSiteKind.BandedHoard)
            return evidence.BandedChests.Count > 0 ? evidence.BandedChests[0] : null;
        foreach (var chest in evidence.Chests)
            if (chest.Object.EntityId == site.ActorId) return chest.Object;
        return null;
    }

    private string? ExcludeFailedWork(List<ObjectiveSite> sites, Vector3 player,
        FloorObjectEvidenceSnapshot evidence, FloorWorkPolicy policy)
    {
        if (_failedWorkKeys.Count == 0) return null;
        string? blocked = null;
        sites.RemoveAll(site =>
        {
            if (!StillFailed(site)) return false;
            if (site.Kind is ObjectiveSiteKind.BandedHoard or ObjectiveSiteKind.Hoard or ObjectiveSiteKind.HoardIndicator
                or ObjectiveSiteKind.RoomProbe || policy.HarvestChests && site.Kind == ObjectiveSiteKind.ConfirmedChest)
            {
                var key = SiteKey(site);
                blocked ??= $"必要工作 {key} 未完成（{_failedWorkKeys[key].Failure}）";
            }
            return true;
        });
        return blocked;

        bool StillFailed(ObjectiveSite site)
        {
            var key = SiteKey(site);
            if (!_failedWorkKeys.TryGetValue(key, out var failure)) return false;
            if (failure.Exhaustion is { } exhausted)
            {
                if (exhausted.AppliesTo(_navigationMap, player, site.Position, offset: 0f)) return true;
            }
            else
            {
                if (site.Kind is not (ObjectiveSiteKind.ConfirmedChest or ObjectiveSiteKind.BandedHoard) ||
                    !evidence.Available) return true;
                var current = ObserveChestTarget(site, evidence);
                // Unloading the actor says nothing about whether a retry can succeed.
                if (current == null) return true;
                if (current?.GameObjectId == failure.ActorObservation?.GameObjectId &&
                    current?.Position == failure.ActorObservation?.Position &&
                    current?.IsTargetable == failure.ActorObservation?.IsTargetable) return true;
            }
            _failedWorkKeys.Remove(key);
            return false;
        }
    }

    private string DescribePassageBlock(FloorObjectEvidenceSnapshot evidence)
    {
        if (!evidence.Available) return "等待出口物件觀測。";
        foreach (var (key, failure) in _failedWorkKeys)
            if (failure.Kind is ObjectiveSiteKind.Passage or ObjectiveSiteKind.PassageSearch)
                return $"出口工作 {key} 未完成（{failure.Failure}），等待燈籠或地形更新。";
        return _observedPassageWork.Count > 0
            ? "已觀測指定出口區域，等待可用燈籠出現。"
            : "尚未觀測到可用燈籠或出口探查位置。";
    }

    private void RejectWorkKey(string key, WorkFailure failure)
    {
        _failedWorkKeys[key] = failure;
        _sites.RemoveAll(s => SiteKey(s) == key);
        _routeWork.RemoveAll(w => SiteKey(w.Site) == key);
    }

    internal void ReportWorkOutcome(SiteWorkToken token, ObjectiveSite site, SiteWorkOutcome outcome, FailureKind? failure,
        FloorObjectEvidenceSnapshot? evidence, NavigationRegionExhaustion? exhaustion)
    {
        var fk = _knowledge?.Floor;
        if (fk == null || fk.Generation != token.FloorGeneration)
            return;
        if (!_attempts.TryGetValue(token.Key, out var latest) || latest.Id != token.Attempt)
            return;
        if (outcome is SiteWorkOutcome.Completed or SiteWorkOutcome.Failed) _attempts.Remove(token.Key);
        for (var i = 0; i < _sites.Count; i++)
            if (SiteKey(_sites[i]) == token.Key)
            {
                var s = _sites[i];
                var status = outcome switch
                {
                    SiteWorkOutcome.Completed => ObjectiveSiteStatus.Done,
                    // Non-completion outcomes never establish completion;
                    // Failed work stays excluded until its blocking
                    // observation changes.
                    _ => ObjectiveSiteStatus.Open,
                };
                _sites[i] = s with { Status = status, Reason = failure?.ToString() };
                break;
            }
        if (outcome == SiteWorkOutcome.Completed)
        {
            if (site.Kind == ObjectiveSiteKind.PassageSearch)
            {
                if (evidence?.PlayerPosition is { } position)
                {
                    _observedPassageWork.Add(token.Key);
                    _record?.Invoke("passage-area-observed", new { floor = fk.Floor, token.Key,
                        sequence = evidence.RefreshSequence, position });
                }
            }
            else if (site.Kind == ObjectiveSiteKind.Candidate)
                fk.MarkProbeCompleted(token.Key);
            else if (TryIntelPurpose(token.Key, out var purpose, out var room))
                fk.MarkIntelCompleted(room, purpose);
            // Hoard acquisition itself is the native count delta —
            // standing on the point is never "acquired".
        }
        // A failed attempt establishes that this observation did not
        // produce a route or result. It does not establish completion.
        if (outcome == SiteWorkOutcome.Failed)
        {
            FloorObjectEvidence? observation = null;
            if (site.Kind == ObjectiveSiteKind.Passage && evidence?.Available == true)
                foreach (var actor in evidence.PassageActors)
                    if (actor.GameObjectId == site.ActorId) { observation = actor; break; }
            if (site.Kind is (ObjectiveSiteKind.ConfirmedChest or ObjectiveSiteKind.BandedHoard) && evidence?.Available == true)
                observation = ObserveChestTarget(site, evidence);
            RejectWorkKey(token.Key, new(site.Kind, failure, observation, exhaustion, _room.Current.Value, evidence?.PlayerPosition));
        }
        _routeDirty = true;
        if (Head is { } h && SiteKey(h) == token.Key)
        {
            ClearCommit();
            CommitProtected = false;
        }
    }

    public void Dispose()
    {
        if (Active == this)
            Active = null;
        _sites.Clear();
        _routeWork.Clear();
        _attempts.Clear();
        _failedWorkKeys.Clear();
        Head = null;
        _committedKey = "";
        _committedToken = default;
        Status = "disposed";
    }
}
