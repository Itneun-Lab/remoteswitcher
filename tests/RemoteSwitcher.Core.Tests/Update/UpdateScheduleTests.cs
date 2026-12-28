using System;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public class UpdateScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsDue_WhenOff_IsFalse(bool checkedThisRun)
    {
        Assert.False(UpdateSchedule.IsDue(UpdateMode.Off, null, Now, checkedThisRun));
    }

    [Theory]
    [InlineData(UpdateMode.Notify)]
    [InlineData(UpdateMode.Auto)]
    public void IsDue_FirstCheckOfThisRun_IsTrue(UpdateMode mode)
    {
        Assert.True(UpdateSchedule.IsDue(mode, Now.AddMinutes(-1), Now, checkedThisRun: false));
    }

    [Fact]
    public void IsDue_NeverChecked_IsTrue()
    {
        Assert.True(UpdateSchedule.IsDue(UpdateMode.Notify, null, Now, checkedThisRun: true));
    }

    [Theory]
    [InlineData(23, false)]
    [InlineData(24, true)]
    [InlineData(25, true)]
    public void IsDue_HoursSinceTheLastCheck_DueFromOneDay(int hours, bool due)
    {
        Assert.Equal(due, UpdateSchedule.IsDue(UpdateMode.Notify, Now.AddHours(-hours), Now, checkedThisRun: true));
    }

    [Fact]
    public void IsDue_ClockWentBack_IsTrue()
    {
        Assert.True(UpdateSchedule.IsDue(UpdateMode.Notify, Now.AddMinutes(5), Now, checkedThisRun: true));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 6)]
    [InlineData(4, 12)]
    [InlineData(5, 24)]
    [InlineData(100, 24)]
    public void RetryDelay_GrowsUpToOneDay(int failures, int hours)
    {
        Assert.Equal(TimeSpan.FromHours(hours), UpdateSchedule.RetryDelay(failures));
    }

    [Theory]
    [InlineData(1, 10, false)]
    [InlineData(1, 59, false)]
    [InlineData(1, 60, true)]
    [InlineData(2, 179, false)]
    [InlineData(2, 180, true)]
    public void IsDue_AfterFailures_WaitsLongerEachTime(int failures, int minutesAgo, bool due)
    {
        Assert.Equal(due, UpdateSchedule.IsDue(UpdateMode.Auto, null, Now, checkedThisRun: false,
            failures, Now.AddMinutes(-minutesAgo)));
    }

    [Fact]
    public void IsDue_AfterAFailure_AnOldSuccessfulCheckDoesNotHurryIt()
    {
        Assert.False(UpdateSchedule.IsDue(UpdateMode.Auto, Now.AddDays(-3), Now, checkedThisRun: true,
            1, Now.AddMinutes(-10)));
    }

    [Fact]
    public void IsDue_AfterAFailure_ClockWentBack_IsTrue()
    {
        Assert.True(UpdateSchedule.IsDue(UpdateMode.Auto, null, Now, checkedThisRun: false, 3, Now.AddMinutes(5)));
    }

    [Fact]
    public void IsDue_AfterAFailure_WhenOff_IsStillFalse()
    {
        Assert.False(UpdateSchedule.IsDue(UpdateMode.Off, null, Now, checkedThisRun: false, 1, Now.AddDays(-2)));
    }

    [Fact]
    public void Intervals_AreTheDesignedOnes()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), UpdateSchedule.FirstDelay);
        Assert.Equal(TimeSpan.FromMinutes(10), UpdateSchedule.WakeInterval);
        Assert.Equal(TimeSpan.FromHours(24), UpdateSchedule.CheckInterval);
    }
}
