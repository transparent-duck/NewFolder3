using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace NewFolder3;

internal sealed class MapNotice(Configuration configuration, ITextureProvider textures)
{
    private ISharedImmediateTexture? _image;

    internal void Draw()
    {
        ImGui.Spacing();
        bool enabled = false;
        ImGui.BeginDisabled();
        ImGui.Checkbox("##fsdDetailedMap", ref enabled);
        ImGui.EndDisabled();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(1f, 0.32f, 0.32f, 1f), "使用詳細地圖  (?)");
        if (hovered || ImGui.IsItemHovered())
            DrawTooltip();

        if (NewFolder3BuildProfile.Capabilities.CommunityEvidenceEndpoint == null)
            return;

        bool upload = configuration.UploadMapEvidence;
        if (ImGui.Checkbox("上傳匿名探索資料（下次開始時生效）##mapEvidence", ref upload))
        {
            configuration.UploadMapEvidence = upload;
            configuration.Save(configuration.Fsd);
        }
    }

    private void DrawTooltip()
    {
        ImGui.BeginTooltip();
        try
        {
            float font = ImGui.GetFontSize();
            Vector2 screen = ImGui.GetMainViewport().WorkSize;
            float width = MathF.Min(font * 26f, screen.X * 0.8f);
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
            ImGui.TextUnformatted("該外掛已經被違反GPL協議的店家用以盈利. 故不再提供免費的詳細地圖服務. 您依然可以在沒有詳細地圖時使用全功能, 但寶藏搜尋效率會降低33%~52%");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            _image ??= textures.GetFromManifestResource(typeof(MapNotice).Assembly, "NewFolder3.MapNotice.jpg");
            if (_image.TryGetWrap(out var image, out var error))
            {
                float height = MathF.Max(font, screen.Y * 0.91f - ImGui.GetCursorPosY());
                float scale = MathF.Min(width / image.Width, height / image.Height);
                ImGui.Image(image.Handle, new Vector2(image.Width, image.Height) * scale);
            }
            else
                ImGui.TextUnformatted(error == null ? "圖片載入中…" : $"圖片載入失敗：{error.Message}");
        }
        finally
        {
            ImGui.EndTooltip();
        }
    }
}
