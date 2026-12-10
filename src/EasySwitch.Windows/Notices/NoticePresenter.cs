using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EasySwitch.Windows.Controls;
using EasySwitch.Windows.Infrastructure;

namespace EasySwitch.Windows.Notices;

internal sealed record ToastPreferences(bool Enabled,int Size,int Transparency)
{
    public static ToastPreferences From(AppSettings settings)=>new(settings.ToastEnabled,settings.ToastSize,settings.ToastTransparency);
    public double Scale=>Size/100d;
    public double Opacity=>1-Transparency/100d;
}

// Each toast surface owns a dispatcher, independent of floating input and rendering.
internal sealed class NoticePresenter : IDisposable,IAsyncDisposable
{
    private readonly MainViewModel _vm;
    private readonly ConcurrentQueue<Action<Surface>> _pending=[];
    private readonly TaskCompletionSource<Surface> _ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _scheduled;
    private volatile bool _disposed;
    public NoticePresenter(MainViewModel vm)
    {
        _vm=vm;vm.NoticeRequested+=Show;vm.ConnectionNoticeRequested+=ShowConnection;vm.ToastSettingsChanged+=Configure;
        var english=vm.English;var names=Names();var preferences=ToastPreferences.From(vm.Preferences);
        var thread=new Thread(()=>
        {
            Surface? surface=null;
            try{Dispatcher.CurrentDispatcher.UnhandledException+=(_,e)=>{Report(e.Exception);e.Handled=true;};surface=new Surface(preferences);try{surface.Prepare(english,names);}catch(Exception error){Report(error);}_ready.SetResult(surface);Dispatcher.Run();}
            catch(Exception error){_ready.TrySetException(error);Report(error);}
            finally{try{surface?.Dispose();}catch(Exception error){Report(error);}_stopped.TrySetResult();}
        }){IsBackground=true,Name="EasySwitch toasts"};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Queue(_=>{});
    }
    private void Report(Exception error){try{_vm.ReportNoticeError(error);}catch(ObjectDisposedException){}}
    private void Queue(Action<Surface> action)
    {
        if(_disposed)return;_pending.Enqueue(action);Schedule();
    }
    private void Schedule()
    {
        if(Interlocked.Exchange(ref _scheduled,1)!=0)return;
        _=_ready.Task.ContinueWith(task=>
        {
            if(task.IsCompletedSuccessfully && !task.Result.Dispatcher.HasShutdownStarted)
                task.Result.Dispatcher.BeginInvoke(Drain,DispatcherPriority.Background);
        },TaskScheduler.Default);
    }
    private void Drain()
    {
        var surface=_ready.Task.Result;
        while(_pending.TryDequeue(out var action))
            if(!_disposed)try{action(surface);}catch(Exception error){Report(error);}
        Interlocked.Exchange(ref _scheduled,0);
        if(!_pending.IsEmpty && !_disposed)Schedule();
    }
    private string[] Names()=>_vm.Preferences.SelectedDeviceNames.Select(d=>d.Name).ToArray();
    private void Configure()
    {
        var preferences=ToastPreferences.From(_vm.Preferences);Queue(surface=>surface.Configure(preferences));
    }
    internal void Show(SwitchNotice notice)
    {
        var snapshot=notice with{Devices=notice.Devices.ToArray()};var english=_vm.English;var names=Names();
        Queue(surface=>surface.Show(snapshot,english,names));
    }
    internal void ShowConnection(SwitchNotice notice)
    {
        var snapshot=notice with{Devices=notice.Devices.ToArray()};var english=_vm.English;var names=Names();
        Queue(surface=>surface.ShowConnection(snapshot,english,names));
    }
    internal static FrameworkElement CreateBubble(SwitchNotice notice,bool english)
    {
        var bubble=new NoticeBubble();bubble.Update(notice,english,notice.Devices.Count>0 && notice.Devices.All(d=>d.State==DeviceNoticeState.Connected),[],600);return bubble;
    }
    internal void FlushForFixture()=>_ready.Task.GetAwaiter().GetResult().Dispatcher.Invoke(Drain);
    internal sealed record PresentationProbe(int Thread,int? Run,bool Visible)
    {
        public int Size{get;init;}
        public double Opacity{get;init;}
        public Rect? Bounds{get;init;}
        public bool ConnectionVisible{get;init;}
        public int WindowCount{get;init;}
        public int[] Stack{get;init;}=[];
    }
    internal async Task<PresentationProbe> ProbeAsync()
    {var surface=await _ready.Task.ConfigureAwait(false);return await surface.Dispatcher.InvokeAsync(surface.Probe);}
    internal Task RunForFixture(Action action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue(_=>{try{action();done.TrySetResult();}catch(Exception error){done.TrySetException(error);}});return done.Task;
    }
    internal object CheckPresentation()
    {
        var caller=Environment.CurrentManagedThreadId;var surface=_ready.Task.GetAwaiter().GetResult();
        var result=surface.Dispatcher.Invoke(surface.CheckPresentation);
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        Queue(_=>{entered.Set();release.Wait(TimeSpan.FromSeconds(3));});
        if(!entered.Wait(TimeSpan.FromSeconds(3)))throw new InvalidOperationException("Toast dispatcher did not start");
        var clock=Stopwatch.StartNew();
        try{Show(new("채널 2 전환",[new("MX Master 4",null,"마우스","m",DeviceNoticeState.CommandSent)],20));}
        finally{release.Set();}
        var enqueueMs=clock.Elapsed.TotalMilliseconds;FlushForFixture();
        if(surface.Dispatcher.Thread.ManagedThreadId==caller || enqueueMs>=100)throw new InvalidOperationException("Toast work blocked the caller dispatcher");
        return new{separateDispatcher=true,enqueueWhileWorkerBusyMs=enqueueMs,presentation=result};
    }
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;_vm.NoticeRequested-=Show;_vm.ConnectionNoticeRequested-=ShowConnection;_vm.ToastSettingsChanged-=Configure;
        _=_ready.Task.ContinueWith(task=>
        {
            if(task.IsCompletedSuccessfully && !task.Result.Dispatcher.HasShutdownStarted)
                task.Result.Dispatcher.BeginInvoke(()=>task.Result.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background));
        },TaskScheduler.Default);
    }
    public async ValueTask DisposeAsync(){Dispose();await _stopped.Task.ConfigureAwait(false);}
    private sealed class Slot
    {
        public readonly NoticeBubble Bubble=new();
        public readonly OverlayWindow Window=new(true){Opacity=0};
        public NativeRect? Bounds;
        public int Run=-1;
        public bool English;
        public double Scale=1;
        // Vertical slide when an older toast is pushed up by a newer one.
        public bool Sliding;
        public double FromTop;
        public long SlideStart;
        public Slot(){Window.Content=Bubble;}
    }
    // One switch request or one batch of connections; it owns a window on every screen.
    private sealed class Toast(SwitchNotice notice,bool connection)
    {
        public SwitchNotice Notice=notice;
        public readonly bool Connection=connection;
        public long DueAt;
        public readonly Dictionary<string,Slot> Slots=[];
    }
    private sealed class Surface : IDisposable
    {
        private const int MaxToasts=3;
        private const long LifeMs=2000;
        private const double SlideMs=150;
        public Dispatcher Dispatcher {get;}=Dispatcher.CurrentDispatcher;
        private readonly DispatcherTimer _expire=new();
        // Oldest first: the oldest toast is drawn on top and always leaves first.
        private readonly List<Toast> _toasts=[];
        private readonly Dictionary<string,List<Slot>> _pool=[];
        private SwitchNotice? _latest;
        private bool _english,_disposed,_sliding;
        private ToastPreferences _preferences;
        private int _suppressedRun=-1;
        private string[] _names=[];
        private static long Now=>Environment.TickCount64;
        private IEnumerable<Slot> AllSlots=>_pool.Values.SelectMany(slots=>slots).Concat(_toasts.SelectMany(toast=>toast.Slots.Values));
        private Toast? NewestSwitch=>_toasts.LastOrDefault(toast=>!toast.Connection);
        private static bool Shown(Slot slot)=>slot.Window.IsVisible && slot.Window.Opacity>0;
        public PresentationProbe Probe()
        {
            var newest=NewestSwitch;var slot=newest?.Slots.Values.FirstOrDefault(slot=>slot.Bounds is not null);
            Rect? bounds=null;
            if(slot is not null && GetWindowRect(new WindowInteropHelper(slot.Window).Handle,out var native))bounds=new Rect(native.Left,native.Top,native.Right-native.Left,native.Bottom-native.Top);
            return new(Environment.CurrentManagedThreadId,newest?.Notice.RunId,_toasts.Any(toast=>!toast.Connection && toast.Slots.Values.Any(Shown)))
            {
                Size=_preferences.Size,Opacity=slot?.Window.Opacity??0,Bounds=bounds,
                ConnectionVisible=_toasts.Any(toast=>toast.Connection && toast.Slots.Values.Any(Shown)),
                WindowCount=AllSlots.Count(),
                Stack=_toasts.Select(toast=>toast.Connection?-toast.Notice.RunId:toast.Notice.RunId).ToArray(),
            };
        }
        public Surface(ToastPreferences preferences)
        {
            _preferences=preferences;
            _expire.Tick+=(_,_)=>Expire();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged+=DisplayChanged;
        }
        public void Prepare(bool english,string[] names)
        {
            if(!_preferences.Enabled)return;
            _english=english;_names=names;
            if(AllSlots.Any())return;
            // Pay HWND, font and first-drawing costs before a channel click needs them.
            // This dispatcher runs independently; startup does not wait for the warm-up.
            foreach(var screen in System.Windows.Forms.Screen.AllScreens)
            for(var index=0;index<MaxToasts;index++)
            {
                var connection=index%2==1;var slot=new Slot();Pool(screen.DeviceName).Add(slot);
                var area=screen.WorkingArea;slot.Window.Place(area.Left,area.Top,1,1);slot.Window.Show();
                var dpi=VisualTreeHelper.GetDpi(slot.Window);
                ApplyScale(slot);
                var rows=new[]{new DeviceResult(names.ElementAtOrDefault(0)??"Keyboard",null,"키보드","warm-k",connection?DeviceNoticeState.Connected:DeviceNoticeState.SignalObserved),new DeviceResult(names.ElementAtOrDefault(1)??"Mouse",null,"마우스","warm-m",connection?DeviceNoticeState.Connected:DeviceNoticeState.Switching)};
                slot.Bubble.Update(new(english?"Switch to channel 2":"채널 2 전환",rows,-1),english,connection,names,(area.Width/dpi.DpiScaleX-48)/_preferences.Scale);
                slot.Bubble.Measure(new(double.PositiveInfinity,double.PositiveInfinity));slot.Bubble.Arrange(new Rect(slot.Bubble.DesiredSize));slot.Bubble.UpdateLayout();
                var size=slot.Bubble.DesiredSize;
                var bitmap=new RenderTargetBitmap((int)Math.Ceiling(size.Width*dpi.DpiScaleX),(int)Math.Ceiling(size.Height*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);bitmap.Render(slot.Bubble);
            }
        }
        private List<Slot> Pool(string screen)
        {
            if(!_pool.TryGetValue(screen,out var slots))_pool.Add(screen,slots=[]);
            return slots;
        }
        private void DisplayChanged(object? sender,EventArgs args)=>Dispatcher.BeginInvoke(()=>{if(!_disposed)Layout(true);});
        public void Configure(ToastPreferences preferences)
        {
            if(_disposed || preferences==_preferences)return;
            var resized=preferences.Size!=_preferences.Size;
            var previouslyEnabled=_preferences.Enabled;
            _preferences=preferences;
            if(!preferences.Enabled)
            {
                _suppressedRun=Math.Max(_suppressedRun,_latest?.RunId??-1);
                _expire.Stop();
                ReleaseWindows();
                return;
            }
            if(!previouslyEnabled)Prepare(_english,_names);
            Layout(resized);
        }
        private void ReleaseWindows()
        {
            foreach(var slot in AllSlots.ToArray())slot.Window.Close();
            _pool.Clear();_toasts.Clear();
        }
        private void ApplyScale(Slot slot)
        {
            if(slot.Scale==_preferences.Scale)return;
            slot.Scale=_preferences.Scale;slot.Bubble.LayoutTransform=new ScaleTransform(slot.Scale,slot.Scale);
        }
        public void Show(SwitchNotice notice,bool english,string[] names)
        {
            if(!_preferences.Enabled){_suppressedRun=Math.Max(_suppressedRun,notice.RunId);return;}
            if(notice.RunId<=_suppressedRun || _disposed)return;
            var toast=_toasts.FirstOrDefault(toast=>!toast.Connection && toast.Notice.RunId==notice.RunId);
            // A late update for an older request still refreshes its toast while that toast is on screen.
            if(toast is null && _latest is {} latest && notice.RunId<latest.RunId)return;
            _english=english;_names=names;
            if(notice.RunId>=(_latest?.RunId??int.MinValue))_latest=SwitchNotice.Merge(_latest,notice);
            if(toast is not null)toast.Notice=SwitchNotice.Merge(toast.Notice,notice);
            else toast=Add(new(notice.RunId==_latest!.RunId?_latest:notice,false));
            Refresh(toast);
        }
        public void ShowConnection(SwitchNotice notice,bool english,string[] names)
        {
            if(_disposed || !_preferences.Enabled || notice.Devices.Count==0)return;
            _english=english;_names=names;
            // Devices that connect while a connection toast is still up join that toast.
            var toast=_toasts.LastOrDefault(toast=>toast.Connection);
            if(toast is not null)toast.Notice=SwitchNotice.Merge(toast.Notice,notice with{RunId=toast.Notice.RunId});
            else toast=Add(new(notice,true));
            Refresh(toast);
        }
        private Toast Add(Toast toast)
        {
            _toasts.Add(toast);
            while(_toasts.Count>MaxToasts)Remove(_toasts[0]);
            return toast;
        }
        private void Refresh(Toast toast)
        {
            toast.DueAt=Now+LifeMs;
            Layout();ScheduleExpiry();
        }
        private void Remove(Toast toast)
        {
            foreach(var (screen,slot) in toast.Slots){slot.Sliding=false;slot.Window.Hide();Pool(screen).Add(slot);}
            toast.Slots.Clear();_toasts.Remove(toast);
        }
        private void ScheduleExpiry()
        {
            _expire.Stop();
            if(_toasts.Count==0)return;
            _expire.Interval=TimeSpan.FromMilliseconds(Math.Max(1,_toasts[0].DueAt-Now));_expire.Start();
        }
        // Toasts leave in creation order: a toast whose time is up waits until every older one has left.
        private void Expire()
        {
            _expire.Stop();
            var removed=false;
            while(_toasts.Count>0 && _toasts[0].DueAt<=Now){Remove(_toasts[0]);removed=true;}
            if(removed)Layout();
            ScheduleExpiry();
        }
        private void Layout(bool displayChanged=false)
        {
            var screens=System.Windows.Forms.Screen.AllScreens;var names=screens.Select(s=>s.DeviceName).ToHashSet();
            foreach(var toast in _toasts)
            foreach(var gone in toast.Slots.Keys.Where(key=>!names.Contains(key)).ToArray()){toast.Slots[gone].Window.Close();toast.Slots.Remove(gone);}
            foreach(var gone in _pool.Keys.Where(key=>!names.Contains(key)).ToArray()){foreach(var slot in _pool[gone])slot.Window.Close();_pool.Remove(gone);}
            foreach(var screen in screens)
            {
                var area=screen.WorkingArea;int? below=null;
                // Newest at the bottom; each older toast sits above the one after it.
                for(var index=_toasts.Count-1;index>=0;index--)
                {
                    var toast=_toasts[index];
                    if(!toast.Slots.TryGetValue(screen.DeviceName,out var slot))
                    {
                        var pool=Pool(screen.DeviceName);
                        if(pool.Count>0){slot=pool[^1];pool.RemoveAt(pool.Count-1);}
                        else{slot=new();slot.Window.Place(area.Left,area.Top,1,1);slot.Window.Show();}
                        slot.Bounds=null;slot.Run=int.MinValue;toast.Slots.Add(screen.DeviceName,slot);
                    }
                    var dpi=VisualTreeHelper.GetDpi(slot.Window).DpiScaleX;
                    ApplyScale(slot);
                    slot.Bubble.Update(toast.Notice,_english,toast.Connection,_names,(area.Width/dpi-48)/_preferences.Scale);
                    var placed=slot.Bounds is not null && slot.Window.IsVisible;
                    var fresh=!placed || slot.Run!=toast.Notice.RunId || slot.English!=_english || displayChanged;slot.Run=toast.Notice.RunId;slot.English=_english;
                    slot.Bubble.Measure(new(double.PositiveInfinity,double.PositiveInfinity));
                    var width=(int)Math.Ceiling(slot.Bubble.DesiredSize.Width*dpi);var height=(int)Math.Ceiling(slot.Bubble.DesiredSize.Height*dpi);
                    var x=area.Left+(area.Width-width)/2;int top;
                    if(below is {} next)top=next-StackGap(dpi)-height;
                    else
                    {
                        top=area.Bottom-(int)Math.Round(64*dpi)-height;
                        // A growing toast keeps its header still and extends downward.
                        if(!fresh && slot.Bounds is {} previous){x=previous.Left;top=Math.Min(previous.Top,area.Bottom-(int)Math.Round(8*dpi)-height);}
                    }
                    below=top;
                    var slide=!fresh && slot.Bounds is {} from && from.Top!=top;
                    if(slide)
                    {
                        slot.FromTop=slot.Sliding?CurrentTop(slot):slot.Bounds!.Value.Top;slot.SlideStart=Now;slot.Sliding=true;
                        slot.Window.Place(x,(int)Math.Round(slot.FromTop),width,height);StartSliding();
                    }
                    else if(!slot.Sliding || fresh){slot.Sliding=false;slot.Window.Place(x,top,width,height);}
                    slot.Bounds=new(){Left=x,Top=top,Right=x+width,Bottom=top+height};
                    if(!slot.Window.IsVisible)slot.Window.Show();slot.Window.Opacity=_preferences.Opacity;
                }
            }
        }
        // Visible space between stacked toast bodies: just enough that they do not touch. Each bubble has a
        // transparent shadow margin above and below its body, so the windows themselves overlap.
        private const double StackBodyGap=6;
        private int StackGap(double dpi)=>(int)Math.Round((StackBodyGap-2*NoticeBubble.ShadowMargin)*dpi*_preferences.Scale);
        private static double Progress(Slot slot)=>Math.Clamp((Now-slot.SlideStart)/SlideMs,0,1);
        private static double CurrentTop(Slot slot)
        {
            var eased=1-Math.Pow(1-Progress(slot),3);
            return slot.FromTop+(slot.Bounds!.Value.Top-slot.FromTop)*eased;
        }
        private void StartSliding()
        {
            if(_sliding)return;_sliding=true;CompositionTarget.Rendering+=Slide;
        }
        private void Slide(object? sender,EventArgs args)
        {
            var active=false;
            foreach(var slot in _toasts.SelectMany(toast=>toast.Slots.Values).Where(slot=>slot.Sliding && slot.Bounds is not null))
            {
                var bounds=slot.Bounds!.Value;var done=Progress(slot)>=1;
                slot.Window.Place(bounds.Left,done?bounds.Top:(int)Math.Round(CurrentTop(slot)),bounds.Right-bounds.Left,bounds.Bottom-bounds.Top);
                if(done)slot.Sliding=false;else active=true;
            }
            if(!active){CompositionTarget.Rendering-=Slide;_sliding=false;}
        }
        internal object CheckPresentation()
        {
            const int run=10;
            Dictionary<string,Slot> Switching()=>NewestSwitch!.Slots;
            Show(new("채널 2 전환",[new("MX Mechanical",null,"키보드","k",DeviceNoticeState.SignalObserved)],run),false,["MX Mechanical","MX Master 4"]);
            var before=Switching().ToDictionary(p=>p.Key,p=>(Bounds:p.Value.Bounds!.Value,Placements:p.Value.Window.PlacementChanges,Content:p.Value.Window.Content,IconCenter:p.Value.Bubble.IconCenterY));
            Show(new("채널 2 전환",[new("MX Mechanical",true,"키보드","k",DeviceNoticeState.Confirmed)],run),false,[]);
            var statusPlacements=Switching().Sum(p=>p.Value.Window.PlacementChanges-before[p.Key].Placements);
            Show(new("채널 2 전환",[new("MX Master 4",null,"마우스","m",DeviceNoticeState.CommandSent)],run),false,[]);
            var addedPlacements=Switching().Sum(p=>p.Value.Window.PlacementChanges-before[p.Key].Placements);
            var checks=Switching().Select(p=>
            {
                var prior=before[p.Key].Bounds;var next=p.Value.Bounds!.Value;var area=System.Windows.Forms.Screen.AllScreens.Single(s=>s.DeviceName==p.Key).WorkingArea;
                var fixedHeader=prior.Top==next.Top && prior.Left==next.Left && prior.Right==next.Right && next.Bottom>prior.Bottom;
                var retained=ReferenceEquals(before[p.Key].Content,p.Value.Window.Content);
                var centered=Math.Abs(p.Value.Bubble.IconCenterY-(8*NoticeBubble.DisplayScale+p.Value.Bubble.BodyHeight/2))<.001;
                var iconMovedDown=p.Value.Bubble.IconCenterY>before[p.Key].IconCenter;
                var passThrough=(GetWindowLongPtr(new WindowInteropHelper(p.Value.Window).Handle,-20).ToInt64()&0x08000020)==0x08000020;
                if(!fixedHeader || !retained || !centered || !iconMovedDown || !passThrough || Math.Abs((next.Left+next.Right-area.Left-area.Right)/2d)>1)throw new InvalidOperationException("Toast layout or pass-through changed");
                return new{monitor=p.Key,fixedHeader,retained,centered,iconMovedDown,passThrough};
            }).ToArray();
            Show(new("채널 2 전환",[new("MX Master 4",null,"마우스","m",DeviceNoticeState.Departed)],run),false,[]);
            var localComplete=Switching().Values.All(s=>s.Bubble.DisplayedStatuses.Contains("완료")) && _latest!.Devices.Single(d=>d.Id=="m").Success is null;
            Show(new("old",[new("old",false)],run-1),false,[]);var staleIgnored=_latest?.RunId==run && _toasts.Count==1;
            // Newer toasts appear below; each older one sits a gap above the next.
            bool Stacked()=>Enumerable.Range(0,_toasts.Count-1).All(index=>_toasts[index].Slots.All(p=>p.Value.Bounds!.Value.Bottom+StackGap(VisualTreeHelper.GetDpi(p.Value.Window).DpiScaleX)==_toasts[index+1].Slots[p.Key].Bounds!.Value.Top));
            ShowConnection(new("기기 연결됨",[new("MX Mechanical",null,"키보드","k",DeviceNoticeState.Connected)],1),false,[]);
            var stacked=_toasts.Count==2 && _toasts[1].Connection && Stacked();
            ShowConnection(new("기기 연결됨",[new("MX Master 4",null,"마우스","m",DeviceNoticeState.Connected)],1),false,[]);
            var connectionsJoined=_toasts.Count==2 && _toasts[1].Notice.Devices.Count==2;
            Show(new("채널 3 전환",[new("MX Mechanical",null,"키보드","k",DeviceNoticeState.SignalObserved)],run+1),false,[]);
            Show(new("채널 1 전환",[new("MX Mechanical",null,"키보드","k",DeviceNoticeState.SignalObserved)],run+2),false,[]);
            var capped=_toasts.Count==MaxToasts && _toasts[0].Connection && _toasts[1].Notice.RunId==run+1 && _toasts[2].Notice.RunId==run+2 && Stacked();
            if(statusPlacements!=0 || addedPlacements!=Switching().Count || !localComplete || !staleIgnored || !stacked || !connectionsJoined || !capped)throw new InvalidOperationException($"Toast update policy failed: status={statusPlacements}, added={addedPlacements}, complete={localComplete}, stale={staleIgnored}, stacked={stacked}, joined={connectionsJoined}, capped={capped}");
            return new{statusPlacements,addedPlacements,localStepCompleteWithoutDestinationClaim=localComplete,staleIgnored,stacked,connectionsJoined,cappedOldestFirst=capped,monitors=checks};
        }
        public void Dispose()
        {
            if(_disposed)return;_disposed=true;_expire.Stop();Microsoft.Win32.SystemEvents.DisplaySettingsChanged-=DisplayChanged;
            if(_sliding){CompositionTarget.Rendering-=Slide;_sliding=false;}
            ReleaseWindows();
        }
    }
    [StructLayout(LayoutKind.Sequential)]private struct NativeRect{public int Left,Top,Right,Bottom;}
    [DllImport("user32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetWindowRect(nint window,out NativeRect rect);
    [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")]private static extern nint GetWindowLongPtr(nint hwnd,int index);
}
