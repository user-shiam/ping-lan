using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ping.Core;

internal static class Identity
{
    private static X509KeyStorageFlags StorageFlags => X509KeyStorageFlags.Exportable | (OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
    public static string Fingerprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
    public static async Task<X509Certificate2> LoadAsync(ISecretStore secrets)
    {
        var stored = await secrets.ReadAsync("identity");
        if (stored is not null) return X509CertificateLoader.LoadPkcs12(stored, null, StorageFlags);
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=Ping Device", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var usages = new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        stored = generated.Export(X509ContentType.Pfx);
        await secrets.WriteAsync("identity", stored);
        return X509CertificateLoader.LoadPkcs12(stored, null, StorageFlags);
    }
}
