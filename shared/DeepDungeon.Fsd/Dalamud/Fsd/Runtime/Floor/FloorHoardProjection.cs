using DeepDungeon.Fsd.Core;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Floor;

internal enum HoardFact { Unknown, Disabled, ConfirmedAbsent, Acquired, Revealed, Located, ConfirmedPresent }
internal enum HoardSearchStatus { Waiting, Done, Active, Blocked, Exhausted }

internal readonly record struct FloorHoardProjection(HoardFact Fact, HoardSearchStatus SearchStatus)
{
    internal static HoardFact ReadFact(FloorKnowledge floor, bool enabled, FloorsetHoardOpportunity opportunity)
    {
        if (!enabled) return HoardFact.Disabled;
        if (floor.HoardAcquired) return HoardFact.Acquired;
        if (floor.HoardRevealed) return HoardFact.Revealed;
        if (floor.ChatSaysNoHoard || floor.InheritedNoHoardInferred ||
            opportunity is FloorsetHoardOpportunity.Maxed or FloorsetHoardOpportunity.ExcludedByDistribution)
            return HoardFact.ConfirmedAbsent;
        if (floor.ExactHoardPosition.HasValue) return HoardFact.Located;
        return floor.ChatSaysHoard ? HoardFact.ConfirmedPresent : HoardFact.Unknown;
    }

    internal static FloorHoardProjection Resolve(HoardFact fact, bool discovery, bool targetable,
        bool unreachable, bool hasWork, bool pendingIntuition, bool coverageGap, bool exhausted)
    {
        if (fact is HoardFact.Disabled or HoardFact.Acquired or HoardFact.ConfirmedAbsent)
            return new(fact, HoardSearchStatus.Done);
        if (fact == HoardFact.Revealed)
            return new(fact, discovery ? HoardSearchStatus.Done : unreachable ? HoardSearchStatus.Blocked :
                targetable ? HoardSearchStatus.Active : HoardSearchStatus.Waiting);
        if (fact is HoardFact.Located or HoardFact.ConfirmedPresent)
            return new(fact, hasWork ? HoardSearchStatus.Active : HoardSearchStatus.Blocked);
        return new(HoardFact.Unknown, pendingIntuition ? HoardSearchStatus.Waiting :
            hasWork ? HoardSearchStatus.Active : coverageGap ? HoardSearchStatus.Blocked :
            exhausted ? HoardSearchStatus.Exhausted : HoardSearchStatus.Waiting);
    }
}
