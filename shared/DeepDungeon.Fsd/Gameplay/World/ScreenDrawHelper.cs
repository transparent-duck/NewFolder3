using System;
using System.Numerics;
using global::Dalamud.Bindings.ImGui;

namespace Gameplay.Dalamud.World;

public static class ScreenDrawHelper
{
    /// <summary>Fill a screen-space rectangle with clipped diagonal strokes.</summary>
    public static void DrawHatch(ImDrawListPtr drawList, Vector2 min, Vector2 max, uint color, float spacing, float thickness = 1f)
    {
        var size = max - min;
        if (size.X <= 0 || size.Y <= 0 || spacing < 1 || !float.IsFinite(spacing)) return;
        for (float offset = -size.Y; offset <= size.X; offset += spacing)
        {
            var start = min + new Vector2(MathF.Max(offset, 0f), MathF.Max(-offset, 0f));
            var length = MathF.Min(max.X - start.X, max.Y - start.Y);
            drawList.AddLine(start, start + new Vector2(length), color, thickness);
        }
    }

    /// <summary>Draw in screen pixels on the supplied foreground, background or window draw list.</summary>
    public static void DrawArrow(ImDrawListPtr drawList, Vector2 screenStart, Vector2 screenEnd, uint color, float thickness = 4f)
    {
        var delta = screenEnd - screenStart;
        var length = delta.Length();
        if (length < 0.001f)
        {
            return;
        }

        var direction = delta / length;
        var perpendicular = new Vector2(-direction.Y, direction.X);
        var arrowLength = Math.Clamp(length * 0.18f, 10f, 22f);
        var arrowWidth = arrowLength * 0.48f;
        var basePoint = screenEnd - direction * arrowLength;
        drawList.AddLine(screenStart, screenEnd, color, thickness);
        drawList.AddTriangleFilled(
            screenEnd,
            basePoint + perpendicular * arrowWidth,
            basePoint - perpendicular * arrowWidth,
            color);
    }
}
