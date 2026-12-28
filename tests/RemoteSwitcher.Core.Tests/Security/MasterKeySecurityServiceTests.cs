using System;
using System.Security.Cryptography;
using RemoteSwitcher.Core.Security;
using Xunit;

namespace RemoteSwitcher.Core.Tests.Security;

public class MasterKeySecurityServiceTests
{
    private const string TestPassword = "MySecretMasterPassword!2026";
    private readonly MasterKeySecurityService _securityService = new(TestPassword);

    [Fact]
    public void EncryptAndDecrypt_ReturnsOriginalString()
    {
        string original = "P@ssw0rd!123_Secret_Data_Remote_Switcher";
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

    [Fact]
    public void Encrypt_SameTextMultipleTimes_ProducesDifferentCipherTexts()
    {
        string plainText = "ConsistentSecretData";
        string cipher1 = _securityService.Encrypt(plainText);
        string cipher2 = _securityService.Encrypt(plainText);

        Assert.NotEqual(cipher1, cipher2);

        Assert.Equal(plainText, _securityService.Decrypt(cipher1));
        Assert.Equal(plainText, _securityService.Decrypt(cipher2));
    }

    [Fact]
    public void Decrypt_WithWrongMasterPassword_ThrowsException()
    {
        string original = "ConfidentialServerPassword";
        string encrypted = _securityService.Encrypt(original);

        var wrongService = new MasterKeySecurityService("WrongPassword!999");

        Assert.ThrowsAny<CryptographicException>(() =>
        {
            wrongService.Decrypt(encrypted);
        });
    }

    [Fact]
    public void Decrypt_WithCorruptedData_ThrowsException()
    {
        string original = "ConfidentialServerPassword";
        string encrypted = _securityService.Encrypt(original);

        byte[] raw = Convert.FromBase64String(encrypted);
        // Tamper with ciphertext / tag bytes
        raw[^1] ^= 0xFF;
        string corrupted = Convert.ToBase64String(raw);

        Assert.ThrowsAny<CryptographicException>(() =>
        {
            _securityService.Decrypt(corrupted);
        });
    }

    [Fact]
    public void Decrypt_WithInvalidPayloadLength_ThrowsException()
    {
        // Payload shorter than salt(16) + nonce(12) + tag(16) = 44 bytes
        string invalidShortBase64 = Convert.ToBase64String(new byte[20]);

        Assert.ThrowsAny<CryptographicException>(() =>
        {
            _securityService.Decrypt(invalidShortBase64);
        });
    }

    [Fact]
    public void Constructor_NullOrEmptyPassword_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new MasterKeySecurityService(null!));
        Assert.Throws<ArgumentException>(() => new MasterKeySecurityService(string.Empty));
        Assert.Throws<ArgumentException>(() => new MasterKeySecurityService("   "));
    }

    [Fact]
    public void VerificationHash_ValidPassword_ReturnsTrue()
    {
        string password = "StrongMasterKey#2026";
        string hash = MasterKeySecurityService.GenerateVerificationHash(password);

        Assert.NotEmpty(hash);
        Assert.True(MasterKeySecurityService.VerifyPassword(password, hash));
    }

    [Fact]
    public void VerificationHash_InvalidPassword_ReturnsFalse()
    {
        string password = "StrongMasterKey#2026";
        string wrongPassword = "WrongMasterKey#2026";
        string hash = MasterKeySecurityService.GenerateVerificationHash(password);

        Assert.False(MasterKeySecurityService.VerifyPassword(wrongPassword, hash));
    }

    [Theory]
    [InlineData(null, "somehash")]
    [InlineData("", "somehash")]
    [InlineData("password", null)]
    [InlineData("password", "")]
    [InlineData("password", "invalid_base64_hash")]
    [InlineData("password", "c2hvcnQ=")] // base64 for "short" (< 48 bytes)
    public void VerifyPassword_InvalidInputs_ReturnsFalse(string? password, string? hash)
    {
        bool result = MasterKeySecurityService.VerifyPassword(password!, hash!);
        Assert.False(result);
    }
}
