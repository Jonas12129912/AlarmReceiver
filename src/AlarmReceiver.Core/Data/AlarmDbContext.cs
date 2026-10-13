using AlarmReceiver.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AlarmReceiver.Core.Data;

public class AlarmDbContext(DbContextOptions<AlarmDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Für Tests: EF-Hinweise zu <c>First</c> ohne Sortierung und zu mehreren Listen in einer Abfrage als Fehler
    /// behandeln, damit solche Abfragen auffallen. Im Betrieb bleiben es Warnungen im Log.
    /// </summary>
    public static bool StrictQueryWarnings { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (StrictQueryWarnings)
            optionsBuilder.ConfigureWarnings(w => w.Throw(
                CoreEventId.FirstWithoutOrderByAndFilterWarning, RelationalEventId.MultipleCollectionIncludeWarning));
    }

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ArmArea> Areas => Set<ArmArea>();
    public DbSet<Line> Lines => Set<Line>();
    public DbSet<TransmissionPath> Paths => Set<TransmissionPath>();
    public DbSet<ArmScheduleEntry> ScheduleEntries => Set<ArmScheduleEntry>();
    public DbSet<CalendarOverride> CalendarOverrides => Set<CalendarOverride>();
    public DbSet<CustomHoliday> CustomHolidays => Set<CustomHoliday>();
    public DbSet<NotificationRule> NotificationRules => Set<NotificationRule>();
    public DbSet<AlarmEvent> Events => Set<AlarmEvent>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Dashboard> Dashboards => Set<Dashboard>();
    public DbSet<DashboardSite> DashboardSites => Set<DashboardSite>();
    public DbSet<ReceiverEndpoint> Endpoints => Set<ReceiverEndpoint>();
    public DbSet<SmtpSettings> SmtpSettings => Set<SmtpSettings>();
    public DbSet<NotificationOutbox> Outbox => Set<NotificationOutbox>();
    public DbSet<SmsGateway> SmsGateways => Set<SmsGateway>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<ApiClient> ApiClients => Set<ApiClient>();
    public DbSet<AppDevice> AppDevices => Set<AppDevice>();
    public DbSet<NotificationTemplate> NotificationTemplates => Set<NotificationTemplate>();
    public DbSet<BrandingSettings> Branding => Set<BrandingSettings>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Site>(e =>
        {
            e.HasIndex(x => x.IdentNumber).IsUnique();
            e.HasIndex(x => x.SecurIpIdentifier).IsUnique();
            e.HasMany(x => x.Contacts).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Areas).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Lines).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Paths).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Schedule).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Overrides).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.NotificationRules).WithOne(x => x.Site).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.AddressLine);
        });

        b.Entity<ArmArea>(e =>
        {
            e.HasIndex(x => new { x.SiteId, x.Number }).IsUnique();
            e.HasMany(x => x.Schedule).WithOne(x => x.Area).HasForeignKey(x => x.AreaId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Overrides).WithOne(x => x.Area).HasForeignKey(x => x.AreaId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.Label);
        });

        b.Entity<Line>(e =>
        {
            e.HasIndex(x => new { x.SiteId, x.Number }).IsUnique();
            e.HasMany(x => x.NotificationRules).WithOne(x => x.Line).HasForeignKey(x => x.LineId).OnDelete(DeleteBehavior.Cascade);
            // Bereich gelöscht → Linie gehört zu allen Bereichen
            e.HasOne(x => x.Area).WithMany().HasForeignKey(x => x.AreaId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<TransmissionPath>(e =>
        {
            e.HasIndex(x => new { x.SiteId, x.Role }).IsUnique();
            e.HasIndex(x => x.KeyNumber);
        });

        b.Entity<NotificationTemplate>().HasIndex(x => new { x.Channel, x.Kind }).IsUnique();

        b.Entity<ApiClient>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasMany(x => x.Sites).WithMany().UsingEntity("ApiClientSites");
        });

        b.Entity<NotificationRule>(e =>
        {
            e.HasOne(x => x.Contact).WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Area).WithMany().HasForeignKey(x => x.AreaId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CalendarOverride>().HasIndex(x => new { x.SiteId, x.StartDate });

        b.Entity<CustomHoliday>(e =>
        {
            e.HasIndex(x => x.Date);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AlarmEvent>(e =>
        {
            e.HasIndex(x => x.ReceivedUtc);
            e.HasIndex(x => new { x.SiteId, x.ReceivedUtc });
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<AppUser>().HasIndex(x => x.UserName).IsUnique();
        b.Entity<AppDevice>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Dashboard>().HasMany(x => x.Sites).WithOne(x => x.Dashboard).HasForeignKey(x => x.DashboardId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<DashboardSite>().HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);

        b.Entity<ReceiverEndpoint>().HasIndex(x => new { x.BindAddress, x.Port }).IsUnique();

        b.Entity<AuditEntry>(e =>
        {
            e.HasIndex(x => x.TimeUtc);
            e.HasIndex(x => x.SiteId);
        });

        b.Entity<NotificationOutbox>(e =>
        {
            e.HasIndex(x => new { x.SentUtc, x.Abandoned });
            e.HasIndex(x => x.ConditionKey);
            e.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.HeldBy).WithMany().HasForeignKey(x => x.HeldByOutboxId).OnDelete(DeleteBehavior.SetNull);
        });

        // Alle DateTime-Werte sind UTC; SQLite liefert sie ohne Kind zurück.
        var utc = new ValueConverter<DateTime, DateTime>(v => v.ToUniversalTime(), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var utcNullable = new ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? v.Value.ToUniversalTime() : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var prop in entity.GetProperties())
            {
                if (prop.ClrType == typeof(DateTime)) prop.SetValueConverter(utc);
                else if (prop.ClrType == typeof(DateTime?)) prop.SetValueConverter(utcNullable);
            }
        }
    }
}
