using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using RemoteSwitcher.App.Services;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Security;
using RemoteSwitcher.Core.Services;
using RemoteSwitcher.Native.Win32;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;
using TextBox = System.Windows.Controls.TextBox;
using PasswordBox = System.Windows.Controls.PasswordBox;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace RemoteSwitcher.App.Views;

public partial class HostEditDialog : Window
{
    public class GroupComboItem
    {
        public Guid? Id { get; set; }
        public string DisplayText { get; set; } = string.Empty;
        public string RawName { get; set; } = string.Empty;
    }

    private readonly ISecurityService _securityService;
    private readonly HostProfile? _originalProfile;
    private List<HostGroup> _allGroups;

    public HostProfile? ResultProfile { get; private set; }
    /// <summary>Groups made with "+그룹" in this dialog, parents before children; saved by the caller.</summary>
    public List<HostGroup> NewlyCreatedGroups { get; } = new();

    /// <summary>The user pressed the fingerprint reset: the caller must clear the stored one.</summary>
    public bool FingerprintReset { get; private set; }

    public HostEditDialog(
        ISecurityService securityService,
        IReadOnlyList<HostGroup>? allGroups = null,
        HostProfile? profile = null,
        Guid? defaultGroupId = null,
        bool defaultSmartSizing = true,
        bool isCopy = false)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height; // primary monitor; narrowed down in OnSourceInitialized
        _securityService = securityService;
        _originalProfile = profile;
        _allGroups = allGroups?.ToList() ?? new List<HostGroup>();

        // Attach Auto-Select-All on focus to all text and password inputs (not the memo: typing would replace it all)
        AttachAutoSelectAll(TxtName);
        AttachAutoSelectAll(TxtHost);
        AttachAutoSelectAll(TxtPort);
        AttachAutoSelectAll(TxtAgentPort);
        AttachAutoSelectAll(TxtUsername);
        AttachAutoSelectAll(TxtColorTag);
        AttachAutoSelectAll(TxtPassword);
        AttachAutoSelectAll(TxtPasswordShown);
        Closed += (_, _) => _closed = true;

        PopulateGroupCombo(profile?.GroupId ?? defaultGroupId);
        // The setting is only the starting value of a new host; an existing host keeps its own below
        ChkSmartSizing.IsChecked = defaultSmartSizing;

        if (profile != null)
        {
            // A copy is a new host that only starts out with another one's settings
            if (!isCopy) TxtTitle.Text = "호스트 프로필 수정";
            TxtName.Text = profile.Name;
            TxtHost.Text = profile.Host;
            TxtPort.Text = profile.Port.ToString();
            TxtUsername.Text = profile.Username;
            TxtPassword.Password = _securityService.Decrypt(profile.EncryptedPassword);
            _passwordWhenOpened = TxtPassword.Password;
            if (StoredPassword.IsUnreadable(profile.EncryptedPassword, _passwordWhenOpened))
            {
                TxtPasswordUnreadable.Visibility = Visibility.Visible;
            }
            TxtColorTag.Text = string.IsNullOrWhiteSpace(profile.ColorTag) ? "#2196F3" : profile.ColorTag;
            ChkRedirectClipboard.IsChecked = profile.RedirectClipboard;
            ChkRedirectDrives.IsChecked = profile.RedirectDrives;
            ChkSmartSizing.IsChecked = profile.SmartSizing;
            ChkConnectToConsole.IsChecked = profile.ConnectToConsole;
            ChkConnectOnStartup.IsChecked = profile.ConnectOnStartup;
            TxtNotes.Text = profile.Notes;
            TxtAgentPort.Text = profile.AgentPort.ToString();
            _agentFingerprint = profile.AgentCertFingerprint;
            RbModeLive.IsChecked = profile.Mode == ConnectionMode.Live;
            RbModeRdp.IsChecked = profile.Mode != ConnectionMode.Live;
        }

        UpdateModeUi();

        // Saving a copy that points elsewhere drops the fingerprint: show that as the address or tool port is typed
        if (isCopy)
        {
            _copyOf = profile;
            TxtHost.TextChanged += (_, _) => UpdateModeUi();
            TxtAgentPort.TextChanged += (_, _) => UpdateModeUi();
            UpdateModeUi();
        }
    }

    /// <summary>
    /// The window is as tall as the work area of the monitor it opens on (the owner's), at most. The owner is set
    /// after the constructor, and a second monitor can be smaller than the primary one.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(Owner ?? this).Handle;
        var toDevice = PresentationSource.FromVisual(Owner ?? this)?.CompositionTarget?.TransformToDevice;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (hwnd == IntPtr.Zero || toDevice is not { M22: > 0 } transform ||
            !NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST), ref info))
        {
            return; // the primary monitor's height stays
        }

        double workTop = info.rcWork.Top / transform.M22;
        double workBottom = info.rcWork.Bottom / transform.M22;
        MaxHeight = workBottom - workTop;

        // CenterOwner may have placed the window before its height was limited: keep it inside the work area
        SizeChanged += (_, _) => KeepInside(workTop, workBottom);
        KeepInside(workTop, workBottom);
    }

    private void KeepInside(double workTop, double workBottom)
    {
        if (double.IsNaN(Top)) return;
        Top = Math.Max(workTop, Math.Min(Top, workBottom - ActualHeight));
    }

    /// <summary>The source of the copy being made; null when adding or editing.</summary>
    private readonly HostProfile? _copyOf;

    private string? _agentFingerprint;

    private string _passwordWhenOpened = string.Empty;
    private bool _passwordVerified;
    private bool _passwordShown;
    private bool _closed; // the Hello prompt is not modal: the dialog can close while it waits

    private void Mode_Checked(object sender, RoutedEventArgs e) => UpdateModeUi();

    private void UpdateModeUi()
    {
        // Also raised by Checked during InitializeComponent, before every control exists
        if (PnlLive == null || PnlRdpOptions == null || TxtFingerprint == null || BtnResetFingerprint == null) return;

        bool live = RbModeLive.IsChecked == true;
        PnlLive.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        PnlRdpOptions.IsEnabled = !live;
        PnlRdpOptions.Opacity = live ? 0.5 : 1.0;
        string? formatted = _agentFingerprint == null ? null : RemoteSwitcher.Protocol.Client.CertificatePinning.Format(_agentFingerprint);
        TxtFingerprint.Text = formatted == null
            ? "인증서 지문: 아직 없음 (첫 접속 때 저장)"
            : $"인증서 지문: {formatted}";
        TxtFingerprint.ToolTip = formatted;
        BtnResetFingerprint.IsEnabled = _agentFingerprint != null;

        // The same rule as HostDuplication.Finish; typing the old address back brings the fingerprint back
        if (formatted != null && _copyOf != null && !PointsToSameAgent(_copyOf))
        {
            TxtFingerprint.Text = "인증서 지문: 저장 시 지워짐 (주소·원격 도구 포트 변경)";
            TxtFingerprint.ToolTip = "복사본이 다른 원격 도구를 가리키므로 첫 접속 때 새 지문을 저장합니다.";
            BtnResetFingerprint.IsEnabled = false;
        }
    }

    private bool PointsToSameAgent(HostProfile source)
    {
        // As on saving: the tool port box only counts for a live host
        int agentPort = source.AgentPort;
        if (RbModeLive.IsChecked == true && !int.TryParse(TxtAgentPort.Text.Trim(), out agentPort)) return false;

        return HostDuplication.IsSameAgent(source, new HostProfile { Host = TxtHost.Text.Trim(), AgentPort = agentPort });
    }

    private void BtnResetFingerprint_Click(object sender, RoutedEventArgs e)
    {
        _agentFingerprint = null;
        FingerprintReset = true;
        UpdateModeUi();
    }

    private async void BtnRevealPassword_Click(object sender, RoutedEventArgs e)
    {
        if (_passwordShown)
        {
            ShowPassword(false);
            return;
        }

        if (WindowsVerificationRules.RevealNeedsVerification(_passwordWhenOpened, _passwordVerified))
        {
            BtnRevealPassword.IsEnabled = false;
            try
            {
                var check = await WindowsUserVerifier.VerifyAsync(this, "저장된 비밀번호를 보려면 본인 확인이 필요합니다.");
                if (_closed) return;
                if (check.Outcome == VerificationOutcome.Failed) ShowError(check.Message ?? "본인 확인에 실패했습니다.");
                if (check.Outcome != VerificationOutcome.Verified) return;
                _passwordVerified = true;
                ErrorBorder.Visibility = Visibility.Collapsed;
            }
            finally
            {
                BtnRevealPassword.IsEnabled = true;
            }
        }

        ShowPassword(true);
    }

    /// <summary>Swaps the masked and plain boxes, carrying the text across so edits in either are kept.</summary>
    private void ShowPassword(bool show)
    {
        if (show) TxtPasswordShown.Text = TxtPassword.Password;
        else TxtPassword.Password = TxtPasswordShown.Text;

        _passwordShown = show;
        TxtPasswordShown.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TxtPassword.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        TxtRevealIcon.Text = show ? "🙈" : "👁";
        BtnRevealPassword.ToolTip = show ? "비밀번호 가리기" : "비밀번호 보기 (저장된 비밀번호는 Windows 본인 확인 후)";
    }

    private void PopulateGroupCombo(Guid? selectedGroupId)
    {
        var items = new List<GroupComboItem>
        {
            new() { Id = null, DisplayText = "(미분류 / 루트)", RawName = "기본" }
        };

        void AddChildren(Guid? parentId, string prefix)
        {
            var children = _allGroups
                .Where(g => g.ParentId == parentId)
                .OrderBy(g => g.Order)
                .ThenBy(g => g.Name);

            foreach (var child in children)
            {
                string displayText = string.IsNullOrEmpty(prefix) ? $"📁 {child.Name}" : $"{prefix} > 📁 {child.Name}";
                items.Add(new GroupComboItem { Id = child.Id, DisplayText = displayText, RawName = child.Name });
                AddChildren(child.Id, string.IsNullOrEmpty(prefix) ? child.Name : $"{prefix} > {child.Name}");
            }
        }

        AddChildren(null, string.Empty);
        CmbGroup.ItemsSource = items;

        if (selectedGroupId.HasValue && items.Any(i => i.Id == selectedGroupId.Value))
        {
            CmbGroup.SelectedValue = selectedGroupId.Value;
        }
        else
        {
            CmbGroup.SelectedIndex = 0;
        }
    }

    private void BtnQuickAddGroup_Click(object sender, RoutedEventArgs e)
    {
        Guid? currentSelectedGroup = (Guid?)CmbGroup.SelectedValue;
        var dlg = new GroupEditDialog(_allGroups, defaultParentId: currentSelectedGroup)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.ResultGroup != null)
        {
            NewlyCreatedGroups.Add(dlg.ResultGroup);
            _allGroups.Add(dlg.ResultGroup);
            PopulateGroupCombo(dlg.ResultGroup.Id);
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        TxtName.Focus();
        TxtName.SelectAll();
    }

    private void AttachAutoSelectAll(Control control)
    {
        control.GotKeyboardFocus += (s, e) =>
        {
            if (s is TextBox tb) tb.SelectAll();
            else if (s is PasswordBox pb) pb.SelectAll();
        };

        control.GotFocus += (s, e) =>
        {
            if (s is TextBox tb) tb.SelectAll();
            else if (s is PasswordBox pb) pb.SelectAll();
        };

        control.PreviewMouseLeftButtonDown += (s, e) =>
        {
            if (s is TextBox tb && !tb.IsKeyboardFocusWithin)
            {
                tb.Focus();
                e.Handled = true;
            }
            else if (s is PasswordBox pb && !pb.IsKeyboardFocusWithin)
            {
                pb.Focus();
                e.Handled = true;
            }
        };
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            TxtColorTag.Text = hex;
        }
    }

    private void TxtColorTag_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ColorPreview == null) return;

        try
        {
            if (ColorConverter.ConvertFromString(TxtColorTag.Text.Trim()) is Color color)
            {
                ColorPreview.Background = new SolidColorBrush(color);
            }
        }
        catch
        {
            // Invalid color syntax, maintain previous preview
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtName.Text.Trim();
        string host = TxtHost.Text.Trim();
        string portStr = TxtPort.Text.Trim();
        string username = TxtUsername.Text.Trim();
        string password = _passwordShown ? TxtPasswordShown.Text : TxtPassword.Password;
        string colorTag = TxtColorTag.Text.Trim();

        // Validation
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(host))
        {
            ShowError("호스트 이름과 주소(IP)를 입력해주세요.");
            return;
        }

        bool live = RbModeLive.IsChecked == true;
        // An address saved before the check existed (a name like "_pc" it now refuses) must not block every other
        // edit of the host: only a changed address is checked
        int? typedPort = null;
        bool addressUnchanged = _originalProfile != null && string.Equals(host, _originalProfile.Host, StringComparison.Ordinal);
        if (!addressUnchanged && !HostAddress.TryNormalize(host, out host, out typedPort))
        {
            ShowError("주소에는 컴퓨터 이름이나 IP만 입력해주세요. 예: 192.168.0.10, DESKTOP-01 (rdp://, 공백, 경로는 넣을 수 없습니다.)");
            return;
        }

        if (typedPort is int embeddedPort)
        {
            // Show where the port went before anything is saved
            TxtHost.Text = host;
            (live ? TxtAgentPort : TxtPort).Text = embeddedPort.ToString();
            ShowError($"주소에 있던 포트 번호({embeddedPort})를 {(live ? "원격 도구 포트" : "포트")} 칸으로 옮겼습니다. 확인한 뒤 다시 저장해주세요.");
            return;
        }

        if (!int.TryParse(portStr, out int port) || port <= 0 || port > 65535)
        {
            ShowError("유효한 포트 번호(1 ~ 65535)를 입력해주세요.");
            return;
        }

        int agentPort = _originalProfile?.AgentPort ?? HostProfile.DefaultAgentPort;
        if (live && (!int.TryParse(TxtAgentPort.Text.Trim(), out agentPort) || agentPort <= 0 || agentPort > 65535))
        {
            ShowError("유효한 원격 도구 포트 번호(1 ~ 65535)를 입력해주세요.");
            return;
        }

        if (string.IsNullOrWhiteSpace(colorTag))
        {
            colorTag = "#2196F3";
        }

        Guid? selectedGroupId = (Guid?)CmbGroup.SelectedValue;
        var selectedItem = CmbGroup.SelectedItem as GroupComboItem;
        string groupName = selectedItem?.RawName ?? "기본";

        string encryptedPassword = StoredPassword.AfterEdit(
            _originalProfile?.EncryptedPassword, _passwordWhenOpened, password, _securityService);

        ResultProfile = new HostProfile
        {
            Id = _originalProfile?.Id ?? Guid.NewGuid(),
            Name = name,
            GroupId = selectedGroupId,
            Group = groupName,
            Order = _originalProfile?.Order ?? 0,
            Host = host,
            Port = port,
            Username = username,
            EncryptedPassword = encryptedPassword,
            ColorTag = colorTag,
            RedirectClipboard = ChkRedirectClipboard.IsChecked == true,
            RedirectDrives = ChkRedirectDrives.IsChecked == true,
            SmartSizing = ChkSmartSizing.IsChecked == true,
            ConnectToConsole = ChkConnectToConsole.IsChecked == true,
            ConnectOnStartup = ChkConnectOnStartup.IsChecked == true,
            Mode = live ? ConnectionMode.Live : ConnectionMode.Rdp,
            AgentPort = agentPort,
            AgentCertFingerprint = _agentFingerprint,
            Notes = TxtNotes.Text.TrimEnd()
        };

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        TxtError.Text = message;
        ErrorBorder.Visibility = Visibility.Visible;
        ErrorBorder.BringIntoView(); // it is at the top of a form that may be scrolled
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
