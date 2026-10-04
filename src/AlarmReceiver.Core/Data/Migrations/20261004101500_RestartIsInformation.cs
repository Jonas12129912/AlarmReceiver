using AlarmReceiver.Core.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <summary>
    /// Datenkorrektur ohne Modelländerung: Neustart/Wiederanlauf (53H) und Rücksetzen (52H) sind Informationen ohne
    /// Zustand. Linie 0, auf der nur ein solcher „Zustand“ hängt, wird freigegeben; die Meldungen werden neutral eingestuft.
    /// </summary>
    [DbContext(typeof(AlarmDbContext))]
    [Migration("20261004101500_RestartIsInformation")]
    public partial class RestartIsInformation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE Lines SET ActiveConditions = NULL, IsActive = 0
                WHERE Number = 0 AND ActiveConditions IS NOT NULL AND ActiveConditions NOT LIKE '%;%'
                  AND (ActiveConditions LIKE '%:52' OR ActiveConditions LIKE '%:53');
                UPDATE Events SET Severity = 0 WHERE MessageCode IN (82, 83);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
