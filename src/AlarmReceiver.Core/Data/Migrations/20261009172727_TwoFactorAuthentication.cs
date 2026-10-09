using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlarmReceiver.Core.Data.Migrations
{
    /// <summary>
    /// Zwei-Faktor-Anmeldung (TOTP) und Pflicht-Passwortwechsel. Bestehende Benutzer: 2FA erforderlich (wird bei der
    /// nächsten Anmeldung eingerichtet), ausgenommen der Erstbenutzer „admin“; kein Passwortwechsel verlangt.
    /// </summary>
    public partial class TwoFactorAuthentication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedTotpSecret",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecoveryCodesHash",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TotpLastStep",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "TwoFactorRequired",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            // Erstbenutzer „admin“: 2FA liegt in der Verantwortung des Einrichters
            migrationBuilder.Sql("UPDATE Users SET TwoFactorRequired = 0 WHERE UserName = 'admin';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ProtectedTotpSecret",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "RecoveryCodesHash",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "TotpLastStep",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "TwoFactorRequired",
                table: "Users");
        }
    }
}
