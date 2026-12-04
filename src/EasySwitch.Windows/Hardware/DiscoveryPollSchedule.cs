using EasySwitch.Core;

namespace EasySwitch.Windows.Hardware;

internal enum DiscoveryResult { Retry, Ready, Absent, Unsupported }

internal sealed class DiscoveryPollSchedule(long started)
{
    private const int NormalIntervalMilliseconds = 3_000;
    private readonly long _started = started;
    private long _next = started;

    public bool IsDue(long now) => now >= _next;

    public void Complete(long now, DiscoveryResult result, bool expected = false)
    {
        var delay = result switch
        {
            DiscoveryResult.Unsupported => 30_000,
            DiscoveryResult.Absent when !expected => 30_000,
            DiscoveryResult.Retry or DiscoveryResult.Absent when now - _started < 15_000 => 100,
            _ => NormalIntervalMilliseconds
        };
        _next = now + delay;
    }
}

// One schedule per keyboard departure, shared by all routes for each selected mouse.
internal sealed class FollowCheckSchedule(long started)
{
    private readonly Dictionary<string, int> _lastCheck = [];
    // The device monitor scans about every 100 ms. Allow its final scan to wake slightly late.
    internal const int FinalScanSlackMilliseconds = 200;

    public int TakeDue(string id, long now)
    {
        var elapsed = now - started;
        if (elapsed < FollowPreparation.CheckIntervalMilliseconds ||
            elapsed > FollowPreparation.WaitMilliseconds + FinalScanSlackMilliseconds) return 0;
        var check = (int)(elapsed / FollowPreparation.CheckIntervalMilliseconds);
        lock (_lastCheck)
        {
            if (check <= _lastCheck.GetValueOrDefault(id)) return 0;
            _lastCheck[id] = check;
            return check;
        }
    }
}
