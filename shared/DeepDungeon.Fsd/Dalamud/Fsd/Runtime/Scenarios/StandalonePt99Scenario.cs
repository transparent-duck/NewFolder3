using DeepDungeon.Fsd.Runtime;
using global::Dalamud.Plugin.Services;
using MasterPlayer.MechanicRuntime;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Scenarios;

internal sealed class StandalonePt99Scenario : IScenario
{
    internal const string Title = "妖宮單 99";
    private RunContext? _context;

    public string Name => Title;
    public bool IsComplete { get; private set; }
    public bool ShouldLoop => false;
    public bool RequiresDutyCompletionEvent => true;

    public void Initialize(RunContext context)
    {
        _context = context;
        context.ResetAttemptState();
        context.RunOptions.Update(options => options.LeaveMode = LeaveMode.AfterFinishDungeon);
        context.EntryReadyForDuty = true;
    }

    public void Update(IFramework framework)
    {
        if (_context is not { } context) return;
        if (context.DutyCompletionObserved || context.StatusIsError)
        {
            context.EntryReadyForDuty = false;
            IsComplete = true;
        }
        else if (Service.ClientState.TerritoryType != EncounterCatalog.StandalonePt99Territory)
        {
            context.EntryReadyForDuty = false;
            context.StatusLine = "單 99 王戰在收到通關事件前已離開。";
            context.StatusIsError = IsComplete = true;
        }
    }

    public void Dispose() => _context = null;
}
