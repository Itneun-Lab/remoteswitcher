using System;
using RemoteSwitcher.Core.Update;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Update;

public class UpdateTextTests
{
    [Fact]
    public void Number_AssemblyVersion_ShowsThreeFields()
    {
        Assert.Equal("1.4.0", UpdateText.Number(new Version(1, 4, 0, 0)));
        Assert.Equal("1.4.0", UpdateText.Number(new Version(1, 4)));
    }

    [Fact]
    public void ReadyMessage_NamesBothVersions()
    {
        Assert.Equal("RemoteSwitcher 1.5.0을 설치할 수 있습니다 (현재 1.4.0)",
            UpdateText.ReadyMessage(new Version(1, 5, 0), new Version(1, 4, 0, 0)));
    }

    [Theory]
    [InlineData("1.5.0-rc.1+0a1b2c3", "1.5.0-rc.1")] // else: "1.5.0을 설치할 수 있습니다 (현재 1.5.0)"
    [InlineData("1.5.0-rc.1", "1.5.0-rc.1")]
    [InlineData("1.5.0+build-7", "1.5.0")]           // a dash in the build metadata is not a pre-release
    [InlineData(null, "1.5.0")]
    public void ReadyMessage_NamesThePreReleaseThatIsRunning(string? informational, string shown)
    {
        Assert.Equal($"RemoteSwitcher 1.5.0을 설치할 수 있습니다 (현재 {shown})",
            UpdateText.ReadyMessage(new Version(1, 5, 0), new Version(1, 5, 0, 0), informational));
    }

    [Theory]
    [InlineData("1.5.0-rc.1+0a1b2c3", "1.5.0-rc.1")] // shown in the settings window too
    [InlineData("1.5.0+0a1b2c3", "1.5.0")]
    [InlineData(null, "1.5.0")]
    public void Running_KeepsOnlyThePreReleaseSuffix(string? informational, string shown)
    {
        Assert.Equal(shown, UpdateText.Running(new Version(1, 5, 0, 0), informational));
    }

    [Fact]
    public void SessionWarning_NoSessions_IsNull()
    {
        Assert.Null(UpdateText.SessionWarning(0, 0));
    }

    [Fact]
    public void SessionWarning_OpenSessions_CountsRdpAndLive()
    {
        Assert.Equal(
            "⚠ 열린 원격 연결 3개(RDP 2, 라이브 1)가 끊깁니다. 앱이 다시 켜지면 직접 연결해 주세요. ('시작 시 자동 연결' 호스트는 평소처럼 자동 연결됩니다.)",
            UpdateText.SessionWarning(2, 1));
    }

    private const string InstallLog = @"C:\updates\install.log";
    private const string HelperLog = @"C:\updates\update.log";

    [Theory]
    [InlineData(-2, "받은 파일이 손상됨\n설치 기록: " + HelperLog)]
    [InlineData(-3, "앱이 닫히지 않음\n설치 기록: " + HelperLog)]
    [InlineData(-4, "설치가 시간 안에 끝나지 않음\nWindows Installer가 아직 실행 중일 수 있음: 앱을 닫고 잠시 뒤 다시 켜 주세요\n설치 기록: " + InstallLog)]
    [InlineData(1618, "다른 설치가 진행 중")]
    [InlineData(3010, "다시 시작 필요")]
    public void FailureCause_KnownCode_NamesTheCause(int code, string expected)
    {
        Assert.Equal(expected, UpdateText.FailureCause(code, InstallLog, HelperLog));
    }

    [Theory]
    [InlineData(-1, HelperLog)]
    [InlineData(0, InstallLog)]
    [InlineData(1603, InstallLog)]
    [InlineData(-1073741819, InstallLog)] // the installer itself crashed: it ran, so its log is the one
    public void FailureCause_OtherCode_PointsToTheLogThatTellsAboutIt(int code, string log)
    {
        Assert.Equal($"설치 기록: {log}", UpdateText.FailureCause(code, InstallLog, HelperLog));
        Assert.Equal(log, UpdateText.FailureLog(code, InstallLog, HelperLog));
    }

    [Fact]
    public void TitleAndCheckTexts_UseThreeFieldVersions()
    {
        var next = new Version(1, 5, 0, 0);

        Assert.Equal("새 버전 1.5.0", UpdateText.TitleReady(next));
        Assert.Equal("1.5.0로 업데이트했습니다", UpdateText.TitleUpdated(next));
        Assert.Equal("1.5.0을 받았습니다. 제목 표시줄에서 설치할 수 있습니다", UpdateText.Downloaded(next));
        Assert.Equal("새 버전 1.5.0이 있습니다. 제목 표시줄에서 내려받는 곳을 열 수 있습니다", UpdateText.Available(next));
        Assert.Equal("확인하지 못했습니다: 시간 초과", UpdateText.CheckFailed("시간 초과"));
    }
}
