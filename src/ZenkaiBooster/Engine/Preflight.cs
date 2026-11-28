using System.ComponentModel;
using System.Diagnostics;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using ZenkaiBooster.Hardware;
using ZenkaiBooster.Optimization;
using System.IO;

namespace ZenkaiBooster.Engine;

/// <summary>Read-only diagnostics shown before the boost starts. Takes ~1–2 s (GPU detection samples PDH) – call off the UI thread.</summary>
public static class Preflight
{
    private const string Src = "Preflight";
    public const string FixGpuPreference = "gpu-pref";

    public static IReadOnlyList<DiagnosticFinding> Run(GameProcessInfo game, GpuManager gpu, BoosterConfig cfg)
    {
        var findings = new List<DiagnosticFinding>();
        if (game == null || gpu == null || cfg == null)
        {
            findings.Add(new DiagnosticFinding("preflight-error", FindingSeverity.Warning, "Diagnose nicht möglich",
                "Interner Fehler: unvollständige Parameter für die Vorabprüfung.", null));
            return findings;
        }

        // ---- elevation
        Guard(findings, "elevation", () =>
        {
            if (!Elevation.IsElevated)
            {
                findings.Add(new DiagnosticFinding("elevation", FindingSeverity.Info, "Administratorrechte erforderlich",
                    "Für den Boost wird das Programm nach eurer Zustimmung mit Administratorrechten neu gestartet.", null));
            }
        });

        // ---- image path (needed for the GPU preference)
        string? imagePath = null;
        Guard(findings, "image-path", () =>
        {
            imagePath = ResolveImagePath(game);
            if (imagePath == null)
            {
                findings.Add(new DiagnosticFinding("image-path", FindingSeverity.Info, "Spielpfad nicht ermittelbar",
                    "Windows verweigert den Zugriff auf den Programmpfad (geschützter Prozess). Die GPU-Präferenz kann " +
                    "deshalb nicht geprüft werden. Abhilfe: Booster mit Administratorrechten starten oder unter " +
                    "Einstellungen → System → Anzeige → Grafik die NanosWorld-Win64-Shipping.exe manuell auf " +
                    "„Hohe Leistung“ setzen.", null));
            }
        });

        // ---- GPU adapter of the game + Windows GPU preference
        GpuAdapter? gameAdapter = null;
        IReadOnlyList<GpuAdapter> adapters = Array.Empty<GpuAdapter>();
        Guard(findings, "gpu-adapter", () =>
        {
            adapters = gpu.EnumerateAdapters() ?? Array.Empty<GpuAdapter>();
            int adapterCount = adapters.Select(a => a.Luid).Distinct().Count();
            // ADLX-corrected adapter list: false = only integrated graphics (APU / iGPU-only laptop), null = no adapter listed.
            bool? hasDedicated = adapters.Count == 0 ? null : adapters.Any(a => !a.IsIntegrated);
            gameAdapter = gpu.DetectGameAdapter(game.Pid);

            if (hasDedicated == false)
            {
                var names = string.Join(", ", adapters.Select(a => $"„{a.Name}“").Distinct());
                findings.Add(new DiagnosticFinding("igpu-only", FindingSeverity.Warning, "Nur integrierte Grafik",
                    $"Es wurde keine dedizierte Grafikkarte gefunden – nanos world läuft auf der integrierten Grafik ({names}). " +
                    "Die GPU ist hier fast immer der Engpass: niedrige Grafikeinstellungen, eine geringere Auflösung oder " +
                    "Upscaling bringen am meisten FPS. Integrierte Grafik nutzt den Arbeitsspeicher als Grafikspeicher, daher " +
                    "helfen auch Dual-Channel-RAM und das Schließen speicherintensiver Programme.", null));
            }

            GpuPreference? pref = null;
            if (imagePath != null) pref = gpu.GetGpuPreference(imagePath);
            string? fix = imagePath != null ? FixGpuPreference : null;
            bool criticalShown = false;

            if (gameAdapter == null)
            {
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Info, "Grafikkarte des Spiels noch unbekannt",
                    "Das Spiel erzeugt noch keine 3D-Last (z. B. im Ladebildschirm). Die Prüfung wird während des Boosts wiederholt.",
                    null));
            }
            else if (gameAdapter.IsIntegrated && hasDedicated == false)
            {
                // No dedicated GPU to switch to – nothing is wrong with the adapter choice ("igpu-only" explains it).
            }
            else if (gameAdapter.IsIntegrated)
            {
                criticalShown = true;
                string detail = $"nanos world rendert auf „{gameAdapter.Name}“ (integrierte Grafik) statt auf der dedizierten " +
                                "Grafikkarte. Das kostet massiv FPS. ";
                detail += pref == GpuPreference.HighPerformance
                    ? "Die GPU-Präferenz steht bereits auf „Hohe Leistung“ – bitte das Spiel neu starten. Falls es weiterhin " +
                      "auf der iGPU läuft: Monitor am Anschluss der Grafikkarte (nicht am Mainboard) anschließen."
                    : fix != null
                        ? "„Beheben“ setzt die Windows-GPU-Präferenz auf „Hohe Leistung“ (wirkt nach einem Neustart des Spiels). " +
                          "Prüft außerdem, ob der Monitor an der Grafikkarte und nicht am Mainboard angeschlossen ist."
                        : "Setzt unter Einstellungen → System → Anzeige → Grafik das Spiel auf „Hohe Leistung“ und startet es neu.";
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Critical, "Spiel läuft auf der iGPU",
                    detail, fix));
            }
            else
            {
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Ok, "Richtige Grafikkarte",
                    $"nanos world rendert auf „{gameAdapter.Name}“ ({gameAdapter.DedicatedVideoMemoryBytes / (1024 * 1024)} MB VRAM).",
                    null));
            }

            if (adapterCount > 1 && pref != null && !criticalShown)
            {
                if (pref == GpuPreference.HighPerformance)
                {
                    findings.Add(new DiagnosticFinding("gpu-preference", FindingSeverity.Ok, "GPU-Präferenz: Hohe Leistung",
                        "Windows weist dem Spiel die leistungsstärkste Grafikkarte zu.", null));
                }
                else
                {
                    findings.Add(new DiagnosticFinding("gpu-preference", FindingSeverity.Warning, "GPU-Präferenz nicht auf „Hohe Leistung“",
                        $"Es sind {adapterCount} Grafikadapter vorhanden (inkl. iGPU), die Windows-Grafikeinstellung für das Spiel ist " +
                        $"„{PreferenceText(pref.Value)}“. Windows könnte die iGPU wählen. „Beheben“ setzt „Hohe Leistung“ " +
                        "(wirkt nach einem Neustart des Spiels).", fix));
                }
            }
        });

        // ---- power plan
        Guard(findings, "power-plan", () =>
        {
            Guid? scheme = PowerManager.GetActiveScheme();
            if (scheme == null)
            {
                findings.Add(new DiagnosticFinding("power-plan", FindingSeverity.Info, "Energiesparplan unbekannt",
                    "Der aktive Energiesparplan konnte nicht gelesen werden.", null));
                return;
            }
            string name = PowerManager.GetSchemeName(scheme.Value);
            if (string.IsNullOrWhiteSpace(name)) name = scheme.Value.ToString();

            // Same rule as PowerManager.SwitchToHighPerformance, so the preview never promises a switch that is not made.
            // v2: the plan is no longer switched blindly at session start – the Adaptive Core Engine tries it as an
            // experiment and keeps it only when it measurably helps.
            bool isFast = PowerManager.IsAlreadyHighPerformance(scheme.Value);
            var plan = isFast ? default : PowerManager.Plan(cfg);
            string missing = cfg.SwitchToHighPerformancePlan && plan.HighPerformanceExists == false
                ? "Der Energiesparplan „Höchstleistung“ ist auf diesem System nicht vorhanden – es wird nicht umgeschaltet. "
                : "";
            string detail;
            if (isFast)
                detail = "Bereits ein Hochleistungsplan aktiv.";
            else if (!cfg.SwitchToHighPerformancePlan && !cfg.ForceMinProcessorState100)
                detail = "Änderungen am Energiesparplan sind in der Konfiguration deaktiviert.";
            else if (!cfg.EnableAdaptive)
                detail = "Der Adaptive Core ist deaktiviert – der Energiesparplan bleibt während des Boosts unverändert.";
            else if (plan.SwitchScheme)
                detail = "Der Adaptive Core testet während des Boosts „Höchstleistung“ und behält ihn nur bei messbarem " +
                         "Vorteil; nach dem Boost wird der ursprüngliche Plan wiederhergestellt.";
            else if (plan.ProcessorStates)
                detail = missing + "Der Adaptive Core testet während des Boosts minimalen/maximalen Prozessorzustand 100 % " +
                         "(Netzbetrieb) im aktiven Plan und behält das nur bei messbarem Vorteil; nach dem Boost werden die " +
                         "ursprünglichen Werte wiederhergestellt.";
            else
                detail = missing + "Am aktiven Energiesparplan wird nichts geändert.";
            // Same rule as the Adaptive Core Engine: no power-plan experiment while on battery.
            if (!isFast && cfg.EnableAdaptive && plan.Any && HardwareDetector.ReadPowerSource().Source == PowerSource.Battery)
                detail = missing + "Akkubetrieb: Der Adaptive Core ändert den Energiesparplan nicht, solange das Netzteil getrennt " +
                         "ist – nach dem Anschließen wird die Änderung als Experiment getestet.";
            findings.Add(new DiagnosticFinding("power-plan", isFast ? FindingSeverity.Ok : FindingSeverity.Info,
                $"Aktiver Energiesparplan: {name}", detail, null));
        });

        // ---- this PC's hardware (laptop on battery, RAM, hybrid CPU on Windows 10, game on an HDD)
        Guard(findings, "hardware", () => AddHardwareFindings(findings, imagePath));

        // ---- NVIDIA telemetry (NVML) – only relevant when an NVIDIA GPU is present
        Guard(findings, "nvml", () =>
        {
            if (!adapters.Any(a => a.VendorId == Dxgi.VendorNvidia) || gpu.NvmlAvailable) return;
            findings.Add(new DiagnosticFinding("nvml", FindingSeverity.Info, "NVIDIA-Telemetrie nicht verfügbar",
                "Die NVIDIA Management Library (nvml.dll, Teil des NVIDIA-Treibers) konnte nicht geladen werden. GPU-Auslastung " +
                "und Grafikspeicher werden über die Windows-Leistungsindikatoren gelesen (ohne Takt, Temperatur und Leistungsaufnahme).",
                null));
        });

        // ---- AMD driver settings (Chill / FRTC) via ADLX telemetry – only relevant when an AMD GPU is present
        Guard(findings, "adlx", () =>
        {
            if (adapters.Count > 0 && !adapters.Any(a => a.VendorId == Dxgi.VendorAmd)) return;
            if (!gpu.AdlxAvailable)
            {
                findings.Add(new DiagnosticFinding("adlx", FindingSeverity.Info, "AMD ADLX nicht verfügbar",
                    "Radeon-Treibereinstellungen (Chill, FPS-Limit) können nicht geprüft oder angepasst werden. " +
                    "GPU-Werte werden über die Windows-Leistungsindikatoren gelesen (ohne Takt/Temperatur).", null));
                return;
            }

            var t = gpu.ReadTelemetry(gameAdapter) ?? GpuTelemetry.None;
            if (t.ChillEnabled == true)
            {
                findings.Add(new DiagnosticFinding("radeon-chill", FindingSeverity.Info, "Radeon Chill aktiv",
                    cfg.DisableRadeonChill
                        ? "Chill senkt die FPS dynamisch. Wird während des Boosts deaktiviert und danach wieder eingeschaltet."
                        : "Chill senkt die FPS dynamisch. Das Deaktivieren ist in der Konfiguration ausgeschaltet – ggf. in AMD Adrenalin abschalten.",
                    null));
            }
            if (t.FrtcEnabled == true)
            {
                string cap = t.FrtcMaxFps is int fps and > 0 ? fps.ToString() : "?";
                findings.Add(new DiagnosticFinding("frtc", FindingSeverity.Warning, $"FPS-Limit im Treiber aktiv: {cap}",
                    "Frame Rate Target Control (AMD Adrenalin) begrenzt die Bildrate. Der Booster ändert diese Einstellung nicht – " +
                    "bei Bedarf in AMD Adrenalin → Gaming → Grafik deaktivieren oder erhöhen.", null));
            }
        });

        return findings;
    }

    /// <summary>Facts about this PC that limit performance and that the booster cannot change (no fix actions).</summary>
    private static void AddHardwareFindings(List<DiagnosticFinding> findings, string? gameImagePath)
    {
        HardwareProfile hw = HardwareDetector.Current;

        // Live value – the cached profile may be older than the last plug/unplug.
        PowerSourceInfo power = HardwareDetector.ReadPowerSource();
        if (power.Source == PowerSource.Battery)
        {
            string pct = power.BatteryPercent is { } p ? $" ({p} % Akku)" : "";
            string saver = power.BatterySaver == true ? " Der Windows-Energiesparmodus ist zusätzlich aktiv." : "";
            findings.Add(new DiagnosticFinding("battery", FindingSeverity.Warning,
                (hw.Platform.FormFactor == FormFactor.Laptop ? "Laptop im Akkubetrieb" : "Akkubetrieb") + pct,
                "Im Akkubetrieb begrenzen Windows und der Hersteller die Leistung von CPU und Grafikkarte deutlich." + saver +
                " Für volle Leistung das Netzteil anschließen. Am Energiesparplan nimmt der Booster im Akkubetrieb keine Änderungen vor.",
                null));
        }

        if (hw.Memory.InstalledOrModuleBytes is { } ram && ram < 16L * 1024 * 1024 * 1024)
        {
            bool veryLow = ram < 8L * 1024 * 1024 * 1024;
            findings.Add(new DiagnosticFinding("ram-low", veryLow ? FindingSeverity.Warning : FindingSeverity.Info,
                $"{HardwareDetector.Gb(ram)} Arbeitsspeicher (weniger als 16 GB)",
                "Bei großen Servern und Maps muss Windows mit wenig RAM eher auf den Datenträger auslagern – das verursacht " +
                "Nachladeruckler. Speicherintensive Programme (z. B. Browser mit vielen Tabs) vor dem Spielen schließen.", null));
        }

        if (hw.Cpu.IsHybrid == true && hw.Os.IsWindows11 == false)
        {
            string split = hw.Cpu.PerformanceCores is { } pc && hw.Cpu.EfficiencyCores is { } ec ? $" ({pc} P + {ec} E)" : "";
            findings.Add(new DiagnosticFinding("hybrid-win10", FindingSeverity.Warning, "Hybrid-CPU unter Windows 10",
                $"Dieser Prozessor hat Leistungs- und Effizienzkerne{split}. Windows 10 unterstützt die Thread-Zuweisung für " +
                "solche CPUs (Intel Thread Director) nicht und kann Spiel-Threads auf Effizienzkerne legen. Windows 11 verteilt " +
                "Threads auf Hybrid-CPUs gezielt.", null));
        }

        if (gameImagePath != null)
        {
            StorageInfo st = HardwareDetector.GetStorageForPath(gameImagePath);
            if (st.Kind == StorageKind.Hdd)
            {
                findings.Add(new DiagnosticFinding("game-hdd", FindingSeverity.Warning, "Spiel auf einer Festplatte (HDD)",
                    "nanos world ist auf einer Festplatte mit drehenden Scheiben installiert" +
                    (st.Model != null ? $" ({st.Model})" : "") + ". Maps und Assets laden dadurch deutlich langsamer, beim " +
                    "Nachladen während des Spiels entstehen Ruckler. Eine SSD beseitigt das – in Steam: nanos world → " +
                    "Eigenschaften → Installierte Dateien → Installationsordner verschieben.", null));
            }
        }
    }

    public static bool ExecuteFix(string fixActionId, GameProcessInfo game, GpuManager gpu)
    {
        try
        {
            if (game == null || gpu == null) return false;
            switch (fixActionId)
            {
                case FixGpuPreference:
                    string? path = ResolveImagePath(game);
                    if (path == null)
                    {
                        Log.Warn(Src, "GPU-Präferenz kann nicht gesetzt werden: Spielpfad unbekannt.");
                        return false;
                    }
                    bool ok = gpu.SetHighPerformancePreference(path);
                    if (ok) Log.Info(Src, $"GPU-Präferenz „Hohe Leistung“ gesetzt für {path} (wirkt nach Neustart des Spiels).");
                    else Log.Warn(Src, $"GPU-Präferenz konnte nicht gesetzt werden für {path}.");
                    return ok;
                default:
                    Log.Warn(Src, $"Unbekannte Fix-Aktion: '{fixActionId}'");
                    return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Fix-Aktion '{fixActionId}' fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>
    /// The single image-path resolver used by Run (to decide whether the "gpu-pref" fix is offered) and by ExecuteFix /
    /// the UI (to apply it), so an offered fix is always executable with the same path:
    /// detector value → fresh QueryFullProcessImageName with PROCESS_QUERY_LIMITED_INFORMATION (we might be elevated
    /// now, or the detector's single attempt failed transiently) → Process.MainModule. Null when protected or gone.
    /// </summary>
    public static string? ResolveImagePath(GameProcessInfo game)
    {
        if (game == null) return null;
        if (!string.IsNullOrWhiteSpace(game.ImagePath)) return game.ImagePath;
        if (!GameDetector.IsProcessAlive(game)) return null;

        string? path = GameDetector.TryGetImagePath(game.Pid);
        // Guard against pid reuse between the liveness check and the query.
        if (!string.IsNullOrWhiteSpace(path) && GameDetector.IsProcessAlive(game)) return path;

        try
        {
            using var p = Process.GetProcessById(game.Pid);
            path = p.MainModule?.FileName;
            // Guard against pid reuse between the checks.
            if (!string.IsNullOrWhiteSpace(path) && GameDetector.IsProcessAlive(game)) return path;
        }
        catch (Win32Exception ex)
        {
            Log.Debug(Src, $"MainModule für PID {game.Pid} nicht lesbar (Win32 {ex.NativeErrorCode}).");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Log.Debug(Src, $"MainModule für PID {game.Pid} nicht verfügbar: {ex.Message}");
        }
        return null;
    }

    private static string PreferenceText(GpuPreference p) => p switch
    {
        GpuPreference.HighPerformance => "Hohe Leistung",
        GpuPreference.PowerSaving => "Energiesparmodus",
        GpuPreference.LetWindowsDecide => "Windows entscheiden lassen",
        _ => "nicht festgelegt"
    };

    private static void Guard(List<DiagnosticFinding> findings, string id, Action check)
    {
        try { check(); }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Prüfung '{id}' fehlgeschlagen", ex);
            findings.Add(new DiagnosticFinding(id + "-error", FindingSeverity.Info, "Prüfung nicht möglich",
                $"Die Prüfung „{id}“ ist fehlgeschlagen: {ex.Message}", null));
        }
    }
}
