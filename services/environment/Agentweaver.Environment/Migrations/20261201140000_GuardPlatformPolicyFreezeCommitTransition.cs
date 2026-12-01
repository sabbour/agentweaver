using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Environment.Migrations
{
    /// <inheritdoc />
    public partial class GuardPlatformPolicyFreezeCommitTransition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE FUNCTION environment.guard_platform_policy_freeze_commit_transition()
                RETURNS trigger
                LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_owner text;
                BEGIN
                    IF NEW.state = 'Committed' THEN
                        SELECT r.rolname INTO v_owner
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_roles r ON r.oid = c.relowner
                        WHERE n.nspname = TG_TABLE_SCHEMA AND c.relname = TG_TABLE_NAME;
                        IF NOT pg_catalog.pg_has_role(current_user, v_owner, 'MEMBER') THEN
                            RAISE EXCEPTION 'direct Platform Policy freeze commit transitions are forbidden'
                                USING ERRCODE = '42501';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                REVOKE ALL ON FUNCTION environment.guard_platform_policy_freeze_commit_transition() FROM PUBLIC;

                CREATE TRIGGER platform_policy_freezes_guard_commit_transition
                BEFORE INSERT OR UPDATE ON environment.platform_policy_freezes
                FOR EACH ROW EXECUTE FUNCTION environment.guard_platform_policy_freeze_commit_transition();

                DROP FUNCTION IF EXISTS environment.require_current_platform_policy_receipts(uuid, bigint, text, bigint, text);

                CREATE FUNCTION environment.require_current_platform_policy_receipts(
                    p_preparation_id uuid,
                    p_registry_revision bigint,
                    p_policy_id text,
                    p_next_revision bigint,
                    p_artifact_hash text
                )
                RETURNS TABLE(freeze_id uuid, source_epoch bigint, coordination_generation bigint, registry_revision bigint)
                LANGUAGE plpgsql
                VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_coord environment.platform_policy_coordination%ROWTYPE;
                    v_enrolled environment.platform_policy_enrolled_targets%ROWTYPE;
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

                    SELECT * INTO v_enrolled
                    FROM environment.platform_policy_enrolled_targets AS et
                    WHERE et.singleton_id = true
                    FOR SHARE;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'No enrolled Platform Policy target is registered.'
                            USING ERRCODE = 'PF028';
                    END IF;

                    IF v_coord.registry_revision IS DISTINCT FROM v_enrolled.registry_revision THEN
                        RAISE EXCEPTION 'Enrolled Platform Policy target registry revision mismatch.'
                            USING ERRCODE = 'PF029';
                    END IF;

                    IF p_registry_revision IS NOT NULL
                       AND v_enrolled.registry_revision IS DISTINCT FROM p_registry_revision THEN
                        RAISE EXCEPTION 'The enrolled target registry revision has changed.'
                            USING ERRCODE = 'PF029';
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
                      AND f.registry_revision = v_enrolled.registry_revision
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

                    IF v_claim_count <> 1 THEN
                        RAISE EXCEPTION 'platform policy freeze must have exactly one active target claim matching the enrolled target'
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
                     AND h.namespace = v_enrolled.namespace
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
                    WHERE c.freeze_id = v_freeze.freeze_id
                      AND c.target_id = v_enrolled.target_id
                      AND c.physical_target = v_enrolled.physical_target
                      AND c.namespace_uid = v_enrolled.namespace_uid
                      AND c.seal_epoch = v_enrolled.seal_epoch
                      AND c.guard_digest = v_enrolled.guard_digest
                      AND c.profile_digest = v_enrolled.profile_digest;

                    IF v_receipt_count <> 1 THEN
                        RAISE EXCEPTION 'platform policy proof receipts are incomplete or mismatched'
                            USING ERRCODE = 'PF015';
                    END IF;

                    RETURN QUERY SELECT v_freeze.freeze_id, v_freeze.source_epoch, v_coord.coordination_generation, v_enrolled.registry_revision;
                END;
                $function$;

                REVOKE ALL ON FUNCTION environment.require_current_platform_policy_receipts(uuid, bigint, text, bigint, text) FROM PUBLIC;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP FUNCTION IF EXISTS environment.require_current_platform_policy_receipts(uuid, bigint, text, bigint, text);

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

                DROP TRIGGER IF EXISTS platform_policy_freezes_guard_commit_transition ON environment.platform_policy_freezes;
                DROP FUNCTION IF EXISTS environment.guard_platform_policy_freeze_commit_transition();
                """);
        }
    }
}
