namespace RemoteSwitcher.Protocol.Files;

/// <summary>
/// Which PC copied last. Ctrl+V in a live tab pastes this PC's copied files only while they are the newest
/// copy; once something is copied or cut on the remote PC, Ctrl+V is the remote PC's own paste again until
/// the user copies something new on this PC.
/// Local clipboard changes are identified by the Windows clipboard sequence number, so copying the same
/// files again on this PC still counts as a new copy.
/// </summary>
public sealed class ClipboardRecency
{
    private uint _seenLocal;
    private uint _localAtRemoteCopy;

    public bool RemoteIsNewer { get; private set; }

    /// <summary>The local clipboard was looked at. <paramref name="ownWrite"/>: content we put there from the remote PC.</summary>
    public void LocalObserved(uint sequence, bool ownWrite)
    {
        if (sequence != _seenLocal && !ownWrite) RemoteIsNewer = false;
        _seenLocal = sequence;
    }

    /// <summary>Something was copied or cut on the remote PC.</summary>
    public void RemoteCopied(uint localSequence)
    {
        RemoteIsNewer = true;
        _localAtRemoteCopy = localSequence;
    }

    /// <summary>
    /// For a remote copy that waited while the tab was in the background: false when this PC's clipboard
    /// changed after it (the later local copy wins, the remote one is dropped).
    /// </summary>
    public bool RemoteCopyStillNewest(uint localSequence) => localSequence == _localAtRemoteCopy;
}
