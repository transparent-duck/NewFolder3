using System.IO;
using System.IO.Compression;
using System.Numerics;
using DeepDungeon.Fsd.Core;

namespace MasterPlayer.MechanicRuntime;

// Fixed boss rooms have no floor-instance doors or random room layout.
internal sealed class BossFloorMap
{
    private const int FirstPilgrimsTerritory = 1281;
    private static readonly Lazy<BossFloorMap>[] PilgrimsFloors = Enumerable.Range(1, 10)
        .Select(set => new Lazy<BossFloorMap>(() => new BossFloorMap(
            $"Fsd.BossFloors.4-{set}-{FirstPilgrimsTerritory + set - 1}-3"))).ToArray();

    internal static BossFloorMap? For(ushort territory)
    {
        // Both duties load the same n6c6 scene and the boss room has the same coordinates.
        if (territory == EncounterCatalog.StandalonePt99Territory) return PilgrimsFloors[^1].Value;
        var index = territory - FirstPilgrimsTerritory;
        return (uint)index < PilgrimsFloors.Length ? PilgrimsFloors[index].Value : null;
    }

    private readonly Grid _walkable, _ground;
    internal (int Width, int Height, Vector2 Origin, float PixelSize, ReadOnlyMemory<byte> Blocked) WalkingBitmap =>
        _walkable.Bitmap;

    private BossFloorMap(string prefix)
    {
        _walkable = new(prefix + ".map.gz", true);
        _ground = new(prefix + ".ground.map.gz", false);
    }

    internal bool CanTraverse(Vector2 from, Vector2 to) => _walkable.CanTraverse(from, to);
    internal bool HasGroundBetween(Vector2 from, Vector2 to) => _ground.CanTraverse(from, to);
    internal bool HasClearance(Vector2 center, float radius) => _ground.HasClearance(center, radius);

    private sealed class Grid
    {
        private readonly int _width, _height, _stride;
        private readonly Vector2 _origin;
        private readonly float _pixelSize;
        private readonly Func<int, int, bool> _cellFree;
        private readonly byte[] _blocked;
        internal (int, int, Vector2, float, ReadOnlyMemory<byte>) Bitmap =>
            (_width, _height, _origin, _pixelSize, _blocked);

        internal Grid(string resource, bool applyClearance)
        {
            using var source = typeof(BossFloorMap).Assembly.GetManifestResourceStream(resource)
                ?? throw new FileNotFoundException("Missing embedded boss floor", resource);
            using var stream = new GZipStream(source, CompressionMode.Decompress);
            using var reader = new BinaryReader(stream);
            _width = reader.ReadInt32();
            _height = reader.ReadInt32();
            _origin = new(reader.ReadSingle(), reader.ReadSingle());
            _pixelSize = reader.ReadSingle();
            if (_width <= 0 || _height <= 0 || !float.IsFinite(_origin.X) || !float.IsFinite(_origin.Y)
                || !float.IsFinite(_pixelSize) || _pixelSize <= 0 || reader.ReadInt32() != 0 || reader.ReadInt32() != 0)
                throw new InvalidDataException($"Invalid boss floor header: {resource}");
            _stride = checked((_width + 31) / 32 * 4);
            var ground = new byte[checked(_stride * _height)];
            stream.ReadExactly(ground);
            if (stream.ReadByte() != -1) throw new InvalidDataException($"Unexpected boss floor data: {resource}");
            var clearance = new NavigationClearance(FloorTerrainProfile.BakedBodyRadius, NavigationRange.MovementTolerance);
            var border = clearance.WholeCellBorder(_pixelSize, FloorTerrainProfile.BakedBodyRadius);
            var cleared = ground;
            for (var i = 0; applyClearance && i < border; i++)
                cleared = NavigationClearance.ExpandBlockedCells(cleared, _stride, _height);
            _blocked = cleared;
            _cellFree = IsFree;
        }

        private bool IsFree(int x, int z) => (uint)x < _width && (uint)z < _height
            && (_blocked[z * _stride + (x >> 3)] & (0x80 >> (x & 7))) == 0;

        internal bool CanTraverse(Vector2 from, Vector2 to) =>
            NavigationGridTraversal.CanTraverse(from, to, _origin, _pixelSize, _width, _height, _cellFree);

        internal bool HasClearance(Vector2 center, float radius)
        {
            var p = (center - _origin) / _pixelSize;
            var r = radius / _pixelSize;
            if (p.X - r < 0 || p.Y - r < 0 || p.X + r >= _width || p.Y + r >= _height) return false;
            for (var z = (int)(p.Y - r); z <= (int)(p.Y + r); ++z)
            {
                var dy = p.Y - Math.Clamp(p.Y, z, z + 1);
                var dx = MathF.Sqrt(Math.Max(0, r * r - dy * dy));
                for (var x = (int)(p.X - dx); x <= (int)(p.X + dx); ++x)
                    if (!IsFree(x, z)) return false;
            }
            return true;
        }

    }
}
