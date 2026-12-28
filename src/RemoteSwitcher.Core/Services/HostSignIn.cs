using System;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Services;

/// <summary>
/// What an open session signs in with. A password typed for the session belongs to these, so it is dropped when
/// one of them changes and kept through other edits (renaming, moving to another group, re-importing the same host).
/// </summary>
public static class HostSignIn
{
    public static bool Changed(HostProfile before, HostProfile after) =>
        !string.Equals(before.Host, after.Host, StringComparison.OrdinalIgnoreCase)
        || before.Port != after.Port
        || before.AgentPort != after.AgentPort
        || !string.Equals(before.Username, after.Username, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(before.EncryptedPassword, after.EncryptedPassword, StringComparison.Ordinal);
}
