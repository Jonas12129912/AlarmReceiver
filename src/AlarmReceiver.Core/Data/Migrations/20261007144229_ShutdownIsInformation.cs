using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <summary>
    /// Datenkorrektur ohne Modelländerung: Abschaltung (51H, z. B. Notschärfung auf einer frei gewählten Meldelinie) ist
    /// ein Ereignis ohne Zustand, für das keine Rücksetzung folgt. Linie 0, auf der nur eine Abschaltung hängt, und
    /// Meldelinien, die zuletzt durch eine Abschaltung „ausgelöst“ wurden, werden freigegeben; Abschaltungen der
    /// Zentrale bzw. auf Linie 0 werden neutral eingestuft (auf Meldelinien bleibt die Einstufung nach Linienart).
    /// </summary>
    public partial class ShutdownIsInformation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE Lines SET ActiveConditions = NULL, IsActive = 0
                WHERE Number = 0 AND ActiveConditions IS NOT NULL AND ActiveConditions NOT LIKE '%;%'
                  AND ActiveConditions LIKE '%:51';
                UPDATE Lines SET IsActive = 0
                WHERE Number > 0 AND IsActive = 1 AND Type <> 3
                  AND (SELECT e.MessageCode FROM Events e
                       WHERE e.SiteId = Lines.SiteId AND e.LineNumber = Lines.Number AND e.Kind IN (0, 1)
                       ORDER BY e.Id DESC LIMIT 1) = 81;
                UPDATE Events SET Severity = 0
                WHERE MessageCode IN (81, 209) AND (Kind = 16 OR LineNumber = 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
