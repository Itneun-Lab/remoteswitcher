using System.Windows;
using System.Windows.Input;

namespace RemoteSwitcher.App.Views;

public partial class PasswordPromptDialog : Window
{
    private readonly bool _requireConfirm;
    public string Password { get; private set; } = string.Empty;
    public bool SavePassword { get; private set; } = false;

    public PasswordPromptDialog(string title, string message, bool requireConfirm = false, bool showSaveOption = false)
    {
        InitializeComponent();
        TxtTitle.Text = title;
        TxtPromptMessage.Text = message;
        _requireConfirm = requireConfirm;
        PnlConfirm.Visibility = requireConfirm ? Visibility.Visible : Visibility.Collapsed;
        PnlSaveOption.Visibility = showSaveOption ? Visibility.Visible : Visibility.Collapsed;

        Loaded += (s, e) => TxtPassword.Focus();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        string pwd = TxtPassword.Password;
        if (string.IsNullOrWhiteSpace(pwd))
        {
            CustomMessageBox.Show(this, "비밀번호를 입력해주세요.", "입력 확인", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtPassword.Focus();
            return;
        }

        if (_requireConfirm)
        {
            string confirm = TxtConfirmPassword.Password;
            if (pwd != confirm)
            {
                CustomMessageBox.Show(this, "비밀번호 확인이 일치하지 않습니다.", "일치하지 않음", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtConfirmPassword.Focus();
                return;
            }
        }

        Password = pwd;
        SavePassword = ChkSavePassword.IsChecked == true;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
