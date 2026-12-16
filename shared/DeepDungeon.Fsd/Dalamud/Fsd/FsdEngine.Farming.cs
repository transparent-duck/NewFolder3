using global::Dalamud.Bindings.ImGui;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Scenarios;
using DeepDungeon.Fsd.Dalamud.Runtime.Entry;

namespace DeepDungeon.Fsd.Dalamud;

internal partial class FsdEngine
{
    private string? _farmingError;
    private int _startSource;
    private static readonly string[] StartSources = ["新建存檔", "繼續存檔 1", "繼續存檔 2"];

    internal FsdControlResult SetBoundaryStop(bool enabled)
    {
        if (_ddHost?.ActiveFarming is not { CanStopAfterSet: true } scenario)
            return new(false, "目前沒有可變更停止時機的攻略。");
        scenario.StopAfterSet = enabled;
        return new(true, Snapshot: new { stopAfterSet = enabled, setEnd = scenario.SetEnd });
    }

    internal FsdControlResult InspectSaves()
    {
        if (_currentInDeepDungeon || _dutyState?.IsInDuty == true || DutyState.IsClientTransitioning ||
            !DungeonCatalog.TryGetByDungeonId(_configuration.Farming.DungeonId, out var dungeon) ||
            Service.LocalPlayer is not { IsDead: false } player ||
            NpcInteractionGuard.FindByBaseId(dungeon.NpcDataId) is not { } npc ||
            !NpcInteractionGuard.InteractionRange.HasArrived(player.Position, npc.Position))
            return new(false, "請在地宮入口查詢存檔。");
        return new(TryStartOutsideDutyFsd(() => new SaveInspection(dungeon), 1, false, null, out var error),
            error, Scenario: "saves");
    }

    private sealed class SaveInspection(DungeonData dungeon) : IScenario
    {
        private readonly DungeonEntryController _reader = new(dungeon, 0, prepared: new PreparedSaveBinding())
            { InspectOnly = true };
        public string Name => "查詢存檔";
        public bool IsComplete => _reader.Result.Outcome != EntryOutcome.Pending;
        public bool ShouldLoop => false;
        public bool CountsAsCycle => false;
        public bool RequiresDutyCompletionEvent => false;
        public void Initialize(RunContext context) => _reader.Prepare(context);
        public void Update(global::Dalamud.Plugin.Services.IFramework framework) => _reader.Update();
        public void Dispose() => _reader.Dispose();
    }

    internal FsdControlResult Attach()
    {
        if (_dutyState is not { IsInDuty: true, IsTransitioning: false, StateReadFailed: false, Floor: > 0 } duty ||
            Service.LocalPlayer is not { IsDead: false } || DutyState.IsClientTransitioning ||
            Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.DutyRecorderPlayback] ||
            Service.ClientState.TerritoryType == PreEcho.EncounterCatalog.StandalonePt99Territory)
            return new(false, "需要已載入的地宮實戰副本。");
        var p = _configuration.Farming.GetPreferences(_configuration, FarmingMode.DeepProgression);
        var request = new FsdFarmingRequest(FarmingMode.DeepProgression, SaveUse.Attached,
            (duty.Floor - 1) / 10 * 10 + 1, 1, false, new(false, true, true, p.OpenBronze), DungeonId: duty.DungeonId);
        return new(TryStartFarming(request, out string error), error);
    }

    private static readonly string[] FarmingModeLabels =
        ["挖寶藏", "強化／陶片", "寶藏發現成就", "死靈術士"];
    private static readonly string[] HoardFloorsetLabels = ["21–30 層", "31–40 層"];
    private static readonly string[] OrthosModeLabels = [FarmingModeLabels[0], FarmingModeLabels[3]];
    private static readonly string[] OrthosStartLabels = ["第 1 層", "第 21 層"];
    private static readonly string[] FarmingDungeonLabels = ["朝聖交錯路", "死者宮殿", "天之御柱", "正統優雷卡 beta"];

    private bool IsFixedFloorsetHoard => _configuration.Farming.EffectiveMode() == FarmingMode.Hoard &&
        _configuration.Farming.GetPreferences(_configuration).BandedEnabled == true;

    private string? GetSelectedDetailedMapScenarioKey()
    {
        var settings = _configuration.Farming;
        return IsFixedFloorsetHoard
            ? DetailedMapScenarioCatalog.Find(settings.DungeonId, settings.HoardStartFloor(_fsfScenarioIndex))?.Key
            : null;
    }

    private void DrawFarmingSelection(bool running)
    {
        var settings = _configuration.Farming;
        int dungeon = settings.DungeonId switch
        {
            1 => 1,
            2 => 2,
            3 => 3,
            _ => 0
        };
        ImGui.BeginDisabled(running);
        ImGui.SetNextItemWidth(260);
        if (ImGui.Combo("地宮##fsdDungeon", ref dungeon, FarmingDungeonLabels, FarmingDungeonLabels.Length))
        {
            _startSource = 0;
            settings.DungeonId = dungeon switch
            {
                1 => 1u,
                2 => 2u,
                3 => 3u,
                _ => 4u
            };
            _configuration.Save();
            _farmingError = null;
        }
        ImGui.EndDisabled();

        bool pt = settings.DungeonId == 4;
        var effectiveMode = settings.EffectiveMode();
        bool orthos = settings.DungeonId == 3;
        var labels = orthos ? OrthosModeLabels : FarmingModeLabels;
        int mode = orthos && effectiveMode == FarmingMode.DeepProgression ? 1 : (int)effectiveMode;
        ImGui.BeginDisabled(running || !(pt || orthos));
        ImGui.SetNextItemWidth(260);
        if (ImGui.Combo("模式##fsdMode", ref mode, labels, labels.Length))
        {
            _startSource = 0;
            if (orthos)
                settings.OrthosMode = mode == 0 ? FarmingMode.Hoard : FarmingMode.DeepProgression;
            else
                settings.Mode = (FarmingMode)mode;
            effectiveMode = settings.EffectiveMode();
            _configuration.Save();
            _farmingError = null;
        }
        ImGui.EndDisabled();

        ImGui.BeginDisabled(running);
        if (effectiveMode == FarmingMode.DeepProgression)
        {
            ImGui.SetNextItemWidth(180);
            ImGui.Combo("開始方式##fsdSource", ref _startSource, StartSources, StartSources.Length);
        }
        if (effectiveMode == FarmingMode.Hoard && orthos)
            ImGui.TextDisabled("起始層段 21–30 層");
        else if (effectiveMode == FarmingMode.Hoard)
        {
            int floor = _fsfScenarioIndex;
            ImGui.SetNextItemWidth(180);
            if (ImGui.Combo("起始層段##fsdFloorset", ref floor, HoardFloorsetLabels, 2))
            {
                _fsfScenarioIndex = floor;
                _configuration.NecromancerFsdScenarioIndex = floor;
                _configuration.Save();
            }
        }
        else if (settings.DungeonId == 3 && _startSource == 0)
        {
            int start = settings.OrthosStartFloor == 21 ? 1 : 0;
            if (ImGui.Combo("新存檔起始層##eoStart", ref start, OrthosStartLabels, OrthosStartLabels.Length))
            {
                settings.OrthosStartFloor = start == 0 ? 1 : 21;
                _configuration.Save();
            }
        }
        else if (effectiveMode == FarmingMode.Aetherpool)
            ImGui.TextWrapped("準備1份較多跳層松杜香的任意起點層存檔");
        else if (effectiveMode == FarmingMode.HoardDiscovery)
            ImGui.TextWrapped("準備1份有至少1個感知寶藏的任意起點層存檔");
        ImGui.EndDisabled();
    }

    private void DrawFarmingOptions()
    {
        ImGui.Separator();
        ImGui.Text("FSD 選項");
        ImGui.Indent();
        bool running = _ddHost?.FsdActive == true;
        var mode = _configuration.Farming.EffectiveMode();
        var preferences = _configuration.Farming.GetPreferences(_configuration, mode);
        var options = running ? _ddHost?.RunOptionsProvider?.Current : null;
        bool hoard = options?.BandedEnabled ?? (preferences.BandedEnabled == true);
        bool gold = options?.OpenGold ?? preferences.OpenGold;
        bool silver = options?.OpenSilver ?? preferences.OpenSilver;
        bool bronze = options?.OpenBronze ?? preferences.OpenBronze;
        bool changed;
        ImGui.BeginDisabled(FarmingTargetPolicy.LocksHoard(mode));
        changed = ImGui.Checkbox("探索埋藏的寶藏", ref hoard);
        ImGui.EndDisabled();
        ImGui.BeginDisabled(FarmingTargetPolicy.LocksGold(mode));
        changed |= ImGui.Checkbox("開啟金寶箱", ref gold);
        ImGui.EndDisabled();
        ImGui.BeginDisabled(FarmingTargetPolicy.LocksSilver(mode) ||
            mode == FarmingMode.Aetherpool && silver && !bronze);
        changed |= ImGui.Checkbox("開啟銀寶箱", ref silver);
        ImGui.EndDisabled();
        ImGui.BeginDisabled(FarmingTargetPolicy.LocksBronze(mode) ||
            mode == FarmingMode.Aetherpool && bronze && !silver);
        changed |= ImGui.Checkbox("開啟銅寶箱", ref bronze);
        ImGui.EndDisabled();
        if (changed)
        {
            preferences.BandedEnabled = hoard;
            preferences.OpenGold = gold; preferences.OpenSilver = silver; preferences.OpenBronze = bronze;
            _ddHost?.SetFarmingTargets(hoard, gold, silver, bronze);
            _configuration.Save();
            _farmingError = null;
        }
        ImGui.BeginDisabled(mode == FarmingMode.HoardDiscovery);
        bool aggressiveChestInteraction = _configuration.AggressiveChestInteraction;
        if (ImGui.Checkbox("我開箱會卡住很久##aggressiveChestInteraction", ref aggressiveChestInteraction))
        {
            _configuration.AggressiveChestInteraction = aggressiveChestInteraction;
            _configuration.Save();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 32f);
            ImGui.TextUnformatted("啟用該項目會增加開箱的力度, 如幀數較低或戰鬥時很難成功開箱, 請啟用以增加對輸出或其他外掛搶佔成功率. 若沒有遇到這個問題, 請不要啟用");
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        ImGui.EndDisabled();
        ImGui.Spacing();
        if (!(running ? _ddHost?.ActiveFarming?.Session.Plan.ProtectedSource == true : _startSource != 0))
            DrawCycleOptions(preferences);
        if (running)
        {
            ImGui.TextDisabled($"完成循環：{_ddHost!.CompletedLoops}/{(_ddHost.Infinite ? "∞" : _ddHost.TargetLoops)}");
            if (_ddHost.ActiveFarming?.Session.Plan.ContinueOnFailure == true || _ddHost.FarmingFailures > 0)
                ImGui.TextDisabled($"失敗重試：{_ddHost.FarmingFailures}");
            if (mode == FarmingMode.HoardDiscovery)
                ImGui.TextDisabled($"寶藏發現：{_ddHost.HoardDiscoveries}");
            if (_ddHost.Context?.FarmingPlan?.SaveUse == SaveUse.Prepared)
                ImGui.TextDisabled(_ddHost.PreparedSaveDescription);
        }
        ImGui.Unindent();
        string? error = _farmingError ?? (_ddHost is { FsdActive: false, LastStatusIsError: true }
            ? _ddHost.LastStatus : null);
        if (!string.IsNullOrEmpty(error))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.55f, 0.55f, 1f));
            ImGui.TextWrapped(error);
            ImGui.PopStyleColor();
        }
    }

    private void DrawCycleOptions(FarmingPreferences preferences)
    {
        ImGui.Text("結束 FSD...");
        bool infinite = _ddHost?.FsdActive == true ? _ddHost.Infinite : preferences.Infinite;
        int cycles = _ddHost?.FsdActive == true ? _ddHost.TargetLoops : preferences.Cycles;
        bool changed = ImGui.Checkbox("無限循環##fsf_inf", ref infinite);
        ImGui.SameLine();
        ImGui.BeginDisabled(infinite);
        ImGui.SetNextItemWidth(90);
        changed |= ImGui.InputInt("循環次數##fsf_loops", ref cycles);
        ImGui.EndDisabled();
        ImGui.SameLine();
        bool retry = _ddHost?.ActiveFarming?.Session.Plan.ContinueOnFailure ?? preferences.ContinueOnFailure;
        if (ImGui.Checkbox("失敗後繼續##fsf_retry_fail", ref retry))
        {
            preferences.ContinueOnFailure = retry;
            if (_ddHost?.ActiveFarming is { } active)
            {
                active.Session.SetContinueOnFailure(retry);
                if (_ddHost.Context is { } ctx) ctx.FarmingPlan = active.Session.Plan;
            }
            _configuration.Save();
        }
        if (changed)
        {
            cycles = Math.Max(1, cycles);
            preferences.Cycles = cycles;
            preferences.Infinite = infinite;
            _configuration.Save();
            _ddHost?.SetCycleTargets(cycles, infinite);
        }
    }

    public FsdControlResult StartSelectedFarming(FsdStartRequest request)
    {
        if (Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.DutyRecorderPlayback])
            return new(false, "錄影回放期間不能啟動攻略。");
        if (Service.ClientState.TerritoryType == PreEcho.EncounterCatalog.StandalonePt99Territory)
        {
            if (request.Slot.HasValue)
                return new(false, "單 99 王戰沒有十層組起點或存檔槽位。");
            if (_dutyState is not { IsInDuty: true, IsTransitioning: false, DungeonId: 4, Floor: 99, PassageOpen: false } ||
                Service.LocalPlayer is not { IsDead: false })
                return new(false, "等待已載入且尚未結束的單 99 王戰。");
            if (!TryStartOutsideDutyFsd(() => new StandalonePt99Scenario(), 1, false, null, out var standaloneError))
                return new(false, standaloneError);
            return new(true, Scenario: StandalonePt99Scenario.Title);
        }
        var settings = _configuration.Farming;
        uint dungeonId = settings.DungeonId is 1 or 2 or 3 ? settings.DungeonId : 4u;
        var effectiveMode = settings.EffectiveMode();
        var p = settings.GetPreferences(_configuration, effectiveMode);
        bool prepared = effectiveMode is FarmingMode.Aetherpool or FarmingMode.HoardDiscovery;
        int startFloor = effectiveMode == FarmingMode.Hoard ? settings.HoardStartFloor(_fsfScenarioIndex)
            : dungeonId == 3 ? settings.OrthosStartFloor : 1;
        var farming = new FsdFarmingRequest(effectiveMode, request.Slot.HasValue ? SaveUse.Existing : prepared ? SaveUse.Prepared : SaveUse.Create,
            startFloor, p.Cycles, p.Infinite,
            new FarmingTargets(p.BandedEnabled == true, p.OpenGold, p.OpenSilver, p.OpenBronze),
            request.Slot, DungeonId: dungeonId) { ContinueOnFailure = p.ContinueOnFailure };
        bool started = TryStartFarming(farming, out string error);
        return new FsdControlResult(started, error);
    }

    public bool TryStartFarming(FsdFarmingRequest request, out string error)
    {
        var (mode, saveUse, startFloor, cycles, infinite, targets, slot, dungeonId) = request;
        if (mode == FarmingMode.DeepProgression && dungeonId is 1 or 2 &&
            Service.LocalPlayer?.ClassJob.RowId is not (23 or 31 or 38))
        {
            error = "死宮／天宮死靈術士模式僅支援機工士、吟遊詩人、舞者。請切換職業後再啟動。";
            return false;
        }
        var (hoard, gold, silver, bronze) = targets;
        bool attached = saveUse == SaveUse.Attached;
        if (saveUse == SaveUse.Existing ? slot is not (1 or 2) : slot.HasValue)
        {
            error = "指定存檔必須為 1 或 2。";
            return false;
        }
        if (attached && (_dutyState is not { StateReadFailed: false, IsTransitioning: false } current ||
            current.DungeonId != dungeonId || current.Floor <= 0 || (current.Floor - 1) / 10 * 10 + 1 != startFloor))
        {
            error = "接管來源與當前副本層段不符。";
            return false;
        }
        if (attached != (_dutyState?.IsInDuty == true) || (!attached && _currentInDeepDungeon) ||
            Service.Condition[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.DutyRecorderPlayback])
        {
            error = "啟動來源與目前副本狀態不符。";
            return false;
        }
        if (saveUse == SaveUse.Existing)
        {
            if (mode != FarmingMode.DeepProgression)
            {
                error = "指定槽位續檔只支援死靈術士模式。";
                return false;
            }
            startFloor = 0;
        }
        bool single = attached || saveUse == SaveUse.Existing;
        if (single) { cycles = 1; infinite = false; }
        if (!FarmingPlan.TryCreate(mode, saveUse, startFloor, cycles, infinite, hoard, gold, silver, bronze,
                out var plan, out error, dungeonId)) return false;
        plan = plan! with { ContinueOnFailure = !single && request.ContinueOnFailure };
        var session = new FarmingSession(plan, (slot ?? 0) - 1);
        string? key = plan.ShowsDetailedMap
            ? DetailedMapScenarioCatalog.Find(plan.DungeonId, plan.StartFloor)?.Key : null;
        bool started = TryStartOutsideDutyFsd(() => new FarmingScenario(session), cycles, infinite, key, out error);
        if (started) _farmingError = null;
        return started;
    }
}
