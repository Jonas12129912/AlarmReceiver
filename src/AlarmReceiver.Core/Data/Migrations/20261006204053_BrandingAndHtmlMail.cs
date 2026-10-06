using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class BrandingAndHtmlMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HtmlMail",
                table: "SmtpSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: true); // bestehende Einstellungen: HTML-Mail wie bei neuen

            migrationBuilder.AddColumn<string>(
                name: "SignatureHtml",
                table: "SmtpSettings",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsHtml",
                table: "Outbox",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Branding",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AccentColor = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    HeaderColor = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    HeaderTextColor = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    LogoData = table.Column<byte[]>(type: "BLOB", nullable: true),
                    LogoContentType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    LogoUpdatedUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Branding", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Branding");

            migrationBuilder.DropColumn(
                name: "HtmlMail",
                table: "SmtpSettings");

            migrationBuilder.DropColumn(
                name: "SignatureHtml",
                table: "SmtpSettings");

            migrationBuilder.DropColumn(
                name: "IsHtml",
                table: "Outbox");
        }
    }
}
