using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hostlight.Storage.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class InitialControlPlane : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "enrollment_tokens",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    display_prefix = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    description = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    max_uses = table.Column<int>(type: "integer", nullable: true),
                    uses = table.Column<int>(type: "integer", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_enrollment_tokens", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "agents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    machine_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    host_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    key_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    key_display_prefix = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    agent_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    os_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    os_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    os_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    os_description = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    kernel_version = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    arch = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    cpu_model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    logical_cpus = table.Column<int>(type: "integer", nullable: false),
                    memory_bytes = table.Column<long>(type: "bigint", nullable: false),
                    last_status = table.Column<string>(type: "jsonb", nullable: true),
                    enrollment_token_id = table.Column<Guid>(type: "uuid", nullable: true),
                    enrolled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agents", x => x.id);
                    table.ForeignKey(
                        name: "fk_agents_enrollment_tokens_enrollment_token_id",
                        column: x => x.enrollment_token_id,
                        principalTable: "enrollment_tokens",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agents_enrollment_token_id",
                table: "agents",
                column: "enrollment_token_id");

            migrationBuilder.CreateIndex(
                name: "ix_agents_key_hash",
                table: "agents",
                column: "key_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_agents_tenant_id_machine_id",
                table: "agents",
                columns: new[] { "tenant_id", "machine_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_tokens_token_hash",
                table: "enrollment_tokens",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agents");

            migrationBuilder.DropTable(
                name: "enrollment_tokens");
        }
    }
}
