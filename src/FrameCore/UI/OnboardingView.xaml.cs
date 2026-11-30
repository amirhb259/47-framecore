using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// View of the first-launch onboarding. Owns only presentation: page transitions (fade + slide), staggered card entrance,
/// the stepper, the countdown ring of „Weiter“ and the responsive layout. All motion is one-shot or bounded by the
/// reading time and uses opacity/transform animations (composited); with "Animationen in Windows anzeigen" switched off
/// every change is applied at once. The reading time itself lives in <see cref="OnboardingViewModel"/> (monotonic clock);
/// a 4 Hz timer polls it only while a countdown runs and the view is visible.
/// </summary>
public partial class OnboardingView : UserControl
{
    /// <summary>Width below which cards stack in one column and the stepper shows only the active title.</summary>
    private const double CompactWidth = 980;
    private const double WideStepperWidth = 1180;
    /// <summary>Dash length of the countdown ring in stroke-thickness units (π · (26 − 2) / 2).</summary>
    private const double RingLength = 37.699;

    private static readonly IEasingFunction EaseOut = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction EaseInOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseInOut });

    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(OnboardingView), new PropertyMetadata(false, (d, _) => ((OnboardingView)d).ApplyCompactLayout()));

    private readonly DispatcherTimer _countdownTimer;
    private OnboardingViewModel? _vm;
    private int _shownPage = -1;
    private bool _lockedShown;
    private bool _suspended;

    /// <summary>
    /// Window minimized or in the notification area: the countdown timer and ring animation stop (UIElement.IsVisible
    /// stays true for a minimized window, so the main window tells the view). The reading time itself keeps running on the
    /// monotonic clock; resuming recomputes ring and digits from it – nothing is queued up while suspended.
    /// </summary>
    public void SetSuspended(bool suspended)
    {
        if (suspended == _suspended) return;
        _suspended = suspended;
        if (!suspended) _vm?.Tick();
        RestartCountdown();
    }

    public OnboardingView()
    {
        InitializeComponent();
        _countdownTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
        _countdownTimer.Tick += (_, _) => OnCountdownTick();
        DataContextChanged += (_, e) => Attach(e.NewValue as OnboardingViewModel);
        IsVisibleChanged += (_, _) => SyncAll(animate: false);
        Loaded += (_, _) => SyncAll(animate: false);
        Unloaded += (_, _) => _countdownTimer.Stop();
        SizeChanged += (_, e) =>
        {
            IsCompact = e.NewSize.Width < CompactWidth;
            bool wide = e.NewSize.Width >= WideStepperWidth;
            Step1.ShowTitle = Step2.ShowTitle = Step3.ShowTitle = wide;
            BrandCaption.Visibility = BrandDivider.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private static bool AnimationsAllowed => RevealPanel.AnimationsAllowed;

    // ------------------------------------------------------------------ view model
    private void Attach(OnboardingViewModel? vm)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = vm;
        _shownPage = -1;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
        SyncAll(animate: false);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        switch (e.PropertyName)
        {
            case nameof(OnboardingViewModel.Page):
                ShowPage(_vm.Page, _vm.LastDirection, animate: true);
                UpdateStepper(animate: true);
                UpdateNextState(animate: false);
                RestartCountdown();
                break;
            case nameof(OnboardingViewModel.IsCountingDown):
                UpdateNextState(animate: true);
                RestartCountdown();
                break;
            case nameof(OnboardingViewModel.RemainingSeconds):
                PulseDigits();
                if (!AnimationsAllowed) SetRingFraction(_vm.CountdownFraction);
                break;
        }
    }

    /// <summary>Brings every visual in line with the view model (first show, re-show, re-attach).</summary>
    private void SyncAll(bool animate)
    {
        if (_vm is null || !IsLoaded) return;
        if (_shownPage != _vm.Page) ShowPage(_vm.Page, 1, animate);
        UpdateStepper(animate);
        UpdateNextState(animate);
        RestartCountdown();
    }

    // ------------------------------------------------------------------ pages
    private ScrollViewer PageAt(int index) => index switch { 0 => Page1, 1 => Page2, _ => Page3 };

    private void ShowPage(int index, int direction, bool animate)
    {
        var incoming = PageAt(index);
        var outgoing = _shownPage >= 0 && _shownPage != index ? PageAt(_shownPage) : null;
        _shownPage = index;
        foreach (var p in new[] { Page1, Page2, Page3 })
            if (!ReferenceEquals(p, incoming) && !ReferenceEquals(p, outgoing)) Hide(p);

        incoming.ScrollToVerticalOffset(0);
        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        Panel.SetZIndex(incoming, 1);
        var tIn = (TranslateTransform)incoming.RenderTransform;

        if (!animate || !AnimationsAllowed || !IsVisible)
        {
            incoming.BeginAnimation(OpacityProperty, null);
            incoming.Opacity = 1;
            tIn.BeginAnimation(TranslateTransform.XProperty, null);
            tIn.X = 0;
            if (outgoing is not null) Hide(outgoing);
            FocusFirst(incoming);
            return;
        }

        // outgoing: quick fade and a short drift in the travel direction; collapsed when done
        if (outgoing is not null)
        {
            outgoing.IsHitTestVisible = false;
            Panel.SetZIndex(outgoing, 0);
            var tOut = (TranslateTransform)outgoing.RenderTransform;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(170)) { EasingFunction = EaseInOut };
            fade.Completed += (_, _) => { if (_shownPage != PageIndex(outgoing)) Hide(outgoing); };
            outgoing.BeginAnimation(OpacityProperty, fade);
            tOut.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-28 * direction, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseInOut });
        }

        var begin = TimeSpan.FromMilliseconds(outgoing is null ? 0 : 90);
        incoming.Opacity = 0;
        incoming.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(340)) { BeginTime = begin, EasingFunction = EaseOut });
        tIn.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40 * direction, 0, TimeSpan.FromMilliseconds(480)) { BeginTime = begin, EasingFunction = EaseOut });
        StaggerCards(index, begin);
        FocusFirst(incoming);
    }

    private int PageIndex(ScrollViewer p) => ReferenceEquals(p, Page1) ? 0 : ReferenceEquals(p, Page2) ? 1 : 2;

    private static void Hide(ScrollViewer p)
    {
        p.BeginAnimation(OpacityProperty, null);
        ((TranslateTransform)p.RenderTransform).BeginAnimation(TranslateTransform.XProperty, null);
        p.Visibility = Visibility.Collapsed;
        p.Opacity = 1;
        ((TranslateTransform)p.RenderTransform).X = 0;
    }

    /// <summary>Cards rise in one after another (35 ms apart) – once per transition, transforms only.</summary>
    private void StaggerCards(int page, TimeSpan begin)
    {
        IEnumerable<UIElement> items = page switch
        {
            0 => Containers(RequirementList),
            1 => new UIElement[] { OcctCard }.Concat(Containers(DiagnosticList)),
            _ => HelpGrid.Children.OfType<UIElement>(),
        };
        int i = 0;
        foreach (var item in items)
        {
            if (item.RenderTransform is not TranslateTransform t || t.IsFrozen) item.RenderTransform = t = new TranslateTransform();
            var delay = begin + TimeSpan.FromMilliseconds(60 + 35 * i++);
            item.Opacity = 0;
            item.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { BeginTime = delay, EasingFunction = EaseOut });
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(460)) { BeginTime = delay, EasingFunction = EaseOut });
        }
    }

    private static IEnumerable<UIElement> Containers(ItemsControl list)
    {
        for (int i = 0; i < list.Items.Count; i++)
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is UIElement c) yield return c;
    }

    private void FocusFirst(ScrollViewer page)
    {
        // Keyboard users continue inside the new page; mouse users see no focus frame (WPF shows it for keyboard focus only).
        if (!IsKeyboardFocusWithin) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (page.Visibility == Visibility.Visible) page.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));
    }

    // ------------------------------------------------------------------ stepper
    private void UpdateStepper(bool animate)
    {
        if (_vm is null) return;
        int page = _vm.Page;
        var steps = new[] { Step1, Step2, Step3 };
        for (int i = 0; i < steps.Length; i++)
            steps[i].SetState(i < page ? OnboardingStepState.Done : i == page ? OnboardingStepState.Active : OnboardingStepState.Upcoming,
                animate && AnimationsAllowed);
        AnimateLink(Link1Scale, page >= 1 ? 1 : 0, animate);
        AnimateLink(Link2Scale, page >= 2 ? 1 : 0, animate);
    }

    private static void AnimateLink(ScaleTransform s, double to, bool animate)
    {
        if (!animate || !AnimationsAllowed)
        {
            s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            s.ScaleX = to;
            return;
        }
        s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(520)) { EasingFunction = EaseOut });
    }

    // ------------------------------------------------------------------ „Weiter“ + countdown
    private void UpdateNextState(bool animate)
    {
        if (_vm is null) return;
        bool locked = _vm.IsCountingDown;
        if (locked == _lockedShown && animate) return;
        _lockedShown = locked;
        bool anim = animate && AnimationsAllowed && IsVisible;
        Crossfade(NextLocked, locked ? 1 : 0, anim);
        Crossfade(NextReady, locked ? 0 : 1, anim);
        var arrow = (TranslateTransform)NextArrow.RenderTransform;
        if (!locked && anim)
            arrow.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = EaseOut });
    }

    private static void Crossfade(UIElement e, double to, bool animate)
    {
        if (!animate)
        {
            e.BeginAnimation(OpacityProperty, null);
            e.Opacity = to;
            return;
        }
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 0 ? 280 : 160)) { EasingFunction = EaseOut });
    }

    /// <summary>Starts the polling timer and the ring for the current page's remaining reading time (or stops both).</summary>
    private void RestartCountdown()
    {
        if (_vm is null) return;
        bool run = _vm.IsCountingDown && IsVisible && !_suspended;
        if (!run)
        {
            _countdownTimer.Stop();
            CountdownRing.BeginAnimation(Shape_StrokeDashOffset, null);
            SetRingFraction(_vm.CountdownFraction);
            return;
        }
        _countdownTimer.Start();
        double from = RingLength * _vm.CountdownFraction;
        if (!AnimationsAllowed)
        {
            CountdownRing.BeginAnimation(Shape_StrokeDashOffset, null);
            CountdownRing.StrokeDashOffset = from;
            return;
        }
        // one linear animation for the whole remaining time – no per-tick redraw of the ring
        CountdownRing.BeginAnimation(Shape_StrokeDashOffset, new DoubleAnimation(from, RingLength, _vm.Remaining));
    }

    private static readonly DependencyProperty Shape_StrokeDashOffset = System.Windows.Shapes.Shape.StrokeDashOffsetProperty;

    private void SetRingFraction(double fraction) => CountdownRing.StrokeDashOffset = RingLength * Math.Clamp(fraction, 0, 1);

    private void OnCountdownTick()
    {
        if (_vm is null || !IsVisible || _suspended)
        {
            _countdownTimer.Stop();
            return;
        }
        // Tick first: it publishes the unlock (CanGoNext / command state) – only then may the timer stop.
        _vm.Tick();
        if (!_vm.IsCountingDown) _countdownTimer.Stop();
    }

    private void PulseDigits()
    {
        if (!AnimationsAllowed || !IsVisible || _suspended) return;
        var t = (TranslateTransform)CountdownDigits.RenderTransform;
        CountdownDigits.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut });
    }

    // ------------------------------------------------------------------ layout
    private void ApplyCompactLayout()
    {
        bool compact = IsCompact;
        // OCCT card: the download button moves below the text
        Grid.SetRow(OcctAction, compact ? 1 : 0);
        Grid.SetColumn(OcctAction, compact ? 1 : 2);
        OcctAction.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        OcctAction.Margin = compact ? new Thickness(20, 18, 0, 0) : new Thickness(0);
        // single column: the finish button keeps a comfortable width instead of spanning the whole window
        LaunchButton.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        LaunchButton.MinWidth = compact ? 300 : 0;
    }

    // ------------------------------------------------------------------ input
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is null || !IsVisible) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Right && _vm.NextCommand.CanExecute(null))
        {
            _vm.NextCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Left && _vm.BackCommand.CanExecute(null))
        {
            _vm.BackCommand.Execute(null);
            e.Handled = true;
        }
        else if (key == Key.Escape && _vm.CloseCommand.CanExecute(null))
        {
            _vm.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ToggleAllRequirements_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        bool expand = _vm.Requirements.Any(r => !r.IsExpanded);
        foreach (var r in _vm.Requirements) r.IsExpanded = expand;
    }

    private void ToggleAllDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        bool expand = _vm.Diagnostics.Any(d => !d.IsExpanded);
        foreach (var d in _vm.Diagnostics) d.IsExpanded = expand;
    }

#if DEBUG
    /// <summary>Design preview (screenshots): scrolls the visible page.</summary>
    internal void ScrollVisiblePage(double offset) => PageAt(_shownPage < 0 ? 0 : _shownPage).ScrollToVerticalOffset(offset);
#endif

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window w) w.WindowState = WindowState.Minimized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
