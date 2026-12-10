using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using EasySwitch.Windows.Controls;

namespace EasySwitch.Windows;

// Frozen copies of the theme brushes, so the splash can be built on its own UI thread.
internal sealed record SplashPalette(Brush Point, Brush Inset, Brush Bg, Brush BorderStrong)
{
    internal static SplashPalette FromResources()
    {
        var resources = Application.Current.Resources;
        Brush Frozen(string key)
        {
            var brush = ((Brush)resources[key]).CloneCurrentValue();
            brush.Freeze();
            return brush;
        }
        return new(Frozen("Point"), Frozen("Inset"), Frozen("Bg"), Frozen("BorderStrong"));
    }
}

internal sealed class StartupSplash : Window
{
    private const double GaugeWidth = 374;
    // Fastest the bar may move (full width in this time), so a late first frame or a stage that
    // ends early never turns into a jump.
    private const double FastestFullMilliseconds = 300;
    private readonly Border _fill;
    private readonly TaskCompletionSource _full = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double _target;
    private double _stageMilliseconds;
    private long _stageStart;
    private bool _rendered;
    internal FrameworkElement Artwork { get; }
    public StartupSplash(SplashPalette? palette = null)
    {
        palette ??= SplashPalette.FromResources();
        Width=440;Height=260;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
        // Let the rounded artwork's partially transparent edge composite against the desktop.
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;ShowActivated=false;
        var body=new Grid{Margin=new Thickness(32)};
        body.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        body.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var art=new StackPanel{VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};
        art.Children.Add(new Border{Width=88,Height=88,CornerRadius=new(26),Background=palette.Point,Margin=new Thickness(0,0,0,12),Child=new HeaderBrandMark{Width=88,Height=88,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center}});
        art.Children.Add(new TextBlock{Text="EasySwitch",FontSize=26,FontWeight=FontWeights.ExtraBold,HorizontalAlignment=HorizontalAlignment.Center});body.Children.Add(art);
        var gauge=new Grid{Height=5,Margin=new Thickness(0,24,0,0)};Grid.SetRow(gauge,1);
        gauge.Children.Add(new Border{Background=palette.Inset,CornerRadius=new(2.5)});
        _fill=new Border{Background=palette.Point,CornerRadius=new(2.5),HorizontalAlignment=HorizontalAlignment.Left,Width=0};
        gauge.Children.Add(_fill);body.Children.Add(gauge);
        // The inner edge blends over the solid frame color instead of the desktop.
        const double frameThickness = 1;
        const double frameRadius = 24;
        var panel = new Border
        {
            Background = palette.Bg,
            CornerRadius = new(frameRadius - frameThickness / 2),
            Child = body
        };
        Artwork = new Border
        {
            Background = palette.BorderStrong,
            CornerRadius = new(frameRadius + frameThickness / 2),
            Padding = new(frameThickness),
            Child = panel
        };
        Content=Artwork;
        Closed += (_, _) => _full.TrySetResult();
        // Start moving on the first drawn frame so the fill does not open with a catch-up jump.
        ContentRendered += (_, _) => { _rendered = true; MoveToTarget(); };
    }

    internal void SetProgress(double value) => _fill.Width = GaugeWidth * Math.Clamp(value, 0, 1);

    // A start-up stage has begun: fill linearly up to its end while it runs, over its expected
    // (measured) duration. If the stage overruns, the bar waits at the stage end; when it ends
    // early, the next stage continues from wherever the bar is. The bar never jumps.
    internal void BeginStage(double end, double expectedMilliseconds)
    {
        end = Math.Clamp(end, 0, 1);
        if (end <= _target) return;
        _target = end;
        _stageMilliseconds = Math.Max(0, expectedMilliseconds);
        _stageStart = Environment.TickCount64;
        MoveToTarget();
    }

    internal async Task CompleteProgressAsync()
    {
        // Everything is ready: finish the remaining part at the fastest linear speed.
        _target = 1;
        _stageMilliseconds = 0;
        _stageStart = Environment.TickCount64;
        MoveToTarget();
        await _full.Task;
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    private void MoveToTarget()
    {
        if (!_rendered) return;
        var from = _fill.Width;
        var to = GaugeWidth * _target;
        var distance = Math.Max(0, to - from);
        var remaining = _stageMilliseconds - (Environment.TickCount64 - _stageStart);
        var fastest = distance / GaugeWidth * FastestFullMilliseconds;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(Math.Max(fastest, remaining)));
        if (_target >= 1) animation.Completed += (_, _) => _full.TrySetResult();
        _fill.BeginAnimation(WidthProperty, animation);
    }
}

// Runs the splash on its own UI thread: the main thread builds the window and services in
// long blocking steps, and a splash on that thread would freeze and then jump.
internal sealed class SplashHost
{
    private readonly StartupSplash _splash;
    private SplashHost(StartupSplash splash) => _splash = splash;

    internal static SplashHost Show()
    {
        var palette = SplashPalette.FromResources();
        var created = new TaskCompletionSource<StartupSplash>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            StartupSplash splash;
            try
            {
                splash = new StartupSplash(palette);
                // A splash failure must never take the app down; close it and let startup continue.
                splash.Dispatcher.UnhandledException += (_, args) =>
                {
                    args.Handled = true;
                    try { splash.Close(); } catch (Exception) { }
                };
                splash.Show();
            }
            catch (Exception error)
            {
                created.TrySetException(error);
                return;
            }
            created.TrySetResult(splash);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "EasySwitch startup splash" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return new SplashHost(created.Task.GetAwaiter().GetResult());
    }

    // Fire-and-forget: the main thread reports that a stage has begun and moves on.
    internal void BeginStage(double end, double expectedMilliseconds) =>
        _splash.Dispatcher.BeginInvoke(() => _splash.BeginStage(end, expectedMilliseconds));

    internal Task CompleteProgressAsync() =>
        _splash.Dispatcher.InvokeAsync(_splash.CompleteProgressAsync).Task.Unwrap();

    internal void Close()
    {
        var dispatcher = _splash.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        dispatcher.Invoke(() => { try { _splash.Close(); } catch (Exception) { } });
        dispatcher.InvokeShutdown();
    }
}
