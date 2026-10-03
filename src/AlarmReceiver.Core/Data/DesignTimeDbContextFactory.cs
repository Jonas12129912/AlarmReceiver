using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AlarmReceiver.Core.Data;

/// <summary>Nur für "dotnet ef migrations".</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AlarmDbContext>
{
    public AlarmDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AlarmDbContext>().UseSqlite("Data Source=design.db").Options);
}
