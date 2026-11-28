#if DEBUG
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ZenkaiBooster.ViewModels;

namespace ZenkaiBooster.UI;

/// <summary>
/// DEBUG-only design preview:
/// <c>ZB_UI_PREVIEW=ready|boost|adaptive|restoring|error|update|update-dl|update-error|toast|toast-error</c>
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

    private void ApplyDesignPreviewFromEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable("ZB_UI_PREVIEW");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var modes = new HashSet<string>(raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        bool boost = modes.Contains("boost") || modes.Contains("adaptive");
        _vm.ApplyDesignPreview(ready: modes.Contains("ready"), boost: boost);
        if (modes.Contains("adaptive")) AdaptiveTab.IsChecked = true;
        if (modes.Contains("restoring")) _vm.ApplyDesignPreviewState("restoring");
        if (modes.Contains("error")) _vm.ApplyDesignPreviewState("error");
        if (modes.Contains("consent"))
        {
            // Shows the real consent dialog; its result is only logged – the preview never starts a boost.
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                Core.Log.Info("UI", "Design-Vorschau: Zustimmungsdialog → " + WarningDialog.Confirm(this, App.Config))));
        }
        if (modes.Contains("toast")) _vm.ShowPreviewToast(error: false);
        if (modes.Contains("toast-error")) _vm.ShowPreviewToast(error: true);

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
                        "Details: [Release-Notes](https://github.com/amirhb259/47-zenkai-booster/releases)";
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
