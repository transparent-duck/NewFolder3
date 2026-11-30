using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public static class EncounterCatalog
{
    public const ushort StandalonePt99Territory = 1333;
    public const ushort StandalonePt99Content = 1065;

    public static (int Width, int Height, Vector2 Origin, float PixelSize, ReadOnlyMemory<byte> Blocked)
        ReadBossFloor(int set, uint territory)
    {
        if (set is < 1 or > 10 || territory != 1280 + set && (set != 10 || territory != StandalonePt99Territory) ||
            BossFloorMap.For((ushort)territory) is not { } map)
            throw new ArgumentOutOfRangeException(nameof(territory), $"No fixed PT floor for set {set}, territory {territory}.");
        return map.WalkingBitmap;
    }

    public static bool IsDeepDungeon(ushort content) => content == StandalonePt99Content || DeepDungeonFloorEncounter.Supports(content);

    public static ReadOnlySpan<uint> Bosses(ushort territory) => territory switch
    {
        995 => [0x34EA], 1038 => [0x387C, 0x3870, 0x38C9], 772 => [0x2251],
        1281 => [0x460D], 1282 => [0x485C], 1283 => [0x4609], 1284 => [0x460B],
        1285 => [0x4872], 1286 => [0x49DE], 1287 => [0x484C], 1288 => [0x485D],
        1289 => [0x48F5], 1290 or StandalonePt99Territory => [0x48EA], _ => []
    };

    public static bool Supports(ushort territory, uint oid) => Bosses(territory).Contains(oid);

    internal static EncounterModule Create(uint oid) => oid switch
    {
        0x34EA => new HydaelynEncounter(),
        0x387C => CastEncounter.Custom(new([new Circle(new(43, -89.8f), 14.75f)],
            [new Rectangle(new(42.9f, -105.9f), 20, 2), new Circle(new(39.5f, -74.4f), 1.5f), new Circle(new(47.5f, -74.4f), 1.8f)]),
            new() { [28544] = new AOEShapeCircle(12), [28546] = new AOEShapeCone(30, 30.Degrees()) }),
        0x3870 => CastEncounter.Custom(new([new Circle(new(27, 114), 19.5f)],
            [new Rectangle(new(37.5f, 95), 20, 2.4f, -25.Degrees()), new Rectangle(new(6, 112), 20, 1.75f, -270.Degrees())]),
            new() { [28462] = new AOEShapeCircle(4), [28465] = new AOEShapeCircle(8) }),
        0x38C9 => new CastEncounter(new(-100, 6), new ArenaBoundsCircle(19.5f), new()
        {
            [28762] = new AOEShapeDonut(4, 40), [28760] = new AOEShapeCircle(10),
            [28761] = new AOEShapeCircle(8), [28763] = new AOEShapeCone(40, 30.Degrees())
        }),
        0x2251 => CastEncounter.Custom(new([new Polygon(new(-300, -300), 24.5f * CosPI.Pi48th, 48, 3.75f.Degrees())],
            [new Rectangle(new(-300, -325), 20, 1.25f)]), new()
            {
                [11292] = new AOEShapeRect(55.25f, 3), [11291] = new AOEShapeCircle(6),
                [11294] = new AOEShapeDonut(1, 8), [11293] = new AOEShapeRect(55.25f, 50)
            }),
        0x460D => new Pt10Encounter(),
        0x485C => new Pt20Encounter(),
        0x4609 => new Pt30Encounter(),
        0x460B => new Pt40Encounter(),
        0x4872 => new Pt50Encounter(),
        0x49DE => new Pt60Encounter(),
        0x484C => new Pt70Encounter(),
        0x485D => new Pt80Encounter(),
        0x48F5 => new Pt90Encounter(),
        0x48EA => new Pt99Encounter(),
        _ => throw new ArgumentOutOfRangeException(nameof(oid))
    };
}

internal class CastEncounter(WPos center, ArenaBounds arena, Dictionary<uint, AOEShape> shapes)
    : EncounterModule(center, arena)
{
    internal static CastEncounter Custom(ArenaBoundsCustom arena, Dictionary<uint, AOEShape> shapes) =>
        new(arena.Center, arena, shapes);

    protected override void CastStarted(EncounterContext context, in EncounterCast cast)
    {
        if (shapes.TryGetValue(cast.Action, out var shape)) cast.BindImpact(shape.Distance(cast.Location, cast.Rotation));
    }
}
