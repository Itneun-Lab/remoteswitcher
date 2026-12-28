using System;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public class UpdateRulesTests
{
    private static readonly Version Next = new(1, 5, 0);

    [Theory]
    [InlineData("1.5.0", true)]
    [InlineData("v1.5.0", true)]
    [InlineData("1.4.9", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsFailedVersion_ComparesTheThreeNumbers(string? failed, bool expected)
    {
        Assert.Equal(expected, UpdateRules.IsFailedVersion(new Version(1, 5, 0, 0), failed));
    }

    [Theory]
    // mode, chosen by the user, expected
    [InlineData(UpdateMode.Notify, false, false)]
    [InlineData(UpdateMode.Notify, true, true)]
    [InlineData(UpdateMode.Auto, false, true)]
    [InlineData(UpdateMode.Off, false, false)]
    [InlineData(UpdateMode.Off, true, true)]
    public void InstallsOnClose_ReadyInstalledCopy_FollowsModeAndChoice(UpdateMode mode, bool chosen, bool expected)
    {
        Assert.Equal(expected, UpdateRules.InstallsOnClose(ready: true, installedCopy: true, mode, chosen,
            windowsSessionEnding: false, Next, failedVersion: null));
    }

    [Theory]
    [InlineData(false, true, false)] // not ready (for example already installing)
    [InlineData(true, false, false)] // development build
    [InlineData(true, true, true)]   // Windows is logging off or shutting down
    public void InstallsOnClose_WhenItMustNot_IsFalseEvenIfChosen(bool ready, bool installedCopy, bool sessionEnding)
    {
        Assert.False(UpdateRules.InstallsOnClose(ready, installedCopy, UpdateMode.Auto, chosenByUser: true,
            sessionEnding, Next, failedVersion: null));
    }

    [Fact]
    public void InstallsOnClose_AutoWithFailedVersion_IsFalseUnlessChosen()
    {
        Assert.False(UpdateRules.InstallsOnClose(true, true, UpdateMode.Auto, false, false, Next, "1.5.0"));
        Assert.True(UpdateRules.InstallsOnClose(true, true, UpdateMode.Auto, true, false, Next, "1.5.0"));
    }

    [Fact]
    public void InstallsNow_AutoReadyInstalledWithNothingToLose_IsTrue()
    {
        Assert.True(UpdateRules.InstallsNow(true, true, UpdateMode.Auto, nothingToLose: true, Next, failedVersion: null));
    }

    [Theory]
    [InlineData(false, true, UpdateMode.Auto, true, null)]
    [InlineData(true, false, UpdateMode.Auto, true, null)]
    [InlineData(true, true, UpdateMode.Notify, true, null)]
    [InlineData(true, true, UpdateMode.Off, true, null)]
    [InlineData(true, true, UpdateMode.Auto, false, null)]
    [InlineData(true, true, UpdateMode.Auto, true, "1.5.0")]
    public void InstallsNow_WhenAnyConditionIsMissing_IsFalse(
        bool ready, bool installedCopy, UpdateMode mode, bool nothingToLose, string? failed)
    {
        Assert.False(UpdateRules.InstallsNow(ready, installedCopy, mode, nothingToLose, Next, failed));
    }

    [Theory]
    // failure on screen, offered version, expected
    [InlineData(true, "1.5.0", true)]   // the version that failed is offered again
    [InlineData(true, null, true)]      // nothing offered: the failure is still unanswered
    [InlineData(true, "1.6.0", false)]  // a newer version replaces the failure
    [InlineData(false, "1.5.0", false)]
    [InlineData(false, null, false)]
    public void KeepsFailure_UntilANewerVersionArrives(bool failureShown, string? offered, bool expected)
    {
        var version = offered is null ? null : new Version(offered);

        Assert.Equal(expected, UpdateRules.KeepsFailure(failureShown, version, "1.5.0"));
    }
}
