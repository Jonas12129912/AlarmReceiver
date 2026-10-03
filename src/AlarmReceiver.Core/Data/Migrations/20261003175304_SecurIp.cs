using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class SecurIp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "IdentNumber",
                table: "Sites",
                type: "TEXT",
                maxLength: 32,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32);

            migrationBuilder.AddColumn<int>(
                name: "ClockOffsetSeconds",
                table: "Sites",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeviceInfo",
                table: "Sites",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedInitKey",
                table: "Sites",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedMasterKey",
                table: "Sites",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Protocol",
                table: "Sites",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SecurIpCommissionedUtc",
                table: "Sites",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SecurIpIdentifier",
                table: "Sites",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sites_SecurIpIdentifier",
                table: "Sites",
                column: "SecurIpIdentifier",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Sites_SecurIpIdentifier",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "ClockOffsetSeconds",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "DeviceInfo",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "ProtectedInitKey",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "ProtectedMasterKey",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "Protocol",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "SecurIpCommissionedUtc",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "SecurIpIdentifier",
                table: "Sites");

            migrationBuilder.AlterColumn<string>(
                name: "IdentNumber",
                table: "Sites",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32,
                oldNullable: true);
        }
    }
}
