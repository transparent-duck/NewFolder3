namespace DeepDungeon.Fsd.Core;

/// <summary>Rank only legal, visible enemies. Distance estimates opportunity, never eligibility.</summary>
public readonly record struct FloorAttackPriority(ulong Id, bool Urgent, bool Productive,
    bool Near, bool Preferred, uint Hp, float DistanceSquared)
{
    // A fresh connected action bridges the gap until the next cast. Only
    // damage on the still-selected enemy can renew this short pause.
    public static bool HasOutput(ulong actual, ulong damaged, TimeSpan age) =>
        actual != 0 && actual == damaged && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(4);

    public static FloorAttackPriority Pull(ulong id, ulong? preference, float distanceSquared, float range) =>
        new(id, false, false, distanceSquared <= range * range, id == preference, 0, distanceSquared);

    public bool Precedes(in FloorAttackPriority other)
    {
        if (Urgent != other.Urgent) return Urgent;
        if (Productive != other.Productive) return Productive;
        if (Near != other.Near) return Near;
        if (Preferred != other.Preferred) return Preferred;
        if (Hp != other.Hp && (Urgent || Near)) return Urgent ? Hp < other.Hp : Hp > other.Hp;
        if (DistanceSquared != other.DistanceSquared) return DistanceSquared < other.DistanceSquared;
        return Id < other.Id;
    }
}
