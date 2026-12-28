using System;
using System.Security.Cryptography;
using System.Text;

namespace RemoteSwitcher.Core.Security;

/// <summary>
/// AES-256-GCM 및 PBKDF2 기반의 마스터 비밀번호 암복호화 서비스
/// </summary>
public class MasterKeySecurityService : ISecurityService
{
    private const int SaltSizeBytes = 16;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int KeySizeBytes = 32; // AES-256
    private const int HashSizeBytes = 32; // SHA-256
    private const int Pbkdf2Iterations = 100_000;
    private const int MinPayloadSizeBytes = SaltSizeBytes + NonceSizeBytes + TagSizeBytes; // 44 bytes

    private readonly string _masterPassword;

    public MasterKeySecurityService(string masterPassword)
    {
        if (string.IsNullOrWhiteSpace(masterPassword))
        {
            throw new ArgumentException("Master password cannot be null or empty.", nameof(masterPassword));
        }

        _masterPassword = masterPassword;
    }

    /// <summary>
    /// 평문을 AES-256-GCM으로 암호화하여 Base64 인코딩된 문자열로 반환합니다.
    /// 패킷 포맷: Base64(Salt[16] + Nonce[12] + Tag[16] + CipherText[N])
    /// </summary>
    public string Encrypt(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        byte[] key = DeriveKey(_masterPassword, salt);

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSizeBytes];

        using (var aesGcm = new AesGcm(key, TagSizeBytes))
        {
            aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
        }

        byte[] payload = new byte[MinPayloadSizeBytes + cipherBytes.Length];
        Buffer.BlockCopy(salt, 0, payload, 0, SaltSizeBytes);
        Buffer.BlockCopy(nonce, 0, payload, SaltSizeBytes, NonceSizeBytes);
        Buffer.BlockCopy(tag, 0, payload, SaltSizeBytes + NonceSizeBytes, TagSizeBytes);
        Buffer.BlockCopy(cipherBytes, 0, payload, MinPayloadSizeBytes, cipherBytes.Length);

        return Convert.ToBase64String(payload);
    }

    /// <summary>
    /// Base64로 인코딩된 AES-256-GCM 암호문을 복호화하여 평문으로 반환합니다.
    /// 잘못된 비밀번호나 변조된 데이터일 경우 CryptographicException이 발생합니다.
    /// </summary>
    public string Decrypt(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText))
            return string.Empty;

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(cipherText);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Invalid ciphertext format.", ex);
        }

        if (payload.Length < MinPayloadSizeBytes)
        {
            throw new CryptographicException($"Payload length ({payload.Length}) is shorter than minimum required ({MinPayloadSizeBytes}).");
        }

        byte[] salt = new byte[SaltSizeBytes];
        byte[] nonce = new byte[NonceSizeBytes];
        byte[] tag = new byte[TagSizeBytes];
        int cipherBytesLength = payload.Length - MinPayloadSizeBytes;
        byte[] cipherBytes = new byte[cipherBytesLength];

        Buffer.BlockCopy(payload, 0, salt, 0, SaltSizeBytes);
        Buffer.BlockCopy(payload, SaltSizeBytes, nonce, 0, NonceSizeBytes);
        Buffer.BlockCopy(payload, SaltSizeBytes + NonceSizeBytes, tag, 0, TagSizeBytes);
        Buffer.BlockCopy(payload, MinPayloadSizeBytes, cipherBytes, 0, cipherBytesLength);

        byte[] key = DeriveKey(_masterPassword, salt);
        byte[] plainBytes = new byte[cipherBytesLength];

        using (var aesGcm = new AesGcm(key, TagSizeBytes))
        {
            aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);
        }

        return Encoding.UTF8.GetString(plainBytes);
    }

    /// <summary>
    /// 마스터 비밀번호 검증용 해시를 생성합니다. (PBKDF2 SHA-256 + 16바이트 Salt, 100,000회 반복)
    /// 반환 형식: Base64(Salt[16] + Hash[32])
    /// </summary>
    public static string GenerateVerificationHash(string masterPassword)
    {
        if (string.IsNullOrWhiteSpace(masterPassword))
        {
            throw new ArgumentException("Master password cannot be null or empty.", nameof(masterPassword));
        }

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(masterPassword),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            HashSizeBytes);

        byte[] payload = new byte[SaltSizeBytes + HashSizeBytes];
        Buffer.BlockCopy(salt, 0, payload, 0, SaltSizeBytes);
        Buffer.BlockCopy(hash, 0, payload, SaltSizeBytes, HashSizeBytes);

        return Convert.ToBase64String(payload);
    }

    /// <summary>
    /// 입력된 마스터 비밀번호가 검증용 해시와 일치하는지 확인합니다.
    /// </summary>
    public static bool VerifyPassword(string masterPassword, string verificationHash)
    {
        if (string.IsNullOrEmpty(masterPassword) || string.IsNullOrEmpty(verificationHash))
            return false;

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(verificationHash);
        }
        catch
        {
            return false;
        }

        if (payload.Length != SaltSizeBytes + HashSizeBytes)
            return false;

        byte[] salt = new byte[SaltSizeBytes];
        byte[] expectedHash = new byte[HashSizeBytes];

        Buffer.BlockCopy(payload, 0, salt, 0, SaltSizeBytes);
        Buffer.BlockCopy(payload, SaltSizeBytes, expectedHash, 0, HashSizeBytes);

        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(masterPassword),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            HashSizeBytes);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    private static byte[] DeriveKey(string password, byte[] salt)
    {
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);
    }
}
