using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using MasterPlayer.MechanicRuntime;

namespace Gameplay.Dalamud.Encounter;

/// <summary>
/// Dalamud host for the native encounter runtime.
/// Feeds the world, runs modules, and publishes shared hints and drawings.
/// Movement remains owned by the coordinator's navigation surface.
/// </summary>
public sealed partial class EncounterMechanicHost : IEncounterSource, IDisposable
{
    public EncounterMechanicHost(global::Dalamud.Plugin.IDalamudPluginInterface pluginInterface, Func<ulong>? scopeVersionProvider = null,
        EncounterStrategyConfig? strategy = null)
    {
        _scopeVersion = scopeVersionProvider;
        _strategy = strategy;
        ArgumentNullException.ThrowIfNull(pluginInterface);
        pluginInterface.Create<Service>(Array.Empty<object>());
    }

    private Gameplay.Dalamud.Navigation.NavigationSurface? _navigation;
    public Gameplay.Dalamud.Navigation.NavigationSurface Navigation => _navigation ??= new(
        static () => null, null, ReadMovement);
    internal EncounterPlanningSnapshot? ReadMovement() => _encounterSnapshot ?? _localHazards;
    private MechanicExecutionController? _execution;
    private EncounterContext? _context;
    private DateTime _nextPublication;
    private MechanicPendingDisplacement[] _publishedPendingDisplacements = [];
    private NativeDisplacementObservation? _publishedNativeDisplacement;
    private DateTime _lastObservation;
    private DateTime _hintsCapturedAt;
    private bool _lastActive;
    private (ushort Territory, ulong Player, ulong Boss) _lastIdentity;
    private readonly EncounterActorObservations _actorObservations = new();
    private EncounterPlanningSnapshot? _encounterSnapshot, _localHazards;
    private readonly EncounterDrawing _drawing = new();
    private MechanicCastLocationCache? _castLocations;
    private MechanicMapEffectCapture? _mapEffects;
    private bool _initFailed, _disposed;
    private string? _lastHostError;
    private string? _eventFailure;
    private ushort _healthTerritory = ushort.MaxValue;
    private readonly Func<ulong>? _scopeVersion;
    private readonly EncounterStrategyConfig? _strategy;
    private ulong _healthFloor;

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }
    public string? ActiveModuleName { get; private set; }
    public int LastActorCount { get; private set; }
    private IReadOnlyList<MechanicDrawCommand>? _drawCommands;
    public int LastDrawCommandCount => LastDrawCommands.Count;
    public IReadOnlyList<MechanicDrawCommand> LastDrawCommands => _drawCommands ??= _drawing.Capture(_encounterSnapshot);

    private readonly EncounterEventBuffer _eventBuffer = new();

    private void EnsureSession()
    {
        if (_context != null || _initFailed)
            return;
        try
        {
            MechanicRuntimeEnvironment.Initialize(Service.DataManager.GameData);
            _events = new NativeEncounterEvents(this);
            _context = new EncounterContext { Strategy = _strategy };
            _castLocations = new MechanicCastLocationCache(_eventBuffer);
            _mapEffects = new MechanicMapEffectCapture(_eventBuffer);
            Service.Log.Info("[Encounter] mechanic host initialized");
        }
        catch (Exception ex)
        {
            _initFailed = true;
            IsAvailable = false;
            LastError = $"Encounter initialization failed: {ex.Message}";
            Service.Log.Error(ex, "[Encounter] mechanic runtime init failed; host disabled");
            Detach();
            DisposeSessionResources();
        }
    }

    public void Update(IFramework _, bool automationEnabled, bool drawEnabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!automationEnabled && !drawEnabled)
        {
            if (_context != null || _initFailed) Reset();
            return;
        }
        var territory = (ushort)Service.ClientState.TerritoryType;
        if (_healthTerritory != territory && (_initFailed || _eventFailure != null ||
            _castLocations?.Failure != null || _eventBuffer.Faulted)) Reset();
        if (_healthTerritory != territory) _healthFloor = default;
        _healthTerritory = territory;
        EnsureSession();
        if (_initFailed || _context == null)
            return;
        try
        {
            var now = DateTime.UtcNow;

            var floor = _scopeVersion?.Invoke() ?? 0;
            if (floor != 0 && _healthFloor != 0 && floor != _healthFloor &&
                (_eventFailure != null || _castLocations?.Failure != null || _eventBuffer.Faulted))
            {
                Service.Log.Information($"[Encounter] Rebuilding faulted input session on floor {_healthFloor} -> {floor}.");
                Reset();
                EnsureSession();
                if (_initFailed || _context == null) return;
                _healthTerritory = territory;
            }
            if (floor != 0) _healthFloor = floor;
            if (_events?.IsAvailable != true)
                throw new InvalidOperationException("Required ActionEffect/ActorControl capture is not enabled.");
            if (_eventFailure != null) throw new InvalidOperationException(_eventFailure);
            _castLocations?.BeginFrame((ushort)Service.ClientState.TerritoryType, now, Service.LocalPlayer != null);
            if (_castLocations?.Failure is { } castFailure) throw new InvalidOperationException(castFailure);
            var frame = MechanicWorldSampler.Capture(_castLocations, now, _context.Displacements, _eventBuffer);
            frame = frame with { Events = _actorObservations.Append(frame, frame.Events) };
            _context.Update(frame);
            _lastObservation = now;
            var identity = (territory, frame.LocalPlayerId, _context.BossId);
            if (frame.Events.Length != 0 || identity != _lastIdentity || _lastActive != _context.Active || now >= _nextPublication ||
                !frame.PendingDisplacements.AsSpan().SequenceEqual(_publishedPendingDisplacements) ||
                !NativeDisplacementObservation.SameMotion(_publishedNativeDisplacement, frame.Displacement))
            {
                _lastIdentity = identity;
                _lastActive = _context.Active;
                _publishedPendingDisplacements = frame.PendingDisplacements;
                _publishedNativeDisplacement = frame.Displacement;
                _nextPublication = now.AddMilliseconds(100);
                _hintsCapturedAt = now;
                _encounterSnapshot = _context.Capture();
                _localHazards = _context.CaptureOrdinary();
                ActiveModuleName = _encounterSnapshot?.Hints?.ModuleName;
                ActiveZoneModuleName = _context.AreaModuleName;
                LastBossForbiddenZoneCount = _encounterSnapshot?.Hazards.Length ?? 0;
                LastForbiddenZoneCount = LastBossForbiddenZoneCount + (_localHazards?.Hazards.Length ?? 0);
                _drawCommands = null;
            }
            if (automationEnabled)
            {
                _execution ??= new(this);
                _execution.Update(_context.Restrictions(_encounterSnapshot?.Hints ?? _localHazards?.Hints), now);
            }
            else if (_execution != null)
            {
                _execution.Update(ExecutionRestrictions.None, now);
                _execution.Dispose();
                _execution = null;
            }
            IsAvailable = true;
            LastError = null;
            _lastHostError = null;
            LastActorCount = frame.Actors.Length;
        }
        catch (Exception ex)
        {
            ClearPublication();
            _execution?.Update(ExecutionRestrictions.None, DateTime.UtcNow);
            _localHazards = null;
            LastForbiddenZoneCount = LastBossForbiddenZoneCount = 0;
            _nextPublication = default;
            LastError = ex.Message;
            IsAvailable = false;
            if (ex.Message != _lastHostError)
            {
                _lastHostError = ex.Message;
                Service.Log.Error(ex, "[Encounter] mechanic host frame update failed");
            }
        }
    }

    public string? ActiveZoneModuleName { get; private set; }
    public int LastForbiddenZoneCount { get; private set; }
    public int LastBossForbiddenZoneCount { get; private set; }

    public int MobForbiddenZoneCount => _localHazards?.Hazards.Length ?? 0;
    public int TotalForbiddenZoneCount => LastForbiddenZoneCount;
    public EncounterPlanningSnapshot? GetLocalHazards() => _localHazards;
    public EncounterPlanningSnapshot? GetEncounterSnapshot() => _encounterSnapshot;

    public EncounterReadiness GetReadiness(ulong actorId, uint oid, DateTime now)
    {
        if (LastError != null) return new(EncounterReadinessKind.Faulted, LastError);
        if (!IsAvailable || _context == null)
            return new(EncounterReadinessKind.Waiting, "Waiting for encounter host initialization.");
        if ((now - _lastObservation).TotalSeconds > .5)
            return new(EncounterReadinessKind.Faulted, "Encounter world observations are stale.", _lastObservation);
        if (_lastIdentity.Player == 0 || actorId == 0)
            return new(EncounterReadinessKind.Waiting, "Waiting for player and encounter observations.", _lastObservation);
        if (!EncounterCatalog.Supports(_lastIdentity.Territory, oid))
            return new(EncounterReadinessKind.Unsupported, $"No encounter for OID 0x{oid:X}.", _lastObservation);
        if (_encounterSnapshot?.EncounterId != actorId || _encounterSnapshot.BossOID != oid)
            return new(EncounterReadinessKind.Waiting, "Waiting for the observed boss encounter.", _lastObservation);
        if ((now - _hintsCapturedAt).TotalSeconds > .5)
            return new(EncounterReadinessKind.Faulted, "Encounter hint publication is stale.", _hintsCapturedAt);
        return new(EncounterReadinessKind.Ready, ActiveModuleName ?? "Encounter ready.", _hintsCapturedAt);
    }

    public EncounterFrame Read(ulong actorId = 0, uint oid = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (actorId == 0 && _encounterSnapshot is { } snapshot)
        {
            actorId = snapshot.EncounterId;
            oid = snapshot.BossOID;
        }
        var readiness = GetReadiness(actorId, oid, DateTime.UtcNow);
        return new(_encounterSnapshot, GetLocalHazards(), readiness,
            MechanicExecutionState.Restrictions, _lastObservation);
    }

    /// <summary>Release a standalone inactive session. Borrowers never call this.</summary>
    public void Reset()
    {
        Detach();
        try { _execution?.Dispose(); }
        finally
        {
            _execution = null;
            DisposeSessionResources();
        }
        _initFailed = false;
        LastError = null;
        _eventFailure = null;
        _healthTerritory = ushort.MaxValue;
        _healthFloor = default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { _navigation?.Dispose(); Reset(); }
        finally { _disposed = true; }
    }

    private void DisposeSessionResources()
    {
        try { _castLocations?.Dispose(); }
        catch (Exception ex) { Service.Log.Warning($"[Encounter] cast capture dispose error: {ex.Message}"); }
        _castLocations = null;
        try { _mapEffects?.Dispose(); }
        catch (Exception ex) { Service.Log.Warning($"[Encounter] map capture dispose error: {ex.Message}"); }
        _mapEffects = null;
        _eventBuffer.Reset();
        _actorObservations.Reset();
        _context = null;
        _lastObservation = default;
        _lastIdentity = default;
        _lastActive = false;
        ClearPublication();
    }

    private void ClearPublication()
    {
        _publishedPendingDisplacements = [];
        _publishedNativeDisplacement = null;
        _localHazards = _encounterSnapshot = null;
        _drawing.Clear();
        _hintsCapturedAt = _nextPublication = default;
        _drawCommands = [];
        LastForbiddenZoneCount = LastBossForbiddenZoneCount = 0;
        ActiveModuleName = ActiveZoneModuleName = null;
        IsAvailable = false;
    }
}
