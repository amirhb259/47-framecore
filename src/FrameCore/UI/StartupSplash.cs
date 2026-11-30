using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using FrameCore.Core;

namespace FrameCore.UI;

/// <summary>
/// Animated start screen. It runs on its own STA thread with its own dispatcher, so its animations stay smooth while the
/// main thread builds the (large) main window – the splash never blocks or delays the start: the app reports real
/// milestones (<see cref="Report"/>) and closes it (<see cref="Complete"/>) as soon as the main window has rendered.
/// The progress bar only eases towards the milestone actually reached; nothing is simulated and there is no minimum
/// display time. Self-contained visuals (no application resources – those belong to the main thread). Honors
/// "Animationen in Windows anzeigen".
/// </summary>
public sealed class StartupSplash
{
    private static readonly Color Bg = Color.FromRgb(0x09, 0x09, 0x0B);
    private static readonly Color Red = Color.FromRgb(0xFF, 0x20, 0x38);
    private static readonly Color RedHot = Color.FromRgb(0xFF, 0x4D, 0x61);
    private static readonly Color Crimson = Color.FromRgb(0x8C, 0x0E, 0x1E);
    private static readonly Color Text = Color.FromRgb(0xF4, 0xF4, 0xF5);
    private static readonly Color TextDim = Color.FromRgb(0xA1, 0xA1, 0xAA);
    private static readonly Color TextMute = Color.FromRgb(0x83, 0x83, 0x8D);

    private const double BarWidth = 360;

    private readonly object _gate = new();
    private readonly Dictionary<int, string> _statusByStep = new();
    private readonly int _totalSteps;
    private readonly string _version;
    private readonly bool _animate;
    private Dispatcher? _dispatcher;
    private Window? _window;
    private TextBlock? _status;
    private ScaleTransform? _barScale;
    private FrameworkElement? _barHead;
    private TranslateTransform? _headShift;
    private string _pendingStatus = "Wird gestartet …";
    private int _pendingSteps;
    private bool _completeRequested;
    private bool _closed;
    private bool _finishing; // splash thread only
    private static int _active;

    /// <summary>Splash threads still running in this process, counted from Show() until the thread has ended (0 once the
    /// start is done; checked by tests and the self-test).</summary>
    public static int ActiveSplashes => Volatile.Read(ref _active);

    private StartupSplash(int totalSteps, string version)
    {
        _totalSteps = Math.Max(1, totalSteps);
        _version = version;
        try { _animate = SystemParameters.ClientAreaAnimation; }
        catch (Exception) { _animate = true; }
    }

    /// <summary>Starts the splash thread and returns at once (never waits for the window).</summary>
    public static StartupSplash Show(int totalSteps, string version)
    {
        var splash = new StartupSplash(totalSteps, version);
        var thread = new Thread(splash.Run) { IsBackground = true, Name = "FrameCoreSplash" };
        thread.SetApartmentState(ApartmentState.STA);
        Interlocked.Increment(ref _active);
        thread.Start();
        return splash;
    }

    /// <summary>A real startup milestone was reached. Thread-safe, non-blocking.</summary>
    public void Report(string status, int completedSteps)
    {
        lock (_gate)
        {
            _pendingStatus = status;
            _pendingSteps = Math.Clamp(completedSteps, 0, _totalSteps);
            _statusByStep[_pendingSteps] = status;
        }
        _dispatcher?.BeginInvoke(new Action(Apply));
    }

    /// <summary>The main window has rendered: progress to 100 %, then the splash fades out. Thread-safe, non-blocking.</summary>
    public void Complete(string status)
    {
        lock (_gate)
        {
            _pendingStatus = status;
            _pendingSteps = _totalSteps;
            _completeRequested = true;
        }
        _dispatcher?.BeginInvoke(new Action(Apply));
    }

    /// <summary>Closes the splash immediately (error dialog, prompt). Thread-safe.</summary>
    public void Abort()
    {
        lock (_gate) _closed = true;
        _dispatcher?.BeginInvoke(new Action(Shutdown));
    }

    // ------------------------------------------------------------------ splash thread
    private void Run()
    {
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            lock (_gate)
            {
                if (_closed) return;
            }
            _window = BuildWindow();
            _window.Show();
#if DEBUG
            ScheduleSnapshot();
#endif
            Apply();
            Dispatcher.Run();
        }
        catch (Exception ex)
        {
            Log.Debug("Splash", "Startbildschirm nicht verfügbar: " + ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _active); // the splash thread ends here – nothing of it keeps running
        }
    }

    private void Apply()
    {
        if (_window is null || _status is null || _barScale is null) return;
        string status;
        int steps;
        bool complete, closed;
        lock (_gate)
        {
            status = _pendingStatus;
            steps = _pendingSteps;
            complete = _completeRequested;
            closed = _closed;
        }
        if (closed) { Shutdown(); return; }
        // Finishing already started: later queued Apply calls must not touch the bar again – replacing its animation would
        // also drop the fade-out and leave an invisible, animating splash behind (found by the resource measurement).
        if (_finishing) return;
#if DEBUG
        if (HoldForSnapshot)
        {
            if (steps > _hold) { steps = _hold; lock (_gate) status = _statusByStep.GetValueOrDefault(_hold, status); }
            complete = false;
        }
#endif
        if (_status.Text != status)
        {
            _status.Text = status;
            if (_animate)
                _status.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220)));
        }
        double target = (double)steps / _totalSteps;
        var d = TimeSpan.FromMilliseconds(_animate ? (complete ? 220 : 380) : 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _barScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, d) { EasingFunction = ease });
        _headShift?.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(BarWidth * target, d) { EasingFunction = ease });
        if (complete)
        {
            _finishing = true;
            FadeOut(startAfter: d); // its own animation: nothing else ever replaces it
        }
    }

    private void FadeOut(TimeSpan startAfter)
    {
        if (_window is null) return;
        if (!_animate) { Shutdown(); return; }
        var root = (FrameworkElement)_window.Content;
        var d = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(0, d) { EasingFunction = ease, BeginTime = startAfter };
        fade.Completed += (_, _) => Shutdown();
        _window.BeginAnimation(UIElement.OpacityProperty, fade);
        if (root.RenderTransform is ScaleTransform s)
        {
            s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.04, d) { EasingFunction = ease, BeginTime = startAfter });
            s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.04, d) { EasingFunction = ease, BeginTime = startAfter });
        }
    }

    private void Shutdown()
    {
        bool wasOpen = _window is not null;
        lock (_gate) _closed = true;
        try { _window?.Close(); }
        catch (Exception ex) { Log.Debug("Splash", "Startbildschirm: " + ex.Message); }
        _window = null;
        _dispatcher?.BeginInvokeShutdown(DispatcherPriority.Background);
        if (wasOpen) Log.Info("Splash", "Startbildschirm geschlossen, Splash-Thread wird beendet.");
    }


#if DEBUG
    // ZB_UI_SPLASH_SNAPSHOT=<png> (+ optional ZB_UI_SPLASH_HOLD=<step>): renders the splash 1.4 s after it appeared and only
    // then lets it finish; the hold caps the shown milestone for the screenshot. Debug builds only.
    private readonly string? _snapshotPath = Environment.GetEnvironmentVariable("ZB_UI_SPLASH_SNAPSHOT");
    private readonly int _hold = int.TryParse(Environment.GetEnvironmentVariable("ZB_UI_SPLASH_HOLD"), out int h) ? h : int.MaxValue;
    private bool _snapshotTaken;

    private bool HoldForSnapshot => !string.IsNullOrWhiteSpace(_snapshotPath) && !_snapshotTaken;

    private void ScheduleSnapshot()
    {
        if (string.IsNullOrWhiteSpace(_snapshotPath) || _window is null) return;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try
            {
                var root = (FrameworkElement)_window!.Content;
                var dpi = VisualTreeHelper.GetDpi(_window);
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX * 2), (int)(root.ActualHeight * dpi.DpiScaleY * 2),
                    dpi.PixelsPerInchX * 2, dpi.PixelsPerInchY * 2, PixelFormats.Pbgra32);
                rtb.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using var fs = System.IO.File.Create(_snapshotPath!);
                enc.Save(fs);
            }
            catch (Exception ex) { Log.Warn("Splash", "Snapshot fehlgeschlagen.", ex); }
            _snapshotTaken = true;
            Apply();
        };
        t.Start();
    }
#endif
    // ------------------------------------------------------------------ visuals
    private Window BuildWindow()
    {
        var w = new Window
        {
            Title = "47 FRAMECORE",
            Width = 560,
            Height = 340,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            UseLayoutRounding = true,
            Focusable = false,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("de-DE"),
        };
        TextOptions.SetTextFormattingMode(w, TextFormattingMode.Ideal);
        w.SourceInitialized += (_, _) => MakeClickThrough(w);

        var display = new FontFamily("Segoe UI Variable Display, Segoe UI");
        var uiFont = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var rootScale = new ScaleTransform(_animate ? 0.965 : 1, _animate ? 0.965 : 1);
        var root = new Grid { RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = rootScale, Opacity = _animate ? 0 : 1 };

        // card
        var card = new Border
        {
            CornerRadius = new CornerRadius(20),
            Background = Frozen(new SolidColorBrush(Bg)),
            BorderThickness = new Thickness(1),
            BorderBrush = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x99, Red.R, Red.G, Red.B), 0), new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0.45),
                new(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF), 1)
            }, new Point(0, 0), new Point(1, 1))),
            ClipToBounds = true,
        };
        root.Children.Add(card);
        var layers = new Grid();
        card.Child = layers;

        // light: soft red glow from the top that breathes slowly
        var glow = new Rectangle
        {
            Fill = Frozen(new RadialGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x5C, Red.R, Red.G, Red.B), 0), new(Color.FromArgb(0x1C, Crimson.R, Crimson.G, Crimson.B), 0.55),
                new(Color.FromArgb(0x00, Crimson.R, Crimson.G, Crimson.B), 1)
            }) { Center = new Point(0.5, -0.05), GradientOrigin = new Point(0.5, -0.05), RadiusX = 0.75, RadiusY = 0.95 }),
            Opacity = 0.8, IsHitTestVisible = false,
        };
        layers.Children.Add(glow);

        // content
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -18, 0, 0) };
        layers.Children.Add(stack);

        // emblem: rotated rounded square + "47", a light sweep passes over it
        var emblemScale = new ScaleTransform(_animate ? 0.6 : 1, _animate ? 0.6 : 1);
        var emblem = new Grid { Width = 74, Height = 74, HorizontalAlignment = HorizontalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = emblemScale };
        var diamondRotate = new RotateTransform(_animate ? 0 : 45);
        var diamond = new Border
        {
            Width = 52, Height = 52, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2.4),
            BorderBrush = Frozen(new LinearGradientBrush(new GradientStopCollection { new(RedHot, 0), new(Red, 0.45), new(Crimson, 1) }, new Point(0, 0), new Point(1, 1))),
            Background = Frozen(new SolidColorBrush(Color.FromArgb(0x26, Red.R, Red.G, Red.B))),
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = diamondRotate,
        };
        emblem.Children.Add(diamond);
        emblem.Children.Add(new TextBlock
        {
            Text = "47", FontFamily = display, FontWeight = FontWeights.SemiBold, FontSize = 22, Foreground = Frozen(new SolidColorBrush(Text)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(emblem);

        // wordmark with a light sweep
        var wordmark = new TextBlock { FontFamily = display, FontWeight = FontWeights.SemiBold, FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        wordmark.Inlines.Add(new System.Windows.Documents.Run("47 ") { Foreground = Frozen(new SolidColorBrush(TextDim)) });
        wordmark.Inlines.Add(new System.Windows.Documents.Run("FRAME") { Foreground = Frozen(new SolidColorBrush(RedHot)) });
        wordmark.Inlines.Add(new System.Windows.Documents.Run("CORE") { Foreground = Frozen(new SolidColorBrush(Text)) });
        var sweepShift = new TranslateTransform(-260, 0);
        var sweepHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        sweepHost.Children.Add(wordmark);
        var sweep = new Rectangle
        {
            Width = 70, Margin = new Thickness(0, 22, 0, 0), IsHitTestVisible = false, RenderTransform = sweepShift,
            Fill = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0), new(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF), 0.5), new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1)
            }, new Point(0, 0), new Point(1, 0))),
            OpacityMask = null,
        };
        sweepHost.Children.Add(sweep);
        sweepHost.ClipToBounds = true;
        stack.Children.Add(sweepHost);

        stack.Children.Add(new TextBlock
        {
            Text = "ONE ENGINE. MAXIMUM PERFORMANCE.", FontFamily = uiFont, FontWeight = FontWeights.SemiBold, FontSize = 10.5,
            Foreground = Frozen(new SolidColorBrush(Red)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0),
        });

        // progress + status (bottom)
        var bottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 30), Width = BarWidth };
        var bar = new Grid { Height = 3, Width = BarWidth };
        bar.Children.Add(new Border { CornerRadius = new CornerRadius(1.5), Background = Frozen(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF))) });
        _barScale = new ScaleTransform(0, 1);
        bar.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(1.5), RenderTransformOrigin = new Point(0, 0.5), RenderTransform = _barScale,
            Background = Frozen(new LinearGradientBrush(new GradientStopCollection { new(Crimson, 0), new(Red, 0.7), new(RedHot, 1) }, new Point(0, 0), new Point(1, 0))),
        });
        // glowing head that rides on the end of the fill
        _headShift = new TranslateTransform(0, 0);
        _barHead = new Ellipse
        {
            Width = 22, Height = 10, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-11, -4, 0, -4), IsHitTestVisible = false,
            RenderTransform = _headShift,
            Fill = Frozen(new RadialGradientBrush(Color.FromArgb(0xB0, RedHot.R, RedHot.G, RedHot.B), Color.FromArgb(0x00, Red.R, Red.G, Red.B))),
        };
        bar.Children.Add(_barHead);
        bottom.Children.Add(bar);

        var statusRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        _status = new TextBlock { FontFamily = uiFont, FontSize = 11.5, Foreground = Frozen(new SolidColorBrush(TextDim)), TextTrimming = TextTrimming.CharacterEllipsis, Text = _pendingStatus };
        TextOptions.SetTextFormattingMode(_status, TextFormattingMode.Display);
        statusRow.Children.Add(_status);
        statusRow.Children.Add(new TextBlock
        {
            Text = _version, FontFamily = uiFont, FontSize = 11, Foreground = Frozen(new SolidColorBrush(TextMute)), HorizontalAlignment = HorizontalAlignment.Right,
        });
        bottom.Children.Add(statusRow);
        layers.Children.Add(bottom);

        w.Content = root;

        if (_animate)
        {
            var easeOut = new QuinticEase { EasingMode = EasingMode.EaseOut };
            var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
            w.Loaded += (_, _) =>
            {
                root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
                rootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = easeOut });
                rootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = easeOut });
                var pop = TimeSpan.FromMilliseconds(620);
                emblemScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 1, pop) { EasingFunction = back, BeginTime = TimeSpan.FromMilliseconds(60) });
                emblemScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 1, pop) { EasingFunction = back, BeginTime = TimeSpan.FromMilliseconds(60) });
                diamondRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-45, 45, TimeSpan.FromMilliseconds(760)) { EasingFunction = easeOut });
                // light sweep across the wordmark (repeats calmly while loading), breathing glow
                var sweepAnim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(300) };
                sweepAnim.KeyFrames.Add(new EasingDoubleKeyFrame(-260, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                sweepAnim.KeyFrames.Add(new EasingDoubleKeyFrame(260, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
                sweepAnim.KeyFrames.Add(new DiscreteDoubleKeyFrame(260, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2200))));
                Timeline.SetDesiredFrameRate(sweepAnim, 60);
                sweepShift.BeginAnimation(TranslateTransform.XProperty, sweepAnim);
                var breathe = new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(1600)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
                Timeline.SetDesiredFrameRate(breathe, 30);
                glow.BeginAnimation(UIElement.OpacityProperty, breathe);
            };
        }
        return w;
    }

    /// <summary>The splash never takes clicks or focus away from the main window (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE).</summary>
    private static void MakeClickThrough(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int ex = GetWindowLong(hwnd, GwlExStyle);
            SetWindowLong(hwnd, GwlExStyle, ex | WsExTransparent | WsExNoActivate | WsExToolWindow);
        }
        catch (Exception ex) { Log.Debug("Splash", "Fensterstil nicht gesetzt: " + ex.Message); }
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
