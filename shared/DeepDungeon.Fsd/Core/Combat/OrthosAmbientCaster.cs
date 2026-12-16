using System.Numerics;

namespace DeepDungeon.Fsd.Core;

public readonly record struct OrthosAmbientCaster(ulong Id, Vector3 Center)
{
    public static bool IsSource(uint nameId) => nameId is 12227 or 12230;

    // Conservative post-effect windows observed in ARR, not cast-start cooldowns.
    public static int QuietSeconds(uint action) => action switch
    {
        32931 => 20, // Unholy
        32937 => 25, // Beastly Roar
        _ => 0
    };
}
