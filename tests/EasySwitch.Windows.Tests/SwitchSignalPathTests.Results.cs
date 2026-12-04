using System.Collections.Concurrent;
using EasySwitch.Core;
using EasySwitch.Windows.Hardware;

namespace EasySwitch.Windows.Tests;

public sealed partial class SwitchSignalPathTests
{
    [Fact]
    public void QueuedUnconfirmedNoticeCannotUndoObservedCompletion()
    {
        var uncertain = new SwitchNotice("Channel 2", [DeviceResult.FromOutcome("m", "Mouse", "마우스", SwitchOutcome.Unverified)], 2);
        var departed = uncertain with { Devices = [DeviceResult.FromOutcome("m", "Mouse", "마우스", SwitchOutcome.LocalLinkClosed)] };
        var confirmed = uncertain with { Devices = [DeviceResult.FromOutcome("m", "Mouse", "마우스", SwitchOutcome.TargetReported)] };
        Assert.Equal(departed.Devices, SwitchNotice.Merge(departed, uncertain).Devices);
        Assert.Equal(confirmed.Devices, SwitchNotice.Merge(departed, confirmed).Devices);
        Assert.Equal(confirmed.Devices, SwitchNotice.Merge(confirmed, departed).Devices);
        Assert.Equal(uncertain.Devices, SwitchNotice.Merge(confirmed, uncertain with { RunId = 3 }).Devices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task BoltReturnReportsConnectionAndCancelsThePendingDeparture(bool hasLinkUpNotice) => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard");
        var mouseWire = new FakeWire("mouse") { Name = "Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, keyWire, mouseWire);
        var keyboard = await Arrive(monitor, keyWire);
        var mouse = await Arrive(monitor, mouseWire);
        var notices = Notices(vm);
        var connections = ConnectionNotices(vm);
        mouse.MarkOffline();
        monitor.Process(keyWire, Event(1, 9, 1));
        var outbound = notices.First().RunId;
        var outboundRevision = keyboard.HostQueryRevision;
        monitor.Process(keyWire, [0x10, 1, 0x41, 0x10, 0x41, 0x66, 0xB3]);
        Assert.False(keyboard.ReportLocalHost(new(3, 0), outboundRevision));
        if (hasLinkUpNotice) monitor.Process(keyWire, [0x10, 1, 0x41, 0x10, 0x01, 0x66, 0xB3]);
        else Assert.True(keyboard.ReportLocalHost(new(3, 0), keyboard.HostQueryRevision));
        Assert.Single(notices, n => n.Devices.Any(r => r.State == DeviceNoticeState.Cancelled));
        Assert.True(keyboard.Info.Online);
        mouse.ReportLocalHost(new(3, 0));
        await Until(() => Rows(connections, keyboard.Id).Length > 0);
        Assert.Equal(DeviceNoticeState.Connected, Assert.Single(Rows(connections, keyboard.Id)).State);
        Assert.All(notices, n => Assert.Equal(outbound, n.RunId));
        Assert.Equal(0, mouseWire.Writes);
    });

    [Fact]
    public Task BluetoothMouseAndKeyboardReturningInThatOrderOnlyReportConnections() => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard", false);
        var mouseWire = new FakeWire("mouse", false) { Name = "Mouse", Kind = 3, CloseOnWrite = true };
        await using var vm = Selected(log, out var monitor, true, keyWire, mouseWire);
        var keyboard = await Arrive(monitor, keyWire);
        var mouse = await Arrive(monitor, mouseWire);
        var notices = Notices(vm);
        var connections = ConnectionNotices(vm);
        monitor.Process(keyWire, Event(0xFF, 9, 1));
        var outbound = notices.First().RunId;
        Assert.Equal(1, mouseWire.Writes);
        Leave(keyboard, keyWire);
        Leave(mouse, mouseWire);
        var back = new FakeWire("mouse", false) { Name = "Mouse", Kind = 3 };
        await Arrive(monitor, back);
        await Arrive(monitor, new FakeWire("keyboard", false));
        await Until(() => Rows(connections, keyboard.Id).Length > 0 && Rows(connections, mouse.Id).Length > 0);
        Assert.Equal(DeviceNoticeState.Connected, Assert.Single(Rows(connections, mouse.Id)).State);
        Assert.Equal(DeviceNoticeState.Connected, Assert.Single(Rows(connections, keyboard.Id)).State);
        Assert.All(notices, n => Assert.Equal(outbound, n.RunId));
        Assert.Equal(0, back.Writes);
    });

    [Fact]
    public Task TwoMiceReturningAfterTheKeyboardEachReportAConnection() => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard");
        var first = new FakeWire("first") { Name = "First Mouse", Kind = 3 };
        var second = new FakeWire("second") { Name = "Second Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, keyWire, first, second);
        await Arrive(monitor, keyWire);
        var firstMouse = await Arrive(monitor, first);
        var secondMouse = await Arrive(monitor, second);
        firstMouse.MarkOffline();
        secondMouse.MarkOffline();
        var notices = Notices(vm);
        var connections = ConnectionNotices(vm);
        monitor.Process(keyWire, Event(1, 9, 1));
        var outbound = notices.First().RunId;
        monitor.Process(first, [0x10, 1, 0x41, 0x10, 0x42, 0x42, 0xB0]);
        monitor.Process(second, [0x10, 1, 0x41, 0x10, 0x42, 0x42, 0xB0]);
        monitor.Process(keyWire, [0x10, 1, 0x41, 0x10, 0x41, 0x66, 0xB3]);
        monitor.Process(keyWire, [0x10, 1, 0x41, 0x10, 0x01, 0x66, 0xB3]);
        Assert.True(firstMouse.ReportLocalHost(new(3, 0), firstMouse.HostQueryRevision));
        Assert.True(secondMouse.ReportLocalHost(new(3, 0), secondMouse.HostQueryRevision));
        await Until(() => Rows(connections, secondMouse.Id).Length > 0);
        Assert.Equal(DeviceNoticeState.Connected, Assert.Single(Rows(connections, firstMouse.Id)).State);
        Assert.Equal(DeviceNoticeState.Connected, Assert.Single(Rows(connections, secondMouse.Id)).State);
        Assert.All(notices, n => Assert.Equal(outbound, n.RunId));
        Assert.Equal(0, first.Writes + second.Writes);
    });

    [Theory]
    [InlineData("departure")]
    [InlineData("channel")]
    [InlineData("other target")]
    public Task LateEvidenceUpdatesTheOriginalUnconfirmedMouseWithoutAnotherWrite(string evidence) => Sta(async () =>
    {
        using var log = Log();
        var wire = new FakeWire("mouse") { Name = "Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, wire);
        var mouse = await Arrive(monitor, wire);
        var notices = Notices(vm);
        wire.HostError = true;
        await vm.SwitchAsync(1, SwitchRequestSource.Command);
        await Until(() => Rows(notices, mouse.Id).Any(r => r.State == DeviceNoticeState.Unconfirmed));
        var run = notices.Last(n => n.Devices.Any(r => r.State == DeviceNoticeState.Unconfirmed)).RunId;
        var writes = wire.Writes;
        Assert.True(writes > 0);
        mouse.MarkOffline();
        mouse.ReportLocalHost(new(3, 1), mouse.HostQueryRevision, requestedAt: 1);
        mouse.ReportLocalHost(new(3, 0));
        Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State is DeviceNoticeState.Departed or DeviceNoticeState.Confirmed);
        if (evidence == "other target") monitor.Process(wire, Event(1, 9, 2));
        var departed = evidence != "channel";
        if (departed) monitor.Process(wire, [0x10, 1, 0x41, 0x10, 0x41, 0x66, 0xB3]);
        else mouse.ReportLocalHost(new(3, 1));
        Assert.Equal(writes, wire.Writes);
        if (evidence == "other target")
        {
            Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State is DeviceNoticeState.Departed or DeviceNoticeState.Confirmed);
            return;
        }
        var update = Assert.Single(notices, n => n.Devices.Any(r => r.State == (departed ? DeviceNoticeState.Departed : DeviceNoticeState.Confirmed)));
        Assert.Equal(run, update.RunId);
        Assert.Equal(departed ? (bool?)null : true, update.Devices.Single().Success);
    });

    [Theory]
    [InlineData("current")]
    [InlineData("expired")]
    [InlineData("superseded")]
    [InlineData("new request")]
    [InlineData("replaced device")]
    public Task ExpiredFollowCanOnlyRecoverFromAFreshExplicitTargetForItsOwnRun(string scenario) => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard", false);
        var mouseWire = new FakeWire("mouse", false) { Name = "Mouse", Kind = 3 };
        await using var vm = Model(log, keyWire, mouseWire, out var monitor, out var keyboard, out var mouse);
        await keyboard.RefreshAsync(default);
        await mouse.RefreshAsync(default);
        var notices = Notices(vm);
        mouse.MarkOffline();
        monitor.Process(keyWire, Event(0xFF, 9, 1));
        _now = FollowPreparation.WaitMilliseconds + FollowCheckSchedule.FinalScanSlackMilliseconds + 1;
        mouse.MarkLinkClosed(observedDeparture: true);
        typeof(MainViewModel).GetMethod("TryFollow", Hidden)!.Invoke(vm, null);
        var expired = Assert.Single(notices, n => n.Devices.Any(r => r.State == DeviceNoticeState.WaitExpired));
        if (scenario == "expired") _now += FollowPreparation.WaitMilliseconds + 1;
        if (scenario == "superseded") vm.FollowEnabled = false;
        if (scenario == "new request") await vm.SwitchAsync(2, SwitchRequestSource.Command);
        if (scenario == "replaced device") mouse.InvalidatePairing();
        mouse.MarkLinkClosed(observedDeparture: true);
        Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State == DeviceNoticeState.Departed);
        mouse.ReportLocalHost(new(3, 1), mouse.HostQueryRevision);
        Assert.Equal(scenario == "current", notices.Any(n => n.RunId == expired.RunId && n.Devices.Any(r => r.State == DeviceNoticeState.Confirmed)));
        Assert.Equal(0, mouseWire.Writes);
    });

    private static ConcurrentQueue<SwitchNotice> ConnectionNotices(MainViewModel vm)
    {
        var notices = new ConcurrentQueue<SwitchNotice>();
        vm.ConnectionNoticeRequested += notices.Enqueue;
        return notices;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FinalTabletFollowAcceptsTheMousesOwnAnnouncementAndDeparture(bool afterWait) => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard", false);
        var mouseWire = new FakeWire("mouse", false) { Name = "Mouse", Kind = 3 };
        await using var vm = Model(log, keyWire, mouseWire, out var monitor, out var keyboard, out var mouse);
        await keyboard.RefreshAsync(default);
        await mouse.RefreshAsync(default);
        mouse.MarkOffline();
        var notices = Notices(vm);
        monitor.Process(keyWire, Event(0xFF, 9, 1));
        keyboard.MarkLinkClosed(observedDeparture: true);
        Assert.True(keyboard.ReportLocalHost(new(3, 0), keyboard.HostQueryRevision));
        monitor.Process(keyWire, Event(0xFF, 9, 1));
        var latestRun = notices.Last().RunId;
        if (afterWait)
        {
            _now = FollowPreparation.WaitMilliseconds + FollowCheckSchedule.FinalScanSlackMilliseconds + 1;
            typeof(MainViewModel).GetMethod("TryFollow", Hidden)!.Invoke(vm, null);
            Assert.Equal(DeviceNoticeState.WaitExpired, Rows(notices, mouse.Id).Last().State);
        }
        monitor.Process(mouseWire, Event(0xFF, 9, 1));
        Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State == DeviceNoticeState.Departed);
        mouse.MarkLinkClosed(observedDeparture: true);
        mouse.MarkLinkClosed(observedDeparture: true);
        var update = Assert.Single(notices, n => n.Devices.Any(r => r.State == DeviceNoticeState.Departed));
        Assert.Equal(latestRun, update.RunId);
        Assert.Null(update.Devices.Single(r => r.Id == mouse.Id).Success);
        Assert.True(mouse.ReportLocalHost(new(3, 0), mouse.HostQueryRevision));
        Assert.Equal(0, mouseWire.Writes);
        Assert.Equal(DeviceNoticeState.Departed, Rows(notices, mouse.Id).Last().State);
    });

    [Theory]
    [InlineData("matching")]
    [InlineData("wrong channel")]
    [InlineData("superseded signal")]
    [InlineData("back to source")]
    [InlineData("previous request")]
    [InlineData("previous link")]
    [InlineData("already offline")]
    [InlineData("transport reset")]
    public Task ReceiverFollowRequiresMatchingOrderedEvidenceFromOneLink(string scenario) => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard");
        var mouseWire = new FakeWire("mouse") { Name = "Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, keyWire, mouseWire);
        await Arrive(monitor, keyWire);
        var mouse = await Arrive(monitor, mouseWire);
        var notices = Notices(vm);
        mouse.MarkOffline();
        if (scenario == "previous request") monitor.Process(mouseWire, Event(1, 9, 1));
        monitor.Process(keyWire, Event(1, 9, 1));
        void LinkDown() => monitor.Process(mouseWire, [0x10, 1, 0x41, 0x10, 0x42, 0x42, 0xB0]);
        if (scenario == "already offline") LinkDown();
        if (scenario != "previous request") monitor.Process(mouseWire, Event(1, 9, scenario == "wrong channel" ? 2 : 1));
        if (scenario == "superseded signal") monitor.Process(mouseWire, Event(1, 9, 2));
        if (scenario == "back to source") monitor.Process(mouseWire, Event(1, 9, 0));
        if (scenario == "previous link")
        {
            mouse.MarkLinkClosed();
            mouse.ApplyConnectionNotice(new(1, 0x10, 0x02, 0xB042));
        }
        Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State == DeviceNoticeState.Departed);
        if (scenario == "transport reset") mouse.MarkLinkClosed();
        else LinkDown();
        Assert.Equal(scenario == "matching", Rows(notices, mouse.Id).Any(r => r.State == DeviceNoticeState.Departed));
        Assert.Equal(0, mouseWire.Writes);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ParkedMouseAnnouncementBelongsToTheRequestActiveWhenItWasReceived(bool beforeRequest) => Sta(async () =>
    {
        using var log = Log();
        var keyWire = new FakeWire("keyboard");
        var mouseWire = new FakeWire("mouse") { Name = "Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, keyWire, mouseWire);
        await Arrive(monitor, keyWire);
        var mouse = await Arrive(monitor, mouseWire);
        // A known feature and a pending host query make the receiver park the mouse report until link-down.
        typeof(HostDevice).GetField("_info", Hidden)!.SetValue(mouse, mouse.Info with { Online = false, CurrentHost = null });
        var notices = Notices(vm);
        if (beforeRequest) monitor.Process(mouseWire, Event(1, 9, 1));
        monitor.Process(keyWire, Event(1, 9, 1));
        if (!beforeRequest) monitor.Process(mouseWire, Event(1, 9, 1));
        monitor.Process(mouseWire, [0x10, 1, 0x41, 0x10, 0x42, 0x42, 0xB0]);
        Assert.Equal(!beforeRequest, Rows(notices, mouse.Id).Any(r => r.State == DeviceNoticeState.Departed));
        Assert.Equal(0, mouseWire.Writes);
    });

    [Fact]
    public Task MouseCanAnnounceAndLeaveWhileItsTransportWriteIsStillInFlight() => Sta(async () =>
    {
        using var log = Log();
        var wire = new FakeWire("mouse") { Name = "Mouse", Kind = 3 };
        await using var vm = Selected(log, out var monitor, true, wire);
        var mouse = await Arrive(monitor, wire);
        var notices = Notices(vm);
        wire.AfterSend = _ =>
        {
            monitor.Process(wire, Event(1, 9, 1));
            monitor.Process(wire, [0x10, 1, 0x41, 0x10, 0x42, 0x42, 0xB0]);
            throw new System.IO.IOException("Link closed before the write returned");
        };
        await vm.SwitchAsync(1, SwitchRequestSource.Command);
        await Until(() => Rows(notices, mouse.Id).Any(r => r.State == DeviceNoticeState.Departed));
        Assert.DoesNotContain(Rows(notices, mouse.Id), r => r.State == DeviceNoticeState.Unconfirmed);
        Assert.Equal(1, wire.Writes);
    });
}
