using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Environment.Migrations
{
    /// <inheritdoc />
    public partial class PlatformPolicyEnrolledTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "registry_revision",
                schema: "environment",
                table: "platform_policy_coordination",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddCheckConstraint(
                name: "ck_environment_platform_policy_coordination_registry",
                schema: "environment",
                table: "platform_policy_coordination",
                sql: "registry_revision >= 0");

            migrationBuilder.CreateTable(
                name: "platform_policy_enrolled_targets",
                schema: "environment",
                columns: table => new
                {
                    singleton_id = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    target_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    physical_target = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    @namespace = table.Column<string>(name: "namespace", type: "character varying(63)", maxLength: 63, nullable: false),
                    namespace_uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    cluster_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    guard_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    seal_epoch = table.Column<long>(type: "bigint", nullable: false),
                    profile_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    pinned_guard_public_key_pem = table.Column<string>(type: "text", nullable: false),
                    registry_revision = table.Column<long>(type: "bigint", nullable: false),
                    authenticated_principal = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    actor_label = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    enrolled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_enrolled_targets", x => x.singleton_id);
                    table.CheckConstraint("ck_environment_platform_policy_enrolled_targets_singleton", "singleton_id");
                    table.CheckConstraint("ck_environment_platform_policy_enrolled_targets_seal", "seal_epoch > 0 AND registry_revision > 0");
                    table.CheckConstraint("ck_environment_platform_policy_enrolled_targets_hashes", "guard_digest ~ '^[0-9a-f]{64}$' AND profile_digest ~ '^[0-9a-f]{64}$'");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "platform_policy_enrolled_targets",
                schema: "environment");

            migrationBuilder.DropCheckConstraint(
                name: "ck_environment_platform_policy_coordination_registry",
                schema: "environment",
                table: "platform_policy_coordination");

            migrationBuilder.DropColumn(
                name: "registry_revision",
                schema: "environment",
                table: "platform_policy_coordination");
        }
    }
}
