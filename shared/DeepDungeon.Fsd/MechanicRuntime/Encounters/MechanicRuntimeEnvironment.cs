namespace MasterPlayer.MechanicRuntime;

public static class MechanicRuntimeEnvironment
{
    internal static Lumina.GameData GameData { get; private set; } = null!;

    public static void Initialize(Lumina.GameData gameData)
    {
        ArgumentNullException.ThrowIfNull(gameData);
        if (GameData != null && !ReferenceEquals(GameData, gameData))
            throw new InvalidOperationException("Encounter data cannot change while cached action profiles are in use.");
        GameData = gameData;
    }
}
