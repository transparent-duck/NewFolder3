namespace Gameplay.Dalamud.Navigation;

public enum NavigationState
	{
		/// <summary>Moving toward destination normally</summary>
		Moving,

		/// <summary>Arrived at destination (within threshold)</summary>
		Arrived,

		/// <summary>Stuck detected, repathing in progress</summary>
		StuckRepathing,

		/// <summary>Stuck 3 times, gave up on this destination</summary>
		StuckGiveUp,

		/// <summary>VNav pathfinding failed to start</summary>
		Failed
	}
