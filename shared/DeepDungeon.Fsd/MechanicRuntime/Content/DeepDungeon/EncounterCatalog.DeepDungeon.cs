using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

public static partial class EncounterCatalog
{
    public const ushort StandalonePt99Territory = 1333;
    public const ushort StandalonePt99Content = 1065;

    public static (int Width, int Height, Vector2 Origin, float PixelSize, ReadOnlyMemory<byte> Blocked)?
        ReadBossFloor(int set, uint territory)
    {
        if (set is < 1 or > 10 || territory != 1280 + set && (set != 10 || territory != StandalonePt99Territory) ||
            BossFloorMap.For((ushort)territory) is not { } map)
            return null;
        return map.WalkingBitmap;
    }

    public static bool IsDeepDungeon(ushort content) => content == StandalonePt99Content || DeepDungeonFloorEncounter.Supports(content);

    private static ReadOnlySpan<uint> DeepBosses(ushort territory) => territory switch
    {
        772 => [0x2251],
        1099 => [0x3D54], 1100 => [0x3E77], 1101 => [0x3D9A], 1102 => [0x3D1D],
        1103 => [0x3D9C], 1104 => [0x3DA1], 1105 => [0x3D1B], 1106 => [0x3D18],
        1107 => [0x3D23], 1108 => [0x3CFC],
        1281 => [0x460D], 1282 => [0x485C], 1283 => [0x4609], 1284 => [0x460B],
        1285 => [0x4872], 1286 => [0x49DE], 1287 => [0x484C], 1288 => [0x485D],
        1289 => [0x48F5], 1290 or StandalonePt99Territory => [0x48EA], _ => []
    };

    internal static EncounterModule? CreateArea(ushort content) =>
        DeepDungeonFloorEncounter.Supports(content) ? new DeepDungeonFloorEncounter() : null;

    private static EncounterModule? CreateDeep(uint oid) => oid switch
    {
        0x2251 => CastEncounter.Custom(new([new Polygon(new(-300, -300), 24.5f * CosPI.Pi48th, 48, 3.75f.Degrees())],
            [new Rectangle(new(-300, -325), 20, 1.25f)]), new()
            {
                [11292] = new AOEShapeRect(55.25f, 3), [11291] = new AOEShapeCircle(6),
                [11294] = new AOEShapeDonut(1, 8), [11293] = new AOEShapeRect(55.25f, 50)
            }),
        0x460D => new Pt10Encounter(),
        0x3D54 => new CastEncounter(new(-300, -300), new ArenaBoundsSquare(19.5f), new()
        {
            [31478] = new AOEShapeCircle(10), [32700] = new AOEShapeCircle(10), [31479] = new AOEShapeCircle(20)
        }),
        0x3E77 => new OrthosCloningNode(),
        0x3D9A => new OrthosTiamat(),
        0x3D1D => new OrthosTwintania(),
        0x3D9C => new OrthosChimera(),
        0x3DA1 => new OrthosMinotaur(),
        0x3D1B => new OrthosAeturna(),
        0x3D18 => new OrthosKaliya(),
        0x3D23 => new OrthosAdministrator(),
        0x3CFC => new OrthosExcalibur(),
        0x485C => new Pt20Encounter(),
        0x4609 => new Pt30Encounter(),
        0x460B => new Pt40Encounter(),
        0x4872 => new Pt50Encounter(),
        0x49DE => new Pt60Encounter(),
        0x484C => new Pt70Encounter(),
        0x485D => new Pt80Encounter(),
        0x48F5 => new Pt90Encounter(),
        0x48EA => new Pt99Encounter(),
        _ => null
    };
}
