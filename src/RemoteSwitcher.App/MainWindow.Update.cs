using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RemoteSwitcher.App.Services;
using RemoteSwitcher.App.Views;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Update;

namespace RemoteSwitcher.App;

/// <summary>The update button on the title bar, its popup, and the steps of installing.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _updatedNoticeTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private UpdateProgressWindow? _updateProgress;
    private bool _isStartingUpdate;
    private bool _isHandingOver; // the helper has this window: it takes no input and is about to close
    private bool _closingForUpdate;
    private bool _isClosed;

    private UpdateCoordinator CreateUpdateCoordinator()
    {
        var assembly = typeof(App).Assembly;
        var coordinator = new UpdateCoordinator(
            _settingsRepository,
            () => _settings,
            CountOpenSessions,
            NothingToLose,
            assembly.GetName().Version!,
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            Environment.ProcessPath);
        coordinator.Changed += RefreshUpdateUi;
        coordinator.AutoInstallRequested += OnAutoInstallRequested;

        _updatedNoticeTimer.Tick += (_, _) =>
        {
            _updatedNoticeTimer.Stop();
            RefreshUpdateUi();
        };
        return coordinator;
    }

    private async Task StartUpdatesAsync()
    {
        if (await _updates.ReportStartupResultAsync(_updates.Current))
        {
            // Started by the installation helper, so without this the window would open behind the others. Not after
            // an installation nobody asked for: the user is working elsewhere
            if (!App.StartedByAutomaticUpdate)
            {
                Topmost = true;
                Topmost = false;
                Activate();
            }
            _updatedNoticeTimer.Start();
            RefreshUpdateUi();
        }

        if (!_isClosed) _updates.Start();
    }

    private void StopUpdates()
    {
        _isClosed = true;
        _updates.Stop();
        _updatedNoticeTimer.Stop();
        CloseUpdateProgress();
    }

    // No tab, no dialog, and the user is looking at something else
    private bool NothingToLose() => _sessionManager.ActiveSessions.Count == 0 && OwnedWindows.Count == 0 && !IsActive;

    private (int rdp, int live) CountOpenSessions()
    {
        int live = _sessionManager.ActiveSessions.Count(s => s.Mode == ConnectionMode.Live);
        return (_sessionManager.ActiveSessions.Count - live, live);
    }

    private void RefreshUpdateUi()
    {
        string? text = null;
        string brush = "AccentBrush";
        if (_updatedNoticeTimer.IsEnabled && _updates.LastResult is { } result)
        {
            text = UpdateText.TitleUpdated(result.Target);
            brush = "StatusSuccessBrush";
        }
        else if (_updates.Phase == UpdatePhase.Ready && _updates.Offered is { } offered)
        {
            text = UpdateText.TitleReady(offered);
        }
        else if (_updates.Phase == UpdatePhase.Failed)
        {
            text = UpdateText.TitleFailed;
            brush = "StatusWarningBrush";
        }

        BtnTitlebarUpdate.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        TxtTitlebarUpdate.Text = text;
        TxtTitlebarUpdate.SetResourceReference(TextBlock.ForegroundProperty, brush);

        RefreshUpdatePopup();
    }

    private void RefreshUpdatePopup()
    {
        bool failed = _updates.Phase == UpdatePhase.Failed;
        var ready = _updates.Phase == UpdatePhase.Ready ? _updates.Offered : null;
        if (!failed && ready is null)
        {
            UpdatePopup.IsOpen = false;
            return;
        }

        TxtUpdateMessage.Text = ready is null
            ? UpdateText.TitleFailed
            : UpdateText.ReadyMessage(ready, _updates.Current, _updates.InformationalVersion);

        SetOptionalText(TxtUpdateDetail, failed ? _updates.FailureText : null);
        // "Update now" and "try again" both close the app without asking, so either popup says what that cuts off
        SetOptionalText(TxtUpdateWarning, _updates.SessionWarning);

        PanelUpdateReady.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        PanelUpdateFailed.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        BtnUpdateOnExit.Content = _updates.InstallOnExit ? "닫을 때 설치 예정" : "앱을 닫을 때 설치";
        BtnUpdateOnExit.IsEnabled = !_updates.InstallOnExit;
    }

    private static void SetOptionalText(TextBlock block, string? text)
    {
        block.Text = text;
        block.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnTitlebarUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updatedNoticeTimer.IsEnabled) return;

        RefreshUpdatePopup();
        UpdatePopup.IsOpen = _updates.Phase is UpdatePhase.Ready or UpdatePhase.Failed;
    }

    private async void BtnUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        UpdatePopup.IsOpen = false;
        await InstallUpdateAsync(automatic: false);
    }

    private void BtnUpdateOnExit_Click(object sender, RoutedEventArgs e) => _updates.InstallOnExit = true;

    private void BtnUpdateLater_Click(object sender, RoutedEventArgs e) => UpdatePopup.IsOpen = false;

    private async void BtnUpdateRetry_Click(object sender, RoutedEventArgs e)
    {
        UpdatePopup.IsOpen = false;
        await InstallUpdateAsync(automatic: false);
    }

    private void BtnUpdateLog_Click(object sender, RoutedEventArgs e)
    {
        UpdatePopup.IsOpen = false;

        // The log that tells about this failure; the helper's own when the installer left none
        string log = _updates.LastResult is { } result
            ? UpdateText.FailureLog(result.Code, UpdatePaths.InstallLogPath, UpdatePaths.HelperLogPath)
            : UpdatePaths.InstallLogPath;
        if (!File.Exists(log)) log = UpdatePaths.HelperLogPath;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{log}\"") { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            App.LogNote($"업데이트 기록을 열지 못했습니다: {ex.Message}");
        }
    }

    private void BtnUpdateDismiss_Click(object sender, RoutedEventArgs e)
    {
        UpdatePopup.IsOpen = false;
        _updates.DismissFailure();
    }

    private async void OnAutoInstallRequested() => await InstallUpdateAsync(automatic: true);

    /// <summary>Starts the installation helper and closes the app, so the installer can replace its files.</summary>
    private async Task InstallUpdateAsync(bool automatic)
    {
        // Never start an installation while Windows is logging off or shutting down
        if (_isStartingUpdate || (automatic && _isWindowsSessionEnding)) return;
        _isStartingUpdate = true;
        UpdateLaunch? launch = null;
        try
        {
            var progress = ShowUpdateProgress();

            // "Try again" after a restart: the package of the failed installation has to be found and verified first
            if (_updates.Offered is null)
            {
                // The download can take minutes, and the window stays usable meanwhile
                var warned = _sessionManager.ActiveSessions.ToList();
                string message = await _updates.CheckNowAsync(new Progress<double>(progress.Report));
                if (_isClosed) return;
                if (_updates.Offered is null)
                {
                    CloseUpdateProgress();
                    CustomMessageBox.Show(this, message, "업데이트");
                    return;
                }

                // A connection opened during the download was not warned about: back to the popup, which counts it
                if (_sessionManager.ActiveSessions.Except(warned).Any())
                {
                    CloseUpdateProgress();
                    _updates.DismissFailure();
                    UpdatePopup.IsOpen = true;
                    return;
                }
            }

            _updates.DismissFailure();
            progress.Preparing();

            // The window may have come into use since the coordinator asked for this
            if (automatic && !NothingToLose()) return;

            // From here the app closes without asking, so nothing may be opened until it is known whether it does
            SetHandingOver(true);
            launch = _updates.StartInstall(relaunch: true, automatic, out var error);
            if (launch is null)
            {
                SetHandingOver(false);
                CloseUpdateProgress();
                if (error is not null) ReportInstallStartFailure(automatic, error);
                return;
            }

            var helper = launch;
            var wait = await Task.Run(() => helper.WaitReady(TimeSpan.FromSeconds(15)));
            if (_isClosed) return; // Windows is shutting down: that close cannot be held back

            // Before the main window: any window left open keeps the process alive and the helper gives up
            CloseUpdateProgress();

            if (wait == HelperWait.HelperExited)
            {
                SetHandingOver(false);
                ReportInstallStartFailure(automatic,
                    $"설치 도우미가 바로 종료되었습니다. 다른 설치가 진행 중일 수 있습니다.\n기록: {UpdatePaths.HelperLogPath}");
                return;
            }

            _closingForUpdate = true;
            Close();
        }
        finally
        {
            CloseUpdateProgress();
            // Whatever went wrong, a window that stays must be usable and ask before closing again
            if (!_isClosed)
            {
                _closingForUpdate = false;
                SetHandingOver(false);
                // A helper still waiting for this window to close has to go, and the update be offered again
                if (launch is not null) _updates.InstallAbandoned(launch, automatic);
            }
            launch?.Dispose();
            _isStartingUpdate = false;
        }
    }

    // IsEnabled reaches the RDP control too: its WindowsFormsHost disables the control's window along with itself
    private void SetHandingOver(bool value)
    {
        _isHandingOver = value;
        IsEnabled = !value;
    }

    private void ReportInstallStartFailure(bool automatic, string reason)
    {
        _updates.InstallStartFailed(automatic);
        App.LogNote($"업데이트 시작 실패: {reason}");

        // Nobody asked for an automatic installation: no dialog, the title bar button still offers the update
        if (automatic) return;

        CustomMessageBox.Show(this, $"업데이트를 시작하지 못했습니다.\n\n{reason}", UpdateText.TitleFailed,
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private UpdateProgressWindow ShowUpdateProgress()
    {
        _updateProgress ??= new UpdateProgressWindow();
        _updateProgress.Show();
        return _updateProgress;
    }

    private void CloseUpdateProgress()
    {
        _updateProgress?.Close();
        _updateProgress = null;
    }
}
