using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Projects.Config.Migrations
{
    /// <inheritdoc />
    public partial class AddGuardedPlatformPolicyOwnerCommit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert()
                RETURNS trigger
                LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_owner text;
                BEGIN
                    IF NEW.scope_type = 'Platform' THEN
                        SELECT r.rolname INTO v_owner
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_roles r ON r.oid = c.relowner
                        WHERE n.nspname = TG_TABLE_SCHEMA AND c.relname = TG_TABLE_NAME;
                        IF NOT pg_catalog.pg_has_role(current_user, v_owner, 'MEMBER') THEN
                            RAISE EXCEPTION 'direct Platform Policy % writes are forbidden', TG_TABLE_NAME
                                USING ERRCODE = '42501';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                REVOKE ALL ON FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert() FROM PUBLIC;

                CREATE TRIGGER native_acs_policy_heads_guard_platform_insert
                BEFORE INSERT ON projects_config.native_acs_policy_heads
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert();

                CREATE TRIGGER native_acs_policy_revisions_guard_platform_insert
                BEFORE INSERT ON projects_config.native_acs_policy_revisions
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert();

                CREATE TRIGGER native_acs_policy_idempotency_guard_platform_insert
                BEFORE INSERT ON projects_config.native_acs_policy_idempotency
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert();

                CREATE TRIGGER native_acs_policy_change_audit_guard_platform_insert
                BEFORE INSERT ON projects_config.native_acs_policy_change_audit
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_native_acs_platform_policy_direct_insert();

                CREATE FUNCTION projects_config.guard_native_acs_platform_policy_outbox_direct_insert()
                RETURNS trigger
                LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_owner text;
                BEGIN
                    IF NEW.event_type = 'native_acs.policy_revision_committed.v1'
                       AND COALESCE(NEW.payload->>'scopeType', 'Platform') <> 'Project' THEN
                        SELECT r.rolname INTO v_owner
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_roles r ON r.oid = c.relowner
                        WHERE n.nspname = TG_TABLE_SCHEMA AND c.relname = TG_TABLE_NAME;
                        IF NOT pg_catalog.pg_has_role(current_user, v_owner, 'MEMBER') THEN
                            RAISE EXCEPTION 'direct Platform Policy % writes are forbidden', TG_TABLE_NAME
                                USING ERRCODE = '42501';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                REVOKE ALL ON FUNCTION projects_config.guard_native_acs_platform_policy_outbox_direct_insert() FROM PUBLIC;

                CREATE TRIGGER native_acs_policy_outbox_guard_platform_insert
                BEFORE INSERT ON projects_config.native_acs_policy_outbox
                FOR EACH ROW EXECUTE FUNCTION projects_config.guard_native_acs_platform_policy_outbox_direct_insert();

                CREATE OR REPLACE FUNCTION projects_config.require_native_acs_policy_head_advance()
                RETURNS trigger
                LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_owner text;
                BEGIN
                    IF NEW.scope_type = 'Platform' OR OLD.scope_type = 'Platform' THEN
                        SELECT r.rolname INTO v_owner
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_roles r ON r.oid = c.relowner
                        WHERE n.nspname = TG_TABLE_SCHEMA AND c.relname = TG_TABLE_NAME;
                        IF NOT pg_catalog.pg_has_role(current_user, v_owner, 'MEMBER') THEN
                            RAISE EXCEPTION 'direct Platform Policy head writes are forbidden'
                                USING ERRCODE = '42501';
                        END IF;
                    END IF;

                    IF NEW.scope_type IS DISTINCT FROM OLD.scope_type
                        OR NEW.scope_id IS DISTINCT FROM OLD.scope_id
                        OR NEW.policy_id IS DISTINCT FROM OLD.policy_id
                        OR NEW.created_at IS DISTINCT FROM OLD.created_at
                        OR NEW.current_revision <> OLD.current_revision + 1 THEN
                        RAISE EXCEPTION 'native ACS policy heads must advance by one revision'
                            USING ERRCODE = '55000';
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                CREATE FUNCTION projects_config.commit_guarded_platform_policy(
                    p_membership_id uuid,
                    p_issuer text,
                    p_actor_id text,
                    p_tenant_id text,
                    p_membership_revision bigint,
                    p_grant_ids uuid[],
                    p_grant_resource_types text[],
                    p_grant_resource_ids text[],
                    p_grant_roles text[],
                    p_grant_revisions bigint[],
                    p_preparation_id uuid,
                    p_expected_registry_revision bigint,
                    p_policy_id text,
                    p_expected_revision bigint,
                    p_content_sha256 text,
                    p_manifest_bytes bytea,
                    p_file_paths text[],
                    p_file_bytes bytea[],
                    p_idempotency_key text,
                    p_reason text,
                    p_correlation_id text,
                    p_provider_host_request_id uuid,
                    p_provider_id text,
                    p_provider_revision bigint,
                    p_provider_host text,
                    p_provider_port integer,
                    p_audit_id uuid,
                    p_outbox_id uuid,
                    p_now timestamptz
                )
                RETURNS TABLE(
                    revision bigint,
                    content_sha256 text,
                    audit_id uuid,
                    outbox_id uuid,
                    source_epoch bigint,
                    replayed boolean,
                    receipt_json text
                )
                LANGUAGE plpgsql
                VOLATILE SECURITY DEFINER
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_auth_assignment_id uuid;
                    v_auth_revision bigint;
                    v_auth_result text;
                    v_scope_digest text;
                    v_request_digest text;
                    v_existing_idem projects_config.native_acs_policy_idempotency%ROWTYPE;
                    v_touches_skills boolean;
                    v_head_policy_id text;
                    v_current_revision bigint;
                    v_current_sha256 text;
                    v_next_revision bigint;
                    v_prep projects_config.native_acs_policy_preparations%ROWTYPE;
                    v_dec projects_config.project_governance_decisions%ROWTYPE;
                    v_dec_json jsonb;
                    v_host_req projects_config.model_provider_host_requests%ROWTYPE;
                    v_provider projects_config.model_providers%ROWTYPE;
                    v_project projects_config.projects%ROWTYPE;
                    v_registry_revision bigint;
                    v_freeze_id uuid;
                    v_source_epoch bigint;
                    v_coord_gen bigint;
                    v_receipt_json text;
                    v_file_index integer;
                    v_prep_file jsonb;
                BEGIN
                    IF pg_catalog.current_setting('transaction_isolation') <> 'serializable' THEN
                        RAISE EXCEPTION 'guarded Platform Policy commit requires serializable isolation'
                            USING ERRCODE = 'PF010';
                    END IF;

                    IF p_preparation_id IS NULL
                       OR p_policy_id IS NULL OR pg_catalog.btrim(p_policy_id) = ''
                       OR p_content_sha256 IS NULL OR p_content_sha256 !~ '^[0-9a-f]{64}$'
                       OR p_manifest_bytes IS NULL
                       OR p_file_paths IS NULL OR p_file_bytes IS NULL
                       OR pg_catalog.cardinality(p_file_paths) <> pg_catalog.cardinality(p_file_bytes)
                       OR pg_catalog.array_position(p_file_paths, NULL) IS NOT NULL
                       OR pg_catalog.array_position(p_file_bytes, NULL) IS NOT NULL
                       OR p_idempotency_key IS NULL OR pg_catalog.btrim(p_idempotency_key) = ''
                       OR p_reason IS NULL OR pg_catalog.btrim(p_reason) = ''
                       OR p_correlation_id IS NULL OR pg_catalog.btrim(p_correlation_id) = ''
                       OR p_audit_id IS NULL
                       OR p_outbox_id IS NULL
                       OR p_now IS NULL THEN
                        RAISE EXCEPTION 'guarded Platform Policy commit arguments are invalid'
                            USING ERRCODE = '22023';
                    END IF;

                    IF (p_provider_host_request_id IS NULL) <> (p_provider_id IS NULL)
                       OR (p_provider_host_request_id IS NULL) <> (p_provider_revision IS NULL)
                       OR (p_provider_host_request_id IS NULL) <> (p_provider_host IS NULL)
                       OR (p_provider_host_request_id IS NULL) <> (p_provider_port IS NULL) THEN
                        RAISE EXCEPTION 'provider host request arguments must be all present or all null'
                            USING ERRCODE = '22023';
                    END IF;

                    SELECT a.assignment_id, a.revision, a.authorization_result
                    INTO v_auth_assignment_id, v_auth_revision, v_auth_result
                    FROM projects_config.lock_native_acs_policy_authority(
                        p_membership_id, p_issuer, p_actor_id, p_tenant_id, p_membership_revision,
                        'Platform', 'default',
                        p_grant_ids, p_grant_resource_types, p_grant_resource_ids, p_grant_roles, p_grant_revisions
                    ) AS a;

                    IF NOT FOUND OR v_auth_result IS DISTINCT FROM 'authorized' THEN
                        RAISE EXCEPTION 'native ACS platform policy authority denied'
                            USING ERRCODE = '42501';
                    END IF;

                    v_scope_digest := pg_catalog.encode(
                        pg_catalog.sha256(
                            pg_catalog.convert_to(
                                pg_catalog.jsonb_build_object(
                                    'scopeType', 0,
                                    'scopeId', 'default',
                                    'policyId', p_policy_id,
                                    'actorIssuer', p_issuer,
                                    'actorId', p_actor_id,
                                    'idempotencyKey', p_idempotency_key
                                )::text,
                                'UTF8'
                            )
                        ),
                        'hex'
                    );
                    v_request_digest := pg_catalog.encode(
                        pg_catalog.sha256(
                            pg_catalog.convert_to(
                                pg_catalog.jsonb_build_object(
                                    'scopeType', 0,
                                    'scopeId', 'default',
                                    'policyId', p_policy_id,
                                    'expectedRevision', p_expected_revision,
                                    'contentSha256', p_content_sha256,
                                    'reason', p_reason,
                                    'correlationId', p_correlation_id,
                                    'providerHostRequestId', p_provider_host_request_id,
                                    'providerId', p_provider_id,
                                    'providerRevision', p_provider_revision,
                                    'providerHost', p_provider_host,
                                    'providerPort', p_provider_port,
                                    'preparationId', p_preparation_id
                                )::text,
                                'UTF8'
                            )
                        ),
                        'hex'
                    );

                    SELECT * INTO v_existing_idem
                    FROM projects_config.native_acs_policy_idempotency AS idem
                    WHERE idem.scope_digest = v_scope_digest;
                    IF FOUND THEN
                        IF v_existing_idem.scope_type IS DISTINCT FROM 'Platform'
                           OR v_existing_idem.scope_id IS DISTINCT FROM 'default'
                           OR v_existing_idem.policy_id IS DISTINCT FROM p_policy_id
                           OR v_existing_idem.actor_issuer IS DISTINCT FROM p_issuer
                           OR v_existing_idem.actor_id IS DISTINCT FROM p_actor_id
                           OR v_existing_idem.idempotency_key IS DISTINCT FROM p_idempotency_key
                           OR v_existing_idem.request_digest IS DISTINCT FROM v_request_digest THEN
                            RAISE EXCEPTION 'The idempotency key was already used with a different native ACS policy request.'
                                USING ERRCODE = '23505';
                        END IF;
                        RETURN QUERY SELECT
                            NULL::bigint, NULL::text, NULL::uuid, NULL::uuid, NULL::bigint,
                            true, v_existing_idem.receipt::text;
                        RETURN;
                    END IF;

                    v_touches_skills := ('policy/skills/data.json' = ANY(p_file_paths));
                    IF v_touches_skills THEN
                        PERFORM 1 FROM projects_config.project_skill_admission_fence WHERE id = 1 FOR UPDATE;
                    ELSE
                        PERFORM 1 FROM projects_config.project_skill_admission_fence WHERE id = 1 FOR SHARE;
                    END IF;

                    SELECT h.policy_id, h.current_revision
                    INTO v_head_policy_id, v_current_revision
                    FROM projects_config.native_acs_policy_heads AS h
                    WHERE h.scope_type = 'Platform' AND h.scope_id = 'default'
                    FOR UPDATE;

                    IF FOUND AND v_head_policy_id IS DISTINCT FROM p_policy_id THEN
                        RAISE EXCEPTION 'The native ACS policy head has changed.'
                            USING ERRCODE = 'PF021';
                    END IF;

                    IF v_current_revision IS DISTINCT FROM p_expected_revision THEN
                        RAISE EXCEPTION 'The native ACS policy head has changed.'
                            USING ERRCODE = 'PF021';
                    END IF;

                    IF v_current_revision IS NOT NULL THEN
                        SELECT rev.content_sha256
                        INTO v_current_sha256
                        FROM projects_config.native_acs_policy_revisions AS rev
                        WHERE rev.scope_type = 'Platform'
                          AND rev.scope_id = 'default'
                          AND rev.policy_id = p_policy_id
                          AND rev.revision = v_current_revision;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'The current Platform Policy revision is missing.'
                                USING ERRCODE = 'PF021';
                        END IF;
                    END IF;

                    v_next_revision := COALESCE(v_current_revision, 0) + 1;

                    SELECT * INTO v_prep
                    FROM projects_config.native_acs_policy_preparations AS prep
                    WHERE prep.preparation_id = p_preparation_id
                      AND prep.scope_type = 'Platform'
                      AND prep.scope_id = 'default'
                    FOR UPDATE;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'The saved Platform Policy preparation was not found.'
                            USING ERRCODE = 'PF022';
                    END IF;

                    IF v_prep.actor_issuer IS DISTINCT FROM p_issuer
                       OR v_prep.actor_id IS DISTINCT FROM p_actor_id THEN
                        RAISE EXCEPTION 'The preparation actor does not match the caller.'
                            USING ERRCODE = '42501';
                    END IF;

                    IF v_prep.policy_id IS DISTINCT FROM p_policy_id
                       OR v_prep.proposed_content_sha256 IS DISTINCT FROM p_content_sha256
                       OR v_prep.reason IS DISTINCT FROM p_reason
                       OR v_prep.correlation_id IS DISTINCT FROM p_correlation_id
                       OR v_prep.artifact->>'contentSha256' IS DISTINCT FROM v_prep.proposed_content_sha256
                       OR pg_catalog.jsonb_typeof(v_prep.artifact->'manifestBytes') IS DISTINCT FROM 'array'
                       OR p_manifest_bytes IS DISTINCT FROM (
                           SELECT COALESCE(pg_catalog.string_agg(
                               pg_catalog.decode(pg_catalog.lpad(pg_catalog.to_hex(elem::integer), 2, '0'), 'hex'),
                               ''::bytea ORDER BY ord), ''::bytea)
                           FROM pg_catalog.jsonb_array_elements_text(v_prep.artifact->'manifestBytes') WITH ORDINALITY AS t(elem, ord)
                       )
                       OR pg_catalog.jsonb_typeof(v_prep.artifact->'files') IS DISTINCT FROM 'array'
                       OR pg_catalog.cardinality(p_file_paths) <> pg_catalog.jsonb_array_length(v_prep.artifact->'files') THEN
                        RAISE EXCEPTION 'The preparation request does not match the commit request.'
                            USING ERRCODE = 'PF023';
                    END IF;

                    FOR v_file_index IN 1 .. pg_catalog.cardinality(p_file_paths) LOOP
                        v_prep_file := v_prep.artifact->'files'->(v_file_index - 1);
                        IF p_file_paths[v_file_index] IS DISTINCT FROM (v_prep_file->>'relativePath')
                           OR pg_catalog.jsonb_typeof(v_prep_file->'bytes') IS DISTINCT FROM 'array'
                           OR p_file_bytes[v_file_index] IS DISTINCT FROM (
                               SELECT COALESCE(pg_catalog.string_agg(
                                   pg_catalog.decode(pg_catalog.lpad(pg_catalog.to_hex(elem::integer), 2, '0'), 'hex'),
                                   ''::bytea ORDER BY ord), ''::bytea)
                               FROM pg_catalog.jsonb_array_elements_text(v_prep_file->'bytes') WITH ORDINALITY AS t(elem, ord)
                           ) THEN
                            RAISE EXCEPTION 'The commit artifact files do not match the saved preparation artifact.'
                                USING ERRCODE = 'PF023';
                        END IF;
                    END LOOP;

                    IF v_prep.governance_decision_id IS NULL OR v_prep.governance_decision_hash IS NULL THEN
                        RAISE EXCEPTION 'The saved preparation is missing its governance decision binding.'
                            USING ERRCODE = 'PF023';
                    END IF;

                    SELECT * INTO v_dec
                    FROM projects_config.project_governance_decisions AS d
                    WHERE d.decision_id = v_prep.governance_decision_id;
                    IF NOT FOUND OR v_dec.record_hash IS DISTINCT FROM v_prep.governance_decision_hash THEN
                        RAISE EXCEPTION 'The saved preparation governance decision binding is invalid.'
                            USING ERRCODE = 'PF023';
                    END IF;
                    v_dec_json := pg_catalog.convert_from(v_dec.canonical_record, 'UTF8')::jsonb;

                    IF v_dec_json->'decision'->>'requestId' IS NULL THEN
                        IF p_provider_host_request_id IS NOT NULL THEN
                            RAISE EXCEPTION 'The provider host request does not match the saved request.'
                                USING ERRCODE = 'PF025';
                        END IF;
                    ELSE
                        IF p_provider_host_request_id IS NULL
                           OR pg_catalog.replace(p_provider_host_request_id::text, '-', '') IS DISTINCT FROM (v_dec_json->'decision'->>'requestId')
                           OR (p_provider_host || ':' || p_provider_port::text) IS DISTINCT FROM (v_dec_json->'decision'->>'selectedRule') THEN
                            RAISE EXCEPTION 'The provider host request does not match the saved request.'
                                USING ERRCODE = 'PF025';
                        END IF;
                    END IF;

                    IF v_current_revision IS NULL THEN
                        IF v_prep.expected_head_policy_id IS NOT NULL
                           OR v_prep.expected_head_revision IS NOT NULL
                           OR v_prep.expected_head_content_sha256 IS NOT NULL THEN
                            RAISE EXCEPTION 'The preparation expected head does not match the empty Platform head.'
                                USING ERRCODE = 'PF024';
                        END IF;
                    ELSE
                        IF v_prep.expected_head_policy_id IS DISTINCT FROM p_policy_id
                           OR v_prep.expected_head_revision IS DISTINCT FROM v_current_revision
                           OR v_prep.expected_head_content_sha256 IS DISTINCT FROM v_current_sha256 THEN
                            RAISE EXCEPTION 'The preparation expected head does not match the locked Platform head.'
                                USING ERRCODE = 'PF024';
                        END IF;
                    END IF;

                    IF p_provider_host_request_id IS NOT NULL THEN
                        SELECT * INTO v_host_req
                        FROM projects_config.model_provider_host_requests AS r
                        WHERE r.request_id = p_provider_host_request_id
                        FOR SHARE;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'provider_host_request_not_found'
                                USING ERRCODE = 'PF030';
                        END IF;

                        IF v_host_req.provider_id IS DISTINCT FROM p_provider_id
                           OR v_host_req.provider_revision IS DISTINCT FROM p_provider_revision
                           OR v_host_req.host IS DISTINCT FROM p_provider_host
                           OR v_host_req.port IS DISTINCT FROM p_provider_port THEN
                            RAISE EXCEPTION 'The provider host request does not match the saved request.'
                                USING ERRCODE = 'PF025';
                        END IF;

                        IF v_host_req.delivery_state IS DISTINCT FROM 'Delivered' THEN
                            RAISE EXCEPTION 'The provider host request has not been delivered to Environment.'
                                USING ERRCODE = 'PF026';
                        END IF;

                        SELECT * INTO v_provider
                        FROM projects_config.model_providers AS mp
                        WHERE mp.provider_id = v_host_req.provider_id
                        FOR SHARE;
                        IF NOT FOUND
                           OR v_provider.state = 'Disabled'
                           OR v_provider.scope IS DISTINCT FROM v_host_req.scope
                           OR v_provider.project_id IS DISTINCT FROM v_host_req.project_id
                           OR v_provider.current_revision IS DISTINCT FROM v_host_req.provider_revision THEN
                            RAISE EXCEPTION 'The provider host request is no longer current.'
                                USING ERRCODE = 'PF027';
                        END IF;

                        IF v_host_req.scope = 'Project' THEN
                            SELECT * INTO v_project
                            FROM projects_config.projects AS pr
                            WHERE pr.project_id = v_host_req.project_id
                            FOR SHARE;
                            IF NOT FOUND
                               OR v_project.state IS DISTINCT FROM 'Active'
                               OR v_project.tenant_id IS DISTINCT FROM v_host_req.tenant_id THEN
                                RAISE EXCEPTION 'The provider host request project is no longer active.'
                                    USING ERRCODE = 'PF027';
                            END IF;
                        END IF;
                    END IF;

                    SELECT f.freeze_id, f.source_epoch, f.coordination_generation, f.registry_revision
                    INTO v_freeze_id, v_source_epoch, v_coord_gen, v_registry_revision
                    FROM environment.require_current_platform_policy_receipts(
                        p_preparation_id, p_expected_registry_revision, p_policy_id, v_next_revision, p_content_sha256
                    ) AS f;
                    IF NOT FOUND THEN
                        RAISE EXCEPTION 'The Platform Policy proof fence is unavailable.'
                            USING ERRCODE = 'PF015';
                    END IF;

                    v_receipt_json := pg_catalog.jsonb_build_object(
                        'scopeType', 0,
                        'scopeId', 'default',
                        'policyId', p_policy_id,
                        'revision', v_next_revision,
                        'contentSha256', p_content_sha256,
                        'auditId', p_audit_id,
                        'outboxId', p_outbox_id,
                        'replayed', false
                    )::text;

                    INSERT INTO projects_config.native_acs_policy_revisions
                        (scope_type, scope_id, policy_id, revision, content_sha256, manifest_bytes,
                         created_by_issuer, created_by_actor_id, membership_id, membership_revision,
                         role_assignment_id, role_assignment_revision, reason, correlation_id, created_at)
                    VALUES
                        ('Platform', 'default', p_policy_id, v_next_revision, p_content_sha256, p_manifest_bytes,
                         p_issuer, p_actor_id, p_membership_id, p_membership_revision,
                         v_auth_assignment_id, v_auth_revision, p_reason, p_correlation_id, p_now);

                    FOR v_file_index IN 1 .. pg_catalog.cardinality(p_file_paths) LOOP
                        INSERT INTO projects_config.native_acs_policy_artifact_files
                            (scope_type, scope_id, policy_id, revision, relative_path, bytes)
                        VALUES
                            ('Platform', 'default', p_policy_id, v_next_revision,
                             p_file_paths[v_file_index], p_file_bytes[v_file_index]);
                    END LOOP;

                    IF v_current_revision IS NULL THEN
                        INSERT INTO projects_config.native_acs_policy_heads
                            (scope_type, scope_id, policy_id, current_revision, created_at, updated_at)
                        VALUES
                            ('Platform', 'default', p_policy_id, v_next_revision, p_now, p_now);
                    ELSE
                        UPDATE projects_config.native_acs_policy_heads
                        SET current_revision = v_next_revision,
                            updated_at = p_now
                        WHERE scope_type = 'Platform'
                          AND scope_id = 'default'
                          AND policy_id = p_policy_id;
                    END IF;

                    INSERT INTO projects_config.native_acs_policy_idempotency
                        (scope_digest, scope_type, scope_id, policy_id, actor_issuer, actor_id,
                         idempotency_key, request_digest, receipt, created_at)
                    VALUES
                        (v_scope_digest, 'Platform', 'default', p_policy_id, p_issuer, p_actor_id,
                         p_idempotency_key, v_request_digest, v_receipt_json::jsonb, p_now);

                    INSERT INTO projects_config.native_acs_policy_change_audit
                        (audit_id, scope_type, scope_id, policy_id, revision, previous_revision,
                         change_type, actor_issuer, actor_id, membership_id, membership_revision,
                         role_assignment_id, role_assignment_revision, previous_content_sha256,
                         content_sha256, reason, correlation_id, created_at)
                    VALUES
                        (p_audit_id, 'Platform', 'default', p_policy_id, v_next_revision, v_current_revision,
                         CASE WHEN v_current_revision IS NULL THEN 'created' ELSE 'updated' END,
                         p_issuer, p_actor_id, p_membership_id, p_membership_revision,
                         v_auth_assignment_id, v_auth_revision, v_current_sha256,
                         p_content_sha256, p_reason, p_correlation_id, p_now);

                    INSERT INTO projects_config.native_acs_policy_outbox
                        (outbox_id, event_type, payload, created_at)
                    VALUES
                        (p_outbox_id, 'native_acs.policy_revision_committed.v1',
                         pg_catalog.jsonb_build_object(
                             'schemaVersion', 1,
                             'scopeType', 'Platform',
                             'scopeId', 'default',
                             'policyId', p_policy_id,
                             'revision', v_next_revision,
                             'contentSha256', p_content_sha256,
                             'actorIssuer', p_issuer,
                             'actorId', p_actor_id,
                             'createdAt', p_now
                         ),
                         p_now);

                    IF v_touches_skills THEN
                        UPDATE projects_config.project_skill_admission_fence
                        SET generation = generation + 1
                        WHERE id = 1;
                    END IF;

                    PERFORM environment.retire_platform_policy_claims_on_commit(
                        v_freeze_id, p_preparation_id, v_registry_revision, v_source_epoch,
                        v_coord_gen, p_policy_id, v_next_revision, p_content_sha256, p_audit_id);

                    RETURN QUERY SELECT
                        v_next_revision, p_content_sha256, p_audit_id, p_outbox_id,
                        v_source_epoch, false, v_receipt_json;
                END;
                $function$;

                REVOKE ALL ON FUNCTION projects_config.commit_guarded_platform_policy(
                    uuid, text, text, text, bigint,
                    uuid[], text[], text[], text[], bigint[],
                    uuid, bigint, text, bigint, text, bytea,
                    text[], bytea[], text, text, text,
                    uuid, text, bigint, text, integer,
                    uuid, uuid, timestamptz
                ) FROM PUBLIC;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP FUNCTION IF EXISTS projects_config.commit_guarded_platform_policy(
                    uuid, text, text, text, bigint,
                    uuid[], text[], text[], text[], bigint[],
                    uuid, bigint, text, bigint, text, bytea,
                    text[], bytea[], text, text, text,
                    uuid, text, bigint, text, integer,
                    uuid, uuid, timestamptz
                );
                DROP TRIGGER IF EXISTS native_acs_policy_outbox_guard_platform_insert ON projects_config.native_acs_policy_outbox;
                DROP FUNCTION IF EXISTS projects_config.guard_native_acs_platform_policy_outbox_direct_insert();
                DROP TRIGGER IF EXISTS native_acs_policy_change_audit_guard_platform_insert ON projects_config.native_acs_policy_change_audit;
                DROP TRIGGER IF EXISTS native_acs_policy_idempotency_guard_platform_insert ON projects_config.native_acs_policy_idempotency;
                DROP TRIGGER IF EXISTS native_acs_policy_revisions_guard_platform_insert ON projects_config.native_acs_policy_revisions;
                DROP TRIGGER IF EXISTS native_acs_policy_heads_guard_platform_insert ON projects_config.native_acs_policy_heads;
                DROP FUNCTION IF EXISTS projects_config.guard_native_acs_platform_policy_direct_insert();

                CREATE OR REPLACE FUNCTION projects_config.require_native_acs_policy_head_advance()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    IF NEW.scope_type IS DISTINCT FROM OLD.scope_type
                        OR NEW.scope_id IS DISTINCT FROM OLD.scope_id
                        OR NEW.policy_id IS DISTINCT FROM OLD.policy_id
                        OR NEW.created_at IS DISTINCT FROM OLD.created_at
                        OR NEW.current_revision <> OLD.current_revision + 1 THEN
                        RAISE EXCEPTION 'native ACS policy heads must advance by one revision'
                            USING ERRCODE = '55000';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                """);
        }
    }
}
