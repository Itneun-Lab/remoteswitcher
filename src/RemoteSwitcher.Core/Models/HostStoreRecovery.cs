namespace RemoteSwitcher.Core.Models;

/// <summary>What happened when the host file could not be parsed.</summary>
/// <param name="RestoredFromBackup">True: the last good backup was loaded. False: the list starts empty.</param>
/// <param name="CorruptCopyPath">Where the damaged file was kept; null when there was nothing to keep.</param>
public sealed record HostStoreRecovery(bool RestoredFromBackup, string? CorruptCopyPath);
