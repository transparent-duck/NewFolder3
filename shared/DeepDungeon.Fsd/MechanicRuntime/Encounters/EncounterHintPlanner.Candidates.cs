using System;
using System.Diagnostics;

namespace MasterPlayer.MechanicRuntime;

public sealed partial class EncounterHintPlanner
{
    private IntervalSearchBudget? _intervalBudget;
    private int _totalExpanded;
    private long _planStarted;
    private bool _planBudgetReached;
    public int CandidateCount { get; private set; }

    private void BeginCandidateBudget(IntervalSearchBudget? budget)
    {
        _intervalBudget = budget;
        _planStarted = Stopwatch.GetTimestamp();
        _planBudgetReached = false;
        _totalExpanded = 0; CandidateCount = 0;
        // Hints may contain frame-scoped delegates. Reuse their sampled fields
        // within this plan only; never cache world-dependent geometry across frames.
        _shapeDistances.Clear();
        _usedFields = 0;
        _walkPrepared = false;
    }

    private bool ConsumeExpansion()
    {
        ++_totalExpanded;
        return !CandidateBudgetExpired();
    }

    private bool CandidateBudgetExpired()
    {
        if (_intervalBudget is { } budget)
            _planBudgetReached |= _totalExpanded >= budget.MaxExpansions ||
                Stopwatch.GetElapsedTime(_planStarted) >= budget.MaxDuration;
        return _planBudgetReached;
    }

}
