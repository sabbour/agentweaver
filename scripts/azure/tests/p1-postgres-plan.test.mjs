import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync } from 'node:fs';
import test from 'node:test';
import { buildP1PostgresPlan, p1PostgresPlanHash } from '../lib/p1-postgres-plan.mjs';

test('Image compatibility preserves reserved gaps while accepting reviewed migrations', () => {
  const compatibility = JSON.parse(readFileSync(new URL(
    '../../../services/orchestrator/Agentweaver.Orchestrator/schema-compatibility.json', import.meta.url)));
  const plan = buildP1PostgresPlan();
  const core = plan.coreVersions;
  // The runner can read this source-owned contract before choosing deployment and migration order.
  assert.deepEqual(compatibility.applyByDefault, core);
  assert.deepEqual(compatibility.currentImage.requiredCoreVersions,
    core.filter(version => ![32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54].includes(version)));
  assert.deepEqual(compatibility.currentImage.optionalCoreVersions, [32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54]);
  assert.equal(compatibility.runtimeRunStartIntentsVersion, 42);
  assert.equal(compatibility.terminalCleanupRecoveryGuardVersion, 47);
  assert.equal(compatibility.currentImage.repositoryIdentityWriteVersion, 33);
  assert.equal(compatibility.currentImage.beforeRepositoryIdentityUpdateError, 'database_update_pending');
  assert.equal(compatibility.rootModelTurnAdmissionsVersion, 36);
  assert.equal(compatibility.rootModelTurnAdmissionsPrerequisiteVersion, 21);
  assert.equal(compatibility.childSpawnAuthorizationVersion, 37);
  assert.equal(compatibility.childSpawnAuthorizationPrerequisiteVersion, 21);
  assert.equal(compatibility.sourceControlPullRequestOperationsVersion, 38);
  assert.equal(compatibility.sourceControlPullRequestOperationsPrerequisiteVersion, 12);
  assert.deepEqual(compatibility.rolloutOrder,
    ['deployCurrentImages', 'drainOlderOrchestratorReplicas', 'applyCore032And033And035And036And037And038And039And040And041And042And043And044And045And046And047And048And049And050And051And052And053And054']);
  assert.deepEqual(compatibility.separateApprovalRequired, []);
  assert.equal(compatibility.preRepositoryIdentityImage.acceptsCore033, false);
  assert.equal(core.includes(32), true);
  assert.equal(core.includes(34), false);
  assert.equal(core.includes(35), true);
  assert.equal(core.includes(36), true);
  assert.equal(core.includes(37), true);
  assert.equal(core.includes(38), true);
  assert.equal(core.includes(40), true);
  assert.equal(core.includes(41), true);
});

test('P1 plan binds five service roles to the provisioned principal IDs', () => {
  const plan = buildP1PostgresPlan();
  assert.equal(plan.target.database, 'agentweaver');
  assert.equal(plan.target.operatorName, 'asabbour@microsoft.com');
  assert.equal(plan.target.connectionHost, '127.0.0.1');
  assert.equal(plan.target.connectionPort, 15432);
  assert.equal(plan.target.sslMode, 'VerifyFull');
  assert.equal(plan.services.length, 5);
  assert.equal(new Set(plan.services.map(item => item.principalObjectId)).size, 5);
  assert.deepEqual(plan.services.map(item => [item.service, item.principalObjectId]), [
    ['projects-config', 'df4f3934-9585-47c7-b923-d9abca981dfe'],
    ['environment', '3f94ddf2-a376-4d8e-8e8f-ad24e96f7417'],
    ['knowledge', '9bc761f0-f192-41c6-a2d7-bbee1b83a1f2'],
    ['events-and-sessions', '7045d349-8e2d-40d1-a492-039540465780'],
    ['orchestrator', 'bb6f5b78-1f0e-4e56-a93c-31d96d9e1aa7'],
  ]);
  assert.equal(new Set(plan.services.map(item => item.role)).size, 5);
  assert.deepEqual(plan.services.map(item => item.schema),
    ['projects_config', 'environment', 'knowledge', 'events_sessions', 'orchestrator']);
  assert.deepEqual(plan.services.map(item => [item.ownerOnlyTables, item.ownerOnlySequences]), [
    [['project_setup_operations', 'model_provider_operation_ids'], ['platform_runtime_revisions_revision_seq']],
    [[], []],
    [[], []],
    [[], []],
    [[], []],
  ]);
  assert.ok(plan.services.every(item => !item.role.includes('migration')));
  assert.ok(plan.executionRequirements.some(item =>
    item.includes('current target identity deployment')));
  assert.ok(!JSON.stringify(plan).includes('password'));
});

test('Only exact table DML is planned; history and memberships stay SELECT-only', () => {
  const projectsConfig = buildP1PostgresPlan().services.find(item => item.schema === 'projects_config');
  assert.deepEqual(
    projectsConfig.tables.find(item => item.table === 'model_providers').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(
    projectsConfig.tables.find(item => item.table === 'model_providers').mutationDenialGuards[1],
    {
      trigger: 'model_providers_id_immutable',
      function: 'reject_immutable_record_mutation()', triggerType: 19,
      message: 'records in %.% are immutable', sqlState: '55000',
      column: 'provider_id', condition: '((old.provider_id)::text IS DISTINCT FROM (new.provider_id)::text)',
    });
  const nativeHead = projectsConfig.tables.find(item => item.table === 'native_acs_policy_heads');
  assert.deepEqual(nativeHead.privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(nativeHead.updateColumns, ['current_revision', 'updated_at']);
  for (const name of [
    'native_acs_policy_preparations',
    'native_acs_policy_revisions',
    'native_acs_policy_artifact_files',
    'native_acs_policy_idempotency',
    'native_acs_policy_change_audit',
    'native_acs_policy_outbox',
  ]) {
    const table = projectsConfig.tables.find(item => item.table === name);
    assert.deepEqual(table.privileges, ['SELECT', 'INSERT']);
    assert.equal(table.mutationDenialRequired, true);
    assert.deepEqual(table.mutationDenialGuards.map(guard =>
      [guard.trigger, guard.function, guard.triggerType]), [
      [`${name}_immutable`, 'reject_immutable_record_mutation()', 27],
      [`${name}_no_truncate`, 'reject_immutable_record_mutation()', 34],
      ...(name === 'native_acs_policy_artifact_files'
        ? [['native_acs_policy_artifact_files_insert_with_revision',
          'require_native_acs_policy_file_insert_in_revision_transaction()', 7]]
        : []),
    ]);
    if (name === 'native_acs_policy_artifact_files')
      assert.match(table.mutationDenialGuards[2].functionSource, /revision\.write_transaction_id = NEW\.write_transaction_id/);
  }
  const providerRevisions = projectsConfig.tables.find(item => item.table === 'model_provider_revisions');
  assert.deepEqual(providerRevisions.privileges, ['SELECT', 'INSERT']);
  assert.equal(providerRevisions.mutationDenialRequired, true);
  assert.ok(!('lockColumn' in providerRevisions));
  assert.deepEqual(providerRevisions.mutationDenialGuards.map(guard =>
    [guard.trigger, guard.function, guard.triggerType]), [
    ['model_provider_revisions_immutable', 'reject_immutable_record_mutation()', 27],
    ['model_provider_revisions_no_truncate', 'reject_immutable_record_mutation()', 34],
    ['model_provider_revisions_write_marker', 'mark_model_provider_write()', 7],
    ['model_provider_revisions_write_pair', 'check_model_provider_pair()', 5],
    ['model_provider_revisions_operation_id_reservation', 'reserve_model_provider_operation_id()', 7],
  ]);
  assert.deepEqual(
    projectsConfig.tables.find(item => item.table === 'hosted_model_reasoning_catalog').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  for (const service of buildP1PostgresPlan().services) {
    assert.equal(new Set(service.tables.map(item => item.table)).size, service.tables.length);
    for (const table of service.tables) {
      assert.match(table.table, /^[a-z_][a-z0-9_]*$/);
      assert.ok(table.privileges.every(item => ['SELECT', 'INSERT', 'UPDATE', 'DELETE'].includes(item)));
      if (table.table.endsWith('schema_migrations') || table.table === '__ef_migrations_history' ||
          table.table === 'tenant_memberships')
        assert.deepEqual(table.privileges, ['SELECT']);
    }
  }
});

test('Projects column updates use exact grants', () => {
  const projectsConfig = buildP1PostgresPlan().services.find(item => item.schema === 'projects_config');
  const table = name => projectsConfig.tables.find(item => item.table === name);
  // Role assignment and decision-head writes use column-scoped UPDATE, never table-level UPDATE.
  assert.deepEqual(table('project_role_assignments').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(table('project_role_assignments').updateColumns,
    ['state', 'revision', 'revoked_by', 'revoked_at']);
  assert.ok(!('lockColumn' in table('project_role_assignments')));
  assert.deepEqual(table('authority_audit').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(table('project_governance_decision_stream_heads').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(table('project_governance_decision_stream_heads').updateColumns,
    ['sequence', 'fence_generation', 'head_hash', 'updated_at']);
  assert.deepEqual(table('project_governance_decision_stream_heads').mutationDenialGuards.map(guard =>
    [guard.trigger, guard.function, guard.triggerType]), [
    ['project_governance_decision_head_initialize', 'require_governance_decision_head_initialize()', 7],
    ['project_governance_decision_head_advance', 'require_governance_decision_head_advance()', 19],
    ['project_governance_decision_heads_no_delete', 'reject_governance_decision_head_removal()', 11],
    ['project_governance_decision_heads_no_truncate', 'reject_governance_decision_head_removal()', 34],
  ]);
  assert.deepEqual(table('project_governance_decisions').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(table('project_governance_decision_outbox').privileges, ['SELECT', 'INSERT']);
  for (const [name, trigger] of [
    ['project_governance_decisions', 'project_governance_decisions_stamp_transaction'],
    ['project_governance_decision_outbox', 'project_governance_decision_outbox_stamp_transaction'],
  ]) {
    const tablePlan = table(name);
    assert.deepEqual(tablePlan.mutationDenialGuards.map(guard =>
      [guard.trigger, guard.function, guard.triggerType]), [
      [`${name}_immutable`, 'reject_immutable_record_mutation()', 27],
      [`${name}_no_truncate`, 'reject_immutable_record_mutation()', 34],
      [trigger, 'stamp_governance_decision_transaction_id()', 7],
    ]);
    assert.equal(tablePlan.mutationDenialGuards[2].functionSource,
      'BEGIN NEW.write_transaction_id := pg_catalog.pg_current_xact_id()::text; RETURN NEW; END');
  }
  const envService = buildP1PostgresPlan().services.find(item => item.schema === 'environment');
  const coordTable = envService.tables.find(item => item.table === 'platform_policy_coordination');
  assert.deepEqual(coordTable.privileges, ['SELECT']);
  assert.deepEqual(coordTable.updateColumns, ['epoch_high_water_mark', 'coordination_generation', 'updated_at']);
  const withUpdateColumns = buildP1PostgresPlan().services.flatMap(service =>
    service.tables.filter(item => 'updateColumns' in item).map(item => `${service.schema}.${item.table}`));
  assert.deepEqual(withUpdateColumns, [
    'projects_config.project_role_assignments',
    'projects_config.model_provider_credential_preflights',
    'projects_config.model_provider_host_requests',
    'projects_config.native_acs_policy_heads',
    'projects_config.native_acs_project_policy_baselines',
    'projects_config.project_governance_decision_stream_heads',
    'environment.platform_policy_coordination',
  ]);
});

test('DELETE grants cover source-owned rollback, cursor expiry, backlog deletion, edge, and Priority link paths', () => {
  const deletes = buildP1PostgresPlan().services.flatMap(service =>
    service.tables.filter(table => table.privileges.includes('DELETE'))
      .map(table => `${service.schema}.${table.table}`)).sort();
  assert.deepEqual(deletes, [
    'environment.platform_policy_active_claims',
    'events_sessions.addressed_message_threads',
    'orchestrator.backlog_dependencies',
    'orchestrator.backlog_tasks',
    'orchestrator.chief_of_staff_priority_links',
    'orchestrator.runtime_observation_v2_cursors',
  ]);
});

test('Row locks use one column and append-only ledgers grant no UPDATE', () => {
  const plan = buildP1PostgresPlan();
  const locks = plan.services.flatMap(service =>
    service.tables.filter(table => table.lockColumn).map(table => ({ service, table })));
  assert.equal(locks.length, 14);
  for (const { service, table } of locks) {
    assert.deepEqual(table.privileges, ['SELECT', 'INSERT']);
    assert.equal(table.mutationDenialRequired, true);
    assert.match(table.lockColumn, /^[a-z][a-z0-9_]*$/);
    assert.deepEqual(Object.keys(table.mutationDenialGuard).sort(),
      ['function', 'message', 'sqlState', 'trigger', 'triggerType']);
    assert.match(table.mutationDenialGuard.trigger, /^[a-z][a-z0-9_]*$/);
    assert.match(table.mutationDenialGuard.function, /^[a-z][a-z0-9_]*\(\)$/);
    assert.ok([19, 27].includes(table.mutationDenialGuard.triggerType));
    assert.ok(service.functions.some(item =>
      item.signature === table.mutationDenialGuard.function && !item.execute));
  }
  assert.deepEqual(locks.map(({ service, table }) =>
    `${service.schema}.${table.table}:${table.mutationDenialGuard.trigger}:` +
    `${table.mutationDenialGuard.function}:${table.mutationDenialGuard.triggerType}`).sort(), [
    'events_sessions.messaging_provider_bindings:messaging_provider_bindings_no_update:reject_row_lock_record_update():19',
    'events_sessions.session_fork_lineage:session_fork_lineage_no_update:reject_row_lock_record_update():19',
    'events_sessions.session_provider_bindings:session_provider_bindings_no_update:reject_row_lock_record_update():19',
    'events_sessions.sessions:sessions_no_update:reject_row_lock_record_update():19',
    'events_sessions.usage_ledger:usage_ledger_append_only:reject_usage_history_mutation():27',
    'events_sessions.usage_rate_cards:usage_rate_cards_immutable:reject_usage_history_mutation():27',
    'orchestrator.coordinator_decisions:coordinator_decisions_no_update:reject_row_lock_record_update():19',
    'orchestrator.maf_child_spawn_authorization_consumptions:maf_child_spawn_consumptions_no_update:reject_row_lock_record_update():27',
    'orchestrator.maf_child_spawn_authorization_receipts:maf_child_spawn_authorizations_no_update:reject_row_lock_record_update():27',
    'orchestrator.maf_workflow_checkpoints:maf_workflow_checkpoints_no_update:reject_row_lock_record_update():19',
    'orchestrator.maf_root_model_turn_admissions:maf_root_model_turn_admissions_no_update:reject_row_lock_record_update():27',
    'orchestrator.session_consistency_manifests:session_consistency_manifests_immutable:reject_session_consistency_manifest_mutation():27',
    'orchestrator.p1_invocation_bindings:p1_invocation_bindings_immutable:reject_p1_invocation_provenance_mutation():27',
    'orchestrator.p1_run_request_provenance:p1_run_request_provenance_immutable:reject_p1_invocation_provenance_mutation():27',
  ].sort());

  const orchestrator = plan.services.find(service => service.schema === 'orchestrator');
  const ledger = orchestrator.tables.find(table => table.table === 'maf_runtime_evidence_receipts');
  assert.deepEqual(ledger.privileges, ['SELECT', 'INSERT']);
  assert.ok(!('lockColumn' in ledger));
  assert.equal(ledger.mutationDenialRequired, true);
  assert.deepEqual(ledger.mutationDenialGuards.map(guard =>
    [guard.trigger, guard.function, guard.triggerType]), [
    ['maf_runtime_evidence_receipts_immutable', 'reject_maf_runtime_evidence_mutation()', 27],
    ['maf_runtime_evidence_receipts_no_truncate', 'reject_maf_runtime_evidence_mutation()', 34],
  ]);
  for (const guard of ledger.mutationDenialGuards)
    assert.ok(orchestrator.functions.some(item =>
      item.signature === guard.function && !item.execute));

  const environment = plan.services.find(service => service.schema === 'environment');
  for (const table of [
    'sandbox_owner_mappings',
    'sandbox_egress_flows_attributed',
    'sandbox_egress_flows_unattributed',
  ])
    assert.deepEqual(environment.tables.find(item => item.table === table).privileges, ['SELECT', 'INSERT']);
  const reservations = environment.tables.find(table => table.table === 'platform_policy_apply_reservations');
  assert.deepEqual(reservations.privileges, ['SELECT', 'INSERT']);
  assert.equal(reservations.mutationDenialRequired, true);
  assert.deepEqual(reservations.mutationDenialGuards.map(guard =>
    [guard.trigger, guard.function, guard.triggerType]), [
    ['platform_policy_apply_reservations_consistent_identity', 'enforce_platform_policy_apply_reservation_identity()', 7],
    ['platform_policy_apply_reservations_active_hold_fence', 'enforce_platform_policy_reservation_hold_fence()', 7],
    ['platform_policy_apply_reservations_immutable', 'reject_platform_policy_apply_reservation_mutation()', 27],
    ['platform_policy_apply_reservations_no_truncate', 'reject_platform_policy_apply_reservation_mutation()', 34],
  ]);
  for (const guard of reservations.mutationDenialGuards)
    assert.ok(environment.functions.some(item =>
      item.signature === guard.function && !item.execute));
  for (const name of ['platform_policy_proof_holds', 'platform_policy_proof_receipts']) {
    const proofTable = environment.tables.find(table => table.table === name);
    assert.deepEqual(proofTable.privileges, ['SELECT', 'INSERT']);
    assert.equal(proofTable.mutationDenialRequired, true);
    assert.deepEqual(proofTable.mutationDenialGuards.map(guard =>
      [guard.trigger, guard.function, guard.triggerType]), [
      ...(name === 'platform_policy_proof_receipts'
        ? [['platform_policy_proof_receipts_hold_identity', 'enforce_platform_policy_proof_receipt_hold()', 7]]
        : [['platform_policy_proof_holds_reservation_fence', 'enforce_platform_policy_hold_reservation_fence()', 7]]),
      [`${name}_immutable`, 'reject_platform_policy_proof_mutation()', 27],
      [`${name}_no_truncate`, 'reject_platform_policy_proof_mutation()', 34],
    ]);
  }

  for (const name of ['p1_run_request_provenance', 'p1_invocation_bindings']) {
    const table = orchestrator.tables.find(item => item.table === name);
    assert.deepEqual(table.privileges, ['SELECT', 'INSERT']);
    assert.equal(table.mutationDenialRequired, true);
    assert.equal(table.lockColumn, name === 'p1_run_request_provenance'
      ? 'provenance_id'
      : 'core_invocation_id');
    assert.equal(table.mutationDenialGuard.trigger, `${name}_immutable`);
    assert.equal(table.mutationDenialGuard.function, 'reject_p1_invocation_provenance_mutation()');
    assert.equal(table.mutationDenialGuard.triggerType, 27);
    assert.deepEqual(table.mutationDenialGuards.map(guard =>
      [guard.trigger, guard.function, guard.triggerType]), [
      [`${name}_no_truncate`, 'reject_p1_invocation_provenance_mutation()', 34],
    ]);
  }
});

test('Only reviewed owner functions receive direct runtime EXECUTE', () => {
  const functions = buildP1PostgresPlan().services.flatMap(service =>
    service.functions.filter(item => item.execute).map(item => `${service.schema}.${item.signature}`));
  assert.deepEqual(functions, [
    'projects_config.register_verified_skill_release(uuid, text, text, text, text, text, text, text, timestamp with time zone)',
    'projects_config.lock_casting_authority(uuid, text, text, text, bigint, text, boolean)',
    'projects_config.lock_native_acs_policy_authority(uuid, text, text, text, bigint, text, text, uuid[], text[], text[], text[], bigint[])',
    'projects_config.commit_guarded_platform_policy(uuid, text, text, text, bigint, uuid[], text[], text[], text[], bigint[], uuid, bigint, text, bigint, text, bytea, text[], bytea[], text, text, text, uuid, text, bigint, text, integer, uuid, uuid, timestamp with time zone)',
    'projects_config.lock_credential_publication_authority(uuid, text, text, text, bigint, uuid, bigint, text, text)',
    'projects_config.issue_p1_project(uuid, text, text, text, uuid, bigint, uuid, bigint)',
    'projects_config.read_p1_project(uuid, text, text, text, uuid, bigint, uuid, bigint)',
  ]);
});

// The Core catalog includes feature migrations and preserves the reserved 034 gap.
test('Core plan includes migration 054 and exact owner grants', () => {
  const plan = buildP1PostgresPlan();
  assert.deepEqual(plan.coreVersions,
    [...Array.from({ length: 16 }, (_, index) => index + 1), 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54]);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'runtime_run_start_intents'),
  { table: 'runtime_run_start_intents', privileges: ['SELECT', 'INSERT', 'UPDATE'] });
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'runtime_replacement_operations'),
  { table: 'runtime_replacement_operations', privileges: ['SELECT', 'INSERT', 'UPDATE'] });
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'backlog_tasks').privileges, ['SELECT', 'INSERT', 'UPDATE', 'DELETE']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'source_control_pull_requests').privileges, ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'source_control_pull_request_operations').privileges, ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'user_notification_dismissals').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'guardrails_evaluations').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'runtime_observation_v2_cursors').privileges,
  ['SELECT', 'INSERT', 'DELETE']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'maf_root_model_turn_admissions').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'maf_runtime_evidence_receipts').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
    .find(table => table.table === 'workflow_generation_jobs').privileges, ['SELECT', 'INSERT', 'UPDATE']);
  for (const signature of ['guard_workflow_generation_job_insert()', 'close_workflow_generation_jobs_on_cancel()'])
    assert.ok(plan.services.find(service => service.schema === 'orchestrator').functions
      .some(item => item.signature === signature && !item.execute));
  for (const table of ['p1_run_request_provenance', 'p1_invocation_bindings'])
    assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
      .find(item => item.table === table).privileges, ['SELECT', 'INSERT']);
  for (const name of ['maf_child_spawn_authorization_receipts', 'maf_child_spawn_authorization_consumptions'])
    assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
      .find(table => table.table === name).privileges, ['SELECT', 'INSERT']);
  for (const name of ['backlog_plan_promotions', 'backlog_task_origins', 'user_notification_promotion_dismissals'])
    assert.deepEqual(plan.services.find(service => service.schema === 'orchestrator').tables
      .find(table => table.table === name).privileges, ['SELECT', 'INSERT']);
  assert.equal(plan.executionRequirements.length, 6);
  assert.ok(plan.executionRequirements.some(item => item.includes('separate approval')));
  const replacementGrant = plan.executionRequirements.find(item =>
    item.includes('SELECT,INSERT on environment.runtime_bootstrap_profile_replacements'));
  assert.match(replacementGrant, /exactly SELECT,INSERT/);
  assert.match(replacementGrant, /no UPDATE, DELETE, or default privileges/);
  assert.deepEqual(plan.services.find(item => item.schema === 'environment').tables
    .find(item => item.table === 'runtime_bootstrap_profile_replacements').privileges,
  ['SELECT', 'INSERT']);
  assert.ok(plan.executionRequirements.some(item => item.includes('restricted-role PostgreSQL tests prove')));
});

test('A separate target changes only its server, cluster, and principal IDs', () => {
  const base = buildP1PostgresPlan();
  const plan = buildP1PostgresPlan('awwus2np01');
  assert.deepEqual(plan.services.map(item => item.role), base.services.map(item => item.role));
  assert.deepEqual(plan.services.map(item => item.principalObjectId), [
    '2bd657f7-a859-4bf1-815c-09f4e0d32db9',
    '78856a22-8d8a-4cca-bcd3-ef2031fb4a48',
    'b8a20ba6-e488-4640-b9a1-3d5d4d9c6678',
    '7004c77e-5fa0-454c-a217-9d6f0fde2ce3',
    '98a5cdfb-0b79-4fb3-b21c-4df561d43282',
  ]);
  assert.deepEqual(plan.target, {
    ...base.target,
    resourceGroup: 'awwus2np01',
    clusterName: 'awwus2np01-aks',
    postgresHost: 'awwus2np01-pg.postgres.database.azure.com',
  });
  const strip = value => ({ ...value, target: undefined,
    services: value.services.map(item => ({ ...item, principalObjectId: undefined })) });
  assert.deepEqual(strip(plan), strip(base));
  assert.notEqual(p1PostgresPlanHash(plan), p1PostgresPlanHash(base));
  assert.throws(() => buildP1PostgresPlan('unknown'), /No P1 PostgreSQL plan/);
});

test('Plans and hashes are deterministic and independent copies', () => {
  const original = buildP1PostgresPlan();
  const hash = p1PostgresPlanHash(original);
  const committed = JSON.parse(readFileSync(new URL('../lib/p1-postgres-plan.json', import.meta.url), 'utf8'));
  assert.deepEqual(committed, original, 'the embedded plan must match its source builder');
  assert.equal(p1PostgresPlanHash(committed), hash);
  const other = buildP1PostgresPlan();
  other.services[0].tables[0].privileges.push('INSERT');
  other.target.database = 'foreign';
  assert.equal(p1PostgresPlanHash(), hash);
  assert.notEqual(p1PostgresPlanHash(other), hash);
  assert.match(hash, /^[0-9a-f]{64}$/);
});

test('Initializer validates planned and installed mutation guards before it commits grants', () => {
  // Read source only: these assertions must not mint credentials or initialize a database.
  const source = readFileSync(new URL('../../../tools/P1PostgresInitializer/Program.cs', import.meta.url), 'utf8')
    .replace(/\r\n/g, '\n');
  const planGuard = source.indexOf('InitializerChecks.AssertMutationDenialPlan(plan.Services)');
  assert.ok(planGuard > 0 && planGuard < source.indexOf('new AzureCliCredential('));
  const columnPlanGuard = source.indexOf('InitializerChecks.AssertColumnUpdatePlan(plan.Services)');
  assert.ok(columnPlanGuard > 0 && columnPlanGuard < source.indexOf('new AzureCliCredential('));
  assert.ok(source.includes('InitializerChecks.AssertMutationDenialGuards(service, mutationGuards, ownerOid, runtimeOid)'));
  // Lock columns and planned update columns share one exact-column readback query.
  assert.ok(source.includes('InitializerChecks.ExactUpdateColumnsQuery'));
  const checks = readFileSync(new URL('../../../tools/P1PostgresInitializer/InitializerChecks.cs', import.meta.url), 'utf8');
  assert.ok(checks.includes("has_column_privilege(@role, @table, c, 'UPDATE')"));
  assert.ok(checks.includes('a.attname::text <> ALL(@columns::text[])'));
  assert.doesNotMatch(source, /plan\.Services\.Any\(service => service\.Tables\.Any\(table => table\.MutationDenialRequired\)\)/);
  assert.doesNotMatch(source, /One-column row-lock grants still require reviewed mutation-denial source/);
  // The plan catalog is compared with the compiled migrators, not regex-pinned source text.
  assert.doesNotMatch(source, /Enumerable\\\\\.Range\\\\\(1/);
  assert.ok(source.includes('InitializerChecks.AssertMigrationCatalog(plan.CoreVersions, CoordinationOwnerMigrator.SupportedVersions,'));
});

test('Initializer protected-table count matches the plan', () => {
  // Keep all three reviewed counts in sync with the plan; preflight rejects a mismatch before database access.
  const plan = buildP1PostgresPlan();
  const protectedTables = plan.services.flatMap(service =>
    service.tables.filter(table => table.mutationDenialRequired));
  const lockTables = plan.services.flatMap(service => service.tables.filter(table => table.lockColumn));
  const appendOnlyLedgers = protectedTables.filter(table =>
    table.mutationDenialGuards?.some(guard => guard.triggerType === 34)).length;
  const checks = readFileSync(new URL('../../../tools/P1PostgresInitializer/InitializerChecks.cs', import.meta.url), 'utf8');
  assert.ok(checks.includes(`protectedTables.Length != ${protectedTables.length} ||`));
  assert.ok(checks.includes(`lockTables.Length != ${lockTables.length} ||`));
  assert.ok(checks.includes(`appendOnlyLedgers != ${appendOnlyLedgers}`));

  const projectsService = plan.services.find(service => service.schema === 'projects_config');
  const pairGuard = projectsService.tables
    .find(table => table.table === 'model_providers')
    .mutationDenialGuards.find(guard => guard.function === 'check_model_provider_pair()');
  const normalizeGuardSource = source => {
    let result = '';
    let quote = '\0';
    let whitespace = false;
    for (let i = 0; i < source.length; i++) {
      const c = source[i];
      if (quote !== '\0') {
        if (c === '\\') return source;
        result += c;
        if (c === quote) {
          if (i + 1 < source.length && source[i + 1] === quote) result += source[++i];
          else quote = '\0';
        }
      } else if (/\s/.test(c)) {
        whitespace = result.length > 0;
      } else {
        if (c === '$') return source;
        if (whitespace) result += ' ';
        whitespace = false;
        result += c;
        if (c === '\'' || c === '"') quote = c;
      }
    }
    return result.replace(/;+$/, '');
  };
  const pairHash = createHash('sha256').update(normalizeGuardSource(pairGuard.functionSource), 'utf8').digest('hex');
  const grantPlan = readFileSync(
    new URL('../../../services/projects-config/Agentweaver.Projects.Config/ProjectsConfigRuntimeGrantPlan.cs', import.meta.url),
    'utf8');
  assert.ok(checks.includes(pairHash), 'InitializerChecks.cs must match the planned check_model_provider_pair() hash');
  assert.ok(grantPlan.includes(pairHash), 'ProjectsConfigRuntimeGrantPlan.cs must match the planned check_model_provider_pair() hash');
});

test('Current source catalog preserves exact Core and Events versions and embedded resources', () => {
  const plan = buildP1PostgresPlan();
  const owners = [
    ['orchestrator/Agentweaver.Orchestrator', 'CoordinationOwnerMigrator.cs', plan.coreVersions],
    ['events-and-sessions/Agentweaver.EventsAndSessions', 'EventsAndSessionsMigrator.cs',
      plan.eventsVersions],
  ];
  for (const [owner, migrator, versions] of owners) {
    const directory = new URL(`../../../services/${owner}/`, import.meta.url);
    const source = readFileSync(new URL(migrator, directory), 'utf8').replace(/\r\n/g, '\n');
    const project = readFileSync(new URL(`${owner.split('/')[1]}.csproj`, directory), 'utf8');
    const embedded = [...project.matchAll(/<EmbeddedResource Include="Migrations\\([^"]+)"\s*\/>/g)]
      .map(match => match[1]);
    const mappings = owner.startsWith('orchestrator/')
      ? [...source.matchAll(/^\s*(\d+) => "([a-z_0-9]+)",$/gm)]
        .map(match => [Number(match[1]), Number(match[1]) === 10
          ? `${match[2]}.sql` : `${match[1].padStart(3, '0')}_${match[2]}.sql`])
      : [...source.matchAll(/^\s*(\d+) => "Agentweaver\.EventsAndSessions\.Migrations\.([^"]+)",$/gm)]
        .map(match => [Number(match[1]), match[2]]);
    assert.deepEqual(mappings.map(([version]) => version), versions);
    assert.deepEqual(embedded, mappings.map(([, filename]) => filename));
    for (const [, filename] of mappings)
      assert.ok(readFileSync(new URL(`Migrations/${filename}`, directory)).length > 0);
    if (owner.startsWith('orchestrator/')) {
      assert.ok(source.includes('Enumerable.Range(1, 16).Concat([18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54])'));
      assert.ok(source.includes('(applied.Contains(21) && !applied.Contains(20))'));
      assert.ok(source.includes('(applied.Contains(22) && !applied.Contains(21))'));
      assert.ok(source.includes('(applied.Contains(23) && !applied.Contains(22))'));
      assert.ok(source.includes('(applied.Contains(24) && !applied.Contains(23))'));
      assert.ok(source.includes('(applied.Contains(29) && !applied.Contains(28))'));
      assert.ok(!source.includes('if (!applied.Contains(21))'));
      const allowed = source.match(/WHERE version NOT IN \(([\d, ]+)\)/);
      assert.deepEqual(allowed[1].split(',').map(Number), versions);
      assert.ok(source.includes("tgtype = 27 AND tgenabled = 'O' AND NOT tgisinternal"));
      assert.equal((source.match(/tgtype = 19/g) ?? []).length, 3);
      assert.ok(source.includes('(applied.Contains(47) && !applied.Contains(46))'));
      assert.ok(source.includes('(applied.Contains(30) && !applied.Contains(26))'));
      assert.ok(source.includes('(applied.Contains(31) && (!applied.Contains(30) || !applied.Contains(25)))'));
      assert.ok(source.includes('(applied.Contains(33) && !applied.Contains(24))'));
      assert.ok(source.includes('(applied.Contains(36) && !applied.Contains(21))'));
      assert.ok(source.includes('(applied.Contains(37) && !applied.Contains(21))'));
      assert.ok(plan.coreVersions.includes(32));
    } else {
      assert.deepEqual(plan.eventsVersions, Array.from({ length: 13 }, (_, index) => index + 1));
      assert.ok(source.includes('private const int CurrentSchemaVersion = 13;'));
      assert.ok(source.includes('(applied.Contains(8) && !applied.Contains(7))'));
      assert.ok(source.includes('(applied.Contains(10) && !applied.Contains(9))'));
      assert.ok(source.includes('(applied.Contains(11) && !applied.Contains(10))'));
      assert.ok(source.includes('(applied.Contains(12) && !applied.Contains(11))'));
      assert.ok(source.includes('(applied.Contains(13) && !applied.Contains(12))'));
      assert.ok(source.includes('10 => "Agentweaver.EventsAndSessions.Migrations.010_session_object_inventory.sql"'));
      assert.ok(source.includes('11 => "Agentweaver.EventsAndSessions.Migrations.011_messaging_binding_row_lock.sql"'));
      assert.ok(source.includes('12 => "Agentweaver.EventsAndSessions.Migrations.012_provider_model_cost_bindings.sql"'));
      assert.ok(source.includes('13 => "Agentweaver.EventsAndSessions.Migrations.013_retail_rate_card_digest.sql"'));
      assert.ok(source.includes('3 when legacyProjectFactsV2 => "Agentweaver.EventsAndSessions.Migrations.002_addressed_messages.sql"'));
      assert.equal((source.match(/tgtype = 19/g) ?? []).length, 4);
    }
  }
});

test('Environment EF migrations map to the reviewed ordered schema versions', () => {
  const plan = buildP1PostgresPlan();
  const source = readFileSync(
    new URL('../../../services/environment/Agentweaver.Environment/EnvironmentMigrator.cs', import.meta.url),
    'utf8').replace(/\r\n/g, '\n');
  const catalog = [...source.matchAll(/^\s*"(\d{14}_[A-Za-z0-9_]+)",$/gm)].map(match => match[1]);
  const migrationsDirectory = new URL(
    '../../../services/environment/Agentweaver.Environment/Migrations/', import.meta.url);
  const migrationIds = readdirSync(migrationsDirectory)
    .filter(name => name.endsWith('.cs') && name !== 'EnvironmentDbContextModelSnapshot.cs')
    .flatMap(name => [...readFileSync(new URL(name, migrationsDirectory), 'utf8')
      .matchAll(/\[Migration\("([^"]+)"\)\]/g)].map(match => match[1]))
    .sort();

  assert.deepEqual(catalog, migrationIds);
  assert.deepEqual(plan.environmentVersions, Array.from({ length: catalog.length }, (_, index) => index + 1));
  assert.match(source, /private const int CurrentSchemaVersion = 21;/);
  assert.match(source, /context\.Database\.GetMigrations\(\)/);
});

test('Initializer binds exact plan versions to compiled migrator catalogs and approved maxima', () => {
  const source = readFileSync(new URL('../../../tools/P1PostgresInitializer/Program.cs', import.meta.url), 'utf8');
  assert.ok(!source.includes('private const int CurrentSchemaVersion = 9;'));
  assert.ok(source.includes('InitializerChecks.AssertMigrationCatalog(plan.EventsVersions, EventsAndSessionsMigrator.SupportedVersions,'));
  assert.ok(source.includes('plan.EnvironmentVersions'));
  assert.ok(source.includes('maxEventsVersion, "Events")'));
  assert.ok(source.includes('maxCoreVersion, "Core/Orchestrator")'));
});

test('Catalog inventory includes exact source functions, tables, and lock grants without setup-table grants', () => {
  // Check exact grants as well as counts; a new table must not gain broader default privileges.
  const plan = buildP1PostgresPlan();
  assert.equal(plan.services.flatMap(service => service.tables).length, 166);
  const projectsConfig = plan.services.find(service => service.schema === 'projects_config');
  const projectPolicyBaselines = projectsConfig.tables.find(table =>
    table.table === 'native_acs_project_policy_baselines');
  assert.deepEqual(projectPolicyBaselines.privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(projectPolicyBaselines.updateColumns, [
    'state',
    'revoked_by_issuer',
    'revoked_by_actor_id',
    'revoked_reason',
    'revoked_correlation_id',
    'revoked_at',
    'consumed_revision',
    'consumed_at',
  ]);
  assert.deepEqual(projectsConfig.tables.find(table => table.table === 'installation_identity').privileges, ['SELECT']);
  const reservation = projectsConfig.tables.find(table => table.table === 'model_provider_reference_reservations');
  assert.match(reservation.mutationDenialGuards.find(guard =>
    guard.trigger === 'model_provider_reference_installation_guard').functionSource,
  /pg_advisory_xact_lock[\s\S]*installation_identity[\s\S]*NEW\.installation_id <> current_installation/);
  assert.deepEqual(projectsConfig.tables.find(table => table.table === 'casting_generation_requests').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(projectsConfig.tables.find(table => table.table === 'hosted_model_reasoning_catalog').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  const skillTrustEvidence = projectsConfig.tables.find(table => table.table === 'project_skill_trust_evidence');
  assert.deepEqual(skillTrustEvidence.privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(skillTrustEvidence.mutationDenialGuards.map(guard => guard.trigger), [
    'project_skill_trust_evidence_immutable',
    'project_skill_trust_evidence_no_truncate',
  ]);
  assert.deepEqual(projectsConfig.tables.find(table =>
    table.table === 'project_skill_admissions').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(projectsConfig.tables.find(table =>
    table.table === 'project_skill_builtin_releases').privileges, ['SELECT']);
  assert.deepEqual(projectsConfig.tables.find(table =>
    table.table === 'project_skill_admission_fence').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  const orchestrator = plan.services.find(service => service.schema === 'orchestrator');
  assert.deepEqual(orchestrator.tables.find(table => table.table === 'project_run_requests').privileges,
    ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(orchestrator.tables.find(table => table.table === 'project_run_cancellations').privileges,
    ['SELECT', 'INSERT']);
  for (const [table, privileges] of [
    ['chief_of_staff_conversations', ['SELECT', 'INSERT']],
    ['chief_of_staff_priority_lists', ['SELECT', 'INSERT', 'UPDATE']],
    ['chief_of_staff_priorities', ['SELECT', 'INSERT', 'UPDATE']],
    ['chief_of_staff_priority_links', ['SELECT', 'INSERT', 'DELETE']],
  ])
    assert.deepEqual(orchestrator.tables.find(item => item.table === table).privileges, privileges);
  assert.deepEqual(plan.services.map(service => service.functions.length), [32, 11, 4, 4, 26]);
  assert.equal(plan.services.flatMap(service => service.functions).length, 77);
  assert.deepEqual(
    orchestrator.functions.find(item => item.signature === 'guard_terminal_cleanup_recovery()'),
    { signature: 'guard_terminal_cleanup_recovery()', execute: false });
  assert.deepEqual(plan.services.find(service => service.schema === 'environment').functions, [
    {
      signature: 'enforce_p1_creation_link_immutability()',
      execute: false,
    },
    {
      signature: 'enforce_platform_policy_apply_reservation_identity()',
      execute: false,
    },
    {
      signature: 'enforce_platform_policy_reservation_hold_fence()',
      execute: false,
    },
    {
      signature: 'enforce_platform_policy_hold_reservation_fence()',
      execute: false,
    },
    {
      signature: 'enforce_platform_policy_proof_receipt_hold()',
      execute: false,
    },
    {
      signature: 'reject_platform_policy_apply_reservation_mutation()',
      execute: false,
    },
    {
      signature: 'reject_platform_policy_proof_mutation()',
      execute: false,
    },
    {
      signature: 'reject_provider_host_request_receipt_mutation()',
      execute: false,
    },
    {
      signature: 'guard_platform_policy_freeze_commit_transition()',
      execute: false,
    },
    {
      signature: 'require_current_platform_policy_receipts(uuid, bigint, text, bigint, text)',
      execute: false,
    },
    {
      signature: 'retire_platform_policy_claims_on_commit(uuid, uuid, bigint, bigint, bigint, text, bigint, text, uuid)',
      execute: false,
    },
  ]);
  const projectSetupGuard = plan.services
    .find(service => service.schema === 'projects_config')
    ?.functions.find(item => item.signature === 'reject_project_setup_operation_mutation()');
  assert.deepEqual(projectSetupGuard, {
    signature: 'reject_project_setup_operation_mutation()',
    execute: false,
  });
  assert.ok(plan.services.every(service =>
    service.tables.every(table => table.table !== 'project_setup_operations')));
  const projects = plan.services.find(service => service.schema === 'projects_config');
  assert.deepEqual(projects.ownerOnlyTables, ['project_setup_operations', 'model_provider_operation_ids']);
  assert.deepEqual(projects.ownerOnlySequences, ['platform_runtime_revisions_revision_seq']);
  assert.ok(!projects.tables.some(table => projects.ownerOnlyTables.includes(table.table)));
  assert.deepEqual(plan.services.find(service => service.schema === 'environment').tables
    .find(table => table.table === 'runtime_bootstrap_profile_replacements').privileges, ['SELECT', 'INSERT']);
  assert.deepEqual(plan.services.find(service => service.schema === 'environment').tables
    .find(table => table.table === 'sandbox_provider_attempts').privileges, ['SELECT', 'INSERT', 'UPDATE']);
  assert.deepEqual(plan.services.flatMap(service =>
    service.tables.filter(table => table.lockColumn)
      .map(table => `${service.schema}.${table.table}.${table.lockColumn}`)), [
    'events_sessions.messaging_provider_bindings.run_id',
    'events_sessions.sessions.session_id',
    'events_sessions.session_provider_bindings.run_id',
    'events_sessions.session_fork_lineage.target_session_id',
    'events_sessions.usage_rate_cards.card_id',
    'events_sessions.usage_ledger.event_id',
    'orchestrator.coordinator_decisions.decision_id',
    'orchestrator.maf_workflow_checkpoints.checkpoint_id',
    'orchestrator.session_consistency_manifests.manifest_id',
    'orchestrator.maf_root_model_turn_admissions.request_id',
    'orchestrator.maf_child_spawn_authorization_receipts.spawn_intent_id',
    'orchestrator.maf_child_spawn_authorization_consumptions.spawn_intent_id',
    'orchestrator.p1_run_request_provenance.provenance_id',
    'orchestrator.p1_invocation_bindings.core_invocation_id',
  ]);
  const directories = [
    'projects-config/Agentweaver.Projects.Config',
    'environment/Agentweaver.Environment',
    'knowledge/Agentweaver.Knowledge',
    'events-and-sessions/Agentweaver.EventsAndSessions',
    'orchestrator/Agentweaver.Orchestrator',
  ];
  for (const [index, owner] of directories.entries()) {
    const directory = new URL(`../../../services/${owner}/Migrations/`, import.meta.url);
    const functions = readdirSync(directory)
      .filter(file => file.endsWith('.sql') || file.endsWith('.cs'))
      .flatMap(file => [...readFileSync(new URL(file, directory), 'utf8').matchAll(
        /CREATE(?: OR REPLACE)? FUNCTION (?:"?\{schema\}"?|projects_config|environment)\.([a-z_0-9]+)\(([\s\S]*?)\)/g)]
        .map(match => `${match[1]}(${match[2].trim() ? match[2].split(',')
          .map(parameter => parameter.trim().split(/\s+/).at(-1)
            .replace('timestamptz', 'timestamp with time zone')).join(', ') : ''})`));
    const duplicates = functions.filter((name, position) => functions.indexOf(name) !== position);
    assert.deepEqual(duplicates,
      owner.startsWith('projects-config/')
        ? [
            'check_model_provider_pair()', 'check_model_provider_pair()',
            'check_model_provider_pair()', 'check_model_provider_pair()',
            'require_skill_admission_writer()', 'require_skill_admission_writer()',
            'guard_native_acs_project_policy_baseline_transition()',
            'guard_native_acs_project_policy_baseline_transition()',
            'check_model_provider_pair()',
            'check_model_provider_pair()',
            'require_native_acs_policy_head_advance()',
            'require_native_acs_policy_head_advance()',
          ]
        : owner.startsWith('orchestrator/')
          ? ['close_workflow_generation_jobs_on_cancel()']
          : owner.startsWith('environment/')
            ? [
                'enforce_platform_policy_reservation_hold_fence()',
                'enforce_platform_policy_hold_reservation_fence()',
                'require_current_platform_policy_receipts(uuid, bigint, text, bigint, text)',
                'require_current_platform_policy_receipts(uuid, bigint, text, bigint, text)',
              ]
            : []);
    assert.deepEqual([...new Set(functions)].sort(),
      plan.services[index].functions.map(item => item.signature).sort());
  }
  assert.equal(plan.services.flatMap(service =>
    service.functions.filter(item => item.execute)).length, 7);
});

test('Old and new guards retain distinct SQL states and row and truncate protections', () => {
  for (const [owner, filename, tables] of [
    ['orchestrator/Agentweaver.Orchestrator', '021_row_lock_record_updates.sql',
      ['coordinator_decisions', 'maf_workflow_checkpoints']],
    ['events-and-sessions/Agentweaver.EventsAndSessions', '008_row_lock_record_updates.sql',
      ['sessions', 'session_provider_bindings', 'session_fork_lineage']],
  ]) {
    const sql = readFileSync(new URL(`../../../services/${owner}/Migrations/${filename}`, import.meta.url), 'utf8');
    assert.deepEqual([...sql.matchAll(/BEFORE UPDATE ON \{schema\}\.([a-z_]+)/g)]
      .map(match => match[1]), tables);
    assert.ok(sql.includes("USING ERRCODE = '55000'"));
    assert.ok(sql.includes('REVOKE ALL ON FUNCTION {schema}.reject_row_lock_record_update() FROM PUBLIC'));
    assert.doesNotMatch(sql, /\b(?:DELETE|TRUNCATE|RETURN)\b/);
  }
  const messageBindingSql = readFileSync(new URL(
    '../../../services/events-and-sessions/Agentweaver.EventsAndSessions/Migrations/011_messaging_binding_row_lock.sql',
    import.meta.url), 'utf8');
  assert.match(messageBindingSql,
    /BEFORE UPDATE ON \{schema\}\.messaging_provider_bindings\s+FOR EACH ROW EXECUTE FUNCTION \{schema\}\.reject_row_lock_record_update\(\)/);
  assert.doesNotMatch(messageBindingSql, /\b(?:DELETE|TRUNCATE|RETURN)\b/);
  for (const [owner, filename, functionName, tables] of [
    ['orchestrator/Agentweaver.Orchestrator', '019_session_suspend_resume.sql',
      'reject_session_consistency_manifest_mutation', ['session_consistency_manifests']],
    ['events-and-sessions/Agentweaver.EventsAndSessions', '005_copilot_usage.sql',
      'reject_usage_history_mutation', ['usage_rate_cards', 'usage_ledger']],
  ]) {
    const sql = readFileSync(new URL(`../../../services/${owner}/Migrations/${filename}`, import.meta.url), 'utf8');
    const body = sql.split(`CREATE OR REPLACE FUNCTION {schema}.${functionName}()`)[1].split('$$;')[0];
    assert.ok(body.includes('RAISE EXCEPTION'));
    assert.doesNotMatch(body, /ERRCODE/);
    for (const table of tables) {
      assert.match(sql, new RegExp(`BEFORE UPDATE OR DELETE ON \\{schema\\}\\.${table}\\s+FOR EACH ROW EXECUTE FUNCTION \\{schema\\}\\.${functionName}\\(\\)`));
      assert.match(sql, new RegExp(`BEFORE TRUNCATE ON \\{schema\\}\\.${table}\\s+FOR EACH STATEMENT EXECUTE FUNCTION \\{schema\\}\\.${functionName}\\(\\)`));
    }
  }
});
