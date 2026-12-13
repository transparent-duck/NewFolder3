using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

/// <summary>Session-owned receipt identities. Forecasts select an approach;
/// received effects bind native parameters and the actual animation clock.</summary>
public sealed class DisplacementTimingTracker
{
    public bool HasPendingReceipts => _receipts.Count != 0;
    private readonly Dictionary<(ulong Caster, uint Action), KnockbackPrediction> _forecasts = new();
    private readonly List<Receipt> _receipts = new();
    private NativeDisplacementObservation? _native;
    private MechanicTimelineObservation[] _timelines = [];
    private ushort _territory;
    private ulong _player;
    private sealed class Receipt(KnockbackPrediction prediction, uint sequence, DateTime received,
        Vector2 feet, double duration, MechanicTimelineObservation? timeline, DateTime forecastAt, ulong forecastActor)
    {
        public readonly KnockbackPrediction Prediction = prediction;
        public readonly uint Sequence = sequence;
        public readonly DateTime Received = received;
        public readonly Vector2 Feet = feet;
        public readonly double Duration = duration;
        public readonly DateTime ForecastAt = forecastAt;
        public readonly ulong ForecastActor = forecastActor;
        public MechanicTimelineObservation? Timeline = timeline;
        public bool NativeSeen;
    }

    public bool TryGetTimelineAction(ReadOnlySpan<MechanicPendingDisplacement> pending,
        ReadOnlySpan<MechanicFeedEvent> events, ulong player, ulong caster, out uint action, out uint sequence)
    {
        action = sequence = 0;
        foreach (var receipt in _receipts)
        {
            if (receipt.Prediction.Source.ActorID != caster || receipt.NativeSeen || !IsPending(receipt, pending))
                continue;
            // The actor has only one readable animation clock. Two live
            // receipts on the same source cannot both identify that clock.
            if (action != 0) return false;
            action = receipt.Prediction.Source.ActionID;
            sequence = receipt.Sequence;
        }
        foreach (var signal in events)
        {
            if (signal is not MechanicEventActionEffect effect || effect.CasterId != caster || !effect.Displaces(player) ||
                !pending.Contains(new MechanicPendingDisplacement(effect.GlobalSequence, effect.ActionId, caster))) continue;
            if (action == effect.ActionId && sequence == effect.GlobalSequence) continue;
            if (action != 0) return false;
            action = effect.ActionId;
            sequence = effect.GlobalSequence;
        }
        return action != 0;
    }

    private static bool IsPending(Receipt receipt, ReadOnlySpan<MechanicPendingDisplacement> pending)
    {
        var key = new MechanicPendingDisplacement(receipt.Sequence,
            receipt.Prediction.Source.ActionID, receipt.Prediction.Source.ActorID);
        return pending.Contains(key);
    }

    internal void ObserveFrame(EncounterWorldFrame frame, DateTime now)
    {
        if (_territory != frame.Territory || _player != frame.LocalPlayerId)
        { _forecasts.Clear(); _receipts.Clear(); }
        _territory = frame.Territory; _player = frame.LocalPlayerId;
        _native = frame.Displacement; _timelines = frame.ActionTimelines;
        for (var i = _receipts.Count - 1; i >= 0; --i)
        {
            var r = _receipts[i];
            // Native release retires this execution. A stale packet cannot
            // keep a character waiting on a second local completion timer.
            if (r.NativeSeen && _native == null || (now - r.Received).TotalSeconds > 30)
                _receipts.RemoveAt(i);
        }
    }

    internal void ObserveEffect(MechanicEventActionEffect packet, MechanicActorSnapshot caster, Vector2 playerPosition,
        ulong forecastActor)
    {
        // A tether can identify the origin before the actual effect caster
        // is known. The receipt and animation clock always use the packet.
        if (packet.ActionType != 1 || !_forecasts.TryGetValue((forecastActor, packet.ActionId), out var forecast)) return;
        if (packet.ReceivedAt == default) return;
        foreach (var target in packet.Targets)
        {
            if (target.Id != _player) continue;
            foreach (var raw in target.RawEffects)
            {
                uint rowId = (ushort)(raw >> 48);
                float distance, speed, minimum = forecast.Source.MinDistance;
                var feet = packet.LocalPosition ?? playerPosition;
                bool pull = (byte)raw is 32 or 33;
                if (pull)
                {
                    var row = MechanicRuntimeEnvironment.GameData.GetExcelSheet<Lumina.Excel.Sheets.Attract>()?.GetRowOrDefault(rowId)
                        ?? throw new System.IO.InvalidDataException($"Missing Attract row {rowId} for action {packet.ActionId}.");
                    if (row is not { Speed: > 0 } data || forecast.Source.Kind != DisplacementKind.TowardsOrigin) continue;
                    distance = data.MaxDistance;
                    speed = data.Speed;
                    minimum = data.MinRemainingDistance + (data.UseDistanceBetweenHitboxes ? forecast.HitboxRadius + caster.HitboxRadius : 0);
                }
                else if ((byte)raw == 31)
                {
                    var row = MechanicRuntimeEnvironment.GameData.GetExcelSheet<Lumina.Excel.Sheets.Knockback>()?.GetRowOrDefault(rowId)
                        ?? throw new System.IO.InvalidDataException($"Missing Knockback row {rowId} for action {packet.ActionId}.");
                    if (row is not { Speed: > 0 } data) continue;
                    distance = data.Distance + (byte)(raw >> 8);
                    speed = data.Speed;
                }
                else continue;
                var received = packet.ReceivedAt;
                var source = forecast.Source;
                if (forecast.OriginFollowsCaster) source = source with { Origin = EncounterChaseSequence.Position(caster) };
                var travelled = pull ? Math.Clamp((new WPos(feet.X, feet.Y) - source.Origin).Length() - minimum, 0, distance) : distance;
                var timelineKey = caster.OID != 0 ? KnockbackMotionData.GetTimelineKey(packet.ActionId, caster.OID) : forecast.Timing.TimelineKey;
                var confirmed = forecast with
                {
                    Source = new(source.Origin, distance, received, source.Shape, source.Direction,
                        source.Kind, minimum, source.SafeWalls, packet.CasterId,
                        source.IgnoreImmunes, packet.ActionId, true),
                    PullSpeed = pull ? speed : 0,
                    Timing = new(KnockbackMotionData.ApplicationDelay(timelineKey) ?? double.PositiveInfinity,
                        (double)travelled / speed, packet.ActionId, rowId, TimelineKey: timelineKey)
                };
                if (_receipts.Any(r => r.Sequence == packet.GlobalSequence && r.Prediction.Source.ActorID == packet.CasterId)) continue;
                if (_receipts.Count == 32) _receipts.RemoveAt(0);
                _receipts.Add(new(confirmed, packet.GlobalSequence, received,
                    feet, confirmed.Timing.Duration,
                    packet.Timeline, forecast.Source.Activation, forecastActor));
            }
        }
    }

    internal (KnockbackPrediction[] Forecasts, NativeDisplacementObservation? Current) Capture(
        EncounterPlanningSnapshot snapshot, ReadOnlySpan<MechanicPendingDisplacement> pending)
    {
        var forecasts = snapshot.Knockbacks;
        var now = snapshot.CapturedAt;
        foreach (ref readonly var forecast in forecasts.AsSpan())
            if (forecast.Source.ActionID != 0)
                _forecasts[(forecast.Source.ActorID, forecast.Source.ActionID)] = forecast;
        // The dictionary is limited to the encounter's actors and action IDs.
        // Remove old identities incrementally at receipt retirement/capture.
        if (_forecasts.Count > 128)
            foreach (var key in _forecasts.Where(p => (now - p.Value.Source.Activation).TotalSeconds > 30).Select(p => p.Key).ToArray())
                _forecasts.Remove(key);

        if (_receipts.Count == 0) return (forecasts, _native);
        NativeDisplacementObservation? current = _native;
        foreach (var receipt in _receipts)
        {
            foreach (ref readonly var clock in _timelines.AsSpan())
                if (clock.CasterId == receipt.Prediction.Source.ActorID && clock.GlobalSequence == receipt.Sequence
                    && clock.ActionId == receipt.Prediction.Source.ActionID)
                    receipt.Timeline = clock;
            if (_native is { } native && _receipts.Count == 1)
            {
                receipt.NativeSeen = true;
                current = native with { ActionId = receipt.Prediction.Source.ActionID,
                    GlobalSequence = receipt.Sequence, ReceivedAt = receipt.Received };
                continue;
            }
            if (_native != null || receipt.NativeSeen || !receipt.Prediction.Timing.Available
                || !IsPending(receipt, pending)) continue;
            if (receipt.Timeline is not { } timeline) continue;
            if (!float.IsFinite(timeline.Speed) || timeline.Speed <= 0) continue;
            var remainingTicks = receipt.Prediction.Timing.ApplicationDelay * 30 - timeline.Timestamp;
            // The marker already fired: only the native movement record
            // can identify the resulting active motion, not another timer.
            if (remainingTicks <= 0) continue;
            var begins = timeline.ObservedAt.AddSeconds(remainingTicks / (30 * timeline.Speed));
            if (begins <= now || current is { } earlier && earlier.MovementStart <= begins) continue;
            var to = EncounterDisplacement.Project(snapshot, receipt.Prediction, receipt.Feet, default);
            current = new(to, now, begins, receipt.Duration, 0, receipt.Prediction.PullSpeed > 0 ? Vector2.Distance(receipt.Feet, to) : receipt.Prediction.Source.Distance,
                false, receipt.Prediction.Source.ActionID, receipt.Sequence, receipt.Received);
        }
        // A received event supersedes only the matched origin/action forecast.
        // It does not shift unrelated future server events.
        var remaining = new List<KnockbackPrediction>(forecasts.Length);
        foreach (var forecast in forecasts)
            if (!_receipts.Any(r => r.ForecastActor == forecast.Source.ActorID
                && r.Prediction.Source.ActionID == forecast.Source.ActionID
                && forecast.Source.Activation == r.ForecastAt))
                remaining.Add(forecast);
        return (remaining.ToArray(), current);
    }
}
