using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZenkaiBooster.UI;

/// <summary>Settings panel: open/close animation, gear rotation, backdrop/Esc closing, hex accent entry.</summary>
public partial class MainWindow
{
    private void InitializeSettingsUi()
    {
        _vm.PropertyChanged += OnSettingsVmPropertyChanged;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _vm.IsSettingsOpen)
            {
                _vm.IsSettingsOpen = false;
                e.Handled = true;
            }
        };
    }

    private void OnSettingsVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ViewModels.MainViewModel.IsSettingsOpen)) return;
        bool open = _vm.IsSettingsOpen;
        bool animate = SystemParameters.ClientAreaAnimation;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(animate ? 200 : 0);
        GearRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(open ? 90 : 0, d) { EasingFunction = ease });
        if (!open) return;
        SettingsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = ease });
        SettingsScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, d) { EasingFunction = ease });
        SettingsScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, d) { EasingFunction = ease });
    }

    private void SettingsBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _vm.IsSettingsOpen = false;

    private void SettingsAccent_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }
}
