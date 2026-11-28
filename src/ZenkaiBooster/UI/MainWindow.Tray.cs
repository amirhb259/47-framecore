using System.Windows;

namespace ZenkaiBooster.UI;

/// <summary>Notification-area mode (Einstellungen → „Minimierter Start im System-Tray“).</summary>
public partial class MainWindow
{
    private TrayIcon? _tray;

    /// <summary>Set by App before Show(): start hidden in the notification area (autostart with --tray, or the setting).</summary>
    public bool StartHiddenInTray { get; set; }

    private void InitializeTray()
    {
        _vm.TrayModeChanged += enabled => Dispatcher.BeginInvoke(new Action(() => SetTrayMode(enabled)));
        SetTrayMode(_vm.StartMinimizedToTray || StartHiddenInTray);
        StateChanged += (_, _) =>
        {
            // with the tray mode on, minimizing hides the window into the notification area
            if (WindowState == WindowState.Minimized && _tray is { IsVisible: true }) Hide();
        };
        if (StartHiddenInTray)
        {
            EventHandler? once = null;
            once = (_, _) =>
            {
                ContentRendered -= once;
                if (_tray is { IsVisible: true }) Hide();
            };
            ContentRendered += once;
        }
        Closed += (_, _) => SetTrayMode(false);
    }

    private void SetTrayMode(bool enabled)
    {
        if (enabled && _tray is null)
        {
            _tray = new TrayIcon("47 ZENKAI BOOSTER", RestoreFromTray, () => Close());
        }
        else if (!enabled && _tray is not null)
        {
            _tray.Dispose();
            _tray = null;
            if (!IsVisible) RestoreFromTray();
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
