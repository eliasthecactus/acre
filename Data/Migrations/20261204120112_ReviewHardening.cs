using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReviewHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Outbox_Alerts_AlertId",
                table: "Outbox");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_AlertId",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "AlertId",
                table: "Outbox");

            migrationBuilder.AddColumn<bool>(
                name: "UseGlobalCatalog",
                table: "Sources",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Language",
                table: "Settings",
                type: "text",
                nullable: false,
                defaultValue: "en");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "Outbox",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "Payload",
                table: "Outbox",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Foreign",
                table: "Objects",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Language",
                table: "Objects",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NotifiedRevision",
                table: "Alerts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Existing jobs were created no later than they first became due.
            migrationBuilder.Sql("UPDATE \"Outbox\" SET \"CreatedAt\" = \"DueAt\";");
            // Old alert jobs carried no payload; the digest is rebuilt from the open alerts on the next pass.
            migrationBuilder.Sql($"UPDATE \"Outbox\" SET \"State\" = {(int)JobState.Cancelled} WHERE \"Kind\" = {(int)JobKind.Alert} AND \"State\" = {(int)JobState.Pending};");

            // Audit events are append-only. Retention may still delete old rows.
            migrationBuilder.Sql("""
                CREATE FUNCTION acre_audit_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'Audit events cannot be changed.';
                END $$;
                CREATE TRIGGER "Audit_Immutable" BEFORE UPDATE ON "Audit"
                    FOR EACH ROW EXECUTE FUNCTION acre_audit_immutable();
                """);

            migrationBuilder.CreateTable(
                name: "AlertEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AlertKey = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Message = table.Column<string>(type: "text", nullable: false),
                    Link = table.Column<string>(type: "text", nullable: true),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClearedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Objects_Foreign_ExternalId",
                table: "Objects",
                column: "ExternalId",
                filter: "\"Foreign\"");

            migrationBuilder.CreateIndex(
                name: "IX_AlertEvents_AlertKey_ClearedAt",
                table: "AlertEvents",
                columns: new[] { "AlertKey", "ClearedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AlertEvents_OpenedAt",
                table: "AlertEvents",
                column: "OpenedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "Audit_Immutable" ON "Audit";
                DROP FUNCTION IF EXISTS acre_audit_immutable();
                """);

            migrationBuilder.DropTable(
                name: "AlertEvents");

            migrationBuilder.DropIndex(
                name: "IX_Objects_Foreign_ExternalId",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "UseGlobalCatalog",
                table: "Sources");

            migrationBuilder.DropColumn(
                name: "Language",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "Payload",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "Foreign",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "Language",
                table: "Objects");

            migrationBuilder.DropColumn(
                name: "NotifiedRevision",
                table: "Alerts");

            migrationBuilder.AddColumn<long>(
                name: "AlertId",
                table: "Outbox",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_AlertId",
                table: "Outbox",
                column: "AlertId");

            migrationBuilder.AddForeignKey(
                name: "FK_Outbox_Alerts_AlertId",
                table: "Outbox",
                column: "AlertId",
                principalTable: "Alerts",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
