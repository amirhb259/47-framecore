using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZenkaiBooster.Update;

/// <summary>
/// Small, non-closable status window of the update helper (built in code – the helper must not depend on the main UI).
/// Shows the current step with an indeterminate progress bar; closed by the app when the helper finishes.
/// </summary>
internal sealed class UpdateHelperWindow : Window
{
    private readonly TextBlock _status;
    private bool _allowClose;

    public UpdateHelperWindow(string targetVersion)
    {
        Title = "47 ZENKAI BOOSTER – Update";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = true;
        Background = Brush(0x0E, 0x0E, 0x12);
        BorderBrush = Brush(0xFF, 0x20, 0x38);
        BorderThickness = new Thickness(1);

        var title = new TextBlock
        {
            Text = $"47 ZENKAI BOOSTER wird auf {targetVersion} aktualisiert",
            Foreground = Brush(0xF4, 0xF4, 0xF5),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _status = new TextBlock
        {
            Text = "Update wird vorbereitet …",
            Foreground = Brush(0xA1, 0xA1, 0xAA),
            FontSize = 12.5,
            Margin = new Thickness(0, 8, 0, 14),
            TextWrapping = TextWrapping.Wrap
        };
        var bar = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4,
            Foreground = Brush(0xFF, 0x20, 0x38),
            Background = Brush(0x1C, 0x1C, 0x22),
            BorderThickness = new Thickness(0)
        };
        var hint = new TextBlock
        {
            Text = "Bitte nicht ausschalten – die Anwendung startet danach automatisch neu.",
            Foreground = Brush(0x6E, 0x6E, 0x7A),
            FontSize = 11,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };

        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        panel.Children.Add(title);
        panel.Children.Add(_status);
        panel.Children.Add(bar);
        panel.Children.Add(hint);
        Content = panel;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove(); };
        Closing += (_, e) => { if (!_allowClose) e.Cancel = true; };
    }

    public void SetStatus(string text) => _status.Text = text;

    public void CloseFinal()
    {
        _allowClose = true;
        Close();
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
