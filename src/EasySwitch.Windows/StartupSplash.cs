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
    private const double FillDurationMilliseconds = 500;
    private readonly Border _fill;
    private TaskCompletionSource? _filled;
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
        Closed += (_, _) => _filled?.TrySetResult();
    }

    internal void SetProgress(double value) => _fill.Width = GaugeWidth * Math.Clamp(value, 0, 1);

    // One constant-speed fill from empty to full; completion waits for it instead of jumping or pausing.
    internal void StartProgress()
    {
        if (_filled is not null) return;
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _filled = filled;
        var animation = FillAnimation(0, GaugeWidth);
        animation.Completed += (_, _) => filled.TrySetResult();
        _fill.BeginAnimation(WidthProperty, animation);
    }

    internal async Task CompleteProgressAsync()
    {
        if (_filled is null) StartProgress();
        await _filled!.Task;
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    private static DoubleAnimation FillAnimation(double from, double to) =>
        new(from, to, TimeSpan.FromMilliseconds((to - from) / GaugeWidth * FillDurationMilliseconds));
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
                // Start the clock on the first drawn frame so the fill does not open with a catch-up jump.
                splash.ContentRendered += (_, _) => splash.StartProgress();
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
