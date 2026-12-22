using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class FolderRuleExpressions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UseRegex",
                table: "FolderRules",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UseRegex",
                table: "FolderRules");
        }
    }
}
