using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Projects.Config.Migrations
{
    /// <inheritdoc />
    public partial class AddModelProviderRemovals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_model_providers_state",
                schema: "projects_config",
                table: "model_providers");
            migrationBuilder.AddColumn<long>(
                name: "removal_fence",
                schema: "projects_config",
                table: "model_providers",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "model_provider_removals",
                schema: "projects_config",
                columns: table => new
                {
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    project_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    expected_revision = table.Column<long>(type: "bigint", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    issuer = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    actor_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    request_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    intent_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    configuration_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    credential_slot_id = table.Column<Guid>(type: "uuid", nullable: true),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    receipt_outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    receipt_credential_slot_id = table.Column<Guid>(type: "uuid", nullable: true),
                    receipt_credential_revision = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_provider_removals", x => x.operation_id);
                    table.CheckConstraint("ck_model_provider_removals_fingerprints", "request_fingerprint ~ '^[0-9a-f]{64}$' AND intent_fingerprint ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_model_provider_removals_outcome", "(state = 'Pending' AND completed_at IS NULL AND receipt_outcome IS NULL AND receipt_credential_slot_id IS NULL AND receipt_credential_revision IS NULL) OR (state = 'Completed' AND completed_at IS NOT NULL AND ((receipt_outcome = 'NoSlot' AND receipt_credential_slot_id IS NULL AND receipt_credential_revision IS NULL) OR (receipt_outcome = 'SlotDisabled' AND receipt_credential_slot_id IS NOT NULL AND receipt_credential_revision > 0)))");
                    table.CheckConstraint("ck_model_provider_removals_revision", "expected_revision > 0 AND expected_revision < 9223372036854775807");
                    table.CheckConstraint("ck_model_provider_removals_scope_project", "(scope = 'Platform' AND project_id IS NULL) OR (scope = 'Project' AND project_id IS NOT NULL)");
                    table.CheckConstraint("ck_model_provider_removals_state", "state IN ('Pending', 'Completed')");
                    table.ForeignKey(
                        name: "FK_model_provider_removals_model_provider_revisions_provider_i~",
                        columns: x => new { x.provider_id, x.expected_revision },
                        principalSchema: "projects_config",
                        principalTable: "model_provider_revisions",
                        principalColumns: new[] { "provider_id", "provider_revision" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_model_providers_state",
                schema: "projects_config",
                table: "model_providers",
                sql: "state IN ('Draft', 'Available', 'Disabled')");

            migrationBuilder.CreateIndex(
                name: "IX_model_provider_removals_provider_id",
                schema: "projects_config",
                table: "model_provider_removals",
                column: "provider_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_model_provider_removals_provider_id_expected_revision",
                schema: "projects_config",
                table: "model_provider_removals",
                columns: new[] { "provider_id", "expected_revision" });

            migrationBuilder.CreateIndex(
                name: "IX_model_provider_removals_state",
                schema: "projects_config",
                table: "model_provider_removals",
                column: "state");

            migrationBuilder.CreateTable(
                name: "model_provider_operation_ids",
                schema: "projects_config",
                columns: table => new
                {
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_provider_operation_ids", x => x.operation_id);
                });

            migrationBuilder.Sql("""
                CREATE FUNCTION projects_config.reserve_model_provider_operation_id()
                RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $function$
                BEGIN
                    IF TG_TABLE_NAME = 'model_provider_credential_preflights' THEN
                        IF EXISTS (
                            SELECT 1 FROM projects_config.model_provider_operation_ids operation
                            WHERE operation.operation_id = NEW.operation_id
                              AND operation.owner = 'credential') THEN
                            RETURN NEW;
                        END IF;
                        INSERT INTO projects_config.model_provider_operation_ids(operation_id, owner)
                        VALUES (NEW.operation_id, 'credential');
                        RETURN NEW;
                    END IF;
                    IF TG_TABLE_NAME IN ('model_provider_revisions', 'model_provider_credential_operations')
                       AND EXISTS (
                           SELECT 1 FROM projects_config.model_provider_operation_ids operation
                           WHERE operation.operation_id = NEW.operation_id
                             AND operation.owner = 'credential') THEN
                        RETURN NEW;
                    END IF;
                    IF TG_TABLE_NAME = 'model_provider_revisions' THEN
                        IF EXISTS (
                            SELECT 1
                            FROM projects_config.model_provider_operation_ids operation
                            JOIN projects_config.model_provider_removals removal
                              ON removal.operation_id = operation.operation_id
                            WHERE operation.operation_id = NEW.operation_id
                              AND operation.owner = 'removal'
                              AND removal.provider_id = NEW.provider_id
                              AND removal.state IN ('Pending', 'Completed')
                              AND removal.intent_fingerprint = NEW.request_fingerprint
                              AND NEW.provider_revision = removal.expected_revision + 1) THEN
                            RETURN NEW;
                        END IF;
                    END IF;
                    INSERT INTO projects_config.model_provider_operation_ids(operation_id, owner)
                    VALUES (
                        NEW.operation_id,
                        CASE WHEN TG_TABLE_NAME = 'model_provider_removals' THEN 'removal' ELSE 'credential' END);
                    RETURN NEW;
                EXCEPTION WHEN unique_violation THEN
                    RAISE EXCEPTION 'provider operation ID is already used'
                        USING ERRCODE = '23505', CONSTRAINT = 'ux_model_provider_operation_id';
                END;
                $function$;
                REVOKE ALL ON FUNCTION projects_config.reserve_model_provider_operation_id() FROM PUBLIC;
                INSERT INTO projects_config.model_provider_operation_ids(operation_id, owner)
                SELECT operation_id, 'model_provider_revisions'
                FROM projects_config.model_provider_revisions
                WHERE operation_id IS NOT NULL
                ON CONFLICT DO NOTHING;
                INSERT INTO projects_config.model_provider_operation_ids(operation_id, owner)
                SELECT operation_id, 'model_provider_credential_operations'
                FROM projects_config.model_provider_credential_operations
                ON CONFLICT DO NOTHING;
                CREATE TRIGGER model_provider_revisions_operation_id_reservation
                BEFORE INSERT ON projects_config.model_provider_revisions
                FOR EACH ROW EXECUTE FUNCTION projects_config.reserve_model_provider_operation_id();
                CREATE TRIGGER model_provider_credential_operations_id_reservation
                BEFORE INSERT ON projects_config.model_provider_credential_operations
                FOR EACH ROW EXECUTE FUNCTION projects_config.reserve_model_provider_operation_id();
                CREATE TRIGGER model_provider_credential_preflights_id_reservation
                BEFORE INSERT ON projects_config.model_provider_credential_preflights
                FOR EACH ROW EXECUTE FUNCTION projects_config.reserve_model_provider_operation_id();
                CREATE TRIGGER model_provider_removals_operation_id_reservation
                BEFORE INSERT ON projects_config.model_provider_removals
                FOR EACH ROW EXECUTE FUNCTION projects_config.reserve_model_provider_operation_id();

                CREATE FUNCTION projects_config.guard_model_provider_removal()
                RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $function$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'provider removal records are immutable' USING ERRCODE = '55000';
                    END IF;
                    IF TG_OP = 'INSERT' AND (NEW.state <> 'Pending' OR NEW.completed_at IS NOT NULL) THEN
                        RAISE EXCEPTION 'provider removal initial state is invalid' USING ERRCODE = '23514';
                    END IF;
                    IF TG_OP = 'UPDATE' THEN
                        IF ROW(NEW.operation_id, NEW.provider_id, NEW.scope, NEW.project_id, NEW.expected_revision,
                               NEW.tenant_id, NEW.issuer, NEW.actor_id, NEW.request_fingerprint,
                               NEW.intent_fingerprint, NEW.configuration_hash, NEW.credential_slot_id, NEW.accepted_at)
                           IS DISTINCT FROM
                           ROW(OLD.operation_id, OLD.provider_id, OLD.scope, OLD.project_id, OLD.expected_revision,
                               OLD.tenant_id, OLD.issuer, OLD.actor_id, OLD.request_fingerprint,
                               OLD.intent_fingerprint, OLD.configuration_hash, OLD.credential_slot_id, OLD.accepted_at)
                           OR OLD.state IS DISTINCT FROM 'Pending' OR NEW.state IS DISTINCT FROM 'Completed'
                           OR NEW.completed_at IS NULL
                           OR (
                               (OLD.credential_slot_id IS NOT NULL
                                AND NEW.receipt_outcome = 'SlotDisabled'
                                AND NEW.receipt_credential_slot_id = OLD.credential_slot_id
                                AND NEW.receipt_credential_revision IS NOT NULL
                                AND NEW.receipt_credential_revision > 0)
                               OR
                               (OLD.credential_slot_id IS NULL
                                AND ((NEW.receipt_outcome = 'NoSlot'
                                      AND NEW.receipt_credential_slot_id IS NULL
                                      AND NEW.receipt_credential_revision IS NULL)
                                     OR
                                     (NEW.receipt_outcome = 'SlotDisabled'
                                      AND NEW.receipt_credential_slot_id IS NOT NULL
                                      AND NEW.receipt_credential_revision IS NOT NULL
                                      AND NEW.receipt_credential_revision > 0)))
                           ) IS NOT TRUE THEN
                            RAISE EXCEPTION 'provider removal transition is invalid' USING ERRCODE = '23514';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $function$;
                REVOKE ALL ON FUNCTION projects_config.guard_model_provider_removal() FROM PUBLIC;
                CREATE TRIGGER model_provider_removals_immutable
                BEFORE INSERT OR UPDATE OR DELETE ON projects_config.model_provider_removals
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_model_provider_removal();

                CREATE FUNCTION projects_config.check_model_provider_removal_completion()
                RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $function$
                BEGIN
                    IF NEW.state = 'Completed' THEN
                        IF NOT EXISTS (
                            SELECT 1
                            FROM projects_config.model_providers head
                            JOIN projects_config.model_provider_revisions revision
                              ON revision.provider_id = head.provider_id
                             AND revision.provider_revision = head.current_revision
                            WHERE head.provider_id = NEW.provider_id
                              AND head.scope = NEW.scope
                              AND head.project_id IS NOT DISTINCT FROM NEW.project_id
                              AND head.state = 'Disabled'
                              AND head.current_revision = NEW.expected_revision + 1
                              AND revision.scope = NEW.scope
                              AND revision.project_id IS NOT DISTINCT FROM NEW.project_id
                              AND revision.operation_id = NEW.operation_id
                              AND revision.request_fingerprint = NEW.intent_fingerprint
                              AND revision.credential_version IS NULL
                              AND revision.credential_slot_id IS NULL
                              AND revision.credential_secret_id IS NULL
                              AND revision.rate_card_pin_json IS NULL) THEN
                            RAISE EXCEPTION 'provider removal completion is inconsistent'
                                USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_removal_completion';
                        END IF;
                    END IF;
                    RETURN NULL;
                END;
                $function$;
                REVOKE ALL ON FUNCTION projects_config.check_model_provider_removal_completion() FROM PUBLIC;
                CREATE CONSTRAINT TRIGGER model_provider_removals_completion_consistency
                AFTER INSERT OR UPDATE ON projects_config.model_provider_removals DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION projects_config.check_model_provider_removal_completion();

                DO $provider_pair$
                DECLARE
                    source text;
                    marker text := 'BEGIN';
                    removal_guard text := $guard$
                    IF to_regclass('projects_config.model_provider_removals') IS NOT NULL THEN
                    IF TG_TABLE_NAME = 'model_providers' THEN
                        IF NEW.current_revision = OLD.current_revision
                           AND NEW.removal_fence = OLD.removal_fence + 1
                           AND ROW(NEW.provider_id, NEW.scope, NEW.project_id, NEW.display_name,
                                   NEW.type, NEW.base_url, NEW.deployment, NEW.wire_api,
                                   NEW.azure_api_version, NEW.reasoning_efforts,
                                   NEW.prompt_capacity_tokens, NEW.state, NEW.created_by_actor_id,
                                   NEW.created_at, NEW.updated_by_actor_id, NEW.updated_at)
                               IS NOT DISTINCT FROM
                               ROW(OLD.provider_id, OLD.scope, OLD.project_id, OLD.display_name,
                                   OLD.type, OLD.base_url, OLD.deployment, OLD.wire_api,
                                   OLD.azure_api_version, OLD.reasoning_efforts,
                                   OLD.prompt_capacity_tokens, OLD.state, OLD.created_by_actor_id,
                                   OLD.created_at, OLD.updated_by_actor_id, OLD.updated_at)
                           AND EXISTS (
                               SELECT 1 FROM projects_config.model_provider_removals fence_removal
                               WHERE fence_removal.provider_id = NEW.provider_id
                                 AND fence_removal.state = 'Pending') THEN
                            RETURN NULL;
                        END IF;
                        IF NEW.state = 'Disabled' THEN
                            IF NOT EXISTS (
                                SELECT 1
                                FROM projects_config.model_provider_removals removal
                                JOIN projects_config.model_provider_revisions revision
                                  ON revision.provider_id = removal.provider_id
                                 AND revision.provider_revision = NEW.current_revision
                                WHERE removal.provider_id = NEW.provider_id
                                  AND removal.state = 'Completed'
                                  AND NEW.current_revision = removal.expected_revision + 1
                                  AND revision.operation_id = removal.operation_id
                                  AND revision.request_fingerprint = removal.intent_fingerprint
                                  AND revision.credential_version IS NULL
                                  AND revision.credential_slot_id IS NULL
                                  AND revision.credential_secret_id IS NULL
                                  AND revision.rate_card_pin_json IS NULL
                                  AND OLD.state IN ('Draft', 'Available')) THEN
                                RAISE EXCEPTION 'provider removal transition is unavailable'
                                    USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                            END IF;
                            RETURN NULL;
                        END IF;
                    ELSE
                        IF EXISTS (
                            SELECT 1
                            FROM projects_config.model_provider_removals pending_removal
                            WHERE pending_removal.provider_id = NEW.provider_id
                              AND pending_removal.operation_id = NEW.operation_id
                              AND pending_removal.state = 'Completed'
                              AND pending_removal.intent_fingerprint = NEW.request_fingerprint
                              AND NEW.provider_revision = pending_removal.expected_revision + 1) THEN
                            IF NEW.credential_version IS NOT NULL OR NEW.credential_slot_id IS NOT NULL
                               OR NEW.credential_secret_id IS NOT NULL OR NEW.rate_card_pin_json IS NOT NULL THEN
                                RAISE EXCEPTION 'provider removal revision is unavailable'
                                    USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                            END IF;
                            RETURN NULL;
                        END IF;
                    END IF;
                    END IF;
                    $guard$;
                    begin_offset integer;
                BEGIN
                    SELECT prosrc INTO source
                    FROM pg_catalog.pg_proc
                    WHERE oid = 'projects_config.check_model_provider_pair()'::regprocedure;
                    begin_offset := position(marker in source);
                    IF begin_offset = 0 THEN
                        RAISE EXCEPTION 'provider pair guard begin marker is missing';
                    END IF;
                    IF position('provider removal transition is unavailable' in source) = 0 THEN
                        source := overlay(
                            source PLACING marker || removal_guard
                            FROM begin_offset FOR length(marker));
                    END IF;
                    EXECUTE format(
                        'CREATE OR REPLACE FUNCTION projects_config.check_model_provider_pair() '
                        || 'RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS %L',
                        source);
                END;
                $provider_pair$;
                REVOKE ALL ON FUNCTION projects_config.check_model_provider_pair() FROM PUBLIC;

                CREATE TRIGGER model_provider_removals_no_truncate
                BEFORE TRUNCATE ON projects_config.model_provider_removals
                FOR EACH STATEMENT EXECUTE FUNCTION projects_config.reject_immutable_record_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $down$
                BEGIN
                    IF EXISTS (SELECT 1 FROM projects_config.model_provider_removals) THEN
                        RAISE EXCEPTION 'provider removal migration cannot be removed'
                            USING ERRCODE = '55000';
                    END IF;
                END
                $down$;
                """);
            migrationBuilder.DropTable(
                name: "model_provider_removals",
                schema: "projects_config");
            migrationBuilder.DropTable(
                name: "model_provider_operation_ids",
                schema: "projects_config");
            migrationBuilder.DropColumn(
                name: "removal_fence",
                schema: "projects_config",
                table: "model_providers");

            migrationBuilder.Sql("""
                DROP TRIGGER model_provider_revisions_operation_id_reservation
                    ON projects_config.model_provider_revisions;
                DROP TRIGGER model_provider_credential_operations_id_reservation
                    ON projects_config.model_provider_credential_operations;
                DROP TRIGGER model_provider_credential_preflights_id_reservation
                    ON projects_config.model_provider_credential_preflights;
                DROP FUNCTION projects_config.check_model_provider_removal_completion();
                DROP FUNCTION projects_config.guard_model_provider_removal();
                DROP FUNCTION projects_config.reserve_model_provider_operation_id();
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_model_providers_state",
                schema: "projects_config",
                table: "model_providers");

            migrationBuilder.AddCheckConstraint(
                name: "ck_model_providers_state",
                schema: "projects_config",
                table: "model_providers",
                sql: "state IN ('Draft', 'Available')");
        }
    }
}
