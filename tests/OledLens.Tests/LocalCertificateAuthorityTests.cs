using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class LocalCertificateAuthorityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly LocalCertificateAuthorityService _ca;

    public LocalCertificateAuthorityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OledLensCaTests", Guid.NewGuid().ToString("N"));
        string prefix = $"OledLens-T-{Guid.NewGuid().ToString("N")[..10]}";
        _ca = new LocalCertificateAuthorityService(prefix, _tempDir);
    }

    [Fact]
    public void CaKey_IsNonExportableWindowsCngAndCannotExportPrivateKey()
    {
        using X509Certificate2 caPublic = _ca.EnsureCaExists();
        Assert.False(caPublic.HasPrivateKey);
        Assert.Equal(CngExportPolicies.None, _ca.GetCaKeyExportPolicy());

        using ECDsaCng key = _ca.OpenCaPrivateKeyForTest();
        Assert.ThrowsAny<CryptographicException>(() => key.ExportECPrivateKey());
        Assert.ThrowsAny<CryptographicException>(() => key.ExportPkcs8PrivateKey());
    }

    [Fact]
    public void NameConstraints_AllowsPrivateLanAndUsbIps_AndRejectsPublicDomainsAndIps()
    {
        var (leaf, caPublic) = _ca.CreateLeafServerCertificate(
        [
            IPAddress.Parse("192.168.68.66"),
            IPAddress.Parse("172.20.10.9"),
            IPAddress.Parse("8.8.8.8") // Public IP should be filtered from SAN
        ]);

        using (leaf)
        using (caPublic)
        {
            Assert.True(leaf.HasPrivateKey);

            using var goodChain = BuildCustomChain(caPublic);
            bool goodValid = goodChain.Build(leaf);
            Assert.True(goodValid, string.Join("; ", goodChain.ChainStatus.Select(s => $"{s.Status}: {s.StatusInformation}")));

            // Leaf cert forged for a public internet domain must be rejected by Name Constraints
            using X509Certificate2 forgedDomain = _ca.SignCustomLeafForTests("google.com", isIp: false);
            using var badDomainChain = BuildCustomChain(caPublic);
            Assert.False(badDomainChain.Build(forgedDomain));
            Assert.Contains(badDomainChain.ChainStatus, s => s.Status.HasFlag(X509ChainStatusFlags.HasNotPermittedNameConstraint));

            // Leaf cert forged for a public IP address must also be rejected by Name Constraints
            using X509Certificate2 forgedIp = _ca.SignCustomLeafForTests("8.8.8.8", isIp: true);
            using var badIpChain = BuildCustomChain(caPublic);
            Assert.False(badIpChain.Build(forgedIp));
            Assert.Contains(badIpChain.ChainStatus, s => s.Status.HasFlag(X509ChainStatusFlags.HasNotPermittedNameConstraint));
        }
    }

    [Fact]
    public void BuildAppleMobileConfigXml_ContainsOnlyPublicCertAndNoPrivateKey()
    {
        using X509Certificate2 caPublic = _ca.EnsureCaExists();
        string xml = _ca.BuildAppleMobileConfigXml();

        string normalizedXml = xml.Replace("\r", string.Empty).Replace("\n", string.Empty);
        string expectedB64 = Convert.ToBase64String(caPublic.RawData);

        Assert.Contains(expectedB64, normalizedXml);
        Assert.Contains("com.apple.security.root", xml);
        Assert.DoesNotContain("PRIVATE KEY", xml, StringComparison.OrdinalIgnoreCase);
    }

    private static X509Chain BuildCustomChain(X509Certificate2 customRoot)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(customRoot);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain;
    }

    public void Dispose()
    {
        _ca.DeleteKeysOnly();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
