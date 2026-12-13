using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SqlAgent.Test.Providers;

// Shared ephemeral certificate material for actual driver TLS fixtures.
// No machine trust store changes or validation callbacks.
internal sealed class TlsFixtureCertificates : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hsql-db-tls-" + Guid.NewGuid().ToString("N"));
    internal string TrustedRoot => Path.Combine(_directory, "root.pem");
    internal string WrongRoot => Path.Combine(_directory, "wrong-root.pem");
    internal string ServerCertificate => Path.Combine(_directory, "server.pem");
    internal string ServerKey => Path.Combine(_directory, "server.key");
    internal string ClientCertificate => Path.Combine(_directory, "client.pem");
    internal string ClientKey => Path.Combine(_directory, "client.key");

    internal TlsFixtureCertificates(bool includeClient = false)
    {
        Directory.CreateDirectory(_directory);
        try
        {
            using var rootKey = RSA.Create(2048);
            using var wrongKey = RSA.Create(2048);
            using var root = CreateRoot(rootKey, "HsSqlAgent fixture CA");
            using var wrongRoot = CreateRoot(wrongKey, "HsSqlAgent unrelated CA");
            File.WriteAllText(TrustedRoot, root.ExportCertificatePem());
            File.WriteAllText(WrongRoot, wrongRoot.ExportCertificatePem());
            CreateLeaf(root, "localhost", ServerCertificate, ServerKey, server: true);
            if (includeClient)
                CreateLeaf(root, "fixture client", ClientCertificate, ClientKey, server: false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void CreateLeaf(X509Certificate2 root, string name, string certificatePath, string keyPath, bool server)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, false));
        if (server)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            request.CertificateExtensions.Add(san.Build());
        }
        using var certificate = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(2), RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
        // Connector/NET's PEM validator expects an RSA key pair (PKCS#1).
        File.WriteAllText(keyPath, key.ExportRSAPrivateKeyPem());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static X509Certificate2 CreateRoot(RSA key, string name)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
