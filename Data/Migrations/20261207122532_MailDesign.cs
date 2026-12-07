using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class MailDesign : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MailHeader",
                table: "Settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "logo");

            migrationBuilder.AddColumn<string>(
                name: "MailSignatureDe",
                table: "Settings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MailSignatureEn",
                table: "Settings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MailTemplate",
                table: "Settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "standard");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MailHeader",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailSignatureDe",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailSignatureEn",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailTemplate",
                table: "Settings");
        }
    }
}
