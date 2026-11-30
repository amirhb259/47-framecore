using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// Search panel ↔ next state. Entering the search fades the radar panel in; leaving it (nanos world found, or any other
/// state) plays the radar's lock-on and fades/zooms the panel out while the next panel already fades in – both start in
/// the same frame, so the detection never waits for an animation. Without "Animationen in Windows anzeigen" the switch is
/// instant.
/// </summary>
public partial class MainWindow
{
    private static readonly Duration SearchExitDuration = new(TimeSpan.FromMilliseconds(320));
    private bool _searchShown;

    private void SyncSearchingPanel()
    {
        bool searching = _vm.State == AppState.Searching;
        if (searching == _searchShown && (searching || SearchingPanel.Visibility == Visibility.Collapsed)) return;
        _searchShown = searching;
        var scale = (ScaleTransform)SearchingPanel.RenderTransform;
        SearchingPanel.RenderTransformOrigin = new Point(0.5, 0.45);

        if (searching)
        {
            SearchingPanel.BeginAnimation(OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
            SearchingPanel.Opacity = 1;
            SearchingPanel.IsHitTestVisible = true;
            SearchingPanel.Visibility = Visibility.Visible;
            AnimateIn(SearchingPanel, fromY: 0);
            return;
        }

        SearchingPanel.IsHitTestVisible = false;
        if (!IsLoaded || !AnimationsAllowed || !IsVisible)
        {
            SearchingPanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (_vm.State == AppState.Ready) Radar.PlayLockOn();   // found: the ring locks onto the centre
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, SearchExitDuration) { EasingFunction = ease };
        fade.Completed += (_, _) => { if (!_searchShown) SearchingPanel.Visibility = Visibility.Collapsed; };
        SearchingPanel.BeginAnimation(OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.06, SearchExitDuration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.06, SearchExitDuration) { EasingFunction = ease });
    }
}
