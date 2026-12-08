using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MacRunner.Core;

/// <summary>Certificates are recognised by the SHA-256 of the certificate itself, written as 64 hex characters.</summary>
public static class Fingerprints
{
    public const int Length = 64;

    public static string Of(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));

    /// <summary>Strips the separators people paste along with a fingerprint.</summary>
    public static string Normalize(string? value) =>
        new string((value ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    public static bool IsValid(string normalized) => normalized.Length == Length;

    /// <summary>A self-signed ECDSA certificate. Trust comes from pinning its fingerprint, not from who signed it.</summary>
    public static X509Certificate2 CreateSelfSigned(string commonName, IEnumerable<string> dnsNames, IEnumerable<System.Net.IPAddress> addresses, bool forServer, int validYears)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        // 1.3.6.1.5.5.7.3.1 = server authentication, .2 = client authentication.
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(forServer ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], false));

        var names = new SubjectAlternativeNameBuilder();
        bool any = false;
        foreach (string name in dnsNames.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)) { names.AddDnsName(name); any = true; }
        foreach (var address in addresses.Distinct()) { names.AddIpAddress(address); any = true; }
        if (any) request.CertificateExtensions.Add(names.Build());

        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(validYears));
    }
}
