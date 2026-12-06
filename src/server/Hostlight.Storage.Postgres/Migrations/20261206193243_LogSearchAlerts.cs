using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hostlight.Storage.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class LogSearchAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "query",
                table: "alert_rules",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "query",
                table: "alert_rules");
        }
    }
}
