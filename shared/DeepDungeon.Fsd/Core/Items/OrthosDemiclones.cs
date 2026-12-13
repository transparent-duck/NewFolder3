namespace DeepDungeon.Fsd.Core;

/// <summary>One companion lasts for the floor. Keep a healer for dangerous
/// floors and reserve damage dealers for the remaining bosses.</summary>
public readonly record struct OrthosDemiclones(int Unei, int Doga, int OnionKnight)
{
    // DeepDungeon[3] uses the same type IDs as DeepDungeonDemiclone.
    public const byte Healer = 1, Caster = 2, Knight = 3;
    public const uint UneiNameId = 12321;
    private int Count => Unei + Doga + OnionKnight;
    private byte Strongest => OnionKnight > 0 ? Knight : Doga > 0 ? Caster : Unei > 0 ? Healer : (byte)0;

    public static OrthosDemiclones Read(ReadOnlySpan<byte> slots)
    {
        int healer = 0, caster = 0, knight = 0;
        foreach (byte slot in slots)
            switch (slot)
            {
                case Healer: ++healer; break;
                case Caster: ++caster; break;
                case Knight: ++knight; break;
            }
        return new(healer, caster, knight);
    }

    public static bool NeedsHealing(byte status, byte danger) => status == 2 || danger == 1;

    // A full silver chest reveals the replacement before we spend a slot.
    // Prefer an upgrade. Equal trades are useful only with fights remaining,
    // and never put the last knight at risk if the chest can't be reopened.
    public byte ForSilverChest(uint reward, bool needsCombat, bool survival)
    {
        if (reward is < Healer or > Knight) return 0;
        if (needsCombat && survival && Unei > 0) return Healer;
        if (reward == Knight && Doga > 0 && needsCombat) return Caster;
        // A known replacement can fund a summon. Do not rely on a future
        // silver chest to replenish the only healer.
        if (reward > Healer && Unei > 1) return Healer;
        if (reward == Knight && Doga > 0) return Caster;
        if (!needsCombat) return 0;
        return reward switch
        {
            Healer when Unei > 0 => Healer,
            Caster when Doga > 0 => Caster,
            Knight when OnionKnight > 1 => Knight,
            _ => 0
        };
    }

    private OrthosDemiclones ReserveBest() => Strongest switch
    {
        Knight => this with { OnionKnight = OnionKnight - 1 },
        Caster => this with { Doga = Doga - 1 },
        Healer => this with { Unei = Unei - 1 },
        _ => this
    };

    public byte ForBoss(int floor)
    {
        if (floor == 99) return Strongest;
        if (floor < 60 || floor > 90 || floor % 10 != 0) return 0;
        // Without an onion knight the last Doga belongs to F99. Also save a damage dealer for F90.
        return AfterBossReserves(floor < 90).WithHealerReserved().Strongest;
    }

    private OrthosDemiclones AfterBossReserves(bool reserve90) =>
        reserve90 ? ReserveBest().ReserveBest() : ReserveBest();

    public byte ForMobs(in ProgressionItemSnapshot floor, bool survival, bool inCombat)
    {
        if (floor.Stage == ProgressionItemStage.Earlier) return 0;
        if (floor.ProtectionRequested)
        {
            if (floor.OrthosPull.PotionsBanned) return inCombat && Unei > 0 ? Healer : (byte)0;
            return Unei > 0 && (survival || Unei > 1) ? Healer : (byte)0;
        }
        // Don't occupy the floor's only summon slot while we can still avoid the dangerous pull.
        if (floor.OrthosPull.Restricted && Unei > 0 && (survival || floor.OrthosPull.PotionsBanned))
            return 0;
        var surplus = AfterBossReserves(floor.Stage == ProgressionItemStage.Penultimate);
        if (floor.Stage != ProgressionItemStage.Final || floor.RemainingMobFloors > 1)
            surplus = surplus.WithHealerReserved();
        if (floor.Pressure == ProgressionFloorPressure.None && surplus.Count < floor.RemainingMobFloors)
            return 0;
        return surplus.Strongest;
    }

    private OrthosDemiclones WithHealerReserved() => Unei > 0 ? this with { Unei = Unei - 1 } : this;
}
