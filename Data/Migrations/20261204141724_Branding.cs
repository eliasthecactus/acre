using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class Branding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BrandBase",
                table: "Settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "neutral");

            migrationBuilder.AddColumn<string>(
                name: "BrandColor",
                table: "Settings",
                type: "character varying(7)",
                maxLength: 7,
                nullable: false,
                defaultValue: "#0f766e");

            migrationBuilder.AddColumn<string>(
                name: "BrandFont",
                table: "Settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "inter");

            migrationBuilder.AddColumn<string>(
                name: "BrandName",
                table: "Settings",
                type: "character varying(80)",
                maxLength: 80,
                nullable: false,
                defaultValue: "Acre");

            migrationBuilder.AddColumn<string>(
                name: "BrandRadius",
                table: "Settings",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "default");

            migrationBuilder.AddColumn<int>(
                name: "BrandVersion",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "SupportEmail",
                table: "Settings",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BrandAssets",
                columns: table => new
                {
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BrandAssets", x => x.Kind);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BrandAssets");

            migrationBuilder.DropColumn(
                name: "BrandBase",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BrandColor",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BrandFont",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BrandName",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BrandRadius",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "BrandVersion",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "SupportEmail",
                table: "Settings");
        }
    }
}
