using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class SmtpSecurityMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SmtpSecurity",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // 0 = implicit TLS, 1 = STARTTLS, as before.
            migrationBuilder.Sql("UPDATE \"Settings\" SET \"SmtpSecurity\" = 1 WHERE \"SmtpStartTls\";");

            migrationBuilder.DropColumn(
                name: "SmtpStartTls",
                table: "Settings");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SmtpStartTls",
                table: "Settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Unencrypted has no equivalent before this version; it falls back to STARTTLS.
            migrationBuilder.Sql("UPDATE \"Settings\" SET \"SmtpStartTls\" = \"SmtpSecurity\" <> 0;");

            migrationBuilder.DropColumn(
                name: "SmtpSecurity",
                table: "Settings");
        }
    }
}
