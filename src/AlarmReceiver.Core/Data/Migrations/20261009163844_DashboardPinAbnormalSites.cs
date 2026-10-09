using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class DashboardPinAbnormalSites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PinAbnormalSites",
                table: "Dashboards",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PinAbnormalSites",
                table: "Dashboards");
        }
    }
}
