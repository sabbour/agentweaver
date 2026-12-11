/**
 * Runs the v1 P1 database maintenance path end to end: preflight, lock, migration identity,
 * ServiceAccount and egress, schema ownership handover, migration Jobs, verification, cleanup,
 * and a receipt. A person runs it with `npm run db:maintenance`; GitHub Actions runs the same
 * command from the v1-db-maintenance workflow. Every step is safe to repeat.
 */
import { createHash, randomUUID } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { run, redact } from './exec.mjs';
import { p1PostgresPlanHash } from './p1-postgres-plan.mjs';
import { bootstrapIdentityPostgres } from './identity-postgres-bootstrap.mjs';
import { parseKustomizeResources } from '../../release/kustomize-runtime.mjs';
import { componentImageRepository } from '../../release/image-names.mjs';
import { IMAGE_REPOSITORIES } from '../../release/image-repositories.mjs';
import { readServiceImageRevision, verifyServiceRegistryImage } from '../../release/registry.mjs';
import { applyTargetValues, targetValuePairs } from '../../release/target-values.mjs';
import { installTarget } from './targets.mjs';

/** Default target for database maintenance; account checks require its subscription and tenant. */
export const DB_MAINTENANCE_TARGET = Object.freeze({
  subscriptionId: '90ab3701-83f0-4ba1-a90a-f2e68683adab',
  tenantId: '72f988bf-86f1-41af-91ab-2d7cd011db47',
  resourceGroup: 'agentweaver',
  clusterName: 'agentweaver-aks',
  namespace: 'agentweaver',
  postgresHost: 'agentweaver-pg.postgres.database.azure.com',
  registry: 'ghcr.io/sabbour',
});

/**
 * Returns the maintenance target for a registered install target. A separate target uses its own
 * cluster and PostgreSQL server; the subscription, tenant, namespace, and registry stay the same.
 */
export function dbMaintenanceTarget(name = 'agentweaver') {
  if (!installTarget(name)) throw new Error(`'${name}' is not a registered install target.`);
  if (name === 'agentweaver') return DB_MAINTENANCE_TARGET;
  return Object.freeze({ ...DB_MAINTENANCE_TARGET, resourceGroup: name, clusterName: `${name}-aks`,
    postgresHost: `${name}-pg.postgres.database.azure.com` });
}
/** The reviewed plan binds Environment, Events, Core, and Projects & Config runtime grants. */
export const REVIEWED_PLAN_SHA256 = 'ac1f6f403db47277c136eb8826b775e87f914ef99adbbce39934df6f3af68194';
export const LOCK_NAME = 'p1-db-maintenance-lock';
export const STATE_NAME = 'p1-db-maintenance-state';
export const MIGRATION_IDENTITY = 'agentweaver-id-p1-postgres-migration';
export const GRANTS_MARKER = 'P1_POSTGRES_RUNTIME_GRANTS_VERIFIED';
export const STARTUP_CUTOVER_MARKER = 'STARTUP_CUTOVER_CHECK_RESULT';
export const STARTUP_CUTOVER_DIAGNOSTIC_MARKER = 'STARTUP_CUTOVER_BLOCKER_DIAGNOSTIC';
export const CONNECTIVITY_MARKER = 'DB_MAINTENANCE_CONNECTIVITY_OK';
// Small Microsoft-published busybox image for the connectivity probe, pinned by digest.
export const PROBE_IMAGE = 'mcr.microsoft.com/azurelinux/busybox:1.36.1-azl3.0.20261015@sha256:7c62d6f72fa83c79971a75c923af642701e46b3405b1a0b2002fd066d63a531b';
const RUN_LABEL = 'agentweaver.io/db-maintenance-run';
const P1_DIRECTORY = join('deploy', 'k8s', 'migrations', 'p1-postgres');
const BROKER_DIRECTORY = join('deploy', 'k8s', 'migrations', 'identity-broker');
const IDENTITY_TEMPLATE = join('infra', 'bicep', 'p1-postgres-migration-identity.bicep');
const PLAN_FILE = join('scripts', 'azure', 'lib', 'p1-postgres-plan.json');
const ENVIRONMENT_READ_ONLY_POLICY_LEDGER_TABLES = [
  'platform_policy_apply_reservations',
  'platform_policy_proof_holds',
  'platform_policy_proof_receipts',
];

function isReadOnlyPolicyLedgerPlan(plan) {
  const env = plan?.services?.find(service => service.service === 'environment');
  if (!env || !Array.isArray(env.tables)) return false;
  return ENVIRONMENT_READ_ONLY_POLICY_LEDGER_TABLES.every(name => {
    const entry = env.tables.find(table => table.table === name);
    return entry && Array.isArray(entry.privileges) &&
      entry.privileges.includes('SELECT') && !entry.privileges.includes('INSERT');
  });
}

async function verifyApprovedP1Image({ image, expectedDigest, readImage, head }) {
  const verified = await readImage(image);
  if (!verified || verified.digest !== expectedDigest)
    throw new Error(`Image ${image} platform digest ${verified?.digest ?? '(missing)'} does not match approved digest ${expectedDigest}.`);
  if (verified.sourceSha !== head)
    throw new Error(`Image ${image} revision ${verified.sourceSha ?? '(missing)'} does not match reviewed checkout ${head}.`);
}
// Each owner's readiness check and the migration table it reads. The runner reads this file at
// the commit an image was built from to learn which schema versions that image accepts. Git
// paths always use forward slashes.
const OWNER_SOURCES = Object.freeze({
  'Agentweaver.Environment': {
    file: 'services/environment/Agentweaver.Environment/EnvironmentMigrator.cs',
  },
  'Agentweaver.Orchestrator': {
    file: 'services/orchestrator/Agentweaver.Orchestrator/CoordinationOwnerMigrator.cs',
    table: 'coordination_schema_migrations',
  },
  'Agentweaver.EventsAndSessions': {
    file: 'services/events-and-sessions/Agentweaver.EventsAndSessions/EventsAndSessionsMigrator.cs',
    table: 'sessions_schema_migrations',
  },
});
// Projects whose locked restore must succeed before anything runs: the shared persistence code
// in the Jobs and the handover, the Broker verifier, and the relay used by the handover.
const LOCKED_PROJECTS = [
  join('packages', 'Agentweaver.Persistence.Postgres', 'Agentweaver.Persistence.Postgres.csproj'),
  join('services', 'identity', 'Agentweaver.Identity.Broker', 'Agentweaver.Identity.Broker.csproj'),
  join('tools', 'IdentityPostgresTcpProxy', 'IdentityPostgresTcpProxy.csproj'),
];
const PERMISSIONS = [
  ['create', 'jobs'], ['get', 'jobs'], ['delete', 'jobs'], ['list', 'jobs'], ['watch', 'jobs'],
  ['get', 'pods'], ['list', 'pods'], ['get', 'pods', 'log'],
  ['create', 'leases.coordination.k8s.io'], ['get', 'leases.coordination.k8s.io'],
  ['delete', 'leases.coordination.k8s.io'],
  ['get', 'configmaps'], ['create', 'configmaps'], ['patch', 'configmaps'],
  ['get', 'serviceaccounts'], ['patch', 'serviceaccounts'], ['create', 'serviceaccounts'],
  ['get', 'ciliumnetworkpolicies.cilium.io'], ['patch', 'ciliumnetworkpolicies.cilium.io'],
  ['create', 'ciliumnetworkpolicies.cilium.io'],
  ...['environment', 'orchestrator', 'events-and-sessions'].flatMap(name => [
    ['get', 'deployments.apps', undefined, name], ['list', 'deployments.apps', undefined, name],
    ['watch', 'deployments.apps', undefined, name],
  ]),
];
// Apps-only needs the lock, three Deployments, and the state ConfigMap for roll-forward.
const APP_PERMISSIONS = [
  ['create', 'leases.coordination.k8s.io'], ['get', 'leases.coordination.k8s.io'],
  ['delete', 'leases.coordination.k8s.io'],
  ['get', 'pods'], ['list', 'pods'],
  ...['environment', 'orchestrator', 'events-and-sessions'].flatMap(name => [
    ['get', 'deployments.apps', undefined, name], ['list', 'deployments.apps', undefined, name],
    ['watch', 'deployments.apps', undefined, name], ['patch', 'deployments.apps', undefined, name],
  ]),
  ['get', 'configmaps'], ['create', 'configmaps'], ['patch', 'configmaps'],
];
// Each Job: its kustomize name, the image, and the plan field whose versions its marker must report.
const P1_JOBS = [
  { key: 'environment', jobName: 'environment-migration', component: 'Agentweaver.Environment',
    digestOption: 'environmentDigest', schema: 'environment', planVersions: 'environmentVersions' },
  { key: 'orchestrator', jobName: 'orchestrator-migration', component: 'Agentweaver.Orchestrator',
    digestOption: 'orchestratorDigest', schema: 'orchestrator', planVersions: 'coreVersions' },
  { key: 'events-and-sessions', jobName: 'events-and-sessions-migration', component: 'Agentweaver.EventsAndSessions',
    digestOption: 'eventsDigest', schema: 'events_sessions', planVersions: 'eventsVersions' },
];
const DIGEST = /^sha256:[0-9a-f]{64}$/;
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const CANONICAL_REPLICAS = /^(?:0|[1-9]\d*)$/;
const SUCCESSOR_BINDING_KEYS = [
  'ownerUpgrade.successorOperationId',
  'ownerUpgrade.successorSha',
  'ownerUpgrade.successorTree',
  'ownerUpgrade.successorImages',
  'ownerUpgrade.successorFinalImages',
  'ownerUpgrade.successorFinalSpecSha256',
  'ownerUpgrade.successorBoundAt',
];
const OWNER_CLOSURE_KEYS = [
  'ownerUpgrade.completedAt',
  'ownerUpgrade.finalSourceSha',
  'ownerUpgrade.finalSourceTree',
];
const STARTUP_CUTOVER_PROOF_KEYS = [
  'ownerUpgrade.startupCutoverVerifiedOperationId',
  'ownerUpgrade.startupCutoverVerifiedRunId',
  'ownerUpgrade.startupCutoverVerifiedTarget',
  'ownerUpgrade.startupCutoverVerifiedCandidateSha',
  'ownerUpgrade.startupCutoverVerifiedCandidateTree',
  'ownerUpgrade.startupCutoverVerifiedOrchestratorDigest',
  'ownerUpgrade.startupCutoverVerifiedBudgets',
  'ownerUpgrade.startupCutoverVerifiedReadyBudgets',
  'ownerUpgrade.startupCutoverPlannedReadyBudgets',
  'ownerUpgrade.startupCutoverVerifiedTotalBudgets',
  'ownerUpgrade.startupCutoverPlannedTotalBudgets',
  'ownerUpgrade.startupCutoverVerifiedAt',
  'ownerUpgrade.refusalReason',
  'ownerUpgrade.candidateMutationStartedAt',
];

function hasOwnerCandidateMutationProgress(stateData) {
  if (!stateData || typeof stateData !== 'object') return false;
  return Object.hasOwn(stateData, 'ownerUpgrade.candidateMutationStartedAt') &&
      stateData['ownerUpgrade.candidateMutationStartedAt'] !== undefined ||
    P1_JOBS.some(job =>
      Object.hasOwn(stateData, `ownerUpgrade.job.${job.key}`) &&
        stateData[`ownerUpgrade.job.${job.key}`] !== undefined ||
      Object.hasOwn(stateData, `ownerUpgrade.completed.${job.key}`) &&
        stateData[`ownerUpgrade.completed.${job.key}`] !== undefined,
    );
}

function templateSha256(deployment) {
  return createHash('sha256').update(JSON.stringify(deployment?.spec?.template ?? null)).digest('hex');
}
const SUCCESSOR_PREFLIGHT_EVIDENCE_KEYS = [
  ...SUCCESSOR_BINDING_KEYS,
  ...OWNER_CLOSURE_KEYS,
  'ownerUpgrade.startedAt',
  'ownerUpgrade.phase',
];
const ROLL_FORWARD_KEYS = [
  ...P1_JOBS.map(job => `rollForward.${job.key}`),
  'rollForward.runId',
  'rollForward.since',
  'rollForward.planSha256',
  'rollForward.environmentPriorReplicas',
];
const FAILED_PULL = new Set(['ErrImagePull', 'ImagePullBackOff', 'InvalidImageName', 'CreateContainerConfigError']);

function parseStrictIsoTimestamp(value) {
  const timestamp = typeof value === 'string' ? Date.parse(value) : NaN;
  return Number.isFinite(timestamp) && new Date(timestamp).toISOString() === value ? timestamp : NaN;
}

function parseJsonObject(value) {
  if (typeof value !== 'string' || !value) return undefined;
  try {
    const parsed = JSON.parse(value);
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : undefined;
  } catch {
    return undefined;
  }
}

export function pickSuccessorPreflightEvidence(stateData) {
  return Object.fromEntries(
    SUCCESSOR_PREFLIGHT_EVIDENCE_KEYS.map(key => [key, stateData?.[key] ?? undefined]),
  );
}

function parseCompleteSuccessorBinding(stateData) {
  if (!stateData || typeof stateData !== 'object' || Array.isArray(stateData)) return undefined;
  const successorOperationId = stateData['ownerUpgrade.successorOperationId'];
  const successorSha = stateData['ownerUpgrade.successorSha'];
  const successorTree = stateData['ownerUpgrade.successorTree'];
  const successorImages = parseJsonObject(stateData['ownerUpgrade.successorImages']);
  const successorFinalImages = parseJsonObject(stateData['ownerUpgrade.successorFinalImages']);
  if (typeof successorOperationId !== 'string' || !/^upgrade-[0-9a-f]{20}$/.test(successorOperationId) ||
      typeof successorSha !== 'string' || !/^[0-9a-f]{40}$/.test(successorSha) ||
      typeof successorTree !== 'string' || !/^[0-9a-f]{40}$/.test(successorTree) ||
      !successorFinalImages ||
      Object.keys(successorFinalImages).length !== IMAGE_REPOSITORIES.length ||
      IMAGE_REPOSITORIES.some(repository => !DIGEST.test(successorFinalImages[repository] ?? '')) ||
      !successorImages ||
      Object.keys(successorImages).length !== P1_JOBS.length ||
      P1_JOBS.some(job =>
        successorImages[job.key] !== imageReference(job.component, successorFinalImages[job.component.toLowerCase()])) ||
      typeof stateData['ownerUpgrade.successorFinalSpecSha256'] !== 'string' ||
      !/^[0-9a-f]{64}$/.test(stateData['ownerUpgrade.successorFinalSpecSha256'])) {
    return undefined;
  }
  const boundAtMs = parseStrictIsoTimestamp(stateData['ownerUpgrade.successorBoundAt']);
  if (!Number.isFinite(boundAtMs)) return undefined;
  return { successorSha, successorTree, boundAtMs };
}

export function isStaleSuccessorBinding(stateData) {
  const successor = parseCompleteSuccessorBinding(stateData);
  if (!successor) return false;
  const completedAtMs = parseStrictIsoTimestamp(stateData['ownerUpgrade.completedAt']);
  const startedAtMs = parseStrictIsoTimestamp(stateData['ownerUpgrade.startedAt']);
  if (!Number.isFinite(completedAtMs) || !Number.isFinite(startedAtMs)) {
    return false;
  }
  if (stateData['ownerUpgrade.finalSourceSha'] !== successor.successorSha ||
      stateData['ownerUpgrade.finalSourceTree'] !== successor.successorTree) {
    return false;
  }
  return successor.boundAtMs <= completedAtMs && completedAtMs < startedAtMs;
}

function parseClosedOwnerUpgradeEnvelope(stateData, expectedCanonicalTarget, { requireTarget = false } = {}) {
  if (stateData['ownerUpgrade.phase'] !== 'closed') return null;
  if (typeof stateData['ownerUpgrade.operationId'] !== 'string' ||
      !/^upgrade-[0-9a-f]{20}$/.test(stateData['ownerUpgrade.operationId'])) {
    return null;
  }
  if (requireTarget) {
    if (typeof expectedCanonicalTarget !== 'string' || !expectedCanonicalTarget ||
        stateData['ownerUpgrade.target'] !== expectedCanonicalTarget) {
      return null;
    }
  } else if (stateData['ownerUpgrade.target'] !== undefined &&
      stateData['ownerUpgrade.target'] !== expectedCanonicalTarget) {
    return null;
  }
  const startedAtMs = parseStrictIsoTimestamp(stateData['ownerUpgrade.startedAt']);
  const completedAtMs = parseStrictIsoTimestamp(stateData['ownerUpgrade.completedAt']);
  if (!Number.isFinite(startedAtMs) || !Number.isFinite(completedAtMs) || startedAtMs > completedAtMs) {
    return null;
  }
  return { completedAtMs };
}

function isSuccessfulClosedOwnerUpgradeRecord(stateData, expectedCanonicalTarget, { requireTarget = false } = {}) {
  const envelope = parseClosedOwnerUpgradeEnvelope(stateData, expectedCanonicalTarget, { requireTarget });
  if (!envelope) return false;
  if (Object.hasOwn(stateData, 'ownerUpgrade.refusalReason') && stateData['ownerUpgrade.refusalReason'] !== undefined) {
    return false;
  }
  if (typeof stateData['ownerUpgrade.finalSourceSha'] !== 'string' ||
      !/^[0-9a-f]{40}$/.test(stateData['ownerUpgrade.finalSourceSha']) ||
      typeof stateData['ownerUpgrade.finalSourceTree'] !== 'string' ||
      !/^[0-9a-f]{40}$/.test(stateData['ownerUpgrade.finalSourceTree'])) {
    return false;
  }
  const hasAnySuccessorKey = SUCCESSOR_BINDING_KEYS.some(
    key => Object.hasOwn(stateData, key) && stateData[key] !== undefined);
  if (!hasAnySuccessorKey) return true;
  const successor = parseCompleteSuccessorBinding(stateData);
  if (!successor) return false;
  return successor.boundAtMs <= envelope.completedAtMs &&
    stateData['ownerUpgrade.finalSourceSha'] === successor.successorSha &&
    stateData['ownerUpgrade.finalSourceTree'] === successor.successorTree;
}

export function isClosedOrAbsentFreshOwnerUpgradeState(stateData, expectedCanonicalTarget) {
  if (stateData === undefined) return true;
  if (!stateData || typeof stateData !== 'object' || Array.isArray(stateData)) return false;
  if (ROLL_FORWARD_KEYS.some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined)) {
    return false;
  }
  if (Object.hasOwn(stateData, 'projectsConfig.consumeGuardPending') &&
      stateData['projectsConfig.consumeGuardPending'] !== undefined) {
    return false;
  }
  const ownerKeys = Object.keys(stateData).filter(
    key => key.startsWith('ownerUpgrade.') && stateData[key] !== undefined);
  if (ownerKeys.length === 0) return true;
  const refusalReason = stateData['ownerUpgrade.refusalReason'];
  if (refusalReason !== undefined) {
    if (!parseClosedOwnerUpgradeEnvelope(stateData, expectedCanonicalTarget)) return false;
    const hasAnySuccessorKey = SUCCESSOR_BINDING_KEYS.some(
      key => Object.hasOwn(stateData, key) && stateData[key] !== undefined);
    return typeof refusalReason === 'string' &&
      refusalReason.length > 0 &&
      stateData['ownerUpgrade.finalSourceSha'] === undefined &&
      stateData['ownerUpgrade.finalSourceTree'] === undefined &&
      !hasAnySuccessorKey;
  }
  return isSuccessfulClosedOwnerUpgradeRecord(stateData, expectedCanonicalTarget);
}

export function isSettledConsumeGuardClosedOwnerUpgradeState(stateData, expectedCanonicalTarget) {
  if (!stateData || typeof stateData !== 'object' || Array.isArray(stateData)) return false;
  if (ROLL_FORWARD_KEYS.some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined)) {
    return false;
  }
  if (stateData['projectsConfig.consumeGuardPending'] !== 'true' ||
      stateData['projectsConfig.consumeGuardRequired'] !== 'true') {
    return false;
  }
  return isSuccessfulClosedOwnerUpgradeRecord(stateData, expectedCanonicalTarget, { requireTarget: true });
}

export function isRecoveredStartupRefusalFreshOwnerUpgradeState(stateData, expectedCanonicalTarget) {
  if (!stateData || typeof stateData !== 'object' || Array.isArray(stateData)) return false;
  if (stateData['ownerUpgrade.refusalReason'] !== 'startup-cutover-unresolved' ||
      stateData['projectsConfig.consumeGuardPending'] !== 'true' ||
      stateData['projectsConfig.consumeGuardRequired'] !== 'true') {
    return false;
  }
  if (!parseClosedOwnerUpgradeEnvelope(stateData, expectedCanonicalTarget, { requireTarget: true })) {
    return false;
  }
  if (ROLL_FORWARD_KEYS.some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined)) {
    return false;
  }
  if (['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree'].some(
    key => Object.hasOwn(stateData, key) && stateData[key] !== undefined,
  )) {
    return false;
  }
  if (hasOwnerCandidateMutationProgress(stateData)) return false;
  return !SUCCESSOR_BINDING_KEYS.some(
    key => Object.hasOwn(stateData, key) && stateData[key] !== undefined,
  );
}

export function hasPartialSuccessorBindingWithoutId(stateData) {
  if (!stateData || typeof stateData !== 'object') return false;
  return !stateData['ownerUpgrade.successorOperationId'] &&
    SUCCESSOR_BINDING_KEYS.some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined);
}

/**
 * Projects p1-db-maintenance-state to redacted state data plus metadata.resourceVersion,
 * restoring the ownerUpgrade.deployment.<p1-name>.(uid|replicas|originalTemplateSha256)
 * keys only when they match their exact formats (those dotted keys match the JWT redaction
 * pattern in exec.mjs).
 */
export function projectMaintenanceStateConfigMap(configMap) {
  if (!configMap || typeof configMap !== 'object' || Array.isArray(configMap)) {
    throw new TypeError('Expected a Kubernetes ConfigMap object.');
  }
  const rawData = configMap.data && typeof configMap.data === 'object' && !Array.isArray(configMap.data)
    ? configMap.data
    : {};
  const resourceVersion = configMap.metadata?.resourceVersion;
  const projected = JSON.parse(redact(JSON.stringify({
    data: rawData,
    metadata: typeof resourceVersion === 'string' ? { resourceVersion } : {},
  })));
  for (const job of P1_JOBS) {
    const uidKey = `ownerUpgrade.deployment.${job.key}.uid`;
    if (typeof rawData[uidKey] === 'string' && GUID.test(rawData[uidKey])) {
      projected.data[uidKey] = rawData[uidKey];
    }
    const replicasKey = `ownerUpgrade.deployment.${job.key}.replicas`;
    if (typeof rawData[replicasKey] === 'string' && CANONICAL_REPLICAS.test(rawData[replicasKey])) {
      projected.data[replicasKey] = rawData[replicasKey];
    }
    const templateHashKey = `ownerUpgrade.deployment.${job.key}.originalTemplateSha256`;
    if (typeof rawData[templateHashKey] === 'string' &&
        /^[0-9a-f]{64}$/.test(rawData[templateHashKey])) {
      projected.data[templateHashKey] = rawData[templateHashKey];
    }
  }
  return projected;
}

export const MAINTENANCE_STATE_READ_OPTIONS = Object.freeze({
  projectJson: projectMaintenanceStateConfigMap,
  preserveProjectedJson: true,
});

function consumeGuardValueFingerprint(value) {
  return createHash('sha256')
    .update(typeof value === 'string' ? `s:${value}` : `j:${JSON.stringify(value)}`)
    .digest('hex');
}

export function projectOwnerUpgradeMaintenanceStateConfigMap(configMap) {
  if (!configMap || typeof configMap !== 'object' || Array.isArray(configMap)) {
    throw new TypeError('Expected a Kubernetes ConfigMap object.');
  }
  const rawData = configMap.data && typeof configMap.data === 'object' && !Array.isArray(configMap.data)
    ? configMap.data
    : {};
  const sanitizedRawData = { ...rawData };
  const existingFingerprints = configMap.consumeGuardFingerprints &&
      typeof configMap.consumeGuardFingerprints === 'object' &&
      !Array.isArray(configMap.consumeGuardFingerprints)
    ? configMap.consumeGuardFingerprints
    : undefined;
  const consumeGuardFingerprints = {};
  for (const [prop, key] of [
    ['pending', 'projectsConfig.consumeGuardPending'],
    ['required', 'projectsConfig.consumeGuardRequired'],
  ]) {
    if (Object.hasOwn(rawData, key) && rawData[key] !== undefined) {
      consumeGuardFingerprints[prop] = typeof existingFingerprints?.[prop] === 'string' &&
          /^[0-9a-f]{64}$/.test(existingFingerprints[prop])
        ? existingFingerprints[prop]
        : consumeGuardValueFingerprint(rawData[key]);
      sanitizedRawData[key] = rawData[key] === 'true' ? 'true' : '<invalid>';
    }
    for (const key of [
      'ownerUpgrade.candidateMutationStartedAt',
      ...P1_JOBS.flatMap(job => [
        `ownerUpgrade.job.${job.key}`,
        `ownerUpgrade.completed.${job.key}`,
      ]),
    ]) {
      if (Object.hasOwn(rawData, key) && rawData[key] !== undefined) {
        sanitizedRawData[key] = '<present>';
      }
    }
  }
  const projected = projectMaintenanceStateConfigMap({
    ...configMap,
    data: sanitizedRawData,
  });
  return {
    ...projected,
    consumeGuardFingerprints,
  };
}

export const OWNER_UPGRADE_STATE_READ_OPTIONS = Object.freeze({
  projectJson: projectOwnerUpgradeMaintenanceStateConfigMap,
  preserveProjectedJson: true,
});

export const USAGE = `Usage: npm run db:maintenance -- [options]

Without --execute the runner only checks preconditions and prints what it would do.

  --execute                     Apply the identity, ServiceAccount, egress, handover, and Jobs.
  --environment-digest <d>     Published Environment image digest (sha256:...). Required.
  --orchestrator-digest <d>     Published Orchestrator image digest (sha256:...). Required.
  --events-digest <d>           Published EventsAndSessions image digest (sha256:...). Required.
  --broker-digest <d>           Published Identity Broker image digest. Omit to skip the Broker Job.
  --handover auto|always|skip   Schema ownership handover. auto runs it once and records it. Default auto.
  --postgres-admin <upn>        Entra PostgreSQL administrator for the handover. Default: signed-in user.
  --reconcile-broker-egress     Re-apply the repository Broker egress policy when it has drifted.
  --deploy-apps                 Roll the Environment, Orchestrator, and EventsAndSessions Deployments to the same
                                digests in this run, before or after the migrations as the schema
                                support of each image requires, and wait until they are ready.
  --migrations-only             Run migration Jobs without changing application Deployments.
                                Core 047 still requires compatible owner pods before the Jobs run.
  --apps-only                   Skip identity, handover, and migration Jobs. Only roll the three
                                Deployments to the given digests under the lock and wait until they
                                are ready. Use it when the schema is already migrated and services are
                                unready because they still run older images.
  --readiness-timeout-seconds <n>  Wait for each service rollout. Default 600.
  --prepare-only                Stop after the identity, ServiceAccount, egress, and handover. No
                                digests, probes, or migration Jobs. The setup command uses it.
  --release-lock <runId>        Remove a lock left by a crashed run with that exact run ID, then exit.
  --resource-group <name>       Registered install target. Default agentweaver.
  --receipt-dir <path>          Receipt directory. Default ~/.agentweaver/db-maintenance (outside the checkout).
  --job-timeout-seconds <n>     Per-Job wait. Default 900.
`;

/** Parses flags. Unknown or malformed flags stop the run before anything else happens. */
export function parseDbMaintenanceArgs(argv) {
  const options = { execute: false, handover: 'auto', reconcileBrokerEgress: false, deployApps: false,
    migrationsOnly: false, appsOnly: false, prepareOnly: false,
    receiptDir: join(homedir(), '.agentweaver', 'db-maintenance'), jobTimeoutSeconds: 900, readinessTimeoutSeconds: 600,
    resourceGroup: 'agentweaver', help: false };
  const valued = new Map([
    ['--environment-digest', 'environmentDigest'], ['--orchestrator-digest', 'orchestratorDigest'],
    ['--events-digest', 'eventsDigest'],
    ['--broker-digest', 'brokerDigest'], ['--handover', 'handover'], ['--postgres-admin', 'postgresAdmin'],
    ['--release-lock', 'releaseLock'], ['--receipt-dir', 'receiptDir'], ['--job-timeout-seconds', 'jobTimeoutSeconds'],
    ['--readiness-timeout-seconds', 'readinessTimeoutSeconds'], ['--resource-group', 'resourceGroup'],
  ]);
  for (let index = 0; index < argv.length; index++) {
    const arg = argv[index];
    if (arg === '--help' || arg === '-h') options.help = true;
    else if (arg === '--execute') options.execute = true;
    else if (arg === '--reconcile-broker-egress') options.reconcileBrokerEgress = true;
    else if (arg === '--deploy-apps') options.deployApps = true;
    else if (arg === '--migrations-only') options.migrationsOnly = true;
    else if (arg === '--apps-only') options.appsOnly = true;
    else if (arg === '--prepare-only') options.prepareOnly = true;
    else {
      // Accept both "--name value" and "--name=value"; a missing value is an error, never a default.
      const [name, inline] = arg.includes('=') ? [arg.slice(0, arg.indexOf('=')), arg.slice(arg.indexOf('=') + 1)] : [arg];
      if (!valued.has(name)) throw new Error(`Unknown argument "${arg}".`);
      const value = inline ?? argv[++index];
      if (!value || value.startsWith('--')) throw new Error(`${name} requires a value.`);
      options[valued.get(name)] = value;
    }
  }
  if (options.help) return options;
  options.jobTimeoutSeconds = Number(options.jobTimeoutSeconds);
  if (!Number.isInteger(options.jobTimeoutSeconds) || options.jobTimeoutSeconds < 60 || options.jobTimeoutSeconds > 3600)
    throw new Error('--job-timeout-seconds must be an integer from 60 to 3600.');
  options.readinessTimeoutSeconds = Number(options.readinessTimeoutSeconds);
  if (!Number.isInteger(options.readinessTimeoutSeconds) || options.readinessTimeoutSeconds < 60 || options.readinessTimeoutSeconds > 3600)
    throw new Error('--readiness-timeout-seconds must be an integer from 60 to 3600.');
  if (!['auto', 'always', 'skip'].includes(options.handover))
    throw new Error('--handover must be auto, always, or skip.');
  if (!installTarget(options.resourceGroup)) throw new Error(`--resource-group '${options.resourceGroup}' is not a registered install target.`);
  if (options.releaseLock !== undefined) {
    // Lock release is its own mode so it can never be mixed with a write run.
    if (!/^[0-9a-f]{12}$/.test(options.releaseLock)) throw new Error('--release-lock needs the 12-character run ID from the lock.');
    return options;
  }
  if (options.prepareOnly) {
    // Prepare-only never runs a Job or touches a service, so image options have no meaning.
    const conflicting = [
      [options.environmentDigest !== undefined, '--environment-digest'],
      [options.orchestratorDigest !== undefined, '--orchestrator-digest'], [options.eventsDigest !== undefined, '--events-digest'],
      [options.brokerDigest !== undefined, '--broker-digest'], [options.deployApps, '--deploy-apps'],
      [options.migrationsOnly, '--migrations-only'], [options.appsOnly, '--apps-only'],
    ].filter(([present]) => present).map(([, flag]) => flag);
    if (conflicting.length) throw new Error(`--prepare-only cannot be combined with ${conflicting.join(', ')}.`);
    return options;
  }
  for (const [option, key] of [['--environment-digest', 'environmentDigest'],
    ['--orchestrator-digest', 'orchestratorDigest'], ['--events-digest', 'eventsDigest']])
    if (!DIGEST.test(options[key] ?? '')) throw new Error(`${option} must be an exact sha256 image digest.`);
  if (options.brokerDigest !== undefined && !DIGEST.test(options.brokerDigest))
    throw new Error('--broker-digest must be an exact sha256 image digest.');
  // Apps-only touches nothing in the database or its network path, so every flag that would
  // reach those is rejected rather than silently ignored.
  if (options.appsOnly) {
    const conflicting = [
      [options.brokerDigest !== undefined, '--broker-digest'], [options.reconcileBrokerEgress, '--reconcile-broker-egress'],
      [options.deployApps, '--deploy-apps'],
      [argv.some(arg => arg === '--handover' || arg.startsWith('--handover=')), '--handover'],
      [options.postgresAdmin !== undefined, '--postgres-admin'],
    ].filter(([present]) => present).map(([, flag]) => flag);
    if (conflicting.length) throw new Error(`--apps-only cannot be combined with ${conflicting.join(', ')}.`);
  }
  if (options.migrationsOnly) {
    const conflicting = [
      [options.deployApps, '--deploy-apps'], [options.appsOnly, '--apps-only'],
    ].filter(([present]) => present).map(([, flag]) => flag);
    if (conflicting.length) throw new Error(`--migrations-only cannot be combined with ${conflicting.join(', ')}.`);
  }
  return options;
}

/** Builds the pinned image reference for a published component digest. */
export function imageReference(component, digest) {
  return `${DB_MAINTENANCE_TARGET.registry}/${componentImageRepository(component)}@${digest}`;
}

/**
 * Parses a migration Job log. Success needs exactly one grants marker for the expected service,
 * schema, role, and plan, and a ledger equal to the reviewed versions. Anything else fails.
 */
export function verifyGrantsMarker(log, { service, schema, versions, planSha256 = REVIEWED_PLAN_SHA256 }) {
  const lines = String(log).split(/\r?\n/).filter(line => line.startsWith(`${GRANTS_MARKER} `));
  if (lines.length !== 1) throw new Error(`${service} Job printed ${lines.length} grant markers; exactly one is required.`);
  const fields = Object.fromEntries(lines[0].slice(GRANTS_MARKER.length + 1).split(' ').map(part => {
    const at = part.indexOf('=');
    return [part.slice(0, at), part.slice(at + 1)];
  }));
  const expectedRole = `agentweaver-id-${service}`;
  if (fields.service !== service || fields.schema !== schema || fields.role !== expectedRole ||
      fields.planSha256 !== planSha256)
    throw new Error(`${service} Job marker does not match the reviewed plan: ${lines[0]}`);
  // The ledger must equal the plan exactly. A missing version means an incomplete run; an extra
  // version means the database moved past the reviewed plan.
  if (fields.versions !== versions.join(','))
    throw new Error(`${service} ledger [${fields.versions}] differs from the reviewed plan [${versions.join(',')}].`);
  return lines[0];
}

/**
 * Compares a live egress spec with the repository spec. Returns undefined when they match, or a
 * short report: whether the policy is missing, and the DNS names only one side allows.
 */
export function describeEgressDrift(live, desired) {
  if (live === undefined) return { missing: true };
  // Key order differs between the API server and the rendered file, so compare sorted JSON.
  const canonical = value => JSON.stringify(value, (_key, item) => item && typeof item === 'object' && !Array.isArray(item)
    ? Object.fromEntries(Object.entries(item).sort(([left], [right]) => left.localeCompare(right))) : item);
  if (canonical(live) === canonical(desired)) return undefined;
  const names = spec => new Set(JSON.stringify(spec).match(/"match(?:Name|Pattern)":"[^"]+"/g) ?? []);
  const liveNames = names(live);
  const desiredNames = names(desired);
  const value = entry => entry.slice(entry.indexOf(':') + 2, -1);
  return {
    extraDnsNames: [...liveNames].filter(entry => !desiredNames.has(entry)).map(value).sort(),
    missingDnsNames: [...desiredNames].filter(entry => !liveNames.has(entry)).map(value).sort(),
  };
}

/** Reads the image of each P1 service Deployment and compares it with the digest being migrated to. */
function readNonTerminalEnvironmentPods(kubectl) {
  const result = kubectl(['get', 'pods', '-l', 'agentweaver.io/workload=environment', '-o', 'json']);
  if (result.status !== 0)
    throw new Error(`Could not list environment pods: ${redact((result.stderr || result.stdout || '').trim())}`);
  let pods;
  try {
    pods = JSON.parse(result.stdout);
  } catch {
    throw new Error('Could not parse environment pod list.');
  }
  if (!Array.isArray(pods?.items))
    throw new Error('Could not parse environment pod list.');
  return pods.items.filter(pod => !['Succeeded', 'Failed'].includes(pod.status?.phase));
}

function readEnvironmentDesiredReplicas(kubectl) {
  const res = kubectl(['get', 'deployment', 'environment', '-o', 'jsonpath={.spec.replicas}']);
  if (res.status !== 0) {
    if (/NotFound/i.test(res.stderr ?? '')) return undefined;
    throw new Error(`Could not read deployment/environment replicas: ${redact((res.stderr || res.stdout || '').trim())}`);
  }
  const raw = res.stdout.trim();
  if (!/^\d+$/.test(raw))
    throw new Error(`Could not parse deployment/environment replicas: '${raw}'.`);
  return Number(raw);
}

function readOwnerDeployment(kubectl, name) {
  const result = kubectl(['get', 'deployment', name, '-o', 'json']);
  if (result.status !== 0)
    throw new Error(`Could not read deployment/${name}: ${redact((result.stderr || result.stdout || '').trim())}`);
  const deployment = JSON.parse(result.stdout || '{}');
  if (!deployment.metadata?.uid || !deployment.metadata?.resourceVersion ||
      !Number.isInteger(deployment.spec?.replicas))
    throw new Error(`Deployment ${name} is missing its UID, resourceVersion, or explicit replica count.`);
  return deployment;
}

function jobState(job) {
  const conditions = job?.status?.conditions ?? [];
  if (conditions.some(condition => condition.type === 'Complete' && condition.status === 'True')) return 'Complete';
  if (conditions.some(condition => condition.type === 'Failed' && condition.status === 'True')) return 'Failed';
  return job?.status?.active > 0 || job?.status?.startTime ? 'Running' : 'Pending';
}

async function waitForRecordedJob(kubectl, deps, name, timeoutSeconds, onPoll = () => {}) {
  const deadline = deps.now().getTime() + timeoutSeconds * 1000;
  let previous = 'Missing';
  for (;;) {
    onPoll();
    const read = kubectl(['get', 'job', name, '-o', 'json']);
    if (read.status === 0) {
      let job;
      try { job = JSON.parse(read.stdout); } catch {
        throw new Error(`Could not parse recorded Job ${name} while settling its create.`);
      }
      const state = jobState(job);
      previous = state;
      if (state === 'Complete' || state === 'Failed') return { state, job };
      if (deps.now().getTime() > deadline) return { state: 'TimedOut', job, previous };
    } else if (/NotFound/i.test(read.stderr ?? '')) {
      previous = 'Missing';
      throw new Error(`Recorded Job ${name} is missing after its create. Do not recreate it; ` +
        'inspect the API audit or mark the operation for manual recovery.');
    } else {
      throw new Error(`Could not settle recorded Job ${name}: ${redact(read.stderr || read.stdout || '')}`);
    }
    await deps.sleep(Math.min(5000, Math.max(100, timeoutSeconds * 1000)));
  }
}

function readOwnerPods(kubectl, workload) {
  const result = kubectl(['get', 'pods', '-l', `agentweaver.io/workload=${workload}`, '-o', 'json']);
  if (result.status !== 0)
    throw new Error(`Could not list ${workload} pods: ${redact((result.stderr || result.stdout || '').trim())}`);
  let pods;
  try {
    pods = JSON.parse(result.stdout);
  } catch {
    throw new Error(`Could not parse ${workload} pod list.`);
  }
  if (!Array.isArray(pods?.items)) throw new Error(`Could not parse ${workload} pod list.`);
  return pods.items.filter(pod => !['Succeeded', 'Failed'].includes(pod.status?.phase));
}

export function coreOwnerOperationId({ candidateSha, candidateTree, target, planSha256, images }) {
  const value = JSON.stringify({ candidateSha, candidateTree, target, planSha256, images });
  return `upgrade-${createHash('sha256').update(value).digest('hex').slice(0, 20)}`;
}

const SHA_40 = /^[0-9a-f]{40}$/;

function isPlainObject(value) {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value);
}

export function validateFailedSuccessorReceipt(receipt) {
  if (!isPlainObject(receipt)) {
    throw new Error('Failed successor maintenance receipt must be a JSON object.');
  }
  if (receipt.mode !== 'execute' || receipt.result !== 'failed') {
    throw new Error('Failed successor maintenance receipt must be a failed execute run.');
  }
  if (typeof receipt.sourceSha !== 'string' || !SHA_40.test(receipt.sourceSha)) {
    throw new Error('Failed successor maintenance receipt is missing a valid operator sourceSha.');
  }
  if (receipt.planSha256 !== REVIEWED_PLAN_SHA256) {
    throw new Error('Failed successor maintenance receipt planSha256 does not match the reviewed plan.');
  }
  const ownerUpgrade = receipt.ownerUpgrade;
  if (!isPlainObject(ownerUpgrade)) {
    throw new Error('Failed successor maintenance receipt is missing ownerUpgrade metadata.');
  }
  const operationId = ownerUpgrade.operationId;
  const successorOperationId = ownerUpgrade.successorOperationId;
  if (typeof operationId !== 'string' || !/^upgrade-[0-9a-f]{20}$/.test(operationId) ||
      typeof successorOperationId !== 'string' || !/^upgrade-[0-9a-f]{20}$/.test(successorOperationId) ||
      operationId === successorOperationId) {
    throw new Error('Failed successor maintenance receipt must record distinct original and successor operation IDs.');
  }
  if (typeof ownerUpgrade.candidateSha !== 'string' || !SHA_40.test(ownerUpgrade.candidateSha) ||
      typeof ownerUpgrade.candidateTree !== 'string' || !SHA_40.test(ownerUpgrade.candidateTree)) {
    throw new Error('Failed successor maintenance receipt is missing valid candidateSha or candidateTree.');
  }
  if (typeof ownerUpgrade.target !== 'string' || !ownerUpgrade.target) {
    throw new Error('Failed successor maintenance receipt is missing ownerUpgrade.target.');
  }
  if (receipt.target?.resourceGroup !== undefined) {
    const targetParts = ownerUpgrade.target.split('/');
    if (targetParts[1] !== receipt.target.resourceGroup) {
      throw new Error('Failed successor maintenance receipt target does not match receipt.target.resourceGroup.');
    }
  }
  if (ownerUpgrade.planSha256 !== REVIEWED_PLAN_SHA256) {
    throw new Error('Failed successor maintenance receipt ownerUpgrade.planSha256 does not match the reviewed plan.');
  }
  if (!isPlainObject(ownerUpgrade.finalImages) ||
      Object.keys(ownerUpgrade.finalImages).length !== IMAGE_REPOSITORIES.length ||
      IMAGE_REPOSITORIES.some(repository => !DIGEST.test(ownerUpgrade.finalImages[repository] ?? ''))) {
    throw new Error('Failed successor maintenance receipt is missing valid ownerUpgrade.finalImages.');
  }
  if (!isPlainObject(ownerUpgrade.images) ||
      Object.keys(ownerUpgrade.images).length !== P1_JOBS.length ||
      P1_JOBS.some(job =>
        ownerUpgrade.images[job.key] !== imageReference(job.component, ownerUpgrade.finalImages[job.component.toLowerCase()]))) {
    throw new Error('Failed successor maintenance receipt is missing valid ownerUpgrade.images.');
  }
  if (typeof ownerUpgrade.finalSpecSha256 !== 'string' || !/^[0-9a-f]{64}$/.test(ownerUpgrade.finalSpecSha256)) {
    throw new Error('Failed successor maintenance receipt is missing a valid ownerUpgrade.finalSpecSha256.');
  }
  if (typeof ownerUpgrade.leaseHolder !== 'string' ||
      !ownerUpgrade.leaseHolder.startsWith(`${operationId}-`) ||
      ownerUpgrade.leaseHolder.length <= operationId.length + 1) {
    throw new Error('Failed successor maintenance receipt is missing a valid same-operation leaseHolder.');
  }
  if (ownerUpgrade.resumeOwnerUpgradeFrom !== undefined &&
      (typeof ownerUpgrade.resumeOwnerUpgradeFrom !== 'string' || !SHA_40.test(ownerUpgrade.resumeOwnerUpgradeFrom))) {
    throw new Error('Failed successor maintenance receipt has an invalid resumeOwnerUpgradeFrom.');
  }
  if (ownerUpgrade.originalSha !== undefined &&
      ownerUpgrade.originalSha !== ownerUpgrade.resumeOwnerUpgradeFrom) {
    throw new Error('Failed successor maintenance receipt originalSha does not match resumeOwnerUpgradeFrom.');
  }
  const computedSuccessorOpId = coreOwnerOperationId({
    candidateSha: ownerUpgrade.candidateSha,
    candidateTree: ownerUpgrade.candidateTree,
    target: ownerUpgrade.target,
    planSha256: ownerUpgrade.planSha256,
    images: ownerUpgrade.images,
  });
  if (computedSuccessorOpId !== successorOperationId) {
    throw new Error('Failed successor maintenance receipt successorOperationId does not match its recorded inputs.');
  }
  if (!Array.isArray(receipt.steps)) {
    throw new Error('Failed successor maintenance receipt is missing steps.');
  }
  const boundStep = receipt.steps.some(step =>
    step?.name === 'owner-upgrade-successor-bound' &&
    step.operationId === operationId &&
    step.successorOperationId === successorOperationId);
  if (!boundStep) {
    throw new Error('Failed successor maintenance receipt must record owner-upgrade-successor-bound for the original and successor operation IDs.');
  }
  if (receipt.steps.some(step => step?.name === 'core-owners-ready')) {
    throw new Error('Failed successor maintenance receipt cannot already have reached core-owners-ready.');
  }
  return receipt;
}

export function parseFailedSuccessorReceipt(rawText) {
  let parsed;
  try {
    parsed = JSON.parse(rawText);
  } catch {
    throw new Error('Failed successor maintenance receipt must be valid JSON.');
  }
  return validateFailedSuccessorReceipt(parsed);
}

export function ownerOperationTarget(target) {
  return `${target.subscriptionId}/${target.resourceGroup}/${target.clusterName}/${target.namespace}`;
}

function ownerOperationBinding(options, expectedPlanSha256, target, head) {
  const ownerUpgrade = options.ownerUpgrade;
  if (!ownerUpgrade) return undefined;
  if (!/^[0-9a-f]{40}$/.test(ownerUpgrade.candidateSha ?? '') ||
      !/^[0-9a-f]{40}$/.test(ownerUpgrade.candidateTree ?? '')) {
    throw new Error('Core owner upgrade requires an exact candidate commit and tree.');
  }
  if (ownerUpgrade.operatorSha && ownerUpgrade.operatorSha !== head)
    throw new Error(`Operator tools are at ${head}, not reviewed source ${ownerUpgrade.operatorSha}.`);
  if (!ownerUpgrade.finalSpecSha256 || !/^[0-9a-f]{64}$/.test(ownerUpgrade.finalSpecSha256) ||
      !ownerUpgrade.finalImages || typeof ownerUpgrade.finalImages !== 'object' ||
      Object.keys(ownerUpgrade.finalImages).length !== IMAGE_REPOSITORIES.length ||
      IMAGE_REPOSITORIES.some(repository => !DIGEST.test(ownerUpgrade.finalImages[repository] ?? ''))) {
    throw new Error('Core owner upgrade requires the exact final settings hash and all image digests.');
  }
  const images = Object.fromEntries(P1_JOBS.map(job => [
    job.key, imageReference(job.component, options[job.digestOption]),
  ]));
  const binding = {
    candidateSha: ownerUpgrade.candidateSha,
    candidateTree: ownerUpgrade.candidateTree,
    planSha256: expectedPlanSha256,
    target: ownerOperationTarget(target),
    images,
    finalImages: ownerUpgrade.finalImages,
    finalSpecSha256: ownerUpgrade.finalSpecSha256,
    ...(ownerUpgrade.startupCutoverCheck !== undefined ? { startupCutoverCheck: ownerUpgrade.startupCutoverCheck } : {}),
  };
  if (ownerUpgrade.resumeOwnerUpgradeFrom !== undefined) {
    if (ownerUpgrade.resumeOwnerUpgrade) {
      throw new Error('--resume-core-owner-upgrade-from cannot be used with --resume-core-owner-upgrade.');
    }
    if (!/^[0-9a-f]{40}$/.test(ownerUpgrade.originalSha ?? '') ||
        !/^[0-9a-f]{40}$/.test(ownerUpgrade.originalTree ?? '') ||
        ownerUpgrade.originalSha !== ownerUpgrade.resumeOwnerUpgradeFrom) {
      throw new Error('Successor core owner upgrade requires an exact original commit and tree.');
    }
    if (!ownerUpgrade.originalFinalSpecSha256 || !/^[0-9a-f]{64}$/.test(ownerUpgrade.originalFinalSpecSha256) ||
        !ownerUpgrade.originalImages || typeof ownerUpgrade.originalImages !== 'object' ||
        Object.keys(ownerUpgrade.originalImages).length !== IMAGE_REPOSITORIES.length ||
        IMAGE_REPOSITORIES.some(repository => !DIGEST.test(ownerUpgrade.originalImages[repository] ?? ''))) {
      throw new Error('Successor core owner upgrade requires the exact original settings hash and all original image digests.');
    }
    const originalOwnerImages = Object.fromEntries(P1_JOBS.map(job => [
      job.key, imageReference(job.component, ownerUpgrade.originalImages[job.component.toLowerCase()]),
    ]));
    const originalOperationId = coreOwnerOperationId({
      candidateSha: ownerUpgrade.originalSha,
      candidateTree: ownerUpgrade.originalTree,
      target: binding.target,
      planSha256: expectedPlanSha256,
      images: originalOwnerImages,
    });
    const successorOperationId = coreOwnerOperationId(binding);
    let replaceFailedSuccessor;
    if (ownerUpgrade.replaceFailedSuccessor !== undefined) {
      if (ownerUpgrade.requireBoundSuccessor) {
        throw new Error('--replace-failed-successor cannot be used with stopped-Broker recovery.');
      }
      const failedReceipt = typeof ownerUpgrade.replaceFailedSuccessor === 'string'
        ? parseFailedSuccessorReceipt(readFileSync(ownerUpgrade.replaceFailedSuccessor, 'utf8'))
        : validateFailedSuccessorReceipt(ownerUpgrade.replaceFailedSuccessor);
      const failed = failedReceipt.ownerUpgrade;
      if (failed.operationId !== originalOperationId) {
        throw new Error('Failed successor receipt operationId does not match the original core owner upgrade.');
      }
      if (failed.target !== binding.target) {
        throw new Error('Failed successor receipt target does not match the selected target.');
      }
      if (failed.planSha256 !== expectedPlanSha256) {
        throw new Error('Failed successor receipt planSha256 does not match the reviewed plan.');
      }
      if (failed.candidateSha === binding.candidateSha) {
        throw new Error('--replace-failed-successor requires a new candidate commit different from the failed successor.');
      }
      if (failed.candidateSha === ownerUpgrade.originalSha) {
        throw new Error('Failed successor receipt candidateSha cannot equal the original commit.');
      }
      if (failed.finalImages['agentweaver.environment'] === binding.finalImages['agentweaver.environment']) {
        throw new Error('--replace-failed-successor requires a new Environment image digest different from the failed successor.');
      }
      replaceFailedSuccessor = failedReceipt;
    }
    return {
      ...binding,
      operationId: originalOperationId,
      successorOperationId,
      resumeOwnerUpgradeFrom: ownerUpgrade.resumeOwnerUpgradeFrom,
      originalSha: ownerUpgrade.originalSha,
      originalTree: ownerUpgrade.originalTree,
      originalOwnerImages,
      originalImages: ownerUpgrade.originalImages,
      originalFinalSpecSha256: ownerUpgrade.originalFinalSpecSha256,
      ...(replaceFailedSuccessor ? { replaceFailedSuccessor } : {}),
      ...(ownerUpgrade.requireBoundSuccessor ? { requireBoundSuccessor: true } : {}),
      ...(ownerUpgrade.preflightSuccessorEvidence &&
          typeof ownerUpgrade.preflightSuccessorEvidence === 'object' &&
          !Array.isArray(ownerUpgrade.preflightSuccessorEvidence)
        ? { preflightSuccessorEvidence: ownerUpgrade.preflightSuccessorEvidence }
        : {}),
    };
  }
  if (ownerUpgrade.requireBoundSuccessor) {
    throw new Error('Stopped-Broker bound successor requirement requires --resume-core-owner-upgrade-from.');
  }
  if (ownerUpgrade.sameOriginalFinalHandoff && !ownerUpgrade.resumeOwnerUpgrade) {
    throw new Error('Same-original final handoff requires --resume-core-owner-upgrade.');
  }
  if (ownerUpgrade.sameOriginalRecordedResume &&
      (!ownerUpgrade.resumeOwnerUpgrade || ownerUpgrade.sameOriginalFinalHandoff)) {
    throw new Error(
      'Same-original recorded resume requires --resume-core-owner-upgrade without final-handoff mode.',
    );
  }
  return {
    ...binding,
    operationId: coreOwnerOperationId(binding),
    ...(ownerUpgrade.resumeOwnerUpgrade ? { resumeOwnerUpgrade: true } : {}),
    ...(ownerUpgrade.sameOriginalFinalHandoff ? { sameOriginalFinalHandoff: true } : {}),
    ...(ownerUpgrade.sameOriginalRecordedResume ? { sameOriginalRecordedResume: true } : {}),
    ...(ownerUpgrade.stoppedWorkloadsGuard &&
        typeof ownerUpgrade.stoppedWorkloadsGuard === 'object' &&
        !Array.isArray(ownerUpgrade.stoppedWorkloadsGuard)
      ? { stoppedWorkloadsGuard: ownerUpgrade.stoppedWorkloadsGuard }
      : {}),
  };
}

export function verifySameOriginalRecordedOwnerUpgradeState(stateData, expected) {
  const allowedOwnerKeys = new Set([
    'ownerUpgrade.operationId',
    'ownerUpgrade.candidateSha',
    'ownerUpgrade.candidateTree',
    'ownerUpgrade.target',
    'ownerUpgrade.planSha256',
    'ownerUpgrade.finalSpecSha256',
    'ownerUpgrade.finalImages',
    'ownerUpgrade.startedAt',
    'ownerUpgrade.phase',
    'ownerUpgrade.runId',
    'ownerUpgrade.holder',
    'ownerUpgrade.startupCutoverPlannedReadyBudgets',
    'ownerUpgrade.startupCutoverPlannedTotalBudgets',
    ...P1_JOBS.flatMap(job => [
      `ownerUpgrade.image.${job.key}`,
      `ownerUpgrade.deployment.${job.key}.uid`,
      `ownerUpgrade.deployment.${job.key}.replicas`,
      `ownerUpgrade.deployment.${job.key}.originalTemplateSha256`,
    ]),
  ]);
  if (!stateData || typeof stateData !== 'object' || Array.isArray(stateData)) {
    throw new Error('Same-original recorded resume requires recorded maintenance state.');
  }
  for (const key of ROLL_FORWARD_KEYS) {
    if (Object.hasOwn(stateData, key) && stateData[key] !== undefined) {
      throw new Error(`Same-original recorded resume cannot run with ${key} evidence.`);
    }
  }
  for (const key of Object.keys(stateData).filter(key => key.startsWith('ownerUpgrade.'))) {
    if (!allowedOwnerKeys.has(key) && stateData[key] !== undefined) {
      throw new Error(`Same-original recorded resume cannot run with later ${key} evidence.`);
    }
  }
  if (stateData['projectsConfig.consumeGuardPending'] !== 'true' ||
      stateData['projectsConfig.consumeGuardRequired'] !== 'true') {
    throw new Error(
      'Same-original recorded resume requires both Projects & Config consume-guard flags to be exactly true.',
    );
  }
  if (stateData['identityBroker.disableFenceRequired'] !== 'true') {
    throw new Error(
      'Same-original recorded resume requires the retained Identity Broker disable fence to equal true.',
    );
  }
  const operationId = coreOwnerOperationId(expected);
  const fields = {
    operationId: 'ownerUpgrade.operationId',
    candidateSha: 'ownerUpgrade.candidateSha',
    candidateTree: 'ownerUpgrade.candidateTree',
    target: 'ownerUpgrade.target',
    planSha256: 'ownerUpgrade.planSha256',
    finalSpecSha256: 'ownerUpgrade.finalSpecSha256',
  };
  for (const [field, key] of Object.entries(fields)) {
    if (stateData[key] !== (field === 'operationId' ? operationId : expected[field])) {
      throw new Error(`Recorded core owner upgrade does not match ${field} for same-original resume.`);
    }
  }
  if (stateData['ownerUpgrade.phase'] !== 'recorded') {
    throw new Error(
      `Same-original recorded resume requires ownerUpgrade.phase=recorded, found ${stateData['ownerUpgrade.phase'] ?? 'none'}.`,
    );
  }
  if (stateData['ownerUpgrade.finalImages'] !== JSON.stringify(expected.finalImages)) {
    throw new Error('Recorded core owner upgrade does not match final image digests for same-original resume.');
  }
  const plannedReadyBudgets =
    expected.startupCutoverCheck &&
    Object.hasOwn(expected.startupCutoverCheck, 'oldReadySeconds')
      ? `${expected.startupCutoverCheck.oldReadySeconds}->${expected.startupCutoverCheck.newReadySeconds}`
      : undefined;
  const recordedReadyBudgets =
    stateData['ownerUpgrade.startupCutoverPlannedReadyBudgets'];
  if (expected.startupCutoverCheck !== undefined &&
        recordedReadyBudgets !== plannedReadyBudgets ||
      recordedReadyBudgets !== undefined &&
        (typeof recordedReadyBudgets !== 'string' ||
         !/^[1-9]\d*->[1-9]\d*$/.test(recordedReadyBudgets))) {
    throw new Error('Recorded core owner upgrade does not match the planned Ready budget transition.');
  }
  const plannedTotalBudgets =
    expected.startupCutoverCheck &&
    Object.hasOwn(expected.startupCutoverCheck, 'oldTotalSeconds')
      ? `${expected.startupCutoverCheck.oldTotalSeconds}->${expected.startupCutoverCheck.newTotalSeconds}`
      : undefined;
  const recordedTotalBudgets =
    stateData['ownerUpgrade.startupCutoverPlannedTotalBudgets'];
  if (expected.startupCutoverCheck !== undefined &&
        recordedTotalBudgets !== plannedTotalBudgets ||
      recordedTotalBudgets !== undefined &&
        (typeof recordedTotalBudgets !== 'string' ||
         !/^[1-9]\d*->[1-9]\d*$/.test(recordedTotalBudgets))) {
    throw new Error('Recorded core owner upgrade does not match the planned Total budget transition.');
  }
  if (!Number.isFinite(parseStrictIsoTimestamp(stateData['ownerUpgrade.startedAt']))) {
    throw new Error('Recorded core owner upgrade has an invalid startedAt timestamp.');
  }
  const runId = stateData['ownerUpgrade.runId'];
  if (typeof runId !== 'string' || !runId ||
      stateData['ownerUpgrade.holder'] !== `${operationId}-${runId}`) {
    throw new Error('Recorded core owner upgrade holder does not match its original run ID.');
  }
  for (const job of P1_JOBS) {
    if (stateData[`ownerUpgrade.image.${job.key}`] !== expected.images[job.key]) {
      throw new Error(`Recorded core owner upgrade does not match ${job.key} image.`);
    }
    const uid = stateData[`ownerUpgrade.deployment.${job.key}.uid`];
    const replicas = stateData[`ownerUpgrade.deployment.${job.key}.replicas`];
    const originalTemplate = stateData[
      `ownerUpgrade.deployment.${job.key}.originalTemplateSha256`
    ];
    if (typeof uid !== 'string' || !GUID.test(uid) ||
        typeof replicas !== 'string' || !/^(?:1|[1-9]\d*)$/.test(replicas) ||
        typeof originalTemplate !== 'string' || !/^[0-9a-f]{64}$/.test(originalTemplate)) {
      throw new Error(`Recorded deployment/${job.key} identity, replicas, or template hash is invalid.`);
    }
  }
  return { operationId, runId, holder: stateData['ownerUpgrade.holder'] };
}

function readStrictItems(kubectl, args, description, options) {
  const result = kubectl(args, options);
  if (result.status !== 0) {
    throw new Error(`Could not inspect ${description}: ${redact((result.stderr || result.stdout || '').trim())}`);
  }
  let inventory;
  try { inventory = JSON.parse(result.stdout || ''); } catch {
    throw new Error(`Could not parse ${description}.`);
  }
  if (!inventory || !Array.isArray(inventory.items)) {
    throw new Error(`Could not read ${description} items array.`);
  }
  return inventory.items;
}

function verifyNoActiveOwnerWork(kubectl, scopes) {
  for (const scope of new Set(scopes.filter(Boolean))) {
    const jobs = readStrictItems(kubectl,
      ['get', 'jobs', '-l', `${RUN_LABEL}=${scope}`, '-o', 'json'], `Jobs for ${scope}`);
    for (const item of jobs) {
      if (!['Complete', 'Failed'].includes(jobState(item))) {
        throw new Error(`Active or unsettled Job ${item.metadata?.name ?? 'unknown'} exists for ${scope}.`);
      }
    }
    const pods = readStrictItems(kubectl,
      ['get', 'pods', '-l', `${RUN_LABEL}=${scope}`, '-o', 'json'], `Pods for ${scope}`);
    for (const pod of pods) {
      if (!['Succeeded', 'Failed'].includes(pod.status?.phase)) {
        throw new Error(`Active or unsettled Pod ${pod.metadata?.name ?? 'unknown'} exists for ${scope}.`);
      }
    }
  }
}

function yieldSettledOwnerLock(kubectl, {
  leaseHolder,
  leaseResourceVersion,
  ownerBinding,
  runId,
  previousHolder,
  now,
}) {
  const leaseRes = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
  const stateRes = kubectl(['get', 'configmap', STATE_NAME, '-o', 'json']);
  if (leaseRes.status !== 0 || stateRes.status !== 0) return false;

  let lease;
  let state;
  try {
    lease = JSON.parse(leaseRes.stdout || '{}');
    state = JSON.parse(stateRes.stdout || '{}');
  } catch {
    return false;
  }
  if (!lease || typeof lease !== 'object' || Array.isArray(lease) ||
      !state || typeof state !== 'object' || Array.isArray(state)) return false;
  const data = state.data;
  if (!data || typeof data !== 'object' || Array.isArray(data)) return false;
  const duration = Number(lease.spec?.leaseDurationSeconds);
  if (!lease.metadata?.resourceVersion ||
      lease.metadata.resourceVersion !== leaseResourceVersion ||
      lease.spec?.holderIdentity !== leaseHolder ||
      duration !== 3600 ||
      data['ownerUpgrade.operationId'] !== ownerBinding.operationId ||
      data['ownerUpgrade.holder'] !== leaseHolder ||
      !['migrations-settled', 'owners-ready'].includes(data['ownerUpgrade.phase'])) {
    return false;
  }

  try {
    for (const job of P1_JOBS) {
      const expectedName = `${job.jobName}-${ownerBinding.operationId}`;
      if (data[`ownerUpgrade.job.${job.key}`] !== expectedName ||
          data[`ownerUpgrade.completed.${job.key}`] !== 'true') {
        return false;
      }
      const jobRes = kubectl(['get', 'job', expectedName, '-o', 'json']);
      if (jobRes.status !== 0) return false;
      let jobDetail;
      try { jobDetail = JSON.parse(jobRes.stdout || ''); } catch { return false; }
      if (!jobDetail || typeof jobDetail !== 'object' || Array.isArray(jobDetail) ||
          jobState(jobDetail) !== 'Complete') {
        return false;
      }
    }
    verifyNoActiveOwnerWork(kubectl, [
      ownerBinding.operationId, leaseHolder, runId, previousHolder,
    ]);
  } catch {
    return false;
  }

  const expiredRenewTime = new Date(now.getTime() - (duration * 1000) - 1000)
    .toISOString().replace(/\.\d+Z$/, '.000000Z');
  const yielded = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
    { op: 'test', path: '/metadata/resourceVersion', value: lease.metadata.resourceVersion },
    { op: 'test', path: '/spec/holderIdentity', value: leaseHolder },
    { op: 'replace', path: '/spec/renewTime', value: expiredRenewTime },
  ])]);
  return yielded.status === 0;
}

function runIdFromHolder(holder, operationId) {
  return String(holder ?? '').startsWith(`${operationId}-`)
    ? String(holder).slice(operationId.length + 1) : undefined;
}

function verifySettledOwnerWorkAndProof(kubectl, {
  originalOperationId,
  successorOperationId,
  observedHolder,
  originalOwnerImages,
  committedPlan,
  expectedPlanSha256,
  stateData,
  extraScopes = [],
}) {
  const observedRunId = runIdFromHolder(observedHolder, originalOperationId);
  verifyNoActiveOwnerWork(kubectl, [
    originalOperationId, successorOperationId, observedHolder, observedRunId, ...extraScopes,
  ]);
  for (const job of P1_JOBS) {
    const expectedJobName = `${job.jobName}-${originalOperationId}`;
    if (stateData[`ownerUpgrade.job.${job.key}`] !== expectedJobName ||
        stateData[`ownerUpgrade.completed.${job.key}`] !== 'true') {
      throw new Error(`Original core owner upgrade ${originalOperationId} does not have settled ${job.key} Job evidence.`);
    }
    const jobRes = kubectl(['get', 'job', expectedJobName, '-o', 'json']);
    if (jobRes.status !== 0) {
      throw new Error(`Retained Job ${expectedJobName} is missing: ${redact((jobRes.stderr || jobRes.stdout || '').trim())}`);
    }
    let jobObj;
    try { jobObj = JSON.parse(jobRes.stdout || '{}'); } catch { jobObj = {}; }
    if (jobObj.metadata?.labels?.[RUN_LABEL] !== originalOperationId ||
        jobObj.spec?.template?.spec?.containers?.[0]?.image !== originalOwnerImages[job.key] ||
        jobState(jobObj) !== 'Complete') {
      throw new Error(`Retained Job ${expectedJobName} does not match the settled original ${job.key} operation.`);
    }
    const logsRes = kubectl(['logs', `job/${expectedJobName}`, '--tail=-1']);
    if (logsRes.status !== 0) {
      throw new Error(`Could not read logs for retained Job ${expectedJobName}.`);
    }
    verifyGrantsMarker(logsRes.stdout ?? '', {
      service: job.key,
      schema: job.schema,
      versions: committedPlan[job.planVersions],
      planSha256: expectedPlanSha256,
    });
  }
}

function verifySuccessorStateEvidence(stateData, ownerBinding, committedPlan) {
  const phase = stateData['ownerUpgrade.phase'];
  if (phase === 'closed') {
    throw new Error(`Core owner upgrade ${ownerBinding.operationId} is already closed.`);
  }
  if (!['migrations-settled', 'owners-ready'].includes(phase)) {
    throw new Error(
      `Successor core owner upgrade requires a settled original operation (phase migrations-settled or owners-ready), ` +
      `found ${phase ?? 'none'}.`,
    );
  }
  const originalFields = {
    operationId: 'ownerUpgrade.operationId',
    originalSha: 'ownerUpgrade.candidateSha',
    originalTree: 'ownerUpgrade.candidateTree',
    target: 'ownerUpgrade.target',
    planSha256: 'ownerUpgrade.planSha256',
    originalFinalSpecSha256: 'ownerUpgrade.finalSpecSha256',
  };
  for (const [field, key] of Object.entries(originalFields)) {
    if (stateData[key] !== ownerBinding[field]) {
      throw new Error(`Recorded core owner upgrade does not match original ${field}.`);
    }
  }
  if (stateData['ownerUpgrade.finalImages'] !== JSON.stringify(ownerBinding.originalImages)) {
    throw new Error('Recorded core owner upgrade does not match original final image digests.');
  }
  for (const job of P1_JOBS) {
    if (stateData[`ownerUpgrade.image.${job.key}`] !== ownerBinding.originalOwnerImages[job.key]) {
      throw new Error(`Recorded core owner upgrade does not match original ${job.key} image.`);
    }
    const expectedSchema = String(Math.max(...committedPlan[job.planVersions]));
    if (stateData[`${job.key}.schema`] !== expectedSchema) {
      throw new Error(`Recorded ${job.key} schema (${stateData[`${job.key}.schema`] ?? 'missing'}) does not match reviewed plan (${expectedSchema}).`);
    }
    if (!stateData[`ownerUpgrade.deployment.${job.key}.uid`] ||
        !/^\d+$/.test(stateData[`ownerUpgrade.deployment.${job.key}.replicas`] ?? '')) {
      throw new Error(`Recorded deployment/${job.key} UID or original replicas are missing.`);
    }
  }
  const staleSuccessor = isStaleSuccessorBinding(stateData);
  const boundSuccessor = staleSuccessor ? undefined : stateData['ownerUpgrade.successorOperationId'];
  if (ownerBinding.requireBoundSuccessor) {
    if (phase !== 'owners-ready') {
      throw new Error(
        `Stopped-Broker successor recovery requires ownerUpgrade.phase=owners-ready, found ${phase ?? 'none'}.`,
      );
    }
    if (stateData['identityBroker.disableFenceRequired'] !== 'true') {
      throw new Error(
        'Stopped-Broker successor recovery requires identityBroker.disableFenceRequired=true.',
      );
    }
    if (!boundSuccessor) {
      throw new Error(
        `Stopped-Broker successor recovery requires an existing bound successor (${ownerBinding.successorOperationId}).`,
      );
    }
  }
  if (!boundSuccessor && hasPartialSuccessorBindingWithoutId(stateData)) {
    throw new Error('Incomplete or malformed successor binding in maintenance state.');
  }
  if (ownerBinding.replaceFailedSuccessor) {
    if (phase !== 'migrations-settled') {
      throw new Error(
        `Failed successor replacement requires ownerUpgrade.phase=migrations-settled, found ${phase ?? 'none'}.`,
      );
    }
    if (OWNER_CLOSURE_KEYS.some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined)) {
      throw new Error('Failed successor replacement cannot run when ownerUpgrade closure keys are present.');
    }
    if (staleSuccessor) {
      throw new Error('Failed successor replacement cannot run on a stale successor binding.');
    }
    if (!boundSuccessor) {
      throw new Error('Failed successor replacement requires an existing bound successor.');
    }
    const failed = ownerBinding.replaceFailedSuccessor.ownerUpgrade;
    if (boundSuccessor !== failed.successorOperationId ||
        stateData['ownerUpgrade.successorSha'] !== failed.candidateSha ||
        stateData['ownerUpgrade.successorTree'] !== failed.candidateTree ||
        stateData['ownerUpgrade.successorImages'] !== JSON.stringify(failed.images) ||
        stateData['ownerUpgrade.successorFinalImages'] !== JSON.stringify(failed.finalImages) ||
        stateData['ownerUpgrade.successorFinalSpecSha256'] !== failed.finalSpecSha256 ||
        stateData['ownerUpgrade.holder'] !== failed.leaseHolder ||
        !Number.isFinite(parseStrictIsoTimestamp(stateData['ownerUpgrade.successorBoundAt']))) {
      throw new Error(
        `Failed successor receipt (${failed.successorOperationId}) does not match the recorded bound successor state.`,
      );
    }
    return;
  }
  if (boundSuccessor) {
    if (boundSuccessor !== ownerBinding.successorOperationId ||
        stateData['ownerUpgrade.successorSha'] !== ownerBinding.candidateSha ||
        stateData['ownerUpgrade.successorTree'] !== ownerBinding.candidateTree ||
        stateData['ownerUpgrade.successorImages'] !== JSON.stringify(ownerBinding.images) ||
        stateData['ownerUpgrade.successorFinalImages'] !== JSON.stringify(ownerBinding.finalImages) ||
        stateData['ownerUpgrade.successorFinalSpecSha256'] !== ownerBinding.finalSpecSha256) {
      throw new Error(
        `Core owner upgrade ${ownerBinding.operationId} is already bound to successor ${boundSuccessor}; ` +
        'retry with that exact successor.',
      );
    }
  }
}

function verifySameOriginalFinalHandoffState(stateData, ownerBinding, committedPlan, expectedHolder) {
  const phase = stateData['ownerUpgrade.phase'];
  if (phase !== 'owners-ready') {
    throw new Error(
      `Same-original final handoff requires ownerUpgrade.phase=owners-ready, found ${phase ?? 'none'}.`,
    );
  }
  if (stateData['identityBroker.disableFenceRequired'] !== 'true') {
    throw new Error('Same-original final handoff requires identityBroker.disableFenceRequired=true.');
  }
  if (stateData['ownerUpgrade.successorOperationId'] || hasPartialSuccessorBindingWithoutId(stateData)) {
    throw new Error('Same-original final handoff cannot run when a successor binding is present.');
  }
  if (['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree', 'ownerUpgrade.refusalReason']
      .some(key => Object.hasOwn(stateData, key) && stateData[key] !== undefined)) {
    throw new Error('Same-original final handoff cannot run on a closed or refused core owner upgrade.');
  }
  const fields = {
    operationId: 'ownerUpgrade.operationId',
    candidateSha: 'ownerUpgrade.candidateSha',
    candidateTree: 'ownerUpgrade.candidateTree',
    target: 'ownerUpgrade.target',
    planSha256: 'ownerUpgrade.planSha256',
    finalSpecSha256: 'ownerUpgrade.finalSpecSha256',
  };
  for (const [field, key] of Object.entries(fields)) {
    if (stateData[key] !== ownerBinding[field]) {
      throw new Error(`Recorded core owner upgrade does not match ${field} for same-original final handoff.`);
    }
  }
  if (stateData['ownerUpgrade.finalImages'] !== JSON.stringify(ownerBinding.finalImages)) {
    throw new Error('Recorded core owner upgrade does not match final image digests for same-original final handoff.');
  }
  if (expectedHolder !== undefined && stateData['ownerUpgrade.holder'] !== expectedHolder) {
    throw new Error(
      `Recorded core owner upgrade holder (${stateData['ownerUpgrade.holder'] ?? 'none'}) does not match ` +
      `the expired lease holder (${expectedHolder}).`,
    );
  }
  for (const job of P1_JOBS) {
    if (stateData[`ownerUpgrade.image.${job.key}`] !== ownerBinding.images[job.key]) {
      throw new Error(`Recorded core owner upgrade does not match ${job.key} image for same-original final handoff.`);
    }
    const expectedSchema = String(Math.max(...committedPlan[job.planVersions]));
    if (stateData[`${job.key}.schema`] !== expectedSchema) {
      throw new Error(
        `Recorded ${job.key} schema (${stateData[`${job.key}.schema`] ?? 'missing'}) does not match reviewed plan (${expectedSchema}).`,
      );
    }
    if (!stateData[`ownerUpgrade.deployment.${job.key}.uid`] ||
        !/^\d+$/.test(stateData[`ownerUpgrade.deployment.${job.key}.replicas`] ?? '')) {
      throw new Error(`Recorded deployment/${job.key} UID or original replicas are missing.`);
    }
  }
}

const HISTORICAL_MIGRATION_JOB_NAME =
  /^(?:identity-broker-migration|environment-migration|orchestrator-migration|events-and-sessions-migration|projects-config-migration|projects-config-credential-settlement)-/;

function isSameOriginalOperationHolder(holder, operationId) {
  return typeof holder === 'string' &&
    typeof operationId === 'string' &&
    operationId.length > 0 &&
    holder.startsWith(`${operationId}-`) &&
    holder.length > operationId.length + 1;
}

function verifyNoActiveManagedMigrations(kubectl) {
  const allJobs = readStrictItems(kubectl, ['get', 'jobs', '-o', 'json'], 'namespace migration Jobs')
    .filter(job =>
      HISTORICAL_MIGRATION_JOB_NAME.test(job.metadata?.name ?? '') ||
      Boolean(job.metadata?.labels?.['agentweaver.io/migration']) ||
      Boolean(job.metadata?.labels?.[RUN_LABEL]));
  for (const job of allJobs) {
    if (!['Complete', 'Failed'].includes(jobState(job))) {
      throw new Error(`Active or unsettled managed migration Job ${job.metadata?.name ?? 'unknown'} exists in the namespace.`);
    }
  }
  const allPods = readStrictItems(kubectl, ['get', 'pods', '-o', 'json'], 'namespace migration Pods')
    .filter(pod =>
      HISTORICAL_MIGRATION_JOB_NAME.test(pod.metadata?.labels?.['job-name'] ?? '') ||
      Boolean(pod.metadata?.labels?.['agentweaver.io/migration']) ||
      Boolean(pod.metadata?.labels?.[RUN_LABEL]));
  for (const pod of allPods) {
    if (!['Succeeded', 'Failed'].includes(pod.status?.phase)) {
      throw new Error(`Active or unsettled managed migration Pod ${pod.metadata?.name ?? 'unknown'} exists in the namespace.`);
    }
  }
}

function verifySettledOwnerDeploymentsMatch(kubectl, stateData, ownerBinding) {
  for (const job of P1_JOBS) {
    const live = readOwnerDeployment(kubectl, job.key);
    const expectedUid = stateData[`ownerUpgrade.deployment.${job.key}.uid`];
    const expectedReplicas = Number(stateData[`ownerUpgrade.deployment.${job.key}.replicas`]);
    const container = live.spec?.template?.spec?.containers?.find(item => item.name === job.key);
    if (live.metadata?.uid !== expectedUid ||
        live.spec?.replicas !== expectedReplicas ||
        container?.image !== ownerBinding.images[job.key]) {
      throw new Error(
        `Core owner deployment/${job.key} does not match the settled original UID, replicas, or image.`,
      );
    }
    if (expectedReplicas === 0) {
      if (readOwnerPods(kubectl, job.key).length !== 0) {
        throw new Error(`Core owner deployment/${job.key} has active pods at 0 replicas.`);
      }
    } else {
      const generation = live.metadata?.generation;
      const observedGeneration = live.status?.observedGeneration;
      const readyReplicas = Number(live.status?.readyReplicas ?? 0);
      const availableReplicas = Number(live.status?.availableReplicas ?? 0);
      const updatedReplicas = Number(live.status?.updatedReplicas ?? 0);
      if ((generation !== undefined && observedGeneration !== generation) ||
          readyReplicas < expectedReplicas ||
          availableReplicas < expectedReplicas ||
          updatedReplicas < expectedReplicas) {
        throw new Error(
          `Core owner deployment/${job.key} is not ready (${readyReplicas}/${expectedReplicas} ready).`,
        );
      }
    }
  }
}

function verifyStoppedWorkloadForFinalHandoff(kubectl, name, guard) {
  const res = kubectl(['get', 'deployment', name, '-o', 'json']);
  if (res.status !== 0) {
    throw new Error(`Same-original final handoff could not read deployment/${name}: ${redact((res.stderr || res.stdout || '').trim())}`);
  }
  let dep;
  try { dep = JSON.parse(res.stdout || ''); } catch { dep = undefined; }
  const restore = dep?.metadata?.annotations?.['agentweaver.io/local-deploy-restore-replicas'];
  if (!dep?.metadata?.uid ||
      !dep?.metadata?.resourceVersion ||
      dep.spec?.replicas !== 0 ||
      typeof restore !== 'string' || !/^(?:0|[1-9]\d*)$/.test(restore)) {
    throw new Error(
      `Same-original final handoff requires stopped deployment/${name} at 0 replicas with a valid restore annotation.`,
    );
  }
  if (guard && (dep.metadata.uid !== guard.uid ||
      dep.metadata.resourceVersion !== guard.resourceVersion ||
      restore !== guard.restoreReplicas)) {
    throw new Error(
      `Stopped deployment/${name} drifted after preflight during same-original final handoff.`,
    );
  }
}

function verifyRecordedOwnerDeploymentsMatch(kubectl, stateData) {
  for (const job of P1_JOBS) {
    const live = readOwnerDeployment(kubectl, job.key);
    if (live.metadata.uid !== stateData[`ownerUpgrade.deployment.${job.key}.uid`] ||
        live.spec.replicas !== Number(stateData[`ownerUpgrade.deployment.${job.key}.replicas`]) ||
        templateSha256(live) !==
          stateData[`ownerUpgrade.deployment.${job.key}.originalTemplateSha256`]) {
      throw new Error(
        `deployment/${job.key} no longer matches its recorded original UID, replicas, and template.`,
      );
    }
    isDeploymentHealthyAtObservedGeneration(live, job.key);
  }
}

function isDeploymentHealthyAtObservedGeneration(deployment, name) {
  const replicas = deployment.spec?.replicas;
  const generation = deployment.metadata?.generation;
  if (!Number.isInteger(generation) || generation <= 0 || deployment.status?.observedGeneration !== generation) {
    throw new Error(`Deployment ${name} does not have a current observedGeneration.`);
  }
  const conditions = Array.isArray(deployment.status?.conditions) ? deployment.status.conditions : [];
  if (conditions.some(c => c.type === 'Progressing' && c.status === 'False' && c.reason === 'ProgressDeadlineExceeded')) {
    throw new Error(`Deployment ${name} is in ProgressDeadlineExceeded.`);
  }
  if (deployment.status?.updatedReplicas !== replicas ||
      deployment.status?.readyReplicas !== replicas ||
      deployment.status?.availableReplicas !== replicas ||
      !conditions.some(c => c.type === 'Available' && c.status === 'True')) {
    throw new Error(`Deployment ${name} is not ready.`);
  }
}

const PROJECTS_CONSUME_GUARD_JOB_PREFIXES = [
  'projects-config-migration-',
  'projects-config-credential-settlement-',
];

const PROJECTS_CONSUME_GUARD_FRESH_JOB_PREFIXES = [
  ...PROJECTS_CONSUME_GUARD_JOB_PREFIXES,
  'projects-config-paira-',
];

const PROJECTS_INVENTORY_LABEL_KEYS = [
  'agentweaver.io/migration',
  'agentweaver.io/service',
  'agentweaver.io/workload',
  'app.kubernetes.io/name',
  'job-name',
  'batch.kubernetes.io/job-name',
];

function projectClassificationLabels(labels, entryDescription, { strictValues = false } = {}) {
  if (labels === undefined) return undefined;
  if (labels === null || typeof labels !== 'object' || Array.isArray(labels)) {
    throw new Error(`Malformed labels on ${entryDescription}.`);
  }
  const projected = {};
  for (const key of PROJECTS_INVENTORY_LABEL_KEYS) {
    if (labels[key] !== undefined) {
      if (strictValues && (typeof labels[key] !== 'string' || !labels[key].trim())) {
        throw new Error(`Malformed label ${key} on ${entryDescription}.`);
      }
      projected[key] = labels[key];
    }
  }
  return projected;
}

function isValidKubernetesListEnvelope(inventory, expectedApiVersion, expectedKind) {
  if (!inventory || typeof inventory !== 'object' || Array.isArray(inventory) || !Array.isArray(inventory.items)) {
    return false;
  }
  return (inventory.apiVersion === expectedApiVersion && inventory.kind === expectedKind) ||
    (inventory.apiVersion === 'v1' && inventory.kind === 'List');
}

function projectNamespaceJobInventory(inventory, { strictValidation = false } = {}) {
  if (!inventory || typeof inventory !== 'object' || Array.isArray(inventory) || !Array.isArray(inventory.items)) {
    throw new Error('Could not read namespace Jobs items array.');
  }
  if (strictValidation && !isValidKubernetesListEnvelope(inventory, 'batch/v1', 'JobList')) {
    throw new Error('Could not read namespace Jobs List/JobList envelope.');
  }
  return {
    ...(strictValidation ? { apiVersion: inventory.apiVersion, kind: inventory.kind } : {}),
    items: inventory.items.map(item => {
      const name = item?.metadata?.name;
      if (typeof name !== 'string' || !name.trim()) {
        throw new Error('Could not identify Job entry in namespace Jobs inventory.');
      }
      const labels = projectClassificationLabels(
        item.metadata.labels,
        `Job ${name} in namespace Jobs inventory`,
        { strictValues: strictValidation },
      );
      const status = item.status;
      if (status !== undefined && (status === null || typeof status !== 'object' || Array.isArray(status))) {
        throw new Error(`Malformed status on Job ${name} in namespace Jobs inventory.`);
      }
      if (strictValidation && status) {
        if (status.active !== undefined && (!Number.isSafeInteger(status.active) || status.active < 0)) {
          throw new Error(`Malformed status.active on Job ${name} in namespace Jobs inventory.`);
        }
        if (status.startTime !== undefined && (typeof status.startTime !== 'string' || !status.startTime.trim())) {
          throw new Error(`Malformed status.startTime on Job ${name} in namespace Jobs inventory.`);
        }
      }
      if (status?.conditions !== undefined) {
        if (!Array.isArray(status.conditions)) {
          throw new Error(`Malformed conditions on Job ${name} in namespace Jobs inventory.`);
        }
        if (strictValidation) {
          for (const c of status.conditions) {
            if (!c || typeof c !== 'object' || Array.isArray(c) ||
                typeof c.type !== 'string' || !c.type.trim() ||
                !['True', 'False', 'Unknown'].includes(c.status)) {
              throw new Error(`Malformed conditions on Job ${name} in namespace Jobs inventory.`);
            }
          }
          const hasCompleteTrue = status.conditions.some(c => c.type === 'Complete' && c.status === 'True');
          const hasFailedTrue = status.conditions.some(c => c.type === 'Failed' && c.status === 'True');
          if (hasCompleteTrue && hasFailedTrue) {
            throw new Error(`Contradictory terminal conditions on Job ${name} in namespace Jobs inventory.`);
          }
          if ((status.active ?? 0) > 0 && (hasCompleteTrue || hasFailedTrue)) {
            throw new Error(`Contradictory active and terminal status on Job ${name} in namespace Jobs inventory.`);
          }
        }
      }
      return {
        metadata: {
          name,
          ...(labels ? { labels } : {}),
        },
        ...(status ? {
          status: {
            ...(status.active !== undefined ? { active: status.active } : {}),
            ...(status.startTime !== undefined ? { startTime: status.startTime } : {}),
            ...(status.conditions !== undefined ? {
              conditions: status.conditions.map(c => (c && typeof c === 'object' ? { type: c.type, status: c.status } : c)),
            } : {}),
          },
        } : {}),
      };
    }),
  };
}

function projectNamespacePodInventory(inventory, { strictValidation = false } = {}) {
  if (!inventory || typeof inventory !== 'object' || Array.isArray(inventory) || !Array.isArray(inventory.items)) {
    throw new Error('Could not read namespace Pods items array.');
  }
  if (strictValidation && !isValidKubernetesListEnvelope(inventory, 'v1', 'PodList')) {
    throw new Error('Could not read namespace Pods List/PodList envelope.');
  }
  return {
    ...(strictValidation ? { apiVersion: inventory.apiVersion, kind: inventory.kind } : {}),
    items: inventory.items.map(pod => {
      const name = pod?.metadata?.name;
      if (typeof name !== 'string' || !name.trim()) {
        throw new Error('Could not identify Pod entry in namespace Pods inventory.');
      }
      const labels = projectClassificationLabels(
        pod.metadata.labels,
        `Pod ${name} in namespace Pods inventory`,
        { strictValues: strictValidation },
      );
      const ownerRefs = pod.metadata.ownerReferences;
      if (ownerRefs !== undefined) {
        if (!Array.isArray(ownerRefs)) {
          throw new Error(`Malformed ownerReferences on Pod ${name} in namespace Pods inventory.`);
        }
        if (strictValidation) {
          for (const ref of ownerRefs) {
            if (!ref || typeof ref !== 'object' || Array.isArray(ref) ||
                typeof ref.kind !== 'string' || !ref.kind.trim() ||
                typeof ref.name !== 'string' || !ref.name.trim()) {
              throw new Error(`Malformed ownerReferences on Pod ${name} in namespace Pods inventory.`);
            }
          }
        }
      }
      const status = pod.status;
      if (status !== undefined && (status === null || typeof status !== 'object' || Array.isArray(status))) {
        throw new Error(`Malformed status on Pod ${name} in namespace Pods inventory.`);
      }
      if (strictValidation && status?.phase !== undefined && (typeof status.phase !== 'string' || !status.phase.trim())) {
        throw new Error(`Malformed status on Pod ${name} in namespace Pods inventory.`);
      }
      return {
        metadata: {
          name,
          ...(labels ? { labels } : {}),
          ...(ownerRefs ? {
            ownerReferences: ownerRefs.map(ref => (ref && typeof ref === 'object' ? { kind: ref.kind, name: ref.name } : ref)),
          } : {}),
        },
        ...(status ? { status: { phase: status.phase } } : {}),
      };
    }),
  };
}

function readStrictProjectedInventory(kubectl, args, description, projector) {
  const result = kubectl(args, {
    projectJson: projector,
    preserveProjectedJson: true,
  });
  if (result.status !== 0) {
    throw new Error(`Could not inspect ${description}: ${redact((result.stderr || result.stdout || '').trim())}`);
  }
  let inventory;
  try { inventory = JSON.parse(result.stdout || ''); } catch {
    throw new Error(`Could not parse ${description}.`);
  }
  return projector(inventory).items;
}

function verifyNoActiveProjectsConsumeGuardWork(kubectl, {
  strictValidation = false,
  jobPrefixes = PROJECTS_CONSUME_GUARD_JOB_PREFIXES,
  formatJobError = name => `Cannot replace a failed successor while Projects & Config Job ${name} is active or unsettled.`,
  formatPodError = name => `Cannot replace a failed successor while Projects & Config Pod ${name} is active or unsettled.`,
} = {}) {
  const jobs = strictValidation
    ? readStrictProjectedInventory(
      kubectl,
      ['get', 'jobs', '-o', 'json'],
      'namespace Jobs',
      inventory => projectNamespaceJobInventory(inventory, { strictValidation: true }),
    )
    : readStrictItems(kubectl, ['get', 'jobs', '-o', 'json'], 'namespace Jobs', {
      projectJson: projectNamespaceJobInventory,
      preserveProjectedJson: true,
    });
  for (const item of jobs) {
    const name = item?.metadata?.name;
    if (typeof name !== 'string' || !name.trim()) {
      throw new Error('Could not identify Job entry in namespace Jobs inventory.');
    }
    const labels = item.metadata.labels;
    if (labels !== undefined && (labels === null || typeof labels !== 'object' || Array.isArray(labels))) {
      throw new Error(`Malformed labels on Job ${name} in namespace Jobs inventory.`);
    }
    const isProjectsJob =
      jobPrefixes.some(prefix => name.startsWith(prefix)) ||
      labels?.['agentweaver.io/migration'] === 'projects-config';
    if (!isProjectsJob) continue;
    if (!['Complete', 'Failed'].includes(jobState(item))) {
      throw new Error(formatJobError(name));
    }
  }
  const pods = strictValidation
    ? readStrictProjectedInventory(
      kubectl,
      ['get', 'pods', '-o', 'json'],
      'namespace Pods',
      inventory => projectNamespacePodInventory(inventory, { strictValidation: true }),
    )
    : readStrictItems(kubectl, ['get', 'pods', '-o', 'json'], 'namespace Pods', {
      projectJson: projectNamespacePodInventory,
      preserveProjectedJson: true,
    });
  for (const pod of pods) {
    const name = pod?.metadata?.name;
    if (typeof name !== 'string' || !name.trim()) {
      throw new Error('Could not identify Pod entry in namespace Pods inventory.');
    }
    const labels = pod.metadata.labels;
    if (labels !== undefined && (labels === null || typeof labels !== 'object' || Array.isArray(labels))) {
      throw new Error(`Malformed labels on Pod ${name} in namespace Pods inventory.`);
    }
    const ownerRefs = pod.metadata.ownerReferences;
    if (ownerRefs !== undefined && !Array.isArray(ownerRefs)) {
      throw new Error(`Malformed ownerReferences on Pod ${name} in namespace Pods inventory.`);
    }
    const jobNames = [];
    if (typeof labels?.['job-name'] === 'string' && labels['job-name'].trim()) {
      jobNames.push(labels['job-name'].trim());
    }
    if (typeof labels?.['batch.kubernetes.io/job-name'] === 'string' && labels['batch.kubernetes.io/job-name'].trim()) {
      jobNames.push(labels['batch.kubernetes.io/job-name'].trim());
    }
    for (const ref of ownerRefs ?? []) {
      if (ref?.kind === 'Job' && typeof ref?.name === 'string' && ref.name.trim()) {
        jobNames.push(ref.name.trim());
      }
    }
    const hasJobLink = jobNames.length > 0;
    const hasProjectsJobName = jobNames.some(jobName =>
      jobPrefixes.some(prefix => jobName.startsWith(prefix)));
    const hasProjectsLabel =
      labels?.['agentweaver.io/migration'] === 'projects-config' ||
      labels?.['agentweaver.io/service'] === 'projects-config' ||
      labels?.['agentweaver.io/workload'] === 'projects-config' ||
      labels?.['app.kubernetes.io/name'] === 'projects-config';
    const isProjectsJobPod =
      (hasJobLink && (hasProjectsLabel || hasProjectsJobName)) ||
      labels?.['agentweaver.io/migration'] === 'projects-config';
    if (!isProjectsJobPod) continue;
    if (!['Succeeded', 'Failed'].includes(pod.status?.phase)) {
      throw new Error(formatPodError(name));
    }
  }
}

export function verifyNoActiveFreshProjectsConsumeGuardWork(kubectl) {
  return verifyNoActiveProjectsConsumeGuardWork(kubectl, {
    strictValidation: true,
    jobPrefixes: PROJECTS_CONSUME_GUARD_FRESH_JOB_PREFIXES,
    formatJobError: name =>
      `Cannot start a fresh core owner upgrade while Projects & Config Job ${name} is active or unsettled.`,
    formatPodError: name =>
      `Cannot start a fresh core owner upgrade while Projects & Config Pod ${name} is active or unsettled.`,
  });
}

function verifyFailedSuccessorClusterState(kubectl, stateData, ownerBinding) {
  const consumeGuardPending = stateData['projectsConfig.consumeGuardPending'] === 'true';
  const consumeGuardRequired = stateData['projectsConfig.consumeGuardRequired'] === 'true';
  if (consumeGuardPending) {
    if (!consumeGuardRequired) {
      throw new Error(
        'Cannot replace a failed successor while projectsConfig.consumeGuardPending is active without projectsConfig.consumeGuardRequired=true.',
      );
    }
    verifyNoActiveProjectsConsumeGuardWork(kubectl);
  }
  const failedImages = ownerBinding.replaceFailedSuccessor.ownerUpgrade.images;
  const validatedOwnerDeployments = {};
  for (const job of P1_JOBS) {
    const live = readOwnerDeployment(kubectl, job.key);
    const expectedUid = stateData[`ownerUpgrade.deployment.${job.key}.uid`];
    const expectedReplicas = Number(stateData[`ownerUpgrade.deployment.${job.key}.replicas`]);
    if (live.metadata.uid !== expectedUid) {
      throw new Error(`Deployment ${job.key} UID (${live.metadata.uid}) does not match recorded ${expectedUid}.`);
    }
    if (live.spec.replicas !== expectedReplicas) {
      throw new Error(`Deployment ${job.key} replicas (${live.spec.replicas}) does not match recorded ${expectedReplicas}.`);
    }
    const container = live.spec?.template?.spec?.containers?.find(c => c.name === job.key);
    if (container?.image !== failedImages[job.key]) {
      throw new Error(`Deployment ${job.key} image (${container?.image ?? 'missing'}) does not match failed successor image (${failedImages[job.key]}).`);
    }
    if (job.key === 'environment') {
      const generation = live.metadata?.generation;
      if (!Number.isInteger(generation) || generation <= 0 || live.status?.observedGeneration !== generation) {
        throw new Error('Deployment environment does not have a current observedGeneration for its failed successor state.');
      }
      const conditions = Array.isArray(live.status?.conditions) ? live.status.conditions : [];
      const hasDeadlineExceeded = conditions.some(c =>
        c.type === 'Progressing' && c.status === 'False' && c.reason === 'ProgressDeadlineExceeded');
      if (!hasDeadlineExceeded) {
        throw new Error('Deployment environment does not show observed ProgressDeadlineExceeded readiness failure.');
      }
    } else {
      isDeploymentHealthyAtObservedGeneration(live, job.key);
    }
    validatedOwnerDeployments[job.key] = {
      uid: live.metadata.uid,
      resourceVersion: live.metadata.resourceVersion,
    };
  }
  for (const name of ['projects-config', 'identity-broker']) {
    const dep = readOwnerDeployment(kubectl, name);
    if (dep.spec.replicas <= 0) {
      throw new Error(`Deployment ${name} must have positive replicas and no active cutover.`);
    }
    if (dep.metadata?.annotations?.['agentweaver.io/local-deploy-restore-replicas'] !== undefined) {
      throw new Error(`Deployment ${name} has an active cutover restore-replicas annotation.`);
    }
    isDeploymentHealthyAtObservedGeneration(dep, name);
  }
  return validatedOwnerDeployments;
}

function verifySuccessorRollForwardRecord(stateData, ownerBinding, expectedPlanSha256) {
  const originalRunId = stateData['ownerUpgrade.runId'];
  if (typeof originalRunId !== 'string' || !originalRunId || stateData['rollForward.runId'] !== originalRunId) {
    throw new Error(
      `Roll-forward runId (${stateData['rollForward.runId'] ?? 'missing'}) does not match original ownerUpgrade.runId (${originalRunId ?? 'missing'}).`,
    );
  }
  if (stateData['rollForward.planSha256'] !== expectedPlanSha256) {
    throw new Error(
      `Roll-forward planSha256 (${stateData['rollForward.planSha256'] ?? 'missing'}) does not match reviewed plan (${expectedPlanSha256}).`,
    );
  }
  const since = stateData['rollForward.since'];
  const timestamp = typeof since === 'string' ? Date.parse(since) : NaN;
  if (!Number.isFinite(timestamp) || new Date(timestamp).toISOString() !== since) {
    throw new Error(`Roll-forward since (${since ?? 'missing'}) is not a valid ISO timestamp.`);
  }
  for (const job of P1_JOBS) {
    const expected = ownerBinding.originalOwnerImages[job.key];
    if (stateData[`rollForward.${job.key}`] !== expected) {
      throw new Error(
        `Roll-forward ${job.key} (${stateData[`rollForward.${job.key}`] ?? 'missing'}) does not match original image (${expected}).`,
      );
    }
  }
  if (Object.hasOwn(stateData, 'rollForward.environmentPriorReplicas')) {
    const envPrior = stateData['rollForward.environmentPriorReplicas'];
    const originalEnvReplicas = stateData['ownerUpgrade.deployment.environment.replicas'];
    if (typeof envPrior !== 'string' || !CANONICAL_REPLICAS.test(envPrior) || envPrior !== originalEnvReplicas) {
      throw new Error(
        `Roll-forward environmentPriorReplicas (${envPrior ?? 'missing'}) does not match original replicas (${originalEnvReplicas ?? 'missing'}).`,
      );
    }
  }
}

function checkAppImages(kubectl, options) {
  return P1_JOBS.map(job => {
    const expected = imageReference(job.component, options[job.digestOption]);
    const result = kubectl(['get', 'deployment', job.key, '-o',
      `jsonpath={.spec.template.spec.containers[?(@.name=="${job.key}")].image}`]);
    if (result.status !== 0 && !/NotFound/i.test(result.stderr))
      throw new Error(`Could not read Deployment ${job.key}: ${result.stderr}`);
    const running = result.status === 0 ? result.stdout.trim() || undefined : undefined;
    if (result.status === 0 && !running)
      throw new Error(`Could not read Deployment ${job.key} image.`);
    // A missing Deployment has no pods whose readiness a schema move could break.
    const status = running === undefined ? 'absent' : running === expected ? 'match' : 'mismatch';
    return { deployment: job.key, component: job.component, expected, running, status };
  });
}

/** Rejects an old or unknown owner pod before the terminal cleanup guard is enabled. */
export function requireGuardAwareOwnerPods(pods, workload, expectedImage) {
  if (!Array.isArray(pods?.items))
    throw new Error(`Could not verify ${workload} pods before Core 047.`);
  for (const pod of pods.items) {
    if (['Succeeded', 'Failed'].includes(pod.status?.phase)) continue;
    const containers = pod.spec?.containers?.filter(container => container.name === workload) ?? [];
    if (containers.length !== 1 || containers[0].image !== expectedImage) {
      throw new Error(`Drain the older ${workload} pod ${pod.metadata?.name ?? '(unknown)'} ` +
        'and deploy the reviewed image before Core 047.');
    }
  }
}

/**
 * Reads the schema range a service accepts from its migrator source. A schema version is the
 * highest applied migration of that service. The readiness check rejects any version outside its
 * `NOT IN (...)` list, so the highest listed version is the most the image accepts. It also
 * requires each version it checks with `WHERE version = N)`, except versions it also accepts as
 * absent (`= 0`), such as Orchestrator 032, 033, and 035. Migration catalogs are explicit and may
 * contain gaps; an absent version is never inferred from the numeric range. The highest required
 * version is the least the image accepts. The supported version set is retained alongside its
 * bounds so deployment ordering cannot mistake a skipped migration for a compatible schema.
 * Returns undefined when the source does not have that shape, so an unexpected file never produces
 * a guessed range.
 */
export function schemaRangeFromSource(source, component) {
  const owner = OWNER_SOURCES[component];
  if (!owner || typeof source !== 'string') return undefined;
  if (component === 'Agentweaver.Environment') {
    // EF migration IDs map to ordered numeric versions, and startup rejects pending migrations.
    const current = source.match(/private const int CurrentSchemaVersion = (\d+);/);
    if (!current || !source.includes('pending.Length > 0')) return undefined;
    const version = Number(current[1]);
    return Number.isSafeInteger(version) && version > 0
      ? { minSchema: version, maxSchema: version, supportedVersions: [version] }
      : undefined;
  }
  // Exactly one allow-list is expected; zero or several means the shape changed.
  const allowLists = [...source.matchAll(new RegExp(`${owner.table} WHERE version NOT IN \\(([\\d, ]+)\\)`, 'g'))];
  if (allowLists.length !== 1) return undefined;
  const allowed = allowLists[0][1].split(',').map(Number).sort((left, right) => left - right);
  const checked = new Set([...source.matchAll(new RegExp(`${owner.table} WHERE version = (\\d+)\\)`, 'g'))]
    .map(match => Number(match[1])));
  const optional = new Set([...source.matchAll(new RegExp(`${owner.table} WHERE version = (\\d+)\\) = 0`, 'g'))]
    .map(match => Number(match[1])));
  const required = [...checked].filter(version => !optional.has(version));
  if (!required.length) return undefined;
  const minSchema = Math.max(...required);
  const maxSchema = Math.max(...allowed);
  const range = {
    minSchema,
    maxSchema,
    supportedVersions: allowed.filter(version => version >= minSchema && version <= maxSchema),
  };
  // The least accepted version must itself be allowed, or the two rules contradict each other.
  return range.supportedVersions.includes(range.minSchema) && range.minSchema <= range.maxSchema
    ? range
    : undefined;
}

/**
 * Finds the schema range of a published owner image from the image itself. Every published
 * service image carries its source commit in the `org.opencontainers.image.revision` label. The
 * runner reads that label from the registry, reads the owner's migrator source at that commit
 * with git, and parses the range (see schemaRangeFromSource). Nothing is maintained by hand.
 * Returns `{ minSchema, maxSchema, supportedVersions, sourceSha }`, or `{ unknown: reason }`
 * when any step fails; the caller decides whether unknown is acceptable.
 */
export async function readImageSchemaRange({ image, component, readImage, exec, repoRoot }) {
  const owner = OWNER_SOURCES[component];
  // Only digest references to the target registry have a label the runner can trust.
  if (!owner || typeof image !== 'string' || !image.startsWith(`${DB_MAINTENANCE_TARGET.registry}/`) ||
      !DIGEST.test(image.slice(image.indexOf('@') + 1)))
    return { unknown: `${image} is not a published ${DB_MAINTENANCE_TARGET.registry} digest reference` };
  let sourceSha;
  try {
    ({ sourceSha } = await readImage(image));
  } catch (error) {
    return { unknown: `could not read the image labels: ${redact(error.message)}` };
  }
  if (!/^[0-9a-f]{40}$/.test(sourceSha ?? '')) return { unknown: 'the image has no source commit label' };
  // The commit is on v1, which the preflight fetched. Fetch it by name only when it is missing,
  // for example in a shallow clone.
  const hasCommit = () => exec('git', ['cat-file', '-e', `${sourceSha}^{commit}`], { cwd: repoRoot }).status === 0;
  if (!hasCommit()) exec('git', ['fetch', '--quiet', '--no-tags', 'origin', sourceSha], { cwd: repoRoot });
  const shown = exec('git', ['show', `${sourceSha}:${owner.file}`], { cwd: repoRoot });
  if (shown.status !== 0) return { unknown: `could not read ${owner.file} at ${sourceSha}`, sourceSha };
  const range = schemaRangeFromSource(shown.stdout, component);
  return range ? { ...range, sourceSha } : { unknown: `could not parse the readiness check at ${sourceSha}`, sourceSha };
}

/**
 * Chooses, for each service on another image, when to deploy its target image so it stays ready:
 * - migrate-first: the running image accepts the target schema, so the migration does not affect
 *   it, and the deploy (if any) can follow.
 * - deploy-first: the target image accepts the current schema, so deploying before the migration
 *   keeps the service ready on both sides.
 * - gap: neither image accepts the other's schema. The service is unready from the migration
 *   until its target image is ready. This is a planned readiness gap, not an error.
 * An image whose range is unknown accepts nothing as far as this function knows. The runner
 * never passes an unknown range for a target image (see runDbMaintenance), even when it already
 * runs that digest. Only a running image can be unknown. The current schema comes from the state
 * ConfigMap; when it was never recorded, deploy-first is not chosen.
 */
export function planServiceOrder({ appImages, ranges, targetSchema, currentSchema }) {
  const within = (range, version) => range !== undefined && version !== undefined &&
    version >= range.minSchema && version <= range.maxSchema &&
    range.supportedVersions?.includes(version) === true;
  const describeRange = range => {
    const bounds = `${range.minSchema}-${range.maxSchema}`;
    const versions = range.supportedVersions ?? [];
    return versions.length === range.maxSchema - range.minSchema + 1
      ? bounds
      : `${bounds} (supported versions: ${versions.join(', ')})`;
  };
  const services = appImages.map(app => {
    const target = targetSchema[app.deployment];
    const current = currentSchema[app.deployment];
    const targetSupports = ranges[app.expected];
    // A target image that rejects the plan's own schema was built from other source: wrong digest.
    if (!within(targetSupports, target))
      throw new Error(`${app.deployment} image ${app.expected} accepts schema ` +
        `${targetSupports ? describeRange(targetSupports) : 'unknown'}, ` +
        `not ${target} from the reviewed plan. Pass the digest built from the reviewed source.`);
    const runningSupports = app.running ? ranges[app.running] : undefined;
    const action = app.status !== 'mismatch' ? 'none'
      : within(runningSupports, target) ? 'migrate-first'
        : within(targetSupports, current) ? 'deploy-first'
          : 'gap';
    return { deployment: app.deployment, action, currentSchema: current ?? null, targetSchema: target,
      runningSupports: runningSupports ?? null, targetSupports: targetSupports ?? null };
  });
  const order = services.some(service => service.action === 'gap') ? 'planned-readiness-gap'
    : services.some(service => service.action === 'deploy-first') ? 'deploy-first' : 'migrate-first';
  return { order, services };
}

/**
 * Builds a short probe Job that carries a migration workload label, so the same egress policy
 * applies to it as to the migration Job. It resolves the PostgreSQL name (printing any CNAME such
 * as the private link name) and sends a PostgreSQL SSL request to port 5432. Any reply proves the
 * DNS answer and the TCP path are allowed; anything else fails the probe.
 */
export function connectivityProbeJob({ name, workload, runId, host, namespace }) {
  const script = [
    'set -u',
    'host="$1"',
    'out=$(nslookup "$host" 2>&1) || { echo "$out"; echo "PROBE_DNS_FAILED host=$host"; exit 1; }',
    'echo "$out"',
    'command -v nc >/dev/null 2>&1 || { echo "PROBE_TOOL_MISSING nc"; exit 1; }',
    // Bytes of the PostgreSQL SSLRequest message. The server answers with one byte, S or N.
    'reply=$(printf \'\\000\\000\\000\\010\\004\\322\\026\\057\' | nc -w 5 "$host" 5432 2>/dev/null | head -c 1)',
    'case "$reply" in S|N) echo "' + CONNECTIVITY_MARKER + ' host=$host port=5432";; ' +
      '*) echo "PROBE_TCP_FAILED host=$host port=5432"; exit 1;; esac',
  ].join('\n');
  const labels = { 'agentweaver.io/workload': workload, [RUN_LABEL]: runId };
  return {
    apiVersion: 'batch/v1', kind: 'Job',
    metadata: { name, namespace, labels },
    spec: {
      backoffLimit: 0, activeDeadlineSeconds: 120, ttlSecondsAfterFinished: 600,
      template: {
        metadata: { labels },
        spec: {
          restartPolicy: 'Never', automountServiceAccountToken: false,
          securityContext: { runAsNonRoot: true, runAsUser: 65534, runAsGroup: 65534, seccompProfile: { type: 'RuntimeDefault' } },
          containers: [{
            name: 'probe', image: PROBE_IMAGE, command: ['sh', '-c', script, 'probe', host],
            resources: { requests: { cpu: '25m', memory: '32Mi' }, limits: { cpu: '100m', memory: '32Mi' } },
            securityContext: { allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: { drop: ['ALL'] } },
          }],
        },
      },
    },
  };
}

/**
 * Reads the P1 migration identity and its AKS federated credential without changing anything.
 * ready is true only when the identity exists and one credential binds it to the exact
 * ServiceAccount through this cluster's OIDC issuer. Any read failure other than "not found"
 * stops the run, because guessing would let a CI run try a deployment it has no rights for.
 */
export function readMigrationIdentity(exec, target) {
  const identityName = migrationIdentityName(target);
  const shown = exec('az', ['identity', 'show', '--resource-group', target.resourceGroup,
    '--name', identityName, '-o', 'json']);
  if (shown.status !== 0) {
    if (/not ?found|could not be found/i.test(shown.stderr ?? '')) return { exists: false, ready: false };
    throw new Error(`Could not read ${identityName}: ${redact((shown.stderr ?? '').trim())}`);
  }
  const identity = JSON.parse(shown.stdout);
  if (!GUID.test(identity.clientId ?? '') || !GUID.test(identity.principalId ?? ''))
    throw new Error(`${identityName} has no client or principal ID.`);
  const issuer = exec('az', ['aks', 'show', '--resource-group', target.resourceGroup, '--name', target.clusterName,
    '--query', 'oidcIssuerProfile.issuerUrl', '-o', 'tsv']);
  if (issuer.status !== 0 || !issuer.stdout.trim()) throw new Error('Could not read the AKS OIDC issuer.');
  const credentials = exec('az', ['identity', 'federated-credential', 'list', '--resource-group', target.resourceGroup,
    '--identity-name', identityName, '-o', 'json']);
  if (credentials.status !== 0) throw new Error(`Could not read the federated credentials of ${identityName}.`);
  // The issuer is compared without a trailing slash, since Azure may store it either way.
  const trim = value => (value ?? '').replace(/\/+$/, '');
  const subject = `system:serviceaccount:${target.namespace}:p1-postgres-migration`;
  const federated = JSON.parse(credentials.stdout || '[]').some(credential =>
    trim(credential.issuer) === trim(issuer.stdout.trim()) && credential.subject === subject &&
    (credential.audiences ?? []).includes('api://AzureADTokenExchange'));
  return { exists: true, ready: federated, clientId: identity.clientId, principalObjectId: identity.principalId };
}

/** The Azure identity name of the P1 migration identity. Its PostgreSQL role name stays fixed. */
function migrationIdentityName(target) {
  return `${target.resourceGroup}-id-p1-postgres-migration`;
}

/** Renders a kustomize directory to plain resources. */
function render(exec, repoRoot, directory, pairs = []) {
  const result = exec('kubectl', ['kustomize', directory], { cwd: repoRoot });
  if (result.status !== 0) throw new Error(`Could not render ${directory}: ${result.stderr || result.stdout}`);
  return parseKustomizeResources(applyTargetValues(result.stdout, pairs)).items;
}

/**
 * Prepares one uniquely named Job from a rendered template: pinned image, run label, and, for
 * P1 Jobs, the migration client ID. The template itself is never applied, so a placeholder
 * image or client ID cannot reach the cluster.
 */
export function prepareJob(template, { name, image, runId, clientId }) {
  const job = structuredClone(template);
  job.metadata.name = name;
  job.metadata.labels = { ...job.metadata.labels, [RUN_LABEL]: runId };
  job.spec.template.metadata.labels = { ...job.spec.template.metadata.labels, [RUN_LABEL]: runId };
  // The Broker Job has no TTL in its documented manifest; give every runner Job the same backstop.
  job.spec.ttlSecondsAfterFinished ??= 3600;
  const container = job.spec.template.spec.containers[0];
  container.image = image;
  if (clientId) {
    for (const entry of container.env ?? [])
      if (entry.name.endsWith('__WorkloadIdentity__ClientId')) entry.value = clientId;
  }
  return job;
}

export function prepareStartupCutoverCheckJob(template, { image, runId, clientId }) {
  const job = prepareJob(template, {
    name: `orchestrator-startup-cutover-${runId}`,
    image,
    runId,
    clientId,
  });
  job.metadata.labels = {
    ...job.metadata.labels,
    'agentweaver.io/migration': 'orchestrator-startup-cutover',
  };
  job.spec.template.metadata.labels = {
    ...job.spec.template.metadata.labels,
    'agentweaver.io/migration': 'orchestrator-startup-cutover',
  };
  const container = job.spec.template.spec.containers[0];
  container.command = ['dotnet', 'Agentweaver.Orchestrator.dll', '--check-startup-cutover'];
  container.env = (container.env ?? []).filter(entry =>
    entry.name !== 'Orchestrator__Migration__RuntimeRole' &&
    entry.name !== 'Orchestrator__Migration__PlanSha256');
  return job;
}

export function parseStartupCutoverMarker(logs) {
  const lines = String(logs ?? '').split(/\r?\n/).filter(line => line.startsWith(`${STARTUP_CUTOVER_MARKER} `));
  if (lines.length !== 1) {
    throw new Error(`Startup cutover check did not print a single ${STARTUP_CUTOVER_MARKER} line.`);
  }
  const fields = new Map();
  for (const token of lines[0].slice(STARTUP_CUTOVER_MARKER.length + 1).trim().split(/\s+/)) {
    const eq = token.indexOf('=');
    if (eq <= 0) throw new Error(`Malformed ${STARTUP_CUTOVER_MARKER} token.`);
    const key = token.slice(0, eq);
    const value = token.slice(eq + 1);
    if (fields.has(key)) throw new Error(`Duplicate ${STARTUP_CUTOVER_MARKER} field ${key}.`);
    fields.set(key, value);
  }
  const status = fields.get('status');
  if (status !== 'ready' && status !== 'blocked') {
    throw new Error(`Startup cutover check returned invalid status "${status ?? ''}".`);
  }
  if (fields.get('orchestratorSchema') !== 'orchestrator' || fields.get('environmentSchema') !== 'environment') {
    throw new Error('Startup cutover check returned unexpected schema names.');
  }
  const countKeys = [
    'unresolvedRootContinuations',
    'unresolvedChildContinuations',
    'unresolvedProviderAttempts',
    'unresolvedLateCleanups',
    'unresolvedNonReadyLeases',
    'healthyReadyPlacements',
    'settledHistory',
  ];
  const counts = {};
  for (const key of countKeys) {
    const raw = fields.get(key);
    if (!/^(?:0|[1-9]\d*)$/.test(raw ?? '')) {
      throw new Error(`Startup cutover check returned invalid count for ${key}.`);
    }
    counts[key] = Number(raw);
  }
  const unresolvedTotal =
    counts.unresolvedRootContinuations +
    counts.unresolvedChildContinuations +
    counts.unresolvedProviderAttempts +
    counts.unresolvedLateCleanups +
    counts.unresolvedNonReadyLeases;
  if ((status === 'ready') !== (unresolvedTotal === 0)) {
    throw new Error(`Startup cutover check status=${status} disagrees with unresolvedTotal=${unresolvedTotal}.`);
  }
  const blockerDiagnostic = counts.unresolvedRootContinuations === 1
    ? parseStartupCutoverDiagnostic(logs)
    : undefined;
  return {
    status,
    ...counts,
    ...(blockerDiagnostic ? { blockerDiagnostic } : {}),
  };
}

const DIAGNOSTIC_INTENT_STATES = new Set([
  'pending', 'ready', 'blocked', 'cleanup_pending', 'cleanup_complete', 'unknown',
]);
const DIAGNOSTIC_INTENT_STEPS = new Set([
  'accepted', 'placement', 'registration', 'bootstrap', 'activation', 'readiness',
  'ready', 'retirement', 'cleanup', 'replacement-retirement', 'replacement-placement',
  'replacement-registration', 'replacement-bootstrap', 'replacement-activation',
  'replacement-readiness', 'child-recovery-unavailable', 'unknown',
]);
const DIAGNOSTIC_RUN_CANCELLATIONS = new Set([
  'cancelled_newer_fence', 'cancelled_same_fence',
  'terminal_newer_fence', 'terminal_same_fence',
  'nonterminal_newer_fence', 'nonterminal_same_fence', 'unknown',
]);
const DIAGNOSTIC_WORK = [
  'native', 'child', 'registration', 'replacement',
];
const DIAGNOSTIC_ENVIRONMENT = [
  'lease', 'provider', 'late', 'workspace',
];

function parseEvidenceCategories(raw, orderedCategories) {
  if (!raw || raw.length > 80) return undefined;
  if (raw === 'none') return raw;
  const values = raw.split(',');
  if (values.length === 0 || new Set(values).size !== values.length) return undefined;
  if (values.some(value => !orderedCategories.includes(value) && value !== 'unknown')) return undefined;
  const expected = [
    ...orderedCategories.filter(value => values.includes(value)),
    ...(values.includes('unknown') ? ['unknown'] : []),
  ];
  return expected.join(',') === raw ? raw : undefined;
}

function parseStartupCutoverDiagnostic(logs) {
  const lines = String(logs ?? '').split(/\r?\n/)
    .filter(line => line.startsWith(`${STARTUP_CUTOVER_DIAGNOSTIC_MARKER} `));
  if (lines.length !== 1 || lines[0].length > 512) return undefined;
  const fields = new Map();
  for (const token of lines[0].slice(STARTUP_CUTOVER_DIAGNOSTIC_MARKER.length + 1).trim().split(/\s+/)) {
    const eq = token.indexOf('=');
    if (eq <= 0) return undefined;
    const key = token.slice(0, eq);
    if (fields.has(key)) return undefined;
    fields.set(key, token.slice(eq + 1));
  }
  const expectedKeys = [
    'version', 'unresolvedRoots', 'intentState', 'intentStep',
    'runCancellation', 'work', 'environment',
  ];
  if (fields.size !== expectedKeys.length || expectedKeys.some(key => !fields.has(key)) ||
      fields.get('version') !== '1' || fields.get('unresolvedRoots') !== '1' ||
      !DIAGNOSTIC_INTENT_STATES.has(fields.get('intentState')) ||
      !DIAGNOSTIC_INTENT_STEPS.has(fields.get('intentStep')) ||
      !DIAGNOSTIC_RUN_CANCELLATIONS.has(fields.get('runCancellation'))) {
    return undefined;
  }
  const work = parseEvidenceCategories(fields.get('work'), DIAGNOSTIC_WORK);
  const environment = parseEvidenceCategories(fields.get('environment'), DIAGNOSTIC_ENVIRONMENT);
  if (!work || !environment) return undefined;
  return {
    version: 1,
    intentState: fields.get('intentState'),
    intentStep: fields.get('intentStep'),
    runCancellation: fields.get('runCancellation'),
    work,
    environment,
  };
}

function readActiveJobPods(kubectl, jobName) {
  const result = kubectl(['get', 'pods', '-l', `job-name=${jobName}`, '-o', 'json']);
  if (result.status !== 0)
    throw new Error(`Could not list pods for Job ${jobName}: ${redact((result.stderr || result.stdout || '').trim())}`);
  let pods;
  try {
    pods = JSON.parse(result.stdout);
  } catch {
    throw new Error(`Could not parse pod list for Job ${jobName}.`);
  }
  if (!Array.isArray(pods?.items)) throw new Error(`Could not parse pod list for Job ${jobName}.`);
  return pods.items.filter(pod => !['Succeeded', 'Failed'].includes(pod.status?.phase));
}

function jsonPatchPointer(key) {
  return `/data/${key.replaceAll('~', '~0').replaceAll('/', '~1')}`;
}

/** Creates the default dependencies. Tests replace them to run fully offline. */
function defaultDependencies() {
  return {
    exec: (command, args, options = {}) => run(command, args, { check: false, timeout: 120_000, ...options }),
    sleep: milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds)),
    now: () => new Date(),
    newRunId: () => randomUUID().replaceAll('-', '').slice(0, 12),
    relay: bootstrapIdentityPostgres,
    writeReceipt: (path, receipt) => writeFileSync(path, `${JSON.stringify(receipt, null, 2)}\n`),
    log: message => console.log(message),
  };
}

/**
 * Runs the maintenance path. Returns the receipt. Throws after writing a failed receipt when any
 * step fails; cleanup always runs first.
 */
export async function runDbMaintenance(options, overrides = {}) {
  const deps = { ...defaultDependencies(), ...overrides };
  const repoRoot = deps.repoRoot ?? process.cwd();
  const candidateRoot = deps.candidateRoot ?? repoRoot;
  const injectedPlan = deps.readPlan ? deps.readPlan() : null;
  const expectedPlanSha256 = injectedPlan ? p1PostgresPlanHash(injectedPlan) : REVIEWED_PLAN_SHA256;
  const exec = (command, args, options = {}) =>
    deps.exec(command, args, { check: false, ...options });
  const { log } = deps;
  // Reads only the OCI revision needed to inspect each migrator's accepted schema range.
  // Tests replace it, or only the registry read, to stay offline.
  deps.imageSchemaRange ??= (image, component) => readImageSchemaRange({ image, component,
    readImage: deps.readImage ?? (reference => readServiceImageRevision(reference)), exec, repoRoot });
  const target = dbMaintenanceTarget(options.resourceGroup);
  const targetPairs = targetValuePairs(candidateRoot, target.resourceGroup);
  const runId = deps.newRunId();
  const receipt = {
    runId, mode: options.releaseLock ? 'release-lock' : options.execute ? 'execute' : 'dry-run',
    scope: options.appsOnly ? 'apps-only' : options.prepareOnly ? 'prepare' : 'migrations',
    startedAt: deps.now().toISOString(), target: { ...target }, planSha256: expectedPlanSha256,
    steps: [], cleanup: {}, installation: { status: 'partial' }, result: 'running',
  };
  const step = (name, detail = {}) => { receipt.steps.push({ name, at: deps.now().toISOString(), ...detail }); log(`- ${name}`); };
  const directory = mkdtempSync(join(tmpdir(), 'agentweaver-db-maintenance-'));
  const kubeconfig = join(directory, 'kubeconfig');
  const kubectl = (args, extra = {}) => {
    try {
      return exec('kubectl', ['--kubeconfig', kubeconfig, '--namespace', target.namespace, ...args],
        { check: false, ...extra });
    } catch (error) {
      return { status: 1, stdout: '', stderr: error.message };
    }
  };
  const must = (result, action) => {
    if (result.status !== 0) throw new Error(`${action}: ${redact((result.stderr || result.stdout || `exit ${result.status}`).trim())}`);
    return result;
  };
  let lockHeld = false;
  let isSameOriginalFinalHandoff = false;
  let isSameOriginalRecordedResume = false;
  let sameOriginalHolderCommitted = false;
  let adoptedOwnerLock = false;
  let displacedLeaseHolder;
  const createdJobs = [];
  let primaryError;
  let ownerBinding;
  let ownerPreflightDeployments;
  let validatedOwnerDeployments;
  let prepareRuntimeResult;
  let ownerOperationState;
  let ownerMigrationsSettled = false;
  let leaseHolder;
  let leaseResourceVersion;
  let earlyRefusalCleaned = false;
  let preWriteGuardActive = false;
  let previousOwnerHolder;

  try {
    // ---- Preflight. Everything here is read-only; the first failure stops the run. ----
    // 1. Source: a clean tree at a commit already on v1, so the run applies only merged code.
    must(exec('git', ['diff', '--quiet', 'HEAD', '--'], { cwd: repoRoot }), 'The working tree has uncommitted changes');
    const untracked = exec('git', ['ls-files', '--others', '--exclude-standard'], { cwd: repoRoot });
    if (untracked.status !== 0 || untracked.stdout.trim())
      throw new Error('The working tree has untracked files. Run from a clean checkout of v1.');
    const head = must(exec('git', ['rev-parse', 'HEAD'], { cwd: repoRoot }), 'Could not read HEAD').stdout.trim();
    const canUseUnmergedOperatorCommit = deps.allowUnmergedOperatorCommit === true &&
      Boolean(options.ownerUpgrade) &&
      options.execute === false &&
      options.releaseLock === undefined;
    must(exec('git', ['fetch', '--quiet', 'origin', 'v1'], { cwd: repoRoot }), 'Could not fetch origin/v1');
    const ancestry = exec('git', ['merge-base', '--is-ancestor', head, 'origin/v1'], { cwd: repoRoot });
    if (ancestry.status !== 0) {
      const isCleanNonAncestor = canUseUnmergedOperatorCommit &&
        ancestry.status === 1 && !(ancestry.stderr && ancestry.stderr.trim());
      if (!isCleanNonAncestor) {
        must(ancestry, `HEAD ${head} is not on origin/v1. Only merged v1 code may run`);
      }
    }
    receipt.sourceSha = head;
    step('source-verified', { sourceSha: head });
    ownerBinding = ownerOperationBinding(options, expectedPlanSha256, target, head);
    if (ownerBinding) {
      must(exec('git', ['diff', '--quiet', 'HEAD', '--'], { cwd: candidateRoot }),
        'The candidate worktree has tracked changes');
      const candidateHead = must(exec('git', ['rev-parse', 'HEAD'], { cwd: candidateRoot }),
        'Could not read the candidate HEAD').stdout.trim();
      const candidateTree = must(exec('git', ['rev-parse', `${candidateHead}^{tree}`], { cwd: candidateRoot }),
        'Could not read the candidate tree').stdout.trim();
      const candidateBranch = exec('git', ['symbolic-ref', '-q', 'HEAD'], { cwd: candidateRoot, check: false });
      if (candidateHead !== ownerBinding.candidateSha || candidateTree !== ownerBinding.candidateTree ||
          candidateBranch.status !== 1) {
        throw new Error('The candidate input must be a clean detached worktree at the exact reviewed commit and tree.');
      }
      receipt.ownerUpgrade = { ...ownerBinding };
      receipt.ownerUpgrade.leaseHolder = leaseHolder;
      step('owner-upgrade-inputs-bound', {
        candidateSha: ownerBinding.candidateSha,
        candidateTree: ownerBinding.candidateTree,
        operationId: ownerBinding.operationId,
      });
    }

    // 2. Locked restore: the exact package graph in the lock files, or nothing.
    for (const project of LOCKED_PROJECTS)
      must(exec('dotnet', ['restore', project, '--locked-mode', '--verbosity', 'quiet'], { cwd: repoRoot, timeout: 600_000 }),
        `Locked restore failed for ${project}`);
    step('locked-restore-verified', { projects: LOCKED_PROJECTS });

    // 3. Plan: the committed plan bytes, the generator, and the pinned hash must all agree.
    const committedPlan = injectedPlan ?? JSON.parse(readFileSync(join(candidateRoot, PLAN_FILE), 'utf8'));
    const committedPlanHash = p1PostgresPlanHash(committedPlan);
    if (ownerBinding && expectedPlanSha256 !== REVIEWED_PLAN_SHA256)
      throw new Error('Core owner upgrade requires the reviewed P1 migration plan.');
    if (committedPlanHash !== expectedPlanSha256 || (!injectedPlan && p1PostgresPlanHash() !== REVIEWED_PLAN_SHA256))
      throw new Error('The committed P1 plan differs from the reviewed plan hash.');
    step('plan-verified');

    // 4. Azure account and cluster access, through a private temporary kubeconfig.
    const account = JSON.parse(must(exec('az', ['account', 'show', '-o', 'json']), 'Azure account lookup').stdout);
    if (account.id !== target.subscriptionId || account.tenantId !== target.tenantId)
      throw new Error('The signed-in Azure account is not on the approved subscription and tenant.');
    receipt.operator = account.user?.name;
    must(exec('az', ['aks', 'get-credentials', '--resource-group', target.resourceGroup, '--name', target.clusterName,
      '--subscription', target.subscriptionId, '--file', kubeconfig]), 'Could not get AKS credentials');
    // The kubelogin login mode follows the Azure CLI sign-in, which works for a person and for
    // the workflow's federated login alike.
    must(exec('kubelogin', ['convert-kubeconfig', '--login', 'azurecli', '--kubeconfig', kubeconfig]),
      'Could not configure kubelogin');
    // Check Deployment patch permissions by name to match the Role resourceNames rule.
    const required = options.appsOnly ? APP_PERMISSIONS
      : options.deployApps ? [...PERMISSIONS, ...['environment', 'orchestrator', 'events-and-sessions']
        .map(name => ['patch', 'deployments.apps', undefined, name])] : PERMISSIONS;
    const missing = required.filter(([verb, resource, sub, resourceName]) => {
      const target = sub ? `${resource}/${sub}` : resource;
      // kubectl auth can-i uses TYPE/NAME to match the Role's resourceNames rule.
      const args = ['auth', 'can-i', verb, resourceName ? `${target}/${resourceName}` : target];
      return kubectl(args).stdout.trim() !== 'yes';
    });
    if (missing.length)
      throw new Error(`Missing Kubernetes permissions: ${missing.map(([verb, resource, sub, resourceName]) =>
        `${verb} ${resourceName ? `${resource}/${resourceName}` : sub ? `${resource}/${sub}` : resource}`).join(', ')}`);
    step('cluster-access-verified');

    // 5. Templates render and match the reviewed shape.
    const p1Resources = render(exec, candidateRoot, P1_DIRECTORY, targetPairs);
    const brokerResources = render(exec, candidateRoot, BROKER_DIRECTORY, targetPairs);
    const pick = (resources, kind, name) => {
      const found = resources.find(item => item.kind === kind && item.metadata?.name === name);
      if (!found) throw new Error(`Rendered manifests are missing ${kind} ${name}.`);
      return found;
    };
    const serviceAccount = pick(p1Resources, 'ServiceAccount', 'p1-postgres-migration');
    const p1Egress = pick(p1Resources, 'CiliumNetworkPolicy', 'p1-postgres-migration-egress');
    const brokerEgress = pick(brokerResources, 'CiliumNetworkPolicy', 'identity-broker-migration-egress');
    const brokerJobTemplate = pick(brokerResources, 'Job', 'identity-broker-migration');

    // 6. Broker egress drift: report it, and fix it only on request. The live spec is compared as
    // JSON rather than with kubectl diff, which needs an external diff program that Windows lacks.
    // Apps-only never reaches the database network path, so it skips steps 6 and 7.
    if (!options.appsOnly) {
      const liveEgress = kubectl(['get', 'ciliumnetworkpolicy', brokerEgress.metadata.name, '-o', 'json']);
      if (liveEgress.status !== 0 && !/NotFound/i.test(liveEgress.stderr))
        throw new Error(`Could not read the Broker egress policy: ${liveEgress.stderr}`);
      const liveSpec = liveEgress.status === 0 ? JSON.parse(liveEgress.stdout).spec : undefined;
      const egressDrift = describeEgressDrift(liveSpec, brokerEgress.spec);
      receipt.brokerEgressDrift = egressDrift !== undefined;
      if (egressDrift) {
        receipt.brokerEgressDriftDetail = egressDrift;
        log(`Broker migration egress differs from the repository: ${JSON.stringify(egressDrift)}`);
        log('Reconcile it with: npm run db:maintenance -- --execute --reconcile-broker-egress <digest options>');
      }
      step('broker-egress-checked', { drift: receipt.brokerEgressDrift });

      // 7. The Broker Job reads live settings from this ConfigMap. Without it the Job cannot run.
      if (options.brokerDigest)
        must(kubectl(['get', 'configmap', 'identity-broker-migration-config', '-o', 'name']),
          'The Broker migration ConfigMap identity-broker-migration-config is missing');
    }

    // Lock release is a separate mode: remove only a lock held by the named run, then stop.
    if (options.releaseLock) {
      const lease = JSON.parse(must(kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']), 'No lock to release').stdout);
      if (lease.spec?.holderIdentity !== options.releaseLock)
        throw new Error(`The lock is held by ${lease.spec?.holderIdentity}, not ${options.releaseLock}.`);
      must(kubectl(['delete', 'lease', LOCK_NAME]), 'Could not release the lock');
      step('stale-lock-released', { holder: options.releaseLock });
      receipt.result = 'succeeded';
      return receipt;
    }

    // 8. State ConfigMap: the recorded handover principal, the schema versions recorded by earlier
    // runs, and any roll-forward a failed run left behind. Read once, here, for every mode.
    const stateRead = kubectl(['get', 'configmap', STATE_NAME, '-o', 'json'], MAINTENANCE_STATE_READ_OPTIONS);
    if (stateRead.status !== 0 && !/NotFound/i.test(stateRead.stderr ?? ''))
      throw new Error(`Could not read ${STATE_NAME}: ${redact((stateRead.stderr ?? '').trim())}`);
    const stateData = stateRead.status === 0 ? JSON.parse(stateRead.stdout).data ?? {} : {};
    const priorOwnerPhase = stateData['ownerUpgrade.phase'];
    const isClosedRefused = priorOwnerPhase === 'closed' && Boolean(stateData['ownerUpgrade.refusalReason']);
    const isSuccessorResume = Boolean(ownerBinding?.resumeOwnerUpgradeFrom);
    isSameOriginalFinalHandoff = Boolean(
      ownerBinding &&
      !isSuccessorResume &&
      ownerBinding.resumeOwnerUpgrade &&
      ownerBinding.sameOriginalFinalHandoff === true,
    );
    isSameOriginalRecordedResume = Boolean(
      ownerBinding &&
      !isSuccessorResume &&
      ownerBinding.resumeOwnerUpgrade &&
      ownerBinding.sameOriginalRecordedResume === true,
    );
    previousOwnerHolder = stateData['ownerUpgrade.holder'];
    if (ownerBinding && receipt.ownerUpgrade && typeof previousOwnerHolder === 'string') {
      receipt.ownerUpgrade.previousLeaseHolder = previousOwnerHolder;
    }
    ownerMigrationsSettled = ownerBinding &&
      stateData['ownerUpgrade.operationId'] === ownerBinding.operationId &&
      !isClosedRefused &&
      ['migrations-settled', 'owners-ready', 'closed'].includes(priorOwnerPhase);
    const priorOwnerOpen = !isSuccessorResume && !isSameOriginalFinalHandoff && ownerBinding &&
      stateData['ownerUpgrade.operationId'] === ownerBinding.operationId &&
      priorOwnerPhase !== 'closed';
    if ((isSuccessorResume || isSameOriginalFinalHandoff) && ownerBinding?.startupCutoverCheck?.required) {
      throw new Error(
        `${isSuccessorResume ? 'Settled-origin successor resume' : 'Same-original final handoff'} cannot change the effective scheduling or Ready budget without a fresh guarded rollout; ` +
        'complete or close the settled owner upgrade first, then run a fresh --core-owner-upgrade.');
    }
    if (isSameOriginalFinalHandoff) {
      verifySameOriginalFinalHandoffState(stateData, ownerBinding, committedPlan);
      const held = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
      if (held.status !== 0) {
        throw new Error(`Same-original final handoff requires an existing expired ${LOCK_NAME} lease.`);
      }
      let existingLease;
      try { existingLease = JSON.parse(held.stdout || '{}'); } catch { existingLease = {}; }
      const observedHolder = existingLease.spec?.holderIdentity;
      const duration = Number(existingLease.spec?.leaseDurationSeconds ?? 3600) * 1000;
      const renewed = Date.parse(existingLease.spec?.renewTime ?? existingLease.spec?.acquireTime ?? '');
      const expired = Number.isFinite(renewed) && deps.now().getTime() >= renewed + duration;
      if (!expired || !existingLease.metadata?.resourceVersion ||
          !isSameOriginalOperationHolder(observedHolder, ownerBinding.operationId) ||
          !isSameOriginalOperationHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId)) {
        throw new Error(
          `Cannot take over ${LOCK_NAME} (${observedHolder ?? 'unknown holder'}). ` +
          'Wait for the existing lease to expire and confirm the same original operation holder is inactive.',
        );
      }
      verifyNoActiveManagedMigrations(kubectl);
      verifySettledOwnerWorkAndProof(kubectl, {
        originalOperationId: ownerBinding.operationId,
        observedHolder,
        originalOwnerImages: ownerBinding.images,
        committedPlan,
        expectedPlanSha256,
        stateData,
        extraScopes: [
          stateData['ownerUpgrade.holder'],
          runIdFromHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId),
        ],
      });
      verifySettledOwnerDeploymentsMatch(kubectl, stateData, ownerBinding);
      verifyStoppedWorkloadForFinalHandoff(kubectl, 'identity-broker', ownerBinding.stoppedWorkloadsGuard?.['identity-broker']);
      verifyStoppedWorkloadForFinalHandoff(kubectl, 'projects-config', ownerBinding.stoppedWorkloadsGuard?.['projects-config']);
      receipt.ownerUpgrade.resume = true;
      step('owner-upgrade-final-handoff-verified', { operationId: ownerBinding.operationId });
    } else if (isSameOriginalRecordedResume) {
      const recorded = verifySameOriginalRecordedOwnerUpgradeState(stateData, ownerBinding);
      const held = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
      if (held.status !== 0) {
        throw new Error(`Same-original recorded resume requires an existing expired ${LOCK_NAME} lease.`);
      }
      let existingLease;
      try { existingLease = JSON.parse(held.stdout || '{}'); } catch { existingLease = {}; }
      const observedHolder = existingLease.spec?.holderIdentity;
      const duration = Number(existingLease.spec?.leaseDurationSeconds ?? 3600) * 1000;
      const renewed = Date.parse(existingLease.spec?.renewTime ?? existingLease.spec?.acquireTime ?? '');
      const expired = Number.isFinite(renewed) && deps.now().getTime() >= renewed + duration;
      if (!expired || !existingLease.metadata?.resourceVersion ||
          observedHolder !== recorded.holder ||
          observedHolder !== stateData['ownerUpgrade.holder']) {
        throw new Error(
          `Cannot take over ${LOCK_NAME} (${observedHolder ?? 'unknown holder'}). ` +
          'Wait for the original recorded lease to expire.',
        );
      }
      verifyNoActiveManagedMigrations(kubectl);
      verifyNoActiveOwnerWork(kubectl, [
        ownerBinding.operationId, recorded.holder, recorded.runId,
      ]);
      verifyRecordedOwnerDeploymentsMatch(kubectl, stateData);
      receipt.ownerUpgrade.resume = true;
      step('owner-upgrade-recorded-resume-verified', { operationId: ownerBinding.operationId });
    } else if (isSuccessorResume) {
      if (ownerBinding.preflightSuccessorEvidence) {
        for (const key of SUCCESSOR_PREFLIGHT_EVIDENCE_KEYS) {
          if ((stateData[key] ?? undefined) !== (ownerBinding.preflightSuccessorEvidence[key] ?? undefined)) {
            throw new Error(`Cluster state (${key}) changed after deploy-kustomize preflight; rerun maintenance.`);
          }
        }
      }
      verifySuccessorStateEvidence(stateData, ownerBinding, committedPlan);
      const held = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
      if (held.status !== 0) {
        throw new Error(`Successor core owner upgrade requires an existing expired ${LOCK_NAME} lease.`);
      }
      let existingLease;
      try { existingLease = JSON.parse(held.stdout || '{}'); } catch { existingLease = {}; }
      const observedHolder = existingLease.spec?.holderIdentity;
      const duration = Number(existingLease.spec?.leaseDurationSeconds ?? 3600) * 1000;
      const renewed = Date.parse(existingLease.spec?.renewTime ?? existingLease.spec?.acquireTime ?? '');
      const expired = Number.isFinite(renewed) && deps.now().getTime() >= renewed + duration;
      const expectedPrefix = `${ownerBinding.operationId}-`;
      if (!expired || !existingLease.metadata?.resourceVersion ||
          !String(observedHolder ?? '').startsWith(expectedPrefix)) {
        throw new Error(
          `Cannot take over ${LOCK_NAME} (${observedHolder ?? 'unknown holder'}). ` +
          'Wait for the existing lease to expire and confirm the prior run is inactive.',
        );
      }
      verifySettledOwnerWorkAndProof(kubectl, {
        originalOperationId: ownerBinding.operationId,
        successorOperationId: ownerBinding.successorOperationId,
        observedHolder,
        originalOwnerImages: ownerBinding.originalOwnerImages,
        committedPlan,
        expectedPlanSha256,
        stateData,
        extraScopes: [
          ownerBinding.replaceFailedSuccessor?.ownerUpgrade?.successorOperationId,
          stateData['ownerUpgrade.holder'],
          runIdFromHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId),
        ],
      });
      if (ownerBinding.replaceFailedSuccessor) {
        verifyFailedSuccessorClusterState(kubectl, stateData, ownerBinding);
      }
      receipt.ownerUpgrade.resume = true;
      receipt.ownerUpgrade.successorOperationId = ownerBinding.successorOperationId;
      step('owner-upgrade-successor-verified', {
        operationId: ownerBinding.operationId,
        successorOperationId: ownerBinding.successorOperationId,
      });
    } else if (options.execute && priorOwnerOpen && !options.ownerUpgrade?.resumeOwnerUpgrade) {
      throw new Error('An unfinished core owner upgrade exists. Resume it with --resume-core-owner-upgrade.');
    }
    if (priorOwnerOpen) {
      if (stateData['ownerUpgrade.successorOperationId']) {
        throw new Error(
          `Core owner upgrade ${stateData['ownerUpgrade.operationId']} is already bound to successor ` +
          `${stateData['ownerUpgrade.successorOperationId']}; resume with --resume-core-owner-upgrade-from ` +
          `${stateData['ownerUpgrade.candidateSha']}.`,
        );
      }
      const fields = {
        operationId: 'ownerUpgrade.operationId',
        candidateSha: 'ownerUpgrade.candidateSha',
        candidateTree: 'ownerUpgrade.candidateTree',
        target: 'ownerUpgrade.target',
        planSha256: 'ownerUpgrade.planSha256',
      };
      for (const [field, key] of Object.entries(fields)) {
        if (stateData[key] !== ownerBinding[field])
          throw new Error(`An unfinished core owner upgrade is bound to a different ${field}; resume the exact operation.`);
      }
      for (const job of P1_JOBS) {
        if (stateData[`ownerUpgrade.image.${job.key}`] !== ownerBinding.images[job.key])
          throw new Error(`An unfinished core owner upgrade is bound to a different ${job.key} image; resume the exact operation.`);
      }
      if (stateData['ownerUpgrade.finalSpecSha256'] !== ownerBinding.finalSpecSha256 ||
          stateData['ownerUpgrade.finalImages'] !== JSON.stringify(ownerBinding.finalImages))
        throw new Error('An unfinished core owner upgrade is bound to different final settings or image digests.');
      receipt.ownerUpgrade.resume = true;
      step('owner-upgrade-resume-verified', { operationId: ownerBinding.operationId });
    } else if (!isSameOriginalFinalHandoff && !isSuccessorResume && ownerBinding && stateData['ownerUpgrade.operationId'] === ownerBinding.operationId &&
        priorOwnerPhase === 'closed') {
      receipt.ownerUpgrade.resume = true;
      step('owner-upgrade-replay-verified', { operationId: ownerBinding.operationId });
    } else if (!isSameOriginalFinalHandoff && !isSuccessorResume && ownerBinding && stateData['ownerUpgrade.operationId'] &&
        stateData['ownerUpgrade.operationId'] !== ownerBinding.operationId &&
        stateData['ownerUpgrade.phase'] !== 'closed') {
      throw new Error(`Another unfinished core owner upgrade ${stateData['ownerUpgrade.operationId']} blocks this operation.`);
    }

    // Migration identity and handover state, read-only. A person can create the identity and
    // run the handover; a workload identity, such as the workflow's, cannot. The handover needs the
    // PostgreSQL Entra administrator, because only that role can create the PostgreSQL principal
    // and only the current owner may give its objects away. So a run that would need either step
    // and is not signed in as a user stops here, before the lock, and names the setup command.
    let identityState;
    let handoverNeeded = false;
    if (!options.appsOnly && !isSuccessorResume && !isSameOriginalFinalHandoff) {
      identityState = readMigrationIdentity(exec, target);
      const recorded = stateData.handoverPrincipalObjectId;
      handoverNeeded = options.handover === 'always' ||
        (options.handover === 'auto' && (!identityState.exists || recorded !== identityState.principalObjectId));
      const signedInAsUser = account.user?.type === 'user';
      const missing = [...(identityState.ready ? [] : ['the migration identity']), ...(handoverNeeded ? ['the ownership handover'] : [])];
      if (missing.length && !signedInAsUser)
        throw new Error(`This run needs ${missing.join(' and ')}, which needs the PostgreSQL Entra administrator sign-in. ` +
          'Run once with that Azure CLI sign-in: npm run db:maintenance:setup -- --execute');
      step('migration-identity-checked', { ready: identityState.ready, handoverNeeded });
    }

    // 9. Running services and the order of deploy and migrate. Each service's readiness check
    // accepts only a range of schema versions, so the runner compares the running image, the
    // target image, the current schema, and the target schema, and picks the order that keeps
    // each service ready (see planServiceOrder). Prepare-only does not move the schema.
    receipt.appImages = options.prepareOnly || options.migrationsOnly ? [] : checkAppImages(kubectl, options);
    for (const app of receipt.appImages.filter(entry => entry.status === 'mismatch'))
      log(`Deployment ${app.deployment} runs ${app.running}, not ${app.expected}.`);

    // Roll-forward guard: a run that moved the schema and then failed to bring the services up
    // recorded the images it was deploying. Until they are ready, only those images may be
    // deployed. Older images reject the new schema, so rolling back is never an option.
    const pendingImages = Object.fromEntries(P1_JOBS.filter(job => stateData[`rollForward.${job.key}`])
      .map(job => [job.key, stateData[`rollForward.${job.key}`]]));
    const pendingPlanSha256 = stateData['rollForward.planSha256'];
    const pendingEnvPriorReplicas = stateData['rollForward.environmentPriorReplicas'];
    const hasPendingRecovery = isSuccessorResume
      ? ROLL_FORWARD_KEYS.some(key => Object.hasOwn(stateData, key))
      : Object.keys(pendingImages).length > 0 || Boolean(pendingPlanSha256) || pendingEnvPriorReplicas !== undefined;
    const successorRecordKeys = [
      ...ROLL_FORWARD_KEYS,
      'ownerUpgrade.runId',
      ...P1_JOBS.flatMap(job => [
        `ownerUpgrade.deployment.${job.key}.uid`, `ownerUpgrade.deployment.${job.key}.replicas`,
      ]),
    ];
    if (options.migrationsOnly && hasPendingRecovery) {
      throw new Error(`Run ${stateData['rollForward.runId']} has an unfinished application roll-forward. ` +
        'Finish that existing maintenance run before starting a migrations-only deployment.');
    }
    if (!options.prepareOnly && hasPendingRecovery) {
      if (isSuccessorResume) {
        verifySuccessorRollForwardRecord(stateData, ownerBinding, expectedPlanSha256);
      } else {
        if (pendingPlanSha256 && pendingPlanSha256 !== expectedPlanSha256)
          throw new Error(`Run ${stateData['rollForward.runId']} recorded plan hash ${pendingPlanSha256}, not ${expectedPlanSha256}. ` +
            'Rerun with the same reviewed plan.');
        if (pendingEnvPriorReplicas !== undefined && !/^\d+$/.test(pendingEnvPriorReplicas))
          throw new Error(`Run ${stateData['rollForward.runId']} recorded invalid environmentPriorReplicas '${pendingEnvPriorReplicas}'.`);
        const differing = P1_JOBS.filter(job => {
          const expected = imageReference(job.component, options[job.digestOption]);
          return pendingImages[job.key] && pendingImages[job.key] !== expected;
        });
        if (differing.length)
          throw new Error(`Run ${stateData['rollForward.runId']} migrated the schema and must roll forward. ` +
            `Rerun with the same digests: ${differing.map(job => `${job.key}=${pendingImages[job.key]}`).join(', ')}. ` +
            'Rolling back to older images is not supported.');
      }
      receipt.rollForward = {
        pendingFromRun: stateData['rollForward.runId'],
        ...(pendingPlanSha256 ? { planSha256: pendingPlanSha256 } : {}),
        ...(pendingEnvPriorReplicas !== undefined ? { environmentPriorReplicas: Number(pendingEnvPriorReplicas) } : {}),
        images: pendingImages,
      };
    }

    const plan = injectedPlan ?? JSON.parse(readFileSync(join(candidateRoot, PLAN_FILE), 'utf8'));
    const readOnlyLedgerCutover = isReadOnlyPolicyLedgerPlan(plan);
    const readImage = deps.readImage ?? (reference => readServiceImageRevision(reference));
    if (!options.prepareOnly && readOnlyLedgerCutover) {
      if (options.migrationsOnly) {
        const envApp = checkAppImages(kubectl, options).find(app => app.deployment === 'environment');
        if (envApp && envApp.status !== 'absent')
          throw new Error('The Environment Policy ledger cutover changes grants at schema 18 and requires --deploy-apps on an existing Environment deployment.');
        if (readNonTerminalEnvironmentPods(kubectl).length > 0)
          throw new Error('The Environment Policy ledger cutover requires zero non-terminal environment pods for --migrations-only.');
      }
      for (const job of P1_JOBS) {
        await verifyApprovedP1Image({
          image: imageReference(job.component, options[job.digestOption]),
          expectedDigest: options[job.digestOption],
          readImage,
          head,
        });
      }
      step('p1-images-verified', { count: P1_JOBS.length });
    }
    if (ownerBinding) {
      if (!options.deployApps || options.appsOnly || options.migrationsOnly || options.prepareOnly)
        throw new Error('Core owner upgrade requires the normal migration path with --deploy-apps.');
      const desired = options.ownerUpgrade.deployments;
      if (!desired || P1_JOBS.some(job => desired[job.key]?.kind !== 'Deployment' ||
          desired[job.key]?.metadata?.name !== job.key)) {
        throw new Error('Core owner upgrade requires the three exact candidate owner Deployments.');
      }
      ownerPreflightDeployments = Object.fromEntries(P1_JOBS.map(job => [
        job.key, readOwnerDeployment(kubectl, job.key),
      ]));
      for (const job of P1_JOBS) {
        await verifyApprovedP1Image({
          image: imageReference(job.component, options[job.digestOption]),
          expectedDigest: options[job.digestOption],
          readImage,
          head: ownerBinding.candidateSha,
        });
        if (isSuccessorResume) {
          await verifyApprovedP1Image({
            image: ownerBinding.originalOwnerImages[job.key],
            expectedDigest: ownerBinding.originalImages[job.component.toLowerCase()],
            readImage,
            head: ownerBinding.originalSha,
          });
          if (ownerPreflightDeployments[job.key].metadata.uid !==
              stateData[`ownerUpgrade.deployment.${job.key}.uid`]) {
            throw new Error(`Core owner upgrade cannot resume deployment/${job.key}; its UID drifted.`);
          }
        }
        if (!isSameOriginalFinalHandoff) {
          const staged = structuredClone(desired[job.key]);
          staged.spec.replicas = 0;
          staged.metadata.uid = ownerPreflightDeployments[job.key].metadata.uid;
          staged.metadata.resourceVersion = ownerPreflightDeployments[job.key].metadata.resourceVersion;
          must(kubectl(['replace', '--dry-run=server', '-f', '-'], { input: JSON.stringify(staged) }),
            `Candidate Deployment ${job.key} cannot be applied to the target`);
        }
      }
      receipt.ownerUpgrade.originalReplicas = Object.fromEntries(P1_JOBS.map(job => [
        job.key,
        ownerBinding.resumeOwnerUpgrade || ownerBinding.resumeOwnerUpgradeFrom
          ? Number(stateData[`ownerUpgrade.deployment.${job.key}.replicas`] ??
              ownerPreflightDeployments[job.key].spec.replicas)
          : Number(ownerPreflightDeployments[job.key].spec.replicas),
      ]));
      step('candidate-owner-templates-verified', { deployments: P1_JOBS.map(job => job.key) });
    }

    let ordering = { order: options.migrationsOnly ? 'migrations-only' : 'migrate-first', services: [] };
    if (options.migrationsOnly) receipt.serviceOrder = ordering;
    if (options.appsOnly) {
      // Apps-only rolls existing Deployments; it never creates one, so a missing one is an error.
      const absent = receipt.appImages.filter(entry => entry.status === 'absent');
      if (absent.length)
        throw new Error(`Deployment ${absent.map(app => app.deployment).join(', ')} does not exist. ` +
          'Install the services with the release deploy path first.');
      if (readOnlyLedgerCutover) {
        if (hasPendingRecovery)
          throw new Error('--apps-only cannot clear a pending Policy ledger recovery record because it does not run or verify the grant job; rerun normal maintenance with --deploy-apps.');
        const envApp = receipt.appImages.find(entry => entry.deployment === 'environment');
        if (!envApp || envApp.status !== 'match')
          throw new Error('--apps-only cannot change the Environment image for the Policy ledger cutover; rerun normal maintenance with --deploy-apps to finish an interrupted cutover.');
      }
    } else if (!options.prepareOnly && !options.migrationsOnly) {
      // Read the accepted schema range of every target image from the image's own source label.
      // Matching digests still need this gate: an unchanged image can reject a newer schema.
      // A target image must have a known range: an unreadable label or source stops the run, because guessing could
      // pick an order that leaves a service unready. A running image may be unknown (for example
      // a tag or a foreign registry); then nothing is assumed about it.
      const ranges = {};
      for (const app of receipt.appImages) {
        const targetRange = await deps.imageSchemaRange(app.expected, app.component);
        if (targetRange.unknown)
          throw new Error(`Could not read the schema range of ${app.deployment} image ${app.expected}: ${targetRange.unknown}.`);
        ranges[app.expected] = {
          minSchema: targetRange.minSchema,
          maxSchema: targetRange.maxSchema,
          supportedVersions: targetRange.supportedVersions,
        };
        if (!app.running || app.running === app.expected) continue;
        const runningRange = await deps.imageSchemaRange(app.running, app.component);
        if (runningRange.unknown) log(`Schema range of running ${app.deployment} image is unknown: ${runningRange.unknown}.`);
        else ranges[app.running] = {
          minSchema: runningRange.minSchema,
          maxSchema: runningRange.maxSchema,
          supportedVersions: runningRange.supportedVersions,
        };
      }
      const targetSchema = Object.fromEntries(P1_JOBS.map(job => [job.key, Math.max(...plan[job.planVersions])]));
      // Unrecorded or malformed versions count as unknown, which only removes the deploy-first choice.
      const currentSchema = Object.fromEntries(P1_JOBS.map(job => {
        const value = Number(stateData[`${job.key}.schema`]);
        return [job.key, Number.isInteger(value) && value > 0 ? value : undefined];
      }));
      ordering = planServiceOrder({ appImages: receipt.appImages, ranges, targetSchema, currentSchema });
      if (readOnlyLedgerCutover) {
        const envApp = receipt.appImages.find(app => app.deployment === 'environment');
        if (envApp && envApp.status === 'absent') {
          if (readNonTerminalEnvironmentPods(kubectl).length > 0)
            throw new Error('The Environment Policy ledger cutover requires zero non-terminal environment pods when deployment/environment is absent.');
        } else if (envApp && envApp.status !== 'absent') {
          if (!options.deployApps)
            throw new Error('The Environment Policy ledger cutover requires --deploy-apps on an existing Environment deployment.');
          if (envApp.status === 'mismatch') {
            ordering.order = 'planned-readiness-gap';
            ordering.services = ordering.services.map(service => service.deployment === 'environment'
              ? {
                  deployment: 'environment',
                  action: 'gap',
                  reason: 'Schema 18 Policy ledger outage cutover drains Environment before revoking INSERT and rolling to the approved image.',
                }
              : service);
          }
        }
      }
      receipt.serviceOrder = ordering;
      // Deploy-first and a planned gap both depend on deploying the target images in this run.
      // Without --deploy-apps the run would leave a service unready, so it stops here.
      const needsDeploy = ordering.services.filter(service => ['deploy-first', 'gap'].includes(service.action));
      if (needsDeploy.length && !options.deployApps)
        throw new Error(`Running services use other images (${needsDeploy.map(service => service.deployment).join(', ')}) ` +
          'that do not accept the target schema. ' +
          (ordering.order === 'planned-readiness-gap'
            ? 'This run has a planned readiness gap, so it must deploy the matching digests right after the migrations. '
            : 'The target images accept the current schema, so this run must deploy them before the migrations. ') +
          'Rerun with --deploy-apps.');
      if (ownerBinding) {
        ordering = {
          order: 'core-owner-upgrade',
          services: receipt.appImages.map(app => ({
            deployment: app.deployment,
            action: ['environment', 'orchestrator'].includes(app.deployment) ? 'outage' : 'gap',
            currentSchema: currentSchema[app.deployment] ?? null,
            targetSchema: targetSchema[app.deployment],
          })),
        };
        receipt.serviceOrder = ordering;
      }
      if (ordering.order === 'planned-readiness-gap')
        log(`Planned readiness gap: ${ordering.services.filter(service => service.action === 'gap')
          .map(service => service.deployment).join(', ')} will be unready from the migration until the matching images are ready.`);
    }
    step('app-images-checked', { order: ordering.order,
      mismatched: receipt.appImages.filter(entry => entry.status === 'mismatch').map(app => app.deployment) });
    const deployFirst = ordering.services.filter(service => service.action === 'deploy-first').map(service => service.deployment);
    const deployAfter = options.deployApps
      ? ordering.services.filter(service => ['migrate-first', 'gap'].includes(service.action)).map(service => service.deployment) : [];

    const envNeedsOutage = readOnlyLedgerCutover && !options.migrationsOnly && !options.appsOnly &&
      receipt.appImages.some(app => app.deployment === 'environment' && app.status !== 'absent');
    const startupCutoverCheck = ownerBinding?.startupCutoverCheck;
    if (startupCutoverCheck !== undefined) {
      if (!startupCutoverCheck || typeof startupCutoverCheck !== 'object' ||
          typeof startupCutoverCheck.required !== 'boolean') {
        throw new Error('Core owner upgrade startupCutoverCheck configuration is invalid.');
      }
      if (startupCutoverCheck.required) {
        if (!Number.isInteger(startupCutoverCheck.oldScheduledSeconds) ||
            startupCutoverCheck.oldScheduledSeconds <= 0 ||
            !Number.isInteger(startupCutoverCheck.newScheduledSeconds) ||
            startupCutoverCheck.newScheduledSeconds <= 0) {
          throw new Error('Startup cutover check requires positive oldScheduledSeconds and newScheduledSeconds.');
        }
      }
      if (Object.hasOwn(startupCutoverCheck, 'historicalTransition') &&
          (typeof startupCutoverCheck.historicalTransition !== 'boolean' ||
           startupCutoverCheck.historicalTransition &&
             (!isSameOriginalFinalHandoff || startupCutoverCheck.required))) {
        throw new Error('Historical startup cutover transition is valid only for a same-original final handoff.');
      }
      const hasOldReady = Object.hasOwn(startupCutoverCheck, 'oldReadySeconds');
      const hasNewReady = Object.hasOwn(startupCutoverCheck, 'newReadySeconds');
      if (hasOldReady !== hasNewReady) {
        throw new Error('Startup cutover check requires both oldReadySeconds and newReadySeconds.');
      }
      if (hasOldReady && (!Number.isInteger(startupCutoverCheck.oldReadySeconds) ||
          startupCutoverCheck.oldReadySeconds <= 0 ||
          !Number.isInteger(startupCutoverCheck.newReadySeconds) ||
          startupCutoverCheck.newReadySeconds <= 0)) {
        throw new Error('Startup cutover check requires positive oldReadySeconds and newReadySeconds.');
      }
      const hasOldTotal = Object.hasOwn(startupCutoverCheck, 'oldTotalSeconds');
      const hasNewTotal = Object.hasOwn(startupCutoverCheck, 'newTotalSeconds');
      if (hasOldTotal !== hasNewTotal) {
        throw new Error('Startup cutover check requires both oldTotalSeconds and newTotalSeconds.');
      }
      if (hasOldTotal && (!Number.isInteger(startupCutoverCheck.oldTotalSeconds) ||
          startupCutoverCheck.oldTotalSeconds <= 0 ||
          !Number.isInteger(startupCutoverCheck.newTotalSeconds) ||
          startupCutoverCheck.newTotalSeconds <= 0)) {
        throw new Error('Startup cutover check requires positive oldTotalSeconds and newTotalSeconds.');
      }
      const budgetChanged = startupCutoverCheck.oldScheduledSeconds !==
          startupCutoverCheck.newScheduledSeconds ||
        hasOldReady && startupCutoverCheck.oldReadySeconds !== startupCutoverCheck.newReadySeconds ||
        hasOldTotal && startupCutoverCheck.oldTotalSeconds !== startupCutoverCheck.newTotalSeconds;
      const historicalFinalHandoffTransition =
        isSameOriginalFinalHandoff &&
        startupCutoverCheck.required === false &&
        startupCutoverCheck.historicalTransition === true;
      if (startupCutoverCheck.required !== budgetChanged && !historicalFinalHandoffTransition) {
        throw new Error(
          'Startup cutover check required must match a scheduling, Ready, or Total budget change.');
      }
    }
    if (!options.execute) {
      // Dry run ends here, with the plan of record for an execute run.
      const mismatched = receipt.appImages.filter(entry => entry.status === 'mismatch');
      receipt.plannedSteps = options.migrationsOnly
        ? ['lock', `migration-identity-${identityState.ready ? 'verified' : 'deploy'}`, 'serviceaccount-and-egress',
          ...(receipt.brokerEgressDrift && options.reconcileBrokerEgress ? ['broker-egress-reconcile'] : []),
          `handover-${handoverNeeded ? 'run' : 'skip'}`, 'connectivity-probes',
          ...(plan.coreVersions.includes(47) ? ['terminal-cleanup-owners-check'] : []),
          ...(options.brokerDigest ? ['broker-job'] : []), 'environment-job', 'orchestrator-job',
          'events-and-sessions-job', 'cleanup', 'receipt']
        : options.appsOnly
        ? ['lock', ...(mismatched.length ? ['deploy-apps'] : []), 'readiness', 'cleanup', 'receipt']
        : options.prepareOnly
          ? ['lock', `migration-identity-${identityState.ready ? 'verified' : 'deploy'}`, 'serviceaccount-and-egress',
            ...(receipt.brokerEgressDrift && options.reconcileBrokerEgress ? ['broker-egress-reconcile'] : []),
            `handover-${handoverNeeded ? 'run' : 'skip'}`, 'cleanup', 'receipt']
          : isSameOriginalFinalHandoff ? [
          'takeover-lease', 'read-back-runtime-maps', 'readiness',
          'final-partial-handoff', 'cleanup', 'receipt',
        ] : isSuccessorResume ? [
          'takeover-lease', 'bind-successor', 'restore-original-replicas', 'readiness',
          'final-partial-handoff', 'cleanup', 'receipt',
        ] : ownerBinding ? [
          'lock', 'record-owner-upgrade', 'drain-environment-and-orchestrator',
          ...(startupCutoverCheck?.required ? ['startup-cutover-check'] : []),
          'stage-candidate-owners-at-zero',
          'activate-runtime-configs', 'connectivity-probes', 'environment-job', 'orchestrator-job',
          'events-and-sessions-job', 'restore-original-replicas', 'readiness', 'final-partial-handoff',
          'cleanup', 'receipt',
        ] : [
          'lock', `migration-identity-${identityState.ready ? 'verified' : 'deploy'}`, 'serviceaccount-and-egress',
          ...(receipt.brokerEgressDrift && options.reconcileBrokerEgress ? ['broker-egress-reconcile'] : []),
          `handover-${handoverNeeded ? 'run' : 'skip'}`, 'connectivity-probes',
          ...(deployFirst.length ? ['deploy-apps-before-migrations'] : []),
          ...(envNeedsOutage ? ['environment-drain'] : []),
            ...(plan.coreVersions.includes(47) ? ['terminal-cleanup-owners-check'] : []),
            ...(options.brokerDigest ? ['broker-job'] : []), 'environment-job', 'orchestrator-job', 'events-and-sessions-job',
          ...(deployAfter.length ? ['deploy-apps-after-migrations'] : []),
          ...(envNeedsOutage ? ['environment-restore'] : []), 'readiness', 'cleanup', 'receipt',
        ];
      log(`Dry run passed. With --execute the runner would: ${receipt.plannedSteps.join(', ')}.`);
      receipt.result = 'dry-run-passed';
      return receipt;
    }

    // ---- Execute. ----
    // Lock: creating a Lease is atomic, so a second run fails here before it changes anything.
    leaseHolder = ownerBinding ? `${ownerBinding.operationId}-${runId}` : runId;
    const nowIso = deps.now().toISOString().replace(/\.\d+Z$/, '.000000Z');
    const lease = {
      apiVersion: 'coordination.k8s.io/v1', kind: 'Lease',
      metadata: { name: LOCK_NAME, namespace: target.namespace, labels: { [RUN_LABEL]: leaseHolder } },
      spec: {
        holderIdentity: leaseHolder,
        acquireTime: nowIso,
        renewTime: nowIso,
        leaseDurationSeconds: 3600,
      },
    };
    const lock = (isSuccessorResume || isSameOriginalFinalHandoff || isSameOriginalRecordedResume)
      ? { status: 1 }
      : kubectl(['create', '-f', '-'], { input: JSON.stringify(lease) });
    const confirmTakeover = ({ takeover, originalVersion, originalHolder }) => {
      let confirmed;
      if (takeover.status === 0) {
        try { confirmed = JSON.parse(takeover.stdout || '{}'); } catch { confirmed = undefined; }
      }
      if (takeover.status !== 0 ||
          confirmed?.spec?.holderIdentity !== leaseHolder ||
          typeof confirmed.metadata?.resourceVersion !== 'string' ||
          !confirmed.metadata.resourceVersion) {
        const reread = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
        if (reread.status === 0) {
          try { confirmed = JSON.parse(reread.stdout || '{}'); } catch { confirmed = undefined; }
        }
      }
      if (takeover.status !== 0 && confirmed?.spec?.holderIdentity !== leaseHolder) {
        throw new Error(
          `Could not take over expired lease ${LOCK_NAME}: ` +
          `${redact((takeover.stderr || takeover.stdout || `exit ${takeover.status}`).trim())}`,
        );
      }
      if (confirmed?.spec?.holderIdentity !== leaseHolder ||
          typeof confirmed.metadata?.resourceVersion !== 'string' ||
          !confirmed.metadata.resourceVersion ||
          takeover.status === 0 &&
            confirmed.metadata.resourceVersion === originalVersion) {
        throw new Error(`Could not confirm takeover of expired lease ${LOCK_NAME}.`);
      }
      adoptedOwnerLock = true;
      displacedLeaseHolder = originalHolder;
      lockHeld = true;
      preWriteGuardActive = true;
      leaseResourceVersion = confirmed.metadata.resourceVersion;
    };
    if (lock.status === 0 && typeof options.ownerUpgrade?.verifyUnderLock === 'function') {
      lockHeld = true;
      preWriteGuardActive = true;
    }
    if (lock.status !== 0) {
      const held = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
      if (isSameOriginalFinalHandoff && held.status !== 0) {
        throw new Error(`Same-original final handoff requires an existing expired ${LOCK_NAME} lease.`);
      }
      if (isSuccessorResume && held.status !== 0) {
        throw new Error(`Successor core owner upgrade requires an existing expired ${LOCK_NAME} lease.`);
      }
      if (isSameOriginalRecordedResume && held.status !== 0) {
        throw new Error(`Same-original recorded resume requires an existing expired ${LOCK_NAME} lease.`);
      }
      let existingLease;
      try { existingLease = JSON.parse(held.stdout || '{}'); } catch { existingLease = {}; }
      const holder = existingLease.spec?.holderIdentity;
      const duration = Number(existingLease.spec?.leaseDurationSeconds ?? 3600) * 1000;
      const renewed = Date.parse(existingLease.spec?.renewTime ?? existingLease.spec?.acquireTime ?? '');
      const expired = Number.isFinite(renewed) && deps.now().getTime() >= renewed + duration;
      if (isSameOriginalFinalHandoff) {
        if (!expired || !existingLease.metadata?.resourceVersion ||
            !isSameOriginalOperationHolder(holder, ownerBinding.operationId) ||
            !isSameOriginalOperationHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId)) {
          throw new Error(
            `Cannot take over ${LOCK_NAME} (${holder ?? 'unknown holder'}). ` +
            'Wait for the existing lease to expire and confirm the same original operation holder is inactive.',
          );
        }
        verifyNoActiveManagedMigrations(kubectl);
        verifySettledOwnerWorkAndProof(kubectl, {
          originalOperationId: ownerBinding.operationId,
          observedHolder: holder,
          originalOwnerImages: ownerBinding.images,
          committedPlan,
          expectedPlanSha256,
          stateData,
          extraScopes: [
            stateData['ownerUpgrade.holder'],
            runIdFromHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId),
            leaseHolder,
            runId,
          ],
        });
        const takeover = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
          { op: 'test', path: '/metadata/resourceVersion', value: existingLease.metadata.resourceVersion },
          { op: 'test', path: '/spec/holderIdentity', value: holder },
          { op: 'replace', path: '/spec/holderIdentity', value: leaseHolder },
          { op: 'replace', path: '/spec/renewTime', value: lease.spec.renewTime },
          { op: 'replace', path: '/spec/acquireTime', value: lease.spec.acquireTime },
          { op: 'replace', path: '/spec/leaseDurationSeconds', value: 3600 },
        ]), '-o', 'json']);
        confirmTakeover({
          takeover,
          originalVersion: existingLease.metadata.resourceVersion,
          originalHolder: holder,
        });
      } else if (isSameOriginalRecordedResume) {
        if (!expired || !existingLease.metadata?.resourceVersion ||
            holder !== stateData['ownerUpgrade.holder']) {
          throw new Error(
            `Cannot take over ${LOCK_NAME} (${holder ?? 'unknown holder'}). ` +
            'Wait for the original recorded lease to expire.',
          );
        }
        verifyNoActiveManagedMigrations(kubectl);
        verifyNoActiveOwnerWork(kubectl, [
          ownerBinding.operationId, holder, runIdFromHolder(holder, ownerBinding.operationId),
          leaseHolder, runId,
        ]);
        verifyRecordedOwnerDeploymentsMatch(kubectl, stateData);
        const takeover = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
          { op: 'test', path: '/metadata/resourceVersion', value: existingLease.metadata.resourceVersion },
          { op: 'test', path: '/spec/holderIdentity', value: holder },
          { op: 'replace', path: '/spec/holderIdentity', value: leaseHolder },
          { op: 'replace', path: '/spec/renewTime', value: lease.spec.renewTime },
          { op: 'replace', path: '/spec/acquireTime', value: lease.spec.acquireTime },
          { op: 'replace', path: '/spec/leaseDurationSeconds', value: 3600 },
        ]), '-o', 'json']);
        confirmTakeover({
          takeover,
          originalVersion: existingLease.metadata.resourceVersion,
          originalHolder: holder,
        });
      } else if (isSuccessorResume) {
        const expectedPrefix = `${ownerBinding.operationId}-`;
        if (!expired || !existingLease.metadata?.resourceVersion ||
            !String(holder ?? '').startsWith(expectedPrefix)) {
          throw new Error(
            `Cannot take over ${LOCK_NAME} (${holder ?? 'unknown holder'}). ` +
            'Wait for the existing lease to expire and confirm the prior run is inactive.',
          );
        }
        verifySettledOwnerWorkAndProof(kubectl, {
          originalOperationId: ownerBinding.operationId,
          successorOperationId: ownerBinding.successorOperationId,
          observedHolder: holder,
          originalOwnerImages: ownerBinding.originalOwnerImages,
          committedPlan,
          expectedPlanSha256,
          stateData,
          extraScopes: [
            ownerBinding.replaceFailedSuccessor?.ownerUpgrade?.successorOperationId,
            stateData['ownerUpgrade.holder'],
            runIdFromHolder(stateData['ownerUpgrade.holder'], ownerBinding.operationId),
            leaseHolder,
            runId,
          ],
        });
        const takeover = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
          { op: 'test', path: '/metadata/resourceVersion', value: existingLease.metadata.resourceVersion },
          { op: 'test', path: '/spec/holderIdentity', value: holder },
          { op: 'replace', path: '/spec/holderIdentity', value: leaseHolder },
          { op: 'replace', path: '/spec/renewTime', value: lease.spec.renewTime },
          { op: 'replace', path: '/spec/acquireTime', value: lease.spec.acquireTime },
          { op: 'replace', path: '/spec/leaseDurationSeconds', value: 3600 },
        ]), '-o', 'json']);
        confirmTakeover({
          takeover,
          originalVersion: existingLease.metadata.resourceVersion,
          originalHolder: holder,
        });
      } else {
        const sameOperation = ownerBinding && stateData['ownerUpgrade.operationId'] === ownerBinding.operationId &&
          String(holder).startsWith(`${ownerBinding.operationId}-`);
        let settled = false;
        if (sameOperation) {
          try {
            verifyNoActiveOwnerWork(kubectl, [
              ownerBinding.operationId, holder, runId, previousOwnerHolder,
            ]);
            settled = true;
          } catch {
            settled = false;
          }
        }
        if (!sameOperation || !options.ownerUpgrade?.resumeOwnerUpgrade || !expired || !settled ||
            !existingLease.metadata?.resourceVersion) {
          throw new Error(`Another maintenance run holds ${LOCK_NAME} (${holder ?? 'unknown holder'}). ` +
            'Wait for its lease to expire, then use --resume-core-owner-upgrade after proving the prior run is inactive.');
        }
        const takeover = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
          { op: 'test', path: '/metadata/resourceVersion', value: existingLease.metadata.resourceVersion },
          { op: 'test', path: '/spec/holderIdentity', value: holder },
          { op: 'replace', path: '/spec/holderIdentity', value: leaseHolder },
          { op: 'replace', path: '/spec/renewTime', value: lease.spec.renewTime },
          { op: 'replace', path: '/spec/acquireTime', value: lease.spec.acquireTime },
        ]), '-o', 'json']);
        confirmTakeover({
          takeover,
          originalVersion: existingLease.metadata.resourceVersion,
          originalHolder: holder,
        });
      }
    }
    if (!leaseResourceVersion) {
      const leaseRead = kubectl(['get', 'lease', LOCK_NAME, '-o', 'jsonpath={.metadata.resourceVersion}']);
      leaseResourceVersion = must(leaseRead, `Could not read lease ${LOCK_NAME} resourceVersion`).stdout.trim();
    }
    lockHeld = true;
    if (receipt.ownerUpgrade) receipt.ownerUpgrade.leaseHolder = leaseHolder;
    step(adoptedOwnerLock ? 'lock-resumed' : 'lock-acquired', { lease: LOCK_NAME, holder: leaseHolder });
    const heartbeatLease = () => {
      if (!ownerBinding) return;
      const result = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
        { op: 'test', path: '/metadata/resourceVersion', value: leaseResourceVersion },
        { op: 'test', path: '/spec/holderIdentity', value: leaseHolder },
        { op: 'replace', path: '/spec/renewTime',
          value: deps.now().toISOString().replace(/\.\d+Z$/, '.000000Z') },
      ]), '-o', 'json']);
      must(result, `Could not renew lease ${LOCK_NAME}`);
      leaseResourceVersion = JSON.parse(result.stdout || '{}').metadata?.resourceVersion ?? leaseResourceVersion;
    };

    // Re-read state and named Environment container under the maintenance lock before any mutation.
    const hasVerifyUnderLock = typeof options.ownerUpgrade?.verifyUnderLock === 'function';
    const useRawMaintenanceStateUnderLock =
      isSameOriginalRecordedResume ||
      options.ownerUpgrade?.useRawMaintenanceStateReadOptions === true;
    const liveStateRes = kubectl(
      ['get', 'configmap', STATE_NAME, '-o', 'json'],
      hasVerifyUnderLock && !useRawMaintenanceStateUnderLock
        ? OWNER_UPGRADE_STATE_READ_OPTIONS
        : MAINTENANCE_STATE_READ_OPTIONS,
    );
    let liveStateData = {};
    let liveStateResourceVersion;
    let liveConsumeGuardFingerprints = {};
    if (liveStateRes.status === 0) {
      const parsedLiveState = JSON.parse(liveStateRes.stdout);
      const liveStateObj = hasVerifyUnderLock && !useRawMaintenanceStateUnderLock
        ? projectOwnerUpgradeMaintenanceStateConfigMap(parsedLiveState)
        : parsedLiveState;
      liveStateData = liveStateObj.data ?? {};
      liveStateResourceVersion = liveStateObj.metadata?.resourceVersion;
      liveConsumeGuardFingerprints = liveStateObj.consumeGuardFingerprints ?? {};
    } else if (!/NotFound/i.test(liveStateRes.stderr ?? '')) {
      throw new Error(`Could not reread ${STATE_NAME} under lock: ${redact((liveStateRes.stderr ?? '').trim())}`);
    }
    const recoveryKeys = [
      ...(isSuccessorResume ? successorRecordKeys : ROLL_FORWARD_KEYS.filter(key => key !== 'rollForward.since')),
      'orchestrator.schema',
    ];
    for (const key of recoveryKeys) {
      if ((liveStateData[key] ?? undefined) !== (stateData[key] ?? undefined))
        throw new Error(`Cluster state (${key}) changed before acquiring the maintenance lock; rerun maintenance.`);
    }
    if (!options.prepareOnly && !options.migrationsOnly) {
      const preflightEnv = receipt.appImages.find(app => app.deployment === 'environment');
      const liveEnv = checkAppImages(kubectl, options).find(app => app.deployment === 'environment');
      if ((liveEnv?.running ?? undefined) !== (preflightEnv?.running ?? undefined))
        throw new Error('Deployment environment image changed before acquiring the maintenance lock; rerun maintenance.');
      if (readOnlyLedgerCutover && preflightEnv?.status === 'absent' && readNonTerminalEnvironmentPods(kubectl).length > 0)
        throw new Error('Non-terminal environment pods appeared before acquiring the maintenance lock; rerun maintenance.');
    } else if (options.migrationsOnly && readOnlyLedgerCutover) {
      const liveEnv = checkAppImages(kubectl, options).find(app => app.deployment === 'environment');
      if (liveEnv && liveEnv.status !== 'absent')
        throw new Error('The Environment Policy ledger cutover changes grants at schema 18 and requires --deploy-apps on an existing Environment deployment.');
      if (readNonTerminalEnvironmentPods(kubectl).length > 0)
        throw new Error('The Environment Policy ledger cutover requires zero non-terminal environment pods for --migrations-only.');
    }

    // Merges keys into the state ConfigMap, creating it when missing. A null value removes a key.
    // A merge patch keeps every key this call does not name, so the handover record, the schema
    // versions, and the roll-forward record never overwrite one another.
    const updateState = (data, action) => {
      const existing = kubectl(['get', 'configmap', STATE_NAME, '-o', 'name']);
      if (existing.status === 0) {
        preWriteGuardActive = false;
        must(kubectl(['patch', 'configmap', STATE_NAME, '--type', 'merge', '-p', JSON.stringify({ data })]), action);
        return;
      }
      if (!/NotFound/i.test(existing.stderr ?? '')) throw new Error(`${action}: ${redact((existing.stderr ?? '').trim())}`);
      preWriteGuardActive = false;
      must(kubectl(['create', '-f', '-'], { input: JSON.stringify({ apiVersion: 'v1', kind: 'ConfigMap',
        metadata: { name: STATE_NAME, namespace: target.namespace },
        data: Object.fromEntries(Object.entries(data).filter(([, value]) => value !== null)) }) }), action);
    };
    const clearRollForward = () => {
      updateState(Object.fromEntries([
        ...P1_JOBS.map(job => `rollForward.${job.key}`),
        'rollForward.runId',
        'rollForward.since',
        'rollForward.planSha256',
        'rollForward.environmentPriorReplicas',
      ].map(key => [key, null])), 'Could not clear the roll-forward record');
      step('roll-forward-cleared');
    };
    if (hasVerifyUnderLock) {
      await options.ownerUpgrade.verifyUnderLock({
        liveStateData,
        consumeGuardFingerprints: liveConsumeGuardFingerprints,
      });
    }
    if (ownerBinding) {
      for (const job of P1_JOBS) {
        const live = readOwnerDeployment(kubectl, job.key);
        if (live.metadata.uid !== ownerPreflightDeployments[job.key].metadata.uid)
          throw new Error(`Deployment ${job.key} was replaced after preflight; rerun the core owner upgrade.`);
      }
      if (isSameOriginalRecordedResume) {
        if (!liveStateResourceVersion) {
          throw new Error(`ConfigMap ${STATE_NAME} is missing metadata.resourceVersion under lock.`);
        }
        verifySameOriginalRecordedOwnerUpgradeState(liveStateData, ownerBinding);
        verifyNoActiveManagedMigrations(kubectl);
        verifyNoActiveOwnerWork(kubectl, [
          ownerBinding.operationId, displacedLeaseHolder,
          runIdFromHolder(displacedLeaseHolder, ownerBinding.operationId),
          leaseHolder, runId,
        ]);
        verifyRecordedOwnerDeploymentsMatch(kubectl, liveStateData);
        const holderPatch = [
          { op: 'test', path: '/metadata/resourceVersion', value: liveStateResourceVersion },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.holder'), value: displacedLeaseHolder },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.runId'), value: stateData['ownerUpgrade.runId'] },
          { op: 'replace', path: jsonPatchPointer('ownerUpgrade.holder'), value: leaseHolder },
          { op: 'replace', path: jsonPatchPointer('ownerUpgrade.runId'), value: runId },
        ];
        must(kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify(holderPatch)]),
          'Could not record the active same-original recorded resume holder');
        sameOriginalHolderCommitted = true;
        ownerOperationState = {
          ...Object.fromEntries(Object.entries(liveStateData).filter(([key]) => key.startsWith('ownerUpgrade.'))),
          'ownerUpgrade.holder': leaseHolder,
          'ownerUpgrade.runId': runId,
        };
        step('owner-upgrade-resumed', { operationId: ownerBinding.operationId });
      } else if (isSameOriginalFinalHandoff) {
        if (!liveStateResourceVersion) {
          throw new Error(`ConfigMap ${STATE_NAME} is missing metadata.resourceVersion under lock.`);
        }
        verifySameOriginalFinalHandoffState(liveStateData, ownerBinding, committedPlan, stateData['ownerUpgrade.holder']);
        verifyNoActiveManagedMigrations(kubectl);
        verifySettledOwnerWorkAndProof(kubectl, {
          originalOperationId: ownerBinding.operationId,
          observedHolder: leaseHolder,
          originalOwnerImages: ownerBinding.images,
          committedPlan,
          expectedPlanSha256,
          stateData: liveStateData,
          extraScopes: [
            liveStateData['ownerUpgrade.holder'],
            runIdFromHolder(liveStateData['ownerUpgrade.holder'], ownerBinding.operationId),
            displacedLeaseHolder,
            runIdFromHolder(displacedLeaseHolder, ownerBinding.operationId),
            runId,
          ],
        });
        verifySettledOwnerDeploymentsMatch(kubectl, liveStateData, ownerBinding);
        verifyStoppedWorkloadForFinalHandoff(kubectl, 'identity-broker', ownerBinding.stoppedWorkloadsGuard?.['identity-broker']);
        verifyStoppedWorkloadForFinalHandoff(kubectl, 'projects-config', ownerBinding.stoppedWorkloadsGuard?.['projects-config']);
        const holderPatch = [
          { op: 'test', path: '/metadata/resourceVersion', value: liveStateResourceVersion },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.holder'), value: stateData['ownerUpgrade.holder'] },
          { op: 'replace', path: jsonPatchPointer('ownerUpgrade.holder'), value: leaseHolder },
        ];
        must(kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify(holderPatch)]),
          'Could not record the active same-original final handoff holder');
        sameOriginalHolderCommitted = true;
        ownerOperationState = {
          ...Object.fromEntries(Object.entries(liveStateData).filter(([key]) => key.startsWith('ownerUpgrade.'))),
          'ownerUpgrade.holder': leaseHolder,
        };
        step('owner-upgrade-resumed', { operationId: ownerBinding.operationId });
      } else if (isSuccessorResume) {
        if (!liveStateResourceVersion) {
          throw new Error(`ConfigMap ${STATE_NAME} is missing metadata.resourceVersion under lock.`);
        }
        verifySuccessorStateEvidence(liveStateData, ownerBinding, committedPlan);
        for (const key of SUCCESSOR_PREFLIGHT_EVIDENCE_KEYS) {
          if ((liveStateData[key] ?? undefined) !== (stateData[key] ?? undefined)) {
            throw new Error(`Cluster state (${key}) changed before acquiring the maintenance lock; rerun maintenance.`);
          }
          if (ownerBinding.preflightSuccessorEvidence &&
              (liveStateData[key] ?? undefined) !== (ownerBinding.preflightSuccessorEvidence[key] ?? undefined)) {
            throw new Error(`Cluster state (${key}) changed after deploy-kustomize preflight; rerun maintenance.`);
          }
        }
        if (hasPendingRecovery) verifySuccessorRollForwardRecord(liveStateData, ownerBinding, expectedPlanSha256);
        verifySettledOwnerWorkAndProof(kubectl, {
          originalOperationId: ownerBinding.operationId,
          successorOperationId: ownerBinding.successorOperationId,
          observedHolder: leaseHolder,
          originalOwnerImages: ownerBinding.originalOwnerImages,
          committedPlan,
          expectedPlanSha256,
          stateData: liveStateData,
          extraScopes: [
            ownerBinding.replaceFailedSuccessor?.ownerUpgrade?.successorOperationId,
            liveStateData['ownerUpgrade.holder'],
            runIdFromHolder(liveStateData['ownerUpgrade.holder'], ownerBinding.operationId),
            displacedLeaseHolder,
            runIdFromHolder(displacedLeaseHolder, ownerBinding.operationId),
            runId,
          ],
        });
        if (ownerBinding.replaceFailedSuccessor) {
          validatedOwnerDeployments = verifyFailedSuccessorClusterState(kubectl, liveStateData, ownerBinding);
        }
        const liveStaleSuccessor = isStaleSuccessorBinding(liveStateData);
        const shouldBindSuccessor = Boolean(ownerBinding.replaceFailedSuccessor) ||
          !liveStateData['ownerUpgrade.successorOperationId'] ||
          liveStaleSuccessor;
        const successorBindEntries = {
          'ownerUpgrade.holder': leaseHolder,
          ...(shouldBindSuccessor ? {
            'ownerUpgrade.successorOperationId': ownerBinding.successorOperationId,
            'ownerUpgrade.successorSha': ownerBinding.candidateSha,
            'ownerUpgrade.successorTree': ownerBinding.candidateTree,
            'ownerUpgrade.successorImages': JSON.stringify(ownerBinding.images),
            'ownerUpgrade.successorFinalImages': JSON.stringify(ownerBinding.finalImages),
            'ownerUpgrade.successorFinalSpecSha256': ownerBinding.finalSpecSha256,
            'ownerUpgrade.successorBoundAt': deps.now().toISOString(),
          } : {}),
        };
        const bindPatch = [
          { op: 'test', path: '/metadata/resourceVersion', value: liveStateResourceVersion },
          ...Object.entries(successorBindEntries).map(([key, value]) => ({
            op: 'add',
            path: `/data/${key.replaceAll('~', '~0').replaceAll('/', '~1')}`,
            value,
          })),
          ...(liveStaleSuccessor
            ? OWNER_CLOSURE_KEYS
              .filter(key => Object.hasOwn(liveStateData, key))
              .map(key => ({
                op: 'remove',
                path: `/data/${key.replaceAll('~', '~0').replaceAll('/', '~1')}`,
              }))
            : []),
        ];
        must(kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify(bindPatch)]),
          'Could not persist the successor core owner upgrade binding');
        ownerOperationState = {
          ...Object.fromEntries(
            Object.entries(liveStateData).filter(([key]) =>
              key.startsWith('ownerUpgrade.') &&
              !(liveStaleSuccessor && OWNER_CLOSURE_KEYS.includes(key))),
          ),
          ...successorBindEntries,
        };
        step('owner-upgrade-successor-bound', {
          operationId: ownerBinding.operationId,
          successorOperationId: ownerBinding.successorOperationId,
        });
      } else {
        const liveIsClosedRefused = liveStateData['ownerUpgrade.phase'] === 'closed' &&
          Boolean(liveStateData['ownerUpgrade.refusalReason']);
        const existing = liveStateData['ownerUpgrade.operationId'] === ownerBinding.operationId && !liveIsClosedRefused
          ? liveStateData['ownerUpgrade.operationId']
          : undefined;
        if (!existing) {
          ownerOperationState = {
            'ownerUpgrade.operationId': ownerBinding.operationId,
            'ownerUpgrade.candidateSha': ownerBinding.candidateSha,
            'ownerUpgrade.candidateTree': ownerBinding.candidateTree,
            'ownerUpgrade.target': ownerBinding.target,
            'ownerUpgrade.planSha256': ownerBinding.planSha256,
            'ownerUpgrade.finalSpecSha256': ownerBinding.finalSpecSha256,
            'ownerUpgrade.finalImages': JSON.stringify(ownerBinding.finalImages),
            'ownerUpgrade.startedAt': deps.now().toISOString(),
            'ownerUpgrade.phase': 'recorded',
            'ownerUpgrade.runId': runId,
            'ownerUpgrade.holder': leaseHolder,
            ...Object.fromEntries([
              ...SUCCESSOR_BINDING_KEYS,
              ...OWNER_CLOSURE_KEYS,
              ...STARTUP_CUTOVER_PROOF_KEYS,
            ].map(key => [key, null])),
            'ownerUpgrade.startupCutoverPlannedReadyBudgets':
              Object.hasOwn(startupCutoverCheck ?? {}, 'oldReadySeconds')
                ? `${startupCutoverCheck.oldReadySeconds}->${startupCutoverCheck.newReadySeconds}`
                : null,
            'ownerUpgrade.startupCutoverPlannedTotalBudgets':
              Object.hasOwn(startupCutoverCheck ?? {}, 'oldTotalSeconds')
                ? `${startupCutoverCheck.oldTotalSeconds}->${startupCutoverCheck.newTotalSeconds}`
                : null,
            ...Object.fromEntries(P1_JOBS.flatMap(job => [
              [`ownerUpgrade.job.${job.key}`, null],
              [`ownerUpgrade.completed.${job.key}`, null],
            ])),
            ...Object.fromEntries(P1_JOBS.flatMap(job => {
              const live = ownerPreflightDeployments[job.key];
              return [
                [`ownerUpgrade.image.${job.key}`, ownerBinding.images[job.key]],
                [`ownerUpgrade.deployment.${job.key}.uid`, live.metadata.uid],
                [`ownerUpgrade.deployment.${job.key}.replicas`, String(live.spec.replicas)],
                [`ownerUpgrade.deployment.${job.key}.originalTemplateSha256`, templateSha256(live)],
              ];
            })),
          };
          updateState(ownerOperationState, 'Could not record the core owner upgrade operation');
          step('owner-upgrade-recorded', { operationId: ownerBinding.operationId });
        } else {
          ownerOperationState = Object.fromEntries(Object.entries(liveStateData)
            .filter(([key]) => key.startsWith('ownerUpgrade.')));
          step('owner-upgrade-resumed', { operationId: ownerBinding.operationId });
        }
        updateState({ 'ownerUpgrade.holder': leaseHolder }, 'Could not record the active upgrade holder');
      }
      for (const job of P1_JOBS) {
        const expectedUid = ownerOperationState[`ownerUpgrade.deployment.${job.key}.uid`];
        const replicas = ownerOperationState[`ownerUpgrade.deployment.${job.key}.replicas`];
        if (expectedUid !== readOwnerDeployment(kubectl, job.key).metadata.uid || !/^\d+$/.test(replicas ?? ''))
          throw new Error(`Core owner upgrade cannot resume deployment/${job.key}; its UID or original replicas drifted.`);
      }
      receipt.ownerUpgrade.retainedJobs = Object.fromEntries(
        P1_JOBS.map(job => [job.key, ownerOperationState[`ownerUpgrade.job.${job.key}`]]).filter(([, v]) => Boolean(v)),
      );
    }

    // Sets the pinned image on the named Deployments. Only the service container, which is named
    // after its Deployment, changes; a future sidecar or init container keeps its own image.
    const deployImages = deployments => {
      for (const app of receipt.appImages.filter(entry => deployments.includes(entry.deployment))) {
        must(kubectl(['set', 'image', `deployment/${app.deployment}`, `${app.deployment}=${app.expected}`]),
          `Could not set the image of Deployment ${app.deployment}`);
        step('app-image-set', { deployment: app.deployment, from: app.running, to: app.expected });
        app.deployed = true;
      }
    };
    // Waits, within the readiness time limit, until every existing service is ready on the image
    // it should run: the pinned digest when this run deployed it, otherwise the image it ran.
    // Readiness is the end-to-end check, because each readiness probe verifies its schema.
    // After the schema moved, a failure tells the operator to roll forward, never back.
    const waitReady = ({ afterMigration, envPriorReplicas }) => {
      for (const app of receipt.appImages.filter(entry => entry.status !== 'absent')) {
        const wanted = app.deployed || app.status === 'match' ? app.expected : app.running;
        if (app.deployment === 'environment' && envPriorReplicas === 0) {
          if (readEnvironmentDesiredReplicas(kubectl) !== 0 || readNonTerminalEnvironmentPods(kubectl).length > 0)
            throw new Error('Deployment environment did not remain at 0 replicas.');
        } else {
          const rollout = kubectl(['rollout', 'status', `deployment/${app.deployment}`, `--timeout=${options.readinessTimeoutSeconds}s`]);
          if (rollout.status !== 0)
            throw new Error(`Deployment ${app.deployment} did not become ready within ${options.readinessTimeoutSeconds} seconds: ` +
              `${redact((rollout.stderr || rollout.stdout || '').trim())}` + (afterMigration
              ? '. The schema is already migrated. Do not roll back; rerun the same command to roll forward to the same digests.' : ''));
        }
        const image = must(kubectl(['get', 'deployment', app.deployment, '-o',
          `jsonpath={.spec.template.spec.containers[?(@.name=="${app.deployment}")].image}`]),
        `Could not read Deployment ${app.deployment}`).stdout.trim();
        if (image !== wanted) throw new Error(`Deployment ${app.deployment} runs ${image}, not ${wanted}.`);
        if (app.deployment === 'environment' && readOnlyLedgerCutover && envPriorReplicas !== 0) {
          const podsResult = must(kubectl(['get', 'pods', '-l', 'agentweaver.io/workload=environment', '-o', 'json']),
            'Could not read environment pods after rollout');
          let pods;
          try {
            pods = JSON.parse(podsResult.stdout);
          } catch {
            throw new Error('Could not parse environment pods after rollout.');
          }
          requireGuardAwareOwnerPods(pods, 'environment', wanted);
        }
        step('app-ready', { deployment: app.deployment, image });
      }
    };

    // Apps-only: the schema is already where these images expect it, so only the services move.
    // A rerun on matching images just re-checks readiness. Success clears any roll-forward record.
    if (options.appsOnly) {
      deployImages(receipt.appImages.filter(entry => entry.status === 'mismatch').map(app => app.deployment));
      waitReady({ afterMigration: Object.keys(pendingImages).length > 0 });
      if (Object.keys(pendingImages).length) clearRollForward();
      receipt.result = 'succeeded';
      return receipt;
    }

    // Migration identity and federated credential. When preflight found both in place, the run
    // uses them as they are, so a workload identity needs no Azure deployment rights. Otherwise a
    // person deploys the declarative template; a rerun of it changes nothing. A brand-new
    // federated credential needs time before AKS tokens are accepted.
    let wroteRollForward = false;
    let envPriorReplicas;
    if (!isSuccessorResume && !isSameOriginalFinalHandoff) {
    let deployment;
    if (identityState.ready) {
      deployment = { name: migrationIdentityName(target), clientId: identityState.clientId,
        principalObjectId: identityState.principalObjectId, serviceAccount: 'p1-postgres-migration' };
    } else {
      const tags = JSON.parse(must(exec('az', ['group', 'show', '--name', target.resourceGroup,
        '--query', 'tags', '-o', 'json']), 'Could not read resource group tags').stdout || '{}') ?? {};
      deployment = JSON.parse(must(exec('az', ['deployment', 'group', 'create',
        '--resource-group', target.resourceGroup, '--name', 'p1-postgres-migration-identity',
        '--template-file', IDENTITY_TEMPLATE, '--parameters', `tags=${JSON.stringify(tags)}`, `sourceSha=${head}`,
        ...(target.resourceGroup === 'agentweaver' ? [] : [`namePrefix=${target.resourceGroup}`]),
        '--query', 'properties.outputs.migrationIdentity.value', '-o', 'json'], { cwd: repoRoot, timeout: 600_000 }),
      'Migration identity deployment failed').stdout);
    }
    if (deployment.name !== migrationIdentityName(target) || !GUID.test(deployment.clientId ?? '') ||
        !GUID.test(deployment.principalObjectId ?? '') || deployment.serviceAccount !== 'p1-postgres-migration')
      throw new Error('The migration identity deployment returned an unexpected identity.');
    receipt.migrationIdentity = { clientId: deployment.clientId, principalObjectId: deployment.principalObjectId };
    step('migration-identity-ready', { created: !identityState.exists, deployed: !identityState.ready });
    if (!identityState.ready) await deps.sleep(60_000);

    // ServiceAccount with the real client ID, and the P1 egress. Server-side apply is idempotent.
    const migrationAccount = structuredClone(serviceAccount);
    migrationAccount.metadata.annotations['azure.workload.identity/client-id'] = deployment.clientId;
    for (const [resource, label] of [[migrationAccount, 'ServiceAccount'], [p1Egress, 'egress policy']])
      must(kubectl(['apply', '--server-side', '--field-manager', 'agentweaver-db-maintenance', '-f', '-'],
        { input: JSON.stringify(resource) }), `Could not apply the P1 migration ${label}`);
    step('serviceaccount-and-egress-applied');

    if (receipt.brokerEgressDrift && options.reconcileBrokerEgress) {
      must(kubectl(['apply', '--server-side', '--force-conflicts', '--field-manager', 'agentweaver-db-maintenance', '-f', '-'],
        { input: JSON.stringify(brokerEgress) }), 'Could not reconcile the Broker egress policy');
      step('broker-egress-reconciled');
    }

    // Ownership handover. auto runs it once per migration principal and records that in a
    // ConfigMap; the Jobs still prove ownership because they fail without it. Preflight decided
    // whether it is needed and that the signed-in account can run it.
    if (handoverNeeded) {
      const principal = name => {
        const value = must(exec('az', ['identity', 'show', '--resource-group', target.resourceGroup, '--name', name,
          '--query', 'principalId', '-o', 'tsv']), `Could not read ${name}`).stdout.trim();
        if (!GUID.test(value)) throw new Error(`${name} has no principal ID.`);
        return value;
      };
      // The relay creates its own pod and ConfigMap, verifies the Broker bootstrap read-only,
      // runs the handover, and always removes what it created.
      const relay = await deps.relay({
        repoRoot, resourceGroup: target.resourceGroup, subscriptionId: target.subscriptionId,
        tenantId: target.tenantId, clusterName: target.clusterName, postgresHost: target.postgresHost,
        adminUsername: options.postgresAdmin ?? account.user?.name,
        runtimePrincipalObjectId: principal(`${target.resourceGroup}-id-identity-broker`),
        migrationPrincipalObjectId: principal(`${target.resourceGroup}-id-identity-broker-migration`),
        verifyOnly: true,
        p1OwnershipHandover: { migrationPrincipalObjectId: deployment.principalObjectId },
      });
      receipt.handover = { readback: relay.p1OwnershipHandover?.readback, relayCleanup: relay.cleanup };
      updateState({ handoverPrincipalObjectId: deployment.principalObjectId, handoverRunId: runId,
        handoverAt: deps.now().toISOString() }, 'Could not record the handover state');
      step('ownership-handover-verified');
    } else {
      step('ownership-handover-skipped', { reason: options.handover === 'skip' ? 'requested' : 'already recorded' });
    }

    // Prepare-only ends once the identity, its network path, and schema ownership are in place.
    if (options.prepareOnly) {
      receipt.result = 'succeeded';
      return receipt;
    }

    // Connectivity probes: before any migration Job, prove that each egress policy in use admits
    // DNS for the PostgreSQL name (with its CNAME chain) and TCP 5432. A policy change since the
    // last good run shows up here, not as a half-finished migration.
    const workloads = [...(options.brokerDigest ? ['identity-broker-migration'] : []), 'p1-postgres-migration'];
    for (const workload of workloads) {
      const name = `${workload}-probe-${runId}`;
      must(kubectl(['create', '-f', '-'], { input: JSON.stringify(connectivityProbeJob({
        name, workload, runId, host: target.postgresHost, namespace: target.namespace })) }),
      `Could not create probe Job ${name}`);
      createdJobs.push(name);
      const outcome = await waitForJob(kubectl, deps, name, 180);
      const logs = kubectl(['logs', `job/${name}`, '--tail=-1']).stdout ?? '';
      if (outcome !== 'complete' || !logs.includes(`${CONNECTIVITY_MARKER} host=${target.postgresHost}`))
        throw new Error(`Connectivity probe under ${workload} egress failed (${outcome}):\n${redact(logs.trim())}`);
      // Keep the resolved CNAME chain, such as the private link name, as evidence.
      const canonicalNames = [...logs.matchAll(/canonical name = (\S+?)\.?$/gm)].map(match => match[1]);
      step('connectivity-verified', { workload, canonicalNames });
    }

    if (ownerBinding && !ownerMigrationsSettled) {
      const preDrainDeployments = Object.fromEntries(P1_JOBS.map(job => [job.key, readOwnerDeployment(kubectl, job.key)]));
      const readStateWithVersion = () => {
        const res = kubectl(['get', 'configmap', STATE_NAME, '-o', 'json'], MAINTENANCE_STATE_READ_OPTIONS);
        if (res.status !== 0) {
          throw new Error(`Could not read ${STATE_NAME}: ${redact((res.stderr || res.stdout || '').trim())}`);
        }
        const parsed = JSON.parse(res.stdout || '{}');
        const rv = parsed?.metadata?.resourceVersion;
        if (typeof rv !== 'string' || !rv.length) {
          throw new Error(`ConfigMap ${STATE_NAME} is missing metadata.resourceVersion.`);
        }
        return { data: parsed.data ?? {}, resourceVersion: rv };
      };
      const requirePreMutationAuthority = stateObj => {
        const d = stateObj.data;
        if (d['ownerUpgrade.operationId'] !== ownerBinding.operationId ||
            d['ownerUpgrade.holder'] !== leaseHolder ||
            d['ownerUpgrade.phase'] !== 'draining' ||
            d['ownerUpgrade.target'] !== ownerBinding.target ||
            d['ownerUpgrade.candidateSha'] !== ownerBinding.candidateSha ||
            d['ownerUpgrade.candidateTree'] !== ownerBinding.candidateTree ||
            hasOwnerCandidateMutationProgress(d)) {
          throw new Error(`Core owner upgrade state changed before candidate staging; retaining state and lock.`);
        }
        for (const job of P1_JOBS) {
          const live = readOwnerDeployment(kubectl, job.key);
          const expectedUid = d[`ownerUpgrade.deployment.${job.key}.uid`];
          const expectedTemplateHash = d[`ownerUpgrade.deployment.${job.key}.originalTemplateSha256`];
          if (live.metadata.uid !== expectedUid ||
              (expectedTemplateHash && templateSha256(live) !== expectedTemplateHash)) {
            throw new Error(`Deployment ${job.key} identity or original template changed before candidate staging; retaining state and lock.`);
          }
        }
        if (ROLL_FORWARD_KEYS.some(key => Object.hasOwn(d, key) && d[key] !== undefined)) {
          throw new Error(`Core owner upgrade has pending rollForward keys; retaining state and lock.`);
        }
        const leaseRead = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
        if (leaseRead.status !== 0) {
          throw new Error(`Could not verify ${LOCK_NAME} ownership before candidate changes.`);
        }
        const heldLease = JSON.parse(leaseRead.stdout || '{}');
        if (heldLease?.spec?.holderIdentity !== leaseHolder) {
          throw new Error(`Maintenance lock ${LOCK_NAME} is held by ${heldLease?.spec?.holderIdentity ?? 'unknown'}, not ${leaseHolder}.`);
        }
      };
      const refuseStartupCutoverBeforeCandidateChanges = (reason, checkJobName) => {
        const recoveryErrors = [];
        try {
          if (checkJobName) {
            const deleted = kubectl(['delete', 'job', checkJobName, '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s']);
            receipt.cleanup[`job/${checkJobName}`] = deleted.status === 0;
            if (deleted.status !== 0) {
              throw new Error(`Could not delete startup cutover check Job ${checkJobName}.`);
            }
            const jobCheck = kubectl(['get', 'job', checkJobName, '--ignore-not-found', '-o', 'json']);
            if (jobCheck.status !== 0 || (jobCheck.stdout ?? '').trim().length > 0) {
              throw new Error(`Startup cutover check Job ${checkJobName} is still present after deletion.`);
            }
            const activePods = readActiveJobPods(kubectl, checkJobName);
            if (activePods.length > 0) {
              throw new Error(`Startup cutover check Job ${checkJobName} still has active pods.`);
            }
          }
          const initialState = readStateWithVersion();
          requirePreMutationAuthority(initialState);
          for (const job of P1_JOBS) {
            const prior = preDrainDeployments[job.key];
            const live = readOwnerDeployment(kubectl, job.key);
            if (live.metadata.uid !== prior.metadata.uid ||
                JSON.stringify(live.spec?.template) !== JSON.stringify(prior.spec?.template)) {
              throw new Error(`Deployment ${job.key} identity or template changed before candidate staging; retaining state and lock.`);
            }
          }
          for (const workload of ['environment', 'orchestrator']) {
            const expectedReplicas = Number(ownerOperationState[`ownerUpgrade.deployment.${workload}.replicas`]);
            const prior = preDrainDeployments[workload];
            must(kubectl(['patch', 'deployment', workload, '--type', 'merge', '-p',
              JSON.stringify({ spec: { replicas: expectedReplicas } })]),
            `Could not restore deployment/${workload} replicas to ${expectedReplicas}`);
            const restored = readOwnerDeployment(kubectl, workload);
            if (restored.spec.replicas !== expectedReplicas ||
                restored.metadata.uid !== prior.metadata.uid ||
                JSON.stringify(restored.spec?.template) !== JSON.stringify(prior.spec?.template)) {
              throw new Error(`Deployment ${workload} did not read back at ${expectedReplicas} replicas with unchanged template.`);
            }
          }
          const closeState = readStateWithVersion();
          requirePreMutationAuthority(closeState);
          const closedAt = deps.now().toISOString();
          const patchOps = [
            { op: 'test', path: '/metadata/resourceVersion', value: closeState.resourceVersion },
            { op: 'test', path: jsonPatchPointer('ownerUpgrade.operationId'), value: ownerBinding.operationId },
            { op: 'test', path: jsonPatchPointer('ownerUpgrade.holder'), value: leaseHolder },
            { op: 'test', path: jsonPatchPointer('ownerUpgrade.phase'), value: 'draining' },
            { op: 'replace', path: jsonPatchPointer('ownerUpgrade.phase'), value: 'closed' },
            { op: Object.hasOwn(closeState.data, 'ownerUpgrade.completedAt') ? 'replace' : 'add', path: jsonPatchPointer('ownerUpgrade.completedAt'), value: closedAt },
            { op: Object.hasOwn(closeState.data, 'ownerUpgrade.refusalReason') ? 'replace' : 'add', path: jsonPatchPointer('ownerUpgrade.refusalReason'), value: 'startup-cutover-unresolved' },
          ];
          must(kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify(patchOps)]),
            'Could not close guarded operation state after early refusal');
          const leaseRead = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
          if (leaseRead.status !== 0) {
            throw new Error(`Could not verify ${LOCK_NAME} before release.`);
          }
          const heldLease = JSON.parse(leaseRead.stdout || '{}');
          if (heldLease?.spec?.holderIdentity !== leaseHolder) {
            throw new Error(`Maintenance lock ${LOCK_NAME} holder changed before release.`);
          }
          must(kubectl(['delete', 'lease', LOCK_NAME]), `Could not release ${LOCK_NAME} after early refusal`);
          earlyRefusalCleaned = true;
          receipt.ownerUpgrade.refusalCleaned = true;
          step('startup-cutover-refusal-recovered', { operationId: ownerBinding.operationId });
        } catch (recoveryError) {
          earlyRefusalCleaned = false;
          receipt.ownerUpgrade.refusalCleaned = false;
          recoveryErrors.push(redact(recoveryError.message));
        }
        if (recoveryErrors.length > 0) {
          throw new Error(`${reason}; early-refusal recovery kept state and lock: ${recoveryErrors.join('; ')}`);
        }
        throw new Error(reason);
      };

      const candidateMutationStarted =
        ['staging-candidates', 'owners-staged-at-zero', 'runtime-configs-ready'].includes(
          ownerOperationState['ownerUpgrade.phase']) ||
        Boolean(ownerOperationState['ownerUpgrade.candidateMutationStartedAt']) ||
        P1_JOBS.some(job => Boolean(ownerOperationState[`ownerUpgrade.job.${job.key}`]) ||
          Boolean(ownerOperationState[`ownerUpgrade.completed.${job.key}`]));

      if (candidateMutationStarted) {
        if (startupCutoverCheck?.required) {
          const expectedBudgets = `${startupCutoverCheck.oldScheduledSeconds}->${startupCutoverCheck.newScheduledSeconds}`;
          const expectedReadyBudgets = Object.hasOwn(startupCutoverCheck, 'oldReadySeconds')
            ? `${startupCutoverCheck.oldReadySeconds}->${startupCutoverCheck.newReadySeconds}`
            : undefined;
          const expectedTotalBudgets = Object.hasOwn(startupCutoverCheck, 'oldTotalSeconds')
            ? `${startupCutoverCheck.oldTotalSeconds}->${startupCutoverCheck.newTotalSeconds}`
            : undefined;
          if (ownerOperationState['ownerUpgrade.startupCutoverVerifiedOperationId'] !== ownerBinding.operationId ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedTarget'] !== ownerBinding.target ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedCandidateSha'] !== ownerBinding.candidateSha ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedCandidateTree'] !== ownerBinding.candidateTree ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedOrchestratorDigest'] !== options.orchestratorDigest ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedBudgets'] !== expectedBudgets ||
              ownerOperationState['ownerUpgrade.startupCutoverPlannedReadyBudgets'] !== expectedReadyBudgets ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedReadyBudgets'] !== expectedReadyBudgets ||
              ownerOperationState['ownerUpgrade.startupCutoverPlannedTotalBudgets'] !== expectedTotalBudgets ||
              ownerOperationState['ownerUpgrade.startupCutoverVerifiedTotalBudgets'] !== expectedTotalBudgets) {
            throw new Error(
              'Core owner upgrade already entered candidate mutation without matching startup cutover proof; retaining state and lock.');
          }
        }
      } else {
        for (const job of P1_JOBS) {
          const expectedTemplateHash = ownerOperationState[`ownerUpgrade.deployment.${job.key}.originalTemplateSha256`];
          if (expectedTemplateHash && templateSha256(preDrainDeployments[job.key]) !== expectedTemplateHash) {
            throw new Error(`Deployment ${job.key} template changed before drain; retaining state and lock.`);
          }
        }
      }

      for (const workload of ['environment', 'orchestrator']) {
        const desired = readOwnerDeployment(kubectl, workload);
        if (desired.spec.replicas !== 0) {
          must(kubectl(['patch', 'deployment', workload, '--type', 'merge', '-p',
            JSON.stringify({ spec: { replicas: 0 } })]),
          `Could not stop deployment/${workload}`);
        }
      }
      if (!candidateMutationStarted) {
        updateState({ 'ownerUpgrade.phase': 'draining' }, 'Could not record the owner drain phase');
      }
      const drainDeadline = deps.now().getTime() + options.readinessTimeoutSeconds * 1000;
      for (;;) {
        const active = ['environment', 'orchestrator'].flatMap(workload =>
          readOwnerPods(kubectl, workload).map(pod => `${workload}/${pod.metadata?.name ?? 'unknown'}`));
        if (active.length === 0) break;
        if (deps.now().getTime() >= drainDeadline)
          throw new Error(`Timed out waiting for core owners to drain: ${active.join(', ')}.`);
        heartbeatLease();
        await deps.sleep(5_000);
      }
      step('core-owners-drained');
      if (startupCutoverCheck?.required && !candidateMutationStarted) {
        const orchestratorJobTemplate = pick(p1Resources, 'Job', 'orchestrator-migration');
        const checkJob = prepareStartupCutoverCheckJob(orchestratorJobTemplate, {
          image: imageReference('Agentweaver.Orchestrator', options.orchestratorDigest),
          runId,
          clientId: deployment.clientId,
        });
        const checkJobName = checkJob.metadata.name;
        try {
          requirePreMutationAuthority(readStateWithVersion());
        } catch (error) {
          refuseStartupCutoverBeforeCandidateChanges(redact(error.message), null);
        }
        must(kubectl(['create', '-f', '-'], { input: JSON.stringify(checkJob) }),
          `Could not create startup cutover check Job ${checkJobName}`);
        createdJobs.push(checkJobName);
        const outcome = await waitForJob(kubectl, deps, checkJobName, options.jobTimeoutSeconds);
        const checkLogs = kubectl(['logs', `job/${checkJobName}`, '--tail=-1']).stdout ?? '';
        let parsedCheck;
        try {
          parsedCheck = parseStartupCutoverMarker(checkLogs);
        } catch (parseError) {
          refuseStartupCutoverBeforeCandidateChanges(
            `Startup cutover check failed (${outcome}): ${parseError.message}`,
            checkJobName);
        }
        receipt.ownerUpgrade.startupCutoverCheck = {
          ...parsedCheck,
          oldScheduledSeconds: startupCutoverCheck.oldScheduledSeconds,
          newScheduledSeconds: startupCutoverCheck.newScheduledSeconds,
          ...(Object.hasOwn(startupCutoverCheck, 'oldReadySeconds') ? {
            oldReadySeconds: startupCutoverCheck.oldReadySeconds,
            newReadySeconds: startupCutoverCheck.newReadySeconds,
          } : {}),
          ...(Object.hasOwn(startupCutoverCheck, 'oldTotalSeconds') ? {
            oldTotalSeconds: startupCutoverCheck.oldTotalSeconds,
            newTotalSeconds: startupCutoverCheck.newTotalSeconds,
          } : {}),
        };
        if (outcome !== 'complete' || parsedCheck.status !== 'ready') {
          refuseStartupCutoverBeforeCandidateChanges(
            `Startup cutover check refused rollout (${outcome}): ` +
            `unresolvedRootContinuations=${parsedCheck.unresolvedRootContinuations}, ` +
            `unresolvedChildContinuations=${parsedCheck.unresolvedChildContinuations}, ` +
            `unresolvedProviderAttempts=${parsedCheck.unresolvedProviderAttempts}, ` +
            `unresolvedLateCleanups=${parsedCheck.unresolvedLateCleanups}, ` +
            `unresolvedNonReadyLeases=${parsedCheck.unresolvedNonReadyLeases}, ` +
            `healthyReadyPlacements=${parsedCheck.healthyReadyPlacements}, ` +
            `settledHistory=${parsedCheck.settledHistory}`,
            checkJobName);
        }
        const removedCheckJob = kubectl(['delete', 'job', checkJobName, '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s']);
        receipt.cleanup[`job/${checkJobName}`] = removedCheckJob.status === 0;
        if (removedCheckJob.status !== 0 || readActiveJobPods(kubectl, checkJobName).length > 0) {
          refuseStartupCutoverBeforeCandidateChanges(
            `Could not confirm cleanup of startup cutover check Job ${checkJobName}.`,
            checkJobName);
        }
        const verifiedState = readStateWithVersion();
        requirePreMutationAuthority(verifiedState);
        for (const workload of ['environment', 'orchestrator']) {
          const live = readOwnerDeployment(kubectl, workload);
          if (live.spec.replicas !== 0 || readOwnerPods(kubectl, workload).length !== 0) {
            throw new Error(`Deployment ${workload} did not remain stopped at zero after startup cutover check.`);
          }
        }
        const proofEntries = {
          'ownerUpgrade.startupCutoverVerifiedOperationId': ownerBinding.operationId,
          'ownerUpgrade.startupCutoverVerifiedRunId': runId,
          'ownerUpgrade.startupCutoverVerifiedTarget': ownerBinding.target,
          'ownerUpgrade.startupCutoverVerifiedCandidateSha': ownerBinding.candidateSha,
          'ownerUpgrade.startupCutoverVerifiedCandidateTree': ownerBinding.candidateTree,
          'ownerUpgrade.startupCutoverVerifiedOrchestratorDigest': options.orchestratorDigest,
          'ownerUpgrade.startupCutoverVerifiedBudgets':
            `${startupCutoverCheck.oldScheduledSeconds}->${startupCutoverCheck.newScheduledSeconds}`,
          ...(Object.hasOwn(startupCutoverCheck, 'oldReadySeconds') ? {
            'ownerUpgrade.startupCutoverPlannedReadyBudgets':
              `${startupCutoverCheck.oldReadySeconds}->${startupCutoverCheck.newReadySeconds}`,
          } : {}),
          ...(Object.hasOwn(startupCutoverCheck, 'oldReadySeconds') ? {
            'ownerUpgrade.startupCutoverVerifiedReadyBudgets':
              `${startupCutoverCheck.oldReadySeconds}->${startupCutoverCheck.newReadySeconds}`,
          } : {}),
          ...(Object.hasOwn(startupCutoverCheck, 'oldTotalSeconds') ? {
            'ownerUpgrade.startupCutoverPlannedTotalBudgets':
              `${startupCutoverCheck.oldTotalSeconds}->${startupCutoverCheck.newTotalSeconds}`,
          } : {}),
          ...(Object.hasOwn(startupCutoverCheck, 'oldTotalSeconds') ? {
            'ownerUpgrade.startupCutoverVerifiedTotalBudgets':
              `${startupCutoverCheck.oldTotalSeconds}->${startupCutoverCheck.newTotalSeconds}`,
          } : {}),
          'ownerUpgrade.startupCutoverVerifiedAt': deps.now().toISOString(),
        };
        const proofPatch = [
          { op: 'test', path: '/metadata/resourceVersion', value: verifiedState.resourceVersion },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.operationId'), value: ownerBinding.operationId },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.holder'), value: leaseHolder },
          { op: 'test', path: jsonPatchPointer('ownerUpgrade.phase'), value: 'draining' },
          ...Object.entries(proofEntries).map(([key, value]) => ({
            op: Object.hasOwn(verifiedState.data, key) ? 'replace' : 'add',
            path: jsonPatchPointer(key),
            value,
          })),
        ];
        must(kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify(proofPatch)]),
          'Could not record the startup cutover verification proof');
        step('startup-cutover-verified', receipt.ownerUpgrade.startupCutoverCheck);
      }
      if (!candidateMutationStarted) {
        updateState({
          'ownerUpgrade.phase': 'staging-candidates',
          'ownerUpgrade.candidateMutationStartedAt': deps.now().toISOString(),
        }, 'Could not record candidate mutation boundary');
      }
      if (options.ownerUpgrade.prepareAgentHostRevision) {
        heartbeatLease();
        await options.ownerUpgrade.prepareAgentHostRevision();
        heartbeatLease();
      }
      for (const job of P1_JOBS) {
        const desired = structuredClone(options.ownerUpgrade.deployments[job.key]);
        desired.spec.replicas = 0;
        const live = readOwnerDeployment(kubectl, job.key);
        desired.metadata.uid = live.metadata.uid;
        desired.metadata.resourceVersion = live.metadata.resourceVersion;
        must(kubectl(['replace', '-f', '-'], { input: JSON.stringify(desired) }),
          `Could not stage candidate deployment/${job.key}`);
      }
      updateState({ 'ownerUpgrade.phase': 'owners-staged-at-zero' },
        'Could not record the staged owner templates');
      step('candidate-owner-templates-staged', { replicas: 0 });
      for (const workload of ['environment', 'orchestrator']) {
        const live = readOwnerDeployment(kubectl, workload);
        if (live.spec.replicas !== 0 || readOwnerPods(kubectl, workload).length !== 0)
          throw new Error(`Deployment ${workload} did not remain stopped at zero.`);
      }
      if (options.ownerUpgrade.prepareOwnerRuntime) {
        heartbeatLease();
        await options.ownerUpgrade.prepareOwnerRuntime();
        heartbeatLease();
      }
      updateState({ 'ownerUpgrade.phase': 'runtime-configs-ready' },
        'Could not record the owner runtime configuration');
      step('owner-runtime-configs-ready');
    }

    // Deploy-first services move to images that accept the current schema, so they stay ready
    // through the migration. They must be ready before any Job runs; if they are not, nothing in
    // the database has changed yet, unless an earlier run already moved it (roll-forward record).
    if (deployFirst.length && !ownerBinding) {
      deployImages(deployFirst);
      waitReady({ afterMigration: Object.keys(pendingImages).length > 0 });
    }

    const envAppForCutover = receipt.appImages.find(app => app.deployment === 'environment');
    const existingEnvironmentCutover = readOnlyLedgerCutover && !options.migrationsOnly &&
      envAppForCutover && envAppForCutover.status !== 'absent';
    const core047Workloads = readOnlyLedgerCutover && !options.migrationsOnly
      ? ['orchestrator']
      : ['orchestrator', 'environment'];
    const requireStoppedCoreOwners = () => {
      for (const workload of ['environment', 'orchestrator']) {
        const desiredImage = ownerBinding.images[workload];
        const live = readOwnerDeployment(kubectl, workload);
        const container = live.spec?.template?.spec?.containers?.find(item => item.name === workload);
        if (live.spec.replicas !== 0 || container?.image !== desiredImage ||
            readOwnerPods(kubectl, workload).length !== 0) {
          throw new Error(`Core 047 requires stopped candidate deployment/${workload} with image ${desiredImage}.`);
        }
      }
    };
    if (ownerBinding && plan.coreVersions.includes(47) && !ownerMigrationsSettled) {
      requireStoppedCoreOwners();
      step('terminal-cleanup-owners-checked', { stopped: true });
    } else if (plan.coreVersions.includes(47)) {
      const ownerImages = checkAppImages(kubectl, options)
        .filter(app => core047Workloads.includes(app.deployment));
      if (existingEnvironmentCutover) {
        const orchApp = ownerImages.find(owner => owner.deployment === 'orchestrator');
        if (!orchApp || orchApp.status !== 'match')
          throw new Error('Update the orchestrator Deployment to the reviewed image before Core 047.');
      }
      for (const app of ownerImages.filter(owner => owner.status === 'mismatch')) {
        throw new Error(`Update the ${app.deployment} Deployment to the reviewed image before Core 047.`);
      }
      for (const workload of core047Workloads) {
        const job = P1_JOBS.find(entry => entry.key === workload);
        const result = must(kubectl([
          'get', 'pods', '-l', `agentweaver.io/workload=${workload}`, '-o', 'json',
        ]), `Could not read ${workload} pods before Core 047`);
        let pods;
        try {
          pods = JSON.parse(result.stdout);
        } catch {
          throw new Error(`Could not verify ${workload} pods before Core 047.`);
        }
        requireGuardAwareOwnerPods(pods, workload, imageReference(job.component, options[job.digestOption]));
      }
      if (!readOnlyLedgerCutover || options.migrationsOnly) {
        step('terminal-cleanup-owners-checked');
      }
    }

    if (existingEnvironmentCutover) {
      const currentReplicas = readEnvironmentDesiredReplicas(kubectl);
      envPriorReplicas = pendingEnvPriorReplicas !== undefined
        ? Number(pendingEnvPriorReplicas)
        : currentReplicas;
      updateState({
        ...Object.fromEntries(P1_JOBS.map(item => [
          `rollForward.${item.key}`,
          imageReference(item.component, options[item.digestOption]),
        ])),
        'rollForward.planSha256': expectedPlanSha256,
        'rollForward.environmentPriorReplicas': String(envPriorReplicas),
        'rollForward.runId': runId,
        'rollForward.since': deps.now().toISOString(),
      }, 'Could not record the Policy ledger cutover recovery state');
      wroteRollForward = true;

      if (currentReplicas !== 0) {
        must(kubectl(['patch', 'deployment', 'environment', '--type', 'merge', '-p',
          JSON.stringify({ spec: { replicas: 0 } })]),
        'Could not scale deployment/environment to 0 before Policy ledger cutover');
      }
      const drainDeadline = Date.now() + options.readinessTimeoutSeconds * 1000;
      let drained = false;
      while (Date.now() <= drainDeadline) {
        if (readNonTerminalEnvironmentPods(kubectl).length === 0) {
          drained = true;
          break;
        }
        await deps.sleep(5_000);
      }
      if (!drained)
        throw new Error(`Timed out waiting for deployment/environment pods to stop within ${options.readinessTimeoutSeconds} seconds.`);
      if (readEnvironmentDesiredReplicas(kubectl) !== 0 || readNonTerminalEnvironmentPods(kubectl).length > 0)
        throw new Error('Deployment environment did not remain drained at 0 replicas and 0 non-terminal pods.');
      step('environment-drained', { priorReplicas: envPriorReplicas });
      if (plan.coreVersions.includes(47))
        step('terminal-cleanup-owners-checked');
    } else if (readOnlyLedgerCutover && !options.migrationsOnly && plan.coreVersions.includes(47)) {
      if (readNonTerminalEnvironmentPods(kubectl).length > 0)
        throw new Error('The Environment Policy ledger cutover requires zero non-terminal environment pods when deployment/environment is absent.');
      step('terminal-cleanup-owners-checked');
    }

    const brokerPriorReplicas = {};
    let brokerTargetImage;
    let projectsSettlementJob;
    if (options.brokerDigest) {
      const verifyCapability = deps.verifyImageCapability ?? (async ({ image, capability }) => {
        const readImage = deps.readImage ?? (ref => verifyServiceRegistryImage(ref));
        const { sourceSha, sourceTree } = await readImage(image);
        if (!/^[0-9a-f]{40}$/.test(sourceSha ?? '')) {
          throw new Error(`Image ${image} has no valid source commit label for ${capability}.`);
        }
        exec('git', ['fetch', '--quiet', '--no-tags', 'origin', '+refs/heads/v1:refs/remotes/origin/v1'],
          { cwd: repoRoot });
        if (exec('git', ['merge-base', '--is-ancestor', sourceSha, 'refs/remotes/origin/v1'], { cwd: repoRoot }).status !== 0) {
          throw new Error(`Image ${image} commit ${sourceSha} is not an ancestor of origin/v1.`);
        }
        if (sourceTree !== undefined) {
          const treeCheck = exec('git', ['rev-parse', '--verify', `${sourceSha}^{tree}`], { cwd: repoRoot });
          if (treeCheck.status !== 0 || treeCheck.stdout.trim() !== sourceTree) {
            throw new Error(`Image ${image} tree ${sourceTree} does not match commit ${sourceSha}.`);
          }
        }
        if (capability === 'identity-broker-disable-fence') {
          if (exec('git', ['cat-file', '-e', `${sourceSha}:services/identity/Agentweaver.Identity.Broker/Migrations/20261124020000_AddCredentialDisableClaims.cs`],
            { cwd: repoRoot }).status !== 0) {
            throw new Error(`Identity Broker rollback guard blocks ${image} (${sourceSha}): database requires AddCredentialDisableClaims.`);
          }
          return;
        }
        if (capability === 'projects-config-settlement') {
          const shown = exec('git', ['show', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/Program.cs`],
            { cwd: repoRoot });
          if (shown.status !== 0 || !shown.stdout.includes('--settle-credential-operations')) {
            throw new Error(`Projects & Config image ${image} (${sourceSha}) does not support --settle-credential-operations.`);
          }
          return;
        }
        throw new Error(`Unknown capability ${capability}.`);
      });

      brokerTargetImage = imageReference('Agentweaver.Identity.Broker', options.brokerDigest);
      if (stateData['identityBroker.disableFenceRequired'] === 'true') {
        await verifyCapability({ image: brokerTargetImage, capability: 'identity-broker-disable-fence' });
      }

      const restoreAnnotation = 'agentweaver.io/local-deploy-restore-replicas';
      const pcDepRes = kubectl(['get', 'deployment', 'projects-config', '--ignore-not-found=true', '-o', 'json']);
      if (pcDepRes.stdout?.trim()) {
        const pcDep = JSON.parse(pcDepRes.stdout);
        const pcImage = pcDep.spec?.template?.spec?.containers?.[0]?.image;
        if (!pcImage) throw new Error('Could not read live deployment/projects-config image before Broker migration.');
        await verifyCapability({ image: pcImage, capability: 'projects-config-settlement' });
        const pcClientId = must(kubectl(['get', 'serviceaccount', 'projects-config-migration', '-o',
          'jsonpath={.metadata.annotations.azure\\.workload\\.identity/client-id}']),
        'ServiceAccount/projects-config-migration has no configured workload identity client ID').stdout.trim();
        if (!GUID.test(pcClientId)) throw new Error('ServiceAccount/projects-config-migration has an invalid client ID.');
        const pcTemplate = parseKustomizeResources(applyTargetValues(
          readFileSync(join(repoRoot, 'deploy', 'k8s', 'migrations', 'projects-config', 'job.yaml'), 'utf8'),
          targetValuePairs(target.resourceGroup))).items[0];
        const pcJob = prepareJob(pcTemplate, { name: `projects-config-credential-settlement-${runId}`, image: pcImage, runId });
        const pcContainer = pcJob.spec.template.spec.containers[0];
        pcContainer.command = ['dotnet', 'Agentweaver.Projects.Config.dll', '--settle-credential-operations'];
        const pcEnv = pcContainer.env.find(entry => entry.name === 'ProjectsConfig__Migration__WorkloadIdentity__ClientId');
        if (pcEnv) pcEnv.value = pcClientId;
        projectsSettlementJob = pcJob;
        const pcMarker = pcDep.metadata?.annotations?.[restoreAnnotation];
        brokerPriorReplicas['projects-config'] = typeof pcMarker === 'string' && /^\d+$/.test(pcMarker)
          ? Number(pcMarker)
          : (Number.isInteger(pcDep.spec?.replicas) ? pcDep.spec.replicas : 1);
      }

      const ibDepRes = kubectl(['get', 'deployment', 'identity-broker', '--ignore-not-found=true', '-o', 'json']);
      if (ibDepRes.stdout?.trim()) {
        const ibDep = JSON.parse(ibDepRes.stdout);
        const ibMarker = ibDep.metadata?.annotations?.[restoreAnnotation];
        brokerPriorReplicas['identity-broker'] = typeof ibMarker === 'string' && /^\d+$/.test(ibMarker)
          ? Number(ibMarker)
          : (Number.isInteger(ibDep.spec?.replicas) ? ibDep.spec.replicas : 1);
      }

      for (const [deploymentName, priorCount] of Object.entries(brokerPriorReplicas)) {
        must(kubectl(['annotate', `deployment/${deploymentName}`, `${restoreAnnotation}=${priorCount}`, '--overwrite']),
          `Could not save deployment/${deploymentName} replicas before Identity Broker migration`);
        must(kubectl(['scale', `deployment/${deploymentName}`, '--replicas=0']),
          `Could not stop deployment/${deploymentName} before Identity Broker migration`);
        const stopDeadline = Date.now() + 120_000;
        let stopped = false;
        while (Date.now() < stopDeadline) {
          const podsRes = must(kubectl(['get', 'pods', '-l', `app.kubernetes.io/name=${deploymentName}`, '-o', 'json']),
            `Could not check ${deploymentName} pods`);
          const items = JSON.parse(podsRes.stdout || '{}').items ?? [];
          if (!items.some(p => p.metadata?.labels?.['agentweaver.io/migration'] !== 'projects-config')) {
            stopped = true;
            break;
          }
          await deps.sleep(5_000);
        }
        if (!stopped) {
          throw new Error(`Timed out waiting for deployment/${deploymentName} pods to stop.`);
        }
      }

      updateState({ 'identityBroker.disableFenceRequired': 'true' },
        'Could not record identityBroker.disableFenceRequired in state ConfigMap');
    }

    // Migration Jobs run one at a time, in prerequisite order: Broker, Environment, Core, Events.
    const jobs = [
      ...(options.brokerDigest ? [{ key: 'identity-broker', template: brokerJobTemplate,
        image: imageReference('Agentweaver.Identity.Broker', options.brokerDigest) }] : []),
      ...P1_JOBS.map(job => ({ ...job, template: pick(p1Resources, 'Job', job.jobName),
        image: imageReference(job.component, options[job.digestOption]), clientId: deployment.clientId,
        versions: plan[job.planVersions] })),
    ];
    for (const job of jobs) {
      if (ownerBinding &&
          ownerOperationState?.['ownerUpgrade.operationId'] === ownerBinding.operationId &&
          ownerOperationState?.[`ownerUpgrade.completed.${job.key}`] === 'true') {
        const settledJob = ownerOperationState[`ownerUpgrade.job.${job.key}`];
        if (settledJob && kubectl(['get', 'job', settledJob, '-o', 'name']).status === 0)
          createdJobs.push(settledJob);
        step(`${job.key}-migration-already-settled`, {
          job: settledJob,
        });
        continue;
      }
      if (job.key === P1_JOBS[0].key) {
        if (!wroteRollForward && deployAfter.length) {
          updateState({
            ...Object.fromEntries(P1_JOBS.map(item => [
              `rollForward.${item.key}`,
              imageReference(item.component, options[item.digestOption]),
            ])),
            'rollForward.planSha256': expectedPlanSha256,
            'rollForward.runId': runId,
            'rollForward.since': deps.now().toISOString(),
          }, 'Could not record the roll-forward images');
          wroteRollForward = true;
        }
        if (readOnlyLedgerCutover) {
          if (!options.migrationsOnly && envAppForCutover && envAppForCutover.status !== 'absent') {
            if (readEnvironmentDesiredReplicas(kubectl) !== 0 || readNonTerminalEnvironmentPods(kubectl).length > 0)
              throw new Error('Deployment environment was scaled or has active pods immediately before environment-migration.');
          } else {
            const liveEnv = checkAppImages(kubectl, options).find(app => app.deployment === 'environment');
            if ((liveEnv && liveEnv.status !== 'absent') || readNonTerminalEnvironmentPods(kubectl).length > 0)
              throw new Error('Deployment environment or active environment pods appeared immediately before environment-migration.');
          }
        }
        // A planned readiness gap starts when the owner schema starts to move.
        if (ordering.order === 'planned-readiness-gap')
          receipt.readinessGap = { planned: true, deployments: ordering.services.filter(service => service.action === 'gap')
            .map(service => service.deployment), startedAt: deps.now().toISOString() };
      }
      const name = ownerBinding
        ? `${job.template.metadata.name}-${ownerBinding.operationId}`
        : `${job.template.metadata.name}-${runId}`;
      const manifestRunId = ownerBinding?.operationId ?? runId;
      const manifest = prepareJob(job.template, { name, image: job.image, runId: manifestRunId, clientId: job.clientId });
      if (ownerBinding) {
        delete manifest.spec.ttlSecondsAfterFinished;
        const recordedName = ownerOperationState[`ownerUpgrade.job.${job.key}`];
        if (recordedName && recordedName !== name)
          throw new Error(`Core owner upgrade Job ${job.key} identity drifted from ${recordedName}.`);
        updateState({
          [`ownerUpgrade.job.${job.key}`]: name,
          'ownerUpgrade.phase': `${job.key}-job-recorded`,
        }, `Could not record Job ${name} identity before create`);
        ownerOperationState[`ownerUpgrade.job.${job.key}`] = name;
      }
      if (ownerBinding && job.key === 'orchestrator') {
        requireStoppedCoreOwners();
        step('core-owners-rechecked', { before: name });
      }
      const created = kubectl(['create', '-f', '-'], { input: JSON.stringify(manifest) });
      if (created.status === 0) {
        createdJobs.push(name);
      } else if (ownerBinding) {
        const existing = kubectl(['get', 'job', name, '-o', 'json']);
        if (/NotFound/i.test(existing.stderr ?? '')) {
          throw new Error(`Recorded Job ${name} is missing after its create. Do not recreate it; ` +
            'inspect the API audit or mark the operation for manual recovery.');
        }
        let existingJob;
        try { existingJob = JSON.parse(existing.stdout || '{}'); } catch { existingJob = {}; }
        const existingImage = existingJob.spec?.template?.spec?.containers?.[0]?.image;
        const existingRun = existingJob.spec?.template?.metadata?.labels?.[RUN_LABEL];
        if (existing.status !== 0 || existingImage !== job.image || existingRun !== manifestRunId) {
          throw new Error(`Could not settle Job ${name} after an uncertain create: ` +
            redact((created.stderr || created.stdout || 'Job identity is unknown').trim()));
        }
        createdJobs.push(name);
        step(`${job.key}-job-adopted`, { job: name });
      } else {
        must(created, `Could not create Job ${name}`);
      }
      const outcome = ownerBinding
        ? (await waitForRecordedJob(kubectl, deps, name, options.jobTimeoutSeconds, heartbeatLease)).state.toLowerCase()
        : await waitForJob(kubectl, deps, name, options.jobTimeoutSeconds);
      const logs = kubectl(['logs', `job/${name}`, '--tail=-1']).stdout ?? '';
      if (outcome !== 'complete') throw new Error(`Job ${name} ${outcome}. Last log lines:\n${redact(logs.split(/\r?\n/).slice(-20).join('\n'))}`);
      // The Broker migrator has no marker; its zero exit is the documented success signal.
      const marker = job.versions ? verifyGrantsMarker(logs, { service: job.key, schema: job.schema, versions: job.versions, planSha256: expectedPlanSha256 }) : undefined;
      if (ownerBinding) {
        updateState({
          [`ownerUpgrade.completed.${job.key}`]: 'true',
          'ownerUpgrade.phase': `${job.key}-settled`,
        }, `Could not record settled Job ${name}`);
        ownerOperationState[`ownerUpgrade.completed.${job.key}`] = 'true';
        receipt.ownerUpgrade.retainedJobs = {
          ...(receipt.ownerUpgrade.retainedJobs ?? {}),
          [job.key]: name,
        };
      }
      step(`${job.key}-migrated`, { job: name, image: job.image, ...(marker ? { marker } : {}) });
      if (job.key === 'identity-broker' && projectsSettlementJob) {
        const settleName = projectsSettlementJob.metadata.name;
        must(kubectl(['create', '-f', '-'], { input: JSON.stringify(projectsSettlementJob) }),
          `Could not create settlement Job ${settleName}`);
        createdJobs.push(settleName);
        const settleOutcome = await waitForJob(kubectl, deps, settleName, options.jobTimeoutSeconds);
        const settleLogs = kubectl(['logs', `job/${settleName}`, '--tail=-1']).stdout ?? '';
        if (settleOutcome !== 'complete') {
          throw new Error(`Settlement Job ${settleName} ${settleOutcome}. Last log lines:\n${redact(settleLogs.split(/\r?\n/).slice(-20).join('\n'))}`);
        }
        step('projects-config-credential-operations-settled', { job: settleName });
      }
    }
    if (options.brokerDigest && brokerPriorReplicas['identity-broker'] !== undefined) {
      must(kubectl(['set', 'image', 'deployment/identity-broker', `identity-broker=${brokerTargetImage}`]),
        'Could not update deployment/identity-broker image after credential migration');
    }
    for (const [deploymentName, priorCount] of Object.entries(brokerPriorReplicas)) {
      must(kubectl(['scale', `deployment/${deploymentName}`, `--replicas=${priorCount}`]),
        `Could not restore deployment/${deploymentName} replicas to ${priorCount}`);
      if (priorCount > 0) {
        must(kubectl(['rollout', 'status', `deployment/${deploymentName}`, '--timeout=5m']),
          `Deployment ${deploymentName} did not become ready after credential settlement`);
      }
      must(kubectl(['annotate', `deployment/${deploymentName}`, 'agentweaver.io/local-deploy-restore-replicas-']),
        `Could not clear deployment/${deploymentName} restore-replicas annotation`);
    }
    // The verified markers prove each schema now equals the plan, so record its version. Later
    // runs use it to tell whether a target image accepts the current schema.
    updateState(Object.fromEntries(P1_JOBS.map(job => [`${job.key}.schema`, String(Math.max(...plan[job.planVersions]))])),
      'Could not record the schema versions');
    }

    if (ownerBinding) {
      if (isSameOriginalFinalHandoff) {
        verifySettledOwnerDeploymentsMatch(kubectl, ownerOperationState, ownerBinding);
        const ownerEnvReplicas = Number(ownerOperationState['ownerUpgrade.deployment.environment.replicas']);
        waitReady({ afterMigration: true, envPriorReplicas: ownerEnvReplicas });
        step('core-owners-ready', { operationId: ownerBinding.operationId });
      } else {
      if (options.ownerUpgrade.prepareOwnerRuntime) {
        heartbeatLease();
        prepareRuntimeResult = await options.ownerUpgrade.prepareOwnerRuntime({
          ...(validatedOwnerDeployments ? { validatedOwnerDeployments } : {}),
        });
        if (validatedOwnerDeployments && prepareRuntimeResult?.updatedOwnerDeployments) {
          for (const [key, updated] of Object.entries(prepareRuntimeResult.updatedOwnerDeployments)) {
            if (!validatedOwnerDeployments[key] || !updated?.uid || !updated?.resourceVersion ||
                updated.uid !== validatedOwnerDeployments[key].uid) {
              throw new Error(`Deployment ${key} identity changed during owner runtime preparation.`);
            }
            validatedOwnerDeployments[key] = { uid: updated.uid, resourceVersion: updated.resourceVersion };
          }
        }
        heartbeatLease();
      }
      if (!isSuccessorResume || ownerOperationState['ownerUpgrade.phase'] !== 'owners-ready') {
        updateState({ 'ownerUpgrade.phase': 'migrations-settled' },
          'Could not record settled core owner migrations');
      }
      const ownerEnvReplicas = Number(ownerOperationState['ownerUpgrade.deployment.environment.replicas']);
      for (const job of P1_JOBS) {
        if (job.key === 'orchestrator' && ownerEnvReplicas !== 0) {
          const envRollout = kubectl([
            'rollout', 'status', 'deployment/environment', `--timeout=${options.readinessTimeoutSeconds}s`,
          ]);
          if (envRollout.status !== 0) {
            throw new Error(
              `Deployment environment did not become ready within ${options.readinessTimeoutSeconds} seconds: ` +
              `${redact((envRollout.stderr || envRollout.stdout || '').trim())}. ` +
              'The schema is already migrated. Do not roll back; rerun the same command to roll forward to the same digests.');
          }
        }
        const replicas = Number(ownerOperationState[`ownerUpgrade.deployment.${job.key}.replicas`]);
        const desired = structuredClone(options.ownerUpgrade.deployments[job.key]);
        desired.spec.replicas = replicas;
        if (validatedOwnerDeployments?.[job.key]) {
          desired.metadata.uid = validatedOwnerDeployments[job.key].uid;
          desired.metadata.resourceVersion = validatedOwnerDeployments[job.key].resourceVersion;
        } else {
          const live = readOwnerDeployment(kubectl, job.key);
          desired.metadata.uid = live.metadata.uid;
          desired.metadata.resourceVersion = live.metadata.resourceVersion;
        }
        must(kubectl(['replace', '-f', '-'], { input: JSON.stringify(desired) }),
          `Could not restore candidate deployment/${job.key}`);
        const app = receipt.appImages.find(entry => entry.deployment === job.key);
        if (app) app.deployed = true;
      }
      for (const job of P1_JOBS) {
        const replicas = Number(ownerOperationState[`ownerUpgrade.deployment.${job.key}.replicas`]);
        const live = readOwnerDeployment(kubectl, job.key);
        if (live.spec.replicas !== replicas)
          throw new Error(`Deployment ${job.key} did not restore to ${replicas} replicas.`);
      }
      waitReady({ afterMigration: true, ...(isSuccessorResume ? { envPriorReplicas: ownerEnvReplicas } : {}) });
      updateState({
        'ownerUpgrade.phase': 'owners-ready',
        'ownerUpgrade.completedAt': deps.now().toISOString(),
      }, 'Could not record core owner readiness');
      step('core-owners-ready', {
        operationId: ownerBinding.operationId,
        ...(isSuccessorResume ? { successorOperationId: ownerBinding.successorOperationId } : {}),
      });
      }
    }

    // Services that follow the migration: those whose running image already accepts the new
    // schema (no gap) and those in a planned readiness gap. Then every service must be ready.
    if (ownerBinding) {
      if (isSuccessorResume && hasPendingRecovery) {
        const freshStateRes = must(
          kubectl(['get', 'configmap', STATE_NAME, '-o', 'json'], MAINTENANCE_STATE_READ_OPTIONS),
          `Could not reread ${STATE_NAME} before clearing roll-forward`,
        );
        const freshStateObj = JSON.parse(freshStateRes.stdout);
        const freshStateData = freshStateObj.data ?? {};
        const freshResourceVersion = freshStateObj.metadata?.resourceVersion;
        if (!freshResourceVersion) {
          throw new Error(`ConfigMap ${STATE_NAME} is missing metadata.resourceVersion before clearing roll-forward.`);
        }
        for (const key of successorRecordKeys) {
          if ((freshStateData[key] ?? undefined) !== (stateData[key] ?? undefined)) {
            throw new Error(`Cluster state (${key}) changed during core owner readiness; leaving roll-forward record intact.`);
          }
        }
        verifySuccessorStateEvidence(
          freshStateData,
          ownerBinding.replaceFailedSuccessor ? { ...ownerBinding, replaceFailedSuccessor: undefined } : ownerBinding,
          committedPlan,
        );
        verifySuccessorRollForwardRecord(freshStateData, ownerBinding, expectedPlanSha256);
        const removeOps = ROLL_FORWARD_KEYS
          .filter(key => Object.hasOwn(freshStateData, key))
          .map(key => ({
            op: 'remove',
            path: `/data/${key.replaceAll('~', '~0').replaceAll('/', '~1')}`,
          }));
        if (removeOps.length > 0) {
          must(
            kubectl(['patch', 'configmap', STATE_NAME, '--type=json', '-p', JSON.stringify([
              { op: 'test', path: '/metadata/resourceVersion', value: freshResourceVersion },
              ...removeOps,
            ])]),
            'Could not clear the roll-forward record',
          );
          step('roll-forward-cleared');
        }
      } else if (wroteRollForward) {
        clearRollForward();
      }
    } else if (!options.migrationsOnly) {
      deployImages(deployAfter);
      if (envPriorReplicas !== undefined) {
        must(kubectl(['patch', 'deployment', 'environment', '--type', 'merge', '-p',
          JSON.stringify({ spec: { replicas: envPriorReplicas } })]),
        `Could not restore deployment/environment replicas to ${envPriorReplicas}`);
        if (readEnvironmentDesiredReplicas(kubectl) !== envPriorReplicas)
          throw new Error(`Deployment environment replicas did not restore to ${envPriorReplicas}.`);
      }
      // A failure here leaves the gap open in the receipt (no end time) and the roll-forward record
      // in place, so the next run can only finish the same deploy.
      waitReady({ afterMigration: true, envPriorReplicas });
      if (receipt.readinessGap) {
        receipt.readinessGap.endedAt = deps.now().toISOString();
        receipt.readinessGap.durationSeconds = (Date.parse(receipt.readinessGap.endedAt) - Date.parse(receipt.readinessGap.startedAt)) / 1000;
      }
      if (wroteRollForward || deployAfter.length || hasPendingRecovery) clearRollForward();
    } else if (wroteRollForward) {
      clearRollForward();
    }
    receipt.result = 'succeeded';
  } catch (error) {
    primaryError = error;
    receipt.result = 'failed';
    receipt.error = redact(error.message);
  } finally {
    // Cleanup always runs: Jobs (with their pods) first, then the lock, then local files.
    // Each failure is recorded and reported, and never hides the original error.
    const cleanupErrors = [];
    const retainedMigrationJobs = ownerBinding
      ? new Set(P1_JOBS.map(job => ownerOperationState?.[`ownerUpgrade.job.${job.key}`]).filter(Boolean))
      : new Set();
    for (const name of createdJobs.filter(job => !retainedMigrationJobs.has(job))) {
      const removed = kubectl(['delete', 'job', name, '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s']);
      receipt.cleanup[`job/${name}`] = removed.status === 0;
      if (removed.status !== 0) cleanupErrors.push(`job ${name}`);
    }
    if (lockHeld) {
      if (earlyRefusalCleaned) {
        receipt.cleanup.lock = true;
      } else if (preWriteGuardActive && !adoptedOwnerLock) {
        let released = false;
        try {
          const leaseRead = kubectl(['get', 'lease', LOCK_NAME, '-o', 'json']);
          if (leaseRead.status === 0) {
            const lease = JSON.parse(leaseRead.stdout || '{}');
            const uid = lease.metadata?.uid;
            const rv = lease.metadata?.resourceVersion;
            if (lease.spec?.holderIdentity === (leaseHolder ?? runId) &&
                typeof uid === 'string' && uid.length > 0 &&
                typeof rv === 'string' && rv.length > 0) {
              const deleteLease = deps.deleteLease ??
                (await import('../../release/deploy-kustomize.mjs')).deleteKubernetesResourceWithPreconditions;
              const apiPath = `/apis/coordination.k8s.io/v1/namespaces/${encodeURIComponent(target.namespace)}/leases/${encodeURIComponent(LOCK_NAME)}`;
              await deleteLease({
                baseArgs: ['--kubeconfig', kubeconfig],
                root: repoRoot,
                apiPath,
                uid,
                resourceVersion: rv,
                resourceLabel: LOCK_NAME,
              });
              released = true;
            }
          }
        } catch {
          released = false;
        }
        receipt.cleanup.lock = released;
        if (!released) cleanupErrors.push(`lease ${LOCK_NAME}`);
      } else if (ownerBinding) {
        let rolledBack = false;
        let yielded = false;
        if (primaryError &&
            (isSameOriginalFinalHandoff || isSameOriginalRecordedResume) &&
            adoptedOwnerLock && !sameOriginalHolderCommitted && displacedLeaseHolder) {
          try {
            const expiredRollback = new Date(deps.now().getTime() - 3_601_000)
              .toISOString().replace(/\.\d+Z$/, '.000000Z');
            const rollback = kubectl(['patch', 'lease', LOCK_NAME, '--type=json', '-p', JSON.stringify([
              { op: 'test', path: '/metadata/resourceVersion', value: leaseResourceVersion },
              { op: 'test', path: '/spec/holderIdentity', value: leaseHolder },
              { op: 'replace', path: '/spec/holderIdentity', value: displacedLeaseHolder },
              { op: 'replace', path: '/spec/renewTime', value: expiredRollback },
            ])]);
            rolledBack = rollback.status === 0;
          } catch {
            rolledBack = false;
          }
        }
        if (primaryError && !rolledBack) {
          try {
            yielded = yieldSettledOwnerLock(kubectl, {
              leaseHolder,
              leaseResourceVersion,
              ownerBinding,
              runId,
              previousHolder: previousOwnerHolder,
              now: deps.now(),
            });
          } catch {
            yielded = false;
          }
        }
        receipt.cleanup.lock = rolledBack
          ? 'rolled-back-to-prior-holder'
          : yielded
            ? 'ready-for-takeover'
            : primaryError ? 'retained-for-resume' : 'retained-for-final-handoff';
      } else {
        const holder = kubectl(['get', 'lease', LOCK_NAME, '-o', 'jsonpath={.spec.holderIdentity}']).stdout?.trim();
        const released = holder === (leaseHolder ?? runId) &&
          kubectl(['delete', 'lease', LOCK_NAME]).status === 0;
        receipt.cleanup.lock = released;
        if (!released) cleanupErrors.push(`lease ${LOCK_NAME}`);
      }
    }
    try { rmSync(directory, { recursive: true, force: true }); receipt.cleanup.localFiles = true; }
    catch { cleanupErrors.push('local temporary files'); }
    if (cleanupErrors.length) {
      receipt.cleanupErrors = cleanupErrors;
      if (receipt.result === 'succeeded') receipt.result = 'failed';
    }
    receipt.finishedAt = deps.now().toISOString();
    // This result covers database maintenance only; it does not prove that every service or
    // authenticated Gateway check is current.
    receipt.installation = { status: 'partial' };
    // The receipt is written on every path, so a failed run leaves the same evidence as a good one.
    // Receipts live outside the checkout by default, so they never dirty the tree for the next run.
    const receiptDirectory = resolve(repoRoot, options.receiptDir ??
      join(homedir(), '.agentweaver', 'db-maintenance'));
    mkdirSync(receiptDirectory, { recursive: true });
    receipt.receiptPath = join(receiptDirectory, `${runId}.json`);
    deps.writeReceipt(receipt.receiptPath, receipt);
    log(`Receipt: ${receipt.receiptPath} (${receipt.result}); installation remains ${receipt.installation.status}`);
    if (!primaryError && cleanupErrors.length) primaryError = new Error(`Cleanup failed: ${cleanupErrors.join(', ')}`);
    else if (primaryError && cleanupErrors.length) primaryError.message += `; cleanup also failed: ${cleanupErrors.join(', ')}`;
  }
  if (primaryError) throw primaryError;
  return receipt;
}

/**
 * Polls a Job until it completes, fails, hits a pull error, or times out. A pull error ends the
 * wait at once, since a wrong digest never recovers.
 */
async function waitForJob(kubectl, deps, name, timeoutSeconds) {
  const deadline = deps.now().getTime() + timeoutSeconds * 1000;
  for (let attempt = 0; ; attempt++) {
    const job = JSON.parse(kubectl(['get', 'job', name, '-o', 'json']).stdout || '{}');
    const conditions = job.status?.conditions ?? [];
    if (conditions.some(c => c.type === 'Complete' && c.status === 'True')) return 'complete';
    if (conditions.some(c => c.type === 'Failed' && c.status === 'True')) return 'failed';
    const pods = JSON.parse(kubectl(['get', 'pods', '-l', `job-name=${name}`, '-o', 'json']).stdout || '{}');
    const waiting = (pods.items ?? []).flatMap(pod => pod.status?.containerStatuses ?? [])
      .map(status => status.state?.waiting?.reason).find(reason => FAILED_PULL.has(reason));
    if (waiting) return `could not start its container (${waiting})`;
    if (deps.now().getTime() > deadline) return `did not finish within ${timeoutSeconds} seconds`;
    // Widen each polling interval, capped at 15 seconds, to reduce API requests for long Jobs.
    await deps.sleep(Math.min(5000 * (attempt + 1), 15_000));
  }
}
