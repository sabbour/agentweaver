using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Environment.Migrations
{
    /// <inheritdoc />
    public partial class PlatformPolicyActiveClaimsAndFence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_environment_platform_policy_proof_holds_physical_namespace",
                schema: "environment",
                table: "platform_policy_proof_holds");

            migrationBuilder.DropIndex(
                name: "ux_environment_platform_policy_proof_holds_target",
                schema: "environment",
                table: "platform_policy_proof_holds");

            migrationBuilder.AddColumn<string>(
                name: "receipt_eligibility_version",
                schema: "environment",
                table: "platform_policy_proof_receipts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "policy-receipt-eligibility-v1");

            migrationBuilder.CreateTable(
                name: "platform_policy_coordination",
                schema: "environment",
                columns: table => new
                {
                    singleton_id = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    coordination_generation = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    epoch_high_water_mark = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_coordination", x => x.singleton_id);
                    table.CheckConstraint("ck_environment_platform_policy_coordination_singleton", "singleton_id");
                    table.CheckConstraint("ck_environment_platform_policy_coordination_counters", "coordination_generation >= 0 AND epoch_high_water_mark >= 0");
                });

            migrationBuilder.CreateTable(
                name: "platform_policy_freezes",
                schema: "environment",
                columns: table => new
                {
                    freeze_id = table.Column<Guid>(type: "uuid", nullable: false),
                    preparation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    registry_revision = table.Column<long>(type: "bigint", nullable: false),
                    source_epoch = table.Column<long>(type: "bigint", nullable: false),
                    policy_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    next_revision = table.Column<long>(type: "bigint", nullable: false),
                    artifact_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    coordination_generation = table.Column<long>(type: "bigint", nullable: false),
                    commit_revision = table.Column<long>(type: "bigint", nullable: true),
                    commit_audit_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_freezes", x => x.freeze_id);
                    table.CheckConstraint("ck_environment_platform_policy_freezes_versions", "registry_revision > 0 AND source_epoch > 0 AND next_revision > 0 AND coordination_generation >= 0 AND (commit_revision IS NULL OR commit_revision > 0)");
                    table.CheckConstraint("ck_environment_platform_policy_freezes_hash", "artifact_hash ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_environment_platform_policy_freezes_state", "state IN ('Active', 'Committed', 'Aborted')");
                });

            migrationBuilder.CreateTable(
                name: "platform_policy_target_generations",
                schema: "environment",
                columns: table => new
                {
                    physical_target = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    namespace_uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    generation_high_water_mark = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_target_generations", x => new { x.physical_target, x.namespace_uid });
                    table.CheckConstraint("ck_environment_platform_policy_target_generations_hwm", "generation_high_water_mark >= 0");
                });

            migrationBuilder.CreateTable(
                name: "platform_policy_active_claims",
                schema: "environment",
                columns: table => new
                {
                    claim_id = table.Column<Guid>(type: "uuid", nullable: false),
                    freeze_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    physical_target = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    namespace_uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    reservation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    hold_id = table.Column<Guid>(type: "uuid", nullable: true),
                    seal_epoch = table.Column<long>(type: "bigint", nullable: false),
                    guard_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    profile_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    expected_pre_write_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    expected_request_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    expected_old_write_readback_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_active_claims", x => x.claim_id);
                    table.CheckConstraint("ck_environment_platform_policy_active_claims_seal", "seal_epoch > 0");
                    table.CheckConstraint("ck_environment_platform_policy_active_claims_hashes", "guard_digest ~ '^[0-9a-f]{64}$' AND profile_digest ~ '^[0-9a-f]{64}$' AND (expected_pre_write_digest IS NULL OR expected_pre_write_digest ~ '^[0-9a-f]{64}$') AND (expected_request_digest IS NULL OR expected_request_digest ~ '^[0-9a-f]{64}$') AND (expected_old_write_readback_digest IS NULL OR expected_old_write_readback_digest ~ '^[0-9a-f]{64}$')");
                    table.ForeignKey(
                        name: "FK_platform_policy_active_claims_freezes",
                        column: x => x.freeze_id,
                        principalSchema: "environment",
                        principalTable: "platform_policy_freezes",
                        principalColumn: "freeze_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_platform_policy_active_claims_reservations",
                        column: x => x.reservation_id,
                        principalSchema: "environment",
                        principalTable: "platform_policy_apply_reservations",
                        principalColumn: "reservation_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_platform_policy_active_claims_holds",
                        column: x => x.hold_id,
                        principalSchema: "environment",
                        principalTable: "platform_policy_proof_holds",
                        principalColumn: "hold_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "platform_policy_abort_handoffs",
                schema: "environment",
                columns: table => new
                {
                    handoff_id = table.Column<Guid>(type: "uuid", nullable: false),
                    freeze_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    physical_target = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    @namespace = table.Column<string>(name: "namespace", type: "character varying(63)", maxLength: 63, nullable: false),
                    namespace_uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    seal_epoch = table.Column<long>(type: "bigint", nullable: false),
                    guard_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    profile_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reservation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    object_uid = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    saved_resource_version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    pre_write_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    expected_old_write_readback_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    handoff_marker_value = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    abort_generation = table.Column<long>(type: "bigint", nullable: false),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    observed_resource_version = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    converged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_policy_abort_handoffs", x => x.handoff_id);
                    table.CheckConstraint("ck_environment_platform_policy_abort_handoffs_seal", "seal_epoch > 0 AND abort_generation > 0");
                    table.CheckConstraint("ck_environment_platform_policy_abort_handoffs_hashes", "guard_digest ~ '^[0-9a-f]{64}$' AND profile_digest ~ '^[0-9a-f]{64}$' AND pre_write_digest ~ '^[0-9a-f]{64}$' AND expected_old_write_readback_digest ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_environment_platform_policy_abort_handoffs_state", "state IN ('Pending', 'Converged')");
                    table.CheckConstraint("ck_environment_platform_policy_abort_handoffs_outcome", "outcome IS NULL OR outcome IN ('OldWriteApplied', 'MarkerApplied')");
                    table.ForeignKey(
                        name: "FK_platform_policy_abort_handoffs_freezes",
                        column: x => x.freeze_id,
                        principalSchema: "environment",
                        principalTable: "platform_policy_freezes",
                        principalColumn: "freeze_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_platform_policy_abort_handoffs_reservations",
                        column: x => x.reservation_id,
                        principalSchema: "environment",
                        principalTable: "platform_policy_apply_reservations",
                        principalColumn: "reservation_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_freezes_preparation",
                schema: "environment",
                table: "platform_policy_freezes",
                column: "preparation_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_freezes_source_epoch",
                schema: "environment",
                table: "platform_policy_freezes",
                column: "source_epoch",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_freezes_active",
                schema: "environment",
                table: "platform_policy_freezes",
                column: "state",
                unique: true,
                filter: "state = 'Active'");

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_active_claims_target",
                schema: "environment",
                table: "platform_policy_active_claims",
                column: "target_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_active_claims_physical_namespace",
                schema: "environment",
                table: "platform_policy_active_claims",
                columns: new[] { "physical_target", "namespace_uid" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_active_claims_reservation",
                schema: "environment",
                table: "platform_policy_active_claims",
                column: "reservation_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_active_claims_hold",
                schema: "environment",
                table: "platform_policy_active_claims",
                column: "hold_id",
                unique: true,
                filter: "hold_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_abort_handoffs_reservation",
                schema: "environment",
                table: "platform_policy_abort_handoffs",
                column: "reservation_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_abort_handoffs_marker",
                schema: "environment",
                table: "platform_policy_abort_handoffs",
                column: "handoff_marker_value",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_abort_handoffs_pending_target",
                schema: "environment",
                table: "platform_policy_abort_handoffs",
                column: "target_id",
                unique: true,
                filter: "state = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_abort_handoffs_pending_physical",
                schema: "environment",
                table: "platform_policy_abort_handoffs",
                columns: new[] { "physical_target", "namespace_uid" },
                unique: true,
                filter: "state = 'Pending'");

            migrationBuilder.Sql(
                """
                INSERT INTO environment.platform_policy_coordination
                    (singleton_id, coordination_generation, epoch_high_water_mark, updated_at)
                VALUES (true, 0, 0, pg_catalog.clock_timestamp())
                ON CONFLICT (singleton_id) DO NOTHING;

                CREATE OR REPLACE FUNCTION environment.enforce_platform_policy_reservation_hold_fence()
                RETURNS trigger
                LANGUAGE plpgsql
                VOLATILE SECURITY INVOKER SET search_path = pg_catalog
                AS $function$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'policy fence requires read committed isolation' USING ERRCODE = 'PF001';
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(NEW.target_id, 0));
                    IF EXISTS (
                        SELECT 1 FROM environment.platform_policy_active_claims c
                        WHERE c.target_id = NEW.target_id AND c.hold_id IS NOT NULL
                    ) OR EXISTS (
                        SELECT 1 FROM environment.platform_policy_abort_handoffs ah
                        WHERE ah.target_id = NEW.target_id AND ah.state = 'Pending'
                    ) OR EXISTS (
                        SELECT 1 FROM environment.platform_policy_proof_holds h
                        WHERE h.target_id = NEW.target_id
                          AND NOT EXISTS (
                              SELECT 1 FROM environment.platform_policy_freezes f
                              WHERE f.preparation_id::text = h.preparation_id
                                AND f.state IN ('Committed', 'Aborted')
                          )
                    ) THEN
                        RAISE EXCEPTION 'target has a policy hold'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_platform_policy_reservation_held';
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                CREATE OR REPLACE FUNCTION environment.enforce_platform_policy_hold_reservation_fence()
                RETURNS trigger
                LANGUAGE plpgsql
                VOLATILE SECURITY INVOKER SET search_path = pg_catalog
                AS $function$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'policy fence requires read committed isolation' USING ERRCODE = 'PF001';
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(NEW.target_id, 0));
                    IF NEW.reservation_id IS DISTINCT FROM (
                        SELECT r.reservation_id
                        FROM environment.platform_policy_apply_reservations r
                        WHERE r.target_id = NEW.target_id
                        ORDER BY r.source_epoch DESC, r.generation DESC, r.created_at DESC, r.reservation_id DESC
                        LIMIT 1
                    ) THEN
                        RAISE EXCEPTION 'policy hold does not match the latest reservation'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_platform_policy_hold_current_reservation';
                    END IF;
                    IF EXISTS (
                        SELECT 1 FROM environment.platform_policy_active_claims c
                        WHERE c.target_id = NEW.target_id AND c.reservation_id IS DISTINCT FROM NEW.reservation_id
                    ) THEN
                        RAISE EXCEPTION 'policy hold does not match the active claim reservation'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_platform_policy_hold_current_reservation';
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                CREATE FUNCTION environment.require_current_platform_policy_receipts(
                    p_preparation_id uuid,
                    p_registry_revision bigint,
                    p_policy_id text,
                    p_next_revision bigint,
                    p_artifact_hash text
                )
                RETURNS TABLE(freeze_id uuid, source_epoch bigint, coordination_generation bigint)
                LANGUAGE plpgsql
                VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_coord environment.platform_policy_coordination%ROWTYPE;
                    v_freeze environment.platform_policy_freezes%ROWTYPE;
                    v_claim_count bigint;
                    v_receipt_count bigint;
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'serializable' THEN
                        RAISE EXCEPTION 'platform policy fence requires serializable isolation'
                            USING ERRCODE = 'PF010';
                    END IF;

                    SELECT * INTO v_coord
                    FROM environment.platform_policy_coordination AS c
                    WHERE c.singleton_id = true
                    FOR UPDATE;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'platform policy coordination row is missing'
                            USING ERRCODE = 'PF011';
                    END IF;

                    IF EXISTS (
                        SELECT 1 FROM environment.platform_policy_abort_handoffs AS ah
                        WHERE ah.state = 'Pending'
                    ) THEN
                        RAISE EXCEPTION 'pending abort handoff blocks platform policy commit'
                            USING ERRCODE = 'PF012';
                    END IF;

                    SELECT * INTO v_freeze
                    FROM environment.platform_policy_freezes AS f
                    WHERE f.preparation_id = p_preparation_id
                      AND f.registry_revision = p_registry_revision
                      AND f.policy_id = p_policy_id
                      AND f.next_revision = p_next_revision
                      AND f.artifact_hash = p_artifact_hash
                      AND f.state = 'Active'
                      AND f.coordination_generation = v_coord.coordination_generation;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'no active platform policy freeze matches preparation and pins'
                            USING ERRCODE = 'PF013';
                    END IF;

                    SELECT count(*) INTO v_claim_count
                    FROM environment.platform_policy_active_claims AS c
                    WHERE c.freeze_id = v_freeze.freeze_id;

                    IF v_claim_count = 0 THEN
                        RAISE EXCEPTION 'platform policy freeze has no active target claims'
                            USING ERRCODE = 'PF014';
                    END IF;

                    SELECT count(*) INTO v_receipt_count
                    FROM environment.platform_policy_active_claims AS c
                    JOIN environment.platform_policy_apply_reservations AS res
                      ON res.reservation_id = c.reservation_id
                     AND res.target_id = c.target_id
                     AND res.source_epoch = v_freeze.source_epoch
                     AND res.source_revision = v_freeze.next_revision
                     AND res.source_id = v_freeze.policy_id
                    JOIN environment.platform_policy_proof_holds AS h
                      ON h.hold_id = c.hold_id
                     AND h.target_id = c.target_id
                     AND h.physical_target = c.physical_target
                     AND h.namespace_uid = c.namespace_uid
                     AND h.seal_epoch = c.seal_epoch
                     AND h.guard_digest = c.guard_digest
                     AND h.profile_digest = c.profile_digest
                     AND h.registry_revision = v_freeze.registry_revision
                     AND h.preparation_id = v_freeze.preparation_id::text
                     AND h.reservation_id = c.reservation_id
                    JOIN environment.platform_policy_proof_receipts AS r
                      ON r.hold_id = h.hold_id
                     AND r.target_id = c.target_id
                     AND r.reservation_id = c.reservation_id
                     AND r.source_epoch = v_freeze.source_epoch
                     AND r.source_revision = v_freeze.next_revision
                     AND r.source_id = v_freeze.policy_id
                     AND r.source_hash = v_freeze.artifact_hash
                     AND r.intent_hash = res.intent_hash
                     AND r.policy_generation = res.generation
                     AND r.object_uid = res.object_uid
                     AND r.profile_digest = c.profile_digest
                     AND r.guard_digest = c.guard_digest
                     AND r.compiler_id = 'finite-network-v1'
                     AND r.evaluator_version = 'policy-set-evaluator-v1'
                     AND r.ceiling_version = 'system-only-ceiling-v1'
                     AND r.receipt_eligibility_version = 'policy-receipt-eligibility-v1'
                     AND r.snapshot_id ~ '^[0-9a-f]{64}$'
                     AND r.spec_digest ~ '^[0-9a-f]{64}$'
                     AND r.post_write_resource_version <> res.resource_version
                     AND r.object_uid = res.object_uid
                     AND c.expected_pre_write_digest IS NOT NULL
                     AND c.expected_request_digest IS NOT NULL
                     AND c.expected_old_write_readback_digest IS NOT NULL
                     AND pg_catalog.jsonb_typeof(r.snapshot_json) = 'object'
                     AND r.snapshot_json->'schemaVersion' = '1'::jsonb
                     AND r.snapshot_json->>'SnapshotId' = r.snapshot_id
                     AND r.snapshot_json->>'NamespaceUid' = c.namespace_uid
                     AND pg_catalog.jsonb_typeof(r.snapshot_json->'listResourceVersions') = 'object'
                     AND pg_catalog.jsonb_typeof(r.snapshot_json->'policies') = 'array'
                     AND pg_catalog.jsonb_array_length(r.snapshot_json->'policies') >= 1
                    WHERE c.freeze_id = v_freeze.freeze_id;

                    IF v_receipt_count <> v_claim_count THEN
                        RAISE EXCEPTION 'platform policy proof receipts are incomplete or mismatched'
                            USING ERRCODE = 'PF015';
                    END IF;

                    RETURN QUERY SELECT v_freeze.freeze_id, v_freeze.source_epoch, v_coord.coordination_generation;
                END;
                $function$;

                REVOKE ALL ON FUNCTION environment.require_current_platform_policy_receipts(uuid, bigint, text, bigint, text) FROM PUBLIC;

                CREATE FUNCTION environment.retire_platform_policy_claims_on_commit(
                    p_freeze_id uuid,
                    p_preparation_id uuid,
                    p_registry_revision bigint,
                    p_source_epoch bigint,
                    p_expected_coordination_generation bigint,
                    p_policy_id text,
                    p_next_revision bigint,
                    p_artifact_hash text,
                    p_audit_id uuid
                )
                RETURNS bigint
                LANGUAGE plpgsql
                VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_check record;
                    v_updated integer;
                    v_deleted integer;
                    v_claim_count integer;
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'serializable' THEN
                        RAISE EXCEPTION 'platform policy commit transition requires serializable isolation'
                            USING ERRCODE = 'PF010';
                    END IF;

                    IF p_audit_id IS NULL THEN
                        RAISE EXCEPTION 'platform policy commit transition requires an audit ID'
                            USING ERRCODE = 'PF016';
                    END IF;

                    SELECT * INTO v_check
                    FROM environment.require_current_platform_policy_receipts(
                        p_preparation_id, p_registry_revision, p_policy_id, p_next_revision, p_artifact_hash);

                    IF v_check.freeze_id <> p_freeze_id
                       OR v_check.source_epoch <> p_source_epoch
                       OR v_check.coordination_generation <> p_expected_coordination_generation THEN
                        RAISE EXCEPTION 'platform policy freeze pins changed before commit transition'
                            USING ERRCODE = 'PF017';
                    END IF;

                    SELECT count(*)::integer INTO v_claim_count
                    FROM environment.platform_policy_active_claims AS c
                    WHERE c.freeze_id = p_freeze_id;

                    UPDATE environment.platform_policy_freezes AS f
                    SET state = 'Committed',
                        commit_revision = p_next_revision,
                        commit_audit_id = p_audit_id,
                        completed_at = pg_catalog.clock_timestamp(),
                        coordination_generation = p_expected_coordination_generation + 1
                    WHERE f.freeze_id = p_freeze_id
                      AND f.state = 'Active'
                      AND f.coordination_generation = p_expected_coordination_generation;
                    GET DIAGNOSTICS v_updated = ROW_COUNT;
                    IF v_updated <> 1 THEN
                        RAISE EXCEPTION 'platform policy freeze commit CAS failed'
                            USING ERRCODE = 'PF018';
                    END IF;

                    DELETE FROM environment.platform_policy_active_claims AS c
                    WHERE c.freeze_id = p_freeze_id;
                    GET DIAGNOSTICS v_deleted = ROW_COUNT;
                    IF v_deleted <> v_claim_count OR v_deleted < 1 THEN
                        RAISE EXCEPTION 'platform policy active claim retirement count mismatch'
                            USING ERRCODE = 'PF019';
                    END IF;

                    UPDATE environment.platform_policy_coordination AS coord
                    SET coordination_generation = p_expected_coordination_generation + 1,
                        updated_at = pg_catalog.clock_timestamp()
                    WHERE coord.singleton_id = true
                      AND coord.coordination_generation = p_expected_coordination_generation;
                    GET DIAGNOSTICS v_updated = ROW_COUNT;
                    IF v_updated <> 1 THEN
                        RAISE EXCEPTION 'platform policy coordination advance failed'
                            USING ERRCODE = 'PF020';
                    END IF;

                    RETURN p_expected_coordination_generation + 1;
                END;
                $function$;

                REVOKE ALL ON FUNCTION environment.retire_platform_policy_claims_on_commit(uuid, uuid, bigint, bigint, bigint, text, bigint, text, uuid) FROM PUBLIC;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    LOCK TABLE
                        environment.platform_policy_coordination,
                        environment.platform_policy_freezes,
                        environment.platform_policy_active_claims,
                        environment.platform_policy_abort_handoffs,
                        environment.platform_policy_target_generations,
                        environment.platform_policy_proof_holds
                    IN ACCESS EXCLUSIVE MODE;

                    IF EXISTS (SELECT 1 FROM environment.platform_policy_freezes WHERE state = 'Active') THEN
                        RAISE EXCEPTION 'Cannot downgrade schema 19 while an active platform policy freeze exists.'
                            USING ERRCODE = '55000';
                    END IF;

                    IF EXISTS (SELECT 1 FROM environment.platform_policy_active_claims) THEN
                        RAISE EXCEPTION 'Cannot downgrade schema 19 while active platform policy claims exist.'
                            USING ERRCODE = '55000';
                    END IF;

                    IF EXISTS (SELECT 1 FROM environment.platform_policy_abort_handoffs WHERE state = 'Pending') THEN
                        RAISE EXCEPTION 'Cannot downgrade schema 19 while a pending abort handoff exists.'
                            USING ERRCODE = '55000';
                    END IF;

                    IF EXISTS (
                        SELECT 1 FROM environment.platform_policy_proof_holds
                        GROUP BY target_id HAVING count(*) > 1
                    ) OR EXISTS (
                        SELECT 1 FROM environment.platform_policy_proof_holds
                        GROUP BY physical_target, namespace_uid HAVING count(*) > 1
                    ) THEN
                        RAISE EXCEPTION 'Cannot downgrade schema 19 while multiple holds share a target or physical namespace.'
                            USING ERRCODE = '55000';
                    END IF;
                END;
                $$;

                DROP FUNCTION IF EXISTS environment.retire_platform_policy_claims_on_commit(uuid, uuid, bigint, bigint, bigint, text, bigint, text, uuid);
                DROP FUNCTION IF EXISTS environment.require_current_platform_policy_receipts(uuid, bigint, text, bigint, text);

                SET LOCAL search_path = environment;
                CREATE OR REPLACE FUNCTION enforce_platform_policy_reservation_hold_fence()
                RETURNS trigger
                LANGUAGE plpgsql
                VOLATILE SECURITY INVOKER SET search_path = pg_catalog
                AS $function$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'policy fence requires read committed isolation' USING ERRCODE = 'PF001';
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(NEW.target_id, 0));
                    IF EXISTS (SELECT 1 FROM environment.platform_policy_proof_holds h WHERE h.target_id = NEW.target_id) THEN
                        RAISE EXCEPTION 'target has a policy hold'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_platform_policy_reservation_held';
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                CREATE OR REPLACE FUNCTION enforce_platform_policy_hold_reservation_fence()
                RETURNS trigger
                LANGUAGE plpgsql
                VOLATILE SECURITY INVOKER SET search_path = pg_catalog
                AS $function$
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION 'policy fence requires read committed isolation' USING ERRCODE = 'PF001';
                    END IF;
                    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(NEW.target_id, 0));
                    IF NEW.reservation_id IS DISTINCT FROM (
                        SELECT r.reservation_id
                        FROM environment.platform_policy_apply_reservations r
                        WHERE r.target_id = NEW.target_id
                        ORDER BY r.source_epoch DESC, r.generation DESC, r.created_at DESC, r.reservation_id DESC
                        LIMIT 1
                    ) THEN
                        RAISE EXCEPTION 'policy hold does not match the latest reservation'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_platform_policy_hold_current_reservation';
                    END IF;
                    RETURN NEW;
                END;
                $function$;
                """);

            migrationBuilder.DropTable(
                name: "platform_policy_abort_handoffs",
                schema: "environment");

            migrationBuilder.DropTable(
                name: "platform_policy_active_claims",
                schema: "environment");

            migrationBuilder.DropTable(
                name: "platform_policy_target_generations",
                schema: "environment");

            migrationBuilder.DropTable(
                name: "platform_policy_freezes",
                schema: "environment");

            migrationBuilder.DropTable(
                name: "platform_policy_coordination",
                schema: "environment");

            migrationBuilder.DropColumn(
                name: "receipt_eligibility_version",
                schema: "environment",
                table: "platform_policy_proof_receipts");

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_proof_holds_physical_namespace",
                schema: "environment",
                table: "platform_policy_proof_holds",
                columns: new[] { "physical_target", "namespace_uid" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_environment_platform_policy_proof_holds_target",
                schema: "environment",
                table: "platform_policy_proof_holds",
                column: "target_id",
                unique: true);
        }
    }
}
