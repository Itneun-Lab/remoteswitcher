using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RemoteSwitcher.Native.Security;

public enum PromptFocusOutcome
{
    /// <summary>No visible prompt window was found (none shown, or its window class changed).</summary>
    NotSeen,

    /// <summary>The prompt was in front at some point.</summary>
    InFront,

    /// <summary>The prompt was found but never came in front.</summary>
    LeftBehind,

    /// <summary>Another program's prompt was already on screen, and no other prompt was found.</summary>
    OtherPromptOpen,

    /// <summary>Prompt windows were found, but none was ever on screen (hidden or cloaked).</summary>
    FoundOffScreen
}

/// <summary>
/// When to bring the Hello prompt in front. The prompt belongs to CredentialUIBroker.exe, which Windows may leave
/// behind this app; while this app is in front (the user just clicked) it may hand the foreground over.
/// Stops for good once the prompt has been in front, so it never fights the user switching windows, and never pulls
/// the prompt over another program. A prompt already on screen before the request is another program's: left alone.
/// </summary>
public sealed class HelloPromptFocus
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly HashSet<IntPtr> _othersOnScreen = new();
    private bool _seen, _inFront, _otherWasOpen, _foundOffScreen;

    public bool Stopped { get; private set; }

    public PromptFocusOutcome Outcome =>
        _inFront ? PromptFocusOutcome.InFront
        : _seen ? PromptFocusOutcome.LeftBehind
        : _otherWasOpen ? PromptFocusOutcome.OtherPromptOpen
        : _foundOffScreen ? PromptFocusOutcome.FoundOffScreen
        : PromptFocusOutcome.NotSeen;

    /// <summary>Before the request: the prompt windows on screen now belong to other programs.</summary>
    public void NoteOnScreenBefore(IEnumerable<(IntPtr Window, bool OnScreen)> windows)
    {
        foreach (var (window, onScreen) in windows)
        {
            if (onScreen) _othersOnScreen.Add(window);
        }
        _otherWasOpen = _othersOnScreen.Count > 0;
    }

    /// <summary>
    /// The first prompt window on screen that is not another program's. Only windows really on screen count (a window
    /// the broker keeps can be visible yet cloaked); one of another program's that leaves the screen is free again,
    /// as the broker may reuse it for this prompt.
    /// </summary>
    public IntPtr PickPrompt(IEnumerable<(IntPtr Window, bool OnScreen)> windows)
    {
        foreach (var (window, onScreen) in windows)
        {
            if (!onScreen)
            {
                _othersOnScreen.Remove(window);
                _foundOffScreen = true;
            }
            else if (!_othersOnScreen.Contains(window)) return window;
        }
        return IntPtr.Zero;
    }

    /// <summary>One check of the waiting loop: true means bring the prompt in front now.</summary>
    public bool ShouldBringForward(TimeSpan elapsed, bool promptFound, bool promptInFront, bool appInFront)
    {
        if (Stopped) return false;
        if (promptFound) _seen = true;
        if (promptInFront)
        {
            _inFront = true;
            Stopped = true;
            return false;
        }
        if (elapsed > Limit)
        {
            Stopped = true;
            return false;
        }
        return promptFound && appInFront;
    }

    /// <summary>Call just before the request: prompts on screen now are left alone.</summary>
    public void IgnorePromptsOnScreenNow() => NoteOnScreenBefore(PromptWindows());

    /// <summary>Looks at the windows on screen and brings the prompt in front when <see cref="ShouldBringForward"/> says so.</summary>
    public void Check(TimeSpan elapsed)
    {
        if (Stopped) return;
        IntPtr prompt = PickPrompt(PromptWindows());
        IntPtr foreground = GetForegroundWindow();
        bool appInFront = foreground != IntPtr.Zero
            && GetWindowThreadProcessId(foreground, out uint processId) != 0
            && processId == (uint)Environment.ProcessId;

        if (ShouldBringForward(elapsed, prompt != IntPtr.Zero, prompt != IntPtr.Zero && foreground == prompt, appInFront))
        {
            // Noted at once: a face or fingerprint can answer it before the next check
            if (SetForegroundWindow(prompt) && GetForegroundWindow() == prompt)
            {
                ShouldBringForward(elapsed, promptFound: true, promptInFront: true, appInFront: false);
            }
        }
    }

    /// <summary>Lets the prompt's process take the foreground itself, if it asks (this app is in front now).</summary>
    public static void AllowPromptToComeForward() => AllowSetForegroundWindow(AsfwAny);

    // The window class of the Windows Security prompt (Hello PIN, fingerprint, face)
    private const string PromptClass = "Credential Dialog Xaml Host";
    private const int AsfwAny = -1;
    private const int DwmwaCloaked = 14;

    /// <summary>Every top-level prompt window, and whether it is on screen (visible and not cloaked).</summary>
    private static List<(IntPtr Window, bool OnScreen)> PromptWindows()
    {
        var windows = new List<(IntPtr, bool)>();
        IntPtr window = IntPtr.Zero;
        while ((window = FindWindowEx(IntPtr.Zero, window, PromptClass, null)) != IntPtr.Zero)
        {
            bool cloaked = DwmGetWindowAttribute(window, DwmwaCloaked, out int value, sizeof(int)) >= 0 && value != 0;
            windows.Add((window, IsWindowVisible(window) && !cloaked));
        }
        return windows;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "FindWindowExW")]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
