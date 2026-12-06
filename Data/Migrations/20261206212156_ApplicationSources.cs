using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ApplicationSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BaseUrl",
                table: "Sources",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CopyOf",
                table: "Objects",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Detail",
                table: "Objects",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Facet",
                table: "Objects",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Login",
                table: "Objects",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Objects_CopyOf",
                table: "Objects",
                column: "CopyOf",
                filter: "\"CopyOf\" IS NOT NULL");

            // Matching application accounts to directory users compares mail addresses and sign-in names without case.
            migrationBuilder.Sql("CREATE INDEX \"IX_Objects_User_Address_Lower\" ON \"Objects\" (lower(\"Address\")) WHERE \"Kind\" = 1 AND \"Address\" IS NOT NULL;");
            migrationBuilder.Sql("CREATE INDEX \"IX_Objects_User_Login_Lower\" ON \"Objects\" (lower(\"Login\")) WHERE \"Kind\" = 1 AND \"Login\" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Objects_User_Login_Lower\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Objects_User_Address_Lower\";");

            migrationBuilder.DropIndex(
                name: "IX_Objects_CopyOf",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "BaseUrl",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "CopyOf",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "Detail",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "Facet",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "Login",
                table: "Objects");
        }
    }
}
