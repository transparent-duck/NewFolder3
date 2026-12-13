using MasterPlayer.MechanicRuntime;
using DeepDungeon.Fsd.Core;
using System;
using System.Numerics;

namespace DeepDungeon.Fsd.Dalamud.Runtime.Navigation
{
	public sealed class NavigatorVNavAdapter : INavigator, IDisposable
	{
		private bool _cancelPending;
        private global::Dalamud.Plugin.Ipc.ICallGateSubscriber<float, object>? _tolerance;

		public bool PathfindAndMoveTo(Vector3 dest, bool alignCamera)
		{
			try
			{
				_tolerance ??= Service.PluginInterface.GetIpcSubscriber<float, object>("vnavmesh.Path.SetTolerance");
                if (_tolerance.HasAction) _tolerance.InvokeAction(NavigationRange.MovementTolerance);
                bool started = Gameplay.Dalamud.World.VNav.SimpleMove.PathfindAndMoveTo(dest, alignCamera);
				_cancelPending |= started;
				return started;
			}
			catch
			{
				return false;
			}
		}

		public bool RepathTo(Vector3 dest, bool alignCamera)
		{
			CancelAll();
			return PathfindAndMoveTo(dest, alignCamera);
		}

		public void CancelAll()
		{
			if (!_cancelPending)
				return;

			_cancelPending = false;
            try { Gameplay.Dalamud.World.VNav.Path.Stop(); } catch { }
		}

        public bool TryCancelOrphanedPathfind()
        {
            if (!_cancelPending || Gameplay.Dalamud.World.VNavSession.NavigationOwnsMovement)
                return false;
            Gameplay.Dalamud.World.VNav.Nav.PathfindCancelAll();
            _cancelPending = false;
            return true;
        }

		public void Dispose()
		{
			try { CancelAll(); } catch { }
		}
	}
}
