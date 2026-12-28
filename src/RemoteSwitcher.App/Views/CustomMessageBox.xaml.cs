using System.Windows;

namespace RemoteSwitcher.App.Views;

public partial class CustomMessageBox : Window
{
    private MessageBoxResult _result = MessageBoxResult.None;
    private readonly MessageBoxButton _buttons;

    public CustomMessageBox(string message, string title, MessageBoxButton button, MessageBoxImage icon)
    {
        InitializeComponent();
        _buttons = button;

        TxtTitle.Text = string.IsNullOrWhiteSpace(title) ? "알림" : title;
        TxtMessage.Text = message;

        // Configure Icon
        switch (icon)
        {
            case MessageBoxImage.Question:
                TxtHeaderIcon.Text = "❓";
                TxtBodyIcon.Text = "❓";
                break;
            case MessageBoxImage.Warning:
                TxtHeaderIcon.Text = "⚠️";
                TxtBodyIcon.Text = "⚠️";
                break;
            case MessageBoxImage.Error:
                TxtHeaderIcon.Text = "⛔";
                TxtBodyIcon.Text = "⛔";
                break;
            case MessageBoxImage.Information:
            default:
                TxtHeaderIcon.Text = "ℹ️";
                TxtBodyIcon.Text = "ℹ️";
                break;
        }

        // Configure Buttons
        switch (button)
        {
            case MessageBoxButton.OK:
                Btn1.Visibility = Visibility.Collapsed;
                Btn2.Content = "확인";
                Btn2.IsDefault = true;
                Btn2.Style = (Style)FindResource("PrimaryButton");
                break;

            case MessageBoxButton.OKCancel:
                Btn1.Visibility = Visibility.Visible;
                Btn1.Content = "취소";
                Btn1.IsCancel = true;
                Btn1.Style = (Style)FindResource("DefaultButton");

                Btn2.Content = "확인";
                Btn2.IsDefault = true;
                Btn2.Style = (Style)FindResource("PrimaryButton");
                break;

            case MessageBoxButton.YesNo:
                Btn1.Visibility = Visibility.Visible;
                Btn1.Content = "아니오";
                Btn1.IsCancel = true;
                Btn1.Style = (Style)FindResource("DefaultButton");

                Btn2.Content = "예";
                Btn2.IsDefault = true;
                // If question or warning for destructive action, use Danger or Primary
                Btn2.Style = (icon == MessageBoxImage.Question || icon == MessageBoxImage.Warning)
                    ? (Style)FindResource("DangerButton")
                    : (Style)FindResource("PrimaryButton");
                break;

            case MessageBoxButton.YesNoCancel:
                Btn1.Visibility = Visibility.Visible;
                Btn1.Content = "아니오";
                Btn1.Style = (Style)FindResource("DefaultButton");

                Btn2.Content = "예";
                Btn2.IsDefault = true;
                Btn2.Style = (Style)FindResource("PrimaryButton");
                break;
        }
    }

    private void Btn1_Click(object sender, RoutedEventArgs e)
    {
        switch (_buttons)
        {
            case MessageBoxButton.OKCancel:
                _result = MessageBoxResult.Cancel;
                break;
            case MessageBoxButton.YesNo:
            case MessageBoxButton.YesNoCancel:
                _result = MessageBoxResult.No;
                break;
            default:
                _result = MessageBoxResult.None;
                break;
        }
        Close();
    }

    private void Btn2_Click(object sender, RoutedEventArgs e)
    {
        switch (_buttons)
        {
            case MessageBoxButton.OK:
            case MessageBoxButton.OKCancel:
                _result = MessageBoxResult.OK;
                break;
            case MessageBoxButton.YesNo:
            case MessageBoxButton.YesNoCancel:
                _result = MessageBoxResult.Yes;
                break;
            default:
                _result = MessageBoxResult.OK;
                break;
        }
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Closed without a button (✕, Alt+F4): the answer that changes nothing.</summary>
    private static MessageBoxResult ClosedWithoutChoice(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.OK => MessageBoxResult.OK,
        _ => MessageBoxResult.Cancel,
    };

    public static MessageBoxResult Show(Window? owner, string message, string title = "알림", MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.Information)
    {
        var dialog = new CustomMessageBox(message, title, button, image);
        if (owner != null)
        {
            dialog.Owner = owner;
        }
        dialog.ShowDialog();
        return dialog._result == MessageBoxResult.None ? ClosedWithoutChoice(button) : dialog._result;
    }
}
