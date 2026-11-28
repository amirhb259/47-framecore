using System.Windows;

namespace ZenkaiBooster.UI;

/// <summary>
/// Inherited attached flag that tells templated, continuously running animations (e.g. the pulsing "active" step of the
/// update overlay) whether they may run. The main window sets it on itself: false while minimized, hidden or while the
/// game is in front, so no storyboard clock keeps ticking when nobody can see it.
/// </summary>
public static class Motion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(Motion),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetEnabled(DependencyObject d) => (bool)d.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject d, bool value) => d.SetValue(EnabledProperty, value);
}
