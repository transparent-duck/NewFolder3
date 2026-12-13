using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal static class LuminaTelegraphReader
{
    private sealed record Telegraph(AOEShape? Shape, bool Charge, bool Gaze);
    private static readonly Dictionary<(uint Action, float Radius), Telegraph> Cache = [];

    internal static AOEShape? Read(uint action, float casterRadius, out bool charge, out bool gaze)
    {
        if (!Cache.TryGetValue((action, casterRadius), out var entry))
        {
            var row = MechanicRuntimeEnvironment.GameData.GetExcelSheet<Lumina.Excel.Sheets.Action>()?.GetRowOrDefault(action)
                ?? throw new System.IO.InvalidDataException($"Missing action {action} in client game data.");
            var fan = 180;
            if (row.CastType is 3 or 13 && row.Omen.ValueNullable is { } omen)
            {
                var path = omen.Path.ExtractText();
                var marker = path.IndexOf("fan", StringComparison.Ordinal);
                if (marker >= 0 && marker + 6 <= path.Length && int.TryParse(path.AsSpan(marker + 3, 3), out var degrees)) fan = degrees;
            }
            bool isGaze = row.VFX.RowId == 25;
            // A delayed red ground circle is avoidable even when it spans
            // several rooms. EO Catharsis, High Voltage, Beastly Roar and
            // Unholy all use the same cast VFX and general_1bxf omen.
            bool delayedCircle = row.CastType == 2 && row.VFX.RowId == 24 && row.Omen.RowId == 161;
            float range = row.EffectRange, width = row.XAxisModifier * .5f;
            AOEShape? shape = row.CastType switch
            {
                2 or 5 when !isGaze && !delayedCircle && range >= 30 => null,
                2 => new AOEShapeCircle(range),
                3 => new AOEShapeCone(range + casterRadius, (fan * .5f).Degrees()),
                4 => new AOEShapeRect(range + casterRadius, width),
                5 => new AOEShapeCircle(range + casterRadius),
                8 => new AOEShapeRect(0, width),
                10 => new AOEShapeDonut(3, range),
                11 => new AOEShapeCross(range, width),
                12 => new AOEShapeRect(range, width),
                13 => new AOEShapeCone(range, (fan * .5f).Degrees()),
                _ => null
            };
            Cache.Add((action, casterRadius), entry = new(shape, row.CastType == 8, isGaze));
        }
        charge = entry.Charge;
        gaze = entry.Gaze;
        return entry.Shape;
    }
}
