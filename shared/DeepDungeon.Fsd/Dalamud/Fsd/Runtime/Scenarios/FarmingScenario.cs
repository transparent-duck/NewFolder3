using Dalamud.Plugin.Services;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Entry;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Scenarios;

/// <summary>One entry/exit attempt. Session owns continuation, prepared source and climb progress.</summary>
internal sealed class FarmingScenario(FarmingSession session) : IScenario
{
    private readonly DungeonData _dungeon = DungeonCatalog.TryGetByDungeonId(session.Plan.DungeonId, out var d)
        ? d
        : DungeonCatalog.PilgrimsTraverse;
    private RunContext? _context;
    private DungeonEntryController? _entry;
    private DungeonEntryController? _verification;
    private DungeonExitController? _exit;
    private GenericDeleteSaveFlow? _delete;
    private bool _creatingSave, _entered, _restDone, _complete, _recoverFailure, _aborted;
    private int _entryFloor;
    private FarmingSessionDecision? _exitDecision;
    internal bool CanStopAfterSet => _entered && !_complete && _exitDecision == null && session.Plan.Mode == FarmingMode.DeepProgression &&
        session.Plan.SaveUse != SaveUse.Attached && _context is { DutyFailureObserved: false, AttemptAborted: false };
    internal bool StopAfterSet { get; set; } = session.Plan.SaveUse == SaveUse.Attached;
    internal int SetEnd => _entryFloor + 9;

    public string Name => $"{DungeonShortLabel(session.Plan.DungeonId)} {session.Plan.DisplayName} ({SourceLabel})";
    private string SourceLabel => session.Plan.SaveUse switch
    {
        SaveUse.Prepared => session.Source.Description,
        SaveUse.Existing when !_entered => $"存檔 {session.SourceSlot + 1}",
        _ => $"{(_entered ? _entryFloor : session.NextFloor)} 層"
    };
    public bool IsComplete => _complete;
    public bool ShouldLoop => !StopAfterSet && (_recoverFailure || !_aborted);
    public bool CountsAsCycle { get; private set; }
    public bool RecoversDutyFailure => _recoverFailure;
    public bool RequiresDutyCompletionEvent => !session.Plan.ReusesSave && !_recoverFailure && !_aborted;

    public void Initialize(RunContext context)
    {
        _context = context;
        context.ResetAttemptState();
        context.FarmingPlan = session.Plan;
        var plan = session.Plan;
        context.RunOptions.Set(new RunOptions
        {
            OpenGold = session.OpenGold,
            OpenSilver = session.OpenSilver,
            OpenBronze = session.OpenBronze,
            BandedEnabled = session.BandedEnabled,
            HarvestChestsRequired = plan.Mode == FarmingMode.Aetherpool,
            DiscoveryOnly = plan.Mode == FarmingMode.HoardDiscovery,
            LeaveMode = LeaveMode.AfterFinishDungeon,
            RequireValidatedAbandonPrompt = true
        });
        // Entry/attachment is selected from fresh observations in Update.
        // Until then no floor controller may act on this attempt.
        context.EntryReadyForDuty = false;
    }

    public void Update(IFramework framework)
    {
        var ctx = _context;
        if (ctx == null || _complete) return;
        if (ctx.StatusIsError) { _complete = true; return; }
        if (!_entered && !TryEnterDuty(ctx)) return;
        if (ctx.Duty.StateReadFailed || ctx.Duty.IsTransitioning || DutyState.IsClientTransitioning) return;
        ObserveDutyCompletion(ctx);
        if (ctx.Duty.IsInDuty)
        {
            if (ctx.AttemptAborted)
            {
                _aborted = true;
                if (ctx.TryHoldFailedAttempt(ctx.AttemptAbortReason)) return;
                RequestLeave();
                return;
            }
            if (ctx.DutyFailureObserved)
            {
                if (ctx.TryHoldFailedAttempt("攻略失敗")) return;
                RequestLeave();
                return;
            }
            if (session.Plan.ReusesSave && (ctx.Duty.IsBossFloor || ctx.Duty.Floor >= 30 || ctx.HarvestComplete))
            {
                if (!ctx.HarvestComplete)
                {
                    _aborted = true;
                    ctx.AttemptAborted = true;
                    ctx.AttemptAbortReason = "已到存檔保護邊界；停止速刷，不計完成輪數。";
                }
                else ctx.HarvestComplete = true;
                RequestLeave();
            }
            return;
        }

        if (ctx.TerminalRewardsRequired && ctx.DutyCompletionObserved && !ctx.DutyFailureObserved)
        {
            ctx.StatusLine = ctx.TerminalRoomObserved
                ? "最終獎勵房尚未完成驗收；FSD 已停止，請檢查終局獎勵紀錄。"
                : "尚未觀測到最終獎勵房；FSD 已停止並保留現場，請檢查終局物件與獎勵。";
            ctx.StatusIsError = true;
            _complete = true;
            return;
        }
        _exit ??= new(returnToEntrance: true, entranceNpcBaseId: _dungeon.NpcDataId);
        if (!_restDone)
        {
            if (!_exit.IsPrepared) _exit.Prepare(ctx);
            if (_exit.Update() != ExitOutcome.Completed) return;
            _restDone = true;
        }
        _aborted |= ctx.AttemptAborted;
        var result = new FarmingAttemptResult(
            _entryFloor, ctx.DutyCompletionObserved, ctx.DutyFailureObserved, ctx.HarvestComplete, _aborted);
        if (StopAfterSet)
        {
            _aborted = true;
            _complete = true;
            ctx.StatusIsError = !result.DutyCompleted || result.Aborted || result.DutyFailed;
            ctx.StatusLine = ctx.StatusIsError ? "本組未正常通關，已停止，不清理存檔。"
                : $"已完成第 {SetEnd} 層並出本，已停止，不清理存檔。";
            return;
        }
        var decision = _exitDecision ??= FarmingSessionPolicy.Decide(session.Plan, result);
        if (session.Plan.ReusesSave && (!result.DutyFailed || decision.RecoverFailure))
        {
            _verification ??= new(_dungeon, session.Source.ExpectedFloor ?? 0, prepared: session.Source, verifyOnly: true);
            if (!_verification.IsPrepared) _verification.Prepare(ctx);
            var verification = _verification.Update();
            if (verification.Outcome == EntryOutcome.Pending) return;
            if (verification.Outcome != EntryOutcome.SourceVerified)
            {
                ctx.StatusLine = verification.Reason;
                ctx.StatusIsError = true;
                _complete = true;
                return;
            }
        }
        if (decision.DeleteOwnedSave)
        {
            if (session.Plan.SaveUse != SaveUse.Create || session.SourceSlot < 0)
            {
                ctx.StatusLine = "無法識別本任務建立的存檔；停止清理。";
                ctx.StatusIsError = true;
                _complete = true;
                return;
            }
            if (_delete == null)
            {
                _delete = new GenericDeleteSaveFlow(_dungeon,
                    session.SourceSlot, slots => ValidateOwnedSave(slots));
                _delete.Prepare(ctx);
            }
            if (!_delete.Update(framework)) return;
            if (ctx.StatusIsError) { _complete = true; return; }
            session.ConfirmOwnedSaveDeleted();
        }
        CountsAsCycle = decision.CountCycle;
        _recoverFailure = decision.RecoverFailure;
        session.CompleteAttempt(decision, ctx.HoardDiscoveries);
        if (decision.Error.Length > 0)
        {
            ctx.StatusLine = ctx.AttemptAbortReason + decision.Error + " FSD 已停止。";
            ctx.StatusIsError = true;
        }
        else
            ctx.StatusLine = decision.RecoverFailure && session.Plan.ReusesSave ? $"攻略失敗 {session.Failures} 次；已驗證原準備存檔，準備重入。"
                : decision.RecoverFailure ? $"攻略失敗 {session.Failures} 次；從第 {session.NextFloor} 層重開。"
                : decision.CountCycle ? "本輪完成；存檔收尾已驗證。"
                : $"本組通關；將接續 {session.NextFloor} 層。";
        Service.Log.Info($"[Farming] mode={session.Plan.Mode}, entry={_entryFloor}, clear={ctx.DutyCompletionObserved}, failure={ctx.DutyFailureObserved}, harvest={ctx.HarvestComplete}, discoveries={ctx.HoardDiscoveries}, aborted={_aborted}, reason={ctx.AttemptAbortReason}, cycle={CountsAsCycle}, next={session.NextFloor}, deleteOwned={decision.DeleteOwnedSave}, source={session.Source.Description}");
        _complete = true;
    }

    private bool TryEnterDuty(RunContext ctx)
    {
        // An entry controller owns its selected source and UI confirmation.
        // Do not bypass it by attaching when its own entry arrives in-game.
        if (_entry == null)
        {
            var facts = new FarmingEntryFacts(
                !ctx.Duty.StateReadFailed && !ctx.Duty.IsTransitioning && !DutyState.IsClientTransitioning,
                ctx.Duty.IsInDuty, ctx.Duty.DungeonId, ctx.Duty.Floor);
            if (facts.Ready && facts.InDuty != (session.Plan.SaveUse == SaveUse.Attached))
            {
                ctx.StatusLine = "副本狀態已變更，停止以免接管或建立錯誤的存檔。";
                ctx.StatusIsError = true;
                return false;
            }
            var decision = FarmingEntryPolicy.Decide(facts, _dungeon.DutyDungeonId, session.NextFloor);
            ctx.StatusLine = decision.Reason;
            if (decision.Action == FarmingEntryAction.Wait) return false;
            ctx.RecordDiagnostic?.Invoke("farming-entry-observed", new
            {
                action = decision.Action.ToString(), facts, expectedDungeon = _dungeon.DutyDungeonId,
                entryFloor = session.NextFloor, sourceSlot = session.SourceSlot
            });
            if (decision.Action == FarmingEntryAction.Conflict)
            {
                ctx.StatusIsError = true;
                return false;
            }
            if (decision.Action == FarmingEntryAction.Attach)
            {
                BeginDuty(ctx, session.NextFloor);
                ctx.StatusLine = $"本內接管第 {ctx.Duty.Floor} 層，出本後停止。";
                Service.Log.Info($"[Farming] Attached at floor {ctx.Duty.Floor}, no save operations.");
                return true;
            }
            if (session.Plan.SaveUse != SaveUse.Create || session.SourceSlot >= 0)
            {
                var source = session.PrepareSource();
                _entry = new(_dungeon, source.ExpectedFloor ?? 0, prepared: source);
            }
            else
            {
                _creatingSave = true;
                _entry = new(_dungeon, session.NextFloor, preferredSlot: 0);
            }
            _entry.Prepare(ctx);
        }
        var entry = _entry.Update();
        if (entry.Outcome != EntryOutcome.Entered) return false;
        if (ctx.Duty.DungeonId != _dungeon.DutyDungeonId || ctx.Duty.Floor != entry.Floor)
        {
            ctx.StatusLine = "入場地宮／樓層與來源不符；請手動退本並檢查存檔。";
            ctx.StatusIsError = true;
            return false;
        }
        if (_creatingSave && !session.BindCreatedSave(entry.Slot))
        {
            ctx.StatusLine = "入場來源未由本任務建立；停止自動化，請手動退本。";
            ctx.StatusIsError = true;
            return false;
        }
        BeginDuty(ctx, entry.Floor);
        return true;
    }

    private void BeginDuty(RunContext ctx, int entryFloor)
    {
        _entryFloor = entryFloor;
        _entered = true;
        // The final set includes the reward room even on the first visit,
        // before its altar or coffer has been observed. A boss completion
        // signal alone cannot authorize leaving this set.
        ctx.TerminalRewardsRequired = entryFloor + 9 == session.Plan.MaxFloor;
        ctx.EntryReadyForDuty = true;
    }

    private void ObserveDutyCompletion(RunContext ctx)
    {
        // This result can predate FSD attachment. Use the same current evidence
        // for normal entry and attachment, then retain it through exit/cleanup.
        if (ctx.DutyCompletionObserved || ctx.DutyFailureObserved || !ctx.Duty.IsInDuty ||
            ctx.Duty.DungeonId != _dungeon.DutyDungeonId || ctx.Duty.Floor < _entryFloor ||
            ctx.Duty.Floor >= _entryFloor + 10 || !ctx.Duty.IsBossFloor || !ctx.Duty.PassageOpen ||
            Service.DutyState.IsDutyStarted ||
            Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] ||
            Service.LocalPlayer is not { IsDead: false }) return;
        ctx.MarkDutyCompleted();
        ctx.RecordDiagnostic?.Invoke("observed-completed-duty", new
        {
            floor = ctx.Duty.Floor, passageOpen = ctx.Duty.PassageOpen, sourceSlot = session.SourceSlot
        });
    }

    internal FarmingSession Session => session;
    private static string DungeonShortLabel(uint dungeonId) => dungeonId switch
    {
        1 => "死宮",
        2 => "天宮",
        3 => "EO",
        _ => "PT"
    };
    private string? ValidateOwnedSave(IReadOnlyList<SaveSlotSnapshot> slots) =>
        OwnedSavePolicy.ValidateForDeletion(slots, session.SourceSlot, _entryFloor, session.Source.Pinned);
    private void RequestLeave() => _context?.RunOptions.Update(o => o.LeaveMode = LeaveMode.Immediate);
    public void Dispose()
    {
        _entry?.Dispose();
        _verification?.Dispose();
        _exit?.Dispose();
        _context = null;
    }
}
