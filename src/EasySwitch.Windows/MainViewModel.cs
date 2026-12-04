using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using EasySwitch.Core;
using EasySwitch.Windows.Hardware;
using EasySwitch.Windows.Infrastructure;
using EasySwitch.Windows.Service;

namespace EasySwitch.Windows;

public sealed partial class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SettingsStore _settings;
    private readonly AppLog _log;
    private readonly DeviceMonitor _monitor;
    private readonly SwitchCoordinator _switches;
    private ServiceClient? _service;
    private IReadOnlyList<DeviceInfo>? _serviceDevices;
    private bool _applyingService;
    private string? _engineFingerprint;
    private readonly Dictionary<(string Epoch,int Run,bool Connection),int> _serviceRuns=[];
    private int _serviceNoticeSequence;
    private long _powerGeneration;
    private readonly SemaphoreSlim _powerGate=new(1);
    private volatile bool _powerSuspended;
    private bool _deferUiWork;
    private sealed record ServicePresentation(ServiceSnapshot Snapshot,bool AcceptPreferences);
    private ServicePresentation? _pendingPresentation;
    private int _presentationScheduled,_logsScheduled;
    private int _exportGeneration;
    private readonly System.Collections.Concurrent.ConcurrentQueue<LogEntry> _pendingLogs=new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<CodeLogEntry> _pendingCodes=new();
    private IReadOnlyList<DeviceInfo>? _previewDevices;
    private int _stopping;
    private readonly object _followGate = new();
    private volatile FollowIntent? _pendingFollow;
    internal Func<long> FollowClock { private get; init; } = () => Environment.TickCount64;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _observedArrivals = new();
    // Log-only memory: when this app last finished writing setCurrentHost to a selected mouse. It never
    // gates a write; a mouse that comes back to this PC within the follow window is logged as a failed send.
    private sealed record SentMouse(long At,int Target,string Name,string Reason);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SentMouse> _sentMice = new();
    private string _page = "홈";
    private string _lastRequest = "앱이 선택한 기기에 전환 명령을 보내.";
    private bool _enableAfterFolder;
    private int? _lastDestination;
    private long _batchGeneration;
    private readonly ManualSwitchGuard _manual=new();
    private readonly KeyboardDepartureFeedback _keyboardFeedback=new();
    private string? _keyboardEventEpoch;
    private long _keyboardEventSequence;
    private int _codeSequence;
    private int _connectionNoticeSequence;
    private readonly LocalConnectionNotices _localConnections=new();
    // A manual request waiting for a selected device that is not connected yet (up to 3 s). The entry lets a
    // returning keyboard keep the request alive and a departure of that device end the wait.
    private sealed class LateWait(long generation)
    {
        public long Generation { get; } = generation;
        public volatile bool Departed;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LateWait> _lateWaits = new();
    private TaskCompletionSource _lateSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Re-checks a keyboard follow that waits for its mouse; it runs only while one is pending.
    private readonly DispatcherTimer _followExpiry=new(){Interval=TimeSpan.FromMilliseconds(500)};
    private bool _followExpiryAllowed;
    public event Action? FloatingSettingsChanged;
    public event Action? ToastSettingsChanged;
    public event Action<SwitchNotice>? NoticeRequested;
    public event Action<SwitchNotice>? ConnectionNoticeRequested;
    public event Action<int>? KeyboardSwitchObserved;
    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<DeviceInfo> Devices { get; } = [];
    public ObservableCollection<DeviceChoice> DeviceChoices { get; } = [];
    public ObservableCollection<DeviceChoice> HomeDevices { get; } = [];
    public ObservableCollection<LogEntry> Logs { get; } = [];
    public ObservableCollection<LogEntry> ActivityLogs { get; } = [];
    public ObservableCollection<CodeLogEntry> CodeLogs { get; } = [];
    public ICommand NavigateCommand { get; }
    public ICommand SwitchCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ChooseExportCommand { get; }
    public ICommand StopExportCommand { get; }
    public ICommand ToggleLogCommand { get; }
    public ICommand ExportLogCommand { get; }
    public ICommand ExportCodesCommand { get; }
    public string Page { get => _page; private set { _page = value; if(IsLog){Logs.Clear();foreach(var entry in _log.Recent())Logs.Add(entry);}Notify(); Notify(nameof(IsHome)); Notify(nameof(IsDevices)); Notify(nameof(IsLog)); Notify(nameof(IsSettings)); } }
    public bool IsHome => Page == "홈";
    public bool IsDevices => Page == "기기";
    public bool IsLog => Page == "연결 로그";
    public bool IsSettings => Page is "설정" or "연결 로그";
    public string LastRequest { get => _lastRequest; private set { _lastRequest = value; Notify(); } }
    public string LogPath => _log.FilePath;
    public bool HasDevices => Devices.Count > 0;
    private string[] SelectedIds => _settings.Value.SelectedDeviceIds ?? new[] { KeyboardId, MouseId }.Where(id => !string.IsNullOrEmpty(id)).Cast<string>().Distinct().ToArray();
    public bool IsSelectedDevice(string id) => SelectedIds.Contains(id);
    internal bool KnowsRole(string id,string role)
    {
        var observed=_monitor.Find(id)?.Info.Kind ?? (_serviceDevices??_previewDevices)?.FirstOrDefault(d=>d.Id==id)?.Kind;
        if(observed is not null and not "기기")return observed==role;
        return _settings.Value.SelectedDeviceNames.Any(d=>d.Id==id && d.Kind==role) || (role=="키보드"?id==KeyboardId:id==MouseId);
    }
    public int SelectedCount => SelectedIds.Length;
    public bool HasSelection => SelectedCount > 0;
    public bool NoDevices => DeviceChoices.Count == 0;
    public bool NoHomeDevices => HomeDevices.Count == 0;
    public string LogSummary => T($"{Logs.Count}건",$"{Logs.Count} entries");
    public string ExportLabel => _settings.Value.ExportDirectory is { } directory ? Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : T("로컬 폴더에 기록 중","Saving to the local folder");
    public bool HasExportFolder => _settings.Value.ExportDirectory is not null;
    public bool LogFolderEnabled
    {
        get=>_settings.Value.ExportEnabled && HasExportFolder;
        set
        {
            if(value==LogFolderEnabled)return;
            if(value && !HasExportFolder){_enableAfterFolder=true;try{ChooseExport();}finally{_enableAfterFolder=false;}Notify(nameof(LogFolderEnabled));return;}
            if(_deferUiWork){ConfigureExportAsync(_settings.Value.ExportDirectory,value).LogFaults(_log,"로그 폴더 변경 처리");return;}
            try{_log.SetExportDirectory(value?_settings.Value.ExportDirectory:null);SavePreference(_settings.Value with {ExportEnabled=value});}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){_log.Write($"외부 로그 저장 변경 실패: {error.Message}");Notify(nameof(LogFolderEnabled));}
        }
    }
    public bool CanSwitch => _service is not null ? _service.Connected && Devices.Any(d=>d.Online && IsSelectedDevice(d.Id)) : _previewDevices is not null
        ? _previewDevices.Any(d => d.Online && IsSelectedDevice(d.Id))
        : SelectedDevices().Any(d => d.TransportAvailable && d.LocalLinkConnected != false && d.HostCount > 0);
    // The user declined the service approval and the registered service is not running: nothing follows
    // the keyboard, so the window says so and how to fix it instead of showing "follow on".
    internal bool FollowStoppedAfterDecline => ServiceRegistration.FollowStoppedAfterDecline && _service is not null && !_serviceConnected;
    private volatile bool _serviceConnected;
    public string FollowStatus => FollowStoppedAfterDecline ? T("서비스 멈춤 · 따라가기 꺼짐", "Service stopped · Follow off")
        : FollowEnabled ? T("마우스 따라가기 켜짐", "Mouse follow on") : T("마우스 따라가기 꺼짐", "Mouse follow off");
    public string? FollowStatusHint => FollowStoppedAfterDecline
        ? T("키보드 따라가기를 다시 켜려면 Windows 서비스 관리에서 EasySwitch Device Service를 시작해 주세요.",
            "To resume following the keyboard, start EasySwitch Device Service in Windows Services.") : null;
    public bool FollowIndicatorOn => FollowEnabled && !FollowStoppedAfterDecline;
    public bool SelectedKeyboardOnline => Devices.Any(d => d.Id == KeyboardId && d.Online);
    public bool SelectedMouseOnline => Devices.Any(d => d.Id == MouseId && d.Online);
    public bool English => _settings.Value.Language == "en";
    public string T(string ko, string en) => English ? en : ko;
    public int? LastDestination => _lastDestination;
    public string ChannelLabel(int target) => _settings.Value.ChannelLabels.ElementAtOrDefault(target) is { Length: > 0 } text ? text : T($"채널 {target + 1}", $"Channel {target + 1}");
    public bool ChannelCurrent(int target) => IsCurrent(target);
    public string ChannelStatus(int target) => IsCurrent(target) ? T("현재 기기 연결 중", "Connected to this device") : _lastDestination == target ? T("마지막 전환 채널", "Last switched channel") : T("눌러서 전환", "Click to switch");
    public bool FloatingEnabled
    {
        get => _settings.Value.FloatingEnabled;
        set { if (value == FloatingEnabled) return; SavePreference(_settings.Value with { FloatingEnabled = value }); FloatingSettingsChanged?.Invoke(); }
    }
    public string FloatingSettingsLabel=>FloatingEnabled?T("플로팅 버튼 사용 중","Floating button · In use"):T("플로팅 버튼 꺼짐","Floating button · Off");
    public int FloatingTransparency
    {
        get => _settings.Value.FloatingTransparency;
        set { value = Math.Clamp(value, 0, 100); if (value == FloatingTransparency) return; SavePreference(_settings.Value with { FloatingTransparency = value }); FloatingSettingsChanged?.Invoke(); }
    }
    public AppSettings Preferences => _settings.Value;
    public bool ToastEnabled
    {
        get=>_settings.Value.ToastEnabled;
        set { if(value==ToastEnabled)return;SavePreference(_settings.Value with{ToastEnabled=value});ToastSettingsChanged?.Invoke(); }
    }
    public string ToastSettingsLabel=>ToastEnabled?T("토스트 켜짐","Toast · On"):T("토스트 꺼짐","Toast · Off");
    public int ToastSize
    {
        get=>_settings.Value.ToastSize;
        set { value=Math.Clamp(value,50,200);if(value==ToastSize)return;SavePreference(_settings.Value with{ToastSize=value});ToastSettingsChanged?.Invoke(); }
    }
    public int ToastTransparency
    {
        get=>_settings.Value.ToastTransparency;
        set { value=Math.Clamp(value,0,100);if(value==ToastTransparency)return;SavePreference(_settings.Value with{ToastTransparency=value});ToastSettingsChanged?.Invoke(); }
    }
    public bool BounceEnabled
    {
        get => _settings.Value.BounceEnabled;
        set { if(value==BounceEnabled)return;SavePreference(_settings.Value with {BounceEnabled=value});FloatingSettingsChanged?.Invoke(); }
    }
    public int FloatingSize
    {
        get => _settings.Value.FloatingSize;
        set { value=Math.Clamp(value,0,200); if(value==FloatingSize)return; SavePreference(_settings.Value with {FloatingSize=value});FloatingSettingsChanged?.Invoke(); }
    }
    public bool FloatingAlwaysShow
    {
        get => _settings.Value.FloatingAlwaysShow;
        set { if(value==FloatingAlwaysShow)return;SavePreference(_settings.Value with{FloatingAlwaysShow=value});FloatingSettingsChanged?.Invoke(); }
    }
    public int FloatingAnimationSpeed
    {
        get => _settings.Value.FloatingAnimationSpeed;
        set { value=EasySwitch.Core.FloatingAnimationSpeed.Clamp(value);if(value==FloatingAnimationSpeed)return;SavePreference(_settings.Value with {FloatingAnimationSpeed=value});FloatingSettingsChanged?.Invoke(); }
    }
    public void SetLanguage(string language) { SavePreference(_settings.Value with { Language = language }); }
    public void SetChannelLabel(int channel, string text)
    {
        var labels = Enumerable.Range(0, 3).Select(i => _settings.Value.ChannelLabels.ElementAtOrDefault(i) ?? "").ToArray();
        labels[channel] = text.Trim(); SavePreference(_settings.Value with { ChannelLabels = labels });
    }
    public void SaveFloatingPosition(string monitor, double x, double y) => SavePreference(_settings.Value with { FloatingMonitor = monitor, FloatingX = Math.Clamp(x, 0, 1), FloatingY = Math.Clamp(y, 0, 1) });
    public void ToggleDevice(DeviceInfo device)
    {
        var selected=SelectedIds.ToHashSet();if(!selected.Remove(device.Id))selected.Add(device.Id);
        var names=_settings.Value.SelectedDeviceNames.Where(d=>selected.Contains(d.Id)).ToList();
        foreach(var info in Devices.Where(d=>selected.Contains(d.Id)))
        {
            if(info.Kind=="기기" && names.Any(d=>d.Id==info.Id && d.Kind!="기기"))continue;
            names.RemoveAll(d=>d.Id==info.Id);names.Add(new(info.Id,info.Name,info.Kind));
        }
        Save(_settings.Value with {SelectedDeviceIds=selected.ToArray(),SelectedDeviceNames=names.ToArray()},$"[{device.Name}] 전환 대상 {(selected.Contains(device.Id)?"선택":"해제")}");
    }
    private void SavePreference(AppSettings value)
    {
        try { StoreSettings(value); NotifyAllState(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _log.Write($"설정 저장 실패: {error.Message}"); }
    }
    private void PublishDestination(int target) => Dispatch(() => { _lastDestination = target; NotifyAllState(); });

    public string? KeyboardId => _settings.Value.KeyboardId ?? "";
    public string? MouseId => _settings.Value.MouseId ?? "";
    public bool FollowEnabled
    {
        get => _settings.Value.FollowEnabled;
        set { if (value != FollowEnabled) Save(_settings.Value with { FollowEnabled = value }, $"키보드 따라 전환 {(value ? "켬" : "끔")}"); }
    }
    public bool LateDeviceSwitchEnabled
    {
        get => _settings.Value.LateDeviceSwitchEnabled;
        set { if (value != LateDeviceSwitchEnabled) Save(_settings.Value with { LateDeviceSwitchEnabled = value }, $"미연결 기기 연결 대기(최대 3초) {(value ? "켬" : "끔")}"); }
    }
    public MainViewModel(SettingsStore settings, AppLog log, Dispatcher dispatcher)
    {
        _settings = settings;
        _log = log;
        _dispatcher = dispatcher;
        _monitor = new DeviceMonitor(log,settings.StorageDirectory)
        {
            PendingFollowChecks = device => _pendingFollow is { } intent && intent.MouseIds.Contains(device.Id) ? intent.Checks : null,
            FinalFollowReady = (device, checks) => TryFollowReady(device, checks)
        };
        _monitor.ExpectDevices(SelectedIds);
        _switches = new SwitchCoordinator(log.Write);
        _page=HasSelection?"홈":"기기";
        NavigateCommand = new RelayCommand(p => Page = p?.ToString() ?? "홈");
        SwitchCommand = new RelayCommand(p => RequestSwitch(Convert.ToInt32(p), SwitchRequestSource.Command));
        RefreshCommand = new RelayCommand(_ => { _log.Write("사용자가 기기 새로 고침을 요청함"); if(_service is not null)RefreshServiceAsync().LogFaults(_log,"서비스 새로 고침 처리");else _monitor.Refresh(); });
        ChooseExportCommand = new RelayCommand(_ => ChooseExport());
        StopExportCommand = new RelayCommand(_ => SetExport(null));
        ExportLogCommand=new RelayCommand(_=>ExportLog());
        ExportCodesCommand=new RelayCommand(_=>ExportCodes());
        ToggleLogCommand = new RelayCommand(_ => { Page = IsLog ? "설정" : "연결 로그"; });
        foreach (var entry in log.Recent()) {Logs.Add(entry);if(!entry.IsProtocolTrace)ActivityLogs.Add(entry);}
        foreach(var entry in log.RecentCodes())CodeLogs.Add(entry);
        log.Added += OnLog;
        log.CodeAdded+=OnCode;
        _monitor.Changed += () => { TryFollow();SignalLateWaits();if(_deferUiWork)ObserveConnections(_monitor.Snapshot());Dispatch(UpdateDevices); };
        // Arm the follow re-check only after the signal was handled; the follow write is never delayed.
        _monitor.HostChanged += (keyboard,target) => { OnHostChanged(keyboard,target); ArmFollowExpiry(); NoteLateDeparture(keyboard.Id); };
        _monitor.SwitchEvidence += ObserveSwitchResult;
        _monitor.PairingInvalidated += device =>
        {
            // Invalidate in-flight results before the UI dispatcher can deselect a replaced slot.
            if (IsSelectedDevice(device.Id)) AdvanceSwitchGeneration();
            Dispatch(() =>
            {
                _switches.Cancel(device.Id, "수신기 슬롯 등록이 변경됨");
                var value = _settings.Value;
                if(IsSelectedDevice(device.Id))
                    Save(value with {SelectedDeviceIds=SelectedIds.Where(id=>id!=device.Id).ToArray(),SelectedDeviceNames=value.SelectedDeviceNames.Where(d=>d.Id!=device.Id).ToArray()},"변경된 수신기 슬롯의 이전 선택 해제");
                value=_settings.Value;
                if (value.KeyboardId == device.Id) Save(value with { KeyboardId = null, KeyboardName = null }, "이전 키보드 등록 선택 해제");
                if (_settings.Value.MouseId == device.Id) Save(_settings.Value with { MouseId = null, MouseName = null }, "이전 마우스 등록 선택 해제");
            });
        };
        _monitor.Arrived += device =>
        {
            var seenBefore = !_observedArrivals.TryAdd(device.Id, true);
            if(IsSelectedDevice(device.Id) && !device.DepartureSignalActive)_log.WriteCode($"{SwitchCode.Prefix} R0000 {CodeRole(device.Id)} {(seenBefore?"RET":"RDY")}");
            LogSentMouseReturn(device);
            if (!IsSelectedDevice(device.Id) || !KnowsRole(device.Id,"키보드")) return;
            if (device.DepartureSignalActive)
            {
                _log.WriteCode($"{SwitchCode.Prefix} R0000 {CodeRole(device.Id)} LATE");
                _log.Write($"[{device.Name}] 늦은 도착 확인 생략: 이미 더 최근의 출발 신호를 처리함");
                return;
            }
            _keyboardFeedback.Arrived(device);
            // A keyboard returning to this PC makes all previous departure intent stale, except a channel
            // request that is waiting for exactly this keyboard: its arrival is what that request waits for.
            if (seenBefore && WaitingForLateManual(device.Id))
                _log.Write($"[{device.Name}] 키보드 복귀: 수동 전환이 이 키보드의 연결을 기다리는 중이라 진행 중인 전환을 취소하지 않음");
            else if (seenBefore || HasKeyboardDeparture(device.Id))
            {
                AdvanceSwitchGeneration();
                ClearFollow("키보드의 이 PC 로컬 링크가 다시 감지됨",FollowCancel.Returned);
                _switches.CancelAll("키보드의 이 PC 로컬 링크가 다시 감지됨");
            }
            _log.Write($"[{device.Name}] 키보드의 이 PC 로컬 링크 도착 감지. 현재 채널은 별도 응답으로 확인하며 태블릿 LAN 알림은 이 버전에서 제공하지 않음");
        };
        UpdateDevices();
        CodeSettings();
        _followExpiry.Tick+=(_,_)=>{TryFollow();StopFollowExpiryWhenIdle();};
    }

    public void Start() { if(_service is not null){_service.Start();return;}if (_previewDevices is null) {_monitor.Start();_followExpiryAllowed=true;ArmFollowExpiry();} }
    // The re-check enforces the 10 s follow expiry and retries readiness. Run it only while a
    // follow waits; a follow keeps its own start time, so arming it later does not move the expiry.
    private void ArmFollowExpiry()=>Dispatch(()=>
    {
        if(!_followExpiryAllowed || Volatile.Read(ref _stopping)!=0 || _followExpiry.IsEnabled)return;
        lock(_followGate)if(_pendingFollow is null)return;
        _followExpiry.Start();
    });
    private void StopFollowExpiryWhenIdle()
    {
        lock(_followGate)if(_pendingFollow is not null)return;
        _followExpiry.Stop();
    }
    // Channel requests from the window, tray and floating button. SwitchAsync starts the writes
    // before it returns; the fault logger is attached afterwards and never delays them.
    internal void RequestSwitch(int target,string reason)=>SwitchAsync(target,reason).LogFaults(_log,"채널 전환 요청 처리");

    internal bool HardwareStarted=>_monitor.Started;
    internal IReadOnlyList<DeviceInfo> DeviceSnapshot=>_serviceDevices??_previewDevices??_monitor.Snapshot();
    internal DeviceRestoreStatus[] DeviceRestorations=>_monitor.Restorations;
    internal void EnableDeferredUiWork()
    {
        _deferUiWork=true;_log.EnableDeferredWrites();_settings.SaveFailed+=SettingsSaveFailed;
    }
    private void StoreSettings(AppSettings value)
    {
        if(!_applyingService && EnginePreferences.From(value).ContentFingerprint!=EnginePreferences.From(_settings.Value).ContentFingerprint)
            value=value with{EngineSettingsRevision=EnginePreferences.NextRevision(Math.Max(value.EngineSettingsRevision,_settings.Value.EngineSettingsRevision))};
        if(_deferUiWork)_=_settings.SaveDeferred(value);else _settings.Save(value);
        _monitor.ExpectDevices(SelectedIds);
    }
    private void SettingsSaveFailed(Exception error)=>_log.Post("설정 저장 실패: "+error.Message);
    internal void AttachService(ServiceClient client)
    {
        if(_monitor.Started && !_powerSuspended)throw new InvalidOperationException("기기 통로를 연 뒤 서비스로 변경할 수 없어.");
        _service=client;_serviceDevices=[];_engineFingerprint=EnginePreferences.From(_settings.Value).Fingerprint;
        _settings.Saved+=ServiceSettingsSaved;
        client.InitialPreferencesCompared+=preferences=>
        {
            if(_settings.LoadError is not null || preferences.ContentFingerprint!=EnginePreferences.From(_settings.Value).ContentFingerprint)
            {
                _settings.PreserveServiceSynchronization(preferences.Apply(new()));
            }
        };
        client.RestorePreferences(EnginePreferences.From(_settings.Value));
        client.SnapshotReceived+=snapshot=>{if(ReferenceEquals(_service,client))ReceiveServiceSnapshot(snapshot,client.CanApplyPreferences(snapshot));};
        client.AvailabilityChanged+=available=>
        {
            _serviceConnected=available;
            Dispatch(()=>
            {
                if(!available){_serviceDevices=(_serviceDevices??[]).Select(d=>d with{Online=false}).ToArray();UpdateDevices();}
                Notify(nameof(FollowStatus));Notify(nameof(FollowStatusHint));Notify(nameof(FollowIndicatorOn));
            });
        };
    }
    internal void FlushServiceSettings(){try{_settings.FlushAsync().GetAwaiter().GetResult();_service?.FlushConfigurationAsync().GetAwaiter().GetResult();}catch(Exception error){_log.Write("로그아웃 전 서비스 설정 저장 확인: "+error.Message);}}
    private void ServiceSettingsSaved(AppSettings settings)
    {
        var preferences=EnginePreferences.From(settings);var fingerprint=preferences.Fingerprint;
        if(_applyingService || fingerprint==_engineFingerprint)return;
        _engineFingerprint=fingerprint;_service?.Configure(preferences);
    }
    private void ReceiveServiceSnapshot(ServiceSnapshot snapshot,bool acceptPreferences)
    {
        if(Volatile.Read(ref _stopping)!=0)return;
        if(_service is {} client && !client.IsCurrent(snapshot))return;
        foreach(var item in snapshot.Events)
        {
            // Entries an earlier UI process already wrote to its file are shown again but not re-recorded.
            var history=item.Sequence<=snapshot.ClientRecordedThrough;
            if(item.Log is {} entry){if(history)_log.ImportHistory(entry);else _log.Import(entry);}
            if(item.Code is {} code){if(history)_log.ImportHistory(code);else _log.Import(code);}
            if(item.KeyboardTarget is {} target)
            {
                if(_keyboardEventEpoch!=snapshot.Epoch){_keyboardEventEpoch=snapshot.Epoch;_keyboardEventSequence=0;}
                if(item.Sequence>_keyboardEventSequence)
                {
                    _keyboardEventSequence=item.Sequence;
                    if(target is >=0 and <=2 && DateTimeOffset.Now-item.At<TimeSpan.FromSeconds(2))KeyboardSwitchObserved?.Invoke(target);
                }
            }
            if(item.Notice is {} notice && DateTimeOffset.Now-item.At<TimeSpan.FromSeconds(2))
            {
                var key=(snapshot.Epoch,notice.RunId,item.Connection);
                if(!_serviceRuns.TryGetValue(key,out var run)){if(_serviceRuns.Count>256)_serviceRuns.Clear();_serviceRuns[key]=run=++_serviceNoticeSequence;}
                var forwarded=notice with{RunId=run};
                if(item.Connection)ConnectionNoticeRequested?.Invoke(forwarded);else NoticeRequested?.Invoke(forwarded);
            }
        }
        if(snapshot.HistoryTruncated)_log.Write("서비스 표시 이력의 일부가 이전 구간으로 넘어감. 연결 기록·코드는 서비스 로그 파일과 내보내기에 보존됨");
        Interlocked.Exchange(ref _pendingPresentation,new(snapshot with{Events=[]},acceptPreferences));SchedulePresentation();
    }
    private void SchedulePresentation()
    {
        if(_dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _presentationScheduled,1)!=0)return;
        _dispatcher.BeginInvoke(()=>
        {
            try{if(Interlocked.Exchange(ref _pendingPresentation,null) is {} presentation && Volatile.Read(ref _stopping)==0)ApplyServiceSnapshot(presentation.Snapshot,presentation.AcceptPreferences);}
            finally{Interlocked.Exchange(ref _presentationScheduled,0);if(Volatile.Read(ref _pendingPresentation) is not null)SchedulePresentation();}
        },DispatcherPriority.Background);
    }
    private void ApplyServiceSnapshot(ServiceSnapshot snapshot,bool acceptPreferences)
    {
        if(_service is {} client && !client.IsCurrent(snapshot)){_log.Write("서비스 상태 반영 생략: 이전 연결의 응답");return;}
        var changed=_serviceDevices is null || !_serviceDevices.SequenceEqual(snapshot.Devices) || _lastDestination!=snapshot.LastDestination;
        var preferences=snapshot.Preferences.WithLateDefault(_settings.Value.LateDeviceSwitchEnabled);
        if(preferences.Revision==0 && _settings.Value.EngineSettingsRevision>0)
            preferences=preferences with{Revision=preferences.ContentFingerprint==EnginePreferences.From(_settings.Value).ContentFingerprint
                ?_settings.Value.EngineSettingsRevision:EnginePreferences.NextRevision(_settings.Value.EngineSettingsRevision)};
        if(acceptPreferences && (_service is null || _service.CanApplyPreferences(snapshot)) && preferences.Fingerprint!=EnginePreferences.From(_settings.Value).Fingerprint)
        {
            _applyingService=true;
            try{StoreSettings(preferences.Apply(_settings.Value));_engineFingerprint=preferences.Fingerprint;changed=true;}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){_log.Write("서비스 설정 반영 실패: "+error.Message);}
            finally{_applyingService=false;}
        }
        _serviceDevices=snapshot.Devices;_lastDestination=snapshot.LastDestination;
        if(LastRequest!=snapshot.LastRequest)LastRequest=snapshot.LastRequest;
        if(changed)UpdateDevices();
    }
    internal void ApplyEnginePreferences(EnginePreferences preferences)
    {
        preferences.Validate();preferences=preferences.WithLateDefault(_settings.Value.LateDeviceSwitchEnabled);var current=EnginePreferences.From(_settings.Value);
        if(preferences.Fingerprint==current.Fingerprint)return;
        if(preferences.ContentFingerprint==current.ContentFingerprint)
        {
            if(preferences.Revision>current.Revision)StoreSettings(preferences.Apply(_settings.Value));
            return;
        }
        Save(preferences.Apply(_settings.Value),"Windows 서비스의 전환 설정 변경");
    }
    private async Task RefreshServiceAsync(){try{await _service!.RefreshAsync();}catch(Exception error)when(error is IOException or TimeoutException or OperationCanceledException){_log.Write("서비스 새로 고침 실패: "+error.Message);}}
    // Callers are Windows suspend/resume and the service's execution-gap check, so a cancelled
    // follow is a power cancellation unless the caller says otherwise.
    internal async Task ChangePowerAsync(bool suspend,string reason,FollowCancel cancel=FollowCancel.Power)
    {
        var generation=Interlocked.Increment(ref _powerGeneration);_powerSuspended=suspend;
        _followExpiryAllowed=false;_followExpiry.Stop();_monitor.Suspend();AdvanceSwitchGeneration();ClearFollow(reason,cancel);_switches.CancelAll(reason);
        await _powerGate.WaitAsync();
        try
        {
            await _switches.StopAsync(reason);
            if(generation!=Volatile.Read(ref _powerGeneration) || Volatile.Read(ref _stopping)!=0)return;
            _observedArrivals.Clear();_log.Write(reason+": 오래된 전환을 취소함");
            _log.WriteCode($"{SwitchCode.Prefix} SVC POWER {(suspend?"SUSPEND":"RESUME")}");
            if(!suspend){_monitor.Recover();if(_previewDevices is null){_followExpiryAllowed=true;ArmFollowExpiry();}}
        }
        finally{_powerGate.Release();}
    }
    internal void BlockForSuspend(string reason)
    {
        _powerSuspended=true;_monitor.Suspend();AdvanceSwitchGeneration();ClearFollow(reason,FollowCancel.Power);_switches.CancelAll(reason);
    }

    internal void UsePreviewDevices(IReadOnlyList<DeviceInfo> devices)
    {
        _previewDevices = devices;
        UpdateDevices();
    }
    internal void SetPreviewDestination(int target) => PublishDestination(target);

    public async Task SwitchAsync(int target, string reason)
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        if (target is < 0 or > 2) { _log.Write($"전환 생략: 잘못된 목적지 {target}"); return; }
        if(_service is not null)
        {
            try{await _service.SwitchAsync(target,reason);}catch(Exception error)when(error is IOException or TimeoutException or OperationCanceledException){_log.Write("서비스 전환 요청 취소: "+error.Message);}
            return;
        }
        if(_powerSuspended){_log.Write("전환 생략: 절전 전환 처리 중");return;}
        var code=NewCodeRun(target,SwitchRequestSource.Code(reason));
        CodeEvent(code,"BEGIN");
        ClearFollow("사용자가 채널을 직접 요청함",FollowCancel.Manual);
        var generation = code.Generation = AdvanceSwitchGeneration();
        _switches.CancelAll("더 최근의 수동 전환 요청");
        // Online=false can mean only that one idle query timed out (measured 2026-10-23: the keyboard was
        // left out and only the mouse moved). A user's request goes to every selected device whose link is
        // not known to be gone and whose channel feature is known; the coordinator verifies the result.
        var devices = SelectedDevices().Where(ManualSwitchUsable).ToArray();
        // With nothing ready there is no write to delay, so the devices to wait for are chosen now.
        string[] late = devices.Length == 0 ? LateManualIds(devices) : [];
        if (devices.Length == 0 && late.Length == 0) { CodeEvent(code,"SKIP_LINK");_log.Write($"채널 {target + 1} 전환 생략: 선택한 기기에 사용할 수 있는 통로가 없음");LogManualExclusions(code,devices,late,false);PostNotice(code,[]);return; }
        Dispatch(() => LastRequest = $"마지막 요청: 채널 {target + 1}");
        _manual.Begin(generation,target);
        // A device that may still connect starts as pending ("switching" on screen); the ones not waited for
        // are marked after the writes below are issued.
        var othersPending = devices.Length > 0 && _settings.Value.LateDeviceSwitchEnabled && _previewDevices is null;
        BeginNotice(code,devices.Length > 0 ? devices.Select(d=>d.Id) : late,othersPending:othersPending);
        // Start mouse writes first, before the keyboard leaves this PC.
        (HostDevice Device,SwitchOutcome Outcome)[] results;
        SwitchOutcome?[] lateResults;
        try
        {
            var running=devices.Select(async d =>
            {
                var attempt=await SwitchWithCodeAsync(d,target,reason,code,generation).ConfigureAwait(false);
                PostSwitchOutcome(code,d,attempt);
                return (Device:d,attempt.Outcome);
            }).ToArray();
            // The writes above are already issued; only now pick the absent devices to wait for and record the rest.
            if (devices.Length > 0) late = LateManualIds(devices);
            var waiting = late.Select(id => SwitchLateAsync(id,target,reason,code,generation)).ToArray();
            LogManualExclusions(code,devices,late,othersPending);
            results = await Task.WhenAll(running).ConfigureAwait(false);
            lateResults = await Task.WhenAll(waiting).ConfigureAwait(false);
        }
        finally{_manual.Complete(generation);}
        if (generation != Volatile.Read(ref _batchGeneration)) return;
        if (results.Select(r => (SwitchOutcome?)r.Outcome).Concat(lateResults).Any(o => o is SwitchOutcome.TargetReported or SwitchOutcome.LocalLinkClosed)) PublishDestination(target);
        Dispatch(UpdateDevices);
    }
    // Selected devices a manual request cannot use now but may wait for: not ready, not leaving right now.
    private string[] LateManualIds(HostDevice[] included)
    {
        if(_previewDevices is not null)return [];
        var enabled=_settings.Value.LateDeviceSwitchEnabled;
        return SelectedIds.Where(id=>included.All(d=>d.Id!=id) && _monitor.Find(id) is var d &&
            LateDevicePreparation.ShouldWait(enabled,d?.DepartureSignalActive??false,d?.TransportAvailable??false,d?.LocalLinkConnected)).ToArray();
    }
    private bool WaitingForLateManual(string id)=>_settings.Value.LateDeviceSwitchEnabled && _lateWaits.TryGetValue(id,out var wait) && wait.Generation==Volatile.Read(ref _batchGeneration);
    private void NoteLateDeparture(string id){if(_lateWaits.TryGetValue(id,out var wait)){wait.Departed=true;SignalLateWaits();}}
    // Wakes the waits at once when a device changes; each wait also re-checks every 100 ms.
    private void SignalLateWaits()
    {
        if(_lateWaits.IsEmpty)return;
        Interlocked.Exchange(ref _lateSignal,new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }
    // Sends the request's channel once to a selected device that connects within 3 s of the request.
    // Cancelled waits never send later: the request generation, selection, setting and departure are
    // checked before every attempt, and the deadline counts from the request.
    private async Task<SwitchOutcome?> SwitchLateAsync(string id,int target,string reason,CodeRun code,long generation)
    {
        var wait=new LateWait(generation);_lateWaits[id]=wait;
        var role=CodeRole(id);var name=RowIdentity(id).Name;
        CodeEvent(code,"WAIT",role);
        _log.Write($"[{name}] 채널 {target+1} 수동 전환 대기: 선택한 기기가 아직 이 PC에 연결되지 않아 최대 {LateDevicePreparation.WaitMilliseconds/1000}초 기다림");
        try
        {
            while(true)
            {
                var signal=Volatile.Read(ref _lateSignal).Task;
                var cancel=Volatile.Read(ref _stopping)!=0?"앱 종료":_powerSuspended?"절전 전환 처리 중":!IsSelectedDevice(id)?"기기 선택 변경":
                    !_settings.Value.LateDeviceSwitchEnabled?"연결 대기 설정 꺼짐":generation!=Volatile.Read(ref _batchGeneration)?"더 최근 요청 또는 설정 변경":
                    wait.Departed?"기기 출발 신호":null;
                if(cancel is not null)
                {
                    CodeEvent(code,"CAN_PREP",role);_log.Write($"[{name}] 채널 {target+1} 수동 전환 대기 취소: {cancel}. 이 요청의 채널은 나중에 보내지 않음");
                    PostNotice(code,[SelectedRow(id,DeviceNoticeState.Unconfirmed)]);
                    if(wait.Departed)TrackLateMouse(code,id);
                    return null;
                }
                var elapsed=code.Clock.ElapsedMilliseconds;
                if(LateDevicePreparation.Expired(0,elapsed))
                {
                    CodeEvent(code,"CAN_EXP",role);_log.Write($"[{name}] 채널 {target+1} 수동 전환 대기 만료: {LateDevicePreparation.WaitMilliseconds/1000}초 안에 연결되지 않음. 이 요청의 채널은 나중에 보내지 않음");
                    PostNotice(code,[SelectedRow(id,DeviceNoticeState.Unconfirmed)]);
                    TrackLateMouse(code,id);return null;
                }
                if(_monitor.Find(id) is {} device && LateDevicePreparation.Ready(device.TransportAvailable,device.LocalLinkConnected,device.Restoring,device.Info.FeatureIndex,device.HostCount,device.Info.Online))
                {
                    var attempt=await SwitchWithCodeAsync(device,target,reason,code,generation).ConfigureAwait(false);
                    _log.Write($"[{device.Name}] 채널 {target+1} 수동 전환: 요청 {elapsed}ms 뒤 연결된 기기에 보냄");
                    PostSwitchOutcome(code,device,attempt);
                    return attempt.Outcome;
                }
                await Task.WhenAny(signal,Task.Delay((int)Math.Clamp(LateDevicePreparation.WaitMilliseconds-elapsed,1,100))).ConfigureAwait(false);
            }
        }
        finally{_lateWaits.TryRemove(new KeyValuePair<string,LateWait>(id,wait));}
    }
    // Restoring devices are left out because channel commands wait for the cached identity check.
    private static bool ManualSwitchUsable(HostDevice d)=>d.TransportAvailable && d.LocalLinkConnected != false && !d.Restoring && d.Info.FeatureIndex != 0 && d.HostCount > 0;
    // Every selected device that a manual request neither wrote to nor waits for gets its own reason. The
    // state is read after the writes were issued, so a device that became ready meanwhile says so.
    private void LogManualExclusions(CodeRun code,HostDevice[] included,string[] late,bool pendingShown)
    {
        foreach(var id in SelectedIds)
        {
            if(included.Any(d=>d.Id==id) || late.Contains(id))continue;
            var device=_monitor.Find(id);
            var reason=device is null?"이 PC에서 기기 통로를 찾지 못함":!device.TransportAvailable?"HID 통로 없음":
                device.LocalLinkConnected==false?"이 PC 로컬 링크 없음(다른 호스트에 있거나 꺼짐)":
                device.Restoring?"캐시 복원 확인 중(기기 정보 확인 전에는 채널 명령을 보내지 않음)":
                device.Info.FeatureIndex==0 || device.HostCount<=0?"채널 전환 기능(0x1814) 미확인":"요청 시점에는 준비되지 않았고 지금은 준비됨";
            var wait=_previewDevices is not null?"":_settings.Value.LateDeviceSwitchEnabled?". 이 PC를 떠나는 중이라 연결을 기다리지 않음":". 미연결 기기 연결 대기가 꺼져 있어 기다리지 않음";
            var name=device?.Name??_settings.Value.SelectedDeviceNames.FirstOrDefault(d=>d.Id==id)?.Name??id[..Math.Min(8,id.Length)];
            CodeEvent(code,"SKIP_LINK",CodeRole(id));
            _log.Write($"[{name}] 채널 {code.Target+1} 수동 전환 대상에서 제외: {reason}{wait}");
            if(pendingShown)PostNotice(code,[SelectedRow(id,DeviceNoticeState.Unavailable)]);
        }
    }

    private void OnHostChanged(HostDevice keyboard, int target)
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        if(_powerSuspended){_log.Write($"[{keyboard.Name}] 전환 신호 처리 생략: 절전 전환 처리 중");return;}
        var settings = _settings.Value;
        var code=NewCodeRun(target,"F");
        if (!IsSelectedDevice(keyboard.Id) || !KnowsRole(keyboard.Id,"키보드")) {CodeEvent(code,"SKIP_KEY");_log.Write($"[{keyboard.Name}] 따라 전환 생략: 선택한 키보드가 아님"); return; }
        CodeEvent(code,"KEY",CodeRole(keyboard.Id));
        PublishDestination(target);
        if (_manual.Matches(Volatile.Read(ref _batchGeneration),target))
        { CodeEvent(code,"SKIP_MAN");_log.Write("따라 전환 생략: 앱에서 같은 채널을 직접 전환하는 중"); return; }
        if(_keyboardFeedback.TryAccept(keyboard,target))KeyboardSwitchObserved?.Invoke(target);
        code.Generation = AdvanceSwitchGeneration();
        _switches.CancelAll("더 최근의 키보드 전환 신호");
        if (!settings.FollowEnabled) { CodeEvent(code,"SKIP_OFF");_log.Write("따라 전환 생략: 사용자가 자동 전환을 꺼 둠"); return; }
        var mouseIds=SelectedIds.Where(id=>KnowsRole(id,"마우스")).ToArray();
        if (mouseIds.Length==0) { CodeEvent(code,"SKIP_SEL");_log.Write("따라 전환 생략: 사용자가 마우스를 선택하지 않음"); return; }
        lock (_followGate)
        {
            if(code.Generation!=Volatile.Read(ref _batchGeneration))return;
            if (_pendingFollow is not null) {CodeEvent(_pendingFollow.Code,"CAN_NEW");_log.Write("이전 대기 전환 취소: 더 최근의 키보드 전환 신호를 받음");}
            _pendingFollow = new FollowIntent(mouseIds, target, FollowClock(),code);
            TrackKeyboardDeparture(code,keyboard.Id);
        }
        BeginNotice(code,[],keyboard.Id);
        Dispatch(() => LastRequest = $"키보드 전환 감지: 채널 {target + 1}");
        var started=TryFollow();
        string[] waiting;
        lock(_followGate)
        {
            waiting=_pendingFollow?.Code==code?_pendingFollow.MouseIds:[];
            if(!started && waiting.Length>0){CodeEvent(code,"WAIT");_log.Write("마우스 복귀 대기: 1초 간격으로 최대 10회 연결을 재확인하고, 준비되면 최신 전환을 보냄");}
        }
        // Ready mice were written above. A waiting mouse is often only marked unconfirmed by one idle
        // query timeout. Ask it now; the ten scheduled rechecks are timed from the keyboard signal.
        foreach(var id in waiting)_monitor.RefreshNow(id,"따라 전환 대기");
    }

    private bool TryFollow() => TryFollowReady(null, null);

    private bool TryFollowReady(HostDevice? finalDevice, FollowCheckSchedule? finalChecks)
    {
        lock (_followGate)
        {
            if (_pendingFollow is not { } intent || Volatile.Read(ref _stopping) != 0) return false;
            if (intent.Code.Generation != Volatile.Read(ref _batchGeneration)) return false;
            if (!_settings.Value.FollowEnabled || intent.MouseIds.Any(id=>!IsSelectedDevice(id)))
            {
                ClearFollow("자동 전환 설정 또는 선택한 마우스가 바뀜",FollowCancel.Settings);
                return false;
            }
            var overdue = FollowClock() - intent.At - FollowPreparation.WaitMilliseconds;
            // Only the last scheduled read on the same route may deliver a result past the deadline.
            // Bound its response time as well, so a stalled read or sleep cannot revive an old target.
            if (overdue > FollowCheckSchedule.FinalScanSlackMilliseconds &&
                (overdue > FollowCheckSchedule.FinalScanSlackMilliseconds + FollowPreparation.CheckIntervalMilliseconds ||
                 !intent.MouseIds.Any(id => _monitor.Find(id)?.IsFinishingFollow(intent.Checks) == true)))
            {
                ClearFollow("마우스 준비 대기 10초 만료. 오래된 전환을 보내지 않음",FollowCancel.Expired);
                return false;
            }
            var waiting=new List<string>();var ready=new List<HostDevice>();List<string>? notWaited=null;
            List<DeviceResult>? departed = null;
            foreach(var id in intent.MouseIds)
            {
                var mouse=_monitor.Find(id);
                var recovery = intent.Recoveries?.GetValueOrDefault(id);
                if (mouse is not null && HasAnnouncedMouseDeparture(mouse, intent.Code) &&
                    (recovery is null || (mouse.IdentityReady && mouse.Name == recovery.Name && mouse.Info.Kind == recovery.Kind)))
                {
                    (departed ??= []).Add(DeviceResult.FromOutcome(id, mouse.Name, "마우스", SwitchOutcome.LocalLinkClosed));
                    continue;
                }
                if (overdue > 0 && (!ReferenceEquals(mouse, finalDevice) || finalChecks != intent.Checks))
                {
                    waiting.Add(id);
                    continue;
                }
                if(recovery is not null)
                {
                    if(mouse is null || ReferenceEquals(mouse,recovery.FailedDevice) || !mouse.IdentityReady || mouse.LocalLinkConnected!=true || !mouse.Info.Online){waiting.Add(id);continue;}
                    if(mouse.Name!=recovery.Name || mouse.Info.Kind!=recovery.Kind)
                    {CodeEvent(intent.Code,"SKIP_ID",CodeRole(id));_log.Write("출력 복구 생략: 새 통로의 기기 정보가 이전 선택과 다름");PostNotice(intent.Code,[NoticeRow(id,DeviceNoticeState.Unavailable)]);continue;}
                }
                var readiness=FollowPreparation.Readiness(mouse is not null,mouse?.TransportAvailable??false,mouse?.LocalLinkConnected,mouse?.Info.Online??false,mouse?.HostCount??0,_observedArrivals.ContainsKey(id));
                if(readiness==FollowReadiness.Exclude){CodeEvent(intent.Code,"SKIP_LINK",CodeRole(id));_log.Write($"[{mouse!.Name}] 따라 전환 대상 제외: 이 실행에서 로컬 연결을 확인한 적이 없고 다른 호스트에 있음");PostNotice(intent.Code,[NoticeRow(id,DeviceNoticeState.Unavailable)]);continue;}
                if(readiness==FollowReadiness.Wait)
                {
                    // With the late-device setting off a mouse that is still preparing is left out, as on macOS.
                    if(!_settings.Value.LateDeviceSwitchEnabled){(notWaited??=[]).Add(id);continue;}
                    waiting.Add(id);continue;
                }
                ready.Add(mouse!);
            }
            _pendingFollow=waiting.Count==0?null:intent with {MouseIds=waiting.ToArray()};
            if(ready.Count>0)ExecuteFollowAsync(ready.ToArray(),intent,intent.Code.Generation).LogFaults(_log,"따라 전환 처리");
            if (departed is not null)
            {
                _log.Write($"채널 {intent.Target + 1} 따라 전환: {string.Join(", ", departed.Select(row => row.Name))}의 목적지 신호와 이 PC 링크 이탈 확인. 대기 중 전환 명령 생략");
                PostNotice(intent.Code, departed, intent.Code.Generation);
            }
            // Recorded after the ready mice's writes were started.
            foreach(var id in notWaited??[])
            {
                CodeEvent(intent.Code,"SKIP_LINK",CodeRole(id));
                _log.Write($"[{_monitor.Find(id)?.Name??RowIdentity(id).Name}] 따라 전환 대상 제외: 마우스가 아직 준비되지 않았고 미연결 기기 연결 대기가 꺼져 있어 기다리지 않음");
                PostNotice(intent.Code,[NoticeRow(id,DeviceNoticeState.Unavailable)]);
            }
            return ready.Count>0;
        }
    }
    private async Task ExecuteFollowAsync(HostDevice[] devices,FollowIntent intent,long generation)
    {
        var code=intent.Code;
        PostNotice(code,devices.Select(d=>new DeviceResult(d.Name,null,d.Info.Kind,d.Id,DeviceNoticeState.Switching)).ToArray());
        await Task.WhenAll(devices.Select(async device=>
        {
            var attempt=await SwitchWithCodeAsync(device,intent.Target,"키보드 Easy-Switch 신호",code,generation).ConfigureAwait(false);
            if(device.TransportRecoveryRequired && attempt.Outcome is not (SwitchOutcome.AlreadyCurrent or SwitchOutcome.TargetReported or SwitchOutcome.LocalLinkClosed) && QueueRecoveredFollow(device,intent,generation))return;
            PostSwitchOutcome(code,device,attempt);
        })).ConfigureAwait(false);
    }
    private bool QueueRecoveredFollow(HostDevice device,FollowIntent intent,long generation)
    {
        var code=intent.Code;
        lock(_followGate)
        {
            if(generation!=Volatile.Read(ref _batchGeneration) || Volatile.Read(ref _stopping)!=0 || !_settings.Value.FollowEnabled || !IsSelectedDevice(device.Id) || FollowPreparation.Expired(intent.At,FollowClock()))
            {CodeEvent(code,"CAN_IO",CodeRole(device.Id));_log.Write("출력 복구 전환 취소: 더 최신 요청·기기 선택/따라가기 변경·종료 또는 기존 10초 대기 한도에 해당함");return false;}
            var current=_pendingFollow;
            if(current is not null && current.Code!=code)return false;
            var cached=_settings.Value.SelectedDeviceNames.FirstOrDefault(d=>d.Id==device.Id);
            var identity=new FollowRecovery(device,device.Info.Kind=="기기"?cached?.Name??device.Name:device.Name,device.Info.Kind=="기기"?cached?.Kind??device.Info.Kind:device.Info.Kind);
            var recoveries=current?.Recoveries?.ToDictionary(p=>p.Key,p=>p.Value)??[];recoveries[device.Id]=identity;
            _pendingFollow=intent with { MouseIds=(current?.MouseIds??[]).Append(device.Id).Distinct().ToArray(), Recoveries=recoveries };
            CodeEvent(code,"WAIT_IO",CodeRole(device.Id));_log.Write("출력 통로 복구 대기: 기기 선택은 유지하며 새 통로에서 같은 기기의 로컬 응답을 확인한 뒤 최신 전환만 이어감");
            PostNotice(code,[new(device.Name,null,device.Info.Kind,device.Id,DeviceNoticeState.Switching)]);
        }
        TryFollow();ArmFollowExpiry();return true;
    }
    // othersPending: a manual request may still wait for the selected devices it is not sending to yet.
    private void BeginNotice(CodeRun code,IEnumerable<string> switching,string? keyboard=null,bool othersPending=false)
    {
        var sending=switching.ToHashSet();var ids=SelectedIds;
        void Publish()=>PostNotice(code,ids.Select(id=>
        {
            var (name,kind)=RowIdentity(id);
            var state=id==keyboard?DeviceNoticeState.SignalObserved:sending.Contains(id)?DeviceNoticeState.Switching:(keyboard is not null && kind=="마우스") || othersPending?DeviceNoticeState.Waiting:DeviceNoticeState.Unavailable;
            return new DeviceResult(name,null,kind,id,state);
        }).ToArray());
        if(_deferUiWork)Publish();else Dispatch(Publish);
    }
    // Name and kind of a selected device for its notice row, also when it is not connected.
    private (string Name,string Kind) RowIdentity(string id)
    {
        var info=_monitor.Find(id)?.Info ?? _previewDevices?.FirstOrDefault(d=>d.Id==id);
        var cached=_settings.Value.SelectedDeviceNames.FirstOrDefault(d=>d.Id==id);
        var name=info?.Name??cached?.Name??(id==KeyboardId?_settings.Value.KeyboardName??T("키보드","Keyboard"):id==MouseId?_settings.Value.MouseName??T("마우스","Mouse"):T("기기","Device"));
        var kind=KnowsRole(id,"키보드")?"키보드":KnowsRole(id,"마우스")?"마우스":info?.Kind??cached?.Kind??"기기";
        return (name,kind);
    }
    private DeviceResult SelectedRow(string id,DeviceNoticeState state){var (name,kind)=RowIdentity(id);return new(name,null,kind,id,state);}
    private void PostNotice(CodeRun code,IReadOnlyList<DeviceResult> rows,long? onlyGeneration=null)
    {
        var notice=new SwitchNotice(T($"채널 {code.Target+1} 전환",$"Switch to channel {code.Target+1}"),rows,code.Id);
        void Publish()
        {
            if (onlyGeneration is null || CurrentResultGeneration(onlyGeneration.Value))
                NoticeRequested?.Invoke(notice);
        }
        if(_deferUiWork)Publish();else Dispatch(Publish);
    }
    private DeviceResult NoticeRow(string id,DeviceNoticeState state)
    {
        var device=_monitor.Find(id);var cached=_settings.Value.SelectedDeviceNames.FirstOrDefault(d=>d.Id==id);
        return new(device?.Name??cached?.Name??T("마우스","Mouse"),null,"마우스",id,state);
    }

    // The caller classifies the cancellation; the log reason is free text (it can hold device
    // names) and never decides the status code.
    internal enum FollowCancel { Settings, Expired, Returned, Manual, Stopped, Power }
    private static string CancelCode(FollowCancel cancel)=>cancel switch
    {
        FollowCancel.Expired=>"CAN_EXP",FollowCancel.Returned=>"CAN_RET",FollowCancel.Manual=>"CAN_MAN",
        FollowCancel.Stopped=>"CAN_STOP",FollowCancel.Power=>"CAN_PWR",_=>"CAN_CFG",
    };
    private void ClearFollow(string reason,FollowCancel cancel)
    {
        lock (_followGate)
        {
            if (_pendingFollow is not { } intent) return;
            _pendingFollow = null;
            var expired=cancel==FollowCancel.Expired;
            CodeEvent(intent.Code,CancelCode(cancel));
            PostNotice(intent.Code,intent.MouseIds.Select(id=>NoticeRow(id,expired?DeviceNoticeState.WaitExpired:DeviceNoticeState.Cancelled)).ToArray());
            if(expired)foreach(var id in intent.MouseIds)TrackLateMouse(intent.Code,id);
            _log.Write($"대기 중인 따라 전환 취소: {reason}");
        }
    }

    // Log only. A mouse this app sent away that is back on this PC within the follow window did not stay
    // on the destination. This PC cannot tell the mouse's own return from an empty channel (measured about
    // 5.6 s) from another host bringing it here (T5 2026-11-01: all three returns were another host), so
    // the line states what was seen and does not call the send failed.
    // Nothing here changes what is sent, retried or cancelled.
    private void LogSentMouseReturn(HostDevice device)
    {
        if(!_sentMice.TryRemove(device.Id,out var sent))return;
        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(sent.At);
        if(elapsed.TotalMilliseconds>FollowPreparation.WaitMilliseconds)return;
        _log.Write($"[{sent.Name}] 보낸 마우스가 {elapsed.TotalSeconds:F1}초 만에 이 PC로 돌아옴: 채널 {sent.Target+1}로 보낸 뒤({sent.Reason}) 이 PC 로컬 링크가 다시 올라옴. 스스로 돌아왔는지 다른 호스트가 데려왔는지는 이 PC에서 구분하지 못함(전환 동작은 바꾸지 않음)");
    }

    private IEnumerable<HostDevice> SelectedDevices()
    {
        foreach(var device in SelectedIds.Select(id=>_monitor.Find(id)).Where(d=>d is not null).Cast<HostDevice>().OrderBy(d=>d.Info.Kind=="마우스"?0:1))yield return device;
    }
    private CodeRun NewCodeRun(int target,string source)=>new(Interlocked.Increment(ref _codeSequence),source,target);
    private void CodeSettings()=>_log.WriteCode($"{SwitchCode.Prefix} CFG F{(FollowEnabled?1:0)} K{SelectedIds.Count(id=>KnowsRole(id,"키보드"))} M{SelectedIds.Count(id=>KnowsRole(id,"마우스"))}");
    private void CodeEvent(CodeRun code,string stage,string role="ALL")=>_log.WriteCode($"{SwitchCode.Prefix} R{code.Id:D4} {code.Source}{code.Target+1} {role} {stage} E{code.Clock.ElapsedMilliseconds}");
    private string CodeRole(string id)
    {
        var role=KnowsRole(id,"키보드")?"키보드":KnowsRole(id,"마우스")?"마우스":"기기";
        var ids=SelectedIds.Where(x=>role=="기기" || KnowsRole(x,role)).ToArray();
        return (role=="키보드"?"K":role=="마우스"?"M":"D")+(Math.Max(0,Array.IndexOf(ids,id))+1);
    }
    private async Task<SwitchAttempt> SwitchWithCodeAsync(HostDevice device,int target,string reason,CodeRun code,long generation)
    {
        var role=CodeRole(device.Id);
        var link = device.ConnectionGeneration;
        long writeStarted = 0, lastWrite = 0;
        var outcome = await _switches.SwitchAsync(device,target,reason,p=>
        {
            if(p.Step==SwitchStep.WriteStarted)writeStarted=System.Diagnostics.Stopwatch.GetTimestamp();
            if(p.Step==SwitchStep.Written)lastWrite=writeStarted;
            if(p.Step==SwitchStep.Written && code.Source!="F" && KnowsRole(device.Id,"키보드"))
            {
                if(SelectedIds.Any(id=>KnowsRole(id,"마우스")))TrackKeyboardDeparture(code,device.Id);
            }
            if(p.Step==SwitchStep.Written && KnowsRole(device.Id,"마우스"))_sentMice[device.Id]=new(System.Diagnostics.Stopwatch.GetTimestamp(),target,device.Name,reason);
            _log.WriteCode(SwitchCode.Format(code.Id,code.Source,target,role,code.Clock.ElapsedMilliseconds,p));
            if(generation==Volatile.Read(ref _batchGeneration) && Volatile.Read(ref _stopping)==0 && DeviceResult.FromProgress(device.Id,device.Name,device.Info.Kind,p) is {} row)
            {
                // A write can complete synchronously on the UI thread. Queue painting so it
                // cannot hold up scheduling the other selected device's write.
                void Publish()
                {
                    if(generation==Volatile.Read(ref _batchGeneration) && Volatile.Read(ref _stopping)==0)PostNotice(code,[row]);
                }
                if(_deferUiWork)_=Task.Run(Publish);else if(!_dispatcher.HasShutdownStarted)_dispatcher.BeginInvoke(Publish);
            }
        }).ConfigureAwait(false);
        return new(outcome,link,lastWrite);
    }

    private bool IsCurrent(int channel)
    {
        var selected = Devices.Where(d => IsSelectedDevice(d.Id)).ToArray();
        return selected.Any(d => d.Online && d.CurrentHost == channel);
    }

    private void UpdateDevices()
    {
        var snapshot = DeviceSnapshot;
        Devices.Clear();
        foreach (var device in snapshot) Devices.Add(device);
        DeviceChoices.Clear();
        HomeDevices.Clear();
        var visible = snapshot.ToList();
        foreach(var saved in _settings.Value.SelectedDeviceNames.Where(s=>IsSelectedDevice(s.Id)))
            if(visible.All(d=>d.Id!=saved.Id))visible.Add(new(saved.Id,saved.Name,"",saved.Kind,false,0,null,0));
        foreach (var saved in new[] { (KeyboardId, _settings.Value.KeyboardName, "키보드"), (MouseId, _settings.Value.MouseName, "마우스") })
        {
            if (!string.IsNullOrEmpty(saved.Item1) && visible.All(d => d.Id != saved.Item1))
                visible.Add(new DeviceInfo(saved.Item1, saved.Item2 ?? saved.Item3, "", saved.Item3, false, 0, null, 0));
        }
        foreach (var device in visible)
        {
            var choice = new DeviceChoice(this, device);
            DeviceChoices.Add(choice);
            if (choice.IsSelected) HomeDevices.Add(choice);
        }
        NotifyAllState();
        if(!_deferUiWork)ObserveConnections(snapshot);
    }
    private void ObserveConnections(IReadOnlyList<DeviceInfo> snapshot)
    {
        var connected=new List<DeviceResult>();
        foreach(var info in snapshot)
        {
            var device=_monitor.Find(info.Id);
            if(device is null || device.LocalLinkConnected==false || device.DepartureSignalActive)continue;
            if(_localConnections.Observe(device.Info,device,device.ConnectionGeneration) is {} notice)connected.Add(notice);
        }
        if(connected.Count>0)ConnectionNoticeRequested?.Invoke(new(T("기기 연결됨","Devices connected"),connected,Interlocked.Increment(ref _connectionNoticeSequence)));
    }

    private void Save(AppSettings settings, string reason)
    {
        try
        {
            StoreSettings(settings);
            AdvanceSwitchGeneration();
            ClearFollow(reason,FollowCancel.Settings);
            _switches.CancelAll(reason);
            SignalLateWaits();
            _log.Write(reason);
            CodeSettings();
            UpdateDevices();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Write($"설정 저장 실패: {error.Message}");
        }
        NotifyAllState();
    }

    private void ChooseExport()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("앱이 로그를 함께 기록할 폴더 선택","Choose a folder for EasySwitch to save logs to"), Multiselect = false };
        if (dialog.ShowDialog() == true) SetExport(dialog.FolderName);
    }

    private void SetExport(string? path)
    {
        if(_deferUiWork){ConfigureExportAsync(path,path is not null && (_settings.Value.ExportEnabled || _enableAfterFolder)).LogFaults(_log,"로그 폴더 변경 처리");return;}
        var previous = _settings.Value;
        try
        {
            var enabled=path is not null && (previous.ExportEnabled || _enableAfterFolder);
            _log.SetExportDirectory(enabled?path:null);
            StoreSettings(previous with { ExportDirectory = path, ExportEnabled=enabled });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            try { _log.SetExportDirectory(previous.ExportEnabled?previous.ExportDirectory:null); } catch (Exception restore) { _log.Write($"외부 기록 복구 실패: {restore.Message}"); }
            _log.Write($"로그 폴더 변경 실패: {error.Message}");
        }
        Notify(nameof(ExportLabel));
        Notify(nameof(HasExportFolder));
        Notify(nameof(LogFolderEnabled));
    }
    private async Task ConfigureExportAsync(string? path,bool enabled)
    {
        var generation=++_exportGeneration;var previous=_settings.Value;
        StoreSettings(previous with{ExportDirectory=path,ExportEnabled=enabled});NotifyAllState();
        try
        {
            await _log.QueueWork(()=>_log.SetExportDirectory(enabled?path:null));
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log.Post("로그 폴더 변경 실패: "+error.Message);
            if(generation==_exportGeneration){StoreSettings(_settings.Value with{ExportDirectory=previous.ExportDirectory,ExportEnabled=previous.ExportEnabled});NotifyAllState();}
        }
    }
    private async void ExportLog()
    {
        var picker=new Microsoft.Win32.SaveFileDialog{Title=T("연결 로그 내보내기","Export connection log"),Filter="Text log (*.txt)|*.txt",FileName=$"easyswitch-pc-{DateTime.Now:yyyyMMdd-HHmmss}.txt"};
        if(picker.ShowDialog()!=true)return;
        try{if(_service is not null)await _service.ExportAsync(picker.FileName,false);else File.WriteAllLines(picker.FileName,_log.Recent().Reverse().Select(e=>e.Line),new System.Text.UTF8Encoding(true));}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException){_log.Write($"로그 내보내기 실패: {error.Message}");}
    }
    private async void ExportCodes()
    {
        var picker=new Microsoft.Win32.SaveFileDialog{Title=T("코드 로그 내보내기","Export status codes"),Filter="Code log (*.codes.txt)|*.codes.txt|Text log (*.txt)|*.txt",FileName=$"easyswitch-pc-{DateTime.Now:yyyyMMdd-HHmmss}.codes.txt"};
        if(picker.ShowDialog()!=true)return;
        try{if(_service is not null)await _service.ExportAsync(picker.FileName,true);else _log.ExportCodes(picker.FileName);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException){_log.Write($"코드 로그 내보내기 실패: {error.Message}");}
    }

    private void OnLog(LogEntry entry)
    {
        // When diagnostic tracing is explicitly enabled, keep it in the file and connection
        // log view without queueing packet updates on other screens.
        if(entry.IsProtocolTrace && !IsLog)return;
        if(_dispatcher.CheckAccess()){AddLog(entry);Notify(nameof(LogSummary));return;}
        _pendingLogs.Enqueue(entry);ScheduleLogs();
    }
    private void AddLog(LogEntry entry)
    {
        if(Logs.Contains(entry))return;
        Logs.Insert(0,entry);while(Logs.Count>600)Logs.RemoveAt(Logs.Count-1);
        if(!entry.IsProtocolTrace){ActivityLogs.Insert(0,entry);while(ActivityLogs.Count>600)ActivityLogs.RemoveAt(ActivityLogs.Count-1);}
    }
    private void OnCode(CodeLogEntry entry)
    {
        if(_dispatcher.CheckAccess()){CodeLogs.Insert(0,entry);while(CodeLogs.Count>600)CodeLogs.RemoveAt(CodeLogs.Count-1);return;}
        _pendingCodes.Enqueue(entry);ScheduleLogs();
    }
    private void ScheduleLogs()
    {
        if(_dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _logsScheduled,1)!=0)return;
        _dispatcher.BeginInvoke(()=>
        {
            var clock=System.Diagnostics.Stopwatch.StartNew();var count=0;
            while(count++<128 && clock.ElapsedMilliseconds<6 && _pendingLogs.TryDequeue(out var entry))AddLog(entry);
            count=0;
            while(count++<128 && clock.ElapsedMilliseconds<8 && _pendingCodes.TryDequeue(out var code)){CodeLogs.Insert(0,code);while(CodeLogs.Count>600)CodeLogs.RemoveAt(CodeLogs.Count-1);}
            Notify(nameof(LogSummary));Interlocked.Exchange(ref _logsScheduled,0);
            if(!_pendingLogs.IsEmpty || !_pendingCodes.IsEmpty)ScheduleLogs();
        },DispatcherPriority.Background);
    }
    private void Dispatch(Action action)
    {
        if (_dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action);
    }
    internal void ReportNoticeError(Exception error)=>_log.Write($"토스트 표시 오류: {error}");
    internal void WriteUiLog(string message)=>_log.Write(message);
    private void NotifyAllState()=>Notify("");
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);
        _followExpiryAllowed=false;_followExpiry.Stop();
        ClearFollow("앱 종료",FollowCancel.Stopped);
        await _switches.StopAsync("앱 종료").ConfigureAwait(false);
        await _monitor.DisposeAsync().ConfigureAwait(false);
        _log.Added -= OnLog;
        _log.CodeAdded-=OnCode;
        _settings.Saved-=ServiceSettingsSaved;
        if(_service is not null)await _service.DisposeAsync();
        await _settings.FlushAsync().ConfigureAwait(false);await _log.FlushAsync().ConfigureAwait(false);
        _settings.SaveFailed-=SettingsSaveFailed;
    }

    private sealed record FollowRecovery(HostDevice FailedDevice,string Name,string Kind);
    private sealed record FollowIntent(string[] MouseIds, int Target, long At,CodeRun Code,IReadOnlyDictionary<string,FollowRecovery>? Recoveries=null)
    {
        public FollowCheckSchedule Checks { get; } = new(At);
    }
    private sealed record CodeRun(int Id,string Source,int Target)
    {
        public long StartedAt { get; }=System.Diagnostics.Stopwatch.GetTimestamp();
        public long Generation { get; set; }
        public System.Diagnostics.Stopwatch Clock { get; }=System.Diagnostics.Stopwatch.StartNew();
    }
}

public sealed class DeviceChoice
{
    private readonly MainViewModel _owner;
    public DeviceInfo Info { get; }
    public bool IsSelected => _owner.IsSelectedDevice(Info.Id);
    public bool IsKeyboard => _owner.KnowsRole(Info.Id,"키보드");
    public string Status => Info.Online ? $"연결됨 · {(IsKeyboard ? "키보드" : Info.Kind)}" : "연결 안 됨";
    public string HomeStatus => !Info.Online ? "연결 안 됨" : IsKeyboard
        ? _owner.FollowEnabled ? "키보드: 전환 감지 중" : "키보드: 연결됨"
        : "마우스: 전환 준비됨";
    public ICommand ToggleCommand { get; }
    public DeviceChoice(MainViewModel owner, DeviceInfo info)
    {
        _owner = owner;
        Info = info;
        ToggleCommand = new RelayCommand(_ => Toggle());
    }
    public void Toggle()
    {
        if(IsKeyboard || _owner.KnowsRole(Info.Id,"마우스"))_owner.ToggleDevice(Info);
    }
}



public sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
}

// A switch reason is also the reason field of a service request, so the UI and the service send
// these exact strings. The status-code source letter is looked up from them, not from wording.
internal static class SwitchRequestSource
{
    internal const string HomeTile="홈 채널 버튼", Command="채널 버튼", Tray="트레이 채널 버튼", Floating="플로팅 채널 버튼";
    internal static string Code(string reason)=>reason switch { Tray=>"T", Floating=>"P", _=>"B" };
}
