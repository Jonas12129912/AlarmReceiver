using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class CollectAlarmNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CollectStartUtc",
                table: "Outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CollectedItems",
                table: "Outbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "HeldByOutboxId",
                table: "Outbox",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CollectAlarms",
                table: "Contacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_HeldByOutboxId",
                table: "Outbox",
                column: "HeldByOutboxId");

            migrationBuilder.AddForeignKey(
                name: "FK_Outbox_Outbox_HeldByOutboxId",
                table: "Outbox",
                column: "HeldByOutboxId",
                principalTable: "Outbox",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Outbox_Outbox_HeldByOutboxId",
                table: "Outbox");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_HeldByOutboxId",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "CollectStartUtc",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "CollectedItems",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "HeldByOutboxId",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "CollectAlarms",
                table: "Contacts");
        }
    }
}
