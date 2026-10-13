using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlarmReceiver.Core.Data;

public static class DatabaseInitializer
{
    /// <summary>
    /// Führt Migrationen aus und legt Grunddaten an (Administrator, Empfangsports, Dashboard). Stehen Migrationen für eine
    /// bestehende Datenbank an, wird diese vorher nach <paramref name="backupDirectory"/> gesichert.
    /// </summary>
    public static async Task InitializeAsync(IDbContextFactory<AlarmDbContext> factory, UserService users,
        string initialAdminPassword, ILogger logger, string? backupDirectory = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (backupDirectory is not null) await BackupBeforeMigrationAsync(db, backupDirectory, logger, ct);
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);

        if (!await db.Users.AnyAsync(ct))
        {
            var admin = new AppUser
            {
                UserName = "admin",
                DisplayName = "Administrator",
                Role = UserRole.Administrator,
                CreatedUtc = DateTime.UtcNow,
                // Das Initialpasswort ist bekannt (Standard „admin“): bei der ersten Anmeldung muss ein eigenes vergeben
                // werden. 2FA liegt beim Erstbenutzer in der Verantwortung des Einrichters.
                MustChangePassword = true,
                TwoFactorRequired = false,
            };
            admin.PasswordHash = users.Hash(admin, initialAdminPassword);
            db.Users.Add(admin);
            Audit.AddExplicit(db, AuditActor.System, "Benutzer", "Erstinstallation: Benutzer „admin“ mit Initialpasswort angelegt", DateTime.UtcNow);
            logger.LogWarning("Benutzer 'admin' angelegt. Das Initialpasswort muss bei der ersten Anmeldung geändert werden.");
        }

        if (!await db.Endpoints.AnyAsync(ct))
        {
            db.Endpoints.AddRange(
                new ReceiverEndpoint { ModuleId = "vds2465", Name = "VdS 2465 Primärweg", BindAddress = "0.0.0.0", Port = 4100, Role = PathRole.Primary },
                new ReceiverEndpoint { ModuleId = "vds2465", Name = "VdS 2465 Sekundärweg", BindAddress = "0.0.0.0", Port = 4101, Role = PathRole.Secondary });
        }

        // Einmalig Standardports für VdS-SecurIP anlegen (auch bei bestehenden Installationen).
        if (!await db.Settings.AnyAsync(s => s.Key == "seed.securip-endpoints", ct))
        {
            db.Settings.Add(new AppSetting { Key = "seed.securip-endpoints", Value = "1" });
            if (!await db.Endpoints.AnyAsync(e => e.ModuleId == "vds-securip", ct))
            {
                db.Endpoints.AddRange(
                    new ReceiverEndpoint { ModuleId = "vds-securip", Name = "VdS-SecurIP Primärweg", BindAddress = "0.0.0.0", Port = 4200, Role = PathRole.Primary },
                    new ReceiverEndpoint { ModuleId = "vds-securip", Name = "VdS-SecurIP Sekundärweg", BindAddress = "0.0.0.0", Port = 4201, Role = PathRole.Secondary });
            }
        }

        if (!await db.Dashboards.AnyAsync(ct))
            db.Dashboards.Add(new Dashboard { Name = "Übersicht", ShowEventLog = true });

        if (!await db.SmtpSettings.AnyAsync(ct))
            db.SmtpSettings.Add(new SmtpSettings());

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Sichert eine bestehende Datenbank vor ausstehenden Migrationen. Einige Migrationen laufen nicht vollständig in
    /// einer Transaktion; ein Abbruch kann die Datenbank halb migriert zurücklassen. Schlägt die Sicherung fehl, wird
    /// nicht migriert.
    /// </summary>
    /// <returns>Pfad der Sicherung oder null, wenn keine nötig war.</returns>
    public static async Task<string?> BackupBeforeMigrationAsync(AlarmDbContext db, string backupDirectory, ILogger logger, CancellationToken ct = default)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0 || !(await db.Database.GetAppliedMigrationsAsync(ct)).Any()) return null;

        Directory.CreateDirectory(backupDirectory);
        var file = Path.Combine(backupDirectory, $"vor-migration-{DateTime.Now:yyyyMMdd-HHmmss}-{pending[^1]}.db");
        try
        {
            // VACUUM INTO erzeugt eine konsistente, kompakte Kopie (auch im WAL-Modus); Ziel als SQL-Literal maskiert.
            var sql = "VACUUM INTO '" + file.Replace("'", "''") + "'";
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Sicherung vor der Datenbankmigration nach {file} fehlgeschlagen; es wurde nicht migriert.", ex);
        }
        logger.LogWarning("Datenbank vor {Count} Migration(en) gesichert: {File}", pending.Count, file);
        return file;
    }

    /// <summary>Legt ein Demo-Objekt an, sofern noch keine Objekte existieren (nur für Test/Inbetriebnahme).</summary>
    public static async Task SeedDemoAsync(IDbContextFactory<AlarmDbContext> factory, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.Sites.AnyAsync(ct)) return;

        var site = new Site
        {
            Name = "Demo-Lager", SiteNumber = "D-001", IdentNumber = "123456",
            Street = "Musterstraße", HouseNumber = "1", PostalCode = "12345", City = "Musterstadt",
            Contacts = [new Contact { Name = "Wachdienst", Email = "wache@example.org", MobilePhone = "+49 170 0000000" }],
            Paths =
            [
                new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing, TestIntervalSeconds = 3600 },
                new TransmissionPath { Role = PathRole.Secondary, Mode = ConnectionMode.OnDemand, TestIntervalSeconds = 86400, TestIntervalPrimaryFailedSeconds = 3600 },
            ],
        };
        var area = new ArmArea
        {
            Site = site, Number = 1, Name = "Lager", ArmMonitoringEnabled = true,
            Schedule =
            [
                .. Enum.GetValues<DayOfWeek>().Select(d => new ArmScheduleEntry
                {
                    Site = site, Kind = ScheduleDayKind.Weekday, DayOfWeek = d,
                    Mode = d is DayOfWeek.Saturday or DayOfWeek.Sunday ? ArmWindowMode.Closed : ArmWindowMode.Window,
                    DisarmFrom = new TimeOnly(6, 0), ArmBy = new TimeOnly(20, 0),
                }),
                new ArmScheduleEntry { Site = site, Kind = ScheduleDayKind.Holiday, Mode = ArmWindowMode.Closed },
            ],
        };
        site.Areas.Add(area);
        site.Lines =
        [
            new Line { Number = 1, Type = LineType.Burglary, Text = "Einbruch Halle", Area = area },
            new Line { Number = 2, Type = LineType.HoldUp, Text = "Überfall Kasse", Area = area },
            new Line { Number = 3, Type = LineType.Fault, Text = "Netzstörung" },
            new Line { Number = 4, Type = LineType.Water, Text = "Wassermelder Keller" },
            new Line { Number = 5, Type = LineType.ArmState, Text = "Sicherungsbereich 1", Area = area },
        ];
        db.Sites.Add(site);
        await db.SaveChangesAsync(ct);

        var dashboard = await db.Dashboards.OrderBy(d => d.Id).FirstOrDefaultAsync(ct);
        if (dashboard is not null)
            db.DashboardSites.Add(new DashboardSite { DashboardId = dashboard.Id, SiteId = site.Id });
        db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, LineId = site.Lines[0].Id, ContactId = site.Contacts[0].Id, OnActivation = true });
        await db.SaveChangesAsync(ct);
    }
}
