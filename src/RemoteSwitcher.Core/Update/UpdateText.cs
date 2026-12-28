using System;

namespace RemoteSwitcher.Core.Update;

/// <summary>What the app says about updates.</summary>
public static class UpdateText
{
    public const string TitleFailed = "업데이트 실패";
    public const string UpToDate = "최신 버전입니다";

    /// <summary>x.y.z, the part of a version Windows Installer compares.</summary>
    public static string Number(Version version) => UpdateFeed.Format(version);

    public static string TitleReady(Version next) => $"새 버전 {Number(next)}";

    public static string TitleUpdated(Version version) => $"{Number(version)}로 업데이트했습니다";

    public static string ReadyMessage(Version next, Version current, string? currentInformational = null) =>
        $"RemoteSwitcher {Number(next)}을 설치할 수 있습니다 (현재 {Running(current, currentInformational)})";

    /// <summary>
    /// The running build's version as shown to the user. A release candidate and its release share their numbers:
    /// only the suffix tells them apart, so it is kept (build metadata after '+' is not).
    /// </summary>
    public static string Running(Version current, string? informational) =>
        UpdateFeed.IsPreRelease(informational) ? informational!.Split('+')[0] : Number(current);

    /// <summary>The warning about open connections, or null when there are none.</summary>
    public static string? SessionWarning(int rdp, int live) =>
        rdp + live == 0
            ? null
            : $"⚠ 열린 원격 연결 {rdp + live}개(RDP {rdp}, 라이브 {live})가 끊깁니다. 앱이 다시 켜지면 직접 연결해 주세요. " +
              "('시작 시 자동 연결' 호스트는 평소처럼 자동 연결됩니다.)";

    /// <summary>Why the installation failed, from the code the helper or the installer left behind.</summary>
    public static string FailureCause(int code, string installLogPath, string helperLogPath)
    {
        string log = $"설치 기록: {FailureLog(code, installLogPath, helperLogPath)}";
        return code switch
        {
            // Read in an app the user started by hand, maybe while the installer is still replacing its files
            -4 => $"설치가 시간 안에 끝나지 않음\nWindows Installer가 아직 실행 중일 수 있음: 앱을 닫고 잠시 뒤 다시 켜 주세요\n{log}",
            -3 => $"앱이 닫히지 않음\n{log}",
            -2 => $"받은 파일이 손상됨\n{log}",
            1618 => "다른 설치가 진행 중",
            3010 => "다시 시작 필요",
            _ => log
        };
    }

    /// <summary>
    /// The log that tells about this code. With -1, -2 and -3 the helper gave up before the installer wrote one; any
    /// other code, -4 included, comes after the installer ran.
    /// </summary>
    public static string FailureLog(int code, string installLogPath, string helperLogPath) =>
        code is -1 or -2 or -3 ? helperLogPath : installLogPath;

    public static string Downloaded(Version version) =>
        $"{Number(version)}을 받았습니다. 제목 표시줄에서 설치할 수 있습니다";

    /// <summary>A newer version that this copy does not download, because it cannot install it.</summary>
    public static string Available(Version version) =>
        $"새 버전 {Number(version)}이 있습니다. 제목 표시줄에서 내려받는 곳을 열 수 있습니다";

    public static string CheckFailed(string cause) => $"확인하지 못했습니다: {cause}";
}
