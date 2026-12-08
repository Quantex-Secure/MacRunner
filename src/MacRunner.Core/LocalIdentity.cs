using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MacRunner.Core;

/// <summary>
/// A machine's own certificate and key, made on first use and kept as two PEM files that only the owning account
/// can read. Used by the agent as its TLS certificate and by the PC as its login.
/// </summary>
public static class LocalIdentity
{
    private const int ValidYears = 5;

    public static X509Certificate2 LoadOrCreate(string folder, string baseName, string commonName, bool forServer)
    {
        string certificatePath = Path.Combine(folder, baseName + ".crt.pem"), keyPath = Path.Combine(folder, baseName + ".key.pem");
        if (!File.Exists(certificatePath) || !File.Exists(keyPath))
        {
            CreatePrivateFolder(folder);
            using var made = Fingerprints.CreateSelfSigned(commonName, [Environment.MachineName, "localhost"],
                [IPAddress.Loopback, IPAddress.IPv6Loopback], forServer, ValidYears);
            using var key = made.GetECDsaPrivateKey()!;
            WritePrivateFile(keyPath, key.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(certificatePath, made.ExportCertificatePem());
        }

        using var fromPem = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
        // A key read from PEM is not usable for TLS on every platform; a round trip through PKCS#12 makes it so.
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return X509CertificateLoader.LoadPkcs12(fromPem.Export(X509ContentType.Pkcs12, password), password);
    }

    /// <summary>On Windows the account's profile folders are already private to it.</summary>
    public static void CreatePrivateFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Writes a file that only the owning account can read.</summary>
    public static void WritePrivateFile(string path, string content)
    {
        if (OperatingSystem.IsWindows()) { File.WriteAllText(path, content); return; }
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using var writer = new StreamWriter(path, options);
        writer.Write(content);
    }
}
