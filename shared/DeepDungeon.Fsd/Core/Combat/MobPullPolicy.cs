namespace DeepDungeon.Fsd.Core;

/// <summary>Orthos auto-attacks and the Ahriman's repeating Stone have the same pull constraint.</summary>
public readonly record struct OrthosPullPolicy(bool Enabled, bool Restricted, bool PotionsBanned)
{
    // A full-health drone took up to 46 s on F91. Leave time for a slow pull on a detrimental floor.
    public const float MinimumSteelSeconds = 60;

    public static OrthosPullPolicy Observe(byte status, byte ban, byte danger, float steelSeconds, bool uneiPresent)
    {
        // F96: even with Unei, seven drone shots dealt 61,831 damage without potions.
        if (ban == DeepDungeonFloorItemUsePolicy.PomanderUseProhibitedBanId) return new(true, true, true);
        bool adverse = DeepDungeonFloorEffectPolicy.IsHarmfulStatus(status) || danger == 1 ||
            ban == ProgressionItemPolicy.NoNaturalRecoveryBanId;
        bool protectedPull = uneiPresent || steelSeconds >= MinimumSteelSeconds;
        return new(true, adverse && !protectedPull, false);
    }

    // 冥鬼之眼、深淵、普通無人機。採掘無人機 12231 另計。
    public bool IsHeavy(uint nameId) => Enabled && IsHeavyEnemy(nameId);
    public static bool IsHeavyEnemy(uint nameId) => nameId is 12216 or 12222 or 12223;
    public bool Blocks(uint nameId) => Restricted && IsHeavy(nameId);

    // Prefer a lighter pull in our room or an adjacent room. Keep the existing travel order beyond that.
    public static int CompareRooms(int hops, bool heavy, int otherHops, bool otherHeavy) =>
        heavy != otherHeavy && hops <= 1 && otherHops <= 1
            ? heavy.CompareTo(otherHeavy)
            : hops.CompareTo(otherHops);
}

/// <summary>Deep-progression pull exclusions, keyed by language-independent BNpcName row IDs.</summary>
public static class MobPullPolicy
{
    public static bool CanInitiate(FarmingMode? mode, uint dungeonId, int floor, uint nameId)
    {
        // EO guide, red names (row 34's screenshot identifies Orthos Specter).
        if (dungeonId == 3 && nameId is 12324 or 12322 or 12323 or 12183 or 12185 or 12221 or 12232)
            return false;
        // Acheron's Quake (32470) and Rockfin's Aqua Spear (32500) can require cover.
        if (dungeonId == 3 && nameId is 12166 or 12182)
            return false;
        // Orthos Durga can outdamage potion recovery through auto-attacks alone.
        if (dungeonId == 3 && nameId == 12235)
            return false;
        if (mode != FarmingMode.DeepProgression) return true;
        return dungeonId switch
        {
            1 => !IsPotdHighRisk(floor, nameId),
            2 => nameId != 7584, // Heavenly centaur.
            4 => !IsPtHighRisk(floor, nameId),
            _ => true
        };
    }

    private static bool IsPotdHighRisk(int floor, uint nameId) =>
        nameId == 5464 || // Flood dragon.
        floor is >= 41 and <= 50 && nameId == 5026 || // Nightmare gnat.
        floor is >= 71 and <= 80 && nameId == 5331 || // Palace anzu.
        floor is >= 81 and <= 90 && nameId == 5338 || // Palace worm.
        floor is >= 111 and <= 115 && nameId == 5375 || // Palace slime.
        floor is >= 141 and <= 145 && nameId == 5412 || // Deep palace horsefly.
        floor >= 176 && nameId == 5459 || // Deep palace anzu.
        floor >= 181 && nameId == 5469; // Deep palace vamoth.

    private static bool IsPtHighRisk(int floor, uint nameId) =>
        floor is >= 61 and <= 69 && nameId == 14179 || // PT66: lethal needle cast.
        floor is >= 71 and <= 79 && nameId == 14194; // Rockeater poison.
}
