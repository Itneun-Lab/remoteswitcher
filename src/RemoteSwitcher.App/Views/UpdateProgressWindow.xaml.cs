using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RemoteSwitcher.App.Views;

/// <summary>
/// The small panel at the bottom right while an update is fetched and handed to the installation helper. It never
/// takes the focus. It has no owner (a minimized main window would hide it), so it must be closed before the main
/// window, or it keeps the process alive.
/// </summary>
public partial class UpdateProgressWindow : Window
{
    private const double ScreenMargin = 16;
    private const double TrackWidth = 328;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private bool _preparing;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    public UpdateProgressWindow()
    {
        InitializeComponent();

        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - ScreenMargin;
        Top = area.Bottom - Height - ScreenMargin;

        SourceInitialized += OnSourceInitialized;
    }

    /// <summary>How much of the download is there, 0 to 1.</summary>
    public void Report(double fraction)
    {
        // Progress is posted to the dispatcher, so a last report can arrive after the next step has begun
        if (_preparing) return;

        fraction = Math.Clamp(fraction, 0, 1);
        TxtStatus.Text = $"받는 중 {(int)(fraction * 100)}%";
        Bar.Width = TrackWidth * fraction;
    }

    public void Preparing()
    {
        _preparing = true;
        TxtStatus.Text = "업데이트를 준비하는 중…";
        Bar.Width = TrackWidth / 3;
        BarOffset.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-TrackWidth / 3, TrackWidth, TimeSpan.FromMilliseconds(1500))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }
}
