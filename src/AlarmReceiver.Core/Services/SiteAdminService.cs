using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AlarmReceiver.Core.Services;

/// <summary>
/// Konfigurationsänderungen an Objekten. Es werden ausschließlich Konfigurationsfelder übernommen,
/// Laufzeitzustände (Linien-/Wegezustand) bleiben unberührt, da der Kerndienst sie parallel pflegt. Wo eine Änderung
/// den Linien- bzw. Wegezustand berührt (Meldelinien, Übertragungswege), läuft sie in der Warteschlange des Kerndiensts
/// (ein Schreiber).
/// </summary>
/// <param name="processor">Kerndienst; ohne (Tests ohne laufende Verarbeitung) wird direkt gespeichert.</param>
public sealed class SiteAdminService(
    IDbContextFactory<AlarmDbContext> dbFactory,
    ISecretProtector protector,
    ConfigurationSignal signal,
    TimeProvider time,
    AlarmProcessor? processor = null)
{
    /// <summary>VdS 2471 A.13.7: Abfragezyklus t1 höchstens 8 s.</summary>
    public const int MaxPollIntervalSeconds = 8;

    /// <summary>DIN EN 50136-1 / VdS 2311 SP4: Meldungszeit einer Wegstörung höchstens 180 s.</summary>
    public const int MaxStandingTimeoutSeconds = 180;

    public async Task<Site?> LoadAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Sites.AsNoTracking()
            .Include(s => s.Areas.OrderBy(a => a.Number))
            .Include(s => s.Contacts.OrderBy(c => c.SortOrder))
            .Include(s => s.Lines.OrderBy(l => l.Number))
            .Include(s => s.Paths.OrderBy(p => p.Role))
            .Include(s => s.Schedule)
            .Include(s => s.Overrides.OrderBy(o => o.StartDate))
            .Include(s => s.NotificationRules)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == id, ct);
    }

    public async Task<(int Id, string? Error)> SaveMasterDataAsync(Site input, AuditActor actor, CancellationToken ct = default)
    {
        input.IdentNumber = string.IsNullOrWhiteSpace(input.IdentNumber) ? null : input.IdentNumber.Trim();
        if (string.IsNullOrWhiteSpace(input.Name)) return (0, "Bitte einen Namen angeben.");
        if (input.Protocol == ReceiverProtocol.Vds2465S2 && input.IdentNumber is null)
            return (0, "Für VdS 2465-S2 ist die Identnummer der AÜE erforderlich.");
        if (input.IdentNumber is { } ident && (ident.Length > 12 || !ident.All(char.IsAsciiDigit)))
            return (0, "Die Identnummer muss aus 1–12 Ziffern bestehen.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (input.IdentNumber is not null && await db.Sites.AnyAsync(s => s.IdentNumber == input.IdentNumber && s.Id != input.Id, ct))
            return (0, $"Die Identnummer {input.IdentNumber} ist bereits einem anderen Objekt zugeordnet.");

        Site site;
        if (input.Id == 0)
        {
            site = new Site();
            db.Sites.Add(site);
            site.Areas.Add(NewArea(site, 1, "Bereich 1"));
            site.Paths.Add(new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing });
        }
        else
        {
            site = await db.Sites.FirstOrDefaultAsync(s => s.Id == input.Id, ct) ?? throw new InvalidOperationException("Objekt nicht gefunden.");
        }

        site.Name = input.Name.Trim();
        site.SiteNumber = input.SiteNumber?.Trim();
        site.IdentNumber = input.IdentNumber;
        site.Protocol = input.Protocol;
        if (site.Protocol == ReceiverProtocol.VdsSecurIp && site.SecurIpIdentifier is null)
            site.SecurIpIdentifier = await NewSecurIpIdentifierAsync(db, ct);
        site.Street = input.Street;
        site.HouseNumber = input.HouseNumber;
        site.PostalCode = input.PostalCode;
        site.City = input.City;
        site.Country = input.Country;
        site.Notes = input.Notes;
        site.Enabled = input.Enabled;
        site.HolidayRegion = string.IsNullOrWhiteSpace(input.HolidayRegion) ? null : input.HolidayRegion;
        site.StatusSyncEnabled = input.StatusSyncEnabled;
        var now = time.GetUtcNow().UtcDateTime;
        if (input.Id == 0) await Audit.SaveNewSiteAsync(db, actor, "Objekt", "Objekt angelegt", now, site, ct);
        else
        {
            Audit.Add(db, actor, "Objekt", "Stammdaten gespeichert", now, site);
            await db.SaveChangesAsync(ct);
        }
        signal.NotifyTransmittersChanged();
        return (site.Id, null);
    }

    /// <summary>Neuer Sicherungsbereich mit Standardplan: Feiertag ganztägig scharf, Wochentage ohne Überwachung.</summary>
    private static ArmArea NewArea(Site site, int number, string name)
    {
        var area = new ArmArea { Site = site, Number = number, Name = name };
        area.Schedule.Add(new ArmScheduleEntry { Site = site, Kind = ScheduleDayKind.Holiday, Mode = ArmWindowMode.Closed });
        foreach (var d in Enum.GetValues<DayOfWeek>())
            area.Schedule.Add(new ArmScheduleEntry { Site = site, Kind = ScheduleDayKind.Weekday, DayOfWeek = d, Mode = ArmWindowMode.Unmonitored });
        return area;
    }

    /// <summary>
    /// Speichert die Sicherungsbereiche. Ein entfernter Bereich nimmt Zeitplan, Kalender und Benachrichtigungen mit;
    /// seine Linien gehören danach zu allen Bereichen.
    /// </summary>
    public async Task<string?> SaveAreasAsync(int siteId, IReadOnlyList<ArmArea> input, AuditActor actor, CancellationToken ct = default)
    {
        if (input.Count == 0) return "Ein Objekt benötigt mindestens einen Sicherungsbereich.";
        if (input.Any(a => a.Number is < 1 or > 99)) return "Bereichsnummern müssen zwischen 1 und 99 liegen.";
        var dup = input.GroupBy(a => a.Number).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return $"Sicherungsbereich {dup.Key} ist mehrfach vorhanden.";
        if (input.Any(a => a.ArmMonitoringToleranceMinutes is < 0 or > 240)) return "Die Toleranz muss zwischen 0 und 240 Minuten liegen.";

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var site = await db.Sites.FirstAsync(s => s.Id == siteId, ct);
        var existing = await db.Areas.Where(a => a.SiteId == siteId).ToListAsync(ct);
        var removed = existing.Where(e => input.All(i => i.Id != e.Id)).Select(e => e.Id).ToList();
        // zwei Speichervorgänge (Nummern freigeben, dann neu vergeben) in einer Transaktion, ein Protokolleintrag
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        string? removedText = null;
        if (removed.Count > 0)
        {
            await db.Lines.Where(l => l.SiteId == siteId && l.ArmViolationAreaId != null && removed.Contains(l.ArmViolationAreaId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ArmViolation, false).SetProperty(l => l.ArmViolationAreaId, (int?)null), ct);
            db.Areas.RemoveRange(existing.Where(e => removed.Contains(e.Id)));
            removedText = Audit.Describe(db.ChangeTracker);
            await db.SaveChangesAsync(ct); // Nummern freigeben, bevor sie neu vergeben werden
        }
        foreach (var src in input)
        {
            var area = existing.FirstOrDefault(e => e.Id == src.Id && src.Id != 0);
            if (area is null)
            {
                area = NewArea(site, src.Number, "");
                db.Areas.Add(area);
            }
            area.Number = src.Number;
            area.Name = src.Name?.Trim() ?? "";
            area.ArmMonitoringEnabled = src.ArmMonitoringEnabled;
            area.ArmMonitoringToleranceMinutes = src.ArmMonitoringToleranceMinutes;
            if (!area.ArmMonitoringEnabled && area.Id != 0)
                await db.Lines.Where(l => l.ArmViolationAreaId == area.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(l => l.ArmViolation, false).SetProperty(l => l.ArmViolationAreaId, (int?)null), ct);
        }
        Audit.Add(db, actor, "Sicherungsbereiche", "Sicherungsbereiche gespeichert", time.GetUtcNow().UtcDateTime, site, removedText);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }

    /// <summary>Größter gültiger Identifikator; FFFFFFFFFFFFH kennzeichnet „unbekannt“ (VdS 2465-2 8.5.1).</summary>
    public const long MaxSecurIpIdentifier = 0xFFFFFFFFFFFE;

    private static async Task<long> NewSecurIpIdentifierAsync(AlarmDbContext db, CancellationToken ct)
    {
        while (true)
        {
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
            long id = BitConverter.ToInt64(bytes) & 0xFFFFFFFFFFFF;
            if (id is 0 or > MaxSecurIpIdentifier) continue;
            if (!await db.Sites.AnyAsync(s => s.SecurIpIdentifier == id, ct)) return id;
        }
    }

    /// <summary>Setzt den VdS-SecurIP-Identifikator (12 Hex-Zeichen). Ein neuer Identifikator erfordert die Anpassung der ÜE.</summary>
    public async Task<string?> SetSecurIpIdentifierAsync(int siteId, string text, AuditActor actor, CancellationToken ct = default)
    {
        var hex = text.Trim().Replace(" ", "").Replace("-", "").Replace(":", "");
        if (hex.Length is 0 or > 12 || !hex.All(Uri.IsHexDigit))
            return "Der Identifikator besteht aus bis zu 12 Hex-Zeichen (6 Byte).";
        long id = Convert.ToInt64(hex, 16);
        if (id is 0 or > MaxSecurIpIdentifier) return "Die Identifikatoren 000000000000 und FFFFFFFFFFFF sind nicht zulässig.";

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Sites.AnyAsync(s => s.SecurIpIdentifier == id && s.Id != siteId, ct))
            return $"Der Identifikator {id:X12} ist bereits einem anderen Objekt zugeordnet.";
        var site = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct) ?? throw new InvalidOperationException("Objekt nicht gefunden.");
        site.SecurIpIdentifier = id;
        Audit.Add(db, actor, "Schlüssel", "SecurIP-Identifikator geändert", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        signal.NotifyTransmittersChanged();
        return null;
    }

    /// <summary>
    /// Hinterlegt einen neuen INIT_KEY für die (erneute) Erstinbetriebnahme (VdS 2465-2 9.3). Der bisherige MASTER_KEY
    /// wird verworfen; die ÜE muss sich anschließend mit dem INIT_KEY anmelden.
    /// </summary>
    /// <param name="initKeyText">Vom Bediener eingegebener INIT_KEY (64 Hex-Zeichen + 4 Zeichen Prüfsumme) oder null zum Erzeugen.</param>
    /// <returns>Darstellung des INIT_KEY zur Eingabe an der ÜE (nur einmalig sichtbar) bzw. Fehlermeldung.</returns>
    public async Task<(string? InitKey, string? Error)> SetSecurIpInitKeyAsync(int siteId, string? initKeyText, AuditActor actor, CancellationToken ct = default)
    {
        byte[] key;
        if (string.IsNullOrWhiteSpace(initKeyText))
        {
            key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        }
        else if (!TryParseInitKey(initKeyText, out key))
        {
            return (null, "Der INIT_KEY muss aus 64 Hex-Zeichen und 4 Hex-Zeichen Prüfsumme bestehen; die Prüfsumme stimmt nicht.");
        }
        if (key.All(b => b == 0xFF) || key.All(b => b == 0x00))
            return (null, "Dieser INIT_KEY ist ungültig (FF…FF bedeutet in compasX „gelöscht“).");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var site = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct) ?? throw new InvalidOperationException("Objekt nicht gefunden.");
        if (site.Protocol != ReceiverProtocol.VdsSecurIp) return (null, "Das Objekt nutzt nicht VdS-SecurIP.");
        site.SecurIpIdentifier ??= await NewSecurIpIdentifierAsync(db, ct);
        site.ProtectedInitKey = protector.Protect(Convert.ToHexString(key));
        site.ProtectedMasterKey = null;
        site.SecurIpCommissionedUtc = null;
        db.Events.Add(new AlarmEvent
        {
            Kind = EventKind.System, SiteId = site.Id, SiteName = site.Name, ReceivedUtc = time.GetUtcNow().UtcDateTime,
            Details = "VdS-SecurIP: neuer INIT_KEY hinterlegt, MASTER_KEY verworfen – Erstinbetriebnahme der ÜE erforderlich.",
        });
        Audit.Add(db, actor, "Schlüssel", string.IsNullOrWhiteSpace(initKeyText) ? "INIT_KEY erzeugt (neue Erstinbetriebnahme)" : "INIT_KEY eingegeben (neue Erstinbetriebnahme)",
            time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        signal.NotifyTransmittersChanged();
        return (FormatInitKey(key), null);
    }

    /// <summary>
    /// Prüfsumme (RFC 1071, 4 Hex-Zeichen) des hinterlegten INIT_KEY – zum Abgleich mit der Anzeige an der ÜE bzw. in
    /// der Parametriersoftware, ohne den Schlüssel erneut anzuzeigen. Null, wenn kein INIT_KEY hinterlegt ist.
    /// </summary>
    public async Task<string?> GetSecurIpInitKeyChecksumAsync(int siteId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var value = await db.Sites.Where(s => s.Id == siteId).Select(s => s.ProtectedInitKey).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            return ChecksumText(InternetChecksum(Convert.FromHexString(protector.Unprotect(value))));
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>INIT_KEY-Darstellung: Schlüssel als Hex, gefolgt von der RFC 1071-Prüfsumme (VdS 2465-2 9.3).</summary>
    public static string FormatInitKey(byte[] key) => Convert.ToHexString(key) + ChecksumText(InternetChecksum(key));

    /// <summary>Prüfsumme in der Darstellung von compasX bzw. gängiger NSL-Software: niederwertiges Byte zuerst.</summary>
    public static string ChecksumText(ushort sum) => $"{sum & 0xFF:X2}{sum >> 8:X2}";

    public static bool TryParseInitKey(string? text, out byte[] key)
    {
        key = [];
        var hex = new string((text ?? "").Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 68) return false;
        var k = Convert.FromHexString(hex[..64]);
        var sum = InternetChecksum(k);
        var given = hex[64..].ToUpperInvariant();
        if (given != ChecksumText(sum) && given != sum.ToString("X4")) return false; // beide Bytereihenfolgen zulassen
        key = k;
        return true;
    }

    public static ushort InternetChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i += 2)
            sum += (uint)(data[i] << 8 | (i + 1 < data.Length ? data[i + 1] : 0));
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    public async Task DeleteAsync(int id, AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var site = await db.Sites.FindAsync([id], ct);
        if (site is null) return;
        db.Sites.Remove(site);
        Audit.Add(db, actor, "Objekt", "Objekt gelöscht (mit Linien, Wegen, Ansprechpartnern und Plänen)", time.GetUtcNow().UtcDateTime, site);
        await db.SaveChangesAsync(ct);
        signal.NotifyTransmittersChanged();
    }

    public async Task<string?> SaveContactsAsync(int siteId, IReadOnlyList<Contact> input, AuditActor actor, CancellationToken ct = default)
    {
        if (input.Count > Site.MaxContacts) return $"Maximal {Site.MaxContacts} Ansprechpartner je Objekt.";
        if (input.Any(c => string.IsNullOrWhiteSpace(c.Name))) return "Jeder Ansprechpartner benötigt einen Namen.";
        foreach (var c in input.Where(c => !string.IsNullOrWhiteSpace(c.Email)))
        {
            if (!MimeKit.MailboxAddress.TryParse(c.Email!.Trim(), out _))
                return $"Ungültige E-Mail-Adresse: {c.Email}";
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Contacts.Where(c => c.SiteId == siteId).ToListAsync(ct);
        db.Contacts.RemoveRange(existing.Where(e => input.All(i => i.Id != e.Id)));
        for (int i = 0; i < input.Count; i++)
        {
            var src = input[i];
            var c = existing.FirstOrDefault(e => e.Id == src.Id && src.Id != 0);
            if (c is null)
            {
                c = new Contact { SiteId = siteId };
                db.Contacts.Add(c);
            }
            c.Name = src.Name.Trim();
            c.Function = src.Function?.Trim();
            c.Email = string.IsNullOrWhiteSpace(src.Email) ? null : src.Email.Trim();
            c.MobilePhone = string.IsNullOrWhiteSpace(src.MobilePhone) ? null : src.MobilePhone.Trim();
            c.SortOrder = i;
            c.Paused = src.Paused;
            c.PausedUntil = src.Paused ? src.PausedUntil : null;
        }
        Audit.Add(db, actor, "Ansprechpartner", "Ansprechpartner gespeichert", time.GetUtcNow().UtcDateTime, await db.Sites.FirstAsync(s => s.Id == siteId, ct));
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Speichert die Übertragungswege. <paramref name="newKeys"/>: neu eingegebene AES-Schlüssel (Hex) je Rolle.</summary>
    public async Task<string?> SavePathsAsync(int siteId, IReadOnlyList<TransmissionPath> input,
        IReadOnlyDictionary<PathRole, string?> newKeys, AuditActor actor, CancellationToken ct = default)
    {
        if (input.GroupBy(p => p.Role).Any(g => g.Count() > 1)) return "Je Rolle ist nur ein Übertragungsweg möglich.";

        string? error = null;
        // Deaktivieren bzw. Entfernen beendet eine Wegstörung (Wegezustand): daher in der Warteschlange des Kerndiensts,
        // sonst könnte die Wegeüberwachung bzw. ein Verbindungsbericht gleichzeitig denselben Weg schreiben.
        await WriteStateAsync(async ctx =>
        {
            error = await SavePathsAsync(ctx, siteId, input, newKeys, actor);
            if (error is not null) ctx.Db.ChangeTracker.Clear();
        }, ct);
        if (error is null) signal.NotifyTransmittersChanged();
        return error;
    }

    private async Task<string?> SavePathsAsync(AlarmProcessor.WorkContext ctx, int siteId, IReadOnlyList<TransmissionPath> input,
        IReadOnlyDictionary<PathRole, string?> newKeys, AuditActor actor)
    {
        var db = ctx.Db;
        var ct = ctx.Ct;
        var site = await db.Sites.Include(s => s.Paths).FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null) return "Das Objekt existiert nicht mehr.";
        var existing = site.Paths.ToList();
        // VdS-SecurIP ist immer verschlüsselt; die Schlüssel werden objektbezogen verwaltet.
        bool securIp = site.Protocol == ReceiverProtocol.VdsSecurIp;
        bool wasTotal = existing.Any(p => p.Enabled) && existing.Where(p => p.Enabled).All(p => p.IsFailed);
        var ended = new List<(TransmissionPath Path, string Reason)>();

        foreach (var src in input)
        {
            if (securIp) src.Encrypted = false;
            var label = src.Role == PathRole.Primary ? "Primärweg" : "Sekundärweg";
            if (src.TestIntervalSeconds < 10) return $"{label}: Testintervall zu klein.";
            if (src.TestIntervalPrimaryFailedSeconds is < 10) return $"{label}: Testintervall bei Primärausfall zu klein.";
            if (src.PollIntervalSeconds is < 1 or > MaxPollIntervalSeconds)
                return $"{label}: Abfragezyklus t1 muss zwischen 1 und {MaxPollIntervalSeconds} s liegen (VdS 2471 A.13.7).";
            if (src.StandingTimeoutSeconds <= src.PollIntervalSeconds || src.StandingTimeoutSeconds > MaxStandingTimeoutSeconds)
                return $"{label}: Überwachungszeit muss größer als t1 und höchstens {MaxStandingTimeoutSeconds} s sein (DIN EN 50136 SP4).";
            if (src.TestToleranceSeconds is < 0 or > 86400) return $"{label}: Toleranz ungültig.";

            var target = existing.FirstOrDefault(e => e.Role == src.Role);
            string? protectedKey = target?.ProtectedKey;
            if (newKeys.TryGetValue(src.Role, out var keyText) && !string.IsNullOrWhiteSpace(keyText))
            {
                if (!AesKey.TryParse(keyText, out var key)) return $"{label}: Der AES-Schlüssel muss aus 32 Hex-Zeichen (128 Bit) bestehen.";
                if (WeakKeyReason(key) is { } weak) return $"{label}: {weak}";
                protectedKey = protector.Protect(Convert.ToHexString(key));
            }

            if (src.Encrypted)
            {
                if (src.KeyNumber is not (>= 1 and <= 65534)) return $"{label}: Schlüsselnummer 1–65534 erforderlich.";
                if (protectedKey is null) return $"{label}: AES-Schlüssel fehlt.";

                // Schlüsselnummern sind objektbezogen und dürfen mehrfach vorkommen; der Empfang erkennt das Objekt am
                // passenden Schlüssel. Dieselbe Nummer mit demselben Schlüssel wäre aber nicht unterscheidbar.
                var key = protector.Unprotect(protectedKey);
                var sameNumber = await db.Paths.Include(p => p.Site)
                    .Where(p => p.KeyNumber == src.KeyNumber && p.ProtectedKey != null && p.SiteId != siteId).ToListAsync(ct);
                if (sameNumber.FirstOrDefault(p => string.Equals(protector.Unprotect(p.ProtectedKey!), key, StringComparison.OrdinalIgnoreCase)) is { } clash)
                    return $"{label}: Objekt „{clash.Site?.Name}“ nutzt Schlüsselnummer {src.KeyNumber} mit demselben Schlüssel – bitte einen neuen Schlüssel erzeugen.";
            }

            if (target is null)
            {
                target = new TransmissionPath { SiteId = siteId, Role = src.Role };
                db.Paths.Add(target);
            }
            target.Mode = src.Mode;
            target.Enabled = src.Enabled;
            target.Encrypted = src.Encrypted;
            target.KeyNumber = src.Encrypted ? src.KeyNumber : null;
            target.ProtectedKey = src.Encrypted ? protectedKey : null;
            target.TestIntervalSeconds = src.TestIntervalSeconds;
            // SecurIP, stehender Zweitweg: bei Primärausfall ändern sich Polling und Überwachungszeit, nicht die Testmeldungen (VdS 2465-2 8.6)
            target.TestIntervalPrimaryFailedSeconds = src.Role == PathRole.Secondary && !(securIp && src.Mode == ConnectionMode.Standing)
                ? src.TestIntervalPrimaryFailedSeconds
                : null;
            target.TestToleranceSeconds = src.TestToleranceSeconds;
            target.PollIntervalSeconds = src.PollIntervalSeconds;
            target.StandingTimeoutSeconds = src.StandingTimeoutSeconds;
            if (!target.Enabled && target.IsFailed) ended.Add((target, "Weg deaktiviert"));
        }

        var removed = existing.Where(e => input.All(i => i.Role != e.Role)).ToList();
        ended.AddRange(removed.Where(p => p.IsFailed).Select(p => (p, "Weg entfernt")));
        db.Paths.RemoveRange(removed);
        // Störung beenden: Ausfallzeit für die Verfügbarkeit (PathAvailability rechnet sonst bis heute weiter) und
        // Benachrichtigung wie bei einer behobenen Störung, damit die Empfänger der Störungsmeldung das Ende erfahren.
        foreach (var (path, reason) in ended)
        {
            path.IsFailed = false;
            path.FailedSinceUtc = null;
            var e = ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.PathRestored, SiteId = siteId, SiteName = site.Name, Path = path.Role, Details = reason,
                Severity = EventSeverity.Normal,
            });
            await ctx.NotifyAsync(site, e, NotificationTarget.ForPath(siteId, path.Role), activation: false);
        }
        var remaining = existing.Except(removed).Where(p => p.Enabled).ToList();
        if (wasTotal && ended.Count > 0 && !(remaining.Count > 0 && remaining.All(p => p.IsFailed)))
        {
            var total = ctx.AddEvent(new AlarmEvent
            {
                Kind = EventKind.TotalPathRestored, SiteId = siteId, SiteName = site.Name,
                Details = $"Gesamtausfall beendet ({string.Join(", ", ended.Select(x => x.Reason))}).",
            });
            await ctx.NotifyAsync(site, total, NotificationTarget.TotalFailure(siteId), activation: false);
        }
        ctx.StateChanged = true;
        Audit.Add(db, actor, "Übertragungswege", "Übertragungswege gespeichert", ctx.NowUtc, site);
        return null;
    }

    /// <summary>Erzeugt einen zufälligen AES-128-Schlüssel für VdS 2465-S2 (32 Hex-Zeichen, kryptografischer Zufall).</summary>
    public static string GenerateS2Key()
    {
        while (true)
        {
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            if (WeakKeyReason(key) is null) return Convert.ToHexString(key);
        }
    }

    /// <summary>Offensichtlich schwache Schlüssel (z. B. 00…00, 11…11, fortlaufende Bytes) ablehnen.</summary>
    public static string? WeakKeyReason(ReadOnlySpan<byte> key)
    {
        if (key.Length != 16) return "Der AES-Schlüssel muss 128 Bit lang sein.";
        int distinct = 0;
        Span<bool> seen = stackalloc bool[256];
        bool ascending = true, descending = true;
        for (int i = 0; i < key.Length; i++)
        {
            if (!seen[key[i]]) { seen[key[i]] = true; distinct++; }
            if (i > 0 && key[i] != (byte)(key[i - 1] + 1)) ascending = false;
            if (i > 0 && key[i] != (byte)(key[i - 1] - 1)) descending = false;
        }
        return distinct < 4 || ascending || descending
            ? "Der AES-Schlüssel ist zu einfach (Wiederholung oder Folge) – bitte „Schlüssel erzeugen“ verwenden."
            : null;
    }

    public async Task<string?> SaveLinesAsync(int siteId, IReadOnlyList<Line> input, AuditActor actor, CancellationToken ct = default)
    {
        if (input.Any(l => l.Number is < 0 or > Site.MaxLines)) return $"Liniennummern müssen zwischen 0 und {Site.MaxLines} liegen (0 = Störungen der ÜE/Zentrale).";
        var dup = input.GroupBy(l => l.Number).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return $"Linie {dup.Key} ist mehrfach vorhanden.";

        string? error = null;
        // Typwechsel, Bereichswechsel und das Abschalten von „speichernd“ ändern den Linienzustand: daher in der
        // Warteschlange des Kerndiensts, sonst könnte eine gleichzeitig verarbeitete Auslösung überschrieben werden.
        await WriteStateAsync(async ctx =>
        {
            var db = ctx.Db;
            var areaIds = await db.Areas.Where(a => a.SiteId == siteId).Select(a => a.Id).ToListAsync(ct);
            if (input.FirstOrDefault(l => l.AreaId is { } a && !areaIds.Contains(a)) is { } bad)
            {
                error = $"Linie {bad.Number}: Der Sicherungsbereich existiert nicht mehr.";
                return;
            }

            var existing = await db.Lines.Where(l => l.SiteId == siteId).ToListAsync(ct);
            var restored = new List<Line>();
            db.Lines.RemoveRange(existing.Where(e => input.All(i => i.Id != e.Id)));
            foreach (var src in input)
            {
                var line = existing.FirstOrDefault(e => e.Id == src.Id && src.Id != 0);
                if (line is null)
                {
                    line = new Line { SiteId = siteId };
                    db.Lines.Add(line);
                }
                if (line.Type != src.Type)
                {
                    // Typwechsel: Zustand zurücksetzen, er ist im neuen Kontext nicht mehr aussagekräftig.
                    line.IsActive = false;
                    line.LastChangeUtc = null;
                    line.Unacknowledged = false;
                    line.ResetPending = false;
                }
                if (line.Type != src.Type || line.AreaId != src.AreaId)
                {
                    line.ArmViolation = false;
                    line.ArmViolationAreaId = null;
                }
                line.Number = src.Number;
                line.Type = src.Type;
                line.AreaId = src.AreaId;
                line.Text = src.Text?.Trim() ?? "";
                line.Enabled = src.Enabled;
                line.Latching = src.Latching && AlarmProcessor.Acknowledgeable(line);
                if (!line.Latching && line.ResetPending)
                {
                    // nicht mehr speichernd: die bereits eingegangene Rücksetzung gilt sofort – wie bei der Quittierung
                    // entfallen noch verzögerte Auslösebenachrichtigungen samt zurückgehaltener Rücksetzung
                    line.IsActive = false;
                    line.ResetPending = false;
                    line.Unacknowledged = false;
                    line.ActiveConditions = null;
                    line.LastChangeUtc = ctx.NowUtc;
                    await NotificationPlanner.DiscardDelayedAsync(db, line, ctx.NowUtc, ct);
                    restored.Add(line);
                }
            }
            var site = await db.Sites.Include(s => s.Areas).FirstAsync(s => s.Id == siteId, ct);
            foreach (var line in restored)
            {
                ctx.AddEvent(new AlarmEvent
                {
                    Kind = EventKind.LineRestored, SiteId = site.Id, SiteName = site.Name, LineNumber = line.Number, LineType = line.Type,
                    AreaName = site.Areas.FirstOrDefault(a => a.Id == line.AreaId)?.Label, ConfiguredText = line.Text,
                    Severity = EventSeverity.Normal, Details = $"Linie nicht mehr speichernd ({actor.Name}) – Rücksetzung übernommen",
                });
            }
            Audit.Add(db, actor, "Linien", "Meldelinien gespeichert", ctx.NowUtc, site);
        }, ct);
        return error;
    }

    /// <summary>Änderung mit Linien- bzw. Wegezustand: in der Warteschlange des Kerndiensts (dort gespeichert), sonst direkt.</summary>
    private async Task WriteStateAsync(Func<AlarmProcessor.WorkContext, Task> work, CancellationToken ct)
    {
        if (processor is not null)
        {
            await processor.RunAsync(async ctx =>
            {
                await work(ctx);
                ctx.StateChanged = true;
            }, ct);
            return;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await work(new AlarmProcessor.WorkContext(db, time.GetUtcNow().UtcDateTime, time.LocalTimeZone, ct));
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> SaveNotificationRulesAsync(int siteId, IReadOnlyList<NotificationRule> input,
        IReadOnlyDictionary<int, bool> collectAlarms, AuditActor actor, CancellationToken ct = default)
    {
        if (input.Any(r => r.DelayMinutes is < 0 or > 1440)) return "Die Verzögerung muss zwischen 0 und 1440 Minuten liegen.";

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Linien und Bereiche geladen, damit das Protokoll Regeln mit Linie bzw. Bereich bezeichnen kann
        var lineIds = (await db.Lines.Where(l => l.SiteId == siteId).ToListAsync(ct)).Select(l => l.Id).ToList();
        var areaIds = (await db.Areas.Where(a => a.SiteId == siteId).ToListAsync(ct)).Select(a => a.Id).ToList();
        var contactIds = await db.Contacts.Where(c => c.SiteId == siteId).Select(c => c.Id).ToListAsync(ct);

        bool Valid(NotificationRule r) => r.Category switch
        {
            NotificationCategory.Line => r.LineId is { } l && lineIds.Contains(l),
            NotificationCategory.ArmWindow => r.AreaId is { } a && areaIds.Contains(a),
            _ => true,
        };

        foreach (var c in await db.Contacts.Where(c => c.SiteId == siteId).ToListAsync(ct))
            c.CollectAlarms = collectAlarms.GetValueOrDefault(c.Id);
        db.NotificationRules.RemoveRange(db.NotificationRules.Where(r => r.SiteId == siteId));
        foreach (var r in input.Where(r => (r.OnActivation || r.OnRestore) && contactIds.Contains(r.ContactId) && Valid(r)))
        {
            db.NotificationRules.Add(new NotificationRule
            {
                SiteId = siteId, Category = r.Category, ContactId = r.ContactId, Channel = r.Channel,
                LineId = r.Category == NotificationCategory.Line ? r.LineId : null,
                AreaId = r.Category == NotificationCategory.ArmWindow ? r.AreaId : null,
                OnActivation = r.OnActivation, OnRestore = r.OnRestore, DelayMinutes = r.DelayMinutes,
            });
        }
        Audit.Add(db, actor, "Benachrichtigung", "Benachrichtigungen gespeichert", time.GetUtcNow().UtcDateTime, await db.Sites.FirstAsync(s => s.Id == siteId, ct));
        await db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<string?> SaveScheduleAsync(int siteId, int areaId, IReadOnlyList<ArmScheduleEntry> input, AuditActor actor, CancellationToken ct = default)
    {
        foreach (var e in input)
        {
            if (ValidateWindow(e.Mode, e.DisarmFrom, e.ArmBy, e.MustDisarmFrom, e.MustDisarmUntil) is { } err)
                return (e.Kind == ScheduleDayKind.Holiday ? "Feiertag" : DayName(e.DayOfWeek!.Value)) + ": " + err;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var area = await db.Areas.FirstOrDefaultAsync(a => a.Id == areaId && a.SiteId == siteId, ct);
        if (area is null) return "Der Sicherungsbereich existiert nicht mehr.";
        db.ScheduleEntries.RemoveRange(db.ScheduleEntries.Where(e => e.AreaId == areaId));
        foreach (var e in input)
        {
            bool window = e.Mode == ArmWindowMode.Window;
            db.ScheduleEntries.Add(new ArmScheduleEntry
            {
                SiteId = siteId, AreaId = areaId, Kind = e.Kind, DayOfWeek = e.Kind == ScheduleDayKind.Weekday ? e.DayOfWeek : null,
                Mode = e.Mode,
                DisarmFrom = window ? e.DisarmFrom : null, ArmBy = window ? e.ArmBy : null,
                MustDisarmFrom = window ? e.MustDisarmFrom : null, MustDisarmUntil = window ? e.MustDisarmUntil : null,
            });
        }
        Audit.Add(db, actor, "Zeitfenster", $"Zeitplan Sicherungsbereich {area.Number} gespeichert", time.GetUtcNow().UtcDateTime, await db.Sites.FirstAsync(s => s.Id == siteId, ct));
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Legt eine Kalenderänderung an; die neue Id steht anschließend in <paramref name="input"/>.</summary>
    public async Task<string?> AddOverrideAsync(int siteId, int areaId, CalendarOverride input, AuditActor actor, CancellationToken ct = default)
    {
        if (input.EndDate < input.StartDate) return "Das Ende liegt vor dem Beginn.";
        if (input.EndDate.DayNumber - input.StartDate.DayNumber > 366) return "Ein Zeitraum darf höchstens ein Jahr umfassen.";
        if (ValidateWindow(input.Mode, input.DisarmFrom, input.ArmBy, input.MustDisarmFrom, input.MustDisarmUntil) is { } err) return err;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var area = await db.Areas.FirstOrDefaultAsync(a => a.Id == areaId && a.SiteId == siteId, ct);
        if (area is null) return "Der Sicherungsbereich existiert nicht mehr.";
        bool window = input.Mode == ArmWindowMode.Window;
        var entity = new CalendarOverride
        {
            SiteId = siteId, AreaId = areaId, StartDate = input.StartDate, EndDate = input.EndDate, Mode = input.Mode,
            DisarmFrom = window ? input.DisarmFrom : null, ArmBy = window ? input.ArmBy : null,
            MustDisarmFrom = window ? input.MustDisarmFrom : null, MustDisarmUntil = window ? input.MustDisarmUntil : null,
            Comment = input.Comment?.Trim(), CreatedBy = actor.Name, CreatedUtc = time.GetUtcNow().UtcDateTime,
        };
        db.CalendarOverrides.Add(entity);
        Audit.Add(db, actor, "Kalender", $"Kalenderausnahme Sicherungsbereich {area.Number} angelegt", time.GetUtcNow().UtcDateTime, await db.Sites.FirstAsync(s => s.Id == siteId, ct));
        await db.SaveChangesAsync(ct);
        input.Id = entity.Id;
        return null;
    }

    public async Task DeleteOverrideAsync(int siteId, int overrideId, AuditActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.CalendarOverrides.Include(o => o.Area).FirstOrDefaultAsync(o => o.Id == overrideId && o.SiteId == siteId, ct);
        if (entity is null) return;
        db.CalendarOverrides.Remove(entity);
        Audit.Add(db, actor, "Kalender", $"Kalenderausnahme Sicherungsbereich {entity.Area?.Number} gelöscht", time.GetUtcNow().UtcDateTime, await db.Sites.FirstAsync(s => s.Id == siteId, ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Zeitfenster: „unscharf zulässig“ und „muss unscharf“ sind optional, mindestens eines ist anzugeben. Sind beide
    /// angegeben, muss die Pflicht-Unscharfzeit innerhalb des zulässigen Fensters liegen.
    /// </summary>
    public static string? ValidateWindow(ArmWindowMode mode, TimeOnly? from, TimeOnly? to, TimeOnly? mustFrom = null, TimeOnly? mustUntil = null)
    {
        if (mode != ArmWindowMode.Window) return null;
        bool allowed = from is not null || to is not null;
        bool must = mustFrom is not null || mustUntil is not null;
        if (!allowed && !must) return "Bitte „unscharf zulässig“ und/oder „muss unscharf“ angeben.";
        if (allowed && (from is null || to is null)) return "Bitte Beginn und Ende von „unscharf zulässig“ angeben.";
        if (allowed && to <= from) return "Das Ende von „unscharf zulässig“ muss nach dem Beginn liegen.";
        if (must && (mustFrom is null || mustUntil is null)) return "Bitte Beginn und Ende von „muss unscharf“ angeben.";
        if (must && mustUntil <= mustFrom) return "Das Ende von „muss unscharf“ muss nach dem Beginn liegen.";
        if (allowed && must && (mustFrom < from || mustUntil > to))
            return "„Muss unscharf“ muss innerhalb von „unscharf zulässig“ liegen.";
        return null;
    }

    public static string DayName(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "Montag",
        DayOfWeek.Tuesday => "Dienstag",
        DayOfWeek.Wednesday => "Mittwoch",
        DayOfWeek.Thursday => "Donnerstag",
        DayOfWeek.Friday => "Freitag",
        DayOfWeek.Saturday => "Samstag",
        _ => "Sonntag",
    };
}
