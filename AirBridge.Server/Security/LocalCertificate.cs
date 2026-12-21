using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AirBridge.Server.Security;

/// <summary>
/// Optional HTTPS: a self-signed certificate created on this computer the first time HTTPS is turned
/// on. Its private key never leaves the computer; the file is stored encrypted for the current user
/// (DPAPI on Windows, see <see cref="PlatformDataProtection"/>). Phones are asked to check the
/// fingerprint shown in Settings before trusting it.
/// </summary>
public static class LocalCertificate
{
    const string FileName = "https-certificate.bin";

    public static X509Certificate2 LoadOrCreate(string dataDir, IDataProtection protection, IEnumerable<string> addresses)
    {
        var path = Path.Combine(dataDir, FileName);
        var wanted = addresses.Where(a => IPAddress.TryParse(a, out _)).Distinct().ToList();
        if (File.Exists(path) && protection.Unprotect(File.ReadAllBytes(path)) is { } pfx)
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
                CryptographicOperations.ZeroMemory(pfx);
                // Reuse while valid and it still names every current address (the fingerprint stays stable).
                if (existing.NotAfter > DateTime.Now.AddDays(30) && wanted.All(a => Names(existing).Contains(a))) return existing;
                wanted = wanted.Union(Names(existing).Where(n => IPAddress.TryParse(n, out _))).ToList();
                existing.Dispose();
            }
            catch (CryptographicException) { }
        }
        var cert = Create(wanted);
        var bytes = cert.Export(X509ContentType.Pkcs12);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, protection.Protect(bytes));
        File.Move(tmp, path, true);
        CryptographicOperations.ZeroMemory(bytes);
        return cert;
    }

    public static void Delete(string dataDir)
    {
        try { File.Delete(Path.Combine(dataDir, FileName)); } catch (IOException) { }
    }

    static X509Certificate2 Create(IEnumerable<string> addresses)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=AirBridge (this computer)", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("airbridge.local");
        foreach (var a in addresses) san.AddIpAddress(IPAddress.Parse(a));
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var cert = req.CreateSelfSigned(now, now.AddDays(397)); // Apple's maximum lifetime for TLS server certificates
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    static HashSet<string> Names(X509Certificate2 cert)
    {
        var set = new HashSet<string>();
        foreach (var ext in cert.Extensions)
            if (ext is X509SubjectAlternativeNameExtension san)
            {
                foreach (var ip in san.EnumerateIPAddresses()) set.Add(ip.ToString());
                foreach (var dns in san.EnumerateDnsNames()) set.Add(dns);
            }
        return set;
    }

    /// <summary>SHA-256 of the certificate, grouped for reading aloud: "AB:12:…".</summary>
    public static string Fingerprint(X509Certificate2 cert) =>
        string.Join(":", SHA256.HashData(cert.RawData).Select(b => b.ToString("X2")));
}
