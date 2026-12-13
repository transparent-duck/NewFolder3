using System.Numerics;
using DeepDungeon.Fsd.Dalamud.GameState;
using MasterPlayer.MechanicRuntime;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace DeepDungeon.Fsd.Dalamud;

/// <summary>Scoped to the running host. Keep its movement hook installed and its settings untouched.</summary>
public sealed class GroundPullHeight
{
    private static volatile GroundPullHeight? _active;
    private readonly Vector3 _stand;
    private readonly ulong _player;
    private readonly Action _interrupt;
    private volatile bool _observed;
    private DateTime _lastFrame;

    private GroundPullHeight(Vector3 stand, ulong player, Action interrupt)
    {
        _stand = stand;
        _player = player;
        _interrupt = interrupt;
        Renew();
    }

    public static bool Suspended => _active != null;

    // Called only from the host's position update path. Seeing a local update
    // allows selection on the next frame. It is not a server acknowledgement.
    public static bool TryUseGroundPosition(Vector3 position)
    {
        var session = _active;
        if (session == null) return false;
        if (Vector3.DistanceSquared(session._stand, position) <=
            NavigationRange.MovementTolerance * NavigationRange.MovementTolerance)
            session._observed = true;
        return true;
    }

    internal static GroundPullHeight Begin(Vector3 stand, ulong player, Action interrupt)
    {
        if (Suspended) throw new InvalidOperationException("Ground pull already active.");
        var session = new GroundPullHeight(stand, player, interrupt);
        _active = session;
        try { session.RefreshPosition(); }
        catch { _active = null; throw; }
        return session;
    }

    internal bool Observed => _observed;
    internal void Renew() => _lastFrame = Service.Framework.LastUpdateUTC;
    internal static void Interrupt() => _active?._interrupt();

    internal static void EndFrame()
    {
        if (_active is { } active && active._lastFrame != Service.Framework.LastUpdateUTC)
            active._interrupt();
    }

    internal void Restore()
    {
        if (_active != this) return;
        _active = null;
        RefreshPosition();
    }

    private unsafe void RefreshPosition()
    {
        if (DutyState.IsClientTransitioning || Service.LocalPlayer is not { IsDead: false } player ||
            player.GameObjectId != _player) return;
        var p = player.Position;
        ((NativeObject*)player.Address)->SetPosition(p.X, p.Y, p.Z);
    }
}
