using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AlarmReceiver.Security;

/// <summary>
/// Selbstsigniertes Erstzertifikat für HTTPS, je Installation beim ersten Start erzeugt (Datenverzeichnis, <c>https/</c>).
/// Browser zeigen dafür eine Zertifikatswarnung; für den Produktivbetrieb ein eigenes Zertifikat in
/// <c>Kestrel:Certificates:Default</c> hinterlegen, das dann Vorrang hat.
/// </summary>
public static class HttpsCertificate
{
    public const string FileName = "selbstsigniert.pfx";

    public static readonly TimeSpan Validity = TimeSpan.FromDays(365 * 50);

    public static X509Certificate2 LoadOrCreate(string dataDirectory)
    {
        var dir = Path.Combine(dataDirectory, "https");
        var path = Path.Combine(dir, FileName);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(dir);
            var pfx = Create(HostNames(), DateTimeOffset.UtcNow);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, pfx);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, path);
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, password: null);
    }

    /// <summary>Rechnername und, falls auflösbar, vollständiger Name (FQDN).</summary>
    private static string[] HostNames()
    {
        var host = Dns.GetHostName();
        try
        {
            return [host, Dns.GetHostEntry(host).HostName];
        }
        catch (System.Net.Sockets.SocketException)
        {
            return [host];
        }
    }

    /// <summary>Zertifikat für die Rechnernamen, localhost und die Loopback-Adressen als PKCS#12 ohne Passwort.</summary>
    public static byte[] Create(IReadOnlyList<string> hostNames, DateTimeOffset now)
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest($"CN={hostNames[0]}, O=AlarmReceiver (selbstsigniert)", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in hostNames.Append("localhost").Distinct(StringComparer.OrdinalIgnoreCase)) san.AddDnsName(name);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.Add(Validity));
        return cert.Export(X509ContentType.Pkcs12);
    }
}
