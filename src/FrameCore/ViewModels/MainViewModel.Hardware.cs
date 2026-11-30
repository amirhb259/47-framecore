using System.Collections.ObjectModel;
using FrameCore.Core;
using FrameCore.Hardware;

namespace FrameCore.ViewModels;

/// <summary>System profile panel: what the hardware engine detected on this PC (read-only, nothing is changed).</summary>
public sealed partial class MainViewModel
{
    /// <summary>German summary lines (CPU, RAM, GPUs, storage, platform, OS) – filled once detection finished.</summary>
    public ObservableCollection<string> HardwareLines { get; } = new();

    /// <summary>German reasons that decided the performance class.</summary>
    public ObservableCollection<string> HardwareTierReasons { get; } = new();

    private string _hardwareTierText = "wird ermittelt …";
    public string HardwareTierText { get => _hardwareTierText; private set => SetField(ref _hardwareTierText, value); }

    private bool _isSystemProfileOpen;
    public bool IsSystemProfileOpen { get => _isSystemProfileOpen; set => SetField(ref _isSystemProfileOpen, value); }

    private RelayCommand? _openSystemProfileCommand, _closeSystemProfileCommand, _redetectHardwareCommand;
    public RelayCommand OpenSystemProfileCommand => _openSystemProfileCommand ??= new RelayCommand(() => IsSystemProfileOpen = true);
    public RelayCommand CloseSystemProfileCommand => _closeSystemProfileCommand ??= new RelayCommand(() => IsSystemProfileOpen = false);
    public RelayCommand RedetectHardwareCommand => _redetectHardwareCommand ??= new RelayCommand(() => LoadHardwareProfile(refresh: true));

    /// <summary>Detection takes tens of milliseconds (SMBIOS, storage IOCTLs) – always off the UI thread.</summary>
    private void LoadHardwareProfile(bool refresh)
    {
#if DEBUG
        if (DemoMode.IsActive)
        {
            // Screenshot mode: never read (or show) the real hardware of this PC.
            HardwareLines.Clear();
            foreach (var line in DemoMode.HardwareLines) HardwareLines.Add(line);
            HardwareTierReasons.Clear();
            foreach (var r in DemoMode.TierReasons) HardwareTierReasons.Add(r);
            HardwareTierText = "Oberklasse (Demo)";
            return;
        }
#endif
        HardwareTierText = "wird ermittelt …";
        Task.Run(() => refresh ? HardwareDetector.Refresh() : HardwareDetector.Current).ContinueWith(t =>
        {
            if (t.IsFaulted || t.Result is null)
            {
                Log.Warn(Src, "Hardwareprofil konnte nicht ermittelt werden.", t.Exception?.GetBaseException());
                Post(() => HardwareTierText = "nicht ermittelbar");
                return;
            }
            var p = t.Result;
            Post(() =>
            {
                HardwareLines.Clear();
                foreach (var line in p.SummaryLines) HardwareLines.Add(line);
                HardwareTierReasons.Clear();
                foreach (var r in p.TierReasons) HardwareTierReasons.Add(r);
                HardwareTierText = HardwareDetector.TierText(p.Tier);
            });
        }, TaskScheduler.Default);
    }
}
