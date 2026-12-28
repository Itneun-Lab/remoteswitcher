namespace RemoteSwitcher.Core.Security;

/// <summary>Keeps a stored password intact while its host is edited.</summary>
public static class StoredPassword
{
    /// <summary>True when there is a stored password that this PC or account cannot decrypt.</summary>
    public static bool IsUnreadable(string? stored, string decrypted) =>
        !string.IsNullOrEmpty(stored) && string.IsNullOrEmpty(decrypted);

    /// <summary>
    /// The value to store after an edit. An untouched password keeps its stored form: one that cannot be decrypted
    /// here shows as empty, and encrypting that would throw the original away.
    /// </summary>
    public static string AfterEdit(string? stored, string whenOpened, string entered, ISecurityService securityService) =>
        entered == whenOpened ? stored ?? string.Empty : securityService.Encrypt(entered);
}
