using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ChangePolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ChangeMailSlotAt",
                table: "Settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChangeMailTimes",
                table: "Settings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "07:00,13:00");

            migrationBuilder.AddColumn<int>(
                name: "ChangePolicy",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ChangesFrom",
                table: "Reviews",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ChangePolicy",
                table: "GroupSettings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "GroupSettings",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ChangePolicy",
                table: "Folders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleJson",
                table: "Folders",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "HandledAt",
                table: "Changes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Changes_Unhandled",
                table: "Changes",
                column: "HandledAt",
                filter: "\"HandledAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Changes_Unhandled",
                table: "Changes");

            migrationBuilder.DropColumn(
                name: "ChangeMailSlotAt",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ChangeMailTimes",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ChangePolicy",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "ChangesFrom",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "ChangePolicy",
                table: "GroupSettings");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "GroupSettings");

            migrationBuilder.DropColumn(
                name: "ChangePolicy",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "ScheduleJson",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "HandledAt",
                table: "Changes");
        }
    }
}
