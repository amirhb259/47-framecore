using System.Collections.ObjectModel;

namespace ZenkaiBooster.ViewModels;

/// <summary>Display state of one step in the update overlay ("pending", "active", "done", "failed").</summary>
public sealed class UpdateStepItem : ObservableObject
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Done = "done";
    public const string Failed = "failed";

    public UpdateStepItem(string title) => Title = title;

    public string Title { get; }

    private string _status = Pending;
    public string Status { get => _status; set => SetField(ref _status, value); }
}

/// <summary>
/// Step indicator of the update overlay (Download → Signatur prüfen → Installation → Neustart), derived from the
/// updater state name. Remembers the last active step so a failure is shown on the step that actually failed.
/// UI thread only.
/// </summary>
public sealed class UpdateStepsViewModel : ObservableObject
{
    private int _lastActive = -1;

    public UpdateStepsViewModel()
    {
        Items = new ObservableCollection<UpdateStepItem>
        {
            new("Download"),
            new("Prüfsumme prüfen"),
            new("Installation"),
            new("Neustart")
        };
    }

    public ObservableCollection<UpdateStepItem> Items { get; }

    private bool _hasFailed;
    public bool HasFailed { get => _hasFailed; private set => SetField(ref _hasFailed, value); }

    /// <summary>Applies an <c>UpdateState</c> by name (Idle, Checking, UpToDate, Available, Downloading, Verifying,
    /// ReadyToInstall, Installing, Failed).</summary>
    public void Apply(string? state)
    {
        switch (state)
        {
            case "Downloading": SetProgress(0, activeIsRunning: true); break;
            case "Verifying": SetProgress(1, activeIsRunning: true); break;
            case "ReadyToInstall": SetProgress(2, activeIsRunning: false); break;
            case "Installing": SetProgress(2, activeIsRunning: true); break;
            case "Failed":
                for (int i = 0; i < Items.Count; i++)
                {
                    Items[i].Status = _lastActive < 0 ? UpdateStepItem.Pending
                        : i < _lastActive ? UpdateStepItem.Done
                        : i == _lastActive ? UpdateStepItem.Failed
                        : UpdateStepItem.Pending;
                }
                HasFailed = _lastActive >= 0;
                break;
            default:
                _lastActive = -1;
                HasFailed = false;
                foreach (var item in Items) item.Status = UpdateStepItem.Pending;
                break;
        }
    }

    /// <param name="index">The current step; earlier steps are done.</param>
    /// <param name="activeIsRunning">False = the step is next but not running yet (e.g. ready to install).</param>
    private void SetProgress(int index, bool activeIsRunning)
    {
        _lastActive = index;
        HasFailed = false;
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].Status = i < index ? UpdateStepItem.Done
                : i == index && activeIsRunning ? UpdateStepItem.Active
                : UpdateStepItem.Pending;
        }
    }
}
