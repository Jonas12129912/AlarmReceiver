using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AuditLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Audit",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Actor = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Remote = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Area = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    SiteId = table.Column<int>(type: "INTEGER", nullable: true),
                    SiteName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Details = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Audit", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Audit_SiteId",
                table: "Audit",
                column: "SiteId");

            migrationBuilder.CreateIndex(
                name: "IX_Audit_TimeUtc",
                table: "Audit",
                column: "TimeUtc");

            // Protokolleinträge werden nur angefügt; Löschen nur durch die Bereinigung nach Ablauf der Aufbewahrungsfrist.
            migrationBuilder.Sql("""
                CREATE TRIGGER Audit_NoUpdate BEFORE UPDATE ON Audit
                BEGIN SELECT RAISE(ABORT, 'Protokolleinträge können nicht geändert werden'); END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Audit_NoUpdate;");
            migrationBuilder.DropTable(
                name: "Audit");
        }
    }
}
