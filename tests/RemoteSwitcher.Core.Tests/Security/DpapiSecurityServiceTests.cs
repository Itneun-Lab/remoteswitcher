using RemoteSwitcher.Core.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

public class DpapiSecurityServiceTests
{
    private readonly IDpapiSecurityService _securityService = new DpapiSecurityService();

    [Fact]
    public void EncryptAndDecrypt_ReturnsOriginalString()
    {
        string original = "P@ssw0rd!123_Secret";
        string encrypted = _securityService.Encrypt(original);

        Assert.NotEmpty(encrypted);
        Assert.NotEqual(original, encrypted);

        string decrypted = _securityService.Decrypt(encrypted);
        Assert.Equal(original, decrypted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Encrypt_EmptyOrNull_ReturnsEmptyString(string? input)
    {
        string result = _securityService.Encrypt(input!);
        Assert.Equal(string.Empty, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Decrypt_EmptyOrNull_ReturnsEmptyString(string? input)
    {
        string result = _securityService.Decrypt(input!);
        Assert.Equal(string.Empty, result);
    }
}
