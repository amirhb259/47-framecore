using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.UI;

public partial class MainWindow : Window
{
    private enum AnimState { NotStarted, Running, Paused }

    private static readonly Duration EnterDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration OverlayInDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly Duration OverlayOutDuration = new(TimeSpan.FromMilliseconds(150));
    private static readonly IEasingFunction EaseOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    private readonly MainViewModel _vm;
    private readonly Storyboard _searchSb;
    private readonly Storyboard _startSb;
    private readonly Storyboard _spinSb;
    private readonly ClockPulse _updateDotPulse;
    private readonly Storyboard _updateSpinSb;
    private readonly Dictionary<Storyboard, AnimState> _anim = new();

    // The update UI reads its state through these accessors so the DEBUG design preview can substitute a stand-in.
    private INotifyPropertyChanged _updateSource;
    private Func<bool> _updateIsBusy;
    private Func<bool> _updateIsAvailable;
    private Func<bool> _updateIsOverlayOpen;
    private bool _updateOverlayShown;

    private bool _restoreScheduled;
    private bool _allowClose;
    private bool _closed;

    public MainWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        DataContext = vm;
        _searchSb = (Storyboard)FindResource("SearchStoryboard");
        _startSb = (Storyboard)FindResource("StartStoryboard");
        _spinSb = (Storyboard)FindResource("SpinStoryboard");
        _updateSpinSb = (Storyboard)FindResource("UpdateSpinStoryboard");
        _updateDotPulse = new ClockPulse(UpdateDotPulse, UpdateDotScale, periodSeconds: 1.8, fromScale: 1, toScale: 2.6, maxOpacity: 0.9);

        var update = vm.Update;
        _updateSource = update;
        _updateIsBusy = () => update.IsBusy;
        _updateIsAvailable = () => update.IsUpdateAvailable;
        _updateIsOverlayOpen = () => update.IsOverlayOpen;

        FitToWorkArea();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Loaded += (_, _) => { InitializeTray(); InitializeSettingsUi(); };
        IsVisibleChanged += (_, _) => UpdateAnimations();
        Activated += (_, _) => UpdateAnimations();
        Deactivated += (_, _) => UpdateAnimations();
        Closing += OnClosing;
        Closed += OnClosed;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _updateSource.PropertyChanged += OnUpdatePropertyChanged;
        if (Application.Current is not null) Application.Current.SessionEnding += OnSessionEnding;
        InitOverlayEditor();
        InitializeOnboarding();

#if DEBUG
        ApplyDesignPreviewFromEnvironment();
#endif
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        SyncUpdateOverlay(animate: false);
        UpdateAnimations();
    }

    // ------------------------------------------------------------------ view model events
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.State):
                AnimateIn(PanelFor(_vm.State));
                UpdateAnimations();
                break;
            case nameof(MainViewModel.GamePid):
                UpdateAnimations();
                break;
            case nameof(MainViewModel.IsToastVisible):
                if (_vm.IsToastVisible) AnimateIn(Toast, fromX: 28, fromY: 0);
                break;
        }
    }

    private void OnUpdatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnUpdatePropertyChanged(sender, e)));
            return;
        }
        switch (e.PropertyName)
        {
            case "IsBusy":
            case "IsUpdateAvailable":
                UpdateAnimations();
                break;
            case "IsOverlayOpen":
                SyncUpdateOverlay(animate: true);
                UpdateAnimations();
                break;
            case null:
            case "":
                UpdateAnimations();
                SyncUpdateOverlay(animate: true);
                break;
        }
    }

    private FrameworkElement PanelFor(AppState state) => state switch
    {
        AppState.Searching => SearchingPanel,
        AppState.Ready => ReadyPanel,
        AppState.Boosting => BoostPanel,
        AppState.Restoring => RestoringPanel,
        _ => ErrorPanel
    };

    // ------------------------------------------------------------------ animation control
    /// <summary>
    /// Ambient animations (background, radar, START arc, pulses) run only while the window is visible and not
    /// minimized; once a game is running they also pause whenever the window is not the active one (the game is in
    /// front), so the booster never competes for frames. While a boost runs (or is being restored) the decoration stays
    /// paused even with the window in front – the background keeps its last still frame and only data-driven updates
    /// repaint. Idle in the background (visible, not active, no game) is the reduced mode: only the aurora keeps
    /// drifting, on a 4 fps clock. With "Animationen in Windows anzeigen" switched off nothing decorative moves at all.
    /// The dashboard refresh rate follows the same visibility signal.
    /// </summary>
    private void UpdateAnimations()
    {
        // Once the closing restore is scheduled, StopAllAnimations() has run – Activated/Deactivated/state events that still
        // arrive behind the closing overlay must not start them again.
        if (_closed || _restoreScheduled || !IsLoaded) return;
        try
        {
            var state = _vm.State;
            bool visible = IsVisible && WindowState != WindowState.Minimized;
            bool sessionRunning = state is AppState.Boosting or AppState.Restoring;
            bool gameRunning = _vm.GamePid != 0 || sessionRunning;
            bool ambient = visible && AnimationsAllowed && !sessionRunning && (IsActive || !gameRunning);
            bool reduced = ambient && !IsActive && !gameRunning;
            bool full = ambient && !reduced;

            AmbientClock.SetReduced(reduced);
            Aurora.IsRunning = ambient;
            Particles.IsRunning = full;
            // frozen embers would read as stray dots on the dashboard – hidden while a session runs
            Particles.Visibility = sessionRunning ? Visibility.Collapsed : Visibility.Visible;
            Motion.SetEnabled(this, full);
            // minimized / tray: the onboarding countdown stops redrawing too (its reading time keeps counting)
            OnboardingLayer.SetSuspended(!visible);
            // collapsed dashboard behind the onboarding: its storyboards pause
            bool dashboardShown = !_onboardingShown;
            SetRunning(_searchSb, full && dashboardShown && state == AppState.Searching);
            SetRunning(_startSb, full && dashboardShown && state == AppState.Ready);
            // functional progress indicator (not decoration): only while it can be seen
            SetRunning(_spinSb, visible && state == AppState.Restoring);
            // Indicators reset to their resting pose instead of freezing mid-turn. The update spinner follows the ambient
            // rule as well: a download can take minutes, and a storyboard behind a running game would keep WPF's render
            // loop busy for nothing.
            SetRunning(_updateSpinSb, full && dashboardShown && _updateIsBusy(), stopInsteadOfPause: true);
            _updateDotPulse.Set(ambient && dashboardShown && _updateIsAvailable());
            // The editor preview refreshes only while the editor is open and the window can be seen.
            if (_editorPreviewTimer is not null)
            {
                if (visible && _vm.OverlayEditor.IsOpen) _editorPreviewTimer.Start();
                else _editorPreviewTimer.Stop();
            }

            // While the update dialog covers the dashboard, it only needs the slow (1 Hz) refresh.
            _vm.SetViewActivity(!visible ? ViewActivity.Hidden
                : IsActive && !_updateOverlayShown && dashboardShown ? ViewActivity.Foreground
                : ViewActivity.Background);
        }
        catch (Exception ex)
        {
            Log.Warn("UI", "Animationen konnten nicht aktualisiert werden.", ex);
        }
    }

    private void SetRunning(Storyboard sb, bool run, bool stopInsteadOfPause = false)
    {
        var st = _anim.GetValueOrDefault(sb, AnimState.NotStarted);
        if (run)
        {
            if (st == AnimState.NotStarted) sb.Begin(this, true);
            else if (st == AnimState.Paused) sb.Resume(this);
            else return;
            _anim[sb] = AnimState.Running;
        }
        else if (st == AnimState.Running)
        {
            if (stopInsteadOfPause)
            {
                sb.Stop(this);
                _anim[sb] = AnimState.NotStarted;
            }
            else
            {
                sb.Pause(this);
                _anim[sb] = AnimState.Paused;
            }
        }
    }

    /// <summary>
    /// Expanding, fading ring (live indicator, "update available" dot) advanced by the shared <see cref="AmbientClock"/>:
    /// small pulses share the background's frames instead of adding a storyboard frame stream of their own.
    /// </summary>
    private sealed class ClockPulse
    {
        private readonly UIElement _ring;
        private readonly ScaleTransform _scale;
        private readonly double _period, _from, _to, _maxOpacity;
        private readonly Action<double> _tick;
        private bool _running;
        private double _phase;

        public ClockPulse(UIElement ring, ScaleTransform scale, double periodSeconds, double fromScale, double toScale, double maxOpacity)
        {
            _ring = ring;
            _scale = scale;
            _period = periodSeconds;
            _from = fromScale;
            _to = toScale;
            _maxOpacity = maxOpacity;
            _tick = OnTick;
        }

        public void Set(bool run)
        {
            if (run == _running) return;
            _running = run;
            if (run)
            {
                AmbientClock.Subscribe(_tick);
            }
            else
            {
                AmbientClock.Unsubscribe(_tick);
                _ring.Opacity = 0;
            }
        }

        private void OnTick(double dt)
        {
            _phase = (_phase + dt / _period) % 1.0;
            double s = _from + (_to - _from) * _phase;
            _scale.ScaleX = s;
            _scale.ScaleY = s;
            _ring.Opacity = _maxOpacity * (1 - _phase);
        }
    }

    private void StopAllAnimations()
    {
        _updateDotPulse.Set(false);
        AmbientClock.SetReduced(false);
        Particles.IsRunning = false;
        Aurora.IsRunning = false;
        Motion.SetEnabled(this, false);
        foreach (var sb in _anim.Keys.ToList())
        {
            try { sb.Stop(this); }
            catch (Exception ex) { Log.Debug("UI", "Storyboard-Stopp: " + ex.Message); }
        }
        _anim.Clear();
    }

    /// <summary>"Animationen in Windows anzeigen" (SystemParameters.ClientAreaAnimation); read live, never throws.</summary>
    private static bool AnimationsAllowed
    {
        get
        {
            try { return SystemParameters.ClientAreaAnimation; }
            catch (Exception) { return true; }
        }
    }

    /// <summary>One-shot entrance: fade + short slide (≤ 300 ms). Nothing keeps running afterwards.</summary>
    private void AnimateIn(FrameworkElement? element, double fromX = 0, double fromY = 14)
    {
        if (element is null || _closed || !IsLoaded) return;
        if (!AnimationsAllowed)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;
            return;
        }
        try
        {
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, EnterDuration) { EasingFunction = EaseOut });
            if (element.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
            {
                if (fromX != 0) tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, EnterDuration) { EasingFunction = EaseOut });
                if (fromY != 0) tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, EnterDuration) { EasingFunction = EaseOut });
            }
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "Übergangsanimation fehlgeschlagen: " + ex.Message);
        }
    }

    private void DashboardTab_Checked(object sender, RoutedEventArgs e)
    {
        // Also raised while InitializeComponent applies IsChecked – the pages may not exist yet.
        if (OverviewPage is null || DetailsPage is null) return;
        AnimateIn(ReferenceEquals(sender, DetailsTab) ? DetailsPage : OverviewPage, fromY: 8);
    }

    /// <summary>"Details" links of the overview: opens the Details page with the named section (Button.Tag) expanded.</summary>
    private void ShowDetails_Click(object sender, RoutedEventArgs e) =>
        ShowDetailsSection((sender as FrameworkElement)?.Tag as string);

    private void ShowDetailsSection(string? sectionName)
    {
        DetailsTab.IsChecked = true;
        if (sectionName is null || FindName(sectionName) is not Expander section) return;
        section.IsExpanded = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && section.IsVisible) section.BringIntoView();
        }));
    }

    /// <summary>Details sections: the body fades in when opened (skipped with Windows animations off).</summary>
    private void Section_Expanded(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !AnimationsAllowed || sender is not Expander { Content: UIElement body }) return;
        body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180))) { EasingFunction = EaseOut });
    }

    // ------------------------------------------------------------------ update overlay
    private void SyncUpdateOverlay(bool animate)
    {
        if (_closed) return;
        bool open;
        try { open = _updateIsOverlayOpen(); }
        catch (Exception ex)
        {
            Log.Warn("UI", "Update-Status nicht lesbar.", ex);
            return;
        }
        if (open == _updateOverlayShown && (open ? UpdateOverlay.Visibility == Visibility.Visible : true)) return;
        _updateOverlayShown = open;

        var scale = (ScaleTransform)((TransformGroup)UpdateCard.RenderTransform).Children[0];
        var shift = (TranslateTransform)((TransformGroup)UpdateCard.RenderTransform).Children[1];

        if (open)
        {
            UpdateOverlay.Visibility = Visibility.Visible;
            if (animate && IsLoaded)
            {
                UpdateBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, OverlayInDuration));
                UpdateCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, OverlayInDuration) { EasingFunction = EaseOut });
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.965, 1, OverlayInDuration) { EasingFunction = EaseOut });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.965, 1, OverlayInDuration) { EasingFunction = EaseOut });
                shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, OverlayInDuration) { EasingFunction = EaseOut });
            }
            else
            {
                UpdateBackdrop.BeginAnimation(OpacityProperty, null);
                UpdateCard.BeginAnimation(OpacityProperty, null);
                UpdateBackdrop.Opacity = UpdateCard.Opacity = 1;
            }
            // Move keyboard focus into the dialog (primary action first) once its buttons are laid out.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusUpdateDialog));
        }
        else if (animate && IsLoaded && UpdateOverlay.Visibility == Visibility.Visible)
        {
            var fade = new DoubleAnimation(0, OverlayOutDuration);
            fade.Completed += (_, _) =>
            {
                if (!_updateOverlayShown) UpdateOverlay.Visibility = Visibility.Collapsed;
            };
            UpdateBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, OverlayOutDuration));
            UpdateCard.BeginAnimation(OpacityProperty, fade);
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, OverlayOutDuration));
        }
        else
        {
            UpdateOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void FocusUpdateDialog()
    {
        if (_closed || !_updateOverlayShown) return;
        foreach (var candidate in new Control[] { UpdateInstallButton, UpdateLaterButton, UpdateCloseX })
        {
            if (candidate.IsVisible && candidate.IsEnabled && candidate.Focus()) return;
        }
    }

    // ------------------------------------------------------------------ window chrome
    /// <summary>Keeps the window inside the work area on small / highly scaled screens (e.g. 1080p at 150 %).</summary>
    private void FitToWorkArea()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            if (wa.Width < 1 || wa.Height < 1) return;
            MinWidth = Math.Min(MinWidth, wa.Width);
            MinHeight = Math.Min(MinHeight, wa.Height);
            Width = Math.Min(Width, wa.Width);
            Height = Math.Min(Height, wa.Height);
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "Arbeitsbereich nicht ermittelbar: " + ex.Message);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            // Windows 11: rounded corners + dark frame + dark red border. Older builds reject these attributes – harmless.
            int corner = MainWindowNative.DWMWCP_ROUND;
            int hr1 = MainWindowNative.DwmSetWindowAttribute(hwnd, MainWindowNative.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int dark = 1;
            int hr2 = MainWindowNative.DwmSetWindowAttribute(hwnd, MainWindowNative.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int border = 0x000E0A3A; // COLORREF 0x00BBGGRR → #3A0A0E (dark crimson)
            int hr3 = MainWindowNative.DwmSetWindowAttribute(hwnd, MainWindowNative.DWMWA_BORDER_COLOR, ref border, sizeof(int));
            if (hr1 < 0 || hr2 < 0 || hr3 < 0)
                Log.Debug("UI", $"DWM-Attribute teilweise nicht unterstützt (0x{hr1:X8}/0x{hr2:X8}/0x{hr3:X8}).");
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "DWM-Attribute nicht gesetzt: " + ex.Message);
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // A WindowStyle=None window overhangs the monitor by the resize frame when maximized – compensate.
        RootGrid.Margin = WindowState == WindowState.Maximized ? GetMaximizedInset() : new Thickness(0);
        UpdateAnimations();
    }

    private Thickness GetMaximizedInset()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            uint dpi = hwnd != IntPtr.Zero ? MainWindowNative.GetDpiForWindow(hwnd) : 0;
            if (dpi == 0) dpi = 96;
            int px = MainWindowNative.GetSystemMetricsForDpi(MainWindowNative.SM_CXSIZEFRAME, dpi) +
                     MainWindowNative.GetSystemMetricsForDpi(MainWindowNative.SM_CXPADDEDBORDER, dpi);
            if (px <= 0) return new Thickness(8);
            return new Thickness(px * 96.0 / dpi);
        }
        catch (Exception ex)
        {
            Log.Debug("UI", "Rahmenbreite nicht ermittelbar: " + ex.Message);
            return new Thickness(8);
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------------ closing / restore
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_restoreScheduled)
        {
            e.Cancel = true;      // restore already running – the window closes itself afterwards
            return;
        }
        if (!_vm.HasActiveSession)
        {
            _vm.Shutdown();
            return;
        }

        // Boost active: show the restore screen first, then restore synchronously and close.
        e.Cancel = true;
        _restoreScheduled = true;
        ClosingOverlay.Visibility = Visibility.Visible;
        StopAllAnimations();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            try { _vm.Shutdown(); }
            catch (Exception ex) { Log.Error("UI", "Wiederherstellung beim Schließen fehlgeschlagen.", ex); }
            _allowClose = true;
            if (!_closed)
            {
                try { Close(); }
                catch (InvalidOperationException ex) { Log.Debug("UI", "Fenster bereits geschlossen: " + ex.Message); }
            }
        }));
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        // Logoff / shutdown: restore synchronously while we still can.
        try { _vm.Shutdown(); }
        catch (Exception ex) { Log.Error("UI", "Wiederherstellung beim Abmelden fehlgeschlagen.", ex); }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        StopAllAnimations();
        _editorPreviewTimer?.Stop();
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _updateSource.PropertyChanged -= OnUpdatePropertyChanged;
        if (Application.Current is not null) Application.Current.SessionEnding -= OnSessionEnding;
        // Covers application shutdown paths where Closing could not be cancelled. Idempotent.
        try { _vm.Shutdown(); }
        catch (Exception ex) { Log.Error("UI", "Shutdown fehlgeschlagen.", ex); }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static class MainWindowNative
    {
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWCP_ROUND = 2;
        public const int SM_CXSIZEFRAME = 32;
        public const int SM_CXPADDEDBORDER = 92;

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
    }
}
