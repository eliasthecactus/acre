using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ExchangeOnlineMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExchangeCertificatePath",
                table: "Settings",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExchangeClientId",
                table: "Settings",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExchangeMailbox",
                table: "Settings",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExchangeSecret",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExchangeTenantId",
                table: "Settings",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MailRoute",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExchangeCertificatePath",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ExchangeClientId",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ExchangeMailbox",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ExchangeSecret",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ExchangeTenantId",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailRoute",
                table: "Settings");
        }
    }
}
