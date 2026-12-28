using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteSwitcher.Protocol.Client;

public static class CertificatePinning
{
    /// <summary>SHA-256 of the DER certificate, upper-case hex.</summary>
    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    public static bool Matches(string? pinned, string actual) =>
        string.Equals(pinned?.Replace(":", "").Trim(), actual, StringComparison.OrdinalIgnoreCase);

    /// <summary>"AB:CD:…" groups for display.</summary>
    public static string Format(string fingerprint) =>
        string.Join(":", Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2)));
}
