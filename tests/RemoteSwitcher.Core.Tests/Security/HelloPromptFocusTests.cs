using System;
using RemoteSwitcher.Native.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

public class HelloPromptFocusTests
{
    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void BeforeThePromptAppears_NothingIsDone()
    {
        var focus = new HelloPromptFocus();
        Assert.False(focus.ShouldBringForward(Seconds(0.1), promptFound: false, promptInFront: false, appInFront: true));
        Assert.Equal(PromptFocusOutcome.NotSeen, focus.Outcome);
    }

    [Fact]
    public void PromptBehindThisApp_IsBroughtForward()
    {
        var focus = new HelloPromptFocus();
        Assert.True(focus.ShouldBringForward(Seconds(0.5), promptFound: true, promptInFront: false, appInFront: true));
    }

    [Fact]
    public void PromptStillBehind_IsTriedAgain()
    {
        var focus = new HelloPromptFocus();
        focus.ShouldBringForward(Seconds(0.5), true, false, true);
        Assert.True(focus.ShouldBringForward(Seconds(0.55), promptFound: true, promptInFront: false, appInFront: true));
    }

    [Fact]
    public void OnceThePromptIsInFront_ItIsLeftAlone_EvenIfTheUserClicksThisAppAgain()
    {
        var focus = new HelloPromptFocus();
        Assert.False(focus.ShouldBringForward(Seconds(0.5), promptFound: true, promptInFront: true, appInFront: false));
        Assert.False(focus.ShouldBringForward(Seconds(1.0), promptFound: true, promptInFront: false, appInFront: true));
        Assert.Equal(PromptFocusOutcome.InFront, focus.Outcome);
    }

    [Fact]
    public void AnotherAppInFront_ThePromptIsNotPulledOverIt()
    {
        var focus = new HelloPromptFocus();
        Assert.False(focus.ShouldBringForward(Seconds(0.5), promptFound: true, promptInFront: false, appInFront: false));
    }

    [Fact]
    public void AfterTheTimeLimit_ItStops_AndReportsThePromptLeftBehind()
    {
        var focus = new HelloPromptFocus();
        focus.ShouldBringForward(Seconds(0.5), true, false, false);
        Assert.False(focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(0.1), promptFound: true, promptInFront: false, appInFront: true));
        Assert.False(focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(0.2), promptFound: true, promptInFront: true, appInFront: false));
        Assert.Equal(PromptFocusOutcome.LeftBehind, focus.Outcome);
        Assert.True(focus.Stopped);
    }

    [Fact]
    public void PromptNeverFound_ReportsNotSeen()
    {
        var focus = new HelloPromptFocus();
        focus.ShouldBringForward(Seconds(1), false, false, true);
        focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(1), false, false, true);
        Assert.Equal(PromptFocusOutcome.NotSeen, focus.Outcome);
        Assert.True(focus.Stopped);
    }

    // ---------------------------------------------------------------- which window is ours

    private static readonly IntPtr Other = new(100), Ours = new(200), Lingering = new(300);

    private static (IntPtr Window, bool OnScreen)[] Windows(params (IntPtr, bool)[] windows) => windows;

    [Fact]
    public void ANewWindowOnScreen_IsOurPrompt()
    {
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows());
        Assert.Equal(Ours, focus.PickPrompt(Windows((Ours, true))));
    }

    [Fact]
    public void AnotherProgramsPromptAlreadyOnScreen_IsLeftAlone()
    {
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows((Other, true)));
        Assert.Equal(IntPtr.Zero, focus.PickPrompt(Windows((Other, true))));
        Assert.Equal(Ours, focus.PickPrompt(Windows((Other, true), (Ours, true))));
    }

    [Fact]
    public void AWindowNotOnScreen_IsSkipped()
    {
        // Hidden, or cloaked (a window the broker keeps around is visible but not drawn)
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows());
        Assert.Equal(Ours, focus.PickPrompt(Windows((Lingering, false), (Ours, true))));
    }

    [Fact]
    public void AWindowOffScreenBeforeTheRequest_IsOursOnceShown()
    {
        // The broker may reuse a window it kept: only windows really on screen before are someone else's
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows((Lingering, false)));
        Assert.Equal(Lingering, focus.PickPrompt(Windows((Lingering, true))));
    }

    [Fact]
    public void AnotherProgramsPrompt_ClosedThenShownAgain_IsOurs()
    {
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows((Other, true)));
        Assert.Equal(IntPtr.Zero, focus.PickPrompt(Windows((Other, false))));
        Assert.Equal(Other, focus.PickPrompt(Windows((Other, true))));
    }

    [Fact]
    public void AnotherProgramsPromptOpen_AndOursNeverFound_IsReportedAsSuch()
    {
        // Not "not seen": that would read as the prompt's window class having changed
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows((Other, true)));
        focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(1), false, false, true);
        Assert.Equal(PromptFocusOutcome.OtherPromptOpen, focus.Outcome);
    }

    [Fact]
    public void PromptWindowsFound_ButNoneEverOnScreen_IsReportedAsSuch()
    {
        // Not "not seen" either: the window class still matches, but the on-screen test (hidden, cloaked) ruled them out
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows());
        Assert.Equal(IntPtr.Zero, focus.PickPrompt(Windows((Lingering, false))));
        focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(1), false, false, true);
        Assert.Equal(PromptFocusOutcome.FoundOffScreen, focus.Outcome);
    }

    [Fact]
    public void NoOtherPromptOpen_AndOursNeverFound_IsNotSeen()
    {
        var focus = new HelloPromptFocus();
        focus.NoteOnScreenBefore(Windows((Lingering, false)));
        focus.ShouldBringForward(HelloPromptFocus.Limit + Seconds(1), false, false, true);
        Assert.Equal(PromptFocusOutcome.NotSeen, focus.Outcome);
    }
}
