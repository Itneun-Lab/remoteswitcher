using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteSwitcher.Agent.Server;

/// <summary>
/// The agent's TLS identity: a self-signed certificate created on first run. Clients pin its fingerprint.
/// The PFX password is random and DPAPI-protected next to it (machine scope for the service).
/// </summary>
public static class CertificateStore
{
    private const string PfxName = "agent.pfx";
    private const string SecretName = "agent.pfx.key";

    /// <summary>
    /// Loads the service's certificate without ever creating one (null when there is none yet), for anyone but the
    /// service: only from files that SYSTEM or Administrators own, that nobody else may write and no link leads to.
    /// </summary>
    public static X509Certificate2? TryLoadTrusted(string directory, bool machineWide)
    {
        byte[]? pfx = DataDirectorySecurity.ReadTrusted(directory, PfxName);
        byte[]? secret = DataDirectorySecurity.ReadTrusted(directory, SecretName);
        if (pfx == null || secret == null) return null;

        var scope = machineWide ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
        var keyFlags = machineWide ? X509KeyStorageFlags.MachineKeySet : X509KeyStorageFlags.UserKeySet;
        try
        {
            string password = Convert.ToBase64String(ProtectedData.Unprotect(secret, null, scope));
            return new X509Certificate2(pfx, password, keyFlags);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static X509Certificate2 LoadOrCreate(string directory, bool machineWide)
    {
        Directory.CreateDirectory(directory);
        string pfxPath = Path.Combine(directory, PfxName);
        string secretPath = Path.Combine(directory, SecretName);
        var scope = machineWide ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
        var keyFlags = machineWide ? X509KeyStorageFlags.MachineKeySet : X509KeyStorageFlags.UserKeySet;

        if (File.Exists(pfxPath) && File.Exists(secretPath))
        {
            try
            {
                string password = Convert.ToBase64String(ProtectedData.Unprotect(File.ReadAllBytes(secretPath), null, scope));
                return new X509Certificate2(pfxPath, password, keyFlags);
            }
            catch (CryptographicException)
            {
                // Unreadable (copied from another machine, corrupted): make a new identity; clients will see a new fingerprint
            }
        }

        byte[] secret = RandomNumberGenerator.GetBytes(32);
        string newPassword = Convert.ToBase64String(secret);

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=RemoteSwitcher Agent ({Environment.MachineName})", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));

        File.WriteAllBytes(pfxPath, created.Export(X509ContentType.Pfx, newPassword));
        File.WriteAllBytes(secretPath, ProtectedData.Protect(secret, null, scope));

        // SChannel needs a key loaded from a PFX, not the ephemeral key of CreateSelfSigned
        return new X509Certificate2(pfxPath, newPassword, keyFlags);
    }
}
