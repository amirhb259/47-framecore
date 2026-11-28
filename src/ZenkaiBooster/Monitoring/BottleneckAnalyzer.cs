using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>Rule-based bottleneck verdict with a German explanation. Pure function, never throws.</summary>
public static class BottleneckAnalyzer
{
    private const double GpuBoundUtil = 92;
    private const double GpuLowUtil = 80;
    private const double GameThreadSaturated = 85;
    private const double CpuBoundTotal = 90;
    private const double BackgroundHigh = 15;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <param name="dedicatedGpuPresent">
    /// False on PCs with only integrated graphics: rendering on the iGPU is then not a wrong-GPU problem.
    /// </param>
    public static (Bottleneck Verdict, string Text) Analyze(FrameStats? frames, CpuTelemetry? cpu, GpuTelemetry? gpu, GpuAdapter? gameAdapter,
        bool dedicatedGpuPresent = true)
    {
        try
        {
            return AnalyzeCore(frames, cpu, gpu, gameAdapter, dedicatedGpuPresent);
        }
        catch (Exception ex)
        {
            Log.Warn("Bottleneck", "Analyse fehlgeschlagen", ex);
            return (Bottleneck.Unknown, "Analyse nicht möglich.");
        }
    }

    private static (Bottleneck, string) AnalyzeCore(FrameStats? frames, CpuTelemetry? cpu, GpuTelemetry? gpu, GpuAdapter? gameAdapter,
        bool dedicatedGpuPresent)
    {
        // 1) Wrong adapter beats everything – no other tuning matters while the iGPU renders although a dedicated GPU exists.
        if (gameAdapter?.IsIntegrated == true && dedicatedGpuPresent)
        {
            return (Bottleneck.WrongGpu,
                $"KRITISCH: Spiel läuft auf der iGPU ({gameAdapter.Name}) statt auf der dedizierten Grafikkarte. " +
                "Grafikeinstellung auf „Hohe Leistung“ setzen und das Spiel neu starten.");
        }

        if (frames == null || frames.SampleCount < 2 || frames.Fps <= 0)
            return (Bottleneck.Unknown, "Keine Frame-Daten – warte auf Bilder vom Spiel …");

        double fps = frames.Fps;
        double? gpuUtil = gpu is { Available: true } ? gpu.UtilizationPercent : null;
        bool gpuNotBusy = gpuUtil is null || gpuUtil < GpuLowUtil; // unknown GPU load does not veto CPU verdicts

        // 2) Driver frame cap (FRTC) reached
        if (gpu?.FrtcEnabled == true && gpu.FrtcMaxFps is > 0)
        {
            int cap = gpu.FrtcMaxFps.Value;
            double tolerance = Math.Max(2.0, cap * 0.05);
            if (fps >= cap - tolerance)
            {
                return (Bottleneck.FrameCapped,
                    $"FPS durch Treiber-Limit (FRTC) auf {cap} begrenzt – {F0(fps)} FPS erreicht. " +
                    "Für mehr FPS das Limit in der Radeon-Software anheben oder deaktivieren.");
            }
        }

        // 3) GPU saturated
        if (gpuUtil >= GpuBoundUtil)
        {
            return (Bottleneck.GpuBound,
                $"GPU-limitiert ({F0(gpuUtil.Value)} % Auslastung) – die Grafikkarte ist voll ausgelastet. " +
                "Mehr FPS nur über niedrigere Grafikeinstellungen/Auflösung oder Upscaling (FSR, DLSS, XeSS).");
        }

        if (cpu != null)
        {
            // 4) single game thread saturated while the GPU waits
            if (cpu.HottestGameThreadPercent >= GameThreadSaturated && gpuNotBusy)
            {
                return (Bottleneck.CpuGameThreadBound,
                    $"Engine/Game-Thread limitiert – typisch für Server-Skripte/Lua, viele Entities " +
                    $"(Thread {cpu.HottestGameThreadId} bei {F0(cpu.HottestGameThreadPercent)} % eines Kerns{GpuSuffix(gpuUtil)}).");
            }

            // 5) whole CPU saturated
            if (cpu.TotalPercent >= CpuBoundTotal)
            {
                return (Bottleneck.CpuBound,
                    $"CPU-limitiert – Gesamtauslastung {F0(cpu.TotalPercent)} % " +
                    $"(Spiel {F0(cpu.GameProcessPercent)} %, Hintergrund {F0(cpu.BackgroundPercent)} %).");
            }

            // 6) background processes steal CPU time
            if (cpu.BackgroundPercent >= BackgroundHigh && gpuNotBusy)
            {
                return (Bottleneck.BackgroundLoad,
                    $"Hohe Hintergrundlast ({F0(cpu.BackgroundPercent)} % CPU außerhalb des Spiels{GpuSuffix(gpuUtil)}) – " +
                    "andere Programme bremsen das Spiel.");
            }
        }

        // 7) nothing stands out
        string detail = gpuUtil is null ? "" : $" GPU {F0(gpuUtil.Value)} %";
        if (cpu != null) detail += $"{(detail.Length > 0 ? "," : "")} CPU {F0(cpu.TotalPercent)} %";
        return (Bottleneck.Balanced,
            $"Ausgeglichen – {F0(fps)} FPS, 1 % Low {F0(frames.OnePercentLowFps)} FPS.{(detail.Length > 0 ? detail + "." : "")}");
    }

    private static string GpuSuffix(double? gpuUtil) => gpuUtil is null ? "" : $", GPU nur {F0(gpuUtil.Value)} %";

    private static string F0(double v) => v.ToString("0", De);
}
