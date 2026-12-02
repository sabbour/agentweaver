/**
 * Defines the deterministic PostgreSQL grants plan for the P1 service principals.
 * This module only builds and hashes the plan; its CLI mode emits JSON and never connects to a database.
 */
import { createHash } from 'node:crypto';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

/** Fixed target identity used to prevent the P1 grants plan from drifting to another database. */
export const P1_POSTGRES_TARGET = Object.freeze({
  subscriptionId: '90ab3701-83f0-4ba1-a90a-f2e68683adab',
  tenantId: '72f988bf-86f1-41af-91ab-2d7cd011db47',
  resourceGroup: 'agentweaver',
  clusterName: 'agentweaver-aks',
  postgresHost: 'agentweaver-pg.postgres.database.azure.com',
  database: 'agentweaver',
  operatorName: 'asabbour@microsoft.com',
  operatorObjectId: 'c4279823-a7c7-477e-982e-f4145bb0a83d',
  connectionHost: '127.0.0.1',
  connectionPort: 15432,
  sslMode: 'VerifyFull',
});

const SERVICES = [
  ['projects-config', 'projects_config'],
  ['environment', 'environment'],
  ['knowledge', 'knowledge'],
  ['events-and-sessions', 'events_sessions'],
  ['orchestrator', 'orchestrator'],
];

// Revalidate these target-specific IDs against the current deployment outputs before initialization.
// The P1 role names are fixed product names on every target; only the Entra object IDs differ.
const PRINCIPALS = Object.freeze({
  agentweaver: [
    'df4f3934-9585-47c7-b923-d9abca981dfe',
    '3f94ddf2-a376-4d8e-8e8f-ad24e96f7417',
    '9bc761f0-f192-41c6-a2d7-bbee1b83a1f2',
    '7045d349-8e2d-40d1-a492-039540465780',
    'bb6f5b78-1f0e-4e56-a93c-31d96d9e1aa7',
  ],
  awwus2np01: [
    '2bd657f7-a859-4bf1-815c-09f4e0d32db9',
    '78856a22-8d8a-4cca-bcd3-ef2031fb4a48',
    'b8a20ba6-e488-4640-b9a1-3d5d4d9c6678',
    '7004c77e-5fa0-454c-a217-9d6f0fde2ce3',
    '98a5cdfb-0b79-4fb3-b21c-4df561d43282',
  ],
});

/** Returns the P1 PostgreSQL target for a registered install target name. */
export function p1PostgresTarget(name = 'agentweaver') {
  if (!Object.hasOwn(PRINCIPALS, name)) throw new Error(`No P1 PostgreSQL plan is registered for target '${name}'.`);
  if (name === 'agentweaver') return P1_POSTGRES_TARGET;
  return Object.freeze({
    ...P1_POSTGRES_TARGET,
    resourceGroup: name,
    clusterName: `${name}-aks`,
    postgresHost: `${name}-pg.postgres.database.azure.com`,
  });
}

const GROUPS = {
  projects_config: {
    // Memberships stay read-only. The role-assignment API adds assignments and audit rows, and revokes an
    // assignment only through the column-scoped UPDATE in UPDATE_COLUMNS below.
    SELECT: 'tenant_memberships __ef_migrations_history installation_identity project_skill_builtin_releases',
    'SELECT,UPDATE': 'platform_runtime_heads',
    'SELECT,INSERT,UPDATE': 'projects marketplace_sources project_casting_proposals casting_generation_requests hosted_model_reasoning_catalog model_providers project_skill_admission_fence model_provider_removals',
    'SELECT,INSERT': 'project_configuration_revisions platform_runtime_revisions project_run_selections project_skill_content_revisions project_skill_import_idempotency project_skill_content_revocations project_skill_trust_evidence project_skill_admissions project_skill_refresh_receipts project_skill_refresh_audit_intents project_role_assignments authority_audit model_provider_revisions model_provider_reference_reservations model_provider_credential_operations model_provider_credential_preflights model_provider_host_requests native_acs_policy_heads native_acs_policy_preparations native_acs_policy_revisions native_acs_policy_artifact_files native_acs_policy_idempotency native_acs_policy_change_audit native_acs_policy_outbox native_acs_project_policy_baselines project_governance_decision_stream_heads project_governance_decisions project_governance_decision_outbox project_governance_decision_checkpoints',
  },
  environment: {
    SELECT: '__ef_migrations_history platform_policy_enrolled_targets platform_policy_coordination',
    'SELECT,INSERT,UPDATE': 'owners owner_effects workspace_volume_cleanup sandbox_leases sandbox_provider_attempts sandbox_late_resource_cleanups remote_mcp_connections p1_creation_links platform_policy_freezes platform_policy_target_generations platform_policy_abort_handoffs sandbox_egress_ingestion_cursors',
    'SELECT,INSERT,UPDATE,DELETE': 'platform_policy_active_claims',
    'SELECT,INSERT': 'lifecycle_operations remote_mcp_connection_configurations remote_mcp_catalog_snapshots remote_mcp_connection_idempotency provider_lifecycle_reports runtime_bootstrap_profile_replacements sandbox_owner_mappings sandbox_egress_flows_attributed sandbox_egress_flows_unattributed provider_host_request_receipts platform_policy_apply_reservations platform_policy_proof_holds platform_policy_proof_receipts',
  },
  knowledge: {
    SELECT: 'knowledge_schema_migrations outbox_schema_migrations',
    'SELECT,INSERT,UPDATE': 'knowledge_records knowledge_write_idempotency outbox_streams outbox_events',
    'SELECT,INSERT': 'knowledge_revisions memory_provider_bindings consumer_inbox_receipts',
  },
  events_sessions: {
    SELECT: 'sessions_schema_migrations outbox_schema_migrations',
    'SELECT,INSERT,UPDATE': 'session_run_streams project_fact_streams addressed_messages outbox_streams outbox_events session_object_inventory',
    'SELECT,INSERT,UPDATE,DELETE': 'addressed_message_threads',
    'SELECT,INSERT': 'messaging_provider_bindings session_events session_object_references project_facts usage_run_cost_bindings usage_source_receipts consumer_inbox_receipts sessions session_provider_bindings session_fork_lineage usage_rate_cards usage_ledger',
  },
  orchestrator: {
    SELECT: 'coordination_schema_migrations outbox_schema_migrations',
    // Migration 023 grants mutable requests and append-only cancellation receipts separately.
    // Migration 024 grants private Chief of Staff rows; only Priority links are deleted.
    // Migration 025 grants caller-specific dismissal receipts as append-only rows.
    // Migration 026 adds backlog task columns only; 027 grants issue sync settings and receipts.
    // Migration 028 grants the Guardrails evidence table insert-only, because evidence is append-only.
    // Migration 029 grants spend_budget_reservations and spend_budget_accounting_cursors without DELETE;
    // their guard triggers also reject deletes and allow only forward updates.
    // Migration 030 grants append-only plan promotion and task origin rows.
    // Migration 031 grants caller dismissals of promotion notices insert-only; a dismissal is never undone.
    // Migration 035 adds persisted backlog queue positions on the existing backlog task table.
    // Migration 036 grants root model-turn admissions insert-only; their rows are immutable.
    // Migration 037 grants child-spawn authorization and consumption receipts insert-only.
    // Migration 038 records the result of an idempotent Source Control pull-request operation.
    // Migration 039 adds an immutable Orchestrator-owned runtime evidence ledger.
    // Migration 040 adds immutable P1 run-request provenance and accepted invocation bindings.
    // Migration 046 grants only the durable workflow-generation job table; jobs retain no credentials.
    'SELECT,INSERT,UPDATE': 'accepted_runs coordination_sessions coordination_messages coordination_requests parent_notifications coordinator_gates executable_action_grants coordination_tree_commands coordination_idle_subscriptions coordination_execution_operations runtime_registration_heads source_control_merge_intents source_control_output_captures maf_execution_run_guards maf_execution_dispatches outbox_streams outbox_events backlog_projects project_run_requests chief_of_staff_priority_lists chief_of_staff_priorities issue_sync_projects issue_sync_receipts source_control_pull_requests source_control_pull_request_operations spend_budget_reservations spend_budget_accounting_cursors runtime_run_start_intents runtime_replacement_operations workflow_generation_jobs runtime_native_approval_suspensions',
    'SELECT,INSERT,UPDATE,DELETE': 'backlog_tasks',
    'SELECT,INSERT,DELETE': 'backlog_dependencies chief_of_staff_priority_links runtime_observation_v2_cursors',
    'SELECT,INSERT': 'coordinator_decision_outbox policy_evaluation_receipts coordinator_run_selection_contexts coordinator_run_selection_context_versions coordination_idle_notifications runtime_registration_revisions runtime_sdk_sources runtime_usage_observations source_control_repository_pins source_control_webhook_deliveries maf_execution_output_witnesses consumer_inbox_receipts coordinator_decisions maf_workflow_checkpoints session_consistency_manifests reviewed_remote_tool_snapshots project_run_cancellations chief_of_staff_conversations user_notification_dismissals guardrails_evaluations backlog_plan_promotions backlog_task_origins user_notification_promotion_dismissals maf_root_model_turn_admissions maf_child_spawn_authorization_receipts maf_child_spawn_authorization_consumptions maf_runtime_evidence_receipts p1_run_request_provenance p1_invocation_bindings',
  },
};

const LOCK_GUARDS = {
  events_sessions: {
    messaging_provider_bindings: {
      column: 'run_id', trigger: 'messaging_provider_bindings_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 19,
      message: 'Session identity, provider binding, and fork lineage records cannot be updated.',
      sqlState: '55000',
    },
    sessions: {
      column: 'session_id', trigger: 'sessions_no_update', function: 'reject_row_lock_record_update()',
      triggerType: 19, message: 'Session identity, provider binding, and fork lineage records cannot be updated.',
      sqlState: '55000',
    },
    session_provider_bindings: {
      column: 'run_id', trigger: 'session_provider_bindings_no_update', function: 'reject_row_lock_record_update()',
      triggerType: 19, message: 'Session identity, provider binding, and fork lineage records cannot be updated.',
      sqlState: '55000',
    },
    session_fork_lineage: {
      column: 'target_session_id', trigger: 'session_fork_lineage_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 19,
      message: 'Session identity, provider binding, and fork lineage records cannot be updated.', sqlState: '55000',
    },
    usage_rate_cards: {
      column: 'card_id', trigger: 'usage_rate_cards_immutable', function: 'reject_usage_history_mutation()',
      triggerType: 27, message: 'usage accounting history is append-only', sqlState: null,
    },
    usage_ledger: {
      column: 'event_id', trigger: 'usage_ledger_append_only', function: 'reject_usage_history_mutation()',
      triggerType: 27, message: 'usage accounting history is append-only', sqlState: null,
    },
  },
  orchestrator: {
    coordinator_decisions: {
      column: 'decision_id', trigger: 'coordinator_decisions_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 19,
      message: 'Coordinator decision and MAF checkpoint records cannot be updated.', sqlState: '55000',
    },
    maf_workflow_checkpoints: {
      column: 'checkpoint_id', trigger: 'maf_workflow_checkpoints_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 19,
      message: 'Coordinator decision and MAF checkpoint records cannot be updated.', sqlState: '55000',
    },
    session_consistency_manifests: {
      column: 'manifest_id', trigger: 'session_consistency_manifests_immutable',
      function: 'reject_session_consistency_manifest_mutation()', triggerType: 27,
      message: 'session consistency manifests are immutable', sqlState: null,
    },
    maf_root_model_turn_admissions: {
      column: 'request_id', trigger: 'maf_root_model_turn_admissions_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 27,
      message: 'Coordinator decision and MAF checkpoint records cannot be updated.', sqlState: '55000',
    },
    maf_child_spawn_authorization_receipts: {
      column: 'spawn_intent_id', trigger: 'maf_child_spawn_authorizations_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 27,
      message: 'Coordinator decision and MAF checkpoint records cannot be updated.', sqlState: '55000',
    },
    maf_child_spawn_authorization_consumptions: {
      column: 'spawn_intent_id', trigger: 'maf_child_spawn_consumptions_no_update',
      function: 'reject_row_lock_record_update()', triggerType: 27,
      message: 'Coordinator decision and MAF checkpoint records cannot be updated.', sqlState: '55000',
    },
    p1_run_request_provenance: {
      column: 'provenance_id', trigger: 'p1_run_request_provenance_immutable',
      function: 'reject_p1_invocation_provenance_mutation()', triggerType: 27,
      message: 'P1 invocation provenance is append-only', sqlState: null,
    },
    p1_invocation_bindings: {
      column: 'core_invocation_id', trigger: 'p1_invocation_bindings_immutable',
      function: 'reject_p1_invocation_provenance_mutation()', triggerType: 27,
      message: 'P1 invocation provenance is append-only', sqlState: null,
    },
  },
};

const PROVIDER_REFERENCE_GUARD_SOURCE = `BEGIN
    PERFORM pg_catalog.pg_advisory_xact_lock(
        pg_catalog.hashtextextended('agentweaver.projects_config.model_provider_create', 0));
    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION 'provider create requires read committed isolation'
            USING ERRCODE = '40001';
    END IF;
    IF TG_TABLE_NAME = 'model_providers' THEN
        IF EXISTS (
            SELECT 1 FROM projects_config.model_provider_reference_reservations AS reservation
            WHERE reservation.reference_folded =
                pg_catalog.translate(NEW.provider_id COLLATE "C",
                    'ABCDEFGHIJKLMNOPQRSTUVWXYZ', 'abcdefghijklmnopqrstuvwxyz')
        ) THEN
            RAISE EXCEPTION 'provider reference collision'
                USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_reference_cross_table';
        END IF;
    ELSE
        IF EXISTS (
            SELECT 1 FROM projects_config.model_providers AS provider
            WHERE pg_catalog.translate(provider.provider_id COLLATE "C",
                    'ABCDEFGHIJKLMNOPQRSTUVWXYZ', 'abcdefghijklmnopqrstuvwxyz') = NEW.reference_folded
        ) THEN
            RAISE EXCEPTION 'provider reference collision'
                USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_reference_cross_table';
        END IF;
    END IF;
    RETURN NEW;
END;`;

const providerReferenceGuard = trigger => ({
  trigger, function: 'guard_model_provider_reference_cross_table()', triggerType: 7,
  message: 'provider reference collision', sqlState: '23514',
  functionSource: PROVIDER_REFERENCE_GUARD_SOURCE,
});

const PROVIDER_WRITE_MARKER_SOURCE = `
DECLARE
    transaction_id text := pg_catalog.pg_current_xact_id()::text;
BEGIN
    IF TG_TABLE_NAME = 'model_providers' AND TG_OP = 'UPDATE'
       AND OLD.write_transaction_id = transaction_id THEN
        RAISE EXCEPTION 'provider transition is unavailable'
            USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
    END IF;
    NEW.write_transaction_id := transaction_id;
    RETURN NEW;
END;`;

const PROVIDER_WRITE_PAIR_SOURCE = `
DECLARE
    h projects_config.model_providers%ROWTYPE;
    r projects_config.model_provider_revisions%ROWTYPE;
    previous projects_config.model_provider_revisions%ROWTYPE;
    op projects_config.model_provider_credential_operations%ROWTYPE;
    transaction_id text := pg_catalog.pg_current_xact_id()::text;
BEGIN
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
    IF TG_TABLE_NAME = 'model_providers' THEN
        SELECT * INTO h FROM projects_config.model_providers
        WHERE provider_id = NEW.provider_id;
        SELECT * INTO r FROM projects_config.model_provider_revisions
        WHERE provider_id = NEW.provider_id AND provider_revision = NEW.current_revision;
        IF h.provider_id IS NULL OR r.provider_id IS NULL
           OR h.write_transaction_id <> transaction_id
           OR r.write_transaction_id <> transaction_id
           OR h.current_revision <> NEW.current_revision
           OR NEW.state NOT IN ('Draft', 'Available')
           OR (TG_OP = 'INSERT' AND
               (NEW.state <> 'Draft' OR
                NEW.current_revision <> 1 OR
                ROW(NEW.created_by_actor_id, NEW.created_at)
                IS DISTINCT FROM ROW(NEW.updated_by_actor_id, NEW.updated_at)))
           OR (TG_OP = 'UPDATE' AND
               (OLD.state NOT IN ('Draft', 'Available') OR
                NEW.current_revision <> OLD.current_revision + 1 OR
                ROW(NEW.provider_id, NEW.scope, NEW.project_id, NEW.created_by_actor_id, NEW.created_at)
                IS DISTINCT FROM
                ROW(OLD.provider_id, OLD.scope, OLD.project_id, OLD.created_by_actor_id, OLD.created_at))) THEN
            RAISE EXCEPTION 'provider transition is unavailable'
                USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
        END IF;
    ELSE
        r := NEW;
        SELECT * INTO h FROM projects_config.model_providers WHERE provider_id = NEW.provider_id;
        IF h.provider_id IS NULL OR h.write_transaction_id <> transaction_id
           OR NEW.write_transaction_id <> transaction_id
           OR h.current_revision <> NEW.provider_revision
           OR h.state NOT IN ('Draft', 'Available')
           OR ROW(h.scope, h.project_id, h.display_name, h.type, h.base_url, h.deployment,
                  h.wire_api, h.azure_api_version, h.reasoning_efforts, h.prompt_capacity_tokens,
                  h.updated_by_actor_id, h.updated_at)
              IS DISTINCT FROM
              ROW(NEW.scope, NEW.project_id, NEW.display_name, NEW.type, NEW.base_url, NEW.deployment,
                  NEW.wire_api, NEW.azure_api_version, NEW.reasoning_efforts, NEW.prompt_capacity_tokens,
                  NEW.created_by_actor_id, NEW.created_at) THEN
            RAISE EXCEPTION 'provider transition is unavailable'
                USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
        END IF;
                        IF NEW.provider_revision = 1 THEN
                            IF h.state <> 'Draft'
                               OR NEW.credential_version IS NOT NULL OR NEW.credential_slot_id IS NOT NULL
                               OR NEW.credential_secret_id IS NOT NULL OR NEW.rate_card_pin_json IS NOT NULL THEN
                                RAISE EXCEPTION 'provider transition is unavailable'
                                    USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                            END IF;
                        ELSE
                            SELECT * INTO previous FROM projects_config.model_provider_revisions
                            WHERE provider_id = NEW.provider_id AND provider_revision = NEW.provider_revision - 1;
                            IF previous.provider_id IS NULL THEN
                                RAISE EXCEPTION 'provider transition is unavailable'
                                    USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                            END IF;

                            SELECT * INTO op FROM projects_config.model_provider_credential_operations
                            WHERE operation_id = NEW.operation_id
                              AND write_transaction_id = transaction_id
                              AND provider_id = NEW.provider_id
                              AND provider_revision = NEW.provider_revision
                              AND scope = NEW.scope
                              AND project_id IS NOT DISTINCT FROM NEW.project_id;

                            IF h.state = 'Available' THEN
                                IF op.operation_id IS NULL
                                   OR op.operation_kind IS DISTINCT FROM 'Publish'
                                   OR op.provider_state IS DISTINCT FROM 'Available'
                                   OR NEW.credential_version IS NULL OR NEW.credential_slot_id IS NULL OR NEW.credential_secret_id IS NULL
                                   OR NEW.credential_version IS DISTINCT FROM op.credential_version
                                   OR NEW.credential_slot_id IS DISTINCT FROM op.credential_slot_id
                                   OR NEW.credential_secret_id IS DISTINCT FROM op.credential_secret_id
                                   OR NEW.configuration_hash IS DISTINCT FROM previous.configuration_hash
                                   OR NEW.configuration_hash IS DISTINCT FROM op.configuration_hash
                                   OR NEW.rate_card_id IS NULL OR length(NEW.rate_card_id) = 0
                                   OR NEW.rate_card_version IS NULL OR length(NEW.rate_card_version) = 0
                                   OR NEW.rate_card_id IS DISTINCT FROM previous.rate_card_id
                                   OR NEW.rate_card_version IS DISTINCT FROM previous.rate_card_version
                                   OR NEW.rate_card_pin_json IS NULL
                                   OR pg_catalog.jsonb_typeof(NEW.rate_card_pin_json) <> 'object'
                                   OR (NEW.rate_card_pin_json ->> 'rateCardId') IS DISTINCT FROM NEW.rate_card_id
                                   OR (NEW.rate_card_pin_json ->> 'rateCardVersion') IS DISTINCT FROM NEW.rate_card_version
                                   OR COALESCE(NEW.rate_card_pin_json ->> 'contentHash', '') !~ '^[0-9a-f]{64}$'
                                   OR pg_catalog.jsonb_typeof(NEW.rate_card_pin_json -> 'provenance') <> 'object'
                                   OR COALESCE(NEW.rate_card_pin_json -> 'provenance' ->> 'source', '') NOT IN ('manual', 'azure-retail-prices')
                                   OR op.rate_card_id IS DISTINCT FROM NEW.rate_card_id
                                   OR op.rate_card_version IS DISTINCT FROM NEW.rate_card_version
                                   OR op.rate_card_pin_hash IS DISTINCT FROM (NEW.rate_card_pin_json ->> 'contentHash') THEN
                                    RAISE EXCEPTION 'provider transition is unavailable'
                                        USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                                END IF;
                            ELSE
                                IF NEW.rate_card_pin_json IS NOT NULL THEN
                                    RAISE EXCEPTION 'provider transition is unavailable'
                                        USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                                END IF;
                                IF ROW(NEW.credential_version, NEW.credential_slot_id, NEW.credential_secret_id)
                                   IS DISTINCT FROM
                                   ROW(previous.credential_version, previous.credential_slot_id, previous.credential_secret_id) THEN
                                    IF op.operation_id IS NULL OR
                                       NOT ((op.operation_kind = 'Publish' AND
                                             op.provider_state IS NOT DISTINCT FROM 'Draft' AND
                                             NEW.credential_version IS NOT DISTINCT FROM op.credential_version AND
                                             NEW.credential_slot_id IS NOT DISTINCT FROM op.credential_slot_id AND
                                             NEW.credential_secret_id IS NOT DISTINCT FROM op.credential_secret_id AND
                                             NEW.configuration_hash IS NOT DISTINCT FROM op.configuration_hash) OR
                                            (op.operation_kind = 'Disable' AND
                                             op.provider_state IS NOT DISTINCT FROM 'Draft' AND
                                             NEW.credential_version IS NULL AND
                                             NEW.credential_slot_id IS NULL AND
                                             NEW.credential_secret_id IS NULL AND
                                             NEW.configuration_hash IS NOT DISTINCT FROM op.configuration_hash)) THEN
                                        RAISE EXCEPTION 'provider transition is unavailable'
                                            USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                                    END IF;
                                ELSIF previous.rate_card_pin_json IS NOT NULL THEN
                                    IF op.operation_id IS NULL
                                       OR op.operation_kind IS DISTINCT FROM 'Publish'
                                       OR op.provider_state IS DISTINCT FROM 'Draft'
                                       OR NEW.configuration_hash IS DISTINCT FROM op.configuration_hash THEN
                                        RAISE EXCEPTION 'provider transition is unavailable'
                                            USING ERRCODE = '23514', CONSTRAINT = 'ck_model_provider_write_guard';
                                    END IF;
                                END IF;
                            END IF;
                        END IF;
    END IF;
    RETURN NULL;
END;`;

const providerWriteGuard = (trigger, marker, triggerType) => ({
  trigger,
  function: marker ? 'mark_model_provider_write()' : 'check_model_provider_pair()',
  triggerType,
  message: 'provider transition is unavailable',
  sqlState: '23514',
  functionSource: marker ? PROVIDER_WRITE_MARKER_SOURCE : PROVIDER_WRITE_PAIR_SOURCE,
  deferrable: !marker,
});

const APPEND_ONLY_GUARDS = {
  projects_config: {
    model_providers: [
      providerReferenceGuard('model_providers_reference_guard'),
      {
        trigger: 'model_providers_id_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 19,
        message: 'records in %.% are immutable', sqlState: '55000',
        column: 'provider_id', condition: '((old.provider_id)::text IS DISTINCT FROM (new.provider_id)::text)',
      },
      providerWriteGuard('model_providers_write_marker', true, 23),
      providerWriteGuard('model_providers_write_pair', false, 21),
    ],
    model_provider_reference_reservations: [
      providerReferenceGuard('model_provider_reference_cross_table_guard'),
      {
        trigger: 'model_provider_reference_installation_guard',
        function: 'guard_provider_reference_installation()', triggerType: 7,
        message: 'provider reference installation mismatch', sqlState: '23514',
        functionSource: `DECLARE
    current_installation uuid;
BEGIN
    PERFORM pg_catalog.pg_advisory_xact_lock(
        pg_catalog.hashtextextended('agentweaver.projects_config.model_provider_create', 0));
    IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION 'provider create requires read committed isolation'
            USING ERRCODE = '40001';
    END IF;
    SELECT installation_id INTO current_installation
    FROM projects_config.installation_identity WHERE singleton = true;
    IF current_installation IS NULL OR NEW.installation_id IS NULL OR
       NEW.installation_id <> current_installation THEN
        RAISE EXCEPTION 'provider reference installation mismatch'
            USING ERRCODE = '23514', CONSTRAINT = 'ck_provider_reference_installation_id';
    END IF;
    RETURN NEW;
END;`,
      },
      {
        trigger: 'model_provider_reference_reservations_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'model_provider_reference_reservations_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    model_provider_revisions: [
      {
        trigger: 'model_provider_revisions_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'model_provider_revisions_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      providerWriteGuard('model_provider_revisions_write_marker', true, 7),
      providerWriteGuard('model_provider_revisions_write_pair', false, 5),
      {
        trigger: 'model_provider_revisions_operation_id_reservation',
        function: 'reserve_model_provider_operation_id()', triggerType: 7,
        message: 'provider operation ID is already used', sqlState: '23505',
        functionSource: `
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
END;`,
      },
    ],
    model_provider_removals: [
      {
        trigger: 'model_provider_removals_immutable',
        function: 'guard_model_provider_removal()', triggerType: 31,
        message: 'provider removal records are immutable', sqlState: '55000',
        functionSource: `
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
END;`,
      },
      {
        trigger: 'model_provider_removals_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'model_provider_removals_completion_consistency',
        function: 'check_model_provider_removal_completion()', triggerType: 21,
        message: 'provider removal completion is inconsistent', sqlState: '23514',
        deferrable: true,
        functionSource: `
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
END;`,
      },
    ],
    model_provider_credential_operations: [
      {
        trigger: 'model_provider_credential_operations_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'model_provider_credential_operations_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    model_provider_credential_preflights: [
      {
        trigger: 'model_provider_credential_preflights_consume_only',
        function: 'guard_model_provider_credential_preflight_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'model_provider_credential_preflights_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    model_provider_host_requests: [
      {
        trigger: 'model_provider_host_requests_guard_mutation',
        function: 'guard_model_provider_host_request_mutation()', triggerType: 27,
        message: 'model provider host requests cannot be deleted', sqlState: '55000',
      },
      {
        trigger: 'model_provider_host_requests_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_policy_revisions: [
      {
        trigger: 'native_acs_policy_revisions_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_revisions_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_policy_preparations: [
      {
        trigger: 'native_acs_policy_preparations_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_preparations_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_policy_artifact_files: [
      {
        trigger: 'native_acs_policy_artifact_files_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_artifact_files_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_artifact_files_insert_with_revision',
        function: 'require_native_acs_policy_file_insert_in_revision_transaction()',
        triggerType: 7,
        message: 'native ACS policy files must be inserted with their revision',
        sqlState: '55000',
        functionSource: `BEGIN
          IF NEW.write_transaction_id <> pg_catalog.pg_current_xact_id()::text
              OR NOT EXISTS (
                  SELECT 1
                  FROM projects_config.native_acs_policy_revisions AS revision
                  WHERE revision.scope_type = NEW.scope_type
                    AND revision.scope_id = NEW.scope_id
                    AND revision.policy_id = NEW.policy_id
                    AND revision.revision = NEW.revision
                    AND revision.write_transaction_id = NEW.write_transaction_id) THEN
              RAISE EXCEPTION 'native ACS policy files must be inserted with their revision'
                  USING ERRCODE = '55000';
          END IF;
          RETURN NEW;
        END;`,
      },
    ],
    native_acs_policy_idempotency: [
      {
        trigger: 'native_acs_policy_idempotency_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_idempotency_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_policy_change_audit: [
      {
        trigger: 'native_acs_policy_change_audit_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_change_audit_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_policy_outbox: [
      {
        trigger: 'native_acs_policy_outbox_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_policy_outbox_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    native_acs_project_policy_baselines: [
      {
        trigger: 'native_acs_project_policy_baselines_insert_guard',
        function: 'guard_native_acs_project_policy_baseline_insert()',
        triggerType: 7,
        message: 'new native ACS project policy baselines must start Approved with no pin, revoke, or consume state',
        sqlState: '55000',
        functionSource: [
          'BEGIN',
          "    IF NEW.state <> 'Approved'",
          '        OR NEW.operator_issuer IS NOT NULL',
          '        OR NEW.operator_actor_id IS NOT NULL',
          '        OR NEW.operator_membership_id IS NOT NULL',
          '        OR NEW.operator_membership_revision IS NOT NULL',
          '        OR NEW.pin_idempotency_key IS NOT NULL',
          '        OR NEW.pin_request_digest IS NOT NULL',
          '        OR NEW.pin_scope_digest IS NOT NULL',
          '        OR NEW.platform_policy_id IS NOT NULL',
          '        OR NEW.platform_policy_revision IS NOT NULL',
          '        OR NEW.platform_content_sha256 IS NOT NULL',
          '        OR NEW.pin_reason IS NOT NULL',
          '        OR NEW.pin_correlation_id IS NOT NULL',
          '        OR NEW.pinned_at IS NOT NULL',
          '        OR NEW.revoked_by_issuer IS NOT NULL',
          '        OR NEW.revoked_by_actor_id IS NOT NULL',
          '        OR NEW.revoked_reason IS NOT NULL',
          '        OR NEW.revoked_correlation_id IS NOT NULL',
          '        OR NEW.revoked_at IS NOT NULL',
          '        OR NEW.consumed_revision IS NOT NULL',
          '        OR NEW.consumed_at IS NOT NULL THEN',
          "        RAISE EXCEPTION 'new native ACS project policy baselines must start Approved with no pin, revoke, or consume state'",
          "            USING ERRCODE = '55000';",
          '    END IF;',
          '    RETURN NEW;',
          'END;',
        ].join('\n'),
      },
      {
        trigger: 'native_acs_project_policy_baselines_transition_guard',
        function: 'guard_native_acs_project_policy_baseline_transition()',
        triggerType: 19,
        message: 'invalid native ACS project policy baseline state transition',
        sqlState: '55000',
        functionSource: [
          'BEGIN',
          '    IF NEW.baseline_id IS DISTINCT FROM OLD.baseline_id',
          '        OR NEW.installation_id IS DISTINCT FROM OLD.installation_id',
          '        OR NEW.tenant_id IS DISTINCT FROM OLD.tenant_id',
          '        OR NEW.project_id IS DISTINCT FROM OLD.project_id',
          '        OR NEW.policy_id IS DISTINCT FROM OLD.policy_id',
          '        OR NEW.content_sha256 IS DISTINCT FROM OLD.content_sha256',
          '        OR NEW.artifact IS DISTINCT FROM OLD.artifact',
          '        OR NEW.profile_id IS DISTINCT FROM OLD.profile_id',
          '        OR NEW.approver_issuer IS DISTINCT FROM OLD.approver_issuer',
          '        OR NEW.approver_actor_id IS DISTINCT FROM OLD.approver_actor_id',
          '        OR NEW.approver_membership_id IS DISTINCT FROM OLD.approver_membership_id',
          '        OR NEW.approver_membership_revision IS DISTINCT FROM OLD.approver_membership_revision',
          '        OR NEW.approver_assignment_id IS DISTINCT FROM OLD.approver_assignment_id',
          '        OR NEW.approver_assignment_revision IS DISTINCT FROM OLD.approver_assignment_revision',
          '        OR NEW.approval_idempotency_key IS DISTINCT FROM OLD.approval_idempotency_key',
          '        OR NEW.approval_request_digest IS DISTINCT FROM OLD.approval_request_digest',
          '        OR NEW.approval_scope_digest IS DISTINCT FROM OLD.approval_scope_digest',
          '        OR NEW.approval_reason IS DISTINCT FROM OLD.approval_reason',
          '        OR NEW.approval_correlation_id IS DISTINCT FROM OLD.approval_correlation_id',
          '        OR NEW.approved_at IS DISTINCT FROM OLD.approved_at THEN',
          "        RAISE EXCEPTION 'native ACS project policy baseline approval fields are immutable'",
          "            USING ERRCODE = '55000';",
          '    END IF;',
          "    IF OLD.state = 'Approved' AND NEW.state = 'Pinned' THEN",
          '        IF NEW.operator_issuer IS NULL OR NEW.operator_actor_id IS NULL',
          '            OR NEW.operator_membership_id IS NULL OR NEW.operator_membership_revision IS NULL',
          '            OR NEW.pin_idempotency_key IS NULL OR NEW.pin_request_digest IS NULL',
          '            OR NEW.pin_scope_digest IS NULL OR NEW.platform_policy_id IS NULL',
          '            OR NEW.platform_policy_revision IS NULL OR NEW.platform_content_sha256 IS NULL',
          '            OR NEW.pin_reason IS NULL OR NEW.pin_correlation_id IS NULL',
          '            OR NEW.pinned_at IS NULL',
          '            OR NEW.revoked_by_issuer IS DISTINCT FROM OLD.revoked_by_issuer',
          '            OR NEW.revoked_by_actor_id IS DISTINCT FROM OLD.revoked_by_actor_id',
          '            OR NEW.revoked_reason IS DISTINCT FROM OLD.revoked_reason',
          '            OR NEW.revoked_correlation_id IS DISTINCT FROM OLD.revoked_correlation_id',
          '            OR NEW.revoked_at IS DISTINCT FROM OLD.revoked_at',
          '            OR NEW.consumed_revision IS DISTINCT FROM OLD.consumed_revision',
          '            OR NEW.consumed_at IS DISTINCT FROM OLD.consumed_at THEN',
          "            RAISE EXCEPTION 'invalid native ACS project policy baseline pin transition'",
          "                USING ERRCODE = '55000';",
          '        END IF;',
          '        RETURN NEW;',
          "    ELSIF OLD.state IN ('Approved', 'Pinned') AND NEW.state = 'Revoked' THEN",
          '        IF NEW.revoked_by_issuer IS NULL OR NEW.revoked_by_actor_id IS NULL',
          '            OR NEW.revoked_reason IS NULL OR NEW.revoked_correlation_id IS NULL',
          '            OR NEW.revoked_at IS NULL',
          '            OR NEW.operator_issuer IS DISTINCT FROM OLD.operator_issuer',
          '            OR NEW.operator_actor_id IS DISTINCT FROM OLD.operator_actor_id',
          '            OR NEW.operator_membership_id IS DISTINCT FROM OLD.operator_membership_id',
          '            OR NEW.operator_membership_revision IS DISTINCT FROM OLD.operator_membership_revision',
          '            OR NEW.pin_idempotency_key IS DISTINCT FROM OLD.pin_idempotency_key',
          '            OR NEW.pin_request_digest IS DISTINCT FROM OLD.pin_request_digest',
          '            OR NEW.pin_scope_digest IS DISTINCT FROM OLD.pin_scope_digest',
          '            OR NEW.platform_policy_id IS DISTINCT FROM OLD.platform_policy_id',
          '            OR NEW.platform_policy_revision IS DISTINCT FROM OLD.platform_policy_revision',
          '            OR NEW.platform_content_sha256 IS DISTINCT FROM OLD.platform_content_sha256',
          '            OR NEW.pin_reason IS DISTINCT FROM OLD.pin_reason',
          '            OR NEW.pin_correlation_id IS DISTINCT FROM OLD.pin_correlation_id',
          '            OR NEW.pinned_at IS DISTINCT FROM OLD.pinned_at',
          '            OR NEW.consumed_revision IS DISTINCT FROM OLD.consumed_revision',
          '            OR NEW.consumed_at IS DISTINCT FROM OLD.consumed_at THEN',
          "            RAISE EXCEPTION 'invalid native ACS project policy baseline revoke transition'",
          "                USING ERRCODE = '55000';",
          '        END IF;',
          '        RETURN NEW;',
          "    ELSIF OLD.state = 'Pinned' AND NEW.state = 'Consumed' THEN",
          '        IF NEW.consumed_revision IS DISTINCT FROM 1 OR NEW.consumed_at IS NULL',
          '            OR NEW.operator_issuer IS DISTINCT FROM OLD.operator_issuer',
          '            OR NEW.operator_actor_id IS DISTINCT FROM OLD.operator_actor_id',
          '            OR NEW.operator_membership_id IS DISTINCT FROM OLD.operator_membership_id',
          '            OR NEW.operator_membership_revision IS DISTINCT FROM OLD.operator_membership_revision',
          '            OR NEW.pin_idempotency_key IS DISTINCT FROM OLD.pin_idempotency_key',
          '            OR NEW.pin_request_digest IS DISTINCT FROM OLD.pin_request_digest',
          '            OR NEW.pin_scope_digest IS DISTINCT FROM OLD.pin_scope_digest',
          '            OR NEW.platform_policy_id IS DISTINCT FROM OLD.platform_policy_id',
          '            OR NEW.platform_policy_revision IS DISTINCT FROM OLD.platform_policy_revision',
          '            OR NEW.platform_content_sha256 IS DISTINCT FROM OLD.platform_content_sha256',
          '            OR NEW.pin_reason IS DISTINCT FROM OLD.pin_reason',
          '            OR NEW.pin_correlation_id IS DISTINCT FROM OLD.pin_correlation_id',
          '            OR NEW.pinned_at IS DISTINCT FROM OLD.pinned_at',
          '            OR NEW.revoked_by_issuer IS DISTINCT FROM OLD.revoked_by_issuer',
          '            OR NEW.revoked_by_actor_id IS DISTINCT FROM OLD.revoked_by_actor_id',
          '            OR NEW.revoked_reason IS DISTINCT FROM OLD.revoked_reason',
          '            OR NEW.revoked_correlation_id IS DISTINCT FROM OLD.revoked_correlation_id',
          '            OR NEW.revoked_at IS DISTINCT FROM OLD.revoked_at',
          '            OR NOT EXISTS (',
          '                SELECT 1',
          '                FROM projects_config.native_acs_policy_heads AS head',
          '                JOIN projects_config.native_acs_policy_revisions AS revision',
          '                  ON revision.scope_type = head.scope_type',
          '                 AND revision.scope_id = head.scope_id',
          '                 AND revision.policy_id = head.policy_id',
          '                 AND revision.revision = head.current_revision',
          "                WHERE head.scope_type = 'Project'",
          '                  AND head.scope_id = OLD.project_id',
          "                  AND head.policy_id = 'canonical'",
          '                  AND head.current_revision = 1',
          '                  AND revision.revision = 1) THEN',
          "            RAISE EXCEPTION 'invalid native ACS project policy baseline consume transition'",
          "                USING ERRCODE = '55000';",
          '        END IF;',
          '        RETURN NEW;',
          '    ELSE',
          "        RAISE EXCEPTION 'invalid native ACS project policy baseline state transition'",
          "            USING ERRCODE = '55000';",
          '    END IF;',
          'END;',
        ].join('\n'),
      },
      {
        trigger: 'native_acs_project_policy_baselines_no_delete',
        function: 'reject_immutable_record_mutation()', triggerType: 11,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'native_acs_project_policy_baselines_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_governance_decision_stream_heads: [
      {
        trigger: 'project_governance_decision_head_initialize',
        function: 'require_governance_decision_head_initialize()', triggerType: 7,
        message: 'governance decision stream head must start at genesis', sqlState: '55000',
        functionSource: `BEGIN
          IF NEW.sequence <> 0 OR NEW.fence_generation <> 0
              OR NEW.head_hash <> repeat('0', 64) THEN
              RAISE EXCEPTION 'governance decision stream head must start at genesis'
                  USING ERRCODE = '55000';
          END IF;
          RETURN NEW;
        END;`,
      },
      {
        trigger: 'project_governance_decision_head_advance',
        function: 'require_governance_decision_head_advance()', triggerType: 19,
        message: 'governance decision head must advance with its record and outbox', sqlState: '55000',
        functionSource: `BEGIN
          IF NEW.sequence <> OLD.sequence + 1
              OR NEW.fence_generation <> OLD.fence_generation + 1
              OR NEW.head_hash !~ '^[0-9a-f]{64}$'
              OR NOT EXISTS (
                  SELECT 1
                  FROM projects_config.project_governance_decisions AS decision
                  JOIN projects_config.project_governance_decision_outbox AS outbox
                    ON outbox.decision_id = decision.decision_id
                  WHERE decision.scope_type = NEW.scope_type
                    AND decision.scope_id = NEW.scope_id
                    AND decision.resource_type = NEW.resource_type
                    AND decision.resource_id = NEW.resource_id
                    AND decision.sequence = NEW.sequence
                    AND decision.previous_hash = OLD.head_hash
                    AND decision.record_hash = NEW.head_hash
                    AND decision.write_transaction_id = pg_current_xact_id()::text
                    AND outbox.sequence = decision.sequence
                    AND outbox.record_hash = decision.record_hash
                    AND outbox.write_transaction_id = pg_current_xact_id()::text
              ) THEN
              RAISE EXCEPTION 'governance decision head must advance with its record and outbox'
                  USING ERRCODE = '55000';
          END IF;
          RETURN NEW;
        END;`,
      },
      {
        trigger: 'project_governance_decision_heads_no_delete',
        function: 'reject_governance_decision_head_removal()', triggerType: 11,
        message: 'governance decision stream heads cannot be removed', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decision_heads_no_truncate',
        function: 'reject_governance_decision_head_removal()', triggerType: 34,
        message: 'governance decision stream heads cannot be removed', sqlState: '55000',
      },
    ],
    project_governance_decisions: [
      {
        trigger: 'project_governance_decisions_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decisions_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decisions_stamp_transaction',
        function: 'stamp_governance_decision_transaction_id()', triggerType: 7,
        functionSource: 'BEGIN NEW.write_transaction_id := pg_catalog.pg_current_xact_id()::text; RETURN NEW; END',
      },
    ],
    project_governance_decision_outbox: [
      {
        trigger: 'project_governance_decision_outbox_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decision_outbox_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decision_outbox_stamp_transaction',
        function: 'stamp_governance_decision_transaction_id()', triggerType: 7,
        functionSource: 'BEGIN NEW.write_transaction_id := pg_catalog.pg_current_xact_id()::text; RETURN NEW; END',
      },
    ],
    project_governance_decision_checkpoints: [
      {
        trigger: 'project_governance_decision_checkpoints_anchor',
        function: 'require_governance_checkpoint_anchor()', triggerType: 7,
        message: 'governance checkpoint must reference a stream record', sqlState: '55000',
        functionSource: `BEGIN
          IF NOT EXISTS (
              SELECT 1
              FROM projects_config.project_governance_decision_stream_heads AS head
              WHERE head.scope_type = NEW.scope_type
                AND head.scope_id = NEW.scope_id
                AND head.resource_type = NEW.resource_type
                AND head.resource_id = NEW.resource_id
                AND head.sequence >= NEW.sequence
                AND (
                    NEW.sequence = 0 AND head.sequence = 0
                        AND NEW.head_hash = repeat('0', 64)
                    OR NEW.sequence > 0 AND EXISTS (
                        SELECT 1
                        FROM projects_config.project_governance_decisions AS decision
                        WHERE decision.scope_type = NEW.scope_type
                          AND decision.scope_id = NEW.scope_id
                          AND decision.resource_type = NEW.resource_type
                          AND decision.resource_id = NEW.resource_id
                          AND decision.sequence = NEW.sequence
                          AND decision.record_hash = NEW.head_hash
                    )
                )
          ) THEN
              RAISE EXCEPTION 'governance checkpoint must reference a stream record'
                  USING ERRCODE = '55000';
          END IF;
          RETURN NEW;
        END;`,
      },
      {
        trigger: 'project_governance_decision_checkpoints_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_governance_decision_checkpoints_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_skill_content_revisions: [
      {
        trigger: 'project_skill_content_revisions_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_skill_content_revisions_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_skill_trust_evidence: [
      {
        trigger: 'project_skill_trust_evidence_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_skill_trust_evidence_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_skill_admissions: [
      {
        trigger: 'project_skill_admissions_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_skill_admissions_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_skill_refresh_receipts: [
      {
        trigger: 'project_skill_refresh_receipts_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_skill_refresh_receipts_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
    project_skill_refresh_audit_intents: [
      {
        trigger: 'project_skill_refresh_audit_intents_immutable',
        function: 'reject_immutable_record_mutation()', triggerType: 27,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
      {
        trigger: 'project_skill_refresh_audit_intents_no_truncate',
        function: 'reject_immutable_record_mutation()', triggerType: 34,
        message: 'records in %.% are immutable', sqlState: '55000',
      },
    ],
  },
  environment: {
    platform_policy_apply_reservations: [
      {
        trigger: 'platform_policy_apply_reservations_consistent_identity',
        function: 'enforce_platform_policy_apply_reservation_identity()', triggerType: 7,
        message: 'platform policy apply reservation content conflicts', sqlState: '23514',
        functionSource: `BEGIN
          PERFORM pg_advisory_xact_lock(hashtextextended(NEW.target_id, 0));
          IF EXISTS (
              SELECT 1
              FROM environment.platform_policy_apply_reservations existing
              WHERE existing.target_id = NEW.target_id
                AND existing.source_epoch = NEW.source_epoch
                AND existing.generation = NEW.generation
                AND (
                    existing.source_id IS DISTINCT FROM NEW.source_id OR
                    existing.source_revision IS DISTINCT FROM NEW.source_revision OR
                    existing.source_hash IS DISTINCT FROM NEW.source_hash OR
                    existing.intent_hash IS DISTINCT FROM NEW.intent_hash OR
                    existing.provider_request_json IS DISTINCT FROM NEW.provider_request_json
                )
          ) THEN
              RAISE EXCEPTION 'platform policy apply reservation content conflicts'
                  USING ERRCODE = '23514';
          END IF;
          RETURN NEW;
        END;`,
      },
      {
        trigger: 'platform_policy_apply_reservations_active_hold_fence',
        function: 'enforce_platform_policy_reservation_hold_fence()', triggerType: 7,
        message: 'target has a policy hold', sqlState: '23514',
        functionSource: `BEGIN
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
        END;`,
      },
      {
        trigger: 'platform_policy_apply_reservations_immutable',
        function: 'reject_platform_policy_apply_reservation_mutation()', triggerType: 27,
        message: 'platform policy apply reservations are append-only', sqlState: '55000',
      },
      {
        trigger: 'platform_policy_apply_reservations_no_truncate',
        function: 'reject_platform_policy_apply_reservation_mutation()', triggerType: 34,
        message: 'platform policy apply reservations are append-only', sqlState: '55000',
      },
    ],
    platform_policy_proof_holds: [
      {
        trigger: 'platform_policy_proof_holds_reservation_fence',
        function: 'enforce_platform_policy_hold_reservation_fence()', triggerType: 7,
        message: 'policy hold does not match the latest reservation', sqlState: '23514',
        functionSource: `BEGIN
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
        END;`,
      },
      {
        trigger: 'platform_policy_proof_holds_immutable',
        function: 'reject_platform_policy_proof_mutation()', triggerType: 27,
        message: 'platform policy proof records are append-only', sqlState: '55000',
      },
      {
        trigger: 'platform_policy_proof_holds_no_truncate',
        function: 'reject_platform_policy_proof_mutation()', triggerType: 34,
        message: 'platform policy proof records are append-only', sqlState: '55000',
      },
    ],
    platform_policy_proof_receipts: [
      {
        trigger: 'platform_policy_proof_receipts_hold_identity',
        function: 'enforce_platform_policy_proof_receipt_hold()', triggerType: 7,
        message: 'platform policy proof receipt does not match its hold', sqlState: '23514',
        functionSource: `BEGIN
          IF NOT EXISTS (
              SELECT 1
              FROM environment.platform_policy_proof_holds hold
              WHERE hold.hold_id = NEW.hold_id
                AND hold.target_id = NEW.target_id
                AND hold.reservation_id = NEW.reservation_id
                AND hold.profile_digest = NEW.profile_digest
                AND hold.guard_digest = NEW.guard_digest
          ) THEN
              RAISE EXCEPTION 'platform policy proof receipt does not match its hold'
                  USING ERRCODE = '23514';
          END IF;
          RETURN NEW;
        END;`,
      },
      {
        trigger: 'platform_policy_proof_receipts_immutable',
        function: 'reject_platform_policy_proof_mutation()', triggerType: 27,
        message: 'platform policy proof records are append-only', sqlState: '55000',
      },
      {
        trigger: 'platform_policy_proof_receipts_no_truncate',
        function: 'reject_platform_policy_proof_mutation()', triggerType: 34,
        message: 'platform policy proof records are append-only', sqlState: '55000',
      },
    ],
    provider_host_request_receipts: [
      {
        trigger: 'provider_host_request_receipts_immutable',
        function: 'reject_provider_host_request_receipt_mutation()', triggerType: 27,
        message: 'provider host request receipts are immutable', sqlState: '55000',
      },
      {
        trigger: 'provider_host_request_receipts_no_truncate',
        function: 'reject_provider_host_request_receipt_mutation()', triggerType: 34,
        message: 'provider host request receipts are immutable', sqlState: '55000',
      },
    ],
  },
  orchestrator: {
    maf_runtime_evidence_receipts: [
      {
        trigger: 'maf_runtime_evidence_receipts_immutable',
        function: 'reject_maf_runtime_evidence_mutation()', triggerType: 27,
        message: 'MAF runtime evidence receipts are append-only', sqlState: null,
      },
      {
        trigger: 'maf_runtime_evidence_receipts_no_truncate',
        function: 'reject_maf_runtime_evidence_mutation()', triggerType: 34,
        message: 'MAF runtime evidence receipts are append-only', sqlState: null,
      },
    ],
    p1_run_request_provenance: [
      {
        trigger: 'p1_run_request_provenance_no_truncate',
        function: 'reject_p1_invocation_provenance_mutation()', triggerType: 34,
        message: 'P1 invocation provenance is append-only', sqlState: null,
      },
    ],
    p1_invocation_bindings: [
      {
        trigger: 'p1_invocation_bindings_no_truncate',
        function: 'reject_p1_invocation_provenance_mutation()', triggerType: 34,
        message: 'P1 invocation provenance is append-only', sqlState: null,
      },
    ],
  },
};

const FUNCTIONS = {
  projects_config: [
    'mark_model_provider_write()',
    'check_model_provider_pair()',
    'guard_model_provider_reference_cross_table()',
    'guard_provider_reference_installation()',
    'reject_immutable_record_mutation()',
    'guard_model_provider_credential_preflight_mutation()',
    'guard_model_provider_host_request_mutation()',
    'guard_model_provider_removal()',
    'check_model_provider_removal_completion()',
    'reserve_model_provider_operation_id()',
    'require_native_acs_policy_file_insert_in_revision_transaction()',
    'require_native_acs_policy_head_advance()',
    'guard_native_acs_platform_policy_direct_insert()',
    'guard_native_acs_platform_policy_outbox_direct_insert()',
    'guard_native_acs_project_policy_baseline_insert()',
    'guard_native_acs_project_policy_baseline_transition()',
    'require_governance_decision_head_initialize()',
    'require_governance_decision_head_advance()',
    'reject_governance_decision_head_removal()',
    'require_governance_checkpoint_anchor()',
    'stamp_governance_decision_transaction_id()',
    'bump_skill_admission_ordering()',
    'require_skill_admission_writer()',
    'register_verified_skill_release(uuid, text, text, text, text, text, text, text, timestamp with time zone)',
    'reject_authority_audit_mutation()',
    'reject_project_setup_operation_mutation()',
    'lock_casting_authority(uuid, text, text, text, bigint, text, boolean)',
    'lock_native_acs_policy_authority(uuid, text, text, text, bigint, text, text, uuid[], text[], text[], text[], bigint[])',
    'commit_guarded_platform_policy(uuid, text, text, text, bigint, uuid[], text[], text[], text[], bigint[], uuid, bigint, text, bigint, text, bytea, text[], bytea[], text, text, text, uuid, text, bigint, text, integer, uuid, uuid, timestamp with time zone)',
    'lock_credential_publication_authority(uuid, text, text, text, bigint, uuid, bigint, text, text)',
    'issue_p1_project(uuid, text, text, text, uuid, bigint, uuid, bigint)',
    'read_p1_project(uuid, text, text, text, uuid, bigint, uuid, bigint)',
  ],
  environment: [
    'enforce_p1_creation_link_immutability()',
    'enforce_platform_policy_apply_reservation_identity()',
    'enforce_platform_policy_reservation_hold_fence()',
    'enforce_platform_policy_hold_reservation_fence()',
    'enforce_platform_policy_proof_receipt_hold()',
    'reject_platform_policy_apply_reservation_mutation()',
    'reject_platform_policy_proof_mutation()',
    'reject_provider_host_request_receipt_mutation()',
    'guard_platform_policy_freeze_commit_transition()',
    'require_current_platform_policy_receipts(uuid, bigint, text, bigint, text)',
    'retire_platform_policy_claims_on_commit(uuid, uuid, bigint, bigint, bigint, text, bigint, text, uuid)',
  ],
  knowledge: [
    'reject_knowledge_revision_mutation()',
    'reject_memory_binding_mutation()',
    'reject_knowledge_record_delete()',
    'reject_accepted_effect_receipt_mutation()',
  ],
  events_sessions: [
    'reject_project_fact_mutation()',
    'reject_usage_history_mutation()',
    'reject_usage_receipt_mutation()',
    'reject_row_lock_record_update()',
  ],
  orchestrator: [
    'reject_policy_receipt_mutation()',
    'reject_run_selection_context_mutation()',
    'reject_run_selection_context_version_mutation()',
    'reject_runtime_registration_mutation()',
    'require_runtime_registration_revision_advance()',
    'reject_runtime_usage_mutation()',
    'reject_source_control_pin_mutation()',
    'reject_source_control_merge_request_mutation()',
    'guard_source_control_output_capture_mutation()',
    'guard_maf_execution_run_guard_mutation()',
    'guard_maf_execution_dispatch_mutation()',
    'reject_maf_execution_output_witness_mutation()',
    'reject_maf_execution_truncate()',
    'reject_reviewed_remote_tool_snapshot_mutation()',
    'enforce_suspend_resume_operation_phase()',
    'reject_session_consistency_manifest_mutation()',
    'reject_row_lock_record_update()',
    // Trigger function that keeps Guardrails evidence rows immutable.
    'reject_guardrails_evaluation_mutation()',
    'reject_maf_runtime_evidence_mutation()',
    // Spend budget trigger functions: reservations only move from outstanding to retired, cursors only
    // move forward, rows cannot be deleted, and both tables reject TRUNCATE.
    'guard_spend_budget_reservation_mutation()',
    'guard_spend_budget_cursor_mutation()',
    'reject_spend_budget_truncate()',
    'reject_p1_invocation_provenance_mutation()',
    // Migration 046 uses these owner-only functions to validate inserts and close jobs on cancellation.
    'guard_workflow_generation_job_insert()',
    'close_workflow_generation_jobs_on_cancel()',
    'guard_terminal_cleanup_recovery()',
  ],
};

// Column-scoped UPDATE for rows that may change only in named columns. These tables have no table-level
// UPDATE. Role revocation changes only its state and audit fields; decision heads advance only through
// the fenced append transaction.
const UPDATE_COLUMNS = {
  projects_config: {
    project_role_assignments: ['state', 'revision', 'revoked_by', 'revoked_at'],
    native_acs_policy_heads: ['current_revision', 'updated_at'],
    native_acs_project_policy_baselines: [
      'state', 'revoked_by_issuer', 'revoked_by_actor_id', 'revoked_reason', 'revoked_correlation_id', 'revoked_at',
      'consumed_revision', 'consumed_at',
    ],
    project_governance_decision_stream_heads: ['sequence', 'fence_generation', 'head_hash', 'updated_at'],
    model_provider_credential_preflights: ['consumed_at', 'consumed_by_kind'],
    model_provider_host_requests: [
      'delivery_state', 'attempt_count', 'next_attempt_at', 'lease_owner', 'lease_token',
      'lease_expires_at', 'environment_destination_id', 'delivered_at', 'failure_code',
      'last_attempt_at', 'updated_at',
    ],
  },
  environment: {
    platform_policy_coordination: ['epoch_high_water_mark', 'coordination_generation', 'updated_at'],
  },
};

const OWNER_ONLY_OBJECTS = {
  projects_config: {
    tables: ['project_setup_operations', 'model_provider_operation_ids'],
    sequences: ['platform_runtime_revisions_revision_seq'],
  },
};

const CROSS_SCHEMA_FUNCTIONS = {
  environment: [
    {
      signature: 'require_current_platform_policy_receipts(uuid, bigint, text, bigint, text)',
      owner: 'agentweaver-id-p1-postgres-migration',
      securityDefiner: true,
      searchPath: 'pg_catalog, pg_temp',
      grantees: ['agentweaver-id-projects-config-migration'],
    },
    {
      signature: 'retire_platform_policy_claims_on_commit(uuid, uuid, bigint, bigint, bigint, text, bigint, text, uuid)',
      owner: 'agentweaver-id-p1-postgres-migration',
      securityDefiner: true,
      searchPath: 'pg_catalog, pg_temp',
      grantees: ['agentweaver-id-projects-config-migration'],
    },
  ],
};

const PLATFORM_POLICY_PEER_ROLES = [
  {
    service: 'platform-policy-worker',
    schema: 'environment',
    role: 'agentweaver-id-environment-platform-policy-worker',
    ownerOnlyTables: [],
    ownerOnlySequences: [],
    tables: [
      { table: '__ef_migrations_history', privileges: ['SELECT'] },
      { table: 'platform_policy_enrolled_targets', privileges: ['SELECT'] },
      {
        table: 'platform_policy_coordination',
        privileges: ['SELECT'],
        updateColumns: ['epoch_high_water_mark', 'coordination_generation', 'updated_at'],
      },
      { table: 'platform_policy_freezes', privileges: ['SELECT', 'INSERT', 'UPDATE'] },
      { table: 'platform_policy_target_generations', privileges: ['SELECT', 'INSERT', 'UPDATE'] },
      { table: 'platform_policy_active_claims', privileges: ['SELECT', 'INSERT', 'UPDATE', 'DELETE'] },
      { table: 'platform_policy_abort_handoffs', privileges: ['SELECT', 'INSERT', 'UPDATE'] },
      { table: 'platform_policy_apply_reservations', privileges: ['SELECT', 'INSERT'] },
      { table: 'platform_policy_proof_holds', privileges: ['SELECT', 'INSERT'] },
      { table: 'platform_policy_proof_receipts', privileges: ['SELECT', 'INSERT'] },
    ],
    functions: [],
  },
  {
    service: 'platform-policy-writer',
    schema: 'environment',
    role: 'agentweaver-id-environment-platform-policy-writer',
    ownerOnlyTables: [],
    ownerOnlySequences: [],
    tables: [
      { table: '__ef_migrations_history', privileges: ['SELECT'] },
      { table: 'platform_policy_enrolled_targets', privileges: ['SELECT'] },
      { table: 'platform_policy_freezes', privileges: ['SELECT'] },
      { table: 'platform_policy_active_claims', privileges: ['SELECT'] },
      { table: 'platform_policy_abort_handoffs', privileges: ['SELECT'] },
      { table: 'platform_policy_apply_reservations', privileges: ['SELECT'] },
    ],
    functions: [],
  },
];

/** Builds the complete ordered role, schema, table, and sequence grant description. */
export function buildP1PostgresPlan(targetName = 'agentweaver') {
  const target = p1PostgresTarget(targetName);
  const services = SERVICES.map(([service, schema], index) => ({
    service,
    schema,
    role: `agentweaver-id-${service}`,
    principalObjectId: PRINCIPALS[targetName][index],
    ownerOnlyTables: OWNER_ONLY_OBJECTS[schema]?.tables ?? [],
    ownerOnlySequences: OWNER_ONLY_OBJECTS[schema]?.sequences ?? [],
    tables: Object.entries(GROUPS[schema]).flatMap(([privileges, names]) =>
      names.split(' ').map(table => {
        const appendOnlyGuards = APPEND_ONLY_GUARDS[schema]?.[table];
        const lockGuard = LOCK_GUARDS[schema]?.[table];
        return {
          table,
          privileges: privileges.split(','),
          // Only tables with planned column updates carry this key, so every other table's plan entry is unchanged.
          ...(UPDATE_COLUMNS[schema]?.[table] ? { updateColumns: [...UPDATE_COLUMNS[schema][table]] } : {}),
          ...(lockGuard ? {
            lockColumn: lockGuard.column,
            mutationDenialRequired: true,
            mutationDenialGuard: {
              trigger: lockGuard.trigger,
              function: lockGuard.function,
              triggerType: lockGuard.triggerType,
              message: lockGuard.message,
              sqlState: lockGuard.sqlState,
            },
          } : {}),
          ...(appendOnlyGuards ? {
            mutationDenialRequired: true,
            mutationDenialGuards: appendOnlyGuards,
          } : {}),
        };
      })),
    functions: FUNCTIONS[schema].map(signature => ({
      signature,
      execute: signature.startsWith('lock_casting_authority(') ||
        signature.startsWith('lock_native_acs_policy_authority(') ||
        signature.startsWith('commit_guarded_platform_policy(') ||
        signature.startsWith('lock_credential_publication_authority(') ||
        signature.startsWith('register_verified_skill_release(') ||
        signature.startsWith('issue_p1_project(') ||
        signature.startsWith('read_p1_project('),
    })),
    ...(CROSS_SCHEMA_FUNCTIONS[schema] ? { crossSchemaFunctions: CROSS_SCHEMA_FUNCTIONS[schema] } : {}),
  }));
  return {
    formatVersion: 1,
    target: { ...target },
    services,
    platformPolicyPeerRoles: PLATFORM_POLICY_PEER_ROLES.map(entry => ({
      ...entry,
      ownerOnlyTables: [...entry.ownerOnlyTables],
      ownerOnlySequences: [...entry.ownerOnlySequences],
      tables: entry.tables.map(table => ({
        ...table,
        privileges: [...table.privileges],
        ...(table.updateColumns ? { updateColumns: [...table.updateColumns] } : {}),
      })),
      functions: [...entry.functions],
    })),
    // 022 adds completed_at; 023 adds interactive requests and cancellation with the exact grants above.
    // 024 adds private Chief of Staff conversations and Priorities; 025 adds caller dismissal receipts;
    // 026 adds backlog task content columns and needs no new grants; 027 adds periodic issue sync settings and receipts.
    // 028 adds the append-only guardrails_evaluations table. 029 adds the spend budget tables.
    // 030 adds append-only plan promotion and task origin rows with SELECT,INSERT grants.
    // 031 adds caller dismissals of promotion notices with SELECT,INSERT grants.
    // 032 adds pull-request records; 033 extends Priority links; 036 and 037 reuse the trigger from 021.
    // 035 adds a position column to backlog_tasks and requires its runtime DELETE grant.
    // 038 adds the retry-safe Source Control pull-request operation ledger; 039 adds runtime evidence receipts;
    // 040 adds P1 request provenance and invocation bindings; 041 adds numeric-limit no-send receipts.
    // 042 adds coordinator run-start intents with exact SELECT,INSERT,UPDATE grants.
    // 043 and 045 add native root-turn evidence kinds; 044 adds replacement operations.
    // 047 guards recovery while terminal cleanup is admitted; 048 binds PR effect and result identity.
    // 049 adds the owner-managed runtime-observation cursor table; 050 adds supersession receipts;
    // 051 adds immutable native-child rebind receipts; 052 indexes accepted_runs(tenant_id, run_id, project_id).
    // 053 adds native-approval suspension state; 054 binds work-plan generation to exact workflow and task revisions.
    coreVersions: [...Array.from({ length: 16 }, (_, index) => index + 1), 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54],
    // Bind each owner migration catalog into the reviewed plan hash.
    environmentVersions: Array.from({ length: 22 }, (_, index) => index + 1),
    eventsVersions: Array.from({ length: 13 }, (_, index) => index + 1),
    executionRequirements: [
      'Exact reviewed source and actual Core merge are present in the current base.',
      'A separate approval permits the five SQL login mappings, schema initialization, and exact grants.',
      'The Environment bootstrap profile replacement store receives exactly SELECT,INSERT on environment.runtime_bootstrap_profile_replacements and receives no UPDATE, DELETE, or default privileges.',
      'Every principal object ID must come from the current target identity deployment; unresolved markers block initialization before credential requests.',
      'The exact installed row-lock and append-only mutation-denial triggers are read back before grants; restricted-role PostgreSQL tests prove row locks, mutation denial, and every source-owned DELETE grant.',
      'The already approved private connection is ready; this command does not create a tunnel or cloud resources.',
    ],
  };
}

/** Returns a SHA-256 fingerprint for the serialized plan so callers can detect plan changes. */
export function p1PostgresPlanHash(plan = buildP1PostgresPlan()) {
  return createHash('sha256').update(JSON.stringify(plan)).digest('hex');
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  if (process.argv.length !== 3 || process.argv[2] !== '--json')
    throw new Error('The P1 PostgreSQL plan requires --json and never connects to a database.');
  // The P1 initializer runs this CLI; the installer selects a registered target through this variable.
  process.stdout.write(JSON.stringify(buildP1PostgresPlan(process.env.AGENTWEAVER_INSTALL_TARGET || 'agentweaver')));
}
