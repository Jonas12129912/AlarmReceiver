using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;

namespace AlarmReceiver.Security;

/// <summary>
/// Schutz des Data-Protection-Schlüsselrings außerhalb von Windows (dort DPAPI). Der Schlüsselordner ist immer nur für
/// den Dienstbenutzer zugänglich (0700). Ist ein Zertifikat mit privatem Schlüssel vorhanden, werden neue Schlüssel
/// zusätzlich damit verschlüsselt: Pfad aus <c>AlarmReceiver:KeyCertificate</c> oder die systemd-Credential
/// <c>alarmreceiver-keyring.pfx</c> (<c>$CREDENTIALS_DIRECTORY</c>, siehe deploy/linux).
/// </summary>
public static class KeyRingProtection
{
    public const string CredentialName = "alarmreceiver-keyring.pfx";

    [UnsupportedOSPlatform("windows")]
    public static void Configure(IDataProtectionBuilder dataProtection, DirectoryInfo keyDirectory, IConfiguration configuration)
    {
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(keyDirectory.FullName, OwnerOnly);
        File.SetUnixFileMode(keyDirectory.FullName, OwnerOnly);

        var cert = LoadCertificate(configuration);
        CheckReadable(keyDirectory, cert);
        if (cert is null) return;

        // Entschlüsseln ausdrücklich mit diesem Zertifikat – unter Linux gibt es keinen Zertifikatspeicher,
        // in dem die Data Protection es sonst über den Fingerabdruck fände.
        dataProtection.ProtectKeysWithCertificate(cert).UnprotectKeysWithAnyCertificate(cert);
    }

    private static X509Certificate2? LoadCertificate(IConfiguration configuration)
    {
        var path = configuration["AlarmReceiver:KeyCertificate"];
        if (string.IsNullOrWhiteSpace(path))
        {
            if (Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY") is not { Length: > 0 } credentials) return null;
            path = Path.Combine(credentials, CredentialName);
            if (!File.Exists(path)) return null;
        }
        else if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Zertifikat für den Schlüsselring nicht gefunden: {path}");
        }

        var cert = X509CertificateLoader.LoadPkcs12FromFile(path, configuration["AlarmReceiver:KeyCertificatePassword"]);
        if (!cert.HasPrivateKey)
            throw new InvalidOperationException($"Zertifikat für den Schlüsselring enthält keinen privaten Schlüssel: {path}");
        return cert;
    }

    /// <summary>
    /// Bricht den Start ab, wenn verschlüsselte Schlüssel ohne das passende Zertifikat vorliegen. Die Data Protection
    /// würde sonst still einen neuen Schlüssel anlegen, und gespeicherte AES-Schlüssel und SMTP-Passwort wären unlesbar.
    /// </summary>
    private static void CheckReadable(DirectoryInfo keyDirectory, X509Certificate2? cert)
    {
        var expected = cert is null ? null : Convert.ToBase64String(cert.RawData);
        foreach (var file in keyDirectory.EnumerateFiles("key-*.xml"))
        {
            var xml = XDocument.Load(file.FullName);
            if (!xml.Descendants().Any(e => e.Name.LocalName == "encryptedSecret")) continue;
            var certs = xml.Descendants().Where(e => e.Name.LocalName == "X509Certificate").Select(e => e.Value.Trim());
            if (expected is not null && certs.Contains(expected)) continue;
            throw new InvalidOperationException(expected is null
                ? $"Schlüsselring {keyDirectory.FullName} ist mit einem Zertifikat verschlüsselt, es ist aber keines eingerichtet " +
                  $"(systemd-Credential {CredentialName} oder AlarmReceiver:KeyCertificate)."
                : $"Schlüssel {file.Name} ist mit einem anderen Zertifikat verschlüsselt als dem eingerichteten.");
        }
    }
}
