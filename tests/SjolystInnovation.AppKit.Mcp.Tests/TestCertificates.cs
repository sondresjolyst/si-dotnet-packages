using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>Self-signed RSA certificates as base64 PFX strings, the form the options take.</summary>
internal static class TestCertificates
{
    public static string Signing { get; } = Create("CN=AppKit MCP test signing", X509KeyUsageFlags.DigitalSignature, withPrivateKey: true);

    public static string Encryption { get; } = Create("CN=AppKit MCP test encryption", X509KeyUsageFlags.KeyEncipherment, withPrivateKey: true);

    public static string PublicOnly { get; } = Create("CN=AppKit MCP test public", X509KeyUsageFlags.KeyEncipherment, withPrivateKey: false);

    private static string Create(string subject, X509KeyUsageFlags usage, bool withPrivateKey)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var bytes = withPrivateKey
            ? certificate.Export(X509ContentType.Pkcs12)
            : certificate.Export(X509ContentType.Cert);
        return Convert.ToBase64String(bytes);
    }
}
