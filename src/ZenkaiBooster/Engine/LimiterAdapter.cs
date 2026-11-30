using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Engine;

/// <summary>Bridges the vendor frame-limiter backends (ZenkaiBooster.Gpu) to the engine's <see cref="ILimiterControl"/>.</summary>
internal static class LimiterAdapter
{
    public static ILimiterControl? Create(BoosterConfig cfg, GpuAdapter adapter, string gameExeName) => null;

    public static IEnumerable<IRestoreHandler> RestoreHandlers() => Array.Empty<IRestoreHandler>();
}
