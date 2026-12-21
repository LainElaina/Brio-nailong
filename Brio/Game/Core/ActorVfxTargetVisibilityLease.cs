using Dalamud.Game.ClientState.Objects.Types;

namespace Brio.Game.Core;

internal readonly struct ActorVfxTargetVisibilityLease
{
    public static ActorVfxTargetVisibilityLease None => default;

    public IGameObject? Target { get; init; }

    public nint Address { get; init; }

    public string? Name { get; init; }

    public bool WroteIsVisible { get; init; }

    public bool CalledEnableDraw { get; init; }

    public bool OriginalIsVisible { get; init; }

    public bool AnythingChanged
    {
        get
        {
            if (!WroteIsVisible)
            {
                return CalledEnableDraw;
            }
            return true;
        }
    }
}
