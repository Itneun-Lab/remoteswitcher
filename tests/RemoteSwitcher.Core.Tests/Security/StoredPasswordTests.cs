using RemoteSwitcher.Core.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

public class StoredPasswordTests
{
    // Not a DPAPI blob of this user, like a password brought from another PC
    private const string Foreign = "Zm9yZWlnbiBjaXBoZXIgdGV4dA==";
    private readonly DpapiSecurityService _dpapi = new();

    [Fact]
    public void AfterEdit_UnreadablePasswordLeftAlone_KeepsTheStoredValue()
    {
        string shown = _dpapi.Decrypt(Foreign);

        Assert.True(StoredPassword.IsUnreadable(Foreign, shown));
        Assert.Equal(Foreign, StoredPassword.AfterEdit(Foreign, shown, shown, _dpapi));
    }

    [Fact]
    public void AfterEdit_NewPassword_IsEncrypted()
    {
        string stored = StoredPassword.AfterEdit(Foreign, "", "new-password", _dpapi);

        Assert.Equal("new-password", _dpapi.Decrypt(stored));
    }

    [Fact]
    public void AfterEdit_ReadablePasswordCleared_RemovesIt()
    {
        string stored = _dpapi.Encrypt("secret");

        Assert.Equal(string.Empty, StoredPassword.AfterEdit(stored, "secret", "", _dpapi));
    }

    [Fact]
    public void AfterEdit_NewHostWithoutPassword_StoresNothing()
    {
        Assert.Equal(string.Empty, StoredPassword.AfterEdit(null, "", "", _dpapi));
        Assert.False(StoredPassword.IsUnreadable(null, ""));
    }
}
