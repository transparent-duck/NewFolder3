using Dalamud.Interface.Windowing;
using Dalamud.Bindings.ImGui;
using DeepDungeon.Fsd.Dalamud;

namespace NewFolder3;

internal sealed class FsdWindow : Window
{
    private readonly FsdApplication _application;
    private readonly YAxisAdjustController _yAxis;

    public FsdWindow(FsdApplication application, YAxisAdjustController yAxis)
        : base("你是壞孩子###NewFolder3")
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _yAxis = yAxis ?? throw new ArgumentNullException(nameof(yAxis));
    }

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("##FsdHostTabs"))
            return;

        if (ImGui.BeginTabItem("說明"))
        {
            _application.DrawCompanionSettings();
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            ImGui.TextWrapped("它也許可以幫助你挖到一些寶藏並成為死靈術士.");
            ImGui.TextWrapped("請啟用輸出外掛的非戰鬥時對選中目標主動攻擊.");
            ImGui.TextWrapped("非妖宮建議關閉輸出插件的 AoE 避免引到輕鬆置你於死地的怪.");
            ImGui.TextWrapped("請關閉任意其他外掛的");
            ImGui.BulletText("目標選擇.");
            ImGui.BulletText("攻擊未選中的目標.");
            ImGui.BulletText("移動速度修正.");
            ImGui.BulletText("自動躲避, 如 Bossmod Reborn.");
            ImGui.Spacing();
            ImGui.TextWrapped("死靈術士需要強強 PC, 請勿制限低幀.");
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("FSD"))
        {
            _application.DrawDeepDungeonFormalPanel();
            ImGui.Separator();
            ImGui.Text("通用輔助");
            _application.DrawGeneralAssistantSettings();
            _yAxis.DrawSettings();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

}
