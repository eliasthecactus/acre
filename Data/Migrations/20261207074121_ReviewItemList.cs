using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReviewItemList : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastReviewedAt",
                table: "GroupSettings",
                type: "timestamp with time zone",
                nullable: true);

            // Backfill from the decisions still kept; later decisions set it directly.
            migrationBuilder.Sql("""
                INSERT INTO "GroupSettings" ("GroupId")
                SELECT DISTINCT r."GroupId" FROM "Reviews" r JOIN "Decisions" d ON d."ReviewId" = r."Id"
                WHERE NOT EXISTS (SELECT 1 FROM "GroupSettings" s WHERE s."GroupId" = r."GroupId");
                UPDATE "GroupSettings" s SET "LastReviewedAt" = x.at
                FROM (SELECT r."GroupId", max(d."At") AS at FROM "Reviews" r JOIN "Decisions" d ON d."ReviewId" = r."Id" GROUP BY r."GroupId") x
                WHERE s."GroupId" = x."GroupId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastReviewedAt",
                table: "GroupSettings");
        }
    }
}
