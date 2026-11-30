using System.Collections.ObjectModel;
using FrameCore.Core;

namespace FrameCore.ViewModels;

/// <summary>How the onboarding was opened.</summary>
public enum OnboardingMode
{
    /// <summary>First launch: the reading times apply and only „47 FRAMECORE STARTEN“ leaves it (saved as finished).</summary>
    FirstRun,
    /// <summary>Opened again from the settings: no reading times, can be closed at any time, nothing is saved.</summary>
    Review
}

/// <summary>One line of a requirement card (label, value as published by Zenkai, icon resource key).</summary>
public sealed record SpecRow(string Label, string Value, string IconKey)
{
    /// <summary>Shown text: for CPU and GPU each alternative ("Intel … / AMD …") starts on its own line – same characters as
    /// <see cref="Value"/>, which keeps the published wording verbatim.</summary>
    public string DisplayValue => Label is "CPU" or "GPU" ? Value.Replace(" / ", " /\n", StringComparison.Ordinal) : Value;
}

/// <summary>Collapsible card on page 1 – one tier of the Zenkai system requirements.</summary>
public sealed class RequirementTier : ObservableObject
{
    private bool _isExpanded;

    public RequirementTier(string title, string fps, string subtitle, string iconKey, bool isHighlighted, IReadOnlyList<SpecRow> rows)
    {
        Title = title;
        Fps = fps;
        Subtitle = subtitle;
        IconKey = iconKey;
        IsHighlighted = isHighlighted;
        Rows = rows;
    }

    public string Title { get; }
    public string Fps { get; }
    public string Subtitle { get; }
    public string IconKey { get; }
    public bool IsHighlighted { get; }
    public IReadOnlyList<SpecRow> Rows { get; }
    public string AutomationName => $"{Title}, {Fps}";

    public bool IsExpanded { get => _isExpanded; set => SetField(ref _isExpanded, value); }
}

/// <summary>Numbered instruction step; <see cref="Number"/> is 1-based.</summary>
public sealed record GuideStep(int Number, string Text);

/// <summary>Collapsible card on page 2 – one OCCT stability check.</summary>
public sealed class DiagnosticGuide : ObservableObject
{
    private bool _isExpanded;

    public DiagnosticGuide(string title, string purpose, string duration, string iconKey, IReadOnlyList<string> steps,
        IReadOnlyList<string> watch, IReadOnlyList<string>? paragraphs = null, string? warning = null)
    {
        Title = title;
        Purpose = purpose;
        Duration = duration;
        IconKey = iconKey;
        Steps = steps.Select((s, i) => new GuideStep(i + 1, s)).ToList();
        Watch = watch;
        Paragraphs = paragraphs ?? Array.Empty<string>();
        Warning = warning;
    }

    public string Title { get; }
    public string Purpose { get; }
    /// <summary>Recommended first-check duration ("30 Min."), empty when the card has no test procedure.</summary>
    public string Duration { get; }
    public string IconKey { get; }
    public IReadOnlyList<GuideStep> Steps { get; }
    public IReadOnlyList<string> Watch { get; }
    public IReadOnlyList<string> Paragraphs { get; }
    public string? Warning { get; }
    public bool HasSteps => Steps.Count > 0;
    public bool HasDuration => Duration.Length > 0;
    public string AutomationName => HasDuration ? $"{Title}, empfohlene Dauer {Duration}" : Title;

    public bool IsExpanded { get => _isExpanded; set => SetField(ref _isExpanded, value); }
}

/// <summary>
/// First-launch onboarding (three pages: Zenkai system requirements, stability and OCCT diagnosis, further help). Pure
/// presentation logic: it never changes the system, needs no administrator rights and writes nothing itself – finishing
/// calls the owner's callback, which persists the completion (first run only). The reading time of a page counts on the
/// monotonic clock while that page is shown (<see cref="OnboardingCountdown"/>); the view polls <see cref="Tick"/> while
/// <see cref="IsCountingDown"/> is true.
/// </summary>
public sealed class OnboardingViewModel : ObservableObject
{
    public const int PageCount = 3;
    public const string OcctDownloadUrl = "https://www.ocbase.com/download-personal";
    public static readonly TimeSpan RequirementsReadingTime = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan StabilityReadingTime = TimeSpan.FromSeconds(20);

    private readonly OnboardingCountdown[] _countdowns;
    private readonly Action _finished;
    private readonly Action? _closed;
    private readonly Action<string> _openUrl;
    private int _page;
    private int _lastRemaining = -1;
    private bool _lastCanGoNext;
    private bool _isFinished;

    /// <param name="mode">First run (reading times, completion is saved) or review from the settings.</param>
    /// <param name="finished">„47 FRAMECORE STARTEN“ was clicked (called once).</param>
    /// <param name="closed">Review only: closed without finishing.</param>
    /// <param name="openUrl">Opens the OCCT download page in the browser (only on an explicit click).</param>
    /// <param name="timestamp">Monotonic clock for the reading times (tests); default <see cref="System.Diagnostics.Stopwatch"/>.</param>
    /// <param name="ticksPerSecond">Frequency of <paramref name="timestamp"/>.</param>
    public OnboardingViewModel(OnboardingMode mode, Action finished, Action? closed, Action<string> openUrl,
        Func<long>? timestamp = null, long ticksPerSecond = 0)
    {
        Mode = mode;
        _finished = finished ?? throw new ArgumentNullException(nameof(finished));
        _closed = closed;
        _openUrl = openUrl ?? throw new ArgumentNullException(nameof(openUrl));
        bool timed = mode == OnboardingMode.FirstRun;
        _countdowns = new[]
        {
            new OnboardingCountdown(timed ? RequirementsReadingTime : TimeSpan.Zero, timestamp, ticksPerSecond),
            new OnboardingCountdown(timed ? StabilityReadingTime : TimeSpan.Zero, timestamp, ticksPerSecond),
            new OnboardingCountdown(TimeSpan.Zero, timestamp, ticksPerSecond),
        };
        _countdowns[0].Resume();

        NextCommand = new RelayCommand(GoNext, () => CanGoNext && !IsLastPage);
        BackCommand = new RelayCommand(GoBack, () => !IsFirstPage && !_isFinished);
        FinishCommand = new RelayCommand(Finish, () => IsLastPage && !_isFinished);
        CloseCommand = new RelayCommand(Close, () => IsReview && !_isFinished);
        OpenOcctCommand = new RelayCommand(() => _openUrl(OcctDownloadUrl));
        SnapshotCountdown();
    }

    public OnboardingMode Mode { get; }
    public bool IsReview => Mode == OnboardingMode.Review;
    public bool IsFinished => _isFinished;

    public RelayCommand NextCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand FinishCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand OpenOcctCommand { get; }

    // ------------------------------------------------------------------ navigation
    /// <summary>0-based page index.</summary>
    public int Page
    {
        get => _page;
        private set
        {
            if (value == _page || value < 0 || value >= PageCount) return;
            _countdowns[_page].Pause();
            LastDirection = value > _page ? 1 : -1;
            _page = value;
            _countdowns[_page].Resume();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFirstPage));
            OnPropertyChanged(nameof(IsLastPage));
            OnPropertyChanged(nameof(StepText));
            OnPropertyChanged(nameof(FooterHint));
            SnapshotCountdown(force: true);
        }
    }

    /// <summary>+1 after „Weiter“, −1 after „Zurück“ (direction of the page transition).</summary>
    public int LastDirection { get; private set; } = 1;

    public bool IsFirstPage => _page == 0;
    public bool IsLastPage => _page == PageCount - 1;
    public string StepText => $"Schritt {_page + 1} von {PageCount}";

    public static IReadOnlyList<string> StepTitles { get; } = new[] { "Systemanforderungen", "Stabilität & Diagnose", "Abschluss" };

    public string FooterHint => _page switch
    {
        0 => "Angaben laut Zenkai · keine Leistungsgarantie von 47 FRAMECORE",
        1 => "Die Tests sind freiwillig – 47 FRAMECORE startet oder installiert nichts.",
        _ => "Diese Einführung kannst du später unter Einstellungen → Allgemein erneut öffnen (nicht während eines Boosts)."
    };

    // ------------------------------------------------------------------ reading time
    private OnboardingCountdown Current => _countdowns[_page];

    /// <summary>„Weiter“ is unlocked (the reading time of this page has passed).</summary>
    public bool CanGoNext => Current.IsComplete;

    public bool IsCountingDown => !Current.IsComplete;

    /// <summary>Whole seconds until „Weiter“ unlocks.</summary>
    public int RemainingSeconds => Current.RemainingSeconds;

    public TimeSpan Remaining => Current.Remaining;

    /// <summary>0 … 1 of the reading time of this page.</summary>
    public double CountdownFraction => Current.Fraction;

    public string CountdownAutomationText => CanGoNext ? "Weiter ist verfügbar" : $"Weiter in {RemainingSeconds} Sekunden";

    /// <summary>Called by the view while <see cref="IsCountingDown"/> (a few times per second). Raises change notifications
    /// only when the shown second or the unlock state changed.</summary>
    public void Tick() => SnapshotCountdown();

    private void SnapshotCountdown(bool force = false)
    {
        int remaining = Current.RemainingSeconds;
        bool canGo = Current.IsComplete;
        if (!force && remaining == _lastRemaining && canGo == _lastCanGoNext) return;
        bool unlockedChanged = canGo != _lastCanGoNext;
        _lastRemaining = remaining;
        _lastCanGoNext = canGo;
        OnPropertyChanged(nameof(RemainingSeconds));
        OnPropertyChanged(nameof(CountdownAutomationText));
        if (force || unlockedChanged)
        {
            OnPropertyChanged(nameof(CanGoNext));
            OnPropertyChanged(nameof(IsCountingDown));
        }
        NextCommand?.RaiseCanExecuteChanged();
        BackCommand?.RaiseCanExecuteChanged();
        FinishCommand?.RaiseCanExecuteChanged();
    }

    private void GoNext()
    {
        SnapshotCountdown();
        if (!CanGoNext || IsLastPage || _isFinished) return; // the reading time is enforced here too, not only by the button
        Page = _page + 1;
    }

    private void GoBack()
    {
        if (IsFirstPage || _isFinished) return;
        Page = _page - 1;
    }

    private void Finish()
    {
        if (!IsLastPage || _isFinished) return;
        _isFinished = true;
        foreach (var c in _countdowns) c.Pause();
        OnPropertyChanged(nameof(IsFinished));
        SnapshotCountdown(force: true);
        _finished();
    }

#if DEBUG
    /// <summary>DEBUG design preview only: shows a page directly (screenshots), ignoring the reading time of earlier pages.</summary>
    internal void JumpToPageForPreview(int page) => Page = Math.Clamp(page, 0, PageCount - 1);
#endif

    private void Close()
    {
        if (!IsReview || _isFinished) return;
        _isFinished = true;
        foreach (var c in _countdowns) c.Pause();
        OnPropertyChanged(nameof(IsFinished));
        _closed?.Invoke();
    }

    // ------------------------------------------------------------------ content: page 1
    public ObservableCollection<RequirementTier> Requirements { get; } = new()
    {
        new RequirementTier("Minimum", "30 FPS", "Mindestausstattung", "I.Gauge", false, new SpecRow[]
        {
            new("Betriebssystem", "Windows 10 (x64)", "I.Monitor"),
            new("CPU", "Intel Core i5-6600K / AMD Ryzen 5 1600", "I.Chip"),
            new("RAM", "16 GB", "I.Memory"),
            new("GPU", "NVIDIA GeForce GTX 1060 6 GB / AMD Radeon RX 580 8 GB", "I.Gpu"),
            new("Speicherplatz", "50 GB SSD", "I.Disk"),
            new("Grafikfunktionen", "DirectX / Shader Model 5.0", "I.Layers"),
        }),
        new RequirementTier("Empfohlen", "60 FPS", "Empfohlene Ausstattung", "I.TrendUp", true, new SpecRow[]
        {
            new("Betriebssystem", "Windows 10 / 11 (x64)", "I.Monitor"),
            new("CPU", "Intel Core i7-10700K / AMD Ryzen 7 5800X", "I.Chip"),
            new("RAM", "16 GB", "I.Memory"),
            new("GPU", "NVIDIA GeForce RTX 3070 / AMD Radeon RX 6800 XT", "I.Gpu"),
            new("Speicherplatz", "50 GB NVMe SSD", "I.Disk"),
            new("Grafikfunktionen", "DirectX / Shader Model 5.0", "I.Layers"),
        }),
        new RequirementTier("Oberklasse", "144+ FPS", "High-End-Ausstattung", "I.Bolt", false, new SpecRow[]
        {
            new("Betriebssystem", "Windows 11 (x64)", "I.Monitor"),
            new("CPU", "Intel Core i9-14900K / AMD Ryzen 9 7950X", "I.Chip"),
            new("RAM", "32 GB", "I.Memory"),
            new("GPU", "NVIDIA GeForce RTX 5070 / AMD Radeon RX 9070 XT", "I.Gpu"),
            new("Speicherplatz", "50 GB NVMe SSD", "I.Disk"),
            new("Grafikfunktionen", "DirectX / Shader Model 5.0", "I.Layers"),
        }),
    };

    // ------------------------------------------------------------------ content: page 2
    // OCCT labels: English interface of OCCT 17.2 (OCBASE support documentation). Only options that exist there are named;
    // the German interface (available since 17.2) may word them differently – the hint on the page says so.
    public ObservableCollection<DiagnosticGuide> Diagnostics { get; } = new()
    {
        new DiagnosticGuide("VRAM-Test", "Erkennt mögliche Instabilität des Grafikspeichers, Grafikfehler und Treiberabstürze.",
            "30 Min.", "I.Vram",
            new[]
            {
                "Zenkai und andere Programme schließen, die die Grafikkarte nutzen.",
                "OCCT öffnen und die Stabilitätstests aufrufen.",
                "Den Test „VRAM“ auswählen.",
                "Unter „Graphic card“ die dedizierte Grafikkarte auswählen.",
                "„Memory“ auf 80 % lassen (Standard) – nur, wenn so viel Grafikspeicher frei ist.",
                "„Duration“ von „Infinite“ auf „Fixed“ umstellen und 30 Minuten eintragen.",
                "Test starten und bis zum Ende laufen lassen.",
            },
            new[]
            {
                "Fehlermeldungen im „Log“ und die Statusanzeige",
                "Grafikkarten- und Speichertemperatur in der Überwachung",
                "Bildfehler, Flackern oder ein Treiber-Neustart",
            }),
        new DiagnosticGuide("GPU-Test", "Erkennt mögliche Instabilität der Grafikkarte, Treiber-Timeouts und Black-Screens.",
            "30 Min.", "I.Gpu",
            new[]
            {
                "OCCT öffnen und die Stabilitätstests aufrufen.",
                "Den Test „3D Adaptive“ auswählen.",
                "Bei mehreren Grafikkarten über „Graphic card“ die dedizierte auswählen.",
                "Unter „Test type“ „Variable“ wählen – wechselnde Last statt gleichbleibender.",
                "„Duration“ auf „Fixed“ und 30 Minuten stellen.",
                "Test starten und bis zum Ende laufen lassen.",
            },
            new[]
            {
                "Fehler im „Log“ und die Statusanzeige",
                "Temperaturen der Grafikkarte",
                "Schwarzer Bildschirm oder abgestürzter Treiber",
            }),
        new DiagnosticGuide("RAM-Test", "Erkennt mögliche Instabilität des Arbeitsspeichers, Freezes und Programmabstürze.",
            "60 Min.", "I.Memory",
            new[]
            {
                "Andere Programme schließen, die viel Arbeitsspeicher belegen.",
                "OCCT öffnen und den Test „Memory“ auswählen.",
                "„Test Type“ auf der Voreinstellung „Legacy“ lassen.",
                "„Memory“ auf höchstens 80 % des Arbeitsspeichers stellen (Standard: 80 %).",
                "„Instruction set“ und „Threads“ auf „Auto“ lassen.",
                "„Duration“ auf „Fixed“ und 60 Minuten stellen.",
                "Test starten und bis zum Ende laufen lassen.",
            },
            new[]
            {
                "Fehlermeldungen im „Log“ und die Statusanzeige",
                "Einfrieren oder Abstürze während des Tests",
            }),
        new DiagnosticGuide("CPU-Test", "Erkennt mögliche Instabilität des Prozessors und temperaturbedingte Probleme.",
            "30 Min.", "I.Chip",
            new[]
            {
                "OCCT öffnen und den Test „CPU“ auswählen.",
                "„Mode“ auf „Normal“ lassen (normale Intensität).",
                "„Instruction set“ auf „Auto“ lassen – OCCT wählt einen unterstützten Befehlssatz.",
                "„Thread settings“ auf „Auto“ lassen, damit alle Kerne gleichzeitig belastet werden (nicht „Core cycling“).",
                "„Duration“ auf „Fixed“ und 30 Minuten stellen.",
                "Test starten und bis zum Ende laufen lassen.",
            },
            new[]
            {
                "Prozessortemperatur in der Überwachung",
                "Fehler im „Log“ und die Statusanzeige",
            }),
        new DiagnosticGuide("Stromversorgung", "Mögliche Zusammenhänge zwischen Netzteil, plötzlichen Abschaltungen und Neustarts.",
            "", "I.Plug",
            Array.Empty<string>(),
            Array.Empty<string>(),
            new[]
            {
                "Schaltet sich der PC unter Last plötzlich ab oder startet ohne Fehlermeldung neu – oft erst, wenn Prozessor und " +
                "Grafikkarte gleichzeitig stark arbeiten –, kann die Stromversorgung beteiligt sein. Auch Überhitzung, Treiber " +
                "oder instabile Einstellungen kommen als Ursache in Frage.",
                "Der Test „Power“ in OCCT belastet Prozessor und Grafikkarte gleichzeitig und erzeugt dadurch eine " +
                "außergewöhnlich hohe Gesamtlast und Leistungsaufnahme.",
            },
            "Den Power-Test nicht auf Systemen ausführen, die bereits instabil sind oder überhitzen. Bei Verdacht auf ein " +
            "Netzteilproblem zuerst den PC-Hersteller oder einen Fachbetrieb kontaktieren."),
    };

    public IReadOnlyList<string> GeneralTestHints { get; } = new[]
    {
        "Den FRAMECORE-Boost vor den Tests vollständig beenden.",
        "Tests einzeln nacheinander durchführen.",
        "Wichtige Dateien vorher speichern.",
        "Temperaturen und die Grenzwerte der Hersteller beachten.",
        "Bei Fehlern, kritischen Temperaturen oder ungewöhnlichem Verhalten den Test abbrechen.",
        "Null Fehler sind wünschenswert, garantieren aber keine vollständige Systemstabilität.",
        "Ein Fehler bedeutet nicht automatisch, dass eine bestimmte Komponente physisch defekt ist.",
    };
}
