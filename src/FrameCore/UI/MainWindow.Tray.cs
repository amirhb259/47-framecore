using System.Windows;

namespace FrameCore.UI;

/// <summary>Notification-area mode (Einstellungen → „Minimierter Start im System-Tray“).</summary>
public partial class MainWindow
{
    private TrayIcon? _tray;

    /// <summary>Set by App before Show(): start hidden in the notification area (autostart with --tray, or the setting).</summary>
    public bool StartHiddenInTray { get; set; }

    private void InitializeTray()
    {
        _vm.TrayModeChanged += enabled => Dispatcher.BeginInvoke(new Action(() => SetTrayMode(enabled)));
        // e.g. emergency stop while playing: the in-app toast is not visible when the window is hidden in the tray
        _vm.BackgroundNotice += (title, text) =>
        {
            if (!IsVisible || WindowState == WindowState.Minimized) _tray?.ShowNotification(title, text, warning: title.Contains("unvollständig"));
        };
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
            _tray = new TrayIcon("47 FRAMECORE", RestoreFromTray, () => Close());
        }
        else if (!enabled && _tray is not null)
        {
            _tray.Dispose();
            _tray = null;
            // Tray mode switched off while hidden: bring the window back. Not when the window is closing – Show() on a
            // closed window threw at every exit with tray mode on (unhandled exception + emergency restore).
            if (!IsVisible && !_closed && !_restoreScheduled) RestoreFromTray();
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
