using System;

namespace RemoteSwitcher.Core.Update;

/// <summary>When the app may install on its own. Installing closes the app and every open session with it.</summary>
public static class UpdateRules
{
    /// <summary>Whether <paramref name="version"/> is the one whose installation failed earlier.</summary>
    public static bool IsFailedVersion(Version version, string? failedVersion) =>
        UpdateFeed.ParseVersion(failedVersion) is { } failed && failed == UpdateFeed.ThreeFields(version);

    /// <summary>
    /// Whether a failure on screen stays there after a check: until a version other than the failed one is offered.
    /// </summary>
    public static bool KeepsFailure(bool failureShown, Version? offered, string? failedVersion) =>
        failureShown && (offered is null || IsFailedVersion(offered, failedVersion));

    /// <summary>
    /// Whether closing the app starts the installer. A version the user picked is installed even if it failed before.
    /// </summary>
    public static bool InstallsOnClose(bool ready, bool installedCopy, UpdateMode mode, bool chosenByUser,
        bool windowsSessionEnding, Version version, string? failedVersion) =>
        ready && installedCopy && !windowsSessionEnding &&
        (chosenByUser || (mode == UpdateMode.Auto && !IsFailedVersion(version, failedVersion)));

    /// <summary>Whether automatic mode closes the running app now to install.</summary>
    public static bool InstallsNow(bool ready, bool installedCopy, UpdateMode mode, bool nothingToLose,
        Version version, string? failedVersion) =>
        ready && installedCopy && mode == UpdateMode.Auto && nothingToLose && !IsFailedVersion(version, failedVersion);
}
