namespace FrameCore.ViewModels;

/// <summary>
/// ELITE SYSTEM MODE in the unified boost: there is no separate activation – the session includes it automatically
/// (consent in the single start dialog) when this PC qualifies. This part only shows its state; the emergency stop ends the
/// whole boost (see MainViewModel.EmergencyStop.cs).
/// </summary>
public sealed partial class MainViewModel
{
    private bool _eliteActive;
    private string _eliteStatusText = "Wird beim Start geprüft";
    private const string DefaultEliteDetail = "Tiefere Systemoptimierung – wird beim Boost automatisch einbezogen, wenn dieser PC profitiert.";
    private string _eliteDetailText = DefaultEliteDetail;

    public bool EliteActive
    {
        get => _eliteActive;
        private set
        {
            if (_eliteActive == value) return;
            _eliteActive = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Full explanation / last reason (tooltip).</summary>
    public string EliteDetailText
    {
        get => _eliteDetailText;
        private set { if (_eliteDetailText != value) { _eliteDetailText = value; OnPropertyChanged(); } }
    }

    public string EliteStatusText
    {
        get => _eliteStatusText;
        private set { if (_eliteStatusText != value) { _eliteStatusText = value; OnPropertyChanged(); } }
    }

    private void OnEliteChanged(bool active)
    {
        void Apply()
        {
            bool wasActive = EliteActive;
            EliteActive = active;
            if (active)
            {
                EliteStatusText = "Aktiv";
                EliteDetailText = "Elite-Maßnahmen werden einzeln per A/B/A gemessen und nur bei messbarem Vorteil behalten.";
            }
            else
            {
                EliteStatusText = wasActive ? "Abgeschaltet" : "Nicht einbezogen";
                EliteDetailText = wasActive
                    ? "ELITE-Maßnahmen wurden mit dem Boost beendet und zurückgesetzt."
                    : "Bei diesem Boost nicht einbezogen – der Grund steht im Aktionsprotokoll (z. B. Akkubetrieb oder keine sinnvolle Maßnahme auf diesem PC).";
            }
        }
        if (_dispatcher.CheckAccess()) Apply();
        else _dispatcher.BeginInvoke(Apply);
    }

    /// <summary>Resets the Elite display for a new boost / after the boost.</summary>
    private void ResetEliteDisplay()
    {
        EliteActive = false;
        EliteStatusText = "Wird beim Start geprüft";
        EliteDetailText = DefaultEliteDetail;
    }
}
