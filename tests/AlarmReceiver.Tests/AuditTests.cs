using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class AuditTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 5, 8, 0, 0, TimeSpan.Zero));
    private DbFactory _factory = default!;
    private readonly AuditActor _actor = new("tkoch", "10.0.0.5");

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(_dbFile);
        await using var db = _factory.CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Changes_are_recorded_with_old_and_new_values_secrets_masked()
    {
        int siteId;
        await using (var db = _factory.CreateDbContext())
        {
            var site = new Site { Name = "Lager Nord", IdentNumber = "123456", Contacts = [new Contact { Name = "Wache", Email = "a@example.org" }] };
            db.Sites.Add(site);
            Assert.Throws<InvalidOperationException>(() => Audit.Add(db, _actor, "Objekt", "Objekt angelegt", Now, site));
            await Audit.SaveNewSiteAsync(db, _actor, "Objekt", "Objekt angelegt", Now, site);
            siteId = site.Id;
        }

        await using (var db = _factory.CreateDbContext())
        {
            var site = await db.Sites.Include(s => s.Contacts).Include(s => s.Paths).AsSplitQuery().SingleAsync(s => s.Id == siteId);
            site.Name = "Lager Süd";
            site.Contacts[0].Email = "b@example.org";
            site.Paths.Add(new TransmissionPath { Role = PathRole.Primary, Encrypted = true, KeyNumber = 1, ProtectedKey = "geheim-verschluesselt" });
            Assert.True(Audit.Add(db, _actor, "Objekt", "Stammdaten gespeichert", Now, site));
            await db.SaveChangesAsync();
        }

        await using (var db = _factory.CreateDbContext())
        {
            // unverändert gespeichert: kein Eintrag
            var site = await db.Sites.SingleAsync(s => s.Id == siteId);
            site.Name = "Lager Süd";
            Assert.False(Audit.Add(db, _actor, "Objekt", "Stammdaten gespeichert", Now, site));

            var entries = await db.Audit.OrderBy(a => a.Id).ToListAsync();
            Assert.Equal(2, entries.Count);
            Assert.All(entries, e => Assert.Equal(("tkoch", "10.0.0.5", siteId), (e.Actor, e.Remote, e.SiteId!.Value)));
            Assert.Contains("+ Objekt „Lager Nord“", entries[0].Details);
            Assert.Contains("+ Ansprechpartner „Wache“ (E-Mail: „a@example.org“", entries[0].Details);

            var changed = entries[1].Details!;
            Assert.Contains("Objekt „Lager Süd“: Name: „Lager Nord“ → „Lager Süd“", changed);
            Assert.Contains("Ansprechpartner „Wache“: E-Mail: „a@example.org“ → „b@example.org“", changed);
            Assert.Contains("AES-Schlüssel: gesetzt", changed);
            Assert.DoesNotContain("geheim", changed);
        }
    }

    [Fact]
    public async Task Rule_shows_contact_and_line_and_entries_cannot_be_modified()
    {
        await using var db = _factory.CreateDbContext();
        var contact = new Contact { Name = "Wache" };
        var line = new Line { Number = 3, Text = "Einbruch Halle" };
        var site = new Site { Name = "Lager", IdentNumber = "1", Contacts = [contact], Lines = [line] };
        db.Sites.Add(site);
        await db.SaveChangesAsync();

        var rule = new NotificationRule { SiteId = site.Id, Contact = contact, Line = line, OnActivation = true };
        db.NotificationRules.Add(rule);
        Audit.Add(db, _actor, "Benachrichtigung", "Benachrichtigungen gespeichert", Now, site);
        await db.SaveChangesAsync();

        var entry = await db.Audit.SingleAsync();
        Assert.Contains("+ Benachrichtigung – ", entry.Details);
        Assert.Contains("Ansprechpartner „Wache“", entry.Details);
        Assert.Contains("Linie 3 „Einbruch Halle“", entry.Details);
        Assert.Contains("bei Auslösung: ja", entry.Details);

        // nur anfügen: Ändern verhindert der Trigger
        var ex = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE Audit SET Actor = 'jemand' WHERE Id = {0}", entry.Id));
        Assert.Contains("nicht geändert", ex.Message);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    [Fact]
    public async Task Site_admin_changes_are_recorded_readably_and_unchanged_saves_are_not()
    {
        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time);
        var (siteId, error) = await admin.SaveMasterDataAsync(new Site { Name = "Lager Nord", IdentNumber = "4711" }, _actor);
        Assert.Null(error);
        Assert.Null(await admin.SaveLinesAsync(siteId, [new Line { Number = 3, Type = LineType.Burglary, Text = "Einbruch Halle", Enabled = true }], _actor));
        Assert.Null(await admin.SaveContactsAsync(siteId, [new Contact { Name = "Wache", Email = "wache@example.org" }], _actor));

        int lineId, contactId;
        await using (var db = _factory.CreateDbContext())
        {
            lineId = (await db.Lines.SingleAsync()).Id;
            contactId = (await db.Contacts.SingleAsync()).Id;
        }
        NotificationRule[] rules = [new() { Category = NotificationCategory.Line, LineId = lineId, ContactId = contactId, OnActivation = true }];
        Assert.Null(await admin.SaveNotificationRulesAsync(siteId, rules, new Dictionary<int, bool>(), _actor));
        // unverändert erneut gespeichert (intern löschen und neu anlegen): kein weiterer Eintrag
        Assert.Null(await admin.SaveNotificationRulesAsync(siteId, rules, new Dictionary<int, bool>(), _actor));

        await using var check = _factory.CreateDbContext();
        var entries = await check.Audit.OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["Objekt angelegt", "Meldelinien gespeichert", "Ansprechpartner gespeichert", "Benachrichtigungen gespeichert"],
            entries.Select(e => e.Action));
        Assert.All(entries, e => Assert.Equal((siteId, "Lager Nord"), (e.SiteId!.Value, e.SiteName!)));
        Assert.Contains("+ Linie 3 „Einbruch Halle“", entries[1].Details);
        var rule = entries[3].Details!;
        Assert.Contains("Ansprechpartner „Wache“", rule);
        Assert.Contains("Linie 3 „Einbruch Halle“", rule);
        Assert.Contains("bei Auslösung: ja", rule);
    }

    [Fact]
    public async Task Old_entries_are_purged_and_purge_is_recorded()
    {
        var log = new AuditLog(_factory, _time, new AuditOptions { RetentionDays = 30 }, NullLogger<AuditLog>.Instance);
        await log.WriteAsync(_actor, "Anmeldung", "angemeldet");
        _time.Advance(TimeSpan.FromDays(31));
        await log.WriteAsync(_actor, "Anmeldung", "angemeldet");

        Assert.Equal(1, await log.PurgeAsync());

        await using var db = _factory.CreateDbContext();
        var rest = await log.Filter(db, new AuditQuery(null, null, null, null, null, null)).ToListAsync();
        Assert.Equal(["Protokoll", "Anmeldung"], rest.Select(r => r.Area));
        Assert.Equal("System", rest[0].Actor);
        Assert.Contains("1 Einträge älter als 30 Tage entfernt", rest[0].Action);
    }
}
