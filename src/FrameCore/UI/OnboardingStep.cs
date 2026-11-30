using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace FrameCore.UI;

public enum OnboardingStepState { Upcoming, Active, Done }

/// <summary>One node of the onboarding stepper: numbered circle (check mark once done) and title. Theme brushes are
/// resource references, so a theme switch recolors it live.</summary>
public sealed class OnboardingStep : ContentControl
{
    private static readonly Geometry CheckGeometry = Freeze(Geometry.Parse("M 7.5,12.5 L 10.5,15.5 L 16.5,9"));

    private readonly Ellipse _circle = new() { StrokeThickness = 1.5 };
    private readonly TextBlock _number = new()
    {
        FontWeight = FontWeights.SemiBold, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Path _check = new()
    {
        Data = CheckGeometry, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round, Opacity = 0, Width = 24, Height = 24
    };
    private readonly TextBlock _title = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0) };
    private readonly ScaleTransform _pop = new(1, 1);
    private OnboardingStepState _state = (OnboardingStepState)(-1);
    private bool _showTitle = true;

    public OnboardingStep()
    {
        Focusable = false;
        IsTabStop = false;
        _number.SetResourceReference(TextBlock.FontFamilyProperty, "F.Number");
        _title.SetResourceReference(TextBlock.FontFamilyProperty, "F.UI");
        var badge = new Grid { Width = 24, Height = 24, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _pop };
        badge.Children.Add(_circle);
        badge.Children.Add(_number);
        badge.Children.Add(_check);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(badge);
        row.Children.Add(_title);
        Content = row;
        SetState(OnboardingStepState.Upcoming, animate: false);
    }

    public int Number
    {
        get => int.TryParse(_number.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        set => _number.Text = value.ToString(CultureInfo.InvariantCulture);
    }

    public string Title
    {
        get => _title.Text;
        set => _title.Text = value;
    }

    /// <summary>Compact stepper: only the active step shows its title.</summary>
    public bool ShowTitle
    {
        get => _showTitle;
        set { _showTitle = value; ApplyTitleVisibility(); }
    }

    public OnboardingStepState State => _state;

    public void SetState(OnboardingStepState state, bool animate)
    {
        if (state == _state) return;
        _state = state;
        switch (state)
        {
            case OnboardingStepState.Active:
                _circle.SetResourceReference(Shape.FillProperty, "B.Accent");
                _circle.SetResourceReference(Shape.StrokeProperty, "B.RedHot");
                _number.SetResourceReference(TextBlock.ForegroundProperty, "B.OnAccent");
                _title.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
                break;
            case OnboardingStepState.Done:
                _circle.SetResourceReference(Shape.FillProperty, "L.1FFF2038");
                _circle.SetResourceReference(Shape.StrokeProperty, "L.55FF2038");
                _check.SetResourceReference(Shape.StrokeProperty, "B.RedHot");
                _title.SetResourceReference(TextBlock.ForegroundProperty, "B.TextDim");
                break;
            default:
                _circle.Fill = Brushes.Transparent;
                _circle.SetResourceReference(Shape.StrokeProperty, "L.33FFFFFF");
                _number.SetResourceReference(TextBlock.ForegroundProperty, "B.TextMute");
                _title.SetResourceReference(TextBlock.ForegroundProperty, "B.TextMute");
                break;
        }
        bool done = state == OnboardingStepState.Done;
        Fade(_check, done ? 1 : 0, animate);
        Fade(_number, done ? 0 : 1, animate);
        ApplyTitleVisibility();
        AutomationProperties_Set();

        if (animate && state == OnboardingStepState.Active)
        {
            var d = TimeSpan.FromMilliseconds(420);
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
            _pop.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.78, 1, d) { EasingFunction = ease });
            _pop.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.78, 1, d) { EasingFunction = ease });
        }
    }

    private void AutomationProperties_Set()
    {
        string s = _state switch { OnboardingStepState.Active => "aktuell", OnboardingStepState.Done => "erledigt", _ => "offen" };
        System.Windows.Automation.AutomationProperties.SetName(this, $"Schritt {_number.Text}: {_title.Text} ({s})");
    }

    private void ApplyTitleVisibility() =>
        _title.Visibility = _showTitle || _state == OnboardingStepState.Active ? Visibility.Visible : Visibility.Collapsed;

    private static void Fade(UIElement e, double to, bool animate)
    {
        if (!animate)
        {
            e.BeginAnimation(OpacityProperty, null);
            e.Opacity = to;
            return;
        }
        e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(220)));
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}

/// <summary>Resource key (e.g. "I.Chip") → the theme resource (icon geometry); null when unknown.</summary>
public sealed class IconKeyConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key && Application.Current?.TryFindResource(key) is Geometry g ? g : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
