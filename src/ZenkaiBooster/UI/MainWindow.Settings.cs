using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ZenkaiBooster.ViewModels;

namespace ZenkaiBooster.UI;

/// <summary>
/// Settings panel: open animation (fade/scale, gear turns), section switching (fade + short slide), backdrop/Esc closing,
/// shortcut recording and the hex accent field.
/// </summary>
public partial class MainWindow
{
    private void InitializeSettingsUi()
    {
        _vm.PropertyChanged += OnSettingsVmPropertyChanged;
        ShowSettingsSection(animate: false);
        // Preview (tunnel) so a recorded shortcut never reaches buttons/toggles of the panel first.
        PreviewKeyDown += (_, e) =>
        {
            if (!_vm.IsSettingsOpen) return;
            if (_vm.IsSettingsCapturing)
            {
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                if (_vm.HandleSettingsCaptureKey(Keyboard.Modifiers, key)) e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _vm.IsSettingsOpen = false;
                e.Handled = true;
            }
        };
    }

    private void OnSettingsVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SettingsTab):
                ShowSettingsSection(animate: true);
                break;
            case nameof(MainViewModel.IsSettingsOpen):
                AnimateSettingsPanel(_vm.IsSettingsOpen);
                break;
        }
    }

    private static readonly (string Tab, string Title)[] SettingsSections =
    {
        (MainViewModel.TabGeneral, "ALLGEMEIN"),
        (MainViewModel.TabGame, "SPIEL & BOOST"),
        (MainViewModel.TabAppearance, "DARSTELLUNG"),
        (MainViewModel.TabOverlay, "OVERLAY"),
        (MainViewModel.TabUpdates, "UPDATES"),
        (MainViewModel.TabLegal, "RECHTLICHE INFORMATIONEN"),
    };

    private void ShowSettingsSection(bool animate)
    {
        string tab = _vm.SettingsTab;
        SettingsGeneral.Visibility = tab == MainViewModel.TabGeneral ? Visibility.Visible : Visibility.Collapsed;
        SettingsGame.Visibility = tab == MainViewModel.TabGame ? Visibility.Visible : Visibility.Collapsed;
        SettingsAppearance.Visibility = tab == MainViewModel.TabAppearance ? Visibility.Visible : Visibility.Collapsed;
        SettingsOverlay.Visibility = tab == MainViewModel.TabOverlay ? Visibility.Visible : Visibility.Collapsed;
        SettingsUpdates.Visibility = tab == MainViewModel.TabUpdates ? Visibility.Visible : Visibility.Collapsed;
        SettingsLegal.Visibility = tab == MainViewModel.TabLegal ? Visibility.Visible : Visibility.Collapsed;
        SettingsSectionTitle.Text = SettingsSections.First(s => s.Tab == tab).Title;
        foreach (var b in SettingsNavList.Children.OfType<Button>())
            b.Tag = b.CommandParameter as string == tab ? "active" : null;
        if (!animate || !SystemParameters.ClientAreaAnimation) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(170);
        SettingsContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = ease });
        SettingsContentShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, d) { EasingFunction = ease });
    }

    private void AnimateSettingsPanel(bool open)
    {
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
