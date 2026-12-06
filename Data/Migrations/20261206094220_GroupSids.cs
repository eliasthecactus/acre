using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class GroupSids : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Sid",
                table: "Objects",
                type: "character varying(184)",
                maxLength: 184,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Objects_Sid",
                table: "Objects",
                column: "Sid",
                filter: "\"Sid\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Objects_Sid",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "Sid",
                table: "Objects");
        }
    }
}
