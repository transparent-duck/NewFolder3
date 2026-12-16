using Gameplay.Dalamud.World;
using global::Dalamud.Interface.Utility;
using global::Dalamud.Interface.Textures;
using global::Dalamud.Interface.Textures.TextureWraps;
using global::Dalamud.Plugin.Services;
using System;
using System.Linq;
using DeepDungeon.Fsd.Runtime;
using FFXIVClientStructs.FFXIV.Client.Game;
using System.Collections.Generic;
using System.Numerics;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime.Helpers;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using global::Dalamud.Bindings.ImGui;
using DeepDungeon.Fsd.Dalamud;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using DeepDungeon.Fsd.Dalamud.Map;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Search;
using DeepDungeon.Fsd.Dalamud.Runtime.Scenarios;
using DeepDungeon.Fsd.Dalamud.Runtime.Navigation;
using DeepDungeon.Fsd.Dalamud.Items;
using DeepDungeon.Fsd.Core;

namespace DeepDungeon.Fsd.Dalamud
{
    internal partial class FsdEngine
    {
        private static readonly string[] FloorMapSources = ["即時構建", "內建地圖"];

		// Formal panel (top): map with Banded controls/status
		public unsafe void DrawDeepDungeonFormalPanel()
		{
			try
			{
				bool inDD = DeepDungeonHelper.IsInDeepDungeon();
				var eventFramework = EventFramework.Instance();
				var deepDungeon = (InstanceContentDeepDungeon*)null;
				if (inDD && eventFramework != null)
				{
					deepDungeon = eventFramework->GetInstanceContentDeepDungeon();
				}

				if (!inDD)
				{
					ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), "當前不在深宮/獨立副本");
				}
				else if (eventFramework == null)
				{
					ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), "EventFramework 為空");
				}
				else if (deepDungeon == null)
				{
					ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "未檢測到深宮導演 (DeepDungeon director)");
				}

                if (deepDungeon != null)
                {
                    DrawDeepDungeonMiniMap(deepDungeon);
                    DrawSelectedRoomPresentation(deepDungeon);
                }

				// ===== Full Self Farming (scenario selection + control) =====
				ImGui.Separator();
				ImGui.Text("FSD · 深層迷宮");
				UiHelpers.DrawGrayTipText("Full Self-Delving (Supervised) in Deep Dungeons");
				ImGui.Indent();
                bool hostAssistActive = _ddHost?.AssistModeActive == true;
                DrawFarmingSelection(hostAssistActive);
                var liveMaps = Map.FloorMapSource.Live;
                if (liveMaps != null)
                {
                    int mapSource = _configuration.UseBuiltInFloorMaps ? 1 : 0;
                    ImGui.BeginDisabled(hostAssistActive);
                    ImGui.SetNextItemWidth(260);
                    if (ImGui.Combo("底圖來源##fsdFloorMapSource", ref mapSource, FloorMapSources, FloorMapSources.Length))
                    {
                        _configuration.UseBuiltInFloorMaps = mapSource == 1;
                        _configuration.Save();
                        Map.FloorMapSource.Select(_configuration.UseBuiltInFloorMaps);
                    }
                    ImGui.EndDisabled();
                }

				DrawDetailedMapSettings(hostAssistActive);

				// ===== Controls (moved under scenario selection) =====
				{
					bool fsdRunning = _ddHost?.FsdActive == true;

					ImGui.Spacing();
					ImGui.Indent();
					ImGui.BeginDisabled(fsdRunning || inDD || _bridgeLeaveDutyContext != null || _bridgeDeleteSaveContext != null || _bridgeDeleteSaveFlow != null);
					if (ImGui.Button("啟動 FSD##fsf_start_top"))
					{
						try
						{
                            var result = StartSelectedFarming(new FsdStartRequest(_startSource == 0 ? null : _startSource));
                            _farmingError = result.Ok ? null : result.Error;
                            if (!result.Ok)
                            {
                                Service.Log.Warning($"[FSD] start rejected: {result.Error}");
                            }
						}
						catch (Exception ex)
						{
							Service.Log.Error($"[FSD] start failed: {ex}");
						}
					}
					ImGui.EndDisabled();
					ImGui.SameLine();
					ImGui.BeginDisabled(!fsdRunning);
					if (ImGui.Button("停止##fsf_stop_top"))
					{
						StopFullSelfDelving();
					}
					ImGui.EndDisabled();
                    if (_ddHost?.ActiveFarming is { CanStopAfterSet: true } activeSet)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button(activeSet.StopAfterSet ? "取消出本後停止" : "本組出本後停止"))
                            SetBoundaryStop(!activeSet.StopAfterSet);
                        if (activeSet.StopAfterSet)
                            ImGui.TextDisabled($"第 {activeSet.SetEnd} 層結算出本後停止，保留存檔。");
                    }
                    if (liveMaps != null)
                    {
                        ImGui.SameLine();
                        liveMaps.UpdateExportStatus();
                        ImGui.BeginDisabled(liveMaps.Exporting);
                        if (ImGui.Button("導出地圖##fsf_export_maps_top")) liveMaps.Export();
                        ImGui.EndDisabled();
                    }
					ImGui.Unindent();
				}

                if (liveMaps is { ExportStatus.Length: > 0 })
                    ImGui.TextWrapped(liveMaps.ExportStatus);

				if (_fsdStartDenialNoticeProvider is not null)
				{
					var startDenialNotice = _fsdStartDenialNoticeProvider();
					if (!string.IsNullOrEmpty(startDenialNotice))
						ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), startDenialNotice);
				}

                DrawFarmingOptions();
                ImGui.Separator();
				ImGui.Unindent();

				// World overlay: in-room waypoints (always shown when assist is active)
				try
				{
					bool assistActive = _ddHost?.AssistModeActive == true;
					if (liveMaps != null && assistActive && deepDungeon != null)
					{
						var dbg = _ddHost?.FloorController?.GetDebugSnapshot();
						if (dbg?.Work.Count > 0)
						{
							DrawFloorWorkOverlay(dbg.Work);
						}
					}
				}
				catch { }

			}
			catch (Exception ex)
			{
				ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"DeepDungeon Formal 面板錯誤: {ex.Message}");
			}
			
			ImGui.Spacing();
		}

		private void DrawDetailedMapSettings(bool runActive)
		{
			// Only fixed-floorset hoard farming exposes detailed-map controls.
			// Hiding this UI preserves the saved preference and survey runtime behavior.
			if (!IsFixedFloorsetHoard)
				return;

			string? scenarioKey = GetSelectedDetailedMapScenarioKey();
			bool supported = scenarioKey != null;
			bool serviceConfigured = _detailedMapHostOptions.HasOnlineCatalogService;
			if (!serviceConfigured && _detailedMapHostOptions.DrawUnavailableSettings is { } drawUnavailable)
			{
				drawUnavailable();
				return;
			}
			bool enabled = supported && serviceConfigured && _configuration.UseDetailedMap;
			DetailedMapCatalogStatusSnapshot? status =
				supported && serviceConfigured && _configuration.UseDetailedMap
					? _detailedMapCatalogManager.GetStatus(
						enabled: true,
						scenarioKey)
					: null;

			ImGui.Spacing();
			ImGui.BeginDisabled(!supported || !serviceConfigured);
			if (ImGui.Checkbox("使用詳細地圖##fsdDetailedMap", ref enabled))
			{
				_configuration.UseDetailedMap = enabled;
				_configuration.Save();
				_detailedMapCatalogManager.Update(
					enabled,
					scenarioKey,
					runActive);
			}
			ImGui.EndDisabled();
			ImGui.SameLine();
			ImGui.TextDisabled("(?)");
			if (ImGui.IsItemHovered())
			{
				string detailedMapTooltip = !serviceConfigured
					? DetailedMapHostOptions.NoOnlineCatalogServiceMessage
					: _detailedMapHostOptions.ContributesAnonymousEvidence
					? "深宮寶藏存在某些規律，使用這些經驗以加速探索。啟用該項目會下載該層級的詳細地圖，並上傳深宮信息以共建。上傳內容不含個人標識。"
					: "深宮寶藏存在某些規律，使用這些經驗以加速探索。";
				ImGui.BeginTooltip();
				ImGui.PushTextWrapPos(
					ImGui.GetFontSize() * 32f);
				ImGui.TextUnformatted(detailedMapTooltip);
				if (!supported)
				{
					ImGui.Spacing();
					ImGui.TextDisabled(
						"所選場景尚未發佈詳細地圖資料版本。");
				}
				ImGui.PopTextWrapPos();
				ImGui.EndTooltip();
			}
			if (enabled && status?.RetryAvailable == true)
			{
				ImGui.SameLine();
				if (ImGui.SmallButton("重試下載##fsdDetailedMapRetry"))
				{
					_detailedMapCatalogManager.RetryUpdate(
						enabled: true,
						selectedScenarioKey: scenarioKey,
						runActive: runActive);
				}
			}

			if (!serviceConfigured)
			{
				ImGui.TextWrapped(DetailedMapHostOptions.NoOnlineCatalogServiceMessage);
				return;
			}

			if (!supported || !_configuration.UseDetailedMap)
				return;

			DetailedMapCatalogStatusSnapshot detailedMapStatus = status!.Value;
			ImGui.TextDisabled(
				detailedMapStatus.ReleaseId == null
					? "資料版本: 不可用"
					: $"數據版本: {detailedMapStatus.ReleaseId}");
			if (detailedMapStatus.CandidateCount > 0)
			{
				double coverage =
					(double)detailedMapStatus.KnownSuccessorCount /
					detailedMapStatus.CandidateCount *
					100d;
				ImGui.TextDisabled(
					$"詳細寶藏數據: {detailedMapStatus.KnownSuccessorCount}/{detailedMapStatus.CandidateCount} ({coverage:F1}%)");
			}
			if (!detailedMapStatus.HasValidCatalog ||
			    detailedMapStatus.Checking ||
			    detailedMapStatus.Message.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
			    detailedMapStatus.Message.Contains("invalid", StringComparison.OrdinalIgnoreCase))
			{
				ImGui.TextWrapped(detailedMapStatus.Message);
			}
		}

		public void DrawGeneralAssistantSettings()
		{
			ImGui.Text("恢復藥劑設定");
			var autoRecoveryPotion = _configuration.AutoUseRecoveryPotion;
			if (ImGui.Checkbox("自動使用恢復藥劑", ref autoRecoveryPotion))
			{
				_configuration.AutoUseRecoveryPotion = autoRecoveryPotion;
				_configuration.Save();
			}

			var hpThreshold = _configuration.RecoveryPotionHpThresholdPercent;
			if (ImGui.SliderInt("血量閾值 (%)", ref hpThreshold, 1, 99))
			{
				_configuration.RecoveryPotionHpThresholdPercent = hpThreshold;
				_configuration.Save();
			}

			ImGui.TextDisabled($"當血量低於 {hpThreshold}% 時自動使用目前迷宮的恢復藥劑");
		}
		
		private unsafe void DrawDeepDungeonMiniMap(InstanceContentDeepDungeon* deepDungeon)
        {
			ValidateRoomPresentationScope(deepDungeon);
            const float tileSize = 36f;
            const float gap = 6f;
            var drawList = ImGui.GetWindowDrawList();
            int hoveredRoom = -1;
            var startCursorPos = ImGui.GetCursorPos();
            var topLeft = ImGui.GetCursorScreenPos();
            var totalSize = new Vector2(5 * tileSize + 4 * gap, 5 * tileSize + 4 * gap);
			int playerRoom = DeepDungeon.Fsd.Dalamud.GameState.RoomGraph.GetLocalPlayerRoomIndex(deepDungeon);

            ImGui.BeginGroup();

			// Build chest map per room
            var chestsByRoom = new List<byte>[25];
            for (int i = 0; i < chestsByRoom.Length; i++) chestsByRoom[i] = new List<byte>(2);
            var chests = deepDungeon->Chests;
            for (int i = 0; i < chests.Length; i++)
            {
                var room = chests[i].RoomIndex;
                if (room >= 0 && room < 25)
                {
                    chestsByRoom[room].Add(chests[i].ChestType);
                }
            }

            // Colors
			var colRoomRevealed = ImGui.GetColorU32(new Vector4(0.34f, 0.36f, 0.40f, 1.0f));
			var colRoomHidden = ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.09f, 0.88f));
			var colNoRoom = ImGui.GetColorU32(new Vector4(0.50f, 0.41f, 0.32f, 1f));
            var colOutline = ImGui.GetColorU32(new Vector4(0.35f, 0.35f, 0.38f, 1.0f));
			var colConn = ImGui.GetColorU32(new Vector4(1.0f, 1.0f, 1.0f, 1.0f));
			var colConnHidden = ImGui.GetColorU32(new Vector4(0.78f, 0.78f, 0.78f, 0.70f));
            var colPlayer = ImGui.GetColorU32(new Vector4(1.0f, 0.95f, 0.2f, 1.0f));
            var colChestBronze = ImGui.GetColorU32(new Vector4(0.80f, 0.50f, 0.20f, 1.0f));
            var colChestSilver = ImGui.GetColorU32(new Vector4(0.75f, 0.75f, 0.80f, 1.0f));
            var colChestGold = ImGui.GetColorU32(new Vector4(1.00f, 0.84f, 0.00f, 1.0f));
			var colHiddenHatch = ImGui.GetColorU32(new Vector4(1.0f, 1.0f, 1.0f, 0.13f));
			var colNeutralBorder = ImGui.GetColorU32(new Vector4(0.64f, 0.66f, 0.70f, 1f));
			var colAssistCompleted = ImGui.GetColorU32(new Vector4(131f / 255f, 192f / 255f, 154f / 255f, 1f));
			var colAssistPending = ImGui.GetColorU32(new Vector4(145f / 255f, 178f / 255f, 197f / 255f, 1f));

			bool assistModeActive = _ddHost?.AssistModeActive == true;
			HashSet<int>? assistCompletedRooms = null;
			IReadOnlyList<int>? assistPlannedRooms = null;
			if (assistModeActive)
			{
				try
				{
					var assistSnapshot = _ddHost?.FloorController.GetDebugSnapshot();
					if (assistSnapshot != null)
					{
						assistCompletedRooms = assistSnapshot.CompletedRooms;
						assistPlannedRooms = assistSnapshot.RoomPath;
					}
				}
				catch { }
			}

            var map = deepDungeon->MapData;
			var structuralCenterAvailability = new bool[25];
			for (int index = 0; index < structuralCenterAvailability.Length; index++)
				structuralCenterAvailability[index] = Map.MapPos.TryGetRoomCenter(
					deepDungeon,
					index,
					out _);
			bool boardFormKnown = DeepDungeonBoardFormResolver.TryResolve(
				structuralCenterAvailability,
				out DeepDungeonBoardForm boardForm);

            // Roads occupy only the gaps between tiles and are drawn first so
            // room fills, landmarks, chest markers, and badges remain readable.
            static void DrawConnectionRoad(
				ImDrawListPtr dl,
				Vector2 center,
				float tileSize,
				float gap,
				uint col,
				InstanceContentDeepDungeon.RoomFlags flags)
            {
				float thick = 3.0f;
				uint shadow = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f));
				float shadowThick = thick + 1.0f;
				float halfTile = tileSize * 0.5f;
				void Draw(Vector2 direction)
				{
					Vector2 from = center + direction * halfTile;
					Vector2 to = center + direction * (halfTile + gap);
					dl.AddLine(from, to, shadow, shadowThick);
					dl.AddLine(from, to, col, thick);
				}
				if ((flags & InstanceContentDeepDungeon.RoomFlags.ConnectionN) != 0)
					Draw(new Vector2(0f, -1f));
				if ((flags & InstanceContentDeepDungeon.RoomFlags.ConnectionS) != 0)
					Draw(new Vector2(0f, 1f));
				if ((flags & InstanceContentDeepDungeon.RoomFlags.ConnectionW) != 0)
					Draw(new Vector2(-1f, 0f));
				if ((flags & InstanceContentDeepDungeon.RoomFlags.ConnectionE) != 0)
					Draw(new Vector2(1f, 0f));
            }

            // Draw roads before the room tiles so only the inter-tile gaps remain visible.
			for (int i = 0; i < map.Length; i++)
			{
				int row = i / 5;
				int col = i % 5;
				Vector2 tileTopLeft = topLeft + new Vector2(col * (tileSize + gap), row * (tileSize + gap));
				Vector2 tileCenter = tileTopLeft + new Vector2(tileSize * 0.5f, tileSize * 0.5f);
				DrawConnectionRoad(
					drawList,
					tileCenter,
					tileSize,
					gap,
					(map[i] & InstanceContentDeepDungeon.RoomFlags.Revealed) != 0
						? colConn
						: colConnHidden,
					map[i]);
			}

            // Draw tiles
            for (int i = 0; i < map.Length; i++)
            {
                int row = i / 5;
                int col = i % 5;
                var tileTopLeft = topLeft + new Vector2(col * (tileSize + gap), row * (tileSize + gap));
                var tileBottomRight = tileTopLeft + new Vector2(tileSize, tileSize);
                var tileCenter = (tileTopLeft + tileBottomRight) * 0.5f;

                var flags = map[i];
				bool actualRoom = flags != InstanceContentDeepDungeon.RoomFlags.None;
                bool revealed = (flags & InstanceContentDeepDungeon.RoomFlags.Revealed) != 0;
                bool home = (flags & InstanceContentDeepDungeon.RoomFlags.Home) != 0;
				bool passage = (flags & InstanceContentDeepDungeon.RoomFlags.Passage) != 0;
                bool ret = (flags & InstanceContentDeepDungeon.RoomFlags.Return) != 0;
				Vector3 roomCenter;
				bool hasCenterData = Map.MapPos.TryGetRoomCenter(
					deepDungeon,
					i,
					out roomCenter);

                // Room background + outline
				bool structuralBrown = boardFormKnown &&
					DeepDungeonBoardFormResolver.IsBrownStructuralCell(boardForm, i);
				uint tileFill = structuralBrown
					? colNoRoom
					: revealed
						? colRoomRevealed
						: colRoomHidden;
                drawList.AddRectFilled(tileTopLeft, tileBottomRight, tileFill, 4f);
				if (actualRoom && hasCenterData && !revealed)
				{
					ScreenDrawHelper.DrawHatch(drawList, tileTopLeft, tileBottomRight, colHiddenHatch, 6f, 1.2f);
				}

				uint borderColor = colNeutralBorder;
				float borderThickness = 1.5f;
				if (assistModeActive)
				{
					bool assistFinished = assistCompletedRooms?.Contains(i) == true;
					bool assistTracked = assistFinished || (assistPlannedRooms?.Contains(i) == true);
					if (assistTracked)
					{
						borderColor = assistFinished ? colAssistCompleted : colAssistPending;
						borderThickness = 2.25f;
					}
				}

                drawList.AddRect(tileTopLeft, tileBottomRight, borderColor, 4f, ImDrawFlags.RoundCornersAll, borderThickness);
				if (home)
					DrawDeepDungeonLandmark(
						drawList,
						tileTopLeft,
						1f,
						DeepDungeonLandmarkKind.Home,
						active: false);

				if (passage)
					DrawDeepDungeonLandmark(
						drawList,
						tileTopLeft,
						1f,
						DeepDungeonLandmarkKind.Passage,
						deepDungeon->PassageProgress >= 11);
				else if (ret)
					DrawDeepDungeonLandmark(
						drawList,
						tileTopLeft,
						1f,
						DeepDungeonLandmarkKind.Return,
						deepDungeon->ReturnProgress >= 11);
                // Chests (draw up to 3 small squares at top row)
                var chestList = chestsByRoom[i];
                if (chestList.Count > 0)
                {
                    float s = 8f;
                    for (int k = 0; k < chestList.Count && k < 3; k++)
                    {
                        var cTL = tileTopLeft + new Vector2(2f + k * (s + 2f), 2f);
                        var cBR = cTL + new Vector2(s, s);
                        uint cc = chestList[k] switch
                        {
                            1 => colChestBronze,
                            2 => colChestSilver,
                            3 => colChestGold,
                            _ => colChestBronze
                        };
                        drawList.AddRectFilled(cTL, cBR, cc, 2f);
                        drawList.AddRect(cTL, cBR, colOutline, 2f);
                }
                }

                // Player arrow
                if (i == playerRoom)
                {
                    float rot = 0f;
                    try { rot = Service.LocalPlayer?.Rotation ?? 0f; } catch { }
                    DrawPlayerArrow(drawList, tileCenter, MathF.PI - rot, colPlayer);
                }

				// Clickable overlay for room: invisible button matching tile rect.
				// On click, resolve world position (or passage) and move via VNAV.
                ImGui.SetCursorScreenPos(tileTopLeft);
                ImGui.InvisibleButton($"dd_room_btn_{i}", new Vector2(tileSize, tileSize));
				bool canNavigate = hasCenterData || passage;
                if (ImGui.IsItemHovered())
                {
					// subtle hover highlight (green if we can click/move, gray if missing)
					uint hl = ImGui.GetColorU32(canNavigate
                        ? new Vector4(0.2f, 0.6f, 0.3f, 0.25f)
                        : new Vector4(0.5f, 0.5f, 0.5f, 0.20f));
                    drawList.AddRectFilled(tileTopLeft, tileBottomRight, hl, 4f);
					if (!canNavigate)
                    {
						ImGui.SetTooltip("當前樓層組或地圖佈局沒有可用的房間中心。");
					}
					else if (passage && !hasCenterData)
					{
						ImGui.SetTooltip("點擊以直接前往通路。");
                    }
                    hoveredRoom = i;
				}
				if (actualRoom && ImGui.IsItemClicked(ImGuiMouseButton.Right))
					ToggleRoomPresentation(deepDungeon, i);
				if (canNavigate && ImGui.IsItemClicked(ImGuiMouseButton.Left))
                {
                    try
                    {
						// refuse navigation if room is not passable from current room
						if (playerRoom >= 0 && !IsRoomReachable(deepDungeon, playerRoom, i))
                        {
                            Service.Log.Info($"[FSD] 目標房間 {i} 目前不可通行，已拒絕導航。");
                        }
						else if (passage)
						{
							if (PassageLocator.TryResolveRequestedRoom(deepDungeon, i, out var passageDest, out bool usedActor))
							{
								if (Gameplay.Dalamud.World.VNav.SimpleMove.PathfindAndMoveTo(passageDest, false))
								{
									if (usedActor)
									{
										ClearPendingPassageFollowup();
									}
									else
									{
										BeginPassageFollowup(deepDungeon, i);
									}
								}
								else
								{
									Service.Log.Warning("[FSD] 無法派遣 VNAV 前往通路，請稍後重試。");
								}
							}
							else
							{
								Service.Log.Warning("[FSD] 無法解析通路位置，請稍後再試。");
							}
						}
						else if (hasCenterData)
                        {
							ClearPendingPassageFollowup();
							TryNavigateWithRoomFallback(deepDungeon, playerRoom, i, roomCenter);
                        }
                    }
                    catch (Exception ex)
                    {
                        Service.Log.Error($"[FSD] Click-to-move failed for room {i}: {ex}");
                    }
                }
            }

            // Reserve layout space exactly the size of the map, avoiding extra blank area
            ImGui.SetCursorPos(startCursorPos);
            ImGui.Dummy(totalSize);
            ImGui.EndGroup();

            ImGui.SameLine(0f, 16f * ImGuiHelpers.GlobalScale);
            ImGui.BeginGroup();
            DrawPomanderMagicitePanel(deepDungeon);
            ImGui.EndGroup();
            ImGui.NewLine();

			if (_selectedRoomIndex >= 0 && _selectedRoomIndex < map.Length)
			{
				int selectedRow = _selectedRoomIndex / 5;
				int selectedColumn = _selectedRoomIndex % 5;
				Vector2 selectedTopLeft = topLeft + new Vector2(
					selectedColumn * (tileSize + gap),
					selectedRow * (tileSize + gap));
				DrawDeepDungeonRoomSelectionBrackets(
					drawList,
					selectedTopLeft,
					selectedTopLeft + new Vector2(tileSize, tileSize),
					7f,
					2f);
			}
        }

        private static void DrawFloorWorkOverlay(IReadOnlyList<DeepDungeon.Fsd.Dalamud.Coord.ObjectiveSite> work)
        {
            Vector3? previous = null;
            for (int index = 0; index < work.Count; index++)
            {
                var site = work[index];
                var position = site.Position;
                if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                    continue;
                uint color = ImGui.GetColorU32(index == 0
                    ? new Vector4(0.2f, 0.85f, 1f, 0.95f)
                    : new Vector4(1f, 0.78f, 0.35f, 0.75f));
                if (previous is { } from)
                    WorldDrawHelper.DrawWorldLine(from, position, color);
                WorldDrawHelper.DrawWorldText(position + new Vector3(0f, 0.35f, 0f), color, $"{index + 1} {site.Kind}");
                previous = position;
            }
        }

		private unsafe bool TryNavigateWithRoomFallback(InstanceContentDeepDungeon* dd, int playerRoom, int targetRoom, Vector3 finalDest)
		{
			if (Gameplay.Dalamud.World.VNav.SimpleMove.PathfindAndMoveTo(finalDest, false))
				return true;

			if (dd == null || playerRoom < 0 || targetRoom < 0)
				return false;

			var player = Service.LocalPlayer;
			if (player == null)
				return false;

			var navigator = new ProgressiveRoomNavigator();
			navigator.Configure(dd, playerRoom, targetRoom, finalDest);

			while (navigator.IsActive && navigator.TryHandleFailure(dd, playerRoom, out var stagedDest))
			{
				if (Gameplay.Dalamud.World.VNav.SimpleMove.PathfindAndMoveTo(stagedDest, false))
				{
					Service.Log.Info($"[FSD] Click navigation fallback via {navigator.StageLabel}");
					return true;
				}
			}

			Service.Log.Warning("[FSD] Unable to route to requested room (manual click)");
			return false;
		}

		private unsafe void DrawPomanderMagicitePanel(InstanceContentDeepDungeon* deepDungeon)
		{
			try
			{
				if (deepDungeon == null)
				{
					ImGui.TextDisabled("尚未讀取深層地牢資料。");
					return;
				}

				if (DutyTransitionUtil.IsBetweenAreas())
				{
					ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.3f, 1.0f), "樓層切換中，等待資料更新…");
					return;
				}

				const int pomanderRows = 3;
				const int pomanderColumns = 6;
				float scale = ImGuiHelpers.GlobalScale;
				float circleDiameter = 30f * scale;
				float cellSpacing = 4f * scale;
				float cellSize = circleDiameter + cellSpacing;
				float circlePadding = 2f * scale;

				var visuals = GetPomanderVisuals(deepDungeon->DeepDungeonId);

				DrawPomanderGrid(deepDungeon, visuals, pomanderRows, pomanderColumns, cellSize, circlePadding);

				DrawMagiciteRow(deepDungeon, cellSize, circlePadding);
			}
			catch (Exception ex)
			{
				ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"道具面板錯誤: {ex.Message}");
			}
		}

		private unsafe void DrawPomanderGrid(
			InstanceContentDeepDungeon* deepDungeon,
			PomanderVisual[] visuals,
			int rows,
			int columns,
			float cellSize,
			float circlePadding)
		{
			var drawList = ImGui.GetWindowDrawList();
			var items = deepDungeon->Items;
			var baseCursor = ImGui.GetCursorPos();

			ImGui.PushID("pomander-grid");
			for (int row = 0; row < rows; row++)
			{
				for (int col = 0; col < columns; col++)
				{
					int slotIndex = row * columns + col;
					var cursor = new Vector2(baseCursor.X + col * cellSize, baseCursor.Y + row * cellSize);
					ImGui.SetCursorPos(cursor);

					bool hasVisual = slotIndex < visuals.Length && visuals[slotIndex].IsValid;
					if (!hasVisual)
					{
						ImGui.Dummy(new Vector2(cellSize, cellSize));
						continue;
					}

					ImGui.InvisibleButton($"slot_{slotIndex}", new Vector2(cellSize, cellSize));
					var cellMin = ImGui.GetItemRectMin();
					var cellMax = ImGui.GetItemRectMax();
					var center = (cellMin + cellMax) * 0.5f;
					float radius = (MathF.Min(cellMax.X - cellMin.X, cellMax.Y - cellMin.Y) - circlePadding * 2f) * 0.5f;

					bool slotValid = slotIndex < items.Length;
					var slot = slotValid ? items[slotIndex] : default;
					byte count = slotValid ? slot.Count : (byte)0;
					bool hasCount = count > 0;
					bool isActive = slotValid && slot.IsActive;
					bool isUsable = slotValid && slot.IsUsable;
					bool canUse = isUsable && hasCount;
					var visual = visuals[slotIndex];

					uint fillColor = ImGui.GetColorU32(isActive
						? new Vector4(0.26f, 0.34f, 0.48f, 1f)
						: (hasCount ? new Vector4(0.2f, 0.24f, 0.30f, 1f) : new Vector4(0.1f, 0.11f, 0.13f, 1f)));
					uint borderColor = ImGui.GetColorU32(isActive
						? new Vector4(0.95f, 0.85f, 0.45f, 1f)
						: new Vector4(0.45f, 0.48f, 0.54f, 1f));

					drawList.AddCircleFilled(center, radius, fillColor, 64);
					drawList.AddCircle(center, radius, borderColor, 64, 2f * ImGuiHelpers.GlobalScale);

					uint iconId = visual.IconId;
					var iconTexture = GetIconTexture(iconId);
					if (iconTexture != null && iconTexture.TryGetWrap(out var wrap, out _) && wrap != null)
					{
						var iconSize = new Vector2(radius * 1.7f);
						var iconMin = center - iconSize * 0.5f;
						var iconMax = center + iconSize * 0.5f;

						var dimTint = new Vector4(0.55f, 0.55f, 0.55f, 0.75f);
						var brightTint = Vector4.One;

						Vector4 iconTintVec;
						if (hasCount)
						{
							iconTintVec = brightTint;
						}
						else if (isActive)
						{
							float t = (float)ImGui.GetTime();
							float cycle = t % 4.5f;
							float pulse = cycle < 1.5f
								? 1.0f
								: cycle < 3.0f
									? 1.0f - ((cycle - 1.5f) / 1.5f)
									: (cycle - 3.0f) / 1.5f;
							iconTintVec = Vector4.Lerp(dimTint, brightTint, pulse);
						}
						else
						{
							iconTintVec = dimTint;
						}

						uint tint = ImGui.GetColorU32(iconTintVec);
						drawList.AddImage(wrap.Handle, iconMin, iconMax, Vector2.Zero, Vector2.One, tint);
					}
					else
					{
						var abbr = BuildPomanderAbbreviation(visual.Name);
						var textSize = ImGui.CalcTextSize(abbr);
						var textPos = center - textSize * 0.5f;
						uint textColor = ImGui.GetColorU32(hasCount ? new Vector4(0.95f, 0.95f, 0.95f, 1f) : new Vector4(0.6f, 0.6f, 0.6f, 1f));
						drawList.AddText(textPos, textColor, abbr);
					}

					if (!hasCount && !isActive)
					{
						uint maskColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.45f));
						drawList.AddCircleFilled(center, radius, maskColor, 64);
					}

					string countText = slotValid ? count.ToString() : "0";
					var countSize = ImGui.CalcTextSize(countText);
					// var countPos = new Vector2(cellMax.X - countSize.X + 2.6f * ImGuiHelpers.GlobalScale, cellMin.Y - 2.6f * ImGuiHelpers.GlobalScale);
					var countPos = new Vector2(cellMax.X - countSize.X, cellMin.Y);
					uint countColor = ImGui.GetColorU32(hasCount ? new Vector4(1f, 0.95f, 0.75f, 1f) : new Vector4(0.7f, 0.7f, 0.7f, 1f));
					drawList.AddText(countPos, countColor, countText);

					if (slotValid && ImGui.IsItemClicked(ImGuiMouseButton.Left))
					{
						if (canUse)
						{
							try
							{
								Actions.FsdItemExecutor.UsePomander(deepDungeon, (uint)slotIndex);
							}
							catch (Exception ex)
							{
								Service.Log.Error($"[FSD] Failed to use pomander slot {slotIndex}: {ex}");
							}
						}
					}

					if (ImGui.IsItemHovered())
					{
						ImGui.BeginTooltip();
						string name = visual.Name;
						ImGui.Text(name);
						if (slotValid)
						{
							ImGui.Text($"數量: {count}");
							ImGui.Text($"可用: {(slot.IsUsable ? "是" : "否")}");
							ImGui.Text($"啟用: {(slot.IsActive ? "是" : "否")}");
							if (canUse)
							{
								ImGui.TextColored(new Vector4(0.6f, 1.0f, 0.6f, 1f), "點擊以使用");
							}
							else if (hasCount && !isUsable)
							{
								ImGui.TextColored(new Vector4(1.0f, 0.8f, 0.4f, 1f), "目前不可使用");
							}
						}
						else
						{
							ImGui.Text("未啟用");
						}
						ImGui.EndTooltip();
					}
				}
			}
			ImGui.PopID();

			ImGui.SetCursorPos(new Vector2(baseCursor.X, baseCursor.Y + rows * cellSize));
		}

		private unsafe void DrawMagiciteRow(InstanceContentDeepDungeon* deepDungeon, float cellSize, float circlePadding)
		{
			var drawList = ImGui.GetWindowDrawList();
			var baseCursor = ImGui.GetCursorPos();
			var magicite = deepDungeon->Magicite;
			var visuals = GetMagiciteVisuals(deepDungeon->DeepDungeonId);

			ImGui.PushID("magicite-row");
			for (int i = 0; i < magicite.Length; i++)
			{
				var cursor = new Vector2(baseCursor.X + i * cellSize, baseCursor.Y);
				ImGui.SetCursorPos(cursor);
				ImGui.InvisibleButton($"slot_{i}", new Vector2(cellSize, cellSize));
				var cellMin = ImGui.GetItemRectMin();
				var cellMax = ImGui.GetItemRectMax();
				var center = (cellMin + cellMax) * 0.5f;
				float radius = (MathF.Min(cellMax.X - cellMin.X, cellMax.Y - cellMin.Y) - circlePadding * 2f) * 0.5f;

				byte typeId = magicite[i];
				bool occupied = typeId != 0;
				MagiciteVisual visual = MagiciteVisual.Unresolved(
					i,
					0,
					"No DeepDungeon.MagiciteSlot definition is available for this item.");
				if (occupied)
				{
					if (MagiciteSlotMapping.TryGetDefinitionIndex(
							typeId,
							visuals.Length,
							out int definitionIndex))
					{
						visual = visuals[definitionIndex];
					}
					else
					{
						visual = MagiciteVisual.Unresolved(
							i,
							0,
							$"Runtime magicite type {typeId} has no corresponding DeepDungeon.MagiciteSlot definition.");
					}
				}
				bool iconDrawn = false;

				uint background = ImGui.GetColorU32(new Vector4(0.08f, 0.1f, 0.14f, 1f));
				uint border = ImGui.GetColorU32(occupied ? new Vector4(0.3f, 0.85f, 0.95f, 1f) : new Vector4(0.45f, 0.45f, 0.48f, 1f));

				drawList.AddCircleFilled(center, radius, background, 64);
				drawList.AddCircle(center, radius, border, 64, 2f * ImGuiHelpers.GlobalScale);

				if (occupied)
				{
					ISharedImmediateTexture? iconTexture = visual.IsResolved
						? GetIconTexture(visual.IconId)
						: null;
					if (visual.IsResolved && iconTexture != null &&
						iconTexture.TryGetWrap(out var wrap, out _) &&
						wrap != null)
					{
						Vector2 iconSize = new(radius * 1.7f);
						Vector2 iconMin = center - iconSize * 0.5f;
						Vector2 iconMax = center + iconSize * 0.5f;
						drawList.AddImage(
							wrap.Handle,
							iconMin,
							iconMax,
							Vector2.Zero,
							Vector2.One,
							0xFFFFFFFF);
						iconDrawn = true;
					}
					else
					{
						string label = visual.IsResolved ? "!" : "?";
						var textSize = ImGui.CalcTextSize(label);
						var textPos = center - textSize * 0.5f;
						uint textColor = ImGui.GetColorU32(visual.IsResolved
							? new Vector4(1f, 0.78f, 0.35f, 1f)
							: new Vector4(1f, 0.45f, 0.35f, 1f));
						drawList.AddText(textPos, textColor, label);
					}

					if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
					{
						try
						{
							Actions.FsdItemExecutor.UseStone(deepDungeon, (uint)i);
						}
						catch (Exception ex)
						{
							Service.Log.Error($"[FSD] Failed to use magicite slot {i}: {ex}");
						}
					}
				}

				if (ImGui.IsItemHovered())
				{
					ImGui.BeginTooltip();
					ImGui.Text($"槽位 {i + 1}");
					if (occupied)
					{
						if (visual.IsResolved)
						{
							ImGui.Text(visual.Name);
							if (!iconDrawn)
								ImGui.TextDisabled($"官方圖示無法載入 (icon {visual.IconId})");
						}
						else
						{
							ImGui.TextColored(
								new Vector4(1f, 0.45f, 0.35f, 1f),
								"官方魔石資料無法解析");
							ImGui.TextDisabled(visual.ResolutionError);
						}
						ImGui.Text($"類型 ID: {typeId}");
						if (visual.RowId != 0)
							ImGui.Text($"資料列: {visual.RowId}");
					}
					else
					{
						ImGui.Text("無持有");
					}
					ImGui.EndTooltip();
				}
			}
			ImGui.PopID();

			ImGui.SetCursorPos(new Vector2(baseCursor.X, baseCursor.Y + cellSize));
		}

		private static void DrawPlayerArrow(
			ImDrawListPtr drawList,
			Vector2 center,
			float rotationRadians,
			uint fillColor)
		{
			// Keep the same 10/6-pixel arrow used by the minimap.
			Vector2 p0 = new(0f, -10f);
			Vector2 p1 = new(-6f, 6f);
			Vector2 p2 = new(6f, 6f);
			float cos = MathF.Cos(rotationRadians);
			float sin = MathF.Sin(rotationRadians);
			Vector2 Rotate(Vector2 value) => new(
				center.X + value.X * cos - value.Y * sin,
				center.Y + value.X * sin + value.Y * cos);
			drawList.AddTriangleFilled(
				Rotate(p0),
				Rotate(p1),
				Rotate(p2),
				fillColor);
			drawList.AddTriangle(
				Rotate(p0),
				Rotate(p1),
				Rotate(p2),
				ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 1f)),
				1.0f);
		}

        private static unsafe int GetLocalPlayerRoomIndex(InstanceContentDeepDungeon* deepDungeon)
        {
            return DeepDungeon.Fsd.Dalamud.GameState.RoomGraph.GetLocalPlayerRoomIndex(deepDungeon);
        }

        private static unsafe bool IsRoomReachable(InstanceContentDeepDungeon* deepDungeon, int fromRoom, int toRoom)
        {
            return DeepDungeon.Fsd.Dalamud.GameState.RoomGraph.IsRoomReachable(deepDungeon, fromRoom, toRoom);
        }
		private unsafe void BeginPassageFollowup(InstanceContentDeepDungeon* deepDungeon, int passageRoomIndex)
		{
			if (deepDungeon == null)
				return;

			_pendingPassageFollowup = true;
			_pendingPassageDungeonId = deepDungeon->DeepDungeonId;
			_pendingPassageFloor = deepDungeon->Floor;
			_pendingPassageRoomIndex = passageRoomIndex;
			_pendingPassageRetryAt = DateTime.UtcNow.AddMilliseconds(500);
			_pendingPassageTimeout = DateTime.UtcNow.AddSeconds(12);
		}

		private void ClearPendingPassageFollowup()
		{
			_pendingPassageFollowup = false;
			_pendingPassageRoomIndex = -1;
			_pendingPassageRetryAt = DateTime.MinValue;
			_pendingPassageTimeout = DateTime.MinValue;
		}

		private unsafe void ProcessPendingPassageFollowup()
		{
			if (!_pendingPassageFollowup)
				return;

			if (!_currentInDeepDungeon)
			{
				ClearPendingPassageFollowup();
				return;
			}

			var now = DateTime.UtcNow;
			if (_pendingPassageTimeout != DateTime.MinValue && now >= _pendingPassageTimeout)
			{
				ClearPendingPassageFollowup();
				return;
			}

			if (now < _pendingPassageRetryAt)
				return;

			var efw = EventFramework.Instance();
			var dd = efw != null ? efw->GetInstanceContentDeepDungeon() : null;
			if (dd == null || dd->DeepDungeonId != _pendingPassageDungeonId || dd->Floor != _pendingPassageFloor)
			{
				ClearPendingPassageFollowup();
				return;
			}

			_pendingPassageRetryAt = now.AddSeconds(0.75);

			if (!PassageLocator.TryResolveRequestedRoom(dd, _pendingPassageRoomIndex, out var dest, out bool usedActor))
				return;

			if (!usedActor)
				return;

			if (Gameplay.Dalamud.World.VNav.SimpleMove.PathfindAndMoveTo(dest, false))
			{
				Service.Log.Info("[FSD] Passage已顯示，已更新導航至出口。");
				ClearPendingPassageFollowup();
			}
		}

        private static void TryInvokePalantirFetch()
        {
            try
            {
                // Direct call instead of reflection (obfuscation-safe)
                Map.PalantirData.OnEnterDeepDungeon();
            }
            catch (Exception ex)
            {
                Service.Log.Error($"[FsdEngine] Palantir fetch failed: {ex}");
            }
        }

        public void StopFullSelfDelving()
        {
            try
            {
                _ddHost?.StopFsd();
                
                // Dispose the host now that FSD is stopped (if not in dungeon)
                if (!_currentInDeepDungeon)
                {
                    try { _ddHost?.Dispose(); } catch { }
                    _ddHost = null;
                }
                
                Service.Log.Info("[FSD] FullSelfDelving stopped");
            }
            catch (Exception ex)
            {
                Service.Log.Error($"[FSD] StopFullSelfDelving failed: {ex}");
            }
        }

        private static string GetPomanderDisplayName(uint pomanderId)
        {
            return pomanderId switch
            {
				1 => "安全",
				2 => "視野",
				3 => "強化自身",
				4 => "鋼鐵",
				5 => "寶箱增多",
				6 => "敵人減少",
				7 => "敵人變化",
				8 => "解咒",
				9 => "運氣",
				10 => "變形",
				11 => "解除",
				12 => "憤怒",
				13 => "夢魔",
				14 => "感知寶藏",
				15 => "重生",
				16 => "解除石化",
				17 => "弱化",
				18 => "隱身",
				19 => "石化",
				20 => "遲緩原型魔陶器",
				21 => "風暴原型魔陶器",
				22 => "恐懼原型魔陶器",
				23 => "安全原型魔陶器",
				24 => "視野原型魔陶器",
				25 => "強化自身原型魔陶器",
				26 => "鋼鐵原型魔陶器",
				27 => "寶箱增多原型魔陶器",
				28 => "敵人減少原型魔陶器",
				29 => "敵人變化原型魔陶器",
				30 => "解咒原型魔陶器",
				31 => "運氣原型魔陶器",
				32 => "變形原型魔陶器",
				33 => "解除原型魔陶器",
				34 => "感知寶藏原型魔陶器",
				35 => "重生原型魔陶器",
				36 => "敏捷",
				37 => "淨化",
				38 => "奉獻",
				_ => $"魔陶器 #{pomanderId}"
            };
        }

		private PomanderVisual[] GetPomanderVisuals(uint deepDungeonId)
		{
			if (deepDungeonId != 0 && _pomanderVisualCache.TryGetValue(deepDungeonId, out var cached) && cached.Length > 0)
				return cached;

			PomanderVisual[] visuals;
			try
			{
				if (deepDungeonId == 0)
					return CreateFallbackPomanderVisuals();

				var ddSheet = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.DeepDungeon>();
				var row = ddSheet?.GetRow(deepDungeonId);
				if (row != null)
				{
					var rowValue = row.Value;
					int count = rowValue.PomanderSlot.Count;
					visuals = new PomanderVisual[count];
					for (int i = 0; i < count; i++)
					{
						uint pomanderRowId = (uint)rowValue.PomanderSlot[i].RowId;
						string name = $"魔陶器槽位 {i + 1}";
						uint icon = 0;
						try
						{
							var itemRow = rowValue.PomanderSlot[i].ValueNullable;
							if (itemRow != null)
							{
								name = itemRow.Value.Name.ToString();
								icon = itemRow.Value.Icon;
							}
							else
							{
								var info = ItemManager.GetOrRegister(pomanderRowId);
								if (info.IsValid)
								{
									name = info.Name;
									icon = info.Icon;
								}
								else
								{
									name = GetPomanderDisplayName(pomanderRowId);
								}
							}
						}
						catch
						{
							name = GetPomanderDisplayName(pomanderRowId);
						}
						bool isValid = pomanderRowId != 0;
						visuals[i] = new PomanderVisual(pomanderRowId, name, icon, isValid);
					}
				}
				else
				{
					visuals = CreateFallbackPomanderVisuals();
				}
			}
			catch (ArgumentOutOfRangeException)
			{
				visuals = CreateFallbackPomanderVisuals();
			}
			catch (Exception ex)
			{
				Service.Log.Error($"[FSD] Failed to fetch pomander metadata: {ex}");
				visuals = CreateFallbackPomanderVisuals();
			}

			if (deepDungeonId != 0)
			{
				_pomanderVisualCache[deepDungeonId] = visuals;
			}

			return visuals;
		}

		private MagiciteVisual[] GetMagiciteVisuals(uint deepDungeonId)
		{
			if (deepDungeonId != 0 &&
				_magiciteVisualCache.TryGetValue(deepDungeonId, out MagiciteVisual[]? cached))
			{
				return cached;
			}

			MagiciteVisual[] visuals = Array.Empty<MagiciteVisual>();
			try
			{
				if (deepDungeonId == 0)
					return visuals;

				var ddSheet = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.DeepDungeon>();
				var row = ddSheet?.GetRow(deepDungeonId);
				if (row == null)
					throw new InvalidDataException($"DeepDungeon row {deepDungeonId} is unavailable.");

				// Native Magicite bytes are per-slot type IDs; MagiciteSlot definitions are indexed by type ID minus one.
				byte deepDungeonType = row.Value.DeepDungeonType;
				var slots = row.Value.MagiciteSlot;
				visuals = new MagiciteVisual[slots.Count];
				var stoneSheet = Service.DataManager
					.GetExcelSheet<Lumina.Excel.Sheets.DeepDungeonMagicStone>();
				var demicloneSheet = Service.DataManager
					.GetExcelSheet<Lumina.Excel.Sheets.DeepDungeonDemiclone>();

				for (int definitionIndex = 0; definitionIndex < slots.Count; definitionIndex++)
				{
					var slot = slots[definitionIndex];
					uint rowId = slot.RowId;
					if (rowId == 0)
					{
						visuals[definitionIndex] = MagiciteVisual.Unresolved(
							definitionIndex,
							rowId,
							$"DeepDungeon.MagiciteSlot definition {definitionIndex + 1} is empty.");
						continue;
					}

					if (!MagiciteSlotMapping.TryGetRowKind(
							deepDungeonType,
							definitionIndex,
							out MagiciteRowKind rowKind))
					{
						string error =
							$"DeepDungeon type {deepDungeonType} has no established magicite row kind for definition {definitionIndex + 1}.";
						visuals[definitionIndex] = MagiciteVisual.Unresolved(
							definitionIndex,
							rowId,
							error);
						Service.Log.Warning(
							$"[FSD] Cannot resolve {error} RowId {rowId}.");
						continue;
					}

					switch (rowKind)
					{
						case MagiciteRowKind.MagicStone:
						{
							var stoneRow = stoneSheet?.GetRow(rowId);
							if (stoneRow == null || stoneRow.Value.RowId != rowId)
							{
								visuals[definitionIndex] = MagiciteVisual.Unresolved(
									definitionIndex,
									rowId,
									$"DeepDungeonMagicStone row {rowId} is unavailable.");
								continue;
							}

							string name = stoneRow.Value.Name.ToString();
							uint iconId = stoneRow.Value.Icon;
							visuals[definitionIndex] = string.IsNullOrWhiteSpace(name) || iconId == 0
								? MagiciteVisual.Unresolved(definitionIndex, rowId, $"DeepDungeonMagicStone row {rowId} has no official name/icon.")
								: new MagiciteVisual(definitionIndex, rowId, name, iconId, true, string.Empty);
							continue;
						}

						case MagiciteRowKind.Demiclone:
						{
							var demicloneRow = demicloneSheet?.GetRow(rowId);
							if (demicloneRow == null || demicloneRow.Value.RowId != rowId)
							{
								visuals[definitionIndex] = MagiciteVisual.Unresolved(
									definitionIndex,
									rowId,
									$"DeepDungeonDemiclone row {rowId} is unavailable.");
								continue;
							}

							string name = demicloneRow.Value.TitleCase.ToString();
							uint iconId = demicloneRow.Value.Icon;
							visuals[definitionIndex] = string.IsNullOrWhiteSpace(name) || iconId == 0
								? MagiciteVisual.Unresolved(definitionIndex, rowId, $"DeepDungeonDemiclone row {rowId} has no official name/icon.")
								: new MagiciteVisual(definitionIndex, rowId, name, iconId, true, string.Empty);
							continue;
						}
					}
				}
			}
			catch (Exception ex)
			{
				Service.Log.Error($"[FSD] Failed to fetch magicite metadata: {ex}");
			}

			if (deepDungeonId != 0)
				_magiciteVisualCache[deepDungeonId] = visuals;
			return visuals;
		}

		private static PomanderVisual[] CreateFallbackPomanderVisuals()
		{
			var visuals = new PomanderVisual[16];
			for (int i = 0; i < visuals.Length; i++)
			{
				visuals[i] = new PomanderVisual((uint)(i + 1), $"魔陶器槽位 {i + 1}", 0, true);
			}
			return visuals;
		}

		private static string BuildPomanderAbbreviation(string name)
		{
			if (string.IsNullOrWhiteSpace(name))
				return "?";

			name = name.Trim();
			if (name.Length <= 2)
				return name;

			var parts = name.Split(new[] { ' ', '　', '/', '／', '-' }, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0)
				return name.Substring(0, Math.Min(2, name.Length));

			if (parts.Length == 1)
			{
				var token = parts[0];
				return token.Length <= 2 ? token : token.Substring(0, Math.Min(2, token.Length));
			}

			var buffer = new char[Math.Min(2, parts.Length)];
			int idx = 0;
			foreach (var part in parts)
			{
				if (string.IsNullOrEmpty(part))
					continue;
				buffer[idx++] = part[0];
				if (idx >= buffer.Length)
					break;
			}

			if (idx == 0)
				return name.Substring(0, Math.Min(2, name.Length));

			return new string(buffer, 0, idx);
		}

		private ISharedImmediateTexture? GetIconTexture(uint iconId)
		{
			if (iconId == 0 || Service.TextureProvider == null)
				return null;

			if (_iconTextureCache.TryGetValue(iconId, out var cached))
				return cached;

			try
			{
				var texture = Service.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId, hiRes: true));
				_iconTextureCache[iconId] = texture;
				return texture;
			}
			catch (Exception ex)
			{
				Service.Log.Debug($"[FSD] 無法載入圖示 {iconId}: {ex.Message}");
				_iconTextureCache[iconId] = null;
				return null;
			}
		}

		private sealed record PomanderVisual(uint PomanderId, string Name, uint IconId, bool IsValid);
		private sealed record MagiciteVisual(
			int SlotIndex,
			uint RowId,
			string Name,
			uint IconId,
			bool IsResolved,
			string ResolutionError)
		{
			public static MagiciteVisual Unresolved(int slotIndex, uint rowId, string resolutionError) =>
				new(slotIndex, rowId, string.Empty, 0, false, resolutionError);
		}
    }
}
