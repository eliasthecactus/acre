using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class OpenIdProviders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RefreshToken",
                table: "SsoAccounts",
                type: "text",
                nullable: true);

            migrationBuilder.AlterColumn<long>(
                name: "SourceId",
                table: "SignInProviders",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint");

            migrationBuilder.AddColumn<string>(
                name: "Authority",
                table: "SignInProviders",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClientId",
                table: "SignInProviders",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GroupsClaim",
                table: "SignInProviders",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Kind",
                table: "SignInProviders",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "SignInProviders",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Secret",
                table: "SignInProviders",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RefreshToken",
                table: "SsoAccounts");

            migrationBuilder.DropColumn(
                name: "Authority",
                table: "SignInProviders");

            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "SignInProviders");

            migrationBuilder.DropColumn(
                name: "GroupsClaim",
                table: "SignInProviders");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "SignInProviders");

            migrationBuilder.DropColumn(
                name: "Name",
                table: "SignInProviders");

            migrationBuilder.DropColumn(
                name: "Secret",
                table: "SignInProviders");

            migrationBuilder.AlterColumn<long>(
                name: "SourceId",
                table: "SignInProviders",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);
        }
    }
}
