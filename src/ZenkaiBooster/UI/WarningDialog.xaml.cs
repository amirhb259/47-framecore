using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ZenkaiBooster.Core;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.UI;

/// <summary>Modal consent dialog shown before any system change is made.</summary>
public partial class WarningDialog : Window
{
    public WarningDialog(BoosterConfig cfg)
    {
        InitializeComponent();
        ChangeList.ItemsSource = BuildChangeList(cfg);
        Header.MouseLeftButtonDown += Header_MouseLeftButtonDown;
        Loaded += (_, _) => AgreeBox.Focus();
    }

    /// <summary>
    /// Shows the dialog modally. Returns true only if the user ticked the consent box and pressed
    /// "ZUSTIMMEN &amp; STARTEN". Never throws.
    /// </summary>
    public static bool Confirm(Window owner, BoosterConfig cfg)
    {
        try
        {
            var dlg = new WarningDialog(cfg ?? new BoosterConfig());
            Rect? workArea = null;
            if (owner is not null && owner.IsLoaded && owner.IsVisible && owner.WindowState != WindowState.Minimized)
            {
                dlg.Owner = owner;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                workArea = GetWorkArea(owner);
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            dlg.FitInto(workArea);
            bool ok = dlg.ShowDialog() == true;
            Log.Info("UI", ok ? "Warnhinweis bestätigt – Zustimmung erteilt." : "Warnhinweis abgebrochen.");
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error("UI", "Warnhinweis konnte nicht angezeigt werden.", ex);
            return false;
        }
    }

    /// <summary>
    /// Human-readable German list of everything the session may change, derived from the config. In v2 the CPU, power and
    /// priority changes are no longer applied blindly: the Adaptive Core Engine tries them one at a time and keeps a change
    /// only when it measurably helps – the list therefore names every change that CAN happen.
    /// </summary>
    public static IReadOnlyList<string> BuildChangeList(BoosterConfig cfg)
    {
        var list = new List<string>();
        if (cfg.DisableRadeonChill)
            list.Add("Radeon Chill wird während der Sitzung deaktiviert (falls aktiv), damit kein Treiber-FPS-Limit greift.");
        // Exactly the services BackgroundManager.PauseServices would touch (config ∩ compiled allow-list).
        var services = BackgroundManager.GetEffectiveServicesToPause(cfg);
        if (services.Count > 0)
            list.Add("Hintergrunddienste mit Datenträger-/Netzwerklast (Updates, Downloads, Indizierung) werden für die Dauer der " +
                     "Sitzung angehalten und danach wieder gestartet (Auswahl aus: " + string.Join(", ", services) +
                     "; geschützte Dienste werden übersprungen, der Starttyp bleibt unverändert).");
        if (cfg.CloseOneDriveDuringSession)
            list.Add("OneDrive wird während der Sitzung beendet und danach neu gestartet.");

        if (cfg.EnableAdaptive)
        {
            list.Add("Adaptive Core Engine: Kernel-Analyse (ETW: Scheduler, Kontextwechsel, DPC/ISR) erkennt CPU-Engpässe und " +
                     "konkurrierende Hintergrundlast – rein lesend.");

            // Mirrors the candidate gating of the Adaptive Core Engine (Adaptive/AdaptiveCoreEngine.cs, PickCandidate) and of
            // the managers behind it: only changes the current configuration can actually produce are listed.
            var candidates = new List<string>();
            if (cfg.SwitchToHighPerformancePlan)
                candidates.Add(cfg.ForceMinProcessorState100
                    ? "Energieplan „Höchstleistung“ mit minimalem/maximalem Prozessorzustand 100 % (Netzbetrieb)"
                    : "Energieplan „Höchstleistung“");
            else if (cfg.ForceMinProcessorState100)
                candidates.Add("Minimaler/maximaler Prozessorzustand 100 % im aktiven Energieplan (Netzbetrieb)");
            string prio = cfg.GamePriority switch
            {
                "High" => "„Hoch“",
                "Normal" => "„Normal“",
                _ => "„Höher als normal“"
            };
            if (cfg.GamePriority != "Normal") candidates.Add($"Prozesspriorität {prio} für nanos world");
            if (cfg.SetGameHighQos) candidates.Add("Ausnahme von der Windows-Energiedrosselung (High-QoS) für nanos world");

            // Contender actions: DeprioritizeBackgroundProcesses gates "contender-ecoqos", UseCpuSetsForBackground gates
            // "contender-cpusets" (lead decision for v2.0.0).
            var contenderActions = new List<string>();
            if (cfg.DeprioritizeBackgroundProcesses)
                contenderActions.Add(BackgroundManager.EcoQosSupported
                    ? "Effizienzmodus (EcoQoS) und niedrigere Priorität"
                    : "niedrigere Priorität");
            if (cfg.UseCpuSetsForBackground)
            {
                // Same topology-aware plan the session would use (E-cores, the non-V-Cache CCD, the last CCD or the last N
                // logical processors) – the dialog names exactly what would be applied on this PC.
                BackgroundCpuSetPlan? plan = null;
                try { plan = CpuOptimizer.SelectBackgroundCpuSets(CpuOptimizer.QueryTopology(), cfg.BackgroundLogicalProcessorCount, cfg.TopologyAwareBackgroundCpuSets); }
                catch (Exception ex) { Log.Warn("UI", "CPU-Topologie für den Zustimmungsdialog nicht lesbar.", ex); }
                contenderActions.Add(plan is null
                    ? "Beschränkung auf wenige logische Prozessoren (CPU-Sets)"
                    : "Beschränkung per CPU-Sets: " + plan.Description);
            }
            if (contenderActions.Count > 0)
                candidates.Add(string.Join(" bzw. ", contenderActions) + " für Hintergrundprozesse, die dem Spiel messbar " +
                               "CPU-Zeit nehmen – geschützte Prozesse (System, Sicherheit, Anti-Cheat) sind ausgenommen");

            if (candidates.Count > 0)
                list.Add("Einzeln getestet und nur bei messbarem Vorteil beibehalten: " + string.Join("; ", candidates) +
                         ". Nicht hilfreiche Änderungen werden sofort zurückgesetzt.");
            else
                list.Add("Alle Optimierungen der Adaptive Core Engine sind in der Konfiguration abgeschaltet – Energieplan, " +
                         "Prioritäten und CPU-Zuordnung werden nicht verändert.");
        }
        else
        {
            list.Add("Kernel-Analyse (ETW: Scheduler, Kontextwechsel, DPC/ISR) nur zur Anzeige – rein lesend.");
            list.Add("Adaptive Core Engine ist deaktiviert – Energieplan, Prioritäten und CPU-Zuordnung werden nicht verändert.");
        }

        if (cfg.EnableCsvLog)
            list.Add("Leistungsdaten der Sitzung werden als CSV-Datei protokolliert.");
        list.Add("Frame-Messung per Windows-Ereignisablaufverfolgung (ETW) – rein lesend.");
        return list;
    }

    // ------------------------------------------------------------------ fit on small / highly scaled screens

    private Rect? _ownerWorkArea;

    /// <summary>
    /// Limits the dialog to the work area (e.g. 1080p at 150 % ≈ 690 DIP high): the explanation then scrolls while the
    /// consent box and the buttons stay visible. With an owner, the window is also kept inside that monitor's work area
    /// (CenterOwner alone may place a tall dialog partly above or below the screen).
    /// </summary>
    private void FitInto(Rect? ownerWorkArea)
    {
        try
        {
            Rect wa = ownerWorkArea ?? SystemParameters.WorkArea;
            if (wa.Width < 1 || wa.Height < 1) return;
            MaxHeight = wa.Height;
            Width = Math.Min(Width, wa.Width);
            _ownerWorkArea = ownerWorkArea;
            if (ownerWorkArea is not null)
            {
                Loaded += (_, _) => ClampIntoWorkArea();
                SizeChanged += (_, _) => ClampIntoWorkArea();
            }
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "Arbeitsbereich für den Warnhinweis nicht ermittelbar: " + ex.Message);
        }
    }

    private void ClampIntoWorkArea()
    {
        if (_ownerWorkArea is not Rect wa || ActualHeight <= 0 || ActualWidth <= 0) return;
        double top = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - ActualHeight));
        double left = Math.Max(wa.Left, Math.Min(Left, wa.Right - ActualWidth));
        if (!double.IsNaN(top) && Math.Abs(top - Top) > 0.5) Top = top;
        if (!double.IsNaN(left) && Math.Abs(left - Left) > 0.5) Left = left;
    }

    /// <summary>Work area (DIPs of the owner) of the monitor that shows <paramref name="owner"/>; null if unknown.</summary>
    private static Rect? GetWorkArea(Window owner)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(owner).Handle;
            if (hwnd == IntPtr.Zero) return null;
            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return null;
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return null;

            Matrix fromDevice = PresentationSource.FromVisual(owner)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            Point topLeft = fromDevice.Transform(new Point(info.rcWork.Left, info.rcWork.Top));
            Point bottomRight = fromDevice.Transform(new Point(info.rcWork.Right, info.rcWork.Bottom));
            var rect = new Rect(topLeft, bottomRight);
            return rect.Width >= 1 && rect.Height >= 1 ? rect : null;
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "Monitor-Arbeitsbereich nicht ermittelbar: " + ex.Message);
            return null;
        }
    }

    private static class NativeMethods
    {
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); }
        catch (InvalidOperationException) { /* mouse released before drag started */ }
    }

    private void AgreeBox_Changed(object sender, RoutedEventArgs e) => AcceptButton.IsEnabled = AgreeBox.IsChecked == true;

    private void AcceptButton_Click(object sender, RoutedEventArgs e)
    {
        if (AgreeBox.IsChecked != true) return;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
