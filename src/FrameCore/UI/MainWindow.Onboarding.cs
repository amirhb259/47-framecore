using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// First-launch onboarding layer: while it is open the chrome and dashboard (ChromeGrid) are collapsed – not rendered,
/// their storyboards paused – and only the onboarding fills the window. Finishing fades/zooms the onboarding out and the
/// dashboard in (one-shot, ≤ 0.5 s, transforms and opacity only; instant without "Animationen in Windows anzeigen").
/// </summary>
public partial class MainWindow
{
    private static readonly IEasingFunction OnboardingEase = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private ScaleTransform? _chromeScale;
    private bool _onboardingShown;

    private ScaleTransform OnboardingScale => (ScaleTransform)OnboardingLayer.RenderTransform;

    private void InitializeOnboarding()
    {
        _chromeScale = new ScaleTransform(1, 1);
        ChromeGrid.RenderTransform = _chromeScale;
        _vm.PropertyChanged += OnOnboardingVmPropertyChanged;
        // Ctrl+O (overlay on/off) changes a setting – not while the onboarding is open.
        PreviewKeyDown += (_, e) =>
        {
            if (_onboardingShown && e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) e.Handled = true;
        };
        SyncOnboarding(animate: false);
    }

    private void OnOnboardingVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsOnboardingOpen) && !_closed)
            SyncOnboarding(animate: IsLoaded);
    }

    private void SyncOnboarding(bool animate)
    {
        bool open = _vm.IsOnboardingOpen;
        if (open == _onboardingShown && (!open || ReferenceEquals(OnboardingLayer.DataContext, _vm.Onboarding))) return;
        _onboardingShown = open;
        animate = animate && AnimationsAllowed;
        var d = (TimeSpan ms) => new Duration(ms);

        if (open)
        {
            OnboardingLayer.DataContext = _vm.Onboarding;
            OnboardingLayer.Visibility = Visibility.Visible;
            OnboardingLayer.IsHitTestVisible = true;
            if (animate)
            {
                OnboardingLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d(TimeSpan.FromMilliseconds(320))) { EasingFunction = OnboardingEase });
                OnboardingScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.015, 1, d(TimeSpan.FromMilliseconds(420))) { EasingFunction = OnboardingEase });
                OnboardingScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.015, 1, d(TimeSpan.FromMilliseconds(420))) { EasingFunction = OnboardingEase });
                var hide = new DoubleAnimation(0, d(TimeSpan.FromMilliseconds(200)));
                hide.Completed += (_, _) => { if (_onboardingShown) ChromeGrid.Visibility = Visibility.Collapsed; };
                ChromeGrid.BeginAnimation(OpacityProperty, hide);
            }
            else
            {
                ResetOnboardingAnimations();
                ChromeGrid.Visibility = Visibility.Collapsed;
            }
            UpdateAnimations();
            return;
        }

        // closing: the dashboard comes in under the fading onboarding
        ChromeGrid.Visibility = Visibility.Visible;
        OnboardingLayer.IsHitTestVisible = false;
        if (!animate)
        {
            ResetOnboardingAnimations();
            HideOnboardingLayer();
            UpdateAnimations();
            return;
        }
        var fade = new DoubleAnimation(0, d(TimeSpan.FromMilliseconds(360))) { EasingFunction = OnboardingEase };
        fade.Completed += (_, _) => { if (!_onboardingShown) HideOnboardingLayer(); };
        OnboardingLayer.BeginAnimation(OpacityProperty, fade);
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.035, d(TimeSpan.FromMilliseconds(460))) { EasingFunction = OnboardingEase });
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.035, d(TimeSpan.FromMilliseconds(460))) { EasingFunction = OnboardingEase });

        var begin = TimeSpan.FromMilliseconds(110);
        ChromeGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d(TimeSpan.FromMilliseconds(420))) { BeginTime = begin, EasingFunction = OnboardingEase });
        _chromeScale!.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.975, 1, d(TimeSpan.FromMilliseconds(560))) { BeginTime = begin, EasingFunction = OnboardingEase });
        _chromeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.975, 1, d(TimeSpan.FromMilliseconds(560))) { BeginTime = begin, EasingFunction = OnboardingEase });
        UpdateAnimations();
    }

    // ------------------------------------------------------------------ splash hand-over
    /// <summary>Called before Show() when the splash is up: the window starts with its content invisible (only the dark
    /// background), so the first frame does not pop up under the fading splash.</summary>
    public void PrepareRevealAfterSplash()
    {
        if (!AnimationsAllowed) return;
        RootGrid.Opacity = 0;
        RootGrid.RenderTransformOrigin = new Point(0.5, 0.5);
        RootGrid.RenderTransform = new ScaleTransform(0.985, 0.985);
    }

    /// <summary>First frame rendered: the content (onboarding or dashboard) fades and settles in while the splash fades out.</summary>
    public void RevealAfterSplash()
    {
        if (RootGrid.RenderTransform is not ScaleTransform s || s.IsFrozen)
        {
            RootGrid.Opacity = 1;
            return;
        }
        var begin = TimeSpan.FromMilliseconds(120);
        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(380))) { BeginTime = begin, EasingFunction = OnboardingEase };
        fade.Completed += (_, _) =>
        {
            RootGrid.BeginAnimation(OpacityProperty, null);
            RootGrid.Opacity = 1;
            RootGrid.RenderTransform = Transform.Identity;
        };
        RootGrid.BeginAnimation(OpacityProperty, fade);
        s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.985, 1, new Duration(TimeSpan.FromMilliseconds(520))) { BeginTime = begin, EasingFunction = OnboardingEase });
        s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.985, 1, new Duration(TimeSpan.FromMilliseconds(520))) { BeginTime = begin, EasingFunction = OnboardingEase });
    }

    private void HideOnboardingLayer()
    {
        OnboardingLayer.Visibility = Visibility.Collapsed;
        OnboardingLayer.DataContext = null;
        OnboardingLayer.BeginAnimation(OpacityProperty, null);
        OnboardingLayer.Opacity = 1;
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        OnboardingScale.ScaleX = OnboardingScale.ScaleY = 1;
        // keyboard users land on the dashboard instead of a collapsed element
        if (IsKeyboardFocusWithin) MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void ResetOnboardingAnimations()
    {
        foreach (var e in new UIElement[] { OnboardingLayer, ChromeGrid })
        {
            e.BeginAnimation(OpacityProperty, null);
            e.Opacity = 1;
        }
        foreach (var s in new[] { OnboardingScale, _chromeScale! })
        {
            s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            s.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            s.ScaleX = s.ScaleY = 1;
        }
    }
}
