using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Microsoft.Win32;
using RemoteSwitcher.App.Services;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Services;
using RemoteSwitcher.Core.Update;

namespace RemoteSwitcher.App.Views;

public partial class SettingsDialog : Window
{
    private readonly AppSettings _originalSettings;
    private readonly IHostProfileRepository _repository;
    private ISecurityService _securityService;
    private readonly IExportImportService _exportImportService;
    private readonly UpdateCoordinator? _updates;
    private bool _exportChecking;
    private bool _closed;

    public AppSettings ResultSettings { get; private set; }
    public bool HostDataChanged { get; private set; } = false;

    public SettingsDialog(
        AppSettings settings,
        IHostProfileRepository? repository = null,
        ISecurityService? securityService = null,
        IExportImportService? exportImportService = null,
        UpdateCoordinator? updates = null)
    {
        InitializeComponent();
        Closed += (_, _) => _closed = true;

        _originalSettings = settings;
        _repository = repository ?? new HostProfileRepository();
        _securityService = securityService ?? new DpapiSecurityService();
        _exportImportService = exportImportService ?? new ExportImportService(_repository);
        _updates = updates;

        ResultSettings = new AppSettings
        {
            IsSidebarOpenDefault = settings.IsSidebarOpenDefault,
            DefaultSmartSizing = settings.DefaultSmartSizing,
            AutoConnectOnStartup = settings.AutoConnectOnStartup,
            ViewportMargin = settings.ViewportMargin,
            ViewportMarginColor = settings.ViewportMarginColor,
            EdgeToggleVerticalRatio = settings.EdgeToggleVerticalRatio,
            AutoFitResolution = settings.AutoFitResolution,
            SidebarWidth = settings.SidebarWidth,
            SendWindowsKeysToRemote = settings.SendWindowsKeysToRemote,
            UpdateMode = settings.UpdateMode,
            LastUpdateCheck = settings.LastUpdateCheck,
            FailedUpdateVersion = settings.FailedUpdateVersion
        };

        LoadSettingsToUi();
    }

    private void LoadSettingsToUi()
    {
        ChkSidebarOpenDefault.IsChecked = _originalSettings.IsSidebarOpenDefault;
        ChkDefaultSmartSizing.IsChecked = _originalSettings.DefaultSmartSizing;
        ChkAutoConnectStartup.IsChecked = _originalSettings.AutoConnectOnStartup;
        CboWindowsKeyTarget.SelectedIndex = _originalSettings.SendWindowsKeysToRemote ? 0 : 1;

        int margin = _originalSettings.ViewportMargin;
        CboViewportMargin.SelectedIndex = margin switch
        {
            <= 4 => 0,
            8 => 1,
            12 => 2,
            16 => 3,
            20 => 4,
            24 => 5,
            32 => 6,
            40 => 7,
            _ => 1
        };

        string color = string.IsNullOrWhiteSpace(_originalSettings.ViewportMarginColor) ? "#141416" : _originalSettings.ViewportMarginColor;
        TxtMarginColorHex.Text = color;
        if (color.Equals("#141416", StringComparison.OrdinalIgnoreCase)) CboMarginColorPreset.SelectedIndex = 0;
        else if (color.Equals("#0A0A0C", StringComparison.OrdinalIgnoreCase)) CboMarginColorPreset.SelectedIndex = 1;
        else if (color.Equals("#1E1E24", StringComparison.OrdinalIgnoreCase)) CboMarginColorPreset.SelectedIndex = 2;
        else if (color.Equals("#10141D", StringComparison.OrdinalIgnoreCase)) CboMarginColorPreset.SelectedIndex = 3;
        else CboMarginColorPreset.SelectedIndex = 4; // 직접 입력

        CboUpdateMode.SelectedIndex = _originalSettings.UpdateMode switch
        {
            UpdateMode.Auto => 1,
            UpdateMode.Off => 2,
            _ => 0
        };

        var assembly = typeof(SettingsDialog).Assembly;
        string version = UpdateText.Running(
            _updates?.Current ?? assembly.GetName().Version!,
            _updates?.InformationalVersion
                ?? assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        TxtAppVersion.Text = $"RemoteSwitcher v{version} (.NET 8.0 WPF)";
        TxtCurrentVersion.Text = $"현재 버전: {version}";
        BtnCheckUpdate.IsEnabled = _updates is not null;
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updates is null) return;

        BtnCheckUpdate.IsEnabled = false;
        TxtUpdateCheckResult.Text = "확인하는 중…";
        TxtUpdateCheckResult.Visibility = Visibility.Visible;

        bool finished = false;
        var progress = new Progress<double>(value =>
        {
            // Posted to the dispatcher, so the last report can arrive after the result
            if (!finished) TxtUpdateCheckResult.Text = $"받는 중 {(int)(value * 100)}%";
        });
        string message = await _updates.CheckNowAsync(progress);
        finished = true;
        if (_closed) return;

        TxtUpdateCheckResult.Text = message;
        BtnCheckUpdate.IsEnabled = true;
    }

    private void CboMarginColorPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtMarginColorHex == null) return;
        switch (CboMarginColorPreset.SelectedIndex)
        {
            case 0: TxtMarginColorHex.Text = "#141416"; break;
            case 1: TxtMarginColorHex.Text = "#0A0A0C"; break;
            case 2: TxtMarginColorHex.Text = "#1E1E24"; break;
            case 3: TxtMarginColorHex.Text = "#10141D"; break;
        }
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        // The backup carries every stored password, readable with a password chosen right here.
        // The Hello prompt is not modal: ignore a second click, and stop if this window closed meanwhile.
        if (_exportChecking) return;
        _exportChecking = true;
        try
        {
            if (WindowsVerificationRules.ExportNeedsVerification(await _repository.GetAllAsync()))
            {
                var check = await WindowsUserVerifier.VerifyAsync(this, "비밀번호가 담긴 백업을 만들려면 본인 확인이 필요합니다.");
                if (_closed) return;
                if (check.Outcome == VerificationOutcome.Failed)
                {
                    CustomMessageBox.Show(this, check.Message ?? "본인 확인에 실패했습니다.", "내보내기", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                if (check.Outcome != VerificationOutcome.Verified) return;
            }
        }
        finally
        {
            _exportChecking = false;
        }

        var saveDialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "호스트 백업 파일 저장",
            Filter = "RemoteSwitcher 백업 파일 (*.rsbackup)|*.rsbackup|JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*",
            FileName = $"RemoteSwitcher_Backup_{DateTime.Now:yyyyMMdd_HHmmss}.rsbackup"
        };

        if (saveDialog.ShowDialog(this) != true) return;

        var pwdDialog = new PasswordPromptDialog(
            "🔒 백업 마스터 비밀번호 설정",
            "백업 파일에 담을 비밀번호를 암호화(AES-256-GCM)할 마스터 비밀번호를 입력해주세요. 이름·주소·메모는 암호화되지 않습니다.",
            requireConfirm: true)
        {
            Owner = this
        };

        if (pwdDialog.ShowDialog() != true) return;

        try
        {
            await _exportImportService.ExportAsync(saveDialog.FileName, pwdDialog.Password, _securityService);
            CustomMessageBox.Show(this, $"호스트 목록이 성공적으로 내보내졌습니다.\n\n저장 경로:\n{saveDialog.FileName}", "내보내기 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            CustomMessageBox.Show(this, $"내보내기 중 오류가 발생했습니다:\n{ex.Message}", "내보내기 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "가져올 호스트 백업 파일 선택",
            Filter = "RemoteSwitcher 백업 파일 (*.rsbackup)|*.rsbackup|JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*"
        };

        if (openDialog.ShowDialog(this) != true) return;

        var pwdDialog = new PasswordPromptDialog(
            "🔑 백업 복호화 비밀번호 입력",
            "백업 생성 시 설정했던 마스터 비밀번호를 입력해주세요.",
            requireConfirm: false)
        {
            Owner = this
        };

        if (pwdDialog.ShowDialog() != true) return;

        var mergeChoice = CustomMessageBox.Show(
            this,
            "가져올 방식을 선택해주세요.\n\n[예] : 기존 호스트 목록에 추가 (병합 / Merge)\n[아니오] : 기존 호스트 목록을 백업 데이터로 전체 대체 (덮어쓰기 / Replace)",
            "가져오기 방식 선택",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        // Only an explicit choice imports; closing the prompt any other way changes nothing
        if (mergeChoice is not (MessageBoxResult.Yes or MessageBoxResult.No)) return;

        bool replaceExisting = (mergeChoice == MessageBoxResult.No);

        try
        {
            var result = await _exportImportService.ImportAsync(openDialog.FileName, pwdDialog.Password, _securityService, replaceExisting);
            HostDataChanged = true;
            string modeText = result.IsReplaced ? "전체 대체(덮어쓰기)" : "추가(병합)";
            CustomMessageBox.Show(this, $"백업 파일에서 {result.ImportedHostsCount}개의 호스트를 성공적으로 {modeText}하였습니다.", "가져오기 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (UnauthorizedAccessException)
        {
            CustomMessageBox.Show(this, "마스터 비밀번호가 올바르지 않습니다. 다시 확인해주세요.", "비밀번호 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            CustomMessageBox.Show(this, $"가져오는 중 오류가 발생했습니다:\n{ex.Message}", "가져오기 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        ResultSettings.IsSidebarOpenDefault = ChkSidebarOpenDefault.IsChecked == true;
        ResultSettings.DefaultSmartSizing = ChkDefaultSmartSizing.IsChecked == true;
        ResultSettings.AutoConnectOnStartup = ChkAutoConnectStartup.IsChecked == true;
        ResultSettings.SendWindowsKeysToRemote = CboWindowsKeyTarget.SelectedIndex != 1;

        ResultSettings.ViewportMargin = CboViewportMargin.SelectedIndex switch
        {
            0 => 4,
            1 => 8,
            2 => 12,
            3 => 16,
            4 => 20,
            5 => 24,
            6 => 32,
            7 => 40,
            _ => 8
        };

        string hexColor = TxtMarginColorHex.Text.Trim();
        if (string.IsNullOrWhiteSpace(hexColor) || !hexColor.StartsWith("#"))
        {
            hexColor = "#141416";
        }
        ResultSettings.ViewportMarginColor = hexColor;

        ResultSettings.UpdateMode = CboUpdateMode.SelectedIndex switch
        {
            1 => UpdateMode.Auto,
            2 => UpdateMode.Off,
            _ => UpdateMode.Notify
        };

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnOpenAgentFolder_Click(object sender, RoutedEventArgs e) =>
        RemoteSwitcher.App.Services.AgentInstallFolder.Open(this);
}
