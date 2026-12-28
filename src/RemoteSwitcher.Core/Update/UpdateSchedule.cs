using System;

namespace RemoteSwitcher.Core.Update;

/// <summary>When the app looks for a new release on its own.</summary>
public static class UpdateSchedule
{
    /// <summary>The first look after the app starts.</summary>
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    /// <summary>How often the app wakes to ask whether a check is due.</summary>
    public static readonly TimeSpan WakeInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// How long to wait after checks that failed, by how many failed in a row. Without it a check that cannot
    /// succeed (no network, full disk) downloads the installer from the start every time the app wakes.
    /// </summary>
    public static TimeSpan RetryDelay(int failures) => failures switch
    {
        <= 0 => TimeSpan.Zero,
        1 => TimeSpan.FromHours(1),
        2 => TimeSpan.FromHours(3),
        3 => TimeSpan.FromHours(6),
        4 => TimeSpan.FromHours(12),
        _ => CheckInterval
    };

    /// <summary>
    /// Whether the app checks by itself now. A check the user asks for does not come through here.
    /// </summary>
    public static bool IsDue(UpdateMode mode, DateTimeOffset? lastCheck, DateTimeOffset now, bool checkedThisRun,
        int failures = 0, DateTimeOffset? lastFailure = null)
    {
        if (mode == UpdateMode.Off) return false;
        // After a failure only the wait for the next try counts: the last check that worked says nothing about it
        if (failures > 0 && lastFailure is { } failed) return Elapsed(failed, now, RetryDelay(failures));
        if (!checkedThisRun || lastCheck is not { } last) return true;
        return Elapsed(last, now, CheckInterval);
    }

    // A clock set back would otherwise put the next check off for as long as it was moved
    private static bool Elapsed(DateTimeOffset since, DateTimeOffset now, TimeSpan wait) =>
        now < since || now - since >= wait;
}
