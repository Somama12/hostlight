using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hostlight.Storage.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class RepeatNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "repeat_interval_seconds",
                table: "alert_rules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_notified_at",
                table: "alert_instances",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "repeat_interval_seconds",
                table: "alert_rules");

            migrationBuilder.DropColumn(
                name: "last_notified_at",
                table: "alert_instances");
        }
    }
}
