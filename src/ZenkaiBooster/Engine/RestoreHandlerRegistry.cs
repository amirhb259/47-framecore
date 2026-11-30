using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Engine;

/// <summary>
/// Builds the complete set of restore handlers. Used by the boost session, the crash recovery at start-up,
/// the emergency restore, <c>--restore-all</c> and the watchdog process – so it must work without any prior
/// initialization (a fresh process that only has the journal). Every journal kind must be served by the
/// <c>CreateRestoreHandlers()</c> of one of the managers collected here; the Adaptive Core Engine only journals through
/// PowerManager / CpuOptimizer / BackgroundManager and therefore needs no own entry.
/// </summary>
public static class RestoreHandlerRegistry
{
    private const string Src = "RestoreRegistry";

    private static readonly string[] AllKinds =
    {
        ChangeKinds.PowerScheme, ChangeKinds.PowerSettingValue, ChangeKinds.ServiceStopped, ChangeKinds.ProcessPriority,
        ChangeKinds.ProcessPowerThrottling, ChangeKinds.ThreadPowerThrottling, ChangeKinds.ProcessDefaultCpuSets,
        ChangeKinds.ProcessClosed, ChangeKinds.RegistryValue, ChangeKinds.AdlxChill, ChangeKinds.ProcessMemoryPriority,
        ChangeKinds.EliteGpuPriority, ChangeKinds.EliteCpuSets, ChangeKinds.ElitePowerSetting,
        ChangeKinds.AdlxFrtc, ChangeKinds.NvDrsFrameLimit, ChangeKinds.IgclFrameLimit
    };

    public static IReadOnlyList<IRestoreHandler> CreateAll(BoosterConfig cfg)
    {
        cfg ??= new BoosterConfig();
        var collected = new List<IRestoreHandler>();

        Collect(collected, "PowerManager", () => new PowerManager(cfg).CreateRestoreHandlers());

        CpuOptimizer? cpu = null;
        Collect(collected, "CpuOptimizer", () =>
        {
            cpu = new CpuOptimizer(cfg);
            return cpu.CreateRestoreHandlers();
        });

        if (cpu != null)
        {
            var cpuRef = cpu;
            Collect(collected, "BackgroundManager", () => new BackgroundManager(cfg, cpuRef).CreateRestoreHandlers());
        }
        else
        {
            Log.Error(Src, "BackgroundManager-Handler fehlen, weil CpuOptimizer nicht erstellt werden konnte.");
        }

        // Created WITHOUT Initialize(): the AdlxChill handler initializes ADLX lazily when it is actually needed.
        // The instance is intentionally not disposed here because its handlers may hold on to it; an
        // uninitialized GpuManager owns no native resources.
        Collect(collected, "GpuManager", () => new GpuManager(cfg).CreateRestoreHandlers());

        // ELITE SYSTEM MODE: static handlers, no instance state needed (watchdog / recovery / --restore-all).
        Collect(collected, "EliteSystemMode", () => ZenkaiBooster.Elite.EliteSystemMode.CreateHandlers());

        // Driver FPS limiter (ADLX FRTC / NVAPI DRS / IGCL): stateless handlers, native libraries loaded on demand.
        Collect(collected, "FrameLimiter", FrameLimiterFactory.CreateAllRestoreHandlers);

        // Exactly one handler per kind – the coordinator dispatches by Kind.
        var result = new List<IRestoreHandler>(collected.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in collected)
        {
            string kind;
            try { kind = h.Kind; }
            catch (Exception ex)
            {
                Log.Error(Src, $"Handler {h.GetType().Name} liefert keinen Kind-Wert – ignoriert.", ex);
                continue;
            }

            if (string.IsNullOrEmpty(kind))
            {
                Log.Error(Src, $"Handler {h.GetType().Name} hat einen leeren Kind-Wert – ignoriert.");
                continue;
            }
            if (!seen.Add(kind))
            {
                Log.Error(Src, $"Doppelter Restore-Handler für '{kind}' ({h.GetType().FullName}) – nur der erste wird verwendet.");
                continue;
            }
            result.Add(h);
        }

        foreach (var kind in AllKinds)
        {
            if (!seen.Contains(kind))
                Log.Warn(Src, $"Kein Restore-Handler für '{kind}' registriert – solche Journal-Einträge bleiben erhalten.");
        }

        Log.Debug(Src, $"{result.Count} Restore-Handler registriert: {string.Join(", ", result.Select(h => h.Kind))}");
        return result;
    }

    private static void Collect(List<IRestoreHandler> target, string module, Func<IEnumerable<IRestoreHandler>?> factory)
    {
        try
        {
            var handlers = factory();
            if (handlers == null)
            {
                Log.Error(Src, $"{module} lieferte keine Restore-Handler.");
                return;
            }
            foreach (var h in handlers)
            {
                if (h != null) target.Add(h);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Restore-Handler von {module} konnten nicht erstellt werden.", ex);
        }
    }
}
