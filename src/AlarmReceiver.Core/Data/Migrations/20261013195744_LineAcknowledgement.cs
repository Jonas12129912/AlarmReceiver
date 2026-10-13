using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class LineAcknowledgement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Latching",
                table: "Lines",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ResetPending",
                table: "Lines",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Unacknowledged",
                table: "Lines",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Bestehende Auslösungen und Zeitfensterverletzungen gelten als nicht quittiert, damit sie nach dem Update
            // weiter blinken und im Bereich „Alarm / Störung“ stehen; bei Linien in Ruhe ist der Merker ohne Wirkung.
            migrationBuilder.Sql("UPDATE Lines SET Unacknowledged = 1 WHERE IsActive = 1 OR ArmViolation = 1;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Latching",
                table: "Lines");

            migrationBuilder.DropColumn(
                name: "ResetPending",
                table: "Lines");

            migrationBuilder.DropColumn(
                name: "Unacknowledged",
                table: "Lines");
        }
    }
}
