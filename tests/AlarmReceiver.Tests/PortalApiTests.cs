using AlarmReceiver.Core.Data;
using AlarmReceiver.Core.Domain;
using AlarmReceiver.Core.Portal;
using AlarmReceiver.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AlarmReceiver.Tests;

public sealed class PortalApiTests : IAsyncLifetime
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"alarmreceiver-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 6, 10, 0, 0, TimeSpan.Zero));
    private IDbContextFactory<AlarmDbContext> _factory = default!;
    private PortalService _portal = default!;
    private ApiClientService _clients = default!;
    private int _siteId, _otherSiteId, _contactId;
    private ApiAccess _access = default!;

    private sealed class DbFactory(string file) : IDbContextFactory<AlarmDbContext>
    {
        public AlarmDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string protectedValue) => protectedValue;
    }

    public async Task InitializeAsync()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _factory = new DbFactory(_dbFile);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
            var area = new ArmArea { Number = 1, Name = "Lager" };
            var site = new Site
            {
                Name = "Lager Nord", IdentNumber = "1",
                Areas = [area, new ArmArea { Number = 2, Name = "Büro" }],
                Paths = [new TransmissionPath { Role = PathRole.Primary, Mode = ConnectionMode.Standing }],
                Contacts = [new Contact { Name = "Wache", Email = "wache@example.org" }],
            };
            site.Lines =
            [
                new Line { Number = 1, Type = LineType.Burglary, Text = "Einbruch Halle", Area = area },
                new Line { Number = 2, Type = LineType.ArmState, Text = "Scharf/Unscharf", Area = area },
            ];
            var other = new Site { Name = "Fremdobjekt", IdentNumber = "2", Areas = [new ArmArea { Number = 1, Name = "SB" }] };
            db.Sites.AddRange(site, other);
            await db.SaveChangesAsync();
            _siteId = site.Id;
            _otherSiteId = other.Id;
            _contactId = site.Contacts[0].Id;
            // Verzögerung der Zeile „Linie 1“ ist in der Oberfläche eingestellt
            db.NotificationRules.Add(new NotificationRule { SiteId = site.Id, Category = NotificationCategory.Line, LineId = site.Lines[0].Id, ContactId = _contactId, OnActivation = true, DelayMinutes = 3 });
            await db.SaveChangesAsync();
        }

        var admin = new SiteAdminService(_factory, new PlainProtector(), new ConfigurationSignal(), _time);
        _portal = new PortalService(_factory, admin, _time, NullLogger<PortalService>.Instance);
        _clients = new ApiClientService(_factory, _time);
        _access = new ApiAccess(1, "Kundenportal", false, new HashSet<int> { _siteId });
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
        return Task.CompletedTask;
    }

    private static PortalContactInput Input(string? email = "neu@example.org", string? phone = null, bool collect = false,
        IReadOnlyList<PortalNotification>? notifications = null, bool paused = false, DateOnly? until = null) =>
        new("Neue Person", "Hausmeister", email, phone, collect, paused, until, notifications);

    [Fact]
    public async Task Token_is_stored_as_hash_and_checked_for_status_and_expiry()
    {
        var (id, token, error) = await _clients.SaveAsync(new ApiClient { Name = "Kundenportal", Enabled = true }, [_siteId], AuditActor.System);
        Assert.Null(error);
        Assert.StartsWith(ApiClientService.TokenPrefix, token);

        await using (var db = _factory.CreateDbContext())
        {
            var stored = await db.ApiClients.SingleAsync();
            Assert.NotEqual(token, stored.TokenHash);
            Assert.Equal(ApiClientService.Hash(token!), stored.TokenHash);
        }

        var access = await _clients.AuthenticateAsync(token!, "10.0.0.5");
        Assert.NotNull(access);
        Assert.True(access.CanAccess(_siteId));
        Assert.False(access.CanAccess(_otherSiteId));
        Assert.Null(await _clients.AuthenticateAsync(token! + "x", null));
        Assert.Null(await _clients.AuthenticateAsync("Bearer " + token, null));

        await _clients.SaveAsync(new ApiClient { Id = id, Name = "Kundenportal", Enabled = true, ExpiresUtc = _time.GetUtcNow().UtcDateTime.AddDays(1) }, [_siteId], AuditActor.System);
        Assert.NotNull(await _clients.AuthenticateAsync(token!, null));
        _time.Advance(TimeSpan.FromDays(2));
        Assert.Null(await _clients.AuthenticateAsync(token!, null)); // abgelaufen

        var renewed = await _clients.RenewTokenAsync(id, AuditActor.System);
        await _clients.SaveAsync(new ApiClient { Id = id, Name = "Kundenportal", Enabled = false }, [_siteId], AuditActor.System);
        Assert.Null(await _clients.AuthenticateAsync(renewed, null)); // gesperrt
        await _clients.SaveAsync(new ApiClient { Id = id, Name = "Kundenportal", Enabled = true }, [_siteId], AuditActor.System);
        Assert.Null(await _clients.AuthenticateAsync(token!, null)); // alter Schlüssel nach Erneuerung ungültig
        Assert.NotNull(await _clients.AuthenticateAsync(renewed, null));
    }

    [Fact]
    public async Task Other_sites_are_not_found()
    {
        Assert.Single(await _portal.ListSitesAsync(_access));
        Assert.True((await _portal.ListContactsAsync(_access, _otherSiteId)).NotFound);
        Assert.True((await _portal.CreateContactAsync(_access, _otherSiteId, Input())).NotFound);
        Assert.True((await _portal.GetScheduleAsync(_access, _otherSiteId, 1)).NotFound);
        Assert.True((await _portal.GetScheduleAsync(_access, _siteId, 9)).NotFound);
        Assert.False(await _portal.DeleteContactAsync(_access, _otherSiteId, _contactId));
    }

    [Fact]
    public async Task Contact_is_created_with_notifications_and_row_delay_is_kept()
    {
        var targets = (await _portal.GetTargetsAsync(_access, _siteId)).Value!;
        Assert.Contains(targets, t => t.Key == "line:1" && t.Collectable && t.LineType == "burglary");
        Assert.Contains(targets, t => t.Key == "line:2" && !t.Collectable);
        Assert.Contains(targets, t => t.Key == "arm-window:2");
        Assert.Contains(targets, t => t.Key == "path-primary");
        Assert.DoesNotContain(targets, t => t.Key == "path-secondary");

        var r = await _portal.CreateContactAsync(_access, _siteId, Input(collect: true, notifications:
        [
            new("line:1", true, true),
            new("arm-window:1", true, false),
            new("line:2", false, false), // ohne A/R: entfällt
        ]));
        Assert.Null(r.Error);
        var c = r.Value!;
        Assert.True(c.CollectAlarms);
        Assert.Equal(["arm-window:1", "line:1"], c.Notifications.Select(n => n.Target));

        await using var db = _factory.CreateDbContext();
        var rule = await db.NotificationRules.SingleAsync(x => x.ContactId == c.Id && x.Category == NotificationCategory.Line);
        Assert.Equal(3, rule.DelayMinutes);
        Assert.True(rule.OnRestore);
        Assert.Equal(1, await db.NotificationRules.CountAsync(x => x.ContactId == _contactId)); // andere Ansprechpartner unberührt
    }

    [Theory]
    [InlineData(null, null, "E-Mail-Adresse und/oder Rufnummer")]
    [InlineData("keine-mail", null, "Ungültige E-Mail")]
    [InlineData(null, "abc", "Ungültige Rufnummer")]
    public async Task Invalid_contact_data_is_rejected(string? email, string? phone, string message)
    {
        var r = await _portal.CreateContactAsync(_access, _siteId, Input(email, phone));
        Assert.Contains(message, r.Error);
    }

    [Fact]
    public async Task Phone_only_contact_cannot_get_notifications_and_unknown_targets_are_rejected()
    {
        Assert.Null((await _portal.CreateContactAsync(_access, _siteId, Input(email: null, phone: "+49 203 12345"))).Error);
        Assert.Contains("E-Mail", (await _portal.CreateContactAsync(_access, _siteId,
            Input(email: null, phone: "+49 203 12345", notifications: [new("line:1", true, false)]))).Error);
        Assert.Contains("Unbekanntes Ereignis", (await _portal.CreateContactAsync(_access, _siteId,
            Input(notifications: [new("line:99", true, false)]))).Error);
        Assert.Contains("mehrfach", (await _portal.CreateContactAsync(_access, _siteId,
            Input(notifications: [new("line:1", true, false), new("LINE:1", false, true)]))).Error);
    }

    [Fact]
    public async Task Update_without_notifications_keeps_rules_and_pause_can_be_set_and_cleared()
    {
        var updated = (await _portal.UpdateContactAsync(_access, _siteId, _contactId,
            new PortalContactInput("Wache Nord", null, "wache@example.org", "0203 4711", true, false, null, null))).Value!;
        Assert.Equal("Wache Nord", updated.Name);
        Assert.Single(updated.Notifications);

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        Assert.Contains("Vergangenheit", (await _portal.SetPauseAsync(_access, _siteId, _contactId, true, today.AddDays(-1))).Error);
        var paused = (await _portal.SetPauseAsync(_access, _siteId, _contactId, true, today.AddDays(7))).Value!;
        Assert.True(paused.Paused);
        Assert.Equal(today.AddDays(7), paused.PausedUntil);

        _time.Advance(TimeSpan.FromDays(8)); // Pause endet automatisch
        Assert.False((await _portal.GetContactAsync(_access, _siteId, _contactId)).Value!.Paused);

        await _portal.SetPauseAsync(_access, _siteId, _contactId, true, null);
        var cleared = (await _portal.SetPauseAsync(_access, _siteId, _contactId, false, null)).Value!;
        Assert.False(cleared.Paused);
        Assert.Null(cleared.PausedUntil);

        Assert.Contains("E-Mail", (await _portal.UpdateContactAsync(_access, _siteId, _contactId,
            new PortalContactInput("Wache", null, null, "0203 4711", false, false, null, null))).Error); // Regeln bestehen weiter

        Assert.True(await _portal.DeleteContactAsync(_access, _siteId, _contactId));
        await using var db = _factory.CreateDbContext();
        Assert.Equal(0, await db.NotificationRules.CountAsync());
    }

    [Fact]
    public async Task Schedule_round_trip_and_validation()
    {
        var weekday = new PortalDay("window", "07:00", "18:00", "09:00", "17:00");
        var days = new Dictionary<string, PortalDay>
        {
            ["monday"] = weekday, ["tuesday"] = weekday, ["wednesday"] = weekday, ["thursday"] = weekday, ["friday"] = weekday,
            ["saturday"] = new("closed"), ["sunday"] = new("closed", "07:00", "08:00"), // Zeiten außerhalb „window“ entfallen
        };
        var r = await _portal.SetScheduleAsync(_access, _siteId, 1, new PortalSchedule(days, new PortalDay("unmonitored")));
        Assert.Null(r.Error);
        var s = (await _portal.GetScheduleAsync(_access, _siteId, 1)).Value!;
        Assert.Equal(weekday, s.Weekdays["friday"]);
        Assert.Equal(new PortalDay("closed"), s.Weekdays["sunday"]);
        Assert.Equal("unmonitored", s.Holiday!.Mode);
        Assert.Equal("unmonitored", (await _portal.GetScheduleAsync(_access, _siteId, 2)).Value!.Weekdays["monday"].Mode);

        days.Remove("sunday");
        Assert.Contains("sunday", (await _portal.SetScheduleAsync(_access, _siteId, 1, new PortalSchedule(days, null))).Error);
        days["sunday"] = new("window", "18:00", "07:00");
        Assert.Contains("nach dem Beginn", (await _portal.SetScheduleAsync(_access, _siteId, 1, new PortalSchedule(days, null))).Error);
        days["sunday"] = new("window", "7 Uhr", "18:00");
        Assert.Contains("HH:mm", (await _portal.SetScheduleAsync(_access, _siteId, 1, new PortalSchedule(days, null))).Error);
        days["sunday"] = new("offen");
        Assert.Contains("Modus", (await _portal.SetScheduleAsync(_access, _siteId, 1, new PortalSchedule(days, null))).Error);
    }

    [Fact]
    public async Task Overrides_can_be_added_listed_and_deleted()
    {
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var created = await _portal.AddOverrideAsync(_access, _siteId, 1,
            new PortalOverrideInput(today.AddDays(2), today.AddDays(4), "window", "10:00", "14:00", Comment: "Inventur"));
        Assert.Null(created.Error);
        var o = created.Value!;
        Assert.Equal("API: Kundenportal", o.CreatedBy);
        Assert.Equal("14:00", o.ArmBy);

        var single = (await _portal.AddOverrideAsync(_access, _siteId, 1, new PortalOverrideInput(today, null, "closed"))).Value!;
        Assert.Equal(today, single.EndDate);
        Assert.Contains("Vergangenheit", (await _portal.AddOverrideAsync(_access, _siteId, 1, new PortalOverrideInput(today.AddDays(-3), today.AddDays(-1), "closed"))).Error);
        Assert.Contains("Ende", (await _portal.AddOverrideAsync(_access, _siteId, 1, new PortalOverrideInput(today.AddDays(5), today.AddDays(3), "closed"))).Error);

        Assert.Equal(2, (await _portal.ListOverridesAsync(_access, _siteId, 1, false)).Value!.Count);
        Assert.Empty((await _portal.ListOverridesAsync(_access, _siteId, 2, false)).Value!);
        Assert.False(await _portal.DeleteOverrideAsync(_access, _siteId, 2, o.Id)); // anderer Bereich
        Assert.True(await _portal.DeleteOverrideAsync(_access, _siteId, 1, o.Id));

        _time.Advance(TimeSpan.FromDays(2));
        Assert.Empty((await _portal.ListOverridesAsync(_access, _siteId, 1, false)).Value!);
        Assert.Single((await _portal.ListOverridesAsync(_access, _siteId, 1, true)).Value!);
    }
}
