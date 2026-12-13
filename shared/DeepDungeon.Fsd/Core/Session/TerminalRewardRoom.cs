using System.Numerics;

namespace DeepDungeon.Fsd.Core;

public readonly record struct TerminalRewardProfile(uint BaseId, uint ItemId);

/// <summary>The approach is a loading destination, never a substitute for a live reward actor.</summary>
public sealed record TerminalRewardRoom(Vector3 Approach, TerminalRewardProfile Reward, TerminalRewardProfile? Alternate = null)
{
    public static readonly TerminalRewardRoom Potd200 = new(
        new(400.4518f, .4192103f, 199.8325f),
        new(2007544, 16168), new TerminalRewardProfile(2007545, 16169)); // Firecrest, Glass Pumpkin

    // l5c6 LVD_Event_01: six metres south of collision 9694127, on the l5c6_xx_lst66 floor.
    private static readonly TerminalRewardRoom Orthos100 = new(
        new(0, -696, 12), new(2013285, 38942)); // Orthos Tomestone

    public static TerminalRewardRoom? Find(uint dungeonId, int floor) => (dungeonId, floor) switch
    {
        (1, 200) => Potd200,
        (3, 100) => Orthos100,
        _ => null
    };

    public bool TryGetReward(uint baseId, out TerminalRewardProfile profile)
    {
        profile = baseId == Reward.BaseId ? Reward
            : Alternate is { } other && baseId == other.BaseId ? other : default;
        return profile.BaseId != 0;
    }
}
