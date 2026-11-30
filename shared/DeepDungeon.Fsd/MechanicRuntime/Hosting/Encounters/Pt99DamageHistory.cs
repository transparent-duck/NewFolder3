namespace MasterPlayer.MechanicRuntime;

internal readonly record struct EncounterDamageEstimate(uint Amount, bool Observed);

internal sealed class EncounterDamageProfile(EncounterDamageEstimate[] tiers, uint higher, double vulnerabilitySeconds)
{
    internal double VulnerabilitySeconds { get; } = vulnerabilitySeconds;
    internal EncounterDamageEstimate Estimate(int stacks) => (uint)stacks < tiers.Length
        ? tiers[stacks] : new(higher, false);
}

internal sealed class Pt99DamageHistory
{
    private const ushort VulnerabilityStatus = 2213;
    private const double VulnerabilitySeconds = 60;
    // Local-player ActionEffect samples from the PT99 ARR corpus. Prefer the
    // current job's observed tier and use cross-job samples as estimates.
    private static readonly (uint Action, uint Job, int Stacks, uint Amount)[] Samples =
    [
        (44083, 25, 0, 74747), // 29648
        (44083, 25, 1, 59095), // 4518
        (44083, 31, 0, 73876), // 10443
        (44083, 31, 1, 95735), // 10444
        (44084, 25, 0, 95048), // 6094
        (44084, 25, 1, 184316), // 22298
        (44084, 31, 0, 160826), // 20579
    ];
    private (ushort Territory, ulong Player, uint Job) _identity;
    private readonly Dictionary<(uint Action, int Stacks), uint> _observed = [];
    private readonly Dictionary<uint, EncounterDamageProfile> _profiles = [];

    internal void SetPlayer(ushort territory, MechanicActorSnapshot player)
    {
        var identity = (territory, player.EntityId, (uint)player.ClassJobId);
        if (_identity == identity) return;
        _identity = identity;
        _observed.Clear();
        _profiles.Clear();
    }

    internal EncounterHazard Estimate(EncounterHazard hazard, MechanicActorSnapshot player, DateTime now)
    {
        var (stacks, until) = ReadVulnerability(player, now);
        if (!_profiles.TryGetValue(hazard.ActionId, out var profile))
            _profiles[hazard.ActionId] = profile = BuildProfile(hazard.ActionId);
        return hazard with { Damage = profile, ObservedVulnerability = until > hazard.Activation ? stacks : 0 };
    }

    private EncounterDamageProfile BuildProfile(uint action)
    {
        var tiers = new EncounterDamageEstimate[1 + _observed.Keys.Where(k => k.Action == action)
            .Select(k => k.Stacks).Append(1).Max()];
        uint highest = 0;
        for (var stacks = 0; stacks < tiers.Length; ++stacks)
        {
            if (!_observed.TryGetValue((action, stacks), out var amount))
                amount = Samples.Where(s => s.Action == action && s.Job == _identity.Job && s.Stacks == stacks)
                    .Select(s => s.Amount).DefaultIfEmpty().Max();
            if (amount > 0)
                tiers[stacks] = new(Math.Max(highest, amount), true);
            else
                tiers[stacks] = new(Math.Max(highest, Samples.Where(s => s.Action == action && s.Stacks == stacks)
                    .Select(s => s.Amount).DefaultIfEmpty().Max()), false);
            highest = Math.Max(highest, tiers[stacks].Amount);
        }
        return new(tiers, highest, VulnerabilitySeconds);
    }

    internal void Observe(MechanicActorSnapshot player, DateTime now, MechanicEventActionEffect effect)
    {
        foreach (var target in effect.Targets)
        {
            if (target.Id != player.EntityId) continue;
            var (stacks, until) = ReadVulnerability(player, now);
            if (until <= now) stacks = 0;
            uint amount = 0;
            foreach (var raw in target.RawEffects)
            {
                if ((byte)raw is 3 or 5 or 6)
                    amount += (ushort)(raw >> 48) + (((raw >> 40) & 0x40) != 0 ? (uint)(byte)(raw >> 32) << 16 : 0);
                if ((byte)raw == 14 && (ushort)(raw >> 48) == VulnerabilityStatus)
                    stacks = Math.Max(0, (byte)(raw >> 24) - 1);
            }
            var key = (effect.ActionId, stacks);
            if (amount > _observed.GetValueOrDefault(key))
            {
                _observed[key] = amount;
                _profiles.Remove(effect.ActionId);
            }
            return;
        }
    }

    internal static (int Stacks, DateTime Until) ReadVulnerability(MechanicActorSnapshot player, DateTime now)
    {
        foreach (var status in player.Statuses)
            if (status.Id == VulnerabilityStatus)
                return (Math.Max(1, (int)status.Extra), status.RemainingSeconds == 0
                    ? DateTime.MaxValue : now.AddSeconds(Math.Abs(status.RemainingSeconds)));
        return (0, default);
    }
}
