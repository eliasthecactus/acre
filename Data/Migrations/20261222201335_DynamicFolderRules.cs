using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class DynamicFolderRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "FolderRuleId",
                table: "GroupSettings",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RootPinned",
                table: "GroupSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "FolderRules",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    FolderId = table.Column<long>(type: "bigint", nullable: true),
                    LostFolder = table.Column<string>(type: "text", nullable: true),
                    Patterns = table.Column<string>(type: "text", nullable: false),
                    Exceptions = table.Column<string>(type: "text", nullable: true),
                    SourceId = table.Column<long>(type: "bigint", nullable: true),
                    Type = table.Column<string>(type: "text", nullable: true),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FolderRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FolderRules_Folders_FolderId",
                        column: x => x.FolderId,
                        principalTable: "Folders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FolderRules_Sources_SourceId",
                        column: x => x.SourceId,
                        principalTable: "Sources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GroupSettings_FolderRuleId",
                table: "GroupSettings",
                column: "FolderRuleId");

            migrationBuilder.CreateIndex(
                name: "IX_FolderRules_FolderId",
                table: "FolderRules",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_FolderRules_SourceId",
                table: "FolderRules",
                column: "SourceId");

            migrationBuilder.AddForeignKey(
                name: "FK_GroupSettings_FolderRules_FolderRuleId",
                table: "GroupSettings",
                column: "FolderRuleId",
                principalTable: "FolderRules",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_GroupSettings_FolderRules_FolderRuleId",
                table: "GroupSettings");

            migrationBuilder.DropTable(
                name: "FolderRules");

            migrationBuilder.DropIndex(
                name: "IX_GroupSettings_FolderRuleId",
                table: "GroupSettings");

            migrationBuilder.DropColumn(
                name: "FolderRuleId",
                table: "GroupSettings");

            migrationBuilder.DropColumn(
                name: "RootPinned",
                table: "GroupSettings");
        }
    }
}
