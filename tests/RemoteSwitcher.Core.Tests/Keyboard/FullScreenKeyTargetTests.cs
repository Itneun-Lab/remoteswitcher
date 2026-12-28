using System;
using RemoteSwitcher.Native.Keyboard;
using RemoteSwitcher.Native.Win32;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Keyboard;

public class FullScreenKeyTargetTests
{
    private static readonly IntPtr Main = 1;
    private static readonly IntPtr Child = 2; // inside the main window
    private static readonly IntPtr Dialog = 3; // owned by the main window
    private static readonly IntPtr Popup = 4; // no owner at all
    private static readonly IntPtr Other = 5;

    private static bool Accepts(IntPtr foreground, bool mainEnabled = true, IntPtr popup = default) =>
        GlobalKeyboardHookService.AcceptsFullScreenKey(
            foreground,
            Main,
            popup,
            (window, flag) =>
                window == Child ? Main :
                window == Dialog && flag == NativeMethods.GA_ROOTOWNER ? Main :
                window,
            _ => mainEnabled);

    [Fact]
    public void MainWindowOrItsChild_IsAccepted()
    {
        Assert.True(Accepts(Main));
        Assert.True(Accepts(Child));
    }

    [Fact]
    public void SidebarPopup_IsAcceptedOnlyWhenItIsTheOneNamed()
    {
        Assert.True(Accepts(Popup, popup: Popup));
        Assert.False(Accepts(Popup));
    }

    [Fact]
    public void OwnedWindow_IsAcceptedWhileTheMainWindowIsUsable()
    {
        Assert.True(Accepts(Dialog));
        Assert.False(Accepts(Dialog, mainEnabled: false)); // modal
        Assert.False(Accepts(Popup, mainEnabled: false, popup: Popup));
    }

    [Fact]
    public void OtherWindowOrNone_IsIgnored()
    {
        Assert.False(Accepts(Other, popup: Popup));
        Assert.False(Accepts(IntPtr.Zero));
    }
}
