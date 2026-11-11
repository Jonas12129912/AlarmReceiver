using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PushNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PushHandle",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushKey",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushProblem",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushProjectId",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PushRegisteredUtc",
                table: "AppDevices",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushToken",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushTypes",
                table: "AppDevices",
                type: "TEXT",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PushHandle",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushKey",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushProblem",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushProjectId",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushRegisteredUtc",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushToken",
                table: "AppDevices");

            migrationBuilder.DropColumn(
                name: "PushTypes",
                table: "AppDevices");
        }
    }
}
