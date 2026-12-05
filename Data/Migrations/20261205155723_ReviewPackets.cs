using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReviewPackets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MailDailyLimit",
                table: "Settings",
                type: "integer",
                nullable: false,
                defaultValue: 50);

            migrationBuilder.AddColumn<string>(
                name: "MailPauseReason",
                table: "Settings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MailPaused",
                table: "Settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MailPausedAt",
                table: "Settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MailResumedAt",
                table: "Settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AnnouncedAt",
                table: "Reviews",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PacketId",
                table: "Reviews",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "LinkId",
                table: "Outbox",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PacketId",
                table: "Outbox",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Recipient",
                table: "Outbox",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Packets",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OwnerId = table.Column<long>(type: "bigint", nullable: true),
                    Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    OccurrenceAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FirstMailAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastMailAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReminderQueued = table.Column<bool>(type: "boolean", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Packets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Packets_Objects_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "Objects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PacketLinks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PacketId = table.Column<long>(type: "bigint", nullable: false),
                    Digest = table.Column<string>(type: "text", nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PacketLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PacketLinks_Packets_PacketId",
                        column: x => x.PacketId,
                        principalTable: "Packets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Reviews_PacketId",
                table: "Reviews",
                column: "PacketId");

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_LinkId",
                table: "Outbox",
                column: "LinkId");

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_PacketId_State",
                table: "Outbox",
                columns: new[] { "PacketId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_Recipient_AcceptedAt",
                table: "Outbox",
                columns: new[] { "Recipient", "AcceptedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PacketLinks_Digest",
                table: "PacketLinks",
                column: "Digest",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PacketLinks_PacketId_RevokedAt",
                table: "PacketLinks",
                columns: new[] { "PacketId", "RevokedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Packets_ClosedAt_OwnerId",
                table: "Packets",
                columns: new[] { "ClosedAt", "OwnerId" });

            migrationBuilder.CreateIndex(
                name: "IX_Packets_OwnerId",
                table: "Packets",
                column: "OwnerId");

            migrationBuilder.AddForeignKey(
                name: "FK_Outbox_PacketLinks_LinkId",
                table: "Outbox",
                column: "LinkId",
                principalTable: "PacketLinks",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Outbox_Packets_PacketId",
                table: "Outbox",
                column: "PacketId",
                principalTable: "Packets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Reviews_Packets_PacketId",
                table: "Reviews",
                column: "PacketId",
                principalTable: "Packets",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // Earlier releases queued one invitation and one reminder per review. None of those is sent any more.
            migrationBuilder.Sql("""
                UPDATE "Outbox" SET "State" = 3, "ProtectedToken" = NULL
                WHERE "State" = 0 AND "Kind" IN (0, 1);
                """);

            // Every open review joins the packet of its recipient and schedule occurrence. A review counts as announced
            // when a mail for it was accepted for its current mailbox; the rest is announced in one bundled mail.
            migrationBuilder.Sql("""
                INSERT INTO "Packets" ("OwnerId", "Email", "OccurrenceAt", "OpenedAt", "ChangedAt", "ReminderQueued")
                SELECT "RoutedOwnerId", "RoutedEmail", "OccurrenceAt", min("OpenedAt"), now(), bool_or("ReminderQueued")
                FROM "Reviews"
                WHERE "State" = 1 AND "RoutedEmail" IS NOT NULL
                GROUP BY "RoutedOwnerId", "RoutedEmail", "OccurrenceAt";

                UPDATE "Reviews" r SET "PacketId" = p."Id",
                    "AnnouncedAt" = (
                        SELECT max(j."AcceptedAt") FROM "Outbox" j
                        JOIN "Invitations" i ON i."Id" = j."InvitationId"
                        WHERE j."ReviewId" = r."Id" AND j."Kind" = 0 AND j."AcceptedAt" IS NOT NULL AND i."Email" = r."RoutedEmail")
                FROM "Packets" p
                WHERE r."State" = 1 AND r."RoutedEmail" IS NOT NULL
                    AND p."OwnerId" IS NOT DISTINCT FROM r."RoutedOwnerId"
                    AND p."Email" = r."RoutedEmail"
                    AND p."OccurrenceAt" IS NOT DISTINCT FROM r."OccurrenceAt";

                UPDATE "Packets" p SET "FirstMailAt" = s.first, "LastMailAt" = s.last
                FROM (SELECT "PacketId", min("AnnouncedAt") AS first, max("AnnouncedAt") AS last
                      FROM "Reviews" WHERE "PacketId" IS NOT NULL GROUP BY "PacketId") s
                WHERE p."Id" = s."PacketId" AND s.first IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Outbox_PacketLinks_LinkId",
                table: "Outbox");

            migrationBuilder.DropForeignKey(
                name: "FK_Outbox_Packets_PacketId",
                table: "Outbox");

            migrationBuilder.DropForeignKey(
                name: "FK_Reviews_Packets_PacketId",
                table: "Reviews");

            migrationBuilder.DropTable(
                name: "PacketLinks");

            migrationBuilder.DropTable(
                name: "Packets");

            migrationBuilder.DropIndex(
                name: "IX_Reviews_PacketId",
                table: "Reviews");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_LinkId",
                table: "Outbox");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_PacketId_State",
                table: "Outbox");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_Recipient_AcceptedAt",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "MailDailyLimit",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailPauseReason",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailPaused",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailPausedAt",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "MailResumedAt",
                table: "Settings");

            migrationBuilder.DropColumn(
                name: "AnnouncedAt",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "PacketId",
                table: "Reviews");

            migrationBuilder.DropColumn(
                name: "LinkId",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "PacketId",
                table: "Outbox");

            migrationBuilder.DropColumn(
                name: "Recipient",
                table: "Outbox");
        }
    }
}
