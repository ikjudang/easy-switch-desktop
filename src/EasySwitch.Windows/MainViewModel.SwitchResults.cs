using EasySwitch.Core;
using EasySwitch.Windows.Hardware;

namespace EasySwitch.Windows;

public sealed partial class MainViewModel
{
    private readonly object _resultGate = new();
    private readonly Dictionary<string, LateMouse> _lateMouseResults = [];
    // A departure can be observed before the monitor records its first local arrival.
    private string? _departedKeyboardId;

    private sealed record LateMouse(CodeRun Run, long At, HostDevice? WrittenDevice, long Link, long WriteStarted);
    private sealed record ObservedResult(CodeRun Run, DeviceResult[] Rows);
    private readonly record struct SwitchAttempt(SwitchOutcome Outcome, long Link, long WriteStarted);

    private bool CurrentResultGeneration(long generation) =>
        generation == Volatile.Read(ref _batchGeneration) && !_powerSuspended && Volatile.Read(ref _stopping) == 0;

    private long AdvanceSwitchGeneration()
    {
        lock (_resultGate)
        {
            var generation = Interlocked.Increment(ref _batchGeneration);
            _lateMouseResults.Clear();
            _departedKeyboardId = null;
            return generation;
        }
    }

    private void TrackKeyboardDeparture(CodeRun run, string keyboard)
    {
        lock (_resultGate)
            if (CurrentResultGeneration(run.Generation))
                _departedKeyboardId = keyboard;
    }

    private bool HasKeyboardDeparture(string id)
    {
        lock (_resultGate) return _departedKeyboardId == id;
    }

    private void PostSwitchOutcome(CodeRun run, HostDevice device, SwitchAttempt attempt)
    {
        if (!CurrentResultGeneration(run.Generation)) return;
        var outcome = attempt.Outcome;
        if (outcome is not (SwitchOutcome.AlreadyCurrent or SwitchOutcome.TargetReported or SwitchOutcome.LocalLinkClosed) &&
            HasAnnouncedMouseDeparture(device, run)) outcome = SwitchOutcome.LocalLinkClosed;
        PostNotice(run, [DeviceResult.FromOutcome(device.Id, device.Name, device.Info.Kind, outcome)], run.Generation);
        if (outcome is SwitchOutcome.Unverified or SwitchOutcome.StillOnSource or SwitchOutcome.Cancelled)
            TrackLateMouse(run, device.Id, device, attempt);
    }

    private void TrackLateMouse(CodeRun run, string id, HostDevice? device = null, SwitchAttempt attempt = default)
    {
        if (!KnowsRole(id, "마우스")) return;
        lock (_resultGate)
        {
            if (!CurrentResultGeneration(run.Generation)) return;
            _lateMouseResults[id] = new(run, FollowClock(), device, attempt.Link, attempt.WriteStarted);
        }
        // An observation can race the coordinator's final result or the end of a preparation wait.
        if (_monitor.Find(id) is { } current) ObserveSwitchResult(current);
    }

    private void ObserveSwitchResult(HostDevice device)
    {
        // An already-offline mouse may have no further change in its discovery state.
        // Settle its preparation wait as soon as the second piece of evidence arrives.
        if (_pendingFollow is { } intent && intent.MouseIds.Contains(device.Id) && HasAnnouncedMouseDeparture(device, intent.Code))
            TryFollow();
        ObservedResult? result;
        long generation;
        lock (_resultGate)
        {
            generation = Volatile.Read(ref _batchGeneration);
            if (!CurrentResultGeneration(generation)) return;
            result = TakeLateMouseResult(device);
        }
        if (result is null) return;
        _log.Write($"채널 {result.Run.Target + 1} 전환 결과 갱신: " +
            string.Join(", ", result.Rows.Where(row => row.State != DeviceNoticeState.Unconfirmed)
                .Select(row => $"{row.Name} {(row.State == DeviceNoticeState.Departed ? "이 PC 링크 이탈 확인" : "현재 채널 응답 확인")}")));
        PostNotice(result.Run, result.Rows, generation);
    }

    private ObservedResult? TakeLateMouseResult(HostDevice device)
    {
        if (!_lateMouseResults.TryGetValue(device.Id, out var pending)) return null;
        if (FollowPreparation.Expired(pending.At, FollowClock()))
        {
            _lateMouseResults.Remove(device.Id);
            return null;
        }
        SwitchOutcome outcome;
        if (device.Info.Kind == "마우스" && device.ObservedChannelSince(Math.Max(pending.Run.StartedAt, pending.WriteStarted)) == pending.Run.Target)
            outcome = SwitchOutcome.TargetReported;
        else if (HasAnnouncedMouseDeparture(device, pending.Run) ||
            (pending.WriteStarted != 0 && ReferenceEquals(pending.WrittenDevice, device) &&
             device.ObservedDepartureSince(pending.WriteStarted, pending.Link, pending.Run.Target)))
            outcome = SwitchOutcome.LocalLinkClosed;
        else return null;
        _lateMouseResults.Remove(device.Id);
        return new(pending.Run, [DeviceResult.FromOutcome(device.Id, device.Name, device.Info.Kind, outcome)]);
    }

    private bool HasAnnouncedMouseDeparture(HostDevice device, CodeRun run) =>
        device.ObservedAnnouncedDepartureSince(run.StartedAt, run.Target) &&
        ReferenceEquals(_monitor.Find(device.Id), device) && KnowsRole(device.Id, "마우스");
}
