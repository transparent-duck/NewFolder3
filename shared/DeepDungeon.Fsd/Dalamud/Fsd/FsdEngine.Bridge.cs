using Gameplay.Dalamud.Movement;
using Gameplay.Dalamud.World;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DeepDungeon.Fsd.Core;
using DeepDungeon.Fsd.Dalamud.GameState;
using DeepDungeon.Fsd.Dalamud.Runtime;
using DeepDungeon.Fsd.Dalamud.Runtime.Entry;
using DeepDungeon.Fsd.Dalamud.Runtime.Scenarios;
using global::Dalamud.Game.ClientState.Conditions;
using global::Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Event;

namespace DeepDungeon.Fsd.Dalamud
{
	internal partial class FsdEngine
	{
		private const string PilgrimsTraverseDeleteSaveConfirmation = "delete-pt-save-slot";
		private const string DeepDungeonLeaveDutyConfirmation = "leave-deep-dungeon";
		public FsdControlResult StopDeepDungeonFsd()
		{

			if (_ddHost == null || !_ddHost.FsdActive)
			{
				return new FsdControlResult(false, "Deep Dungeon FSD is not active.", Snapshot: GetMobPilotSnapshot());
			}

			_ddHost.StopFsd();
			if (_ddHost.FsdActive)
			{
				return new FsdControlResult(false, "Deep Dungeon FSD stop request did not stop the active session.", Snapshot: GetMobPilotSnapshot());
			}

			return new FsdControlResult(true, Snapshot: GetMobPilotSnapshot());
		}

		public object CloseDeepDungeonEntryWindowsForBridge()
		{
			if (_ddHost?.AssistModeActive == true)
			{
				return new
				{
					ok = false,
					error = "Refusing to close Deep Dungeon UI while automation is active.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (_bridgeLeaveDutyContext != null)
			{
				return new
				{
					ok = false,
					error = "Refusing to close Deep Dungeon UI while a leave-duty session is active.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (_bridgeDeleteSaveContext != null || _bridgeDeleteSaveFlow != null)
			{
				return new
				{
					ok = false,
					error = "Refusing to close Deep Dungeon UI while a save-delete session is active.",
					snapshot = GetMobPilotSnapshot()
				};
			}

            if (!DeepDungeonUi.CloseDeepDungeonEntryWindows())
            {
                return new
                {
                    ok = false,
                    error = "Refusing to force-close an entry selection or confirmation; cancel the dialog in-game first.",
                    snapshot = GetMobPilotSnapshot()
                };
            }
			_bridgeDeleteSaveStatus = string.Empty;
			_bridgeDeleteSaveStatusIsError = false;
			return new
			{
				ok = true,
				snapshot = GetMobPilotSnapshot()
			};
		}

		public object StartPilgrimsTraverseDeleteSaveSlot(int slotNumber, string? confirmation)
		{
			if (!string.Equals(confirmation, PilgrimsTraverseDeleteSaveConfirmation, StringComparison.Ordinal))
			{
				return new
				{
					ok = false,
					error = $"Deleting a real Pilgrim's Traverse save requires confirm={PilgrimsTraverseDeleteSaveConfirmation}.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (slotNumber is not 1 and not 2)
			{
				return new
				{
					ok = false,
					error = "slotNumber must be 1 or 2.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (!TryAuthorizeOutsideDutyOperation(OutsideDutyOperation.DeleteSave, out var operationError))
			{
				return new
				{
					ok = false,
					error = operationError,
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (_currentInDeepDungeon)
			{
				return new
				{
					ok = false,
					error = "Refusing to delete a PT save while inside Deep Dungeon.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			EnsureGeneralAssists();
			if (_dutyState == null)
			{
				return new
				{
					ok = false,
					error = "Deep Dungeon duty state is unavailable.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			var slotIndex = slotNumber - 1;
			_bridgeDeleteSaveContext = new RunContext(
				_encounters,
				_configuration,
				_dutyState,
				new DetailedMapRunSnapshot(
					DetailedMapRuntimePolicy.PalantirOnly,
					scenarioKey: null,
					catalog: null));
			_bridgeDeleteSaveFlow = new GenericDeleteSaveFlow(DungeonCatalog.PilgrimsTraverse, slotIndex);
			_bridgeDeleteSaveFlow.Prepare(_bridgeDeleteSaveContext);
			_bridgeDeleteSaveTimeoutAt = DateTime.Now.Add(BridgeDeleteSaveTimeout);
			_bridgeDeleteSaveSlotIndex = slotIndex;
			_bridgeDeleteSaveStatus = $"PT save delete started for slot {slotNumber}.";
			_bridgeDeleteSaveStatusIsError = false;
			Service.Log.Warning($"[FsdEngine] Explicit PT save delete bridge session started for slot {slotNumber}.");

			return new
			{
				ok = true,
				slotNumber,
				snapshot = GetMobPilotSnapshot()
			};
		}

		public object StartDeepDungeonLeaveDuty(string? confirmation)
		{
			if (!string.Equals(confirmation, DeepDungeonLeaveDutyConfirmation, StringComparison.Ordinal))
			{
				return new
				{
					ok = false,
					error = $"Leaving a real Deep Dungeon duty requires confirm={DeepDungeonLeaveDutyConfirmation}.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (!TryAuthorizeOutsideDutyOperation(OutsideDutyOperation.LeaveDuty, out var operationError))
			{
				return new
				{
					ok = false,
					error = operationError,
					snapshot = GetMobPilotSnapshot()
				};
			}

			if (!_currentInDeepDungeon)
			{
				return new
				{
					ok = false,
					error = "Player is not in a Deep Dungeon territory.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			EnsureGeneralAssists();
			if (_dutyState == null)
			{
				return new
				{
					ok = false,
					error = "Deep Dungeon duty state is unavailable.",
					snapshot = GetMobPilotSnapshot()
				};
			}

			_bridgeLeaveDutyContext = new RunContext(
				_encounters,
				_configuration,
				_dutyState,
				new DetailedMapRunSnapshot(
					DetailedMapRuntimePolicy.PalantirOnly,
					scenarioKey: null,
					catalog: null));
			if (_bridgeLeaveDutyContext.Duty.IsInDuty)
			{
				_bridgeLeaveDutyFlow = new LeaveDutyFlow(requireValidatedAbandonPrompt: true);
				_bridgeLeaveDutyFlow.Prepare(_bridgeLeaveDutyContext);
			}
			else
			{
				_bridgeLeaveDutyFlow = null;
			}
			_bridgeLeaveDutyRestExitFlow = null;
			_bridgeLeaveDutyTimeoutAt = DateTime.Now.Add(BridgeLeaveDutyTimeout);
			_bridgeLeaveDutyStatus = _bridgeLeaveDutyContext.Duty.IsInDuty
				? "Leave: explicit leave-duty started."
				: "Leave: explicit PT rest exit started.";
			_bridgeLeaveDutyStatusIsError = false;
			Service.Log.Warning("[FsdEngine] Explicit Deep Dungeon leave-duty bridge session started.");

			return new
			{
				ok = true,
				snapshot = GetMobPilotSnapshot()
			};
		}

        internal object ControlStatus()
        {
            var active = _ddHost?.FsdActive == true;
            var scenario = active ? _ddHost?.ActiveFarming : null;
            var session = scenario?.Session;
            return new
            {
                ok = true, active, inDuty = _dutyState?.IsInDuty == true,
                selectedDungeon = _configuration.Farming.DungeonId,
                selectedMode = _configuration.Farming.EffectiveMode().ToString(),
                dungeon = _dutyState?.DungeonId, floor = _dutyState?.Floor,
                mode = session?.Plan.Mode.ToString(), source = session?.Plan.SaveUse.ToString(),
                slot = session?.SourceSlot is >= 0 and var index ? index + 1 : (int?)null,
                allowDelete = session?.Plan.SaveUse == SaveUse.Create && scenario?.StopAfterSet == false,
                stopAfterSet = scenario?.StopAfterSet == true,
                stopAfterFloor = scenario is { StopAfterSet: true, SetEnd: >= 10 } ? scenario.SetEnd : (int?)null,
                status = active ? _ddHost?.CurrentStatus : _ddHost?.LastStatus,
                error = active ? _ddHost?.CurrentStatusIsError : _ddHost?.LastStatusIsError,
                target = Service.TargetManager.Target?.GameObjectId, hp = Service.LocalPlayer?.CurrentHp
            };
        }

        public unsafe object GetMobPilotSnapshot()
		{
			var host = _ddHost;
			bool hostActive = host?.AssistModeActive ?? false;
			var activeHost = hostActive ? host : null;
			var status = activeHost?.GetStatusSnapshot();
			var debug = activeHost?.FloorController.GetDebugSnapshot();
			var eventFramework = EventFramework.Instance();
			var dd = eventFramework != null ? eventFramework->GetInstanceContentDeepDungeon() : null;
			var player = Service.LocalPlayer;
			var currentTarget = Service.TargetManager.Target;
			int playerRoom = dd != null ? RoomGraph.GetLocalPlayerRoomIndex(dd) : -1;
			string hostStatus = activeHost?.CurrentStatus ?? string.Empty;
			bool hostStatusIsError = activeHost?.CurrentStatusIsError ?? false;
			string debugStatus = debug?.Status ?? string.Empty;
			string snapshotStatus = (hostStatusIsError || activeHost?.DutyObservationUnavailable == true) &&
                !string.IsNullOrWhiteSpace(hostStatus)
				? hostStatus
				: !string.IsNullOrWhiteSpace(debugStatus)
					? debugStatus
					: hostStatus;
			bool leaveDutyActive = _bridgeLeaveDutyContext != null;
			string leaveDutyStatus = leaveDutyActive
				? _bridgeLeaveDutyContext?.StatusLine ?? _bridgeLeaveDutyStatus
				: string.Empty;
			bool leaveDutyStatusIsError = leaveDutyActive && (_bridgeLeaveDutyContext?.StatusIsError ?? _bridgeLeaveDutyStatusIsError);
			if (leaveDutyActive)
			{
				snapshotStatus = string.IsNullOrWhiteSpace(leaveDutyStatus) ? _bridgeLeaveDutyStatus : leaveDutyStatus;
			}
			string mode = host == null || !hostActive
				? leaveDutyActive ? "leave-duty" : "none"
				: host.FsdActive
					? "FSD"
					: "none";
			bool saveDeleteActive = _bridgeDeleteSaveFlow != null;
			var activeRunOptions = activeHost?.RunOptionsProvider?.Current;

			return new
			{
				ok = true,
				hostIdentity = _hostIdentity,
				hostVersion = _hostVersion,
				fsdEngineVersion = FsdEngineIdentity.InformationalVersion,
				inDeepDungeonTerritory = _currentInDeepDungeon,
				mode,
				hostActive,
				scenario = activeHost?.CurrentScenarioName ?? string.Empty,
				completedLoops = activeHost?.CompletedLoops ?? 0,
                cycleUnit = activeHost?.CycleUnit ?? string.Empty,
                farmingFailures = activeHost?.FarmingFailures ?? 0,
                control = ControlStatus(),
                hoardDiscoveries = activeHost?.HoardDiscoveries ?? 0,
                preparedSave = activeHost?.PreparedSaveDescription ?? string.Empty,
				targetLoops = activeHost?.TargetLoops ?? 0,
				infiniteLoops = activeHost?.Infinite ?? false,
				leaveMode = activeRunOptions?.LeaveMode.ToString() ?? string.Empty,
				leaveAfterMinutes = activeRunOptions?.LeaveAfterMinutes ?? 0,
				inDuty = status?.inDuty ?? dd != null,
				playerDead = player?.IsDead ?? false,
                playerHp = player?.CurrentHp, playerMaxHp = player?.MaxHp, playerJobId = player?.ClassJob.RowId,
				inCombat = Service.Condition[ConditionFlag.InCombat],
				vnavRunning = Gameplay.Dalamud.World.VNav.Path.IsRunning(),
				vnavWaypoints = Gameplay.Dalamud.World.VNav.Path.NumWaypoints(),
				directMovement = new
				{
					owner = Gameplay.Dalamud.Movement.DirectMovementController.ActiveOwner,
					inputHooksReady = Gameplay.Dalamud.Movement.DirectMovementController.InputHooksReady,
					initializationFailure = Gameplay.Dalamud.Movement.DirectMovementController.InitializationFailure,
					moduleMvid = typeof(Gameplay.Dalamud.Movement.DirectMovementController).Module.ModuleVersionId,
				},
                camera = new { northLocked = _camera.NorthLocked,
                    observedHeadingRadians = _camera.ObservedHeading, headingRadians = _camera.AppliedHeading },
                bossMovement = activeHost?.FloorController.BossMovementSnapshot,
                sceneObservation = GameState.DeepDungeonSceneObservation.Capture(dd),
                currentTargetId = currentTarget?.GameObjectId ?? 0,
				dungeonId = dd != null ? dd->DeepDungeonId : status?.dungeonId ?? 0,
				floor = dd != null ? dd->Floor : status?.floor ?? 0,
				passageOpen = dd != null ? DeepDungeonHelper.IsPassageOpen(dd) : status?.passageOpen ?? false,
				playerRoom,
				phase = debug?.Phase.ToString() ?? string.Empty,
				taskPhase = debug?.TaskPhase ?? string.Empty,
				status = snapshotStatus,
				statusIsError = leaveDutyActive ? leaveDutyStatusIsError : hostStatusIsError,
				hoardCount = debug?.HoardCount ?? 0,
				hoardEvidenceState = debug?.HoardEvidenceState.ToString() ?? string.Empty,
				cachedHoardIndicator = SnapshotVector(debug?.CachedHoardIndicatorPos),
				currentTargetRoom = debug?.CurrentTargetRoom,
				roomPath = debug?.RoomPath.ToArray() ?? [],
				completedRooms = debug?.CompletedRooms.OrderBy(room => room).ToArray() ?? [],
                roomPlan = debug?.Work.Select(site => new
                {
                    site.RoomIndex,
                    shouldProbeHoard = site.Kind is Coord.ObjectiveSiteKind.Candidate or Coord.ObjectiveSiteKind.Hoard or Coord.ObjectiveSiteKind.HoardIndicator,
                    shouldSearchChests = site.Kind == Coord.ObjectiveSiteKind.ConfirmedChest,
                    shouldVisitForIntel = site.Kind is Coord.ObjectiveSiteKind.RoomProbe or Coord.ObjectiveSiteKind.PassageSearch,
                    hoardEvidenceState = debug.HoardEvidenceState.ToString(),
                    kind = site.Kind.ToString(),
                    site.Key,
                    position = SnapshotVector(site.Position)
                }).ToArray() ?? [],
                companions = new
                {
                    farmingMode = activeHost?.Context?.FarmingPlan?.Mode.ToString(),
                },
				saveSlots = BuildBridgeSaveSlotSnapshot(out _, out _),
				saveDelete = new
				{
					active = saveDeleteActive,
					slotNumber = saveDeleteActive && _bridgeDeleteSaveSlotIndex >= 0 ? _bridgeDeleteSaveSlotIndex + 1 : (int?)null,
					status = saveDeleteActive ? _bridgeDeleteSaveContext?.StatusLine ?? _bridgeDeleteSaveStatus : string.Empty,
					statusIsError = saveDeleteActive && (_bridgeDeleteSaveContext?.StatusIsError ?? _bridgeDeleteSaveStatusIsError)
				},
				leaveDuty = new
				{
					active = leaveDutyActive,
					status = leaveDutyActive ? snapshotStatus : string.Empty,
					statusIsError = leaveDutyStatusIsError
				},
				lastFsd = new
				{
					status = hostActive ? string.Empty : host?.LastStatus ?? string.Empty,
					statusIsError = !hostActive && (host?.LastStatusIsError ?? false)
				},
				lastSaveDelete = new
				{
					status = saveDeleteActive ? string.Empty : _bridgeDeleteSaveStatus,
					statusIsError = !saveDeleteActive && _bridgeDeleteSaveStatusIsError
				},
				lastLeaveDuty = new
				{
					status = leaveDutyActive ? string.Empty : _bridgeLeaveDutyStatus,
					statusIsError = !leaveDutyActive && _bridgeLeaveDutyStatusIsError
				}
			};
		}

		private static object? SnapshotVector(Vector3? value)
		{
			return value.HasValue ? SnapshotVector(value.Value) : null;
		}

		private static object SnapshotVector(Vector3 value)
		{
			return new
			{
				x = value.X,
				y = value.Y,
				z = value.Z
			};
		}

		private static object BuildBridgeSaveSlotSnapshot(out bool observable, out int? emptyCount)
		{
			observable = false;
			emptyCount = null;
			if (!DeepDungeonUi.IsAddonOpen("DeepDungeonSaveData"))
			{
				return new
				{
					observable = false,
					reason = "DeepDungeonSaveData is not open.",
					slot1Empty = (bool?)null,
					slot2Empty = (bool?)null,
					emptyCount = (int?)null,
					hasEmptySlot = (bool?)null
				};
			}

			if (!DeepDungeonUi.TryGetEmptySlotsFromDeepDungeonSaveData(out var slot1Empty, out var slot2Empty, log: false))
			{
				return new
				{
					observable = false,
					reason = "DeepDungeonSaveData is open but slot state could not be read.",
					slot1Empty = (bool?)null,
					slot2Empty = (bool?)null,
					emptyCount = (int?)null,
					hasEmptySlot = (bool?)null
				};
			}

			observable = true;
			emptyCount = (slot1Empty ? 1 : 0) + (slot2Empty ? 1 : 0);
			return new
			{
				observable = true,
				reason = string.Empty,
				slot1Empty = (bool?)slot1Empty,
				slot2Empty = (bool?)slot2Empty,
				emptyCount,
				hasEmptySlot = emptyCount > 0
			};
		}
	}
}
