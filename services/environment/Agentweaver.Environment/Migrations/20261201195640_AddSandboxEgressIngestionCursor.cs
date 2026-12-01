using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Environment.Migrations
{
    /// <inheritdoc />
    public partial class AddSandboxEgressIngestionCursor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sandbox_egress_ingestion_cursors",
                schema: "environment",
                columns: table => new
                {
                    source_id = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    initial_boundary = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    scan_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    scan_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    page_time_generated = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    page_record_id = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    scan_active = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sandbox_egress_ingestion_cursors", x => x.source_id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sandbox_egress_ingestion_cursors",
                schema: "environment");
        }
    }
}
