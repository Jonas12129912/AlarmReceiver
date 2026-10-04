using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AreasSeverityNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "IsCritical",
                table: "Events",
                newName: "Severity");

            migrationBuilder.AddColumn<int>(
                name: "AreaId",
                table: "ScheduleEntries",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "MustDisarmFrom",
                table: "ScheduleEntries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "MustDisarmUntil",
                table: "ScheduleEntries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConditionKey",
                table: "Outbox",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DelayedUntilUtc",
                table: "Outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AreaId",
                table: "NotificationRules",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Category",
                table: "NotificationRules",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DelayMinutes",
                table: "NotificationRules",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "AreaId",
                table: "Lines",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ArmViolationAreaId",
                table: "Lines",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AreaName",
                table: "Events",
                type: "TEXT",
                maxLength: 220,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Paused",
                table: "Contacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PausedUntil",
                table: "Contacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AreaId",
                table: "CalendarOverrides",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "MustDisarmFrom",
                table: "CalendarOverrides",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "MustDisarmUntil",
                table: "CalendarOverrides",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Areas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SiteId = table.Column<int>(type: "INTEGER", nullable: false),
                    Number = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ArmMonitoringEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    ArmMonitoringToleranceMinutes = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Areas", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Areas_Sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "Sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Datenübernahme: Jedes Objekt erhält Sicherungsbereich 1 mit seiner bisherigen Zeitfensterüberwachung,
            // Zeitplan und Kalender gehören zu diesem Bereich; Linien bleiben bereichsübergreifend.
            migrationBuilder.Sql("""
                INSERT INTO Areas (SiteId, Number, Name, ArmMonitoringEnabled, ArmMonitoringToleranceMinutes)
                SELECT Id, 1, 'Bereich 1', ArmMonitoringEnabled, ArmMonitoringToleranceMinutes FROM Sites;
                UPDATE ScheduleEntries SET AreaId = (SELECT a.Id FROM Areas a WHERE a.SiteId = ScheduleEntries.SiteId);
                UPDATE CalendarOverrides SET AreaId = (SELECT a.Id FROM Areas a WHERE a.SiteId = CalendarOverrides.SiteId);
                """);

            // Bisherige Zeile „Systemereignisse“ (LineId = NULL) auf alle neuen Systemzeilen verteilen:
            // 1 Störung Primärweg, 2 Störung Sekundärweg, 3 Gesamtausfall, 4 Zeitfenster Bereich 1, 5 Gerätemeldungen.
            migrationBuilder.Sql("""
                INSERT INTO NotificationRules (SiteId, LineId, ContactId, Channel, OnActivation, OnRestore, Category, AreaId, DelayMinutes)
                SELECT r.SiteId, NULL, r.ContactId, r.Channel, r.OnActivation, r.OnRestore, c.Cat,
                       CASE WHEN c.Cat = 4 THEN (SELECT a.Id FROM Areas a WHERE a.SiteId = r.SiteId) END, 0
                FROM NotificationRules r
                CROSS JOIN (SELECT 2 AS Cat UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5) c
                WHERE r.LineId IS NULL AND r.Category = 0;
                UPDATE NotificationRules SET Category = 1 WHERE LineId IS NULL AND Category = 0;
                """);

            // Einstufung vorhandener Meldungen (bisher rot = 1): Zeitfenster → 3, Gerätemeldung und Störungs-/Technik-Linien → 1 (gelb), sonst 2 (rot).
            migrationBuilder.Sql("""
                UPDATE Events SET Severity = CASE
                    WHEN Severity = 0 THEN 0
                    WHEN Kind IN (7, 8) THEN 3
                    WHEN Kind = 16 THEN 1
                    WHEN Kind = 0 AND LineType IN (1, 2) THEN 1
                    ELSE 2 END;
                """);

            migrationBuilder.DropColumn(
                name: "ArmMonitoringEnabled",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "ArmMonitoringToleranceMinutes",
                table: "Sites");

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleEntries_AreaId",
                table: "ScheduleEntries",
                column: "AreaId");

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_ConditionKey",
                table: "Outbox",
                column: "ConditionKey");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationRules_AreaId",
                table: "NotificationRules",
                column: "AreaId");

            migrationBuilder.CreateIndex(
                name: "IX_Lines_AreaId",
                table: "Lines",
                column: "AreaId");

            migrationBuilder.CreateIndex(
                name: "IX_CalendarOverrides_AreaId",
                table: "CalendarOverrides",
                column: "AreaId");

            migrationBuilder.CreateIndex(
                name: "IX_Areas_SiteId_Number",
                table: "Areas",
                columns: new[] { "SiteId", "Number" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CalendarOverrides_Areas_AreaId",
                table: "CalendarOverrides",
                column: "AreaId",
                principalTable: "Areas",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Lines_Areas_AreaId",
                table: "Lines",
                column: "AreaId",
                principalTable: "Areas",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_NotificationRules_Areas_AreaId",
                table: "NotificationRules",
                column: "AreaId",
                principalTable: "Areas",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ScheduleEntries_Areas_AreaId",
                table: "ScheduleEntries",
                column: "AreaId",
                principalTable: "Areas",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CalendarOverrides_Areas_AreaId",
                table: "CalendarOverrides");

            migrationBuilder.DropForeignKey(
                name: "FK_Lines_Areas_AreaId",
                table: "Lines");

            migrationBuilder.DropForeignKey(
                name: "FK_NotificationRules_Areas_AreaId",
                table: "NotificationRules");

            migrationBuilder.DropForeignKey(
                name: "FK_ScheduleEntries_Areas_AreaId",
                table: "ScheduleEntries");

            migrationBuilder.DropTable(
                name: "Areas");

            migrationBuilder.DropIndex(
                name: "IX_ScheduleEntries_AreaId",
                table: "ScheduleEntries");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_ConditionKey",
                table: "Outbox");

            migrationBuilder.DropIndex(
                name: "IX_NotificationRules_AreaId",
                table: "NotificationRules");

            migrationBuilder.DropIndex(
                name: "IX_Lines_AreaId",
                table: "Lines");

            migrationBuilder.DropIndex(
                name: "IX_CalendarOverrides_AreaId",
                table: "CalendarOverrides");

            migrationBuilder.DropColumn(
                name: "AreaId",
                table: "ScheduleEntries");

            migrationBuilder.DropColumn(
                name: "MustDisarmFrom",
                table: "ScheduleEntries");

            migrationBuilder.DropColumn(
                name: "MustDisarmUntil",
                table: "ScheduleEntries");

            migrationBuilder.DropColumn(
                name: "ConditionKey",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "DelayedUntilUtc",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "AreaId",
                table: "NotificationRules");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "NotificationRules");

            migrationBuilder.DropColumn(
                name: "DelayMinutes",
                table: "NotificationRules");

            migrationBuilder.DropColumn(
                name: "AreaId",
                table: "Lines");

            migrationBuilder.DropColumn(
                name: "ArmViolationAreaId",
                table: "Lines");

            migrationBuilder.DropColumn(
                name: "AreaName",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "Paused",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "PausedUntil",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "AreaId",
                table: "CalendarOverrides");

            migrationBuilder.DropColumn(
                name: "MustDisarmFrom",
                table: "CalendarOverrides");

            migrationBuilder.DropColumn(
                name: "MustDisarmUntil",
                table: "CalendarOverrides");

            migrationBuilder.RenameColumn(
                name: "Severity",
                table: "Events",
                newName: "IsCritical");

            migrationBuilder.AddColumn<bool>(
                name: "ArmMonitoringEnabled",
                table: "Sites",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ArmMonitoringToleranceMinutes",
                table: "Sites",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }
    }
}
