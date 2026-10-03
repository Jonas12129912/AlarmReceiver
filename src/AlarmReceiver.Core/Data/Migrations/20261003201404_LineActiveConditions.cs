using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class LineActiveConditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActiveConditions",
                table: "Lines",
                type: "TEXT",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActiveConditions",
                table: "Lines");
        }
    }
}
