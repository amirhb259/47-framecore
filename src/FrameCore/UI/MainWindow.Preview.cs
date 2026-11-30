#if DEBUG
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// DEBUG-only design preview:
/// <c>ZB_UI_PREVIEW=ready|boost|adaptive|details|restoring|error|update|update-dl|update-error|toast|toast-error|settings|sysprofile|elite|notes|consent|editor</c>
/// (combinable with '+', e.g. <c>boost+update</c>). The update states are rendered from a stand-in object with the same
/// bindable surface as UpdateViewModel, because the real updater cannot be put into those states without a release.
/// Not compiled in Release builds.
/// </summary>
public partial class MainWindow
{
    /// <summary><c>ZB_UI_BINDTRACE=&lt;file&gt;</c>: writes WPF binding errors to that file (bindings are created in
    /// InitializeComponent, so the listener is attached before the first window is built).</summary>
    static MainWindow()
    {
        string? path = Environment.GetEnvironmentVariable("ZB_UI_BINDTRACE");
        if (string.IsNullOrWhiteSpace(path)) return;
        var source = System.Diagnostics.PresentationTraceSources.DataBindingSource;
        source.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(path) { TraceOutputOptions = System.Diagnostics.TraceOptions.None });
        source.Switch.Level = System.Diagnostics.SourceLevels.Warning;
        System.Diagnostics.Trace.AutoFlush = true;
        source.TraceEvent(System.Diagnostics.TraceEventType.Warning, 0, "binding trace active");
        source.Flush();
    }

    /// <summary>
    /// <c>ZB_UI_SNAPSHOT=&lt;png&gt;</c> (optional <c>ZB_UI_SNAPSHOT_DELAY</c> ms, default 2500): renders the window into a PNG
    /// at the monitor DPI after the delay and exits. Used to produce README screenshots and to review layouts.
    /// </summary>
    private void ScheduleSnapshotFromEnvironment()
    {
        string? path = Environment.GetEnvironmentVariable("ZB_UI_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(path)) return;
        int delay = int.TryParse(Environment.GetEnvironmentVariable("ZB_UI_SNAPSHOT_DELAY"), out int d) ? d : 2500;
        string? size = Environment.GetEnvironmentVariable("ZB_UI_SIZE");
        if (size?.Split('x') is [var sw, var sh] && double.TryParse(sw, out double w0) && double.TryParse(sh, out double h0))
            // also below the minimum size: layout review of small / highly scaled screens (FitToWorkArea lowers it there too)
            Loaded += (_, _) => { MaxHeight = double.PositiveInfinity; MinWidth = Math.Min(MinWidth, w0); MinHeight = Math.Min(MinHeight, h0); Width = w0; Height = h0; };
        Loaded += (_, _) =>
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    RenderToPng(this, path);
                    // Open dialogs (consent / Elite confirmation) are rendered next to it: <name>-dialog.png
                    int n = 0;
                    foreach (Window win in Application.Current.Windows)
                    {
                        if (ReferenceEquals(win, this) || !win.IsVisible || win.Content is not FrameworkElement) continue;
                        string suffix = n++ == 0 ? "-dialog" : "-dialog" + n;
                        RenderToPng(win, System.IO.Path.ChangeExtension(path, null) + suffix + ".png");
                    }
                }
                catch (Exception ex) { Core.Log.Warn("UI", "Snapshot fehlgeschlagen.", ex); }
                Environment.Exit(0);
            };
            timer.Start();
        };
    }

    /// <summary>Elite readiness as on an 8-core X3D desktop whose power plan is already tuned (the real dev machine).</summary>
    private static Elite.EliteReadiness SampleEliteReadiness()
    {
        var list = new List<Elite.EliteMeasure>
        {
            new(Elite.EliteSystemMode.GpuPriorityId, "GPU-Scheduling-Priorität „Hoch“",
                "Der GPU-Scheduler bevorzugt die Befehle von nanos world gegenüber anderen Programmen, die gleichzeitig die GPU nutzen.", true, null),
            new(Elite.EliteSystemMode.CorePartitionId, "Kern-Aufteilung Spiel ↔ System",
                "Interrupt-Reserve: 2 physische Kerne (4 logische Prozessoren) für aktive Hintergrundprozesse; nanos world auf den übrigen 12.", true, null),
            new(Elite.EliteSystemMode.CpuPowerId, "Prozessor-Energieverwaltung (Netzbetrieb)", "", false, "Bereits optimal eingestellt."),
        };
        foreach (var (id, name, reason) in Elite.EliteSystemMode.NotAppliedByDesign) list.Add(new(id, name, "", false, reason));
        return new Elite.EliteReadiness(null, list);
    }

    private static void RenderToPng(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);
        // ZB_UI_SNAPSHOT_SCALE=2: vector UI rendered at twice the resolution (sharp README screenshots on HiDPI screens).
        double s = double.TryParse(Environment.GetEnvironmentVariable("ZB_UI_SNAPSHOT_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sc) && sc is >= 1 and <= 4 ? sc : 1;
        // Render() applies the element's offset (dialog shadow margin) – size the bitmap to include it.
        var m = root.Margin;
        int w = (int)Math.Round((root.ActualWidth + m.Left + m.Right) * dpi.DpiScaleX * s);
        int h = (int)Math.Round((root.ActualHeight + m.Top + m.Bottom) * dpi.DpiScaleY * s);
        var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX * s, dpi.PixelsPerInchY * s, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    private void ApplyDesignPreviewFromEnvironment()
    {
        ScheduleSnapshotFromEnvironment();
        ScheduleSettingsSelfTest();
        ScheduleOnboardingSelfTest();
        ScheduleZeroWasteSelfTest();
        ScheduleEmergencySelfTest();
        string? theme = Environment.GetEnvironmentVariable("ZB_UI_THEME");
        if (!string.IsNullOrWhiteSpace(theme)) ThemeManager.Apply(theme, Environment.GetEnvironmentVariable("ZB_UI_ACCENT"));
        string? raw = Environment.GetEnvironmentVariable("ZB_UI_PREVIEW");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var modes = new HashSet<string>(raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        bool boost = modes.Contains("boost") || modes.Contains("adaptive") || modes.Contains("details");
        _vm.ApplyDesignPreview(ready: modes.Contains("ready"), boost: boost);
        // "adaptive": Details page with the Adaptive Core section open; "details": Details page with every section open.
        if (modes.Contains("adaptive")) Loaded += (_, _) => ShowDetailsSection("SectionAdaptive");
        if (modes.Contains("details"))
            Loaded += (_, _) =>
            {
                foreach (var name in new[] { "SectionStability", "SectionHardware", "SectionAdaptive", "SectionLog" })
                    if (FindName(name) is System.Windows.Controls.Expander x) x.IsExpanded = true;
                DetailsTab.IsChecked = true;
            };
        // ZB_UI_DETAILS_SCROLL=<dip>: scrolls the Details page (layout review of the lower sections).
        if (double.TryParse(Environment.GetEnvironmentVariable("ZB_UI_DETAILS_SCROLL"), out double scroll))
            Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => DetailsPage.ScrollToVerticalOffset(scroll)));
        if (modes.Contains("notes"))
        {
            // Reproduces the "Aktive Optimierungen" state with nothing kept but plan notes (GPU-bound) – the overlap case.
            _vm.PreviewAdaptiveOverride = NotesStatus();
        }

        static Core.AdaptiveCoreStatus NotesStatus() => new Core.AdaptiveCoreStatus("Überwachung – GPU-limitiert", null,
                Array.Empty<Core.ExperimentRecord>(), Array.Empty<string>())
            {
                PlanNotes = new[]
                {
                    "GPU-limitiert – CPU-seitige Änderungen bringen hier nichts; Grafikeinstellungen, Auflösung oder Upscaling entscheiden.",
                    "RAM-Druck: Hintergrundprogramme erhalten testweise eine niedrigere Speicherpriorität – RAM wird nie „bereinigt“."
                }
            };
        if (modes.Contains("restoring")) _vm.ApplyDesignPreviewState("restoring");
        if (modes.Contains("error")) _vm.ApplyDesignPreviewState("error");
        if (modes.Contains("consent"))
        {
            // Shows the real consent dialog; its result is only logged – the preview never starts a boost.
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                Core.Log.Info("UI", "Design-Vorschau: Zustimmungsdialog → " + WarningDialog.Confirm(this, App.Config, out _))));
        }
        if (modes.Contains("elite"))
        {
            // Shows the real unified start dialog; its result is only logged.
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                Core.Log.Info("UI", "Design-Vorschau: Startdialog → " + WarningDialog.Confirm(this, new Core.BoosterConfig(), out bool lim) + ", Limiter " + lim)));
        }
        if (modes.Contains("sysprofile")) _vm.IsSystemProfileOpen = true;
        if (modes.Contains("settings"))
            Loaded += (_, _) =>
            {
                _vm.SettingsTab = Environment.GetEnvironmentVariable("ZB_UI_SETTINGS_TAB") ?? MainViewModel.TabGeneral;
                _vm.IsLicenseExpanded = Environment.GetEnvironmentVariable("ZB_UI_LICENSE_EXPANDED") == "1";
                _vm.IsSettingsOpen = true;
            };
        // ZB_UI_THEME_SWITCH=<id>: switches the theme 1.2 s after start through the real settings command (live switch test).
        string? switchTo = Environment.GetEnvironmentVariable("ZB_UI_THEME_SWITCH");
        if (!string.IsNullOrWhiteSpace(switchTo))
        {
            var switchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            switchTimer.Tick += (_, _) => { switchTimer.Stop(); _vm.SelectThemeCommand.Execute(switchTo); };
            Loaded += (_, _) => switchTimer.Start();
        }
        if (modes.Contains("editor")) Loaded += (_, _) => { _vm.OverlayEditor.IsOpen = true; _vm.OverlayEditor.UseDemoMonitors(); };
        if (modes.Contains("desktop-overlay")) Loaded += (_, _) => _vm.Overlay.DesktopPreview = true;
        if (modes.Contains("toast")) _vm.ShowPreviewToast(error: false);
        if (modes.Contains("toast-error")) _vm.ShowPreviewToast(error: true);

        // First-launch onboarding: "onboarding" (page 1), "onboarding2", "onboarding3"; "onboarding-review" = opened from the
        // settings. ZB_UI_ONBOARDING_EXPAND=1 opens the requirement cards and the first diagnosis card,
        // ZB_UI_ONBOARDING_SCROLL=<dip> scrolls the page (screenshots). The preview never saves the completion.
        string? onboarding = modes.FirstOrDefault(m => m.StartsWith("onboarding", StringComparison.OrdinalIgnoreCase));
        if (onboarding is not null)
        {
            string o = onboarding.ToLowerInvariant();
            int page = o.EndsWith('3') ? 2 : o.EndsWith('2') ? 1 : 0;
            var mode = o.Contains("review") ? OnboardingMode.Review : OnboardingMode.FirstRun;
            _vm.OpenOnboardingPreview(page, Environment.GetEnvironmentVariable("ZB_UI_ONBOARDING_EXPAND") == "1", mode);
            if (double.TryParse(Environment.GetEnvironmentVariable("ZB_UI_ONBOARDING_SCROLL"), out double onbScroll))
                Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => OnboardingLayer.ScrollVisiblePage(onbScroll)));
        }

        string? updateMode = modes.FirstOrDefault(m => m.StartsWith("update", StringComparison.OrdinalIgnoreCase));
        if (updateMode is null) return;

        var preview = new PreviewUpdateSource(updateMode.ToLowerInvariant());
        _updateSource.PropertyChanged -= OnUpdatePropertyChanged;
        _updateSource = preview;
        _updateIsBusy = () => preview.IsBusy;
        _updateIsAvailable = () => preview.IsUpdateAvailable;
        _updateIsOverlayOpen = () => preview.IsOverlayOpen;
        _updateSource.PropertyChanged += OnUpdatePropertyChanged;
        UpdateButton.DataContext = preview;
        FooterVersion.DataContext = preview;
        UpdateCard.DataContext = preview;
        _vm.UpdateSteps.Apply(preview.State);
    }

    /// <summary>Same property and command names as UpdateViewModel (bindings are by name).</summary>
    private sealed class PreviewUpdateSource : INotifyPropertyChanged
    {
        public PreviewUpdateSource(string mode)
        {
            CurrentVersion = "v2.0.0";
            AvailableVersion = "2.1.0";
            IsUpdateAvailable = true;
            Changelog = "## 2.1.0\n\n### Neu\n- **Adaptive Core Engine** erkennt jetzt auch Speicherlatenz-Engpässe\n" +
                        "- Update-Overlay mit Signaturprüfung und `SHA-256`-Verifikation\n  - Rollback bei fehlgeschlagener Installation\n\n" +
                        "### Behoben\n- Overlay blieb nach Alt+Tab im Hintergrund\n- Frametime-Graph skaliert bei 240 Hz korrekt\n\n" +
                        "Details: [Release-Notes](https://github.com/amirhb259/47-framecore/releases)";
            switch (mode)
            {
                case "update-dl":
                    State = "Downloading";
                    IsBusy = true;
                    ProgressPercent = 42.4;
                    ProgressText = "20,4 / 48,1 MB";
                    SpeedText = "6,2 MB/s";
                    EtaText = "noch 5 s";
                    StatusText = "Update wird heruntergeladen …";
                    break;
                case "update-error":
                    State = "Failed";
                    StatusText = "Update fehlgeschlagen.";
                    ErrorText = "Die Signatur des Update-Manifests ist ungültig – die Installation wurde aus Sicherheitsgründen abgebrochen.";
                    break;
                default:
                    State = "Available";
                    StatusText = "Version 2.1.0 ist verfügbar.";
                    break;
            }
            var close = new RelayCommand(() => { IsOverlayOpen = false; Raise(nameof(IsOverlayOpen)); });
            var open = new RelayCommand(() => { IsOverlayOpen = true; Raise(nameof(IsOverlayOpen)); });
            var noop = new RelayCommand(() => { });
            OpenOverlayCommand = open;
            CloseOverlayCommand = close;
            CheckCommand = DownloadAndInstallCommand = CancelCommand = OpenReleasePageCommand = noop;
            IsOverlayOpen = true;
        }

        public string State { get; }
        public bool IsBusy { get; }
        public bool IsUpdateAvailable { get; }
        public string? AvailableVersion { get; }
        public string? Changelog { get; }
        public double ProgressPercent { get; }
        public string ProgressText { get; } = "";
        public string SpeedText { get; } = "";
        public string EtaText { get; } = "";
        public string StatusText { get; } = "";
        public string? ErrorText { get; }
        public bool IsOverlayOpen { get; private set; }
        public string CurrentVersion { get; }
        public bool CanAutoInstall => true;
        public string? ManualInstallHint => null;
        public DateTimeOffset? PublishedAt { get; } = new DateTimeOffset(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);
        public ICommand CheckCommand { get; }
        public ICommand OpenOverlayCommand { get; }
        public ICommand CloseOverlayCommand { get; }
        public ICommand DownloadAndInstallCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand OpenReleasePageCommand { get; }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
#endif
