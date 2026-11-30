using System.Diagnostics;
using ZenkaiBooster.Core;
using ZenkaiBooster.Update;

namespace ZenkaiBooster.ViewModels;

/// <summary>
/// Einstellungen → Rechtliches: license terms (embedded LICENSE.md), privacy and safety summary of the app, and links to
/// links to the GitHub repository. Only the fixed URLs below can be opened – never text from config or network.
/// </summary>
public sealed partial class MainViewModel
{
    public const string TabLegal = "legal";

    /// <summary>Link targets (CommandParameter → URL). Fixed at compile time; GitHub only.</summary>
    internal static readonly IReadOnlyDictionary<string, string> LegalLinks = new Dictionary<string, string>
    {
        ["releases"] = AppInfo.RepoUrl + "/releases",
        ["sicherheit"] = AppInfo.RepoUrl + "/blob/main/SECURITY.md",
        ["quellcode"] = AppInfo.RepoUrl,
    };

    private bool _isLicenseExpanded;
    private RelayCommand? _toggleLicenseCommand, _openLegalLinkCommand;

    public string LicenseMarkdown => AppInfo.LicenseText;
    public string LegalVersionLine => $"{AppInfo.ProductName} {AppInfo.DisplayVersion} · Proprietäre Freeware – kostenlos";

    public bool IsLicenseExpanded { get => _isLicenseExpanded; set => SetField(ref _isLicenseExpanded, value); }

    public RelayCommand ToggleLicenseCommand => _toggleLicenseCommand ??= new RelayCommand(() => IsLicenseExpanded = !IsLicenseExpanded);

    public RelayCommand OpenLegalLinkCommand => _openLegalLinkCommand ??= new RelayCommand(p =>
    {
        if (p is string key && LegalLinks.TryGetValue(key, out string? url)) OpenUrl(url);
    });

    /// <summary>
    /// Opens an https URL in the default browser – always as the desktop user. While boosting this process runs elevated;
    /// a browser must never inherit administrator rights, so then the shell's token is used and there is no elevated fallback.
    /// </summary>
    private void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            if (Elevation.IsElevated)
            {
                string explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                using var p = ProcessLauncher.StartUnelevated(explorer, new[] { uri.AbsoluteUri }, Environment.CurrentDirectory,
                    allowElevatedFallback: false);
                if (p is null) AddLog($"Link nicht geöffnet (Administratormodus) – bitte im Browser aufrufen: {uri.AbsoluteUri}");
                return;
            }
            using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("UI", $"Link konnte nicht geöffnet werden: {uri.AbsoluteUri}", ex);
            AddLog($"Link konnte nicht geöffnet werden – bitte im Browser aufrufen: {uri.AbsoluteUri}");
        }
    }
}
