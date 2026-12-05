using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Acre.Data.Migrations
{
    /// <inheritdoc />
    public partial class SmtpSenderName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SmtpSenderName",
                table: "Settings",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SmtpSenderName",
                table: "Settings");
        }
    }
}
