using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AlarmReceiver.Security;

/// <summary>
/// Rechte des Datenverzeichnisses unter Windows. Unter <c>%ProgramData%</c> erben neue Ordner Lese- und Anlegerechte
/// für alle Benutzer; damit wären Datenbank, HTTPS-Schlüssel und der (nur maschinenweit per DPAPI geschützte)
/// Schlüsselring für jeden angemeldeten Benutzer lesbar. Das Verzeichnis erhält deshalb eigene, nicht geerbte Rechte:
/// nur SYSTEM, Administratoren und das Konto des Dienstes, vererbt an alle Dateien und Unterordner.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DataDirectoryAcl
{
    /// <returns>Fehlermeldung, wenn die Rechte nicht gesetzt werden konnten, sonst null.</returns>
    public static string? Restrict(string dataDirectory)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags All = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            SecurityIdentifier[] owners =
            [
                new(WellKnownSidType.LocalSystemSid, null),
                new(WellKnownSidType.BuiltinAdministratorsSid, null),
                WindowsIdentity.GetCurrent().User!,
            ];
            foreach (var sid in owners.Distinct())
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, All, PropagationFlags.None, AccessControlType.Allow));

            // Vorhandene Dateien mit geerbten Rechten übernehmen die neuen Rechte automatisch.
            new DirectoryInfo(dataDirectory).SetAccessControl(security);
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException or IOException)
        {
            return $"Rechte des Datenverzeichnisses {dataDirectory} konnten nicht eingeschränkt werden: {ex.Message}";
        }
    }
}
