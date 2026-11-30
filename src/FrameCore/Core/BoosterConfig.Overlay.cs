using FrameCore.Overlay;

namespace FrameCore.Core;

public sealed partial class BoosterConfig
{
    /// <summary>Layout, content and shortcuts of the in-game overlay (the master switch stays <see cref="EnableOverlay"/>).</summary>
    public OverlaySettings Overlay { get; set; } = new();
}
