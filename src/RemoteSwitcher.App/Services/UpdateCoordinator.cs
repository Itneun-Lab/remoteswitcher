using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Update;

namespace RemoteSwitcher.App.Services;

public enum UpdatePhase
{
    Idle,
    Checking,
    Downloading,
    Ready,
    Installing,
    Failed
}

/// <summary>
/// Looks for new releases, downloads them and starts the installation helper. What the user sees belongs to the main
/// window and the settings dialog. Used from the UI thread only.
/// </summary>
public sealed class UpdateCoordinator
{
    private readonly ISettingsRepository _settingsRepository;
    // The window's own settings object, not a second copy read from the file: two copies would overwrite each other
    private readonly Func<AppSettings> _settings;
    private readonly Func<(int rdp, int live)> _openSessions;
    private readonly Func<bool> _nothingToLose;
    private readonly Version _current;
    private readonly bool _isPreRelease;
    private readonly string? _processPath;
    private readonly HttpClient _http;
    private readonly DispatcherTimer _timer = new() { Interval = UpdateSchedule.FirstDelay };
    private readonly CancellationTokenSource _stopping = new();

    private readonly SharedCheck _check = new();
    private bool _checkedThisRun;
    // Background checks that failed in a row. Not saved: a restart may well have fixed the cause
    private int _failedChecks;
    private DateTimeOffset? _lastFailedCheck;
    private bool _autoStartFailed;
    private bool _installOnExit;

    public UpdateCoordinator(ISettingsRepository settingsRepository, Func<AppSettings> settings,
        Func<(int rdp, int live)> openSessions, Func<bool> nothingToLose, Version current,
        string? informationalVersion, string? processPath)
    {
        _settingsRepository = settingsRepository;
        _settings = settings;
        _openSessions = openSessions;
        _nothingToLose = nothingToLose;
        _current = current;
        InformationalVersion = informationalVersion;
        _isPreRelease = UpdateFeed.IsPreRelease(informationalVersion);
        _processPath = processPath;
        _http = UpdateFeed.CreateClient(current);
        _timer.Tick += OnWake;
    }

    public UpdatePhase Phase { get; private set; }
    public UpdateRelease? Release { get; private set; }
    public UpdatePackage? Package { get; private set; }
    /// <summary>
    /// The newer version on offer: the downloaded one or, for a copy that cannot install and therefore downloads
    /// nothing, the released one.
    /// </summary>
    public Version? Offered => Package?.Version ?? (IsInstalledCopy ? null : Release?.Version);
    public UpdateResult? LastResult { get; private set; }
    public string? FailureText { get; private set; }
    public Version Current => _current;
    /// <summary>The running build's version with any pre-release suffix, which <see cref="Current"/> lacks.</summary>
    public string? InformationalVersion { get; }

    /// <summary>The user chose "install when the app closes".</summary>
    public bool InstallOnExit
    {
        get => _installOnExit;
        set
        {
            _installOnExit = value;
            Changed?.Invoke();
        }
    }

    public string? SessionWarning
    {
        get
        {
            var (rdp, live) = _openSessions();
            return UpdateText.SessionWarning(rdp, live);
        }
    }

    private bool IsInstalledCopy => UpdatePaths.IsInstalledCopy(_processPath);

    public event Action? Changed;

    /// <summary>0 to 1 while a package is being fetched.</summary>
    public event Action<double>? DownloadProgress;

    /// <summary>Automatic mode found a moment to install: the window runs the same steps as "update now".</summary>
    public event Action? AutoInstallRequested;

    public void Start() => _timer.Start();

    public void Stop()
    {
        _timer.Stop();
        _stopping.Cancel();
    }

    /// <summary>Checks regardless of the schedule and says how it went.</summary>
    public async Task<string> CheckNowAsync(IProgress<double> progress)
    {
        DownloadProgress += progress.Report;
        try
        {
            return await CheckAsync();
        }
        finally
        {
            DownloadProgress -= progress.Report;
        }
    }

    /// <summary>Reads how the last installation went. True when this run is the version it installed.</summary>
    public async Task<bool> ReportStartupResultAsync(Version running)
    {
        // On every start, not only after a reported success: a helper that was killed, or a version installed by
        // hand, leaves no result behind, and the installer (about 100 MB) would otherwise stay until the next update
        UpdateFeed.CleanUp(UpdatePaths.Folder, running, _isPreRelease);

        LastResult = UpdateHelper.TakeResult();
        if (LastResult is not { } result) return false;

        bool succeeded = UpdateHelper.IsSuccess(result, running, _isPreRelease);
        if (succeeded) _settings().FailedUpdateVersion = null;
        else
        {
            string target = UpdateText.Number(result.Target);
            App.LogNote($"업데이트 설치 실패: {target}, 코드 {result.Code}");
            _settings().FailedUpdateVersion = target;
            FailureText = UpdateText.FailureCause(result.Code, UpdatePaths.InstallLogPath, UpdatePaths.HelperLogPath);
            SetPhase(UpdatePhase.Failed);
        }

        await SaveSettingsAsync();
        return succeeded;
    }

    /// <summary>
    /// Starts the helper for the downloaded package. Null without an error means there is nothing to wait for: a
    /// development build was sent to the releases page instead, or a helper is already running.
    /// </summary>
    public UpdateLaunch? StartInstall(bool relaunch, bool automatic, out string? error)
    {
        error = null;
        if (Phase == UpdatePhase.Installing || Offered is null) return null;

        if (!IsInstalledCopy)
        {
            error = OpenReleasesPage();
            return null;
        }

        if (Package is not { } package) return null;
        var launch = UpdateHelper.TryStart(package, Environment.ProcessId, _processPath!, relaunch, automatic, out error);
        if (launch is not null) SetPhase(UpdatePhase.Installing);
        return launch;
    }

    /// <summary>The helper could not be started or ended at once: the app stays and offers the update again.</summary>
    public void InstallStartFailed(bool automatic)
    {
        // Trying again every ten minutes would only repeat the same failure
        if (automatic) _autoStartFailed = true;
        if (Phase == UpdatePhase.Installing) SetPhase(UpdatePhase.Ready);
    }

    /// <summary>
    /// The helper was started but the window did not close: ends it, so that it neither installs at some later close
    /// nor reports a failure, and offers the update again.
    /// </summary>
    public void InstallAbandoned(UpdateLaunch launch, bool automatic)
    {
        if (Phase != UpdatePhase.Installing) return;

        App.LogNote("업데이트를 위해 앱을 닫지 못해 설치 도우미를 끝냈습니다.");
        UpdateHelper.Abandon(launch);
        InstallStartFailed(automatic);
    }

    /// <summary>The main window is closing for good: install now if that is what was chosen.</summary>
    public void OnAppClosing(bool windowsSessionEnding)
    {
        var settings = _settings();
        if (Package is not { } package ||
            !UpdateRules.InstallsOnClose(Phase == UpdatePhase.Ready, IsInstalledCopy, settings.UpdateMode, InstallOnExit,
                windowsSessionEnding, package.Version, settings.FailedUpdateVersion))
            return;

        var launch = StartInstall(relaunch: false, automatic: false, out var error);
        if (launch is not null) App.WaitForHelperOnExit(launch);
        if (error is not null) App.LogNote($"업데이트 시작 실패: {error}");
    }

    public void DismissFailure()
    {
        if (Phase != UpdatePhase.Failed) return;
        FailureText = null;
        SetPhase(Offered is null ? UpdatePhase.Idle : UpdatePhase.Ready);
    }

    private async void OnWake(object? sender, EventArgs e)
    {
        _timer.Interval = UpdateSchedule.WakeInterval;

        var settings = _settings();
        if (UpdateSchedule.IsDue(settings.UpdateMode, settings.LastUpdateCheck, DateTimeOffset.Now, _checkedThisRun,
                _failedChecks, _lastFailedCheck))
            await CheckAsync(background: true);

        RequestAutoInstall();
    }

    private void RequestAutoInstall()
    {
        var settings = _settings();
        if (!_autoStartFailed && !_stopping.IsCancellationRequested && Package is { } package &&
            UpdateRules.InstallsNow(Phase == UpdatePhase.Ready, IsInstalledCopy, settings.UpdateMode, _nothingToLose(),
                package.Version, settings.FailedUpdateVersion))
        {
            AutoInstallRequested?.Invoke();
        }
    }

    // One check at a time: "check now" joins one the timer already started, and the other way round
    private Task<string> CheckAsync(bool background = false) => _check.Run(background, RunCheckAsync);

    private async Task<string> RunCheckAsync()
    {
        if (Phase == UpdatePhase.Installing && Package is { } installing) return UpdateText.Downloaded(installing.Version);

        // A version already offered, or a failure on screen, stays there while the feed is asked again
        bool quiet = Phase is UpdatePhase.Ready or UpdatePhase.Failed;
        try
        {
            if (!quiet) SetPhase(UpdatePhase.Checking);
            var release = await UpdateFeed.FindAsync(_http, _current, _stopping.Token, _isPreRelease);

            UpdatePackage? package = null;
            // Only the installed copy can install: any other is told of the version and downloads nothing
            if (release is not null && IsInstalledCopy)
            {
                if (!quiet) SetPhase(UpdatePhase.Downloading);
                // Created on the UI thread, so the reports from the download come back to it
                var progress = new Progress<double>(value => DownloadProgress?.Invoke(value));
                package = await UpdateFeed.DownloadAsync(_http, release, UpdatePaths.Folder, progress, _stopping.Token);
            }

            Accept(release, package);
            await MarkCheckedAsync();
            if (package is not null) return UpdateText.Downloaded(package.Version);
            return release is null ? UpdateText.UpToDate : UpdateText.Available(release.Version);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return string.Empty; // the app is closing
        }
        catch (Exception ex) // a check in the background must never get in the user's way: log only
        {
            App.LogNote($"업데이트 확인 실패: {ex.Message}");
            if (Phase is UpdatePhase.Checking or UpdatePhase.Downloading) SetPhase(UpdatePhase.Idle);
            // A release with bad contents stays bad: do not fetch it again every ten minutes
            if (ex is InvalidDataException) await MarkCheckedAsync();
            // Anything else may pass, so it is tried again, less and less often. What the user asked for does not count
            else if (_check.IsBackground)
            {
                _failedChecks++;
                _lastFailedCheck = DateTimeOffset.Now;
            }
            return UpdateText.CheckFailed(ex.Message);
        }
    }

    private void Accept(UpdateRelease? release, UpdatePackage? package)
    {
        if (Phase == UpdatePhase.Installing) return;

        Release = release;
        Package = package;
        // Only past the check above: a running helper reads the package it was given
        if (package is not null) UpdateFeed.RemoveOtherInstallers(UpdatePaths.Folder, package.MsiPath);

        // The failure stays on screen until the user answers it, unless a version newer than the failed one arrived
        bool keepFailure = UpdateRules.KeepsFailure(Phase == UpdatePhase.Failed, Offered,
            _settings().FailedUpdateVersion);
        SetPhase(keepFailure ? UpdatePhase.Failed : Offered is null ? UpdatePhase.Idle : UpdatePhase.Ready);
    }

    private Task MarkCheckedAsync()
    {
        _checkedThisRun = true;
        _failedChecks = 0;
        _lastFailedCheck = null;
        _settings().LastUpdateCheck = DateTimeOffset.Now;
        return SaveSettingsAsync();
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _settingsRepository.SaveSettingsAsync(_settings());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.LogNote($"업데이트 설정 저장 실패: {ex.Message}");
        }
    }

    private void SetPhase(UpdatePhase phase)
    {
        Phase = phase;
        Changed?.Invoke();
    }

    // The error message, or null when the browser was started
    private static string? OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(UpdateFeed.ReleasesPage.AbsoluteUri) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ex.Message;
        }
    }
}
