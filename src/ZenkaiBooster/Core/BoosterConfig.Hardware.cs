namespace ZenkaiBooster.Core;

// Hardware-dependent settings (universal hardware engine). Kept in its own partial file so Contracts.cs stays the shared
// contract surface.
public sealed partial class BoosterConfig
{
    /// <summary>
    /// Only relevant with <see cref="UseCpuSetsForBackground"/>: choose the CPU sets for confined background processes by the
    /// processor topology (hybrid CPU → efficiency cores; several L3 domains with different sizes, e.g. dual-CCD X3D → the
    /// domain with the smaller L3 so the game keeps the 3D-V-Cache CCD; several equal L3 domains → the last one). False or a
    /// single homogeneous L3 domain → the last <see cref="BackgroundLogicalProcessorCount"/> logical processors (v2 behaviour).
    /// The game's own CPU affinity / CPU sets are never changed either way.
    /// </summary>
    public bool TopologyAwareBackgroundCpuSets { get; set; } = true;
}
