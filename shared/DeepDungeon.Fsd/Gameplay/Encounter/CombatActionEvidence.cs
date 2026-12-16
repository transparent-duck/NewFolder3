using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using PreEcho;

namespace Gameplay.Dalamud.Encounter;

/// <summary>Bounded native observations for the ordinary floor that owns combat movement.</summary>
internal sealed class CombatActionEvidence : IDisposable
{
    private const int ActionCapacity = 256;
    private const int EffectCapacity = 64;
    private readonly EncounterMechanicHost? _host;
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly Queue<ActionCall> _calls = new(ActionCapacity);
    private readonly Queue<EffectReceipt> _effects = new(EffectCapacity);
    private readonly object _sync = new();
    private DateTime _lastDroppedCall;
    private DateTime _lastDroppedEffect;
    internal readonly record struct TargetAction(DateTime At, uint ActionId, ushort Sequence, ulong TargetId,
        Vector3 Origin, Vector3 Target);
    private TargetAction? _sent;
    private (ulong Id, DateTime At) _lastDamage;

    // Non-consuming: a hit on B must never take the pending sight reply for A.
    internal (ulong Id, DateTime At) LastDirectDamage
    {
        get { lock (_sync) return _lastDamage; }
    }
    private volatile bool _hasReply;
    private (TargetAction Action, bool SightRejected) _reply;

    internal CombatActionEvidence(EncounterMechanicHost? host)
    {
        _host = host;
        _host?.AttachCombatActionEvidence(this);
    }

    internal readonly record struct ActionCall(
        DateTime At, bool GroundTargeted, ActionType Type, uint ActionId, ulong TargetId,
        ulong? HardTargetId, ActionManager.UseActionMode? Mode, bool BlockedByMechanic,
        bool ClientResult, ushort? NewSequence, uint? QueuedActionId, ulong? QueuedTargetId);

    internal readonly record struct EffectReceipt(
        DateTime At, uint CasterEntityId, byte ActionType, uint ActionId, ulong MainTargetId,
        uint SourceSequence, uint GlobalSequence, EffectRecipient[] Targets);

    internal void Observe(in ActionCall call)
    {
        lock (_sync)
        {
            if (_calls.Count == ActionCapacity)
                _lastDroppedCall = _calls.Dequeue().At;
            _calls.Enqueue(call);
            // UseAction and UseActionLocation can report the same sequence.
            // A queued action has no new sequence until it actually goes out.
            if (call is { Type: ActionType.Action, NewSequence: { } sequence, BlockedByMechanic: false }
                && call.TargetId == call.HardTargetId && Service.Framework.IsInFrameworkUpdateThread
                && Service.TargetManager.Target is { } target && target.GameObjectId == call.TargetId
                && Service.LocalPlayer is { } player && target.GameObjectId != player.GameObjectId
                && _sent?.Sequence != sequence)
                _sent = new(call.At, call.ActionId, sequence, call.TargetId, player.Position, target.Position);
        }
    }

    internal void Observe(in EffectReceipt effect)
    {
        lock (_sync)
        {
            if (_effects.Count == EffectCapacity)
                _lastDroppedEffect = _effects.Dequeue().At;
            _effects.Enqueue(effect);
            if (DamagesMainTarget(effect.MainTargetId, effect.Targets))
                _lastDamage = (effect.MainTargetId, effect.At);
            if (_sent is not { } sent || effect.SourceSequence != sent.Sequence) return;
            foreach (var target in effect.Targets)
            {
                if (target.Id != sent.TargetId) continue;
                _reply = (sent, false);
                _hasReply = true;
                _sent = null;
                break;
            }
        }
    }

    internal static bool DamagesMainTarget(ulong mainTarget, EffectRecipient[] targets)
    {
        foreach (var recipient in targets)
        {
            if (recipient.Id != mainTarget) continue;
            foreach (var raw in recipient.RawEffects)
            {
                // Damage, blocked damage, parried damage. The high byte
                // extends the 16-bit value when the large-value flag is set.
                if ((byte)raw is not (3 or 5 or 6)) continue;
                if ((ushort)(raw >> 48) != 0 || ((raw >> 40) & 0x40) != 0 && (byte)(raw >> 32) != 0)
                    return true;
            }
        }
        return false;
    }

    internal void ObserveSightRejection(uint actionId, uint sequence)
    {
        lock (_sync)
        {
            if (_sent is not { } sent || sent.Sequence != sequence || sent.ActionId != actionId) return;
            if (_lastDamage.Id == sent.TargetId && _lastDamage.At <= sent.At) _lastDamage = default;
            _reply = (sent, true);
            _hasReply = true;
            _sent = null;
        }
    }

    internal (TargetAction Action, bool SightRejected)? TakeReply(ulong targetId)
    {
        if (!_hasReply) return null;
        lock (_sync)
        {
            _hasReply = false;
            return _reply.Action.TargetId == targetId ? _reply : null;
        }
    }

    internal object Snapshot(DateTime since)
    {
        ActionCall[] calls;
        EffectReceipt[] effects;
        bool callsTruncated, effectsTruncated;
        lock (_sync)
        {
            calls = _calls.Where(call => call.At >= since).ToArray();
            effects = _effects.Where(effect => effect.At >= since).ToArray();
            callsTruncated = _lastDroppedCall >= since;
            effectsTruncated = _lastDroppedEffect >= since;
        }
        return new
        {
            since,
            captureStartedAt = _startedAt,
            actionHookAvailable = _host?.CapturesActionCalls == true,
            effectHookAvailable = _host?.CapturesActionEffects == true,
            callsTruncated,
            effectsTruncated,
            calls,
            effects,
            lastActionCheckAtStall = CheckLastTargetedAction(calls),
        };
    }

    private static unsafe object? CheckLastTargetedAction(ActionCall[] calls)
    {
        var manager = ActionManager.Instance();
        if (manager == null || Service.LocalPlayer is not { Address: not 0 } player)
            return null;

        for (int i = calls.Length - 1; i >= 0; i--)
        {
            var call = calls[i];
            if (call.Type != ActionType.Action || call.GroundTargeted || call.ActionId == 0 ||
                call.TargetId is 0 or 0xE000_0000 ||
                Service.GameObjects.SearchById(call.TargetId) is not { Address: not 0 } target)
                continue;

            try
            {
                uint adjustedActionId = manager->GetAdjustedActionId(call.ActionId);
                if (adjustedActionId == 0)
                    return null;
                return new
                {
                    call.At,
                    call.ActionId,
                    adjustedActionId,
                    call.TargetId,
                    actionStatus = manager->GetActionStatus(call.Type, adjustedActionId, call.TargetId),
                    rangeOrSightStatus = ActionManager.GetActionInRangeOrLoS(adjustedActionId,
                        (GameObject*)player.Address, (GameObject*)target.Address),
                };
            }
            catch (Exception ex)
            {
                return new { call.At, call.ActionId, call.TargetId, error = ex.Message };
            }
        }
        return null;
    }

    public void Dispose() => _host?.DetachCombatActionEvidence(this);
}
