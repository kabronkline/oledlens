using System.Formats.Asn1;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OledLens.Services;

/// <summary>
/// Manages a per-user, non-exportable Windows CNG Local Calibration Root CA with critical X.509 Name Constraints
/// (restricting trust strictly to localhost/.local and private LAN/USB subnets) plus short-lived Kestrel leaf certs.
/// Private keys never leave the Windows DPAPI-protected CNG Key Storage Provider.
/// </summary>
public sealed class LocalCertificateAuthorityService
{
    public const string CaSubjectCommonName = "OledLens Local Calibration CA";
    public const string CaSubjectName = "CN=OledLens Local Calibration CA, O=OledLens Local Only";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string NameConstraintsOid = "2.5.29.30";

    private readonly string _caKeyName;
    private readonly string _leafKeyName;
    private readonly string _certDirectory;
    private readonly string _caCerPath;

    public string CaCerPath => _caCerPath;

    public LocalCertificateAuthorityService(string? keyPrefix = null, string? certDirectory = null)
    {
        string prefix = string.IsNullOrWhiteSpace(keyPrefix) ? "OledLens-Local" : keyPrefix.Trim();
        _caKeyName = $"{prefix}-CA-v1";
        _leafKeyName = $"{prefix}-Leaf-v1";

        _certDirectory = certDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OledLens",
            "certs");
        _caCerPath = Path.Combine(_certDirectory, "OledLens-Local-CA.cer");
    }

    /// <summary>
    /// Returns the public Root CA certificate, creating the non-exportable CNG CA key & cert if missing or expired.
    /// </summary>
    public X509Certificate2 EnsureCaExists()
    {
        Directory.CreateDirectory(_certDirectory);

        if (File.Exists(_caCerPath) && CngKey.Exists(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            try
            {
                byte[] existingBytes = File.ReadAllBytes(_caCerPath);
                X509Certificate2 existing = X509CertificateLoader.LoadCertificate(existingBytes);
                if (existing.NotAfter > DateTime.UtcNow.AddDays(30) &&
                    string.Equals(existing.Subject, CaSubjectName, StringComparison.Ordinal))
                {
                    return existing;
                }
                existing.Dispose();
            }
            catch
            {
                // Regenerate corrupt/unreadable public cert below.
            }
        }

        // Remove any prior key cleanly and generate a fresh non-exportable ECDSA P-256 CNG Root CA key
        TryDeleteCngKey(_caKeyName);

        var cngParams = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            ExportPolicy = CngExportPolicies.None, // Strictly non-exportable (DPAPI user-scoped KSP)
            KeyUsage = CngKeyUsages.Signing,
            KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey
        };

        using CngKey caKey = CngKey.Create(CngAlgorithm.ECDsaP256, _caKeyName, cngParams);
        using var caEcdsa = new ECDsaCng(caKey);

        var req = new CertificateRequest(CaSubjectName, caEcdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: true,
            pathLengthConstraint: 0,
            critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(ServerAuthOid)],
            critical: false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));
        req.CertificateExtensions.Add(new X509Extension(
            new Oid(NameConstraintsOid, "Name Constraints"),
            EncodePrivateNetworkNameConstraintsDer(),
            critical: true));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 selfSigned = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));

        // Write strictly PUBLIC DER bytes to disk (zero private key ever touches disk)
        byte[] publicRaw = selfSigned.RawData;
        File.WriteAllBytes(_caCerPath, publicRaw);

        return X509CertificateLoader.LoadCertificate(publicRaw);
    }

    /// <summary>
    /// Creates a short-lived (7-day) TLS server certificate backed by a non-exportable Windows CNG leaf key,
    /// signed by our non-exportable CNG CA key. Public/non-private IP addresses are automatically rejected.
    /// </summary>
    public (X509Certificate2 ServerCertWithCngKey, X509Certificate2 CaPublicCert) CreateLeafServerCertificate(IEnumerable<IPAddress> ips)
    {
        X509Certificate2 caPublic = EnsureCaExists();

        using CngKey caKey = CngKey.Open(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var caEcdsa = new ECDsaCng(caKey);
        using X509Certificate2 caWithKey = caPublic.CopyWithPrivateKey(caEcdsa);

        TryDeleteCngKey(_leafKeyName);
        var leafCngParams = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            ExportPolicy = CngExportPolicies.None, // Strictly non-exportable
            KeyUsage = CngKeyUsages.AllUsages,
            KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey
        };

        using CngKey leafKey = CngKey.Create(CngAlgorithm.ECDsaP256, _leafKeyName, leafCngParams);
        using var leafEcdsa = new ECDsaCng(leafKey);

        var req = new CertificateRequest("CN=localhost", leafEcdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        X509SubjectKeyIdentifierExtension? caSki = caPublic.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault();
        if (caSki is not null)
        {
            req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(caSki));
        }

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (IPAddress ip in ips.Distinct())
        {
            if (IsPermittedLocalIpv4(ip))
            {
                san.AddIpAddress(ip);
            }
        }
        req.CertificateExtensions.Add(san.Build());

        byte[] serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F; // positive ASN.1 integer

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 leafPublic = req.Create(caWithKey, now.AddMinutes(-5), now.AddDays(7), serial);
        X509Certificate2 leafWithCng = leafPublic.CopyWithPrivateKey(leafEcdsa);

        return (leafWithCng, caPublic);
    }

    public bool IsCaTrustedInWindowsStore()
    {
        if (!File.Exists(_caCerPath) || !CngKey.Exists(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            return false;
        }

        try
        {
            using X509Certificate2 caPublic = X509CertificateLoader.LoadCertificateFromFile(_caCerPath);
            string thumb = caPublic.Thumbprint;

            foreach (StoreLocation loc in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                using var store = new X509Store(StoreName.Root, loc);
                store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, thumb, validOnly: false).Count > 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore store probe errors.
        }

        return false;
    }

    public bool InstallCaIntoWindowsStore(out string message)
    {
        try
        {
            using X509Certificate2 caPublic = EnsureCaExists();
            if (IsCaTrustedInWindowsStore())
            {
                message = "OledLens Local CA is already trusted in Windows Root store (CNG non-exportable).";
                return true;
            }

            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(caPublic);

            message = "Installed OledLens Local CA into Windows CurrentUser Root store (CNG non-exportable · LAN-only).";
            return true;
        }
        catch (CryptographicException ex)
        {
            message = $"Windows Root CA install was cancelled or denied: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            message = $"Failed to install Local CA: {ex.Message}";
            return false;
        }
    }

    public bool UninstallCaAndDestroyKeys(out string message)
    {
        int removedCount = 0;

        foreach (StoreLocation loc in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.Root, loc);
                store.Open(OpenFlags.ReadWrite);
                var matches = store.Certificates
                    .Where(c => c.Subject.Contains(CaSubjectCommonName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (X509Certificate2 cert in matches)
                {
                    store.Remove(cert);
                    removedCount++;
                    cert.Dispose();
                }
            }
            catch
            {
                // LocalMachine requires elevation; CurrentUser succeeds for normal users.
            }
        }

        DeleteKeysOnly();

        try
        {
            if (Directory.Exists(_certDirectory))
            {
                Directory.Delete(_certDirectory, recursive: true);
            }
        }
        catch
        {
            // Ignore locked directory edge cases.
        }

        message = removedCount > 0
            ? $"Removed {removedCount} OledLens Local CA certificate(s) from Windows Root store and destroyed CNG private keys."
            : "Destroyed OledLens CNG private keys and local cert cache (none left in Windows Root store).";
        return true;
    }

    internal void DeleteKeysOnly()
    {
        TryDeleteCngKey(_leafKeyName);
        TryDeleteCngKey(_caKeyName);
    }

    public string BuildAppleMobileConfigXml()
    {
        using X509Certificate2 caPublic = EnsureCaExists();
        string certB64 = Convert.ToBase64String(caPublic.RawData, Base64FormattingOptions.InsertLineBreaks);
        string safeCn = SecurityElement.Escape(CaSubjectCommonName) ?? CaSubjectCommonName;

        return $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>PayloadContent</key>
  <array>
    <dict>
      <key>PayloadCertificateFileName</key>
      <string>OledLens-Local-CA.cer</string>
      <key>PayloadContent</key>
      <data>
{certB64}
      </data>
      <key>PayloadDescription</key>
      <string>Trusts your PC's non-exportable OledLens Local Calibration CA for LAN/USB HTTPS camera access (Name-Constrained to local subnets only).</string>
      <key>PayloadDisplayName</key>
      <string>{safeCn}</string>
      <key>PayloadIdentifier</key>
      <string>com.kabronkline.oledlens.ca.cert</string>
      <key>PayloadType</key>
      <string>com.apple.security.root</string>
      <key>PayloadUUID</key>
      <string>8C47163E-3C10-4D62-A2B7-9B25A1E3D801</string>
      <key>PayloadVersion</key>
      <integer>1</integer>
    </dict>
  </array>
  <key>PayloadDescription</key>
  <string>Temporary LAN-only HTTPS trust for OledLens Guided iPhone Camera HUD. Safe to remove in Settings after calibration.</string>
  <key>PayloadDisplayName</key>
  <string>OledLens Local Calibration CA</string>
  <key>PayloadIdentifier</key>
  <string>com.kabronkline.oledlens.ca.profile</string>
  <key>PayloadRemovalDisallowed</key>
  <false/>
  <key>PayloadType</key>
  <string>Configuration</string>
  <key>PayloadUUID</key>
  <string>D18D40F2-E195-4A89-9D71-C45A817E43B2</string>
  <key>PayloadVersion</key>
  <integer>1</integer>
</dict>
</plist>
""";
    }

    internal X509Certificate2 SignCustomLeafForTests(string dnsOrIpName, bool isIp)
    {
        X509Certificate2 caPublic = EnsureCaExists();
        using CngKey caKey = CngKey.Open(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var caEcdsa = new ECDsaCng(caKey);
        using X509Certificate2 caWithKey = caPublic.CopyWithPrivateKey(caEcdsa);

        using ECDsa tempLeaf = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={dnsOrIpName}", tempLeaf, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));
        X509SubjectKeyIdentifierExtension? caSki = caPublic.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault();
        if (caSki is not null)
        {
            req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(caSki));
        }

        var san = new SubjectAlternativeNameBuilder();
        if (isIp) san.AddIpAddress(IPAddress.Parse(dnsOrIpName));
        else san.AddDnsName(dnsOrIpName);
        req.CertificateExtensions.Add(san.Build());

        byte[] serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        X509Certificate2 leaf = req.Create(caWithKey, now.AddMinutes(-5), now.AddDays(1), serial);
        caPublic.Dispose();
        return leaf;
    }

    internal CngExportPolicies GetCaKeyExportPolicy()
    {
        using CngKey key = CngKey.Open(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        return key.ExportPolicy;
    }

    internal ECDsaCng OpenCaPrivateKeyForTest()
    {
        CngKey key = CngKey.Open(_caKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        return new ECDsaCng(key);
    }

    public static bool IsPermittedLocalIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 127) return true;                             // 127.0.0.0/8 Loopback
        if (b[0] == 10) return true;                              // 10.0.0.0/8 Private
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12 (incl. Apple USB 172.20.10.x)
        if (b[0] == 192 && b[1] == 168) return true;              // 192.168.0.0/16 Private LAN
        if (b[0] == 169 && b[1] == 254) return true;              // 169.254.0.0/16 Link-local
        return false;
    }

    private static byte[] EncodePrivateNetworkNameConstraintsDer()
    {
        // RFC 5280 Section 4.2.1.10 NameConstraints (IMPLICIT TAGS):
        // NameConstraints ::= SEQUENCE { permittedSubtrees [0] GeneralSubtrees OPTIONAL }
        // GeneralSubtrees ::= SEQUENCE SIZE (1..MAX) OF GeneralSubtree
        // GeneralSubtree  ::= SEQUENCE { base GeneralName }
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                WriteDnsSubtree(writer, "localhost");
                WriteDnsSubtree(writer, ".local");

                WriteIpv4CidrSubtree(writer, [127, 0, 0, 0], [255, 0, 0, 0]);
                WriteIpv4CidrSubtree(writer, [10, 0, 0, 0], [255, 0, 0, 0]);
                WriteIpv4CidrSubtree(writer, [172, 16, 0, 0], [255, 240, 0, 0]);
                WriteIpv4CidrSubtree(writer, [192, 168, 0, 0], [255, 255, 0, 0]);
                WriteIpv4CidrSubtree(writer, [169, 254, 0, 0], [255, 255, 0, 0]);
            }
        }
        return writer.Encode();
    }

    private static void WriteDnsSubtree(AsnWriter writer, string dnsName)
    {
        using (writer.PushSequence())
        {
            writer.WriteCharacterString(
                UniversalTagNumber.IA5String,
                dnsName,
                new Asn1Tag(TagClass.ContextSpecific, 2));
        }
    }

    private static void WriteIpv4CidrSubtree(AsnWriter writer, byte[] network, byte[] mask)
    {
        byte[] octets =
        [
            network[0], network[1], network[2], network[3],
            mask[0], mask[1], mask[2], mask[3]
        ];
        using (writer.PushSequence())
        {
            writer.WriteOctetString(octets, new Asn1Tag(TagClass.ContextSpecific, 7));
        }
    }

    private static void TryDeleteCngKey(string keyName)
    {
        try
        {
            if (CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
            {
                using CngKey existing = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                existing.Delete();
            }
        }
        catch
        {
            // Ignore cleanup errors if key handle is already gone.
        }
    }
}
