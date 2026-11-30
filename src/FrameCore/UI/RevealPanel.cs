using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FrameCore.UI;

/// <summary>
/// Collapsible body of an expandable card: animates its height between 0 and the child's natural height while the child
/// fades in and slides down a few pixels. The child is always measured at its full height and only the reported size is
/// scaled, so text never re-wraps during the transition and the card below moves smoothly instead of jumping. While
/// collapsed the child is <see cref="Visibility.Collapsed"/> (no keyboard focus, no layout cost). With
/// "Animationen in Windows anzeigen" switched off the state changes at once.
/// </summary>
public sealed class RevealPanel : Decorator
{
    private static readonly Duration ExpandDuration = new(TimeSpan.FromMilliseconds(320));
    private static readonly Duration CollapseDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly IEasingFunction ExpandEase = Frozen(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction CollapseEase = Frozen(new CubicEase { EasingMode = EasingMode.EaseInOut });

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(RevealPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnIsExpandedChanged));

    /// <summary>0 = collapsed … 1 = fully open (animated).</summary>
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(RevealPanel),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure, OnProgressChanged));

    private readonly TranslateTransform _shift = new();

    public RevealPanel()
    {
        ClipToBounds = true;
        Loaded += (_, _) => SyncChild();
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>Respects "Animationen in Windows anzeigen"; can be forced off for tests and screenshots.</summary>
    public static bool AnimationsAllowed
    {
        get
        {
            if (ForceInstant) return false;
            try { return SystemParameters.ClientAreaAnimation; }
            catch (Exception) { return true; }
        }
    }

    /// <summary>Set by the DEBUG design preview so expanded cards are fully open in screenshots.</summary>
    internal static bool ForceInstant { get; set; }

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((RevealPanel)d).Animate((bool)e.NewValue);

    private void Animate(bool expand)
    {
        double target = expand ? 1 : 0;
        if (Child is UIElement child && expand) child.Visibility = Visibility.Visible;
        if (!IsLoaded || !AnimationsAllowed)
        {
            BeginAnimation(ProgressProperty, null);
            Progress = target;
            SyncChild();
            return;
        }
        var anim = new DoubleAnimation(target, expand ? ExpandDuration : CollapseDuration)
        {
            EasingFunction = expand ? ExpandEase : CollapseEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        anim.Completed += (_, _) =>
        {
            if (IsExpanded != expand) return; // reversed meanwhile – the newer animation decides
            BeginAnimation(ProgressProperty, null);
            Progress = target;
            SyncChild();
        };
        BeginAnimation(ProgressProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var panel = (RevealPanel)d;
        if (panel.Child is not UIElement child) return;
        double p = (double)e.NewValue;
        // content trails the height slightly: it fades in over the second half of the reveal
        child.Opacity = Math.Clamp((p - 0.25) / 0.75, 0, 1);
        panel._shift.Y = (1 - p) * -10;
    }

    private void SyncChild()
    {
        if (Child is not UIElement child) return;
        if (!ReferenceEquals(child.RenderTransform, _shift)) child.RenderTransform = _shift;
        bool open = IsExpanded || Progress > 0;
        child.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        child.Opacity = Math.Clamp((Progress - 0.25) / 0.75, 0, 1);
        _shift.Y = (1 - Progress) * -10;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not UIElement child) return new Size();
        if (!ReferenceEquals(child.RenderTransform, _shift)) child.RenderTransform = _shift;
        if (child.Visibility == Visibility.Collapsed && !IsExpanded && Progress <= 0)
        {
            child.Measure(new Size(constraint.Width, double.PositiveInfinity));
            return new Size();
        }
        child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        var full = child.DesiredSize;
        return new Size(full.Width, full.Height * Math.Clamp(Progress, 0, 1));
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is UIElement child)
            child.Arrange(new Rect(0, 0, arrangeSize.Width, child.DesiredSize.Height));
        return arrangeSize;
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
