using RemoteSwitcher.Native.Keyboard;
using RemoteSwitcher.Protocol.Client;
using RemoteSwitcher.Protocol.Messages;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// Keys of one live tab: forwards hook events to the remote PC, keeps Windows shortcuts local when asked,
/// remembers what is held so nothing stays pressed remotely, and turns Ctrl+V with copied files or an image into a
/// paste of them.
/// </summary>
internal sealed class LiveKeyboard
{
    private const int VK_TAB = 0x09, VK_ESCAPE = 0x1B, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5;
    public const int VK_V = 0x56;
    private const int VK_C = 0x43, VK_X = 0x58;

    private readonly Func<AgentClient?> _client;
    private readonly HashSet<int> _keysDown = new();
    private bool _swallowPasteKeyUp;

    public LiveKeyboard(Func<AgentClient?> client)
    {
        _client = client;
    }

    /// <summary>Route Windows key combinations to the remote PC (true) or keep them on this PC.</summary>
    public bool SendWindowsKeysToRemote { get; set; } = true;

    /// <summary>Set by the clipboard: decides whether Ctrl+V becomes a paste of files or an image copied here (and starts it).</summary>
    public Func<bool>? TryStartLocalPaste { get; set; }

    /// <summary>True while such a paste is uploading; further V presses are swallowed.</summary>
    public Func<bool>? IsLocalPasteInProgress { get; set; }

    /// <summary>Ctrl+C / Ctrl+X went to the remote PC: its clipboard is about to be the newest copy.</summary>
    public Action? RemoteCopyKey { get; set; }

    private bool IsCtrlHeld => _keysDown.Contains(VK_LCONTROL) || _keysDown.Contains(VK_RCONTROL);
    private bool IsAltHeld => _keysDown.Contains(VK_LMENU) || _keysDown.Contains(VK_RMENU);

    /// <summary>
    /// Handles a key while this tab owns the keyboard. Returns true when the key went to the remote PC
    /// and must not reach this PC.
    /// </summary>
    public bool Handle(KeyHookEvent key)
    {
        var client = _client();
        if (client == null) return false;

        if (key.IsKeyUp)
        {
            if (key.VirtualKey == VK_V && _swallowPasteKeyUp)
            {
                _swallowPasteKeyUp = false;
                return true;
            }

            // Only release what we pressed remotely; a key pressed before focus came here belongs to this PC
            if (!_keysDown.Remove(key.VirtualKey)) return false;
            client.Send(new KeyInput((ushort)key.VirtualKey, (ushort)key.ScanCode, KeyFlags.KeyUp | (key.IsExtended ? KeyFlags.Extended : 0)));
            return SendWindowsKeysToRemote || !IsSharedModifier(key.VirtualKey);
        }

        if (!SendWindowsKeysToRemote && IsLocalWindowsShortcut(key.VirtualKey)) return false;

        // Ctrl+V with files or an image copied on this PC: they are sent first, then pasted on the remote PC
        if (key.VirtualKey == VK_V && IsCtrlHeld && !IsAltHeld)
        {
            if (IsLocalPasteInProgress?.Invoke() == true || TryStartLocalPaste?.Invoke() == true)
            {
                _swallowPasteKeyUp = true;
                return true;
            }
        }

        // Known right away, before the remote PC reports its clipboard: a quick Ctrl+X, Ctrl+V stays remote
        if (key.VirtualKey is VK_C or VK_X && IsCtrlHeld && !IsAltHeld) RemoteCopyKey?.Invoke();

        _keysDown.Add(key.VirtualKey);
        client.Send(new KeyInput((ushort)key.VirtualKey, (ushort)key.ScanCode, key.IsExtended ? KeyFlags.Extended : KeyFlags.None));

        // With Windows keys kept on this PC, Alt/Ctrl also reach this PC so Alt+Tab and Ctrl+Esc work here
        return SendWindowsKeysToRemote || !IsSharedModifier(key.VirtualKey);
    }

    /// <summary>Lifts every key pressed remotely, so nothing stays held when focus moves away.</summary>
    public void ReleaseAll()
    {
        _swallowPasteKeyUp = false;
        if (_keysDown.Count == 0) return;
        var client = _client();
        foreach (int vk in _keysDown)
        {
            client?.Send(new KeyInput((ushort)vk, 0, KeyFlags.KeyUp));
        }
        _keysDown.Clear();
    }

    /// <summary>Time between Ctrl and V of a synthetic paste, so the remote app sees Ctrl held when V arrives.</summary>
    public static readonly TimeSpan PasteChordGap = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Ctrl+V on the remote PC. After a long upload the user has let go of Ctrl, and Ctrl down, V and Ctrl up
    /// used to go out as one burst; the first paste after many files then often did nothing in Explorer.
    /// Ctrl is therefore pressed first, held over V, and released afterwards (unless the user holds it by then). <paramref name="token"/> (read mode) drops the V, never the Ctrl up.
    /// </summary>
    public async Task SendPasteAsync(CancellationToken token)
    {
        var client = _client();
        if (client == null || token.IsCancellationRequested) return;
        bool addCtrl = !IsCtrlHeld;
        if (addCtrl) client.Send(new KeyInput(VK_LCONTROL, 0x1D, KeyFlags.None));
        try
        {
            if (addCtrl) await Task.Delay(PasteChordGap, CancellationToken.None);
            if (token.IsCancellationRequested) return;
            client.Send(new KeyInput(VK_V, 0x2F, KeyFlags.None));
            client.Send(new KeyInput(VK_V, 0x2F, KeyFlags.KeyUp));
            if (addCtrl) await Task.Delay(PasteChordGap, CancellationToken.None);
        }
        finally
        {
            // Always lifted, so Ctrl never stays held remotely; not while the user holds Ctrl again meanwhile
            if (addCtrl && !IsCtrlHeld) _client()?.Send(new KeyInput(VK_LCONTROL, 0x1D, KeyFlags.KeyUp));
        }
    }

    private static bool IsSharedModifier(int vk) => vk is VK_LMENU or VK_RMENU or VK_LCONTROL or VK_RCONTROL;

    private bool IsLocalWindowsShortcut(int vk) =>
        vk is VK_LWIN or VK_RWIN
        || (vk == VK_TAB && IsAltHeld)
        || (vk == VK_ESCAPE && (IsAltHeld || IsCtrlHeld));
}
