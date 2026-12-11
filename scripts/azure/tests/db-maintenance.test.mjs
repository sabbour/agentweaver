import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import {
  CONNECTIVITY_MARKER, DB_MAINTENANCE_TARGET, GRANTS_MARKER, LOCK_NAME, MAINTENANCE_STATE_READ_OPTIONS, describeEgressDrift, MIGRATION_IDENTITY, REVIEWED_PLAN_SHA256, STARTUP_CUTOVER_DIAGNOSTIC_MARKER, STATE_NAME,
  connectivityProbeJob, coreOwnerOperationId, imageReference, isClosedOrAbsentFreshOwnerUpgradeState, isRecoveredStartupRefusalFreshOwnerUpgradeState, isSettledConsumeGuardClosedOwnerUpgradeState, parseDbMaintenanceArgs, parseStartupCutoverMarker, planServiceOrder, prepareJob, projectOwnerUpgradeMaintenanceStateConfigMap, readImageSchemaRange, runDbMaintenance,
  requireGuardAwareOwnerPods, schemaRangeFromSource, verifyGrantsMarker, verifyNoActiveFreshProjectsConsumeGuardWork,
  verifySameOriginalRecordedOwnerUpgradeState,
} from '../lib/db-maintenance.mjs';
import { p1PostgresPlanHash } from '../lib/p1-postgres-plan.mjs';
import { redact, run } from '../lib/exec.mjs';
import { parseKustomizeResources } from '../../release/kustomize-runtime.mjs';
import { IMAGE_REPOSITORIES } from '../../release/image-repositories.mjs';

const digest = character => `sha256:${character.repeat(64)}`;
const range = (minSchema, maxSchema, supportedVersions = Array.from(
  { length: maxSchema - minSchema + 1 }, (_, index) => minSchema + index)) =>
  ({ minSchema, maxSchema, supportedVersions });
const coreRange = () => range(31, 54, [31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54]);
const ok = (stdout = '') => ({ status: 0, stdout, stderr: '' });
const fail = (stderr = 'failed', status = 1) => ({ status, stdout: '', stderr });
const CLIENT_ID = '12345678-1234-4123-8123-123456789abc';
const PRINCIPAL_ID = '87654321-4321-4321-8321-cba987654321';
const ISSUER = 'https://eastus.oic.prod-aks.azure.com/tenant/cluster';
const plan = JSON.parse(readFileSync('scripts/azure/lib/p1-postgres-plan.json', 'utf8'));
const marker = (service, schema, versions) =>
  `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=${service} schema=${schema} role=agentweaver-id-${service} ` +
  `planSha256=${REVIEWED_PLAN_SHA256} versions=${versions.join(',')}`;
const goodLogs = {
  environment: marker('environment', 'environment', plan.environmentVersions),
  orchestrator: marker('orchestrator', 'orchestrator', plan.coreVersions),
  'events-and-sessions': marker('events-and-sessions', 'events_sessions', plan.eventsVersions),
};
const defaultSchemaRanges = {
  [digest('a')]: coreRange(),
  [digest('b')]: range(13, 13),
  [digest('d')]: range(22, 22),
  [digest('f')]: range(10, 10),
};

function kustomize(directory) {
  const result = spawnSync('kubectl', ['kustomize', directory], { encoding: 'utf8' });
  return { status: result.status, stdout: result.stdout, stderr: result.stderr };
}

/**
 * Builds a fake world for the runner. Rendering uses the real kubectl kustomize; every Azure,
 * git, dotnet, and cluster call is answered from in-memory state, so nothing leaves the machine.
 */
const brokerEgressSpec = parseKustomizeResources(kustomize('deploy/k8s/migrations/identity-broker').stdout).items
  .find(item => item.kind === 'CiliumNetworkPolicy').spec;
const driftedSpec = () => {
  const spec = structuredClone(brokerEgressSpec);
  spec.egress.find(rule => rule.toFQDNs).toFQDNs.push({ matchName: 'extra.example.test' });
  return spec;
};

function world({ lease, drift = false, state, jobOutcome = () => 'Complete', logs = goodLogs, identityExists = true,
  federated = true, accountType = 'user', relayError, appImages = {}, appReplicas = {}, rolloutFails = false, probeLog,
  schemaRanges = {}, ownerPods = {} } = {}) {
  const calls = [];
  const imageRanges = { ...defaultSchemaRanges, ...schemaRanges };
  const cluster = new Map();
  if (lease) cluster.set(`lease/${LOCK_NAME}`, lease);
  if (state) cluster.set(`configmap/${STATE_NAME}`, state);
  cluster.set('configmap/identity-broker-migration-config', { kind: 'ConfigMap', metadata: { name: 'identity-broker-migration-config' } });
  const receipts = [];
  const relayCalls = [];
  const exec = (command, args, settings = {}) => {
    calls.push({ command, args, settings });
    if (command === 'git') {
      if (args[0] === 'rev-parse') {
        return ok(`${args[1]?.endsWith('^{tree}') ? 'b'.repeat(40) : 'a'.repeat(40)}\n`);
      }
      if (args[0] === 'symbolic-ref') {
        if (settings.check !== false) throw new Error('git symbolic-ref throws unless check:false');
        return fail('detached');
      }
      return ok('');
    }
    if (command === 'dotnet' || command === 'kubelogin') return ok();
    if (command === 'az') {
      if (args[0] === 'account') return ok(JSON.stringify({ id: DB_MAINTENANCE_TARGET.subscriptionId,
        tenantId: DB_MAINTENANCE_TARGET.tenantId, user: { name: 'operator@example.test', type: accountType } }));
      if (args[0] === 'aks') return args.includes('--query') ? ok(`${ISSUER}\n`) : ok();
      if (args[0] === 'group') return ok('{"owner":"test"}');
      if (args[0] === 'identity' && args[1] === 'federated-credential')
        return ok(JSON.stringify(federated ? [{ issuer: `${ISSUER}/`, audiences: ['api://AzureADTokenExchange'],
          subject: 'system:serviceaccount:agentweaver:p1-postgres-migration' }] : []));
      if (args[0] === 'identity') {
        if (args.includes('--query')) return ok(`${'d'.repeat(8)}-dddd-4ddd-8ddd-${'d'.repeat(12)}\n`);
        return identityExists ? ok(JSON.stringify({ clientId: CLIENT_ID, principalId: PRINCIPAL_ID }))
          : fail(`ERROR: The Resource '${MIGRATION_IDENTITY}' was not found.`, 3);
      }
      if (args[0] === 'deployment') return ok(JSON.stringify({
        name: `${args[args.indexOf('--resource-group') + 1]}-id-p1-postgres-migration`, clientId: CLIENT_ID,
        principalObjectId: PRINCIPAL_ID, namespace: 'agentweaver', serviceAccount: 'p1-postgres-migration' }));
      throw new Error(`Unexpected az ${args.join(' ')}`);
    }
    if (command !== 'kubectl') throw new Error(`Unexpected ${command}`);
    if (args[0] === 'kustomize') return kustomize(args[1]);
    const action = args[4];
    const rest = args.slice(5);
    if (action === 'auth') return ok('yes\n');
    if (action === 'get' && rest[0] === 'ciliumnetworkpolicy' && rest[1] === 'identity-broker-migration-egress' &&
        !cluster.has('ciliumnetworkpolicy/identity-broker-migration-egress'))
      return ok(JSON.stringify({ spec: drift ? driftedSpec() : brokerEgressSpec }));
    if (action === 'get' && rest[0] === 'deployment') {
      if (!appImages[rest[1]]) return fail(`NotFound: deployment/${rest[1]}`);
      if (rest.includes('jsonpath={.spec.replicas}')) return ok(String(appReplicas[rest[1]] ?? 1));
      if (rest.includes('-o') && rest.includes('json')) {
        return ok(JSON.stringify({
          apiVersion: 'apps/v1', kind: 'Deployment',
          metadata: { name: rest[1], uid: `${rest[1]}-uid`, resourceVersion: '1' },
          spec: {
            replicas: appReplicas[rest[1]] ?? 1,
            template: { spec: { containers: [{ name: rest[1], image: appImages[rest[1]] }] } },
          },
        }));
      }
      return ok(appImages[rest[1]]);
    }
    if (action === 'scale') {
      const name = rest[0].slice('deployment/'.length);
      const replicas = Number(rest[1].slice('--replicas='.length));
      appReplicas[name] = replicas;
      if (replicas === 0) ownerPods[name] = [];
      return ok();
    }
    if (action === 'set') {
      // kubectl set image deployment/<name> <container>=<image>
      appImages[rest[1].slice('deployment/'.length)] = rest[2].slice(rest[2].indexOf('=') + 1);
      return ok();
    }
    if (action === 'rollout') {
      const name = rest[1].slice('deployment/'.length);
      return (typeof rolloutFails === 'function' ? rolloutFails(name) : rolloutFails)
        ? fail('deployment exceeded its progress deadline') : ok();
    }
    if (action === 'patch') {
      // kubectl patch configmap|deployment <name> --type merge -p {...}; null removes a ConfigMap key.
      if (rest[0] === 'deployment') {
        const name = rest[1];
        if (!appImages[name]) return fail(`NotFound: deployment/${name}`);
        const patch = JSON.parse(rest[rest.indexOf('-p') + 1]);
        if (Number.isInteger(patch?.spec?.replicas)) {
          appReplicas[name] = patch.spec.replicas;
          if (patch.spec.replicas === 0) ownerPods[name] = [];
        }
        return ok(`deployment.apps/${name} patched`);
      }
      if (rest[0] === 'lease') {
        const lease = cluster.get(`lease/${rest[1]}`);
        if (!lease) return fail(`NotFound: lease/${rest[1]}`);
        const patch = JSON.parse(rest[rest.indexOf('-p') + 1]);
        if (Array.isArray(patch)) {
          for (const operation of patch) {
            if (operation.op === 'test') {
              const current = operation.path === '/metadata/resourceVersion'
                ? lease.metadata.resourceVersion
                : operation.path === '/spec/holderIdentity' ? lease.spec.holderIdentity : undefined;
              if (current !== operation.value) return fail('Conflict: precondition failed');
            } else if (operation.path === '/spec/renewTime') lease.spec.renewTime = operation.value;
            else if (operation.path === '/spec/acquireTime') lease.spec.acquireTime = operation.value;
            else if (operation.path === '/spec/holderIdentity') lease.spec.holderIdentity = operation.value;
          }
          lease.metadata.resourceVersion = String(Number(lease.metadata.resourceVersion ?? 1) + 1);
        }
        cluster.set(`lease/${rest[1]}`, lease);
        return ok(JSON.stringify(lease));
      }
      const key = `${rest[0]}/${rest[1]}`;
      const object = cluster.get(key);
      if (!object) return fail(`NotFound: ${key}`);
      const data = { ...(object.data ?? {}) };
      const parsedPatch = JSON.parse(rest[rest.indexOf('-p') + 1]);
      if (Array.isArray(parsedPatch)) {
        for (const operation of parsedPatch) {
          if (operation.op === 'test' && operation.path === '/metadata/resourceVersion') {
            if ((object.metadata?.resourceVersion ?? '1') !== operation.value) {
              return fail('Conflict: ConfigMap resourceVersion mismatch');
            }
          } else if (operation.op === 'test' && operation.path.startsWith('/data/')) {
            const dataKey = operation.path.slice('/data/'.length).replaceAll('~1', '/').replaceAll('~0', '~');
            if (data[dataKey] !== operation.value) {
              return fail(`Conflict: ConfigMap data.${dataKey} mismatch`);
            }
          } else if ((operation.op === 'add' || operation.op === 'replace') && operation.path.startsWith('/data/')) {
            const dataKey = operation.path.slice('/data/'.length).replaceAll('~1', '/').replaceAll('~0', '~');
            data[dataKey] = operation.value;
          } else if (operation.op === 'remove' && operation.path.startsWith('/data/')) {
            const dataKey = operation.path.slice('/data/'.length).replaceAll('~1', '/').replaceAll('~0', '~');
            if (!Object.hasOwn(data, dataKey)) return fail(`NotFound: ${dataKey}`);
            delete data[dataKey];
          }
        }
        const nextVersion = String(Number(object.metadata?.resourceVersion ?? 1) + 1);
        cluster.set(key, { ...object, metadata: { ...object.metadata, resourceVersion: nextVersion }, data });
        return ok(`${key} patched`);
      }
      for (const [name, value] of Object.entries(parsedPatch.data)) {
        if (value === null) delete data[name];
        else data[name] = value;
      }
      const nextVersion = String(Number(object.metadata?.resourceVersion ?? 1) + 1);
      cluster.set(key, { ...object, metadata: { ...object.metadata, resourceVersion: nextVersion }, data });
      return ok(`${key} patched`);
    }
    if (action === 'create' || action === 'apply' || action === 'replace') {
      const object = JSON.parse(settings.input);
      if (['apply', 'replace'].includes(action) && args.includes('--dry-run=server')) return ok(JSON.stringify(object));
      const key = `${object.kind.toLowerCase()}/${object.metadata.name}`;
      if (object.kind === 'Lease') object.metadata.resourceVersion ??= '1';
      if (object.kind === 'Deployment') {
        appImages[object.metadata.name] = object.spec.template.spec.containers.find(
          container => container.name === object.metadata.name)?.image ?? appImages[object.metadata.name];
        appReplicas[object.metadata.name] = object.spec.replicas;
      }
      if (action === 'create' && cluster.has(key)) return fail(`AlreadyExists: ${key}`);
      cluster.set(key, object);
      return ok(`${key} created`);
    }
    if (action === 'get') {
      const [kind, name] = rest;
      if (kind === 'jobs') {
        const selector = rest.includes('-l') ? rest[rest.indexOf('-l') + 1] : null;
        const [labelKey, labelVal] = selector?.includes('=') ? selector.split('=') : [];
        const items = [...cluster.values()]
          .filter(item => item.kind === 'Job' && (!labelKey || item.metadata?.labels?.[labelKey] === labelVal))
          .map(item => ({
            ...item,
            status: item.status ?? { conditions: [{ type: jobOutcome(item.metadata.name), status: 'True' }] },
          }));
        return ok(JSON.stringify({ items }));
      }
      if (kind === 'pods') {
        const maintenanceLabel = rest.find(value =>
          value.startsWith('agentweaver.io/db-maintenance-run='));
        if (maintenanceLabel) {
          const runId = maintenanceLabel.split('=')[1];
          const items = Object.values(ownerPods).flat().filter(pod =>
            pod.metadata?.labels?.['agentweaver.io/db-maintenance-run'] === runId);
          return ok(JSON.stringify({ items }));
        }
        const jobLabel = rest.find(value => value.startsWith('job-name='));
        if (jobLabel) {
          const jobName = jobLabel.split('=')[1];
          const items = Object.values(ownerPods).flat().filter(pod =>
            pod.metadata?.labels?.['job-name'] === jobName);
          return ok(JSON.stringify({ items }));
        }
        const label = rest.find(value => value.startsWith('agentweaver.io/workload='));
        if (label) {
          const workload = label.split('=')[1];
          return ok(JSON.stringify({ items: ownerPods[workload] ?? [] }));
        }
        const items = [
          ...[...cluster.values()].filter(item => item.kind === 'Pod'),
          ...Object.values(ownerPods).flat(),
        ];
        return ok(JSON.stringify({ items }));
      }
      const object = cluster.get(`${kind}/${name}`);
      if (!object) {
        if (rest.includes('--ignore-not-found')) return ok('');
        return fail(`NotFound: ${kind}/${name}`);
      }
      if (kind === 'job') {
        const type = jobOutcome(name);
        return ok(JSON.stringify({ ...object, status: { conditions: [{ type, status: 'True' }] } }));
      }
      const jsonpath = rest.find(arg => arg.startsWith('jsonpath='));
      if (jsonpath) return ok(jsonpath.includes('acquireTime')
        ? `${object.spec.holderIdentity} ${object.spec.acquireTime}`
        : jsonpath.includes('resourceVersion') ? object.metadata?.resourceVersion ?? '1'
          : object.spec.holderIdentity);
      return ok(JSON.stringify(object));
    }
    if (action === 'logs') {
      const name = rest[0].slice('job/'.length);
      if (name.includes('-probe-')) return ok(probeLog ?? `Name: ${DB_MAINTENANCE_TARGET.postgresHost}\n` +
        'agentweaver-pg.postgres.database.azure.com canonical name = agentweaver-pg.privatelink.postgres.database.azure.com\n' +
        `${CONNECTIVITY_MARKER} host=${DB_MAINTENANCE_TARGET.postgresHost} port=5432\n`);
      if (name.startsWith('orchestrator-startup-cutover-') && logs['orchestrator-startup-cutover']) {
        return ok(logs['orchestrator-startup-cutover']);
      }
      const key = Object.keys(logs).find(prefix => name.startsWith(`${prefix}-migration-`));
      return ok(key ? logs[key] : 'broker migrated\n');
    }
    if (action === 'delete') {
      cluster.delete(`${rest[0]}/${rest[1]}`);
      return ok();
    }
    throw new Error(`Unexpected kubectl ${args.join(' ')}`);
  };
  const receiptDir = mkdtempSync(join(tmpdir(), 'db-maintenance-test-'));
  return {
    calls, cluster, receipts, relayCalls, receiptDir,
    deps: {
      exec, repoRoot: process.cwd(), sleep: async () => {}, now: () => new Date('2026-10-22T10:00:00.123Z'),
      newRunId: () => 'abcdef123456', log: () => {},
      // Image schema ranges come from this table instead of the registry, so tests stay offline.
      readImage: async image => ({ digest: image.slice(image.indexOf('@') + 1), sourceSha: 'a'.repeat(40) }),
      imageSchemaRange: async image => imageRanges[image?.slice(image.indexOf('@') + 1)] ?? { unknown: 'not in the test registry' },
      writeReceipt: (path, receipt) => receipts.push({ path, receipt: structuredClone(receipt) }),
      relay: async options => {
        relayCalls.push(options);
        if (relayError) throw new Error(relayError);
        return { p1OwnershipHandover: { readback: 'P1_POSTGRES_OWNERSHIP_HANDOVER_VERIFIED changed=0' },
          cleanup: { podRemoved: true } };
      },
    },
    done: () => rmSync(receiptDir, { recursive: true, force: true }),
  };
}

const baseArgs = ['--environment-digest', digest('d'), '--orchestrator-digest', digest('a'), '--events-digest', digest('b')];
const ownerImages = {
  environment: imageReference('Agentweaver.Environment', digest('d')),
  orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
  'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
};
const ownerDeployments = () => Object.fromEntries(Object.entries(ownerImages).map(([name, image]) => [name, {
  apiVersion: 'apps/v1',
  kind: 'Deployment',
  metadata: { name },
  spec: {
    replicas: 1,
    template: { metadata: { labels: { 'agentweaver.io/workload': name } },
      spec: { containers: [{ name, image }] } },
  },
}]));
const ownerArgs = (overrides = {}) => ({
  ...parseDbMaintenanceArgs([...baseArgs, '--deploy-apps', '--execute']),
  ...overrides,
  ownerUpgrade: {
    candidateSha: 'a'.repeat(40),
    candidateTree: 'b'.repeat(40),
    finalSpecSha256: 'c'.repeat(64),
    finalImages: Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
      [repository, digest((index + 1).toString(16))])),
    deployments: ownerDeployments(),
    prepareOwnerRuntime: async () => {},
    ...(overrides.ownerUpgrade ?? {}),
  },
});
const kubectlActions = calls => calls.filter(call => call.command === 'kubectl' && call.args[0] !== 'kustomize')
  .map(call => call.args[4]);

test('arguments require exact digests and reject unknown or malformed flags', () => {
  const parsed = parseDbMaintenanceArgs(baseArgs);
  assert.equal(parsed.execute, false);
  assert.equal(parsed.handover, 'auto');
  assert.equal(parsed.jobTimeoutSeconds, 900);
  assert.equal(parseDbMaintenanceArgs([...baseArgs, '--migrations-only']).migrationsOnly, true);
  assert.ok(!parsed.receiptDir.startsWith(process.cwd()));
  assert.throws(() => parseDbMaintenanceArgs([]), /--environment-digest must be an exact sha256/);
  assert.throws(() => parseDbMaintenanceArgs(['--environment-digest', 'latest', ...baseArgs.slice(2)]), /exact sha256/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--broker-digest', 'sha256:abc']), /--broker-digest/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--handover', 'force']), /auto, always, or skip/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--reset']), /Unknown argument/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--handover']), /requires a value/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--job-timeout-seconds', '5']), /60 to 3600/);
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--deploy-apps']),
    /--migrations-only cannot be combined with --deploy-apps/);
  assert.throws(() => parseDbMaintenanceArgs(['--prepare-only', '--migrations-only']),
    /--prepare-only cannot be combined with --migrations-only/);
  assert.equal(parseDbMaintenanceArgs(['--release-lock=abcdef123456']).releaseLock, 'abcdef123456');
  assert.throws(() => parseDbMaintenanceArgs(['--release-lock', 'someone']), /12-character run ID/);
});

test('startup cutover diagnostic accepts only one bounded finite marker for one root', () => {
  const aggregate =
    'STARTUP_CUTOVER_CHECK_RESULT status=blocked orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=1 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=1 healthyReadyPlacements=0 settledHistory=0';
  const diagnostic =
    `${STARTUP_CUTOVER_DIAGNOSTIC_MARKER} version=1 unresolvedRoots=1 intentState=pending ` +
    'intentStep=activation runCancellation=cancelled_newer_fence work=native,registration ' +
    'environment=lease,unknown';

  assert.deepEqual(parseStartupCutoverMarker(`${aggregate}\n${diagnostic}`).blockerDiagnostic, {
    version: 1,
    intentState: 'pending',
    intentStep: 'activation',
    runCancellation: 'cancelled_newer_fence',
    work: 'native,registration',
    environment: 'lease,unknown',
  });
  for (const value of [
    'cancelled_same_fence',
    'terminal_newer_fence',
    'terminal_same_fence',
    'nonterminal_newer_fence',
    'nonterminal_same_fence',
  ]) {
    const accepted = diagnostic.replace('runCancellation=cancelled_newer_fence',
      `runCancellation=${value}`);
    assert.equal(parseStartupCutoverMarker(`${aggregate}\n${accepted}`)
      .blockerDiagnostic.runCancellation, value);
  }
  const readyStep = diagnostic.replace('intentStep=activation', 'intentStep=ready');
  assert.equal(parseStartupCutoverMarker(`${aggregate}\n${readyStep}`)
    .blockerDiagnostic.intentStep, 'ready');

  const ignored = [
    diagnostic.replace('version=1', 'version=0'),
    diagnostic.replace('work=native,registration', 'work=registration,native'),
    diagnostic.replace('environment=lease,unknown', 'environment=secret_payload'),
    diagnostic.replace('intentStep=activation', 'intentStep=activation intentStep=placement'),
    `${diagnostic} padding=${'x'.repeat(512)}`,
    `${diagnostic}\n${diagnostic}`,
  ];
  for (const value of ignored) {
    const parsed = parseStartupCutoverMarker(`${aggregate}\n${value}`);
    assert.equal(parsed.blockerDiagnostic, undefined, value);
    assert.equal(parsed.unresolvedRootContinuations, 1);
  }

  const aggregateWithoutOneRoot = aggregate.replace(
    'unresolvedRootContinuations=1',
    'unresolvedRootContinuations=2');
  assert.equal(
    parseStartupCutoverMarker(`${aggregateWithoutOneRoot}\n${diagnostic}`).blockerDiagnostic,
    undefined);
  assert.equal(parseStartupCutoverMarker(aggregate).blockerDiagnostic, undefined);
});

test('image references pin the published component repository by digest', () => {
  assert.equal(imageReference('Agentweaver.Orchestrator', digest('a')),
    `ghcr.io/sabbour/agentweaver.orchestrator@${digest('a')}`);
});

test('grant markers must match the reviewed plan exactly', () => {
  const expected = { service: 'orchestrator', schema: 'orchestrator', versions: plan.coreVersions };
  assert.match(verifyGrantsMarker(`noise\n${goodLogs.orchestrator}\n`, expected), /versions=1,2/);
  assert.match(verifyGrantsMarker(goodLogs.environment, {
    service: 'environment', schema: 'environment', versions: plan.environmentVersions,
  }), /versions=1,2/);
  assert.throws(() => verifyGrantsMarker('migrated\n', expected), /0 grant markers/);
  assert.throws(() => verifyGrantsMarker(`${goodLogs.orchestrator}\n${goodLogs.orchestrator}`, expected), /2 grant markers/);
  assert.throws(() => verifyGrantsMarker(marker('orchestrator', 'orchestrator', [...plan.coreVersions, 34]), expected),
    /differs from the reviewed plan/);
  assert.throws(() => verifyGrantsMarker(marker('orchestrator', 'orchestrator', plan.coreVersions.slice(0, -1)), expected),
    /differs from the reviewed plan/);
  assert.throws(() => verifyGrantsMarker(goodLogs.orchestrator.replace(REVIEWED_PLAN_SHA256, 'f'.repeat(64)), expected),
    /does not match the reviewed plan/);
  assert.throws(() => verifyGrantsMarker(goodLogs['events-and-sessions'], expected), /does not match/);
});

test('the reviewed plan includes 035 through 054, skips reserved Core 034, and matches the hash', () => {
  assert.equal(p1PostgresPlanHash(), REVIEWED_PLAN_SHA256);
  assert.ok(!plan.coreVersions.includes(17));
  assert.ok(plan.coreVersions.includes(32));
  assert.ok(!plan.coreVersions.includes(34));
  assert.ok(plan.coreVersions.includes(35));
  assert.ok(plan.coreVersions.includes(36));
  assert.ok(plan.coreVersions.includes(37));
  assert.ok(plan.coreVersions.includes(38));
  assert.ok(plan.coreVersions.includes(39));
  assert.ok(plan.coreVersions.includes(40));
  assert.ok(plan.coreVersions.includes(41));
  assert.ok(plan.coreVersions.includes(42));
  assert.equal(Math.max(...plan.coreVersions), 54);
  assert.deepEqual(plan.eventsVersions, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13]);
  assert.deepEqual(plan.environmentVersions, Array.from({ length: 22 }, (_, index) => index + 1));
});

test('P1 migration manifests render one identity, one egress, and three fail-closed Jobs', () => {
  const rendered = kustomize('deploy/k8s/migrations/p1-postgres');
  assert.equal(rendered.status, 0, rendered.stderr);
  const items = parseKustomizeResources(rendered.stdout).items;
  assert.deepEqual(items.map(item => `${item.kind}/${item.metadata.name}`).sort(), [
    'CiliumNetworkPolicy/p1-postgres-migration-egress', 'Job/environment-migration', 'Job/events-and-sessions-migration',
    'Job/orchestrator-migration', 'ServiceAccount/p1-postgres-migration',
  ]);
  const account = items.find(item => item.kind === 'ServiceAccount');
  assert.equal(account.metadata.annotations['azure.workload.identity/client-id'], '00000000-0000-0000-0000-000000000000');
  const egress = items.find(item => item.kind === 'CiliumNetworkPolicy');
  assert.equal(egress.spec.endpointSelector.matchLabels['agentweaver.io/workload'], 'p1-postgres-migration');
  assert.ok(JSON.stringify(egress).includes(DB_MAINTENANCE_TARGET.postgresHost));
  for (const [name, role, prefix] of [
    ['environment-migration', 'agentweaver-id-environment', 'Environment'],
    ['orchestrator-migration', 'agentweaver-id-orchestrator', 'Orchestrator'],
    ['events-and-sessions-migration', 'agentweaver-id-events-and-sessions', 'EventsAndSessions'],
  ]) {
    const job = items.find(item => item.kind === 'Job' && item.metadata.name === name);
    assert.equal(job.spec.backoffLimit, 0);
    assert.equal(job.spec.template.spec.serviceAccountName, 'p1-postgres-migration');
    assert.equal(job.spec.template.spec.restartPolicy, 'Never');
    const container = job.spec.template.spec.containers[0];
    assert.match(container.image, /^registry\.invalid\//);
    assert.ok(container.command.includes('--migrate'));
    const env = Object.fromEntries(container.env.map(entry => [entry.name, entry.value]));
    assert.match(container.env[0].value, new RegExp(`Host=${DB_MAINTENANCE_TARGET.postgresHost.replaceAll('.', '\\.')}`));
    assert.equal(env[`${prefix}__Migration__RuntimeRole`], role);
    assert.equal(env[`${prefix}__Migration__PlanSha256`], REVIEWED_PLAN_SHA256);
    assert.ok(!JSON.stringify(container.env).match(/Password=/i));
  }
});

test('the migration identity template has a federated credential and no Azure role assignment', () => {
  const result = spawnSync('az', ['bicep', 'build', '--file', 'infra/bicep/p1-postgres-migration-identity.bicep', '--stdout'],
    { encoding: 'utf8', shell: process.platform === 'win32' });
  if (result.error || result.status !== 0) {
    // The Bicep CLI is optional for offline runs; the source check below still applies.
    const source = readFileSync('infra/bicep/p1-postgres-migration-identity.bicep', 'utf8');
    assert.match(source, /name:\s*'\$\{namePrefix\}-id-\$\{migration\.name\}'/);
    assert.doesNotMatch(source, /roleAssignments/);
    return;
  }
  const template = JSON.parse(result.stdout);
  const flat = JSON.stringify(template);
  assert.doesNotMatch(flat, /Microsoft\.Authorization\/roleAssignments/);
  assert.match(flat, /Microsoft\.ManagedIdentity\/userAssignedIdentities/);
  assert.match(flat, /system:serviceaccount:agentweaver:p1-postgres-migration|p1-postgres-migration/);
  assert.match(flat, /api:\/\/AzureADTokenExchange/);
});

test('prepareJob pins the image, names the Job per run, and fills the migration client ID', () => {
  const items = parseKustomizeResources(kustomize('deploy/k8s/migrations/p1-postgres').stdout).items;
  const template = items.find(item => item.kind === 'Job' && item.metadata.name === 'orchestrator-migration');
  const job = prepareJob(template, { name: 'orchestrator-migration-abcdef123456',
    image: imageReference('Agentweaver.Orchestrator', digest('a')), runId: 'abcdef123456', clientId: CLIENT_ID });
  assert.equal(job.metadata.name, 'orchestrator-migration-abcdef123456');
  assert.equal(job.spec.template.spec.containers[0].image, `ghcr.io/sabbour/agentweaver.orchestrator@${digest('a')}`);
  assert.equal(job.spec.template.metadata.labels['agentweaver.io/db-maintenance-run'], 'abcdef123456');
  const env = job.spec.template.spec.containers[0].env;
  assert.equal(env.find(entry => entry.name.endsWith('__WorkloadIdentity__ClientId')).value, CLIENT_ID);
  assert.match(template.spec.template.spec.containers[0].image, /registry\.invalid/);
});

test('dry run checks every precondition, takes no lock, and changes nothing', async () => {
  const fake = world({ drift: true });
  try {
    const receipt = await runDbMaintenance(
      { ...parseDbMaintenanceArgs(baseArgs), receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'dry-run-passed');
    assert.equal(receipt.brokerEgressDrift, true);
    assert.deepEqual(receipt.brokerEgressDriftDetail, { extraDnsNames: ['extra.example.test'], missingDnsNames: [] });
    assert.ok(receipt.plannedSteps.includes('environment-job'));
    assert.ok(receipt.plannedSteps.includes('orchestrator-job'));
    assert.ok(!receipt.plannedSteps.includes('broker-egress-reconcile'));
    assert.deepEqual([...fake.cluster.keys()], ['configmap/identity-broker-migration-config']);
    assert.ok(!kubectlActions(fake.calls).some(action => ['create', 'apply', 'delete'].includes(action)));
    assert.ok(fake.calls.some(call => call.command === 'dotnet' && call.args.includes('--locked-mode')));
    const authChecks = fake.calls.filter(call => call.command === 'kubectl' && call.args[4] === 'auth')
      .map(call => call.args.slice(6));
    assert.ok(authChecks.some(([verb, resource]) => verb === 'list' && resource === 'jobs'));
    assert.ok(authChecks.some(([verb, resource]) => verb === 'watch' && resource === 'jobs'));
    assert.deepEqual(new Set(authChecks.filter(([, resource]) => resource.startsWith('deployments.apps/'))
      .map(([verb, resource]) => `${verb}:${resource.slice('deployments.apps/'.length)}`)), new Set([
      'get:environment', 'list:environment', 'watch:environment',
      'get:orchestrator', 'list:orchestrator', 'watch:orchestrator',
      'get:events-and-sessions', 'list:events-and-sessions', 'watch:events-and-sessions',
    ]));
    assert.equal(fake.receipts.length, 1);
    assert.equal(fake.receipts[0].receipt.result, 'dry-run-passed');
  } finally { fake.done(); }
});

test('a failed locked restore stops the run before any Azure or cluster call', async () => {
  const fake = world();
  const exec = fake.deps.exec;
  fake.deps.exec = (command, args, settings) => command === 'dotnet' ? fail('NU1004 lock file out of date') : exec(command, args, settings);
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fake.receiptDir },
      fake.deps), /Locked restore failed/);
    assert.ok(!fake.calls.some(call => call.command === 'az' || call.command === 'kubectl'));
    assert.equal(fake.receipts[0].receipt.result, 'failed');
  } finally { fake.done(); }
});

test('execute applies the identity, egress, handover, and Jobs in order, then cleans up', async () => {
  const fake = world({ identityExists: false });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute',
      '--broker-digest', digest('c')]), receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.deepEqual(receipt.steps.map(step => step.name), [
      'source-verified', 'locked-restore-verified', 'plan-verified', 'cluster-access-verified', 'broker-egress-checked',
      'migration-identity-checked', 'app-images-checked', 'lock-acquired', 'migration-identity-ready', 'serviceaccount-and-egress-applied',
      'ownership-handover-verified', 'connectivity-verified', 'connectivity-verified', 'terminal-cleanup-owners-checked',
      'identity-broker-migrated', 'environment-migrated', 'orchestrator-migrated', 'events-and-sessions-migrated',
    ]);
    const probes = receipt.steps.filter(step => step.name === 'connectivity-verified');
    assert.deepEqual(probes.map(step => step.workload), ['identity-broker-migration', 'p1-postgres-migration']);
    assert.deepEqual(probes[0].canonicalNames, ['agentweaver-pg.privatelink.postgres.database.azure.com']);
    assert.equal(fake.relayCalls.length, 1);
    assert.equal(fake.relayCalls[0].verifyOnly, true);
    assert.equal(fake.relayCalls[0].p1OwnershipHandover.migrationPrincipalObjectId, PRINCIPAL_ID);
    assert.equal(fake.cluster.get(`serviceaccount/p1-postgres-migration`).metadata.annotations['azure.workload.identity/client-id'], CLIENT_ID);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data.handoverPrincipalObjectId, PRINCIPAL_ID);
    // Only the durable resources remain: no Jobs and no lock.
    assert.deepEqual([...fake.cluster.keys()].sort(), [
      'ciliumnetworkpolicy/p1-postgres-migration-egress', 'configmap/identity-broker-migration-config',
      `configmap/${STATE_NAME}`, 'serviceaccount/p1-postgres-migration',
    ]);
    assert.equal(receipt.cleanup.lock, true);
    assert.equal(receipt.cleanup['job/orchestrator-migration-abcdef123456'], true);
    const deploy = fake.calls.find(call => call.command === 'az' && call.args[0] === 'deployment');
    assert.ok(deploy.args.includes(`sourceSha=${'a'.repeat(40)}`));
    assert.equal(fake.receipts[0].receipt.result, 'succeeded');
  } finally { fake.done(); }
});

test('a rerun skips the recorded handover and still verifies every Job', async () => {
  const fake = world({ state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
    data: { handoverPrincipalObjectId: PRINCIPAL_ID } } });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(fake.relayCalls.length, 0);
    assert.ok(receipt.steps.some(step => step.name === 'ownership-handover-skipped'));
    assert.ok(receipt.steps.some(step => step.name === 'events-and-sessions-migrated'));
  } finally { fake.done(); }
});

test('a held lock fails closed before any change and leaves the other run alone', async () => {
  const fake = world({ lease: { kind: 'Lease', metadata: { name: LOCK_NAME },
    spec: { holderIdentity: 'fedcba654321', acquireTime: '2026-10-22T09:00:00.000000Z' } } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps), /holds p1-db-maintenance-lock \(fedcba654321/);
    assert.equal(fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity, 'fedcba654321');
    assert.ok(!fake.calls.some(call => call.command === 'az' && call.args[0] === 'deployment'));
    assert.equal(fake.receipts[0].receipt.result, 'failed');
  } finally { fake.done(); }
});

test('a failed Job still removes Jobs, releases the lock, and writes a failed receipt', async () => {
  const fake = world({ jobOutcome: name => name.startsWith('orchestrator') ? 'Failed' : 'Complete',
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps), /Job orchestrator-migration-abcdef123456 failed/);
    assert.ok(![...fake.cluster.keys()].some(key => key.startsWith('job/') || key.startsWith('lease/')));
    const { receipt } = fake.receipts[0];
    assert.equal(receipt.result, 'failed');
    assert.equal(receipt.cleanup.lock, true);
    assert.ok(!receipt.steps.some(step => step.name === 'events-and-sessions-migrated'));
  } finally { fake.done(); }
});

test('a ledger past the reviewed plan fails the run', async () => {
  const fake = world({ logs: { ...goodLogs, orchestrator: marker('orchestrator', 'orchestrator', [...plan.coreVersions, 34]) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps), /differs from the reviewed plan/);
    assert.equal(fake.receipts[0].receipt.result, 'failed');
  } finally { fake.done(); }
});

test('a handover failure stops before any migration Job and releases the lock', async () => {
  const fake = world({ relayError: 'P1 ownership handover failed: permission denied' });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps), /permission denied/);
    assert.ok(!kubectlActions(fake.calls).includes('logs'));
    assert.ok(!fake.cluster.has(`lease/${LOCK_NAME}`));
  } finally { fake.done(); }
});

test('Broker egress drift is reconciled only when asked', async () => {
  const state = { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } };
  for (const reconcile of [false, true]) {
    const fake = world({ drift: true, state });
    try {
      const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute',
        ...(reconcile ? ['--reconcile-broker-egress'] : [])]), receiptDir: fake.receiptDir }, fake.deps);
      assert.equal(receipt.brokerEgressDrift, true);
      assert.equal(fake.cluster.has('ciliumnetworkpolicy/identity-broker-migration-egress'), reconcile);
      assert.equal(receipt.steps.some(step => step.name === 'broker-egress-reconciled'), reconcile);
    } finally { fake.done(); }
  }
});

test('lock release removes only the named run lock', async () => {
  const lease = { kind: 'Lease', metadata: { name: LOCK_NAME }, spec: { holderIdentity: 'fedcba654321' } };
  const wrong = world({ lease });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs(['--release-lock', '000000000000']),
      receiptDir: wrong.receiptDir }, wrong.deps), /held by fedcba654321/);
    assert.ok(wrong.cluster.has(`lease/${LOCK_NAME}`));
  } finally { wrong.done(); }
  const right = world({ lease });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs(['--release-lock', 'fedcba654321']),
      receiptDir: right.receiptDir }, right.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.ok(!right.cluster.has(`lease/${LOCK_NAME}`));
  } finally { right.done(); }
});

test('the workflow runs only by dispatch from v1 and always uploads the receipt', () => {
  // Normalize line endings so a Windows checkout with autocrlf reads the same text as CI.
  const workflow = readFileSync('.github/workflows/v1-db-maintenance.yml', 'utf8').replace(/\r\n/g, '\n');
  assert.match(workflow, /^on:\n  workflow_dispatch:/m);
  assert.doesNotMatch(workflow, /^\s+(push|pull_request|schedule):/m);
  assert.match(workflow, /refs\/heads\/v1/);
  assert.match(workflow, /npm run db:maintenance -- "\$\{args\[@\]\}"/);
  assert.match(workflow, /if: always\(\)[\s\S]*upload-artifact/);
  assert.match(workflow, /cancel-in-progress: false/);
});

test('egress drift ignores key order and reports missing policies and DNS differences', () => {
  // Reverse key order at every level, as the API server may return keys in another order.
  const reverseKeys = value => Array.isArray(value) ? value.map(reverseKeys)
    : value && typeof value === 'object'
      ? Object.fromEntries(Object.entries(value).reverse().map(([key, item]) => [key, reverseKeys(item)])) : value;
  const reordered = reverseKeys(brokerEgressSpec);
  assert.equal(describeEgressDrift(reordered, brokerEgressSpec), undefined);
  assert.deepEqual(describeEgressDrift(undefined, brokerEgressSpec), { missing: true });
  assert.deepEqual(describeEgressDrift(brokerEgressSpec, driftedSpec()),
    { extraDnsNames: [], missingDnsNames: ['extra.example.test'] });
});

const appWorld = (extra = {}) => {
  const { appImages = {}, ...overrides } = extra;
  return world({ state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
    data: { handoverPrincipalObjectId: PRINCIPAL_ID } }, ...overrides, appImages: {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('e')),
    ...appImages,
  } });
};

test('services on older images block the run unless the runner deploys the matching digests', async () => {
  const fake = world({
    appImages: {
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('e')),
    },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs(baseArgs), receiptDir: fake.receiptDir }, fake.deps),
      /Running services use other images \(events-and-sessions\)[\s\S]*--deploy-apps/);
    assert.equal(fake.receipts[0].receipt.result, 'failed');
    assert.deepEqual(fake.receipts[0].receipt.appImages.map(app => [app.deployment, app.status]),
      [['environment', 'absent'], ['orchestrator', 'match'], ['events-and-sessions', 'mismatch']]);
  } finally { fake.done(); }
  // The planned-gap refusal happens in preflight, before the lock or any Job.
  assert.ok(!fake.calls.some(call => call.args[4] === 'create'));
  assert.equal(fake.receipts[0].receipt.serviceOrder.order, 'planned-readiness-gap');
  // There is no switch to migrate and leave services on images that reject the schema.
  assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--allow-app-image-mismatch']), /Unknown argument/);
});

test('migrations-only checks owner pods without rolling application Deployments', async () => {
  const fake = world({
    appImages: { orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    const receipt = await runDbMaintenance({
      ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']),
      receiptDir: fake.receiptDir,
    }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.serviceOrder.order, 'migrations-only');
    assert.deepEqual(receipt.appImages, []);
    assert.deepEqual(receipt.steps.map(step => step.name).filter(name => name.endsWith('-migrated')), [
      'environment-migrated', 'orchestrator-migrated', 'events-and-sessions-migrated',
    ]);
    assert.equal(fake.calls.some(call => call.command === 'kubectl' &&
      ['set', 'rollout'].includes(call.args[4])), false);
    assert.equal(receipt.steps.some(step => step.name === 'app-ready'), false);
    assert.ok(receipt.steps.some(step => step.name === 'terminal-cleanup-owners-checked'));
  } finally { fake.done(); }
});

test('Core 047 refuses old or unreadable owner pods before running migration Jobs', async () => {
  const expected = imageReference('Agentweaver.Orchestrator', digest('a'));
  const pod = image => ({
    metadata: { name: 'orchestrator-old' },
    status: { phase: 'Running' },
    spec: { containers: [{ name: 'orchestrator', image }] },
  });
  requireGuardAwareOwnerPods({ items: [pod(expected)] }, 'orchestrator', expected);
  assert.throws(() => requireGuardAwareOwnerPods({}, 'orchestrator', expected), /Could not verify/);
  assert.throws(() => requireGuardAwareOwnerPods({ items: [pod(digest('f'))] }, 'orchestrator', expected), /Drain/);

  const fake = world({
    appImages: { orchestrator: expected },
    ownerPods: { orchestrator: [pod(digest('f'))] },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']),
      receiptDir: fake.receiptDir,
    }, fake.deps), /Drain the older orchestrator pod/);
    assert.equal(fake.calls.some(call => {
      if (call.args[4] !== 'create' || !call.settings.input) return false;
      const item = JSON.parse(call.settings.input);
      return item.kind === 'Job' &&
        /^(?:environment|orchestrator|events-and-sessions)-migration-/.test(item.metadata.name);
    }), false);
  } finally { fake.done(); }
});

test('Core 047 refuses an older scaled-to-zero owner Deployment', async () => {
  const fake = world({
    appImages: { orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')) },
    ownerPods: { orchestrator: [] },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']),
      receiptDir: fake.receiptDir,
    }, fake.deps), /Update the orchestrator Deployment to the reviewed image/);
    assert.equal(fake.calls.some(call => call.args[4] === 'create' &&
      call.settings.input && JSON.parse(call.settings.input).metadata?.name?.startsWith('orchestrator-migration-')), false);
  } finally { fake.done(); }
});

test('core owner upgrade rejects a different operation binding before writes', async () => {
  const candidate = ownerImages;
  const fake = world({
    appImages: {
      environment: candidate.environment,
      orchestrator: candidate.orchestrator,
      'events-and-sessions': candidate['events-and-sessions'],
    },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: {
      handoverPrincipalObjectId: PRINCIPAL_ID,
      'ownerUpgrade.operationId': 'upgrade-different',
      'ownerUpgrade.candidateSha': 'c'.repeat(40),
      'ownerUpgrade.candidateTree': 'd'.repeat(40),
      'ownerUpgrade.target': `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
        `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`,
      'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
      'ownerUpgrade.image.environment': candidate.environment,
      'ownerUpgrade.image.orchestrator': candidate.orchestrator,
      'ownerUpgrade.image.events-and-sessions': candidate['events-and-sessions'],
    } },
  });
  try {
    await assert.rejects(runDbMaintenance(ownerArgs({
      receiptDir: fake.receiptDir,
      ownerUpgrade: { resumeOwnerUpgrade: true },
    }), fake.deps),
      /unfinished core owner upgrade upgrade-different/);
    assert.ok(!fake.calls.some(call => call.args[4] === 'patch' || call.args[4] === 'apply'));
  } finally { fake.done(); }
});

test('core owner upgrade accepts exact symbolic-ref status 1 for a detached candidate', async () => {
  const fake = world({
    appImages: ownerImages,
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    const receipt = await runDbMaintenance(
      ownerArgs({ receiptDir: fake.receiptDir, execute: false }),
      fake.deps);
    assert.equal(receipt.result, 'dry-run-passed');
    const symbolic = fake.calls.find(call =>
      call.command === 'git' && call.args[0] === 'symbolic-ref');
    assert.equal(symbolic.settings.check, false);
  } finally { fake.done(); }
});

test('a closed different operation cannot settle a new owner upgrade Job set', async () => {
  const oldData = {
    handoverPrincipalObjectId: PRINCIPAL_ID,
    'ownerUpgrade.operationId': 'upgrade-old-operation',
    'ownerUpgrade.phase': 'closed',
    'ownerUpgrade.completed.environment': 'true',
    'ownerUpgrade.completed.orchestrator': 'true',
    'ownerUpgrade.completed.events-and-sessions': 'true',
    'ownerUpgrade.job.environment': 'environment-migration-old',
    'ownerUpgrade.job.orchestrator': 'orchestrator-migration-old',
    'ownerUpgrade.job.events-and-sessions': 'events-and-sessions-migration-old',
  };
  const fake = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('e')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
      'events-and-sessions': ownerImages['events-and-sessions'],
    },
    schemaRanges: { [digest('e')]: range(12, 12), [digest('f')]: coreRange() },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: oldData },
  });
  try {
    const receipt = await runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.deepEqual(receipt.steps.map(step => step.name).filter(name => name.endsWith('-migrated')), [
      'environment-migrated', 'orchestrator-migrated', 'events-and-sessions-migrated',
    ]);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.operationId']
      !== 'upgrade-old-operation', true);
  } finally { fake.done(); }
});

test('core owner upgrade rejects a terminating owner pod immediately before Core', async () => {
  const fake = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('e')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
      'events-and-sessions': ownerImages['events-and-sessions'],
    },
    appReplicas: { environment: 1, orchestrator: 2, 'events-and-sessions': 1 },
    schemaRanges: {
      [digest('e')]: range(12, 12),
      [digest('f')]: range(31, 46, [31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46]),
    },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let environmentPodReads = 0;
  const exec = (command, args, settings = {}) => {
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'pods' &&
        args.includes('agentweaver.io/workload=environment')) {
      environmentPodReads++;
      if (environmentPodReads >= 2) {
        return ok(JSON.stringify({ items: [{
          metadata: { name: 'environment-terminating' },
          status: { phase: 'Running' },
          spec: { containers: [{ name: 'environment', image: ownerImages.environment }] },
        }] }));
      }
    }
    return fake.deps.exec(command, args, settings);
  };
  try {
    await assert.rejects(runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), {
      ...fake.deps, exec,
    }), /did not remain stopped at zero/);
    assert.equal(fake.calls.some(call => call.args[4] === 'create' &&
      call.settings.input?.includes('orchestrator-migration-')), false);
    assert.equal(fake.cluster.get('lease/p1-db-maintenance-lock').spec.holderIdentity.startsWith('upgrade-'), true);
  } finally { fake.done(); }
});

test('core owner upgrade adopts an uncertain Job create without submitting a duplicate', async () => {
  const fake = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('e')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
      'events-and-sessions': ownerImages['events-and-sessions'],
    },
    appReplicas: { environment: 2, orchestrator: 3, 'events-and-sessions': 1 },
    schemaRanges: { [digest('e')]: range(12, 12), [digest('f')]: coreRange() },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let lostEnvironmentCreate = false;
  const exec = (command, args, settings = {}) => {
    const result = fake.deps.exec(command, args, settings);
    if (command === 'kubectl' && args[4] === 'create' && settings.input) {
      const object = JSON.parse(settings.input);
      if (object.kind === 'Job' && object.metadata.name.startsWith('environment-migration-') &&
          !lostEnvironmentCreate) {
        lostEnvironmentCreate = true;
        return fail('request timed out after the API server accepted it');
      }
    }
    return result;
  };
  try {
    const receipt = await runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), {
      ...fake.deps, exec,
    });
    assert.equal(receipt.result, 'succeeded');
    assert.ok(receipt.steps.some(step => step.name === 'environment-job-adopted'));
    const environmentCreates = fake.calls.filter(call => call.args[4] === 'create' &&
      JSON.parse(call.settings.input ?? '{}').metadata?.name?.startsWith('environment-migration-'));
    assert.equal(environmentCreates.length, 1);
    assert.equal(JSON.parse(environmentCreates[0].settings.input).spec.ttlSecondsAfterFinished, undefined);
    assert.equal(fake.cluster.get('deployment/environment').spec?.replicas, 2);
    assert.equal(fake.cluster.get('deployment/orchestrator').spec?.replicas, 3);
  } finally { fake.done(); }
});

test('core owner upgrade fails closed when an uncertain Job is missing or failed', async () => {
  for (const state of ['Missing', 'Failed']) {
    const fake = world({
      appImages: {
        environment: imageReference('Agentweaver.Environment', digest('e')),
        orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
        'events-and-sessions': ownerImages['events-and-sessions'],
      },
      appReplicas: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 },
      jobOutcome: name => state === 'Failed' && name.startsWith('environment-migration-')
        ? 'Failed' : 'Complete',
      schemaRanges: { [digest('e')]: range(12, 12), [digest('f')]: coreRange() },
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
        data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
    });
    const exec = (command, args, settings = {}) => {
      if (command === 'kubectl' && args[4] === 'create' && settings.input) {
        const object = JSON.parse(settings.input);
        if (object.kind === 'Job' && object.metadata.name.startsWith('environment-migration-')) {
          fake.deps.exec(command, args, settings);
          if (state === 'Missing') fake.cluster.delete(`job/${object.metadata.name}`);
          return fail('connection lost after submit');
        }
      }
      return fake.deps.exec(command, args, settings);
    };
    try {
      await assert.rejects(runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), { ...fake.deps, exec }),
        state === 'Missing' ? /is missing after its create/ : /Job .* failed/);
      const creates = fake.calls.filter(call => call.args[4] === 'create' &&
        JSON.parse(call.settings.input ?? '{}').metadata?.name?.startsWith('environment-migration-'));
      assert.equal(creates.length, 1);
      assert.equal(fake.receipts[0].receipt.cleanup.lock, 'retained-for-resume');
      assert.equal(fake.cluster.get(`lease/${LOCK_NAME}`).spec.renewTime,
        '2026-10-22T10:00:00.000000Z');
    } finally { fake.done(); }
  }
});

test('core owner upgrade resumes after lost response, restores scales, and does not rerun Jobs', async () => {
  let ready = false;
  const fake = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('e')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
      'events-and-sessions': ownerImages['events-and-sessions'],
    },
    appReplicas: { environment: 2, orchestrator: 3, 'events-and-sessions': 1 },
    rolloutFails: name => !ready && name === 'orchestrator',
    schemaRanges: { [digest('e')]: range(12, 12), [digest('f')]: coreRange() },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), fake.deps),
      /orchestrator did not become ready/);
    const state = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(state['ownerUpgrade.completed.environment'], 'true');
    assert.equal(state['ownerUpgrade.completed.orchestrator'], 'true');
    assert.equal(state['ownerUpgrade.completed.events-and-sessions'], 'true');
    const priorHolder = fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity;
    assert.equal(priorHolder.startsWith('upgrade-'), true);
    assert.equal(fake.receipts[0].receipt.cleanup.lock, 'ready-for-takeover');
    const handoffIndex = fake.calls.findIndex(call => {
      if (call.command !== 'kubectl' || call.args[4] !== 'patch' || call.args[5] !== 'lease') return false;
      const patch = JSON.parse(call.args[call.args.indexOf('-p') + 1] ?? '[]');
      return patch.some(operation => operation.path === '/spec/renewTime' &&
        Date.parse(operation.value) < Date.parse('2026-10-22T10:00:00.000Z'));
    });
    assert.notEqual(handoffIndex, -1);
    const handoffPatch = JSON.parse(fake.calls[handoffIndex].args[
      fake.calls[handoffIndex].args.indexOf('-p') + 1]);
    assert.deepEqual(handoffPatch.slice(0, 2), [
      {
        op: 'test',
        path: '/metadata/resourceVersion',
        value: String(Number(fake.cluster.get(`lease/${LOCK_NAME}`).metadata.resourceVersion) - 1),
      },
      { op: 'test', path: '/spec/holderIdentity', value: priorHolder },
    ]);
    assert.equal(fake.calls.slice(handoffIndex + 1).some(call =>
      call.command === 'kubectl'), false, 'the handoff patch must be the last cluster write');
    await assert.rejects(runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }), fake.deps),
      /Resume it with --resume-core-owner-upgrade/);
    ready = true;
    const receipt = await runDbMaintenance(ownerArgs({
      receiptDir: fake.receiptDir,
      ownerUpgrade: { resumeOwnerUpgrade: true },
    }), { ...fake.deps, newRunId: () => 'fedcba654321' });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.ownerUpgrade.resume, true);
    assert.notEqual(receipt.ownerUpgrade.leaseHolder, priorHolder);
    assert.ok(receipt.steps.some(step => step.name === 'environment-migration-already-settled'));
    const migrationCreates = fake.calls.filter(call => call.args[4] === 'create' &&
      /^(?:environment|orchestrator|events-and-sessions)-migration-/.test(
        JSON.parse(call.settings.input ?? '{}').metadata?.name ?? ''));
    assert.equal(migrationCreates.length, 3);
    assert.equal(fake.cluster.get('deployment/environment').spec?.replicas, 2);
    assert.equal(fake.cluster.get('deployment/orchestrator').spec?.replicas, 3);
  } finally { fake.done(); }
});

test('settled owner lock handoff fails closed on changed state, active work, patch conflict, or write failure', async () => {
  for (const scenario of ['state-changed', 'read-throws', 'malformed-state', 'null-lease',
    'malformed-inventory', 'invalid-job', 'job-active', 'pod-active', 'holder-changed',
    'resource-version-changed', 'patch-failed']) {
    let failed = false;
    const unsettled = () => scenario === 'job-active' && failed;
    const ownerPods = {};
    const fake = world({
      appImages: { ...ownerImages },
      appReplicas: { environment: 2, orchestrator: 3, 'events-and-sessions': 1 },
      rolloutFails: name => {
        if (name !== 'orchestrator') return false;
        failed = true;
        if (scenario === 'pod-active') {
          const operationId = fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity
            .replace(/-abcdef123456$/, '');
          ownerPods.orchestrator = [{
            metadata: { name: 'active-owner-job-pod', labels: {
              'agentweaver.io/db-maintenance-run': operationId,
            } },
            status: { phase: 'Running' },
          }];
        }
        return true;
      },
      jobOutcome: () => unsettled() ? 'Running' : 'Complete',
      ownerPods,
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
        data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
    });
    const exec = (command, args, settings = {}) => {
      if (command === 'kubectl' && failed && scenario === 'read-throws' &&
          args[4] === 'get' && args[5] === 'lease') {
        throw new Error('connection lost during handoff read');
      }
      if (command === 'kubectl' && failed && scenario === 'state-changed' &&
          args[4] === 'get' && args[5] === 'configmap' && args[6] === STATE_NAME) {
        const result = fake.deps.exec(command, args, settings);
        if (result.status !== 0) return result;
        const state = JSON.parse(result.stdout);
        state.data['ownerUpgrade.phase'] = 'recorded';
        return { ...result, stdout: JSON.stringify(state) };
      }
      if (command === 'kubectl' && failed && scenario === 'malformed-state' &&
          args[4] === 'get' && args[5] === 'configmap' && args[6] === STATE_NAME) {
        return ok('{"data":null}');
      }
      if (command === 'kubectl' && failed && scenario === 'null-lease' &&
          args[4] === 'get' && args[5] === 'lease') {
        return ok('null');
      }
      if (command === 'kubectl' && failed && scenario === 'malformed-inventory' &&
          args[4] === 'get' && args.includes('-l')) {
        return ok('{"items":null}');
      }
      if (command === 'kubectl' && failed && scenario === 'invalid-job' &&
          args[4] === 'get' && args[5] === 'job') {
        return ok('{"metadata":null}');
      }
      if (command === 'kubectl' && failed && args[4] === 'patch' && args[5] === 'lease') {
        const patch = JSON.parse(args[args.indexOf('-p') + 1]);
        const isHandoff = patch.some(operation => operation.path === '/spec/renewTime' &&
          Date.parse(operation.value) < Date.parse('2026-10-22T10:00:00.000Z'));
        if (isHandoff) {
          const lease = fake.cluster.get(`lease/${LOCK_NAME}`);
          if (scenario === 'holder-changed') lease.spec.holderIdentity = 'different-holder';
          if (scenario === 'resource-version-changed') lease.metadata.resourceVersion = '999';
          if (scenario === 'patch-failed') return fail('connection lost during handoff patch');
        }
      }
      return fake.deps.exec(command, args, settings);
    };
    try {
      await assert.rejects(runDbMaintenance(ownerArgs({ receiptDir: fake.receiptDir }),
        { ...fake.deps, exec }), /orchestrator did not become ready/);
      assert.equal(fake.receipts[0].receipt.cleanup.lock, 'retained-for-resume', scenario);
      assert.equal(fake.cluster.get(`lease/${LOCK_NAME}`).spec.renewTime,
        '2026-10-22T10:00:00.000000Z', scenario);
    } finally { fake.done(); }
  }
});

test('settled successor resume succeeds from migrations-settled, skips jobs/drain/setup, and retains proof until closed', async () => {
  const originalSha = '3'.repeat(40);
  const originalTree = '4'.repeat(40);
  const successorSha = '5'.repeat(40);
  const successorTree = '6'.repeat(40);
  const originalImages = { ...ownerImages };
  const successorEnvDigest = `sha256:${'e'.repeat(63)}1`;
  const successorOrchDigest = `sha256:${'f'.repeat(63)}2`;
  const successorEventsDigest = `sha256:${'b'.repeat(63)}3`;
  const ownerRepoForKey = {
    'agentweaver.environment': originalImages.environment.split('@')[1],
    'agentweaver.orchestrator': originalImages.orchestrator.split('@')[1],
    'agentweaver.eventsandsessions': originalImages['events-and-sessions'].split('@')[1],
  };
  const successorOwnerDigests = {
    'agentweaver.environment': successorEnvDigest,
    'agentweaver.orchestrator': successorOrchDigest,
    'agentweaver.eventsandsessions': successorEventsDigest,
  };
  const originalFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) =>
    [repo, ownerRepoForKey[repo] ?? digest((i + 1).toString(16))]));
  const successorFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(repo =>
    [repo, successorOwnerDigests[repo] ?? originalFinalImages[repo]]));
  const originalFinalSpecSha256 = '1'.repeat(64);
  const successorFinalSpecSha256 = '2'.repeat(64);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha,
    candidateTree: originalTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: originalImages,
  });
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const markerLine = (service, schema, versions) =>
    `${GRANTS_MARKER} service=${service} schema=${schema} role=agentweaver-id-${service} versions=${versions.join(',')} planSha256=${REVIEWED_PLAN_SHA256}`;
  const fake = world({
    appImages: { ...originalImages },
    appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
    schemaRanges: {
      [successorEnvDigest]: range(22, 22),
      [successorOrchDigest]: coreRange(),
      [successorEventsDigest]: range(13, 13),
    },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '10' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'environment.schema': String(Math.max(...plan.environmentVersions)),
        'orchestrator.schema': String(Math.max(...plan.coreVersions)),
        'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
        'ownerUpgrade.operationId': originalOpId,
        'ownerUpgrade.candidateSha': originalSha,
        'ownerUpgrade.candidateTree': originalTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
        'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
        'ownerUpgrade.phase': 'migrations-settled',
        'ownerUpgrade.image.environment': originalImages.environment,
        'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
        'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
        'ownerUpgrade.completed.environment': 'true',
        'ownerUpgrade.completed.orchestrator': 'true',
        'ownerUpgrade.completed.events-and-sessions': 'true',
        'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
        'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
        'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.replicas': '3',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      },
    },
    logs: {
      environment: `${markerLine('environment', 'environment', plan.environmentVersions)}\n`,
      orchestrator: `${markerLine('orchestrator', 'orchestrator', plan.coreVersions)}\n`,
      'events-and-sessions': `${markerLine('events-and-sessions', 'events_sessions', plan.eventsVersions)}\n`,
    },
  });
  for (const [key, jobPrefix] of [
    ['environment', 'environment-migration'],
    ['orchestrator', 'orchestrator-migration'],
    ['events-and-sessions', 'events-and-sessions-migration'],
  ]) {
    const jobName = `${jobPrefix}-${originalOpId}`;
    fake.cluster.set(`job/${jobName}`, {
      apiVersion: 'batch/v1',
      kind: 'Job',
      metadata: { name: jobName, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
      spec: { template: { spec: { containers: [{ name: 'migrator', image: originalImages[key] }] } } },
    });
  }
  fake.cluster.set(`lease/${LOCK_NAME}`, {
    apiVersion: 'coordination.k8s.io/v1',
    kind: 'Lease',
    metadata: { name: LOCK_NAME, resourceVersion: '5' },
    spec: {
      holderIdentity: `${originalOpId}-prevrun`,
      acquireTime: '2026-10-22T08:00:00.000000Z',
      renewTime: '2026-10-22T08:00:00.000000Z',
      leaseDurationSeconds: 3600,
    },
  });
  const successorDeployments = Object.fromEntries([
    ['environment', imageReference('Agentweaver.Environment', successorEnvDigest)],
    ['orchestrator', imageReference('Agentweaver.Orchestrator', successorOrchDigest)],
    ['events-and-sessions', imageReference('Agentweaver.EventsAndSessions', successorEventsDigest)],
  ].map(([name, image]) => [
    name,
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name },
      spec: {
        replicas: 1,
        template: { spec: { containers: [{ name, image }] } },
      },
    },
  ]));
  let prepareOwnerRuntimeCalls = 0;
  const successorOpts = (overrides = {}) => ({
    ...ownerArgs({
      receiptDir: fake.receiptDir,
      environmentDigest: successorEnvDigest,
      orchestratorDigest: successorOrchDigest,
      eventsDigest: successorEventsDigest,
      ...overrides,
    }),
    ownerUpgrade: {
      candidateSha: successorSha,
      candidateTree: successorTree,
      resumeOwnerUpgradeFrom: originalSha,
      originalSha,
      originalTree,
      originalImages: originalFinalImages,
      originalFinalSpecSha256,
      finalImages: successorFinalImages,
      finalSpecSha256: successorFinalSpecSha256,
      deployments: successorDeployments,
      prepareOwnerRuntime: async () => { prepareOwnerRuntimeCalls += 1; },
      ...(overrides.ownerUpgrade ?? {}),
    },
  });
  const exec = (command, args, settings = {}) => {
    if (command === 'git' && args[0] === 'rev-parse' && args[1] === 'HEAD' && settings.cwd === fake.receiptDir) {
      return ok(successorSha);
    }
    if (command === 'git' && args[0] === 'rev-parse' && args[1]?.endsWith('^{tree}')) {
      return ok(successorTree);
    }
    return fake.deps.exec(command, args, settings);
  };
  const deps = {
    ...fake.deps,
    candidateRoot: fake.receiptDir,
    readPlan: () => plan,
    exec,
    readImage: async image => {
      const imgDigest = image.slice(image.indexOf('@') + 1);
      if (Object.values(originalImages).some(ref => ref.endsWith(`@${imgDigest}`))) {
        return { digest: imgDigest, sourceSha: originalSha };
      }
      return { digest: imgDigest, sourceSha: successorSha };
    },
  };
  try {
    // 1. Dry run passes without any cluster mutation.
    const dryReceipt = await runDbMaintenance(successorOpts({ execute: false }), deps);
    assert.equal(dryReceipt.result, 'dry-run-passed');
    assert.equal(prepareOwnerRuntimeCalls, 0);
    assert.equal(dryReceipt.plannedSteps[0], 'takeover-lease');
    assert.ok(!fake.calls.some(c => ['patch', 'apply', 'replace', 'create', 'delete'].includes(c.args[4]) &&
      !c.args.includes('--dry-run=server')));

    // 2. Execute enters at shared owner restore, binds successor, skips jobs/drain/setup, retains proof.
    const receipt = await runDbMaintenance(successorOpts({ execute: true }), deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(prepareOwnerRuntimeCalls, 1);
    assert.equal(receipt.steps.some(s => s.name === 'owner-upgrade-successor-bound'), true);
    assert.equal(receipt.steps.some(s => s.name === 'core-owners-ready'), true);
    assert.equal(receipt.steps.some(s => s.name === 'connectivity-verified'), false);
    assert.equal(receipt.steps.some(s => s.name === 'ownership-handover-verified'), false);
    assert.equal(receipt.steps.some(s => s.name.endsWith('-migrated')), false);
    assert.equal(fake.calls.some(c => c.args[4] === 'create' &&
      JSON.parse(c.settings.input ?? '{}').kind === 'Job'), false);
    assert.equal(fake.cluster.get('deployment/environment').spec?.replicas, 2);
    assert.equal(fake.cluster.get('deployment/orchestrator').spec?.replicas, 3);
    assert.equal(fake.cluster.get('deployment/events-and-sessions').spec?.replicas, 1);
    assert.ok(fake.cluster.has(`job/environment-migration-${originalOpId}`));
    const state = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(state['ownerUpgrade.operationId'], originalOpId);
    assert.equal(state['ownerUpgrade.phase'], 'owners-ready');
    assert.equal(state['ownerUpgrade.successorOperationId'], receipt.ownerUpgrade.successorOperationId);

    // 3. After final-stage failure at owners-ready, expire lease:
    //    - ordinary resume on original fails closed
    //    - different successor fails closed
    //    - same exact successor retries and succeeds without creating owner migration Jobs
    const lease = fake.cluster.get(`lease/${LOCK_NAME}`);
    lease.spec.renewTime = '2026-10-22T08:00:00.000000Z';
    lease.spec.acquireTime = '2026-10-22T08:00:00.000000Z';

    await assert.rejects(runDbMaintenance(ownerArgs({
      receiptDir: fake.receiptDir,
      ownerUpgrade: {
        candidateSha: originalSha,
        candidateTree: originalTree,
        resumeOwnerUpgrade: true,
        finalImages: originalFinalImages,
        finalSpecSha256: originalFinalSpecSha256,
      },
    }), { ...deps, exec: (c, a, s = {}) => c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD' && s.cwd === fake.receiptDir ? ok(originalSha) : c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}') ? ok(originalTree) : fake.deps.exec(c, a, s) }),
    /already bound to successor/);

    await assert.rejects(runDbMaintenance({
      ...successorOpts({ execute: true }),
      ownerUpgrade: {
        ...successorOpts().ownerUpgrade,
        finalSpecSha256: '9'.repeat(64),
      },
    }, deps), /already bound to successor/);

    const retryReceipt = await runDbMaintenance(successorOpts({ execute: true }), {
      ...deps,
      newRunId: () => '999999888888',
    });
    assert.equal(retryReceipt.result, 'succeeded');
    assert.equal(prepareOwnerRuntimeCalls, 2);
    assert.equal(fake.calls.filter(c => c.args[4] === 'create' &&
      JSON.parse(c.settings.input ?? '{}').kind === 'Job').length, 0);
  } finally { fake.done(); }
});

test('settled successor resume fails closed on invalid evidence with zero owner writes or Job reruns', async () => {
  const originalSha = '3'.repeat(40);
  const originalTree = '4'.repeat(40);
  const successorSha = '5'.repeat(40);
  const successorTree = '6'.repeat(40);
  const originalImages = { ...ownerImages };
  const successorDigest = `sha256:${'e'.repeat(63)}1`;
  const originalFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) => [repo, digest((i + 1).toString(16))]));
  const successorFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) =>
    [repo, repo === 'agentweaver.environment' ? successorDigest : digest((i + 1).toString(16))]));
  const originalFinalSpecSha256 = '1'.repeat(64);
  const successorFinalSpecSha256 = '2'.repeat(64);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha,
    candidateTree: originalTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: originalImages,
  });
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const fake = world({
    appImages: originalImages,
    appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '10' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'environment.schema': String(Math.max(...plan.environmentVersions)),
        'orchestrator.schema': String(Math.max(...plan.coreVersions)),
        'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
        'ownerUpgrade.operationId': originalOpId,
        'ownerUpgrade.candidateSha': originalSha,
        'ownerUpgrade.candidateTree': originalTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
        'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
        'ownerUpgrade.phase': 'runtime-configs-ready',
        'ownerUpgrade.image.environment': originalImages.environment,
        'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
        'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
        'ownerUpgrade.completed.environment': 'true',
        'ownerUpgrade.completed.orchestrator': 'true',
        'ownerUpgrade.completed.events-and-sessions': 'true',
        'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
        'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
        'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
        'ownerUpgrade.deployment.environment.uid': 'uid-environment',
        'ownerUpgrade.deployment.orchestrator.uid': 'uid-orchestrator',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'uid-events-and-sessions',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.replicas': '3',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      },
    },
  });
  const deps = {
    ...fake.deps,
    candidateRoot: fake.receiptDir,
    readPlan: () => plan,
    exec: (c, a, s = {}) => c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD' && s.cwd === fake.receiptDir
      ? ok(successorSha)
      : c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')
        ? ok(successorTree)
        : fake.deps.exec(c, a, s),
  };
  try {
    await assert.rejects(runDbMaintenance({
      ...ownerArgs({ receiptDir: fake.receiptDir, environmentDigest: successorDigest }),
      ownerUpgrade: {
        candidateSha: successorSha,
        candidateTree: successorTree,
        resumeOwnerUpgradeFrom: originalSha,
        originalSha,
        originalTree,
        originalImages: originalFinalImages,
        originalFinalSpecSha256,
        finalImages: successorFinalImages,
        finalSpecSha256: successorFinalSpecSha256,
        deployments: Object.fromEntries(['environment', 'orchestrator', 'events-and-sessions'].map(name => [
          name, { apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name }, spec: { replicas: 1, template: { spec: { containers: [{ name, image: originalImages[name] }] } } } },
        ])),
      },
    }, deps), /requires a settled original operation/);
    assert.ok(!fake.calls.some(c => ['patch', 'apply', 'replace', 'create', 'delete'].includes(c.args[4])));
  } finally { fake.done(); }
});

test('settled successor resume activates runtime maps under lock before restore and does not strand on binding CAS conflict', async () => {
  const originalSha = '3'.repeat(40);
  const originalTree = '4'.repeat(40);
  const successorSha = '5'.repeat(40);
  const successorTree = '6'.repeat(40);
  const originalImages = { ...ownerImages };
  const successorEnvDigest = `sha256:${'e'.repeat(63)}1`;
  const successorOrchDigest = `sha256:${'f'.repeat(63)}2`;
  const successorEventsDigest = `sha256:${'b'.repeat(63)}3`;
  const ownerRepoForKey = {
    'agentweaver.environment': originalImages.environment.split('@')[1],
    'agentweaver.orchestrator': originalImages.orchestrator.split('@')[1],
    'agentweaver.eventsandsessions': originalImages['events-and-sessions'].split('@')[1],
  };
  const successorOwnerDigests = {
    'agentweaver.environment': successorEnvDigest,
    'agentweaver.orchestrator': successorOrchDigest,
    'agentweaver.eventsandsessions': successorEventsDigest,
  };
  const originalFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) =>
    [repo, ownerRepoForKey[repo] ?? digest((i + 1).toString(16))]));
  const successorFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(repo =>
    [repo, successorOwnerDigests[repo] ?? originalFinalImages[repo]]));
  const originalFinalSpecSha256 = '1'.repeat(64);
  const successorFinalSpecSha256 = '2'.repeat(64);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha,
    candidateTree: originalTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: originalImages,
  });
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const markerLine = (service, schema, versions) =>
    `${GRANTS_MARKER} service=${service} schema=${schema} role=agentweaver-id-${service} versions=${versions.join(',')} planSha256=${REVIEWED_PLAN_SHA256}`;
  const fake = world({
    appImages: { ...originalImages },
    appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
    schemaRanges: {
      [successorEnvDigest]: range(22, 22),
      [successorOrchDigest]: coreRange(),
      [successorEventsDigest]: range(13, 13),
    },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '10' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'environment.schema': String(Math.max(...plan.environmentVersions)),
        'orchestrator.schema': String(Math.max(...plan.coreVersions)),
        'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
        'ownerUpgrade.operationId': originalOpId,
        'ownerUpgrade.candidateSha': originalSha,
        'ownerUpgrade.candidateTree': originalTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
        'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
        'ownerUpgrade.phase': 'migrations-settled',
        'ownerUpgrade.image.environment': originalImages.environment,
        'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
        'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
        'ownerUpgrade.completed.environment': 'true',
        'ownerUpgrade.completed.orchestrator': 'true',
        'ownerUpgrade.completed.events-and-sessions': 'true',
        'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
        'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
        'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.replicas': '3',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      },
    },
    logs: {
      environment: `${markerLine('environment', 'environment', plan.environmentVersions)}\n`,
      orchestrator: `${markerLine('orchestrator', 'orchestrator', plan.coreVersions)}\n`,
      'events-and-sessions': `${markerLine('events-and-sessions', 'events_sessions', plan.eventsVersions)}\n`,
    },
  });
  for (const [key, jobPrefix] of [
    ['environment', 'environment-migration'],
    ['orchestrator', 'orchestrator-migration'],
    ['events-and-sessions', 'events-and-sessions-migration'],
  ]) {
    const jobName = `${jobPrefix}-${originalOpId}`;
    fake.cluster.set(`job/${jobName}`, {
      apiVersion: 'batch/v1',
      kind: 'Job',
      metadata: { name: jobName, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
      spec: { template: { spec: { containers: [{ name: 'migrator', image: originalImages[key] }] } } },
    });
  }
  fake.cluster.set(`lease/${LOCK_NAME}`, {
    apiVersion: 'coordination.k8s.io/v1',
    kind: 'Lease',
    metadata: { name: LOCK_NAME, resourceVersion: '5' },
    spec: {
      holderIdentity: `${originalOpId}-prevrun`,
      acquireTime: '2026-10-22T08:00:00.000000Z',
      renewTime: '2026-10-22T08:00:00.000000Z',
      leaseDurationSeconds: 3600,
    },
  });
  let injectCasConflict = true;
  const runtimeEvents = [];
  let mapsActivated = false;
  const prepareOwnerRuntime = async () => {
    const stateNow = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.ok(stateNow['ownerUpgrade.successorOperationId'], 'successor must be bound before map activation');
    const envDep = JSON.parse(fake.deps.exec('kubectl', [
      '--context', 'ctx', '--namespace', 'agentweaver', 'get', 'deployment', 'environment', '-o', 'json',
    ]).stdout);
    assert.equal(envDep.spec?.replicas ?? 0, mapsActivated ? 2 : 0,
      'environment must be at 0 replicas on initial activation and 2 on retry');
    runtimeEvents.push(mapsActivated ? 'noop-match' : 'activated');
    mapsActivated = true;
  };
  const exec = (command, args, settings = {}) => {
    if (command === 'git' && args[0] === 'rev-parse' && args[1] === 'HEAD' && settings.cwd === fake.receiptDir) {
      return ok(successorSha);
    }
    if (command === 'git' && args[0] === 'rev-parse' && args[1]?.endsWith('^{tree}')) {
      return ok(successorTree);
    }
    if (command === 'kubectl' && args[4] === 'patch' && args[5] === 'configmap' &&
        args[6] === STATE_NAME && injectCasConflict) {
      injectCasConflict = false;
      const cm = fake.cluster.get(`configmap/${STATE_NAME}`);
      cm.metadata.resourceVersion = '11';
      fake.cluster.set(`configmap/${STATE_NAME}`, cm);
    }
    return fake.deps.exec(command, args, settings);
  };
  const deps = {
    ...fake.deps,
    candidateRoot: fake.receiptDir,
    readPlan: () => plan,
    exec,
    readImage: async image => {
      const imgDigest = image.slice(image.indexOf('@') + 1);
      if (Object.values(originalImages).some(ref => ref.endsWith(`@${imgDigest}`))) {
        return { digest: imgDigest, sourceSha: originalSha };
      }
      return { digest: imgDigest, sourceSha: successorSha };
    },
  };
  const successorDeployments = Object.fromEntries([
    ['environment', imageReference('Agentweaver.Environment', successorEnvDigest)],
    ['orchestrator', imageReference('Agentweaver.Orchestrator', successorOrchDigest)],
    ['events-and-sessions', imageReference('Agentweaver.EventsAndSessions', successorEventsDigest)],
  ].map(([name, image]) => [
    name,
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name },
      spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
    },
  ]));
  const successorOpts = {
    ...ownerArgs({
      receiptDir: fake.receiptDir,
      environmentDigest: successorEnvDigest,
      orchestratorDigest: successorOrchDigest,
      eventsDigest: successorEventsDigest,
    }),
    ownerUpgrade: {
      candidateSha: successorSha,
      candidateTree: successorTree,
      resumeOwnerUpgradeFrom: originalSha,
      originalSha,
      originalTree,
      originalImages: originalFinalImages,
      originalFinalSpecSha256,
      finalImages: successorFinalImages,
      finalSpecSha256: successorFinalSpecSha256,
      deployments: successorDeployments,
      prepareOwnerRuntime,
    },
  };
  try {
    // Binding CAS conflict leaves Lease with originalOpId prefix and does not activate maps.
    await assert.rejects(runDbMaintenance(successorOpts, deps), /ConfigMap resourceVersion mismatch/);
    assert.equal(runtimeEvents.length, 0);
    const conflictedLease = fake.cluster.get(`lease/${LOCK_NAME}`);
    assert.ok(conflictedLease.spec.holderIdentity.startsWith(`${originalOpId}-`));
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.successorOperationId'], undefined);

    // Expire Lease and retry: succeeds, binds successor, activates maps before restore.
    conflictedLease.spec.renewTime = '2026-10-22T08:00:00.000000Z';
    conflictedLease.spec.acquireTime = '2026-10-22T08:00:00.000000Z';
    const receipt = await runDbMaintenance(successorOpts, { ...deps, newRunId: () => '112233445566' });
    assert.equal(receipt.result, 'succeeded');
    assert.deepEqual(runtimeEvents, ['activated']);
    assert.ok(receipt.ownerUpgrade.leaseHolder.startsWith(`${originalOpId}-`));

    // Retry from owners-ready: map activation is a no-op match.
    const lease2 = fake.cluster.get(`lease/${LOCK_NAME}`);
    lease2.spec.renewTime = '2026-10-22T08:00:00.000000Z';
    lease2.spec.acquireTime = '2026-10-22T08:00:00.000000Z';
    const retryReceipt = await runDbMaintenance(successorOpts, { ...deps, newRunId: () => '223344556677' });
    assert.equal(retryReceipt.result, 'succeeded');
    assert.deepEqual(runtimeEvents, ['activated', 'noop-match']);
  } finally { fake.done(); }
});

test('a planned readiness gap migrates, deploys the matching digests in the same run, and records the gap', async () => {
  const fake = appWorld();
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.serviceOrder.order, 'planned-readiness-gap');
    assert.deepEqual(receipt.serviceOrder.services.map(service => [service.deployment, service.action]),
      [['environment', 'none'], ['orchestrator', 'none'], ['events-and-sessions', 'gap']]);
    const names = receipt.steps.map(step => step.name);
    assert.ok(names.indexOf('events-and-sessions-migrated') < names.indexOf('app-image-set'));
    assert.ok(names.indexOf('app-ready') < names.indexOf('roll-forward-cleared'));
    assert.deepEqual(receipt.readinessGap, { planned: true, deployments: ['events-and-sessions'],
      startedAt: '2026-10-22T10:00:00.123Z', endedAt: '2026-10-22T10:00:00.123Z', durationSeconds: 0 });
    // The state keeps the new schema versions and no roll-forward record.
    const data = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(data['environment.schema'], String(Math.max(...plan.environmentVersions)));
    assert.equal(data['orchestrator.schema'], String(Math.max(...plan.coreVersions)));
    assert.equal(data['events-and-sessions.schema'], String(Math.max(...plan.eventsVersions)));
    assert.equal(data.handoverPrincipalObjectId, PRINCIPAL_ID);
    assert.ok(!Object.keys(data).some(key => key.startsWith('rollForward.')));
    assert.deepEqual(receipt.steps.filter(step => step.name === 'app-image-set').map(step => step.deployment),
      ['events-and-sessions']);
    assert.deepEqual(receipt.steps.filter(step => step.name === 'app-ready').map(step => step.deployment),
      ['environment', 'orchestrator', 'events-and-sessions']);
    const set = fake.calls.find(call => call.args[4] === 'set');
    assert.deepEqual(set.args.slice(5), ['image', 'deployment/events-and-sessions',
      `events-and-sessions=${imageReference('Agentweaver.EventsAndSessions', digest('b'))}`]);
    assert.ok(fake.calls.some(call => call.args[4] === 'auth' && call.args.includes('deployments.apps/events-and-sessions') &&
      call.args.includes('patch')));
  } finally { fake.done(); }
});

test('a service that does not become ready fails the run after cleanup', async () => {
  const fake = appWorld({ rolloutFails: name => name === 'orchestrator' });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']),
      receiptDir: fake.receiptDir }, fake.deps), /orchestrator did not become ready/);
    assert.equal(fake.receipts[0].receipt.cleanup.lock, true);
  } finally { fake.done(); }
});

test('a failed connectivity probe stops the run before any migration Job', async () => {
  const fake = world({ probeLog: 'PROBE_TCP_FAILED host=agentweaver-pg.postgres.database.azure.com port=5432\n',
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--broker-digest', digest('c')]),
      receiptDir: fake.receiptDir }, fake.deps), /Connectivity probe under identity-broker-migration egress failed/);
    assert.ok(!fake.calls.some(call => call.args[4] === 'create' && call.settings.input?.includes('"kind":"Job"') &&
      call.settings.input.includes('-migration-abcdef123456')));
    assert.ok(![...fake.cluster.keys()].some(key => key.startsWith('job/') || key.startsWith('lease/')));
  } finally { fake.done(); }
});

test('--apps-only rolls services to the pinned digests under the lock and runs no migration step', async () => {
  const fake = appWorld();
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.scope, 'apps-only');
    assert.equal(receipt.installation.status, 'partial');
    assert.deepEqual(receipt.steps.map(step => step.name).slice(-4),
      ['app-image-set', 'app-ready', 'app-ready', 'app-ready']);
    // No identity, handover, egress, probe, or migration Job is touched.
    assert.ok(!fake.calls.some(call => call.command === 'az' && ['deployment', 'identity'].includes(call.args[0])));
    assert.equal(fake.relayCalls.length, 0);
    assert.ok(!fake.calls.some(call => call.args[4] === 'create' && call.settings.input?.includes('"kind":"Job"')));
    assert.ok(!fake.calls.some(call => call.args[4] === 'get' && call.args[5] === 'ciliumnetworkpolicy'));
    assert.equal(fake.receipts[0].receipt.cleanup.lock, true);
    assert.ok(![...fake.cluster.keys()].some(key => key.startsWith('lease/')));
  } finally { fake.done(); }
});

test('--apps-only is safe to rerun and rejects flags that reach the database', async () => {
  const fake = appWorld({ appImages: {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')) } });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.ok(!receipt.steps.some(step => step.name === 'app-image-set'));
    assert.equal(receipt.steps.filter(step => step.name === 'app-ready').length, 3);
  } finally { fake.done(); }
  for (const flag of [['--broker-digest', digest('c')], ['--reconcile-broker-egress'], ['--deploy-apps'],
    ['--handover', 'skip'], ['--postgres-admin', 'a@example.test']])
    assert.throws(() => parseDbMaintenanceArgs([...baseArgs, '--apps-only', ...flag]), /--apps-only cannot be combined/);
});

test('--apps-only fails closed when a service Deployment does not exist', async () => {
  const fake = world({ appImages: { orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')) } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']),
      receiptDir: fake.receiptDir }, fake.deps), /environment, events-and-sessions does not exist/);
    assert.ok(!fake.calls.some(call => call.args[4] === 'set' || call.args[4] === 'create'));
  } finally { fake.done(); }
});

test('the connectivity probe runs under the migration egress label with no token and no privileges', () => {
  const job = connectivityProbeJob({ name: 'p', workload: 'identity-broker-migration', runId: 'abcdef123456',
    host: DB_MAINTENANCE_TARGET.postgresHost, namespace: 'agentweaver' });
  const pod = job.spec.template.spec;
  assert.equal(job.spec.template.metadata.labels['agentweaver.io/workload'], 'identity-broker-migration');
  assert.equal(pod.automountServiceAccountToken, false);
  assert.deepEqual(pod.containers[0].resources.requests, { cpu: '25m', memory: '32Mi' });
  assert.equal(pod.containers[0].securityContext.allowPrivilegeEscalation, false);
  assert.match(pod.containers[0].image, /@sha256:[0-9a-f]{64}$/);
  assert.match(pod.containers[0].command[2], new RegExp(CONNECTIVITY_MARKER));
});

test('P1 migration Jobs provide valid settings and Events provider values match runtime config', () => {
  // Render the checked-in overlay and load the same Events & Sessions values used by its runtime Deployment.
  const resources = parseKustomizeResources(kustomize('deploy/k8s/migrations/p1-postgres').stdout).items;
  const runtime = JSON.parse(readFileSync(
    'deploy/k8s/runtime-configs/events-and-sessions-runtime-config.json', 'utf8')).data;
  // Select each named Job and index only its explicit environment so omitted values cannot pass by using defaults.
  const environmentFor = name => {
    const job = resources.find(item => item.kind === 'Job' && item.metadata?.name === name);
    assert.ok(job, `Rendered migration overlay must contain Job ${name}.`);
    return {
      command: job.spec.template.spec.containers[0].command,
      env: new Map(job.spec.template.spec.containers[0].env.map(({ name: key, value }) => [key, value])),
    };
  };
  const events = environmentFor('events-and-sessions-migration');
  const environment = environmentFor('environment-migration');
  const orchestrator = environmentFor('orchestrator-migration');
  const eventValue = key => {
    assert.ok(events.env.has(key), `${key} must be explicit in the Events & Sessions Job.`);
    return events.env.get(key);
  };
  const integer = key => {
    const value = eventValue(key);
    assert.match(value, /^-?\d+$/, `${key} must be an integer string.`);
    const parsed = Number(value);
    assert.ok(Number.isSafeInteger(parsed), `${key} must be safely representable as an integer.`);
    return parsed;
  };

  // Compare every Sessions and Messaging option that Program validates before it reaches --migrate.
  const providerKeys = [
    'EventsAndSessions__Provider__ResourceId',
    'EventsAndSessions__Provider__DatabaseName',
    'EventsAndSessions__Provider__ResourceGeneration',
    'EventsAndSessions__Provider__Schema',
    'EventsAndSessions__Provider__OptionsRevision',
    'EventsAndSessions__Provider__OptionsSchemaVersion',
    'EventsAndSessions__Provider__PollIntervalMilliseconds',
    'EventsAndSessions__Provider__ReferenceRetentionDays',
  ];
  const messagingKeys = [
    'EventsAndSessions__Messaging__OptionsRevision',
    'EventsAndSessions__Messaging__OptionsSchemaVersion',
    'EventsAndSessions__Messaging__ClaimLeaseSeconds',
    'EventsAndSessions__Messaging__MaximumMessageLifetimeDays',
  ];
  for (const key of [...providerKeys, ...messagingKeys])
    assert.equal(eventValue(key), runtime[key], `${key} must match the Events & Sessions runtime config.`);

  // Mirror the Sessions provider Validate() requirements so matching an invalid runtime value also fails.
  assert.match(eventValue(providerKeys[0]), /^[A-Za-z0-9._:-]{1,256}$/);
  assert.match(eventValue(providerKeys[1]), /^[A-Za-z0-9._:-]{1,256}$/);
  assert.ok(integer(providerKeys[2]) >= 1);
  const schema = eventValue(providerKeys[3]);
  assert.match(schema, /^[a-z][a-z0-9_]{0,62}$/);
  assert.ok(!['public', 'pg_catalog', 'information_schema'].includes(schema) && !schema.startsWith('pg_'));
  assert.match(eventValue(providerKeys[4]), /^[A-Za-z0-9._:-]{1,128}$/);
  assert.equal(integer(providerKeys[5]), 1);
  assert.ok(integer(providerKeys[6]) >= 50 && integer(providerKeys[6]) <= 30_000);
  assert.ok(integer(providerKeys[7]) >= 1 && integer(providerKeys[7]) <= 3650);

  // Mirror the Messaging provider Validate() requirements for revision and numeric bounds.
  const messagingRevision = eventValue(messagingKeys[0]);
  assert.ok(messagingRevision.length > 0 && messagingRevision.length <= 128 &&
    !/[\s\u0000-\u001f\u007f-\u009f]/u.test(messagingRevision));
  assert.equal(integer(messagingKeys[1]), 1);
  assert.ok(integer(messagingKeys[2]) >= 10 && integer(messagingKeys[2]) <= 3600);
  assert.ok(integer(messagingKeys[3]) >= 1 && integer(messagingKeys[3]) <= 7);

  // Check migration-only settings for all Jobs; Orchestrator skips provider validation before --migrate.
  assert.deepEqual(environment.command, ['dotnet', 'Agentweaver.Environment.dll', '--migrate']);
  assert.deepEqual(events.command, ['dotnet', 'Agentweaver.EventsAndSessions.dll', '--migrate']);
  assert.deepEqual(orchestrator.command, ['dotnet', 'Agentweaver.Orchestrator.dll', '--migrate']);
  for (const [env, service] of [
    [environment.env, 'Environment'],
    [events.env, 'EventsAndSessions'],
    [orchestrator.env, 'Orchestrator'],
  ]) {
    assert.ok(env.get(`ConnectionStrings__${service}Migration`), `${service} migration connection must be set.`);
    assert.match(env.get(`${service}__Migration__WorkloadIdentity__TenantId`), /^[0-9a-f-]{36}$/i);
    assert.match(env.get(`${service}__Migration__WorkloadIdentity__ClientId`), /^[0-9a-f-]{36}$/i);
    assert.equal(env.get(`${service}__Migration__WorkloadIdentity__TokenFilePath`),
      '/var/run/secrets/azure/tokens/azure-identity-token');
    assert.ok(env.get(`${service}__Migration__RuntimeRole`));
    assert.equal(env.get(`${service}__Migration__PlanSha256`), REVIEWED_PLAN_SHA256);
  }
});

const eventsImage = character => imageReference('Agentweaver.EventsAndSessions', digest(character));
const environmentImage = character => imageReference('Agentweaver.Environment', digest(character));
const apps = (running, expected = 'b') => [
  { deployment: 'environment', component: 'Agentweaver.Environment', status: 'match',
    expected: environmentImage('d'), running: environmentImage('d') },
  { deployment: 'orchestrator', component: 'Agentweaver.Orchestrator', status: 'match',
    expected: imageReference('Agentweaver.Orchestrator', digest('a')), running: imageReference('Agentweaver.Orchestrator', digest('a')) },
  { deployment: 'events-and-sessions', component: 'Agentweaver.EventsAndSessions', status: 'mismatch',
    expected: eventsImage(expected), running: eventsImage(running) },
];
const schemas = { environment: 15, orchestrator: 36, 'events-and-sessions': 10 };
test('the service order follows the schema ranges of the running and target images', () => {
  // Ranges are keyed by image reference, as the runner reads them from each image.
  const order = (running, target, current) => planServiceOrder({ appImages: apps('e'),
    ranges: { [environmentImage('d')]: range(15, 15), [apps('e')[1].expected]: coreRange(),
      [eventsImage('e')]: running, [eventsImage('b')]: target },
    targetSchema: schemas, currentSchema: { environment: 12, orchestrator: 31, 'events-and-sessions': current } });
  // The running image accepts the target schema: migrate first; deploying is optional.
  let result = order(range(8, 10), range(10, 10), 8);
  assert.equal(result.order, 'migrate-first');
  assert.equal(result.services[2].action, 'migrate-first');
  // The target image accepts the current schema: deploy first, so the service stays ready.
  result = order(undefined, range(8, 10), 8);
  assert.equal(result.order, 'deploy-first');
  assert.equal(result.services[2].action, 'deploy-first');
  // Neither image accepts the other's schema: a planned readiness gap, not an error.
  result = order(range(8, 8), range(10, 10), 8);
  assert.equal(result.order, 'planned-readiness-gap');
  assert.equal(result.services[2].action, 'gap');
  // An unknown running image and an unrecorded current schema never assume compatibility.
  assert.equal(order(undefined, range(8, 10), undefined).order, 'planned-readiness-gap');
  // A matching service needs no action.
  assert.equal(result.services[0].action, 'none');
  // A target image that rejects the reviewed plan's own target schema is the wrong digest.
  assert.throws(() => order(undefined, range(7, 8), 8), /accepts schema 7-8, not 10 from the reviewed plan/);
  assert.throws(() => order(undefined, undefined, 8), /accepts schema unknown, not 10/);
});

test('service ordering does not treat skipped Core 034 as compatible', () => {
  const orchestrator = {
    ...apps('e')[1],
    status: 'mismatch',
    running: imageReference('Agentweaver.Orchestrator', digest('e')),
  };
  const result = planServiceOrder({
    appImages: [orchestrator],
    ranges: {
      [orchestrator.expected]: coreRange(),
      [orchestrator.running]: range(31, 33),
    },
    targetSchema: { orchestrator: 35 },
    currentSchema: { orchestrator: 34 },
  });
  assert.equal(result.services[0].action, 'gap');
  assert.throws(() => planServiceOrder({
    appImages: [{ ...orchestrator, status: 'match' }],
    ranges: { [orchestrator.expected]: coreRange() },
    targetSchema: { orchestrator: 34 },
    currentSchema: { orchestrator: 33 },
  }), /supported versions: 31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54\), not 34/);
});

test('the schema range comes from the readiness check in the migrator source', () => {
  // Orchestrator requires 31 and optionally accepts 32, 33, and 35 through 53 during rollout.
  // Source text passes through redaction, which must not change the parsed range.
  const read = (path, component) => schemaRangeFromSource(redact(readFileSync(path, 'utf8')), component);
  assert.deepEqual(read('services/orchestrator/Agentweaver.Orchestrator/CoordinationOwnerMigrator.cs',
    'Agentweaver.Orchestrator'), coreRange());
  assert.deepEqual(read('services/events-and-sessions/Agentweaver.EventsAndSessions/EventsAndSessionsMigrator.cs',
    'Agentweaver.EventsAndSessions'), range(Math.max(...plan.eventsVersions), Math.max(...plan.eventsVersions)));
  const environmentSource = readFileSync(
    'services/environment/Agentweaver.Environment/EnvironmentMigrator.cs', 'utf8');
  assert.deepEqual(schemaRangeFromSource(environmentSource, 'Agentweaver.Environment'), range(22, 22));
  assert.deepEqual(schemaRangeFromSource(environmentSource.replace('CurrentSchemaVersion = 22', 'CurrentSchemaVersion = 20'),
    'Agentweaver.Environment'), range(20, 20));
  assert.equal(schemaRangeFromSource(environmentSource.replace('pending.Length > 0', 'pending.Length > 1'),
    'Agentweaver.Environment'), undefined);
  // An older image with no optional version accepts exactly its own highest version.
  const older = ['WHERE version = 1),', 'WHERE version = 21) = 1,', 'WHERE version NOT IN (1, 2, 21)),']
    .map(line => `SELECT count(*) FROM s.coordination_schema_migrations ${line}`).join('\n');
  assert.deepEqual(schemaRangeFromSource(older, 'Agentweaver.Orchestrator'), range(21, 21));
  // Other tables, a missing or repeated allow-list, and unknown components give no range.
  assert.equal(schemaRangeFromSource(older, 'Agentweaver.EventsAndSessions'), undefined);
  assert.equal(schemaRangeFromSource(older.split('\n').slice(0, 2).join('\n'), 'Agentweaver.Orchestrator'), undefined);
  assert.equal(schemaRangeFromSource(`${older}\n${older}`, 'Agentweaver.Orchestrator'), undefined);
  assert.equal(schemaRangeFromSource(older, 'Agentweaver.Other'), undefined);
});

test('pinned owner readiness shapes preserve the Core 034 gap through current Core 054', async () => {
  // These pinned source projections cover the pre-032, pre-035, and post-035 readiness shapes.
  const oldCommit = 'aab23a5daeca847966e92944a653423f2541d665';
  const newCommit = '077884663e7f7b727199fa56d405c005ccebe650';
  const queuePositionCommit = '4d21e9a75a718121f14039a3de224fd70ab8b904';
  const oldSource = `
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version NOT IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32)),
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 31) = 1,
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 0
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 1`;
  const newSource = `
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version NOT IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 33, 32)),
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 31) = 1,
    (((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 33) = 0
     OR ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 33) = 1
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 0
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 1`;
  const queuePositionSource = `
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version NOT IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 35)),
    (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 31) = 1,
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 0
     OR (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 32) = 1),
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 33) = 0
     OR (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 33) = 1),
    ((SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 35) = 0
     OR (SELECT count(*) FROM {quotedSchema}.coordination_schema_migrations WHERE version = 35) = 1)`;
  const imageCommits = {
    [imageReference('Agentweaver.Orchestrator', digest('e'))]: oldCommit,
    [imageReference('Agentweaver.Orchestrator', digest('b'))]: newCommit,
    [imageReference('Agentweaver.Orchestrator', digest('a'))]: queuePositionCommit,
  };
  const sources = { [oldCommit]: oldSource, [newCommit]: newSource, [queuePositionCommit]: queuePositionSource };
  const derive = async image => readImageSchemaRange({ image, component: 'Agentweaver.Orchestrator', repoRoot: '.',
    readImage: async reference => ({ sourceSha: imageCommits[reference] }),
    exec: (command, args) => {
      // No registry or git network access: cat-file and show return pinned local shapes.
      if (command === 'git' && args[0] === 'cat-file') return ok();
      if (command === 'git' && args[0] === 'show') return ok(sources[args[1].split(':')[0]]);
      throw new Error(`Unexpected ${command} ${args.join(' ')}`);
    } });
  const oldRange = await derive(imageReference('Agentweaver.Orchestrator', digest('e')));
  const newRange = await derive(imageReference('Agentweaver.Orchestrator', digest('a')));
  const repositoryIdentityRange = await derive(imageReference('Agentweaver.Orchestrator', digest('b')));
  assert.deepEqual(oldRange, { ...range(31, 32), sourceSha: oldCommit });
  assert.deepEqual(repositoryIdentityRange, { ...range(31, 33), sourceSha: newCommit });
  assert.deepEqual(newRange, {
    ...range(31, 35, [31, 32, 33, 35]),
    sourceSha: queuePositionCommit,
  });
  assert.doesNotMatch(queuePositionSource, /\b34\b/);
  // The source-owned compatibility contract agrees with the parsed readiness range, without
  // requiring the parser to depend on metadata that older images do not have.
  const compatibility = JSON.parse(readFileSync(
    'services/orchestrator/Agentweaver.Orchestrator/schema-compatibility.json', 'utf8'));
  const currentSource = readFileSync(
    'services/orchestrator/Agentweaver.Orchestrator/CoordinationOwnerMigrator.cs', 'utf8');
  const currentRange = schemaRangeFromSource(currentSource, 'Agentweaver.Orchestrator');
  assert.equal(newRange.maxSchema, 35);
  assert.equal(currentRange.minSchema, Math.max(...compatibility.currentImage.requiredCoreVersions));
  assert.equal(currentRange.maxSchema, Math.max(...compatibility.currentImage.optionalCoreVersions));
  assert.deepEqual(currentRange.supportedVersions, [31, 32, 33, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54]);
  assert.ok(!currentRange.supportedVersions.includes(34));
  assert.equal(oldRange.maxSchema, compatibility.preRepositoryIdentityImage.maximumKnownCoreVersion);
  assert.ok(oldRange.maxSchema < 33);
  assert.deepEqual(plan.coreVersions, compatibility.applyByDefault);
  assert.ok(!plan.coreVersions.includes(17));
  assert.ok(!plan.coreVersions.includes(34));
  assert.ok(plan.coreVersions.includes(32));
  assert.ok(plan.coreVersions.includes(35));
  assert.ok(plan.coreVersions.includes(36));
  assert.ok(plan.coreVersions.includes(37));
  assert.ok(plan.coreVersions.includes(38));
  assert.ok(plan.coreVersions.includes(39));
  assert.ok(plan.coreVersions.includes(40));
  assert.ok(plan.coreVersions.includes(41));
});

test('Core 047 requires the target owner before migration even when schema order is unknown', async () => {
  for (const current of [31, undefined]) {
    const fake = world({
      appImages: { orchestrator: imageReference('Agentweaver.Orchestrator', digest('e')),
        'events-and-sessions': eventsImage('b') },
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
        data: { handoverPrincipalObjectId: PRINCIPAL_ID, ...(current ? { 'orchestrator.schema': String(current) } : {}) } },
      schemaRanges: { [digest('a')]: coreRange(), [digest('e')]: range(31, 32), [digest('b')]: range(13, 13) },
    });
    try {
      const request = { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']),
        receiptDir: fake.receiptDir };
      if (!current) {
        await assert.rejects(runDbMaintenance(request, fake.deps),
          /Update the orchestrator Deployment to the reviewed image before Core 047/);
        assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['orchestrator.schema'], undefined);
        continue;
      }
      const receipt = await runDbMaintenance(request, fake.deps);
      assert.equal(receipt.result, 'succeeded');
      assert.equal(receipt.serviceOrder.order, 'deploy-first');
      const names = receipt.steps.map(step => step.name);
      assert.ok(names.indexOf('app-ready') < names.indexOf('orchestrator-migrated'));
      assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['orchestrator.schema'], '54');
      assert.equal(receipt.readinessGap?.planned, undefined);
    } finally { fake.done(); }
  }
});

test('a matching or absent old target image cannot bypass the Core 047 compatibility gate', async () => {
  for (const running of [undefined, imageReference('Agentweaver.Orchestrator', digest('a'))]) {
    const fake = world({ appImages: { orchestrator: running },
      schemaRanges: { [digest('a')]: range(31, 32), [digest('b')]: range(13, 13) } });
    try {
      await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']),
        receiptDir: fake.receiptDir }, fake.deps), /accepts schema 31-32, not 54 from the reviewed plan/);
      assert.ok(!fake.calls.some(call => call.args[4] === 'create'));
    } finally { fake.done(); }
  }
});

test('an image schema range is read from its source label and the source at that commit', async () => {
  const sha = '1'.repeat(40);
  const source = readFileSync('services/events-and-sessions/Agentweaver.EventsAndSessions/EventsAndSessionsMigrator.cs', 'utf8');
  const gitCalls = [];
  // A fake git: the commit is missing until fetched, then show returns the migrator source.
  const fakeGit = ({ fetched = false, showFails = false } = {}) => (command, args) => {
    gitCalls.push(args);
    if (args[0] === 'cat-file') return fetched ? ok() : fail('missing');
    if (args[0] === 'fetch') { fetched = true; return ok(); }
    if (args[0] === 'show') return showFails ? fail('bad object') : ok(source);
    throw new Error(`Unexpected git ${args.join(' ')}`);
  };
  const read = (overrides = {}) => readImageSchemaRange({ image: eventsImage('b'), component: 'Agentweaver.EventsAndSessions',
    readImage: async () => ({ sourceSha: sha }), exec: fakeGit(), repoRoot: '.', ...overrides });
  assert.deepEqual(await read(), { ...range(13, 13), sourceSha: sha });
  // A missing commit is fetched by name once, then read.
  assert.deepEqual(gitCalls.map(args => args[0]), ['cat-file', 'fetch', 'show']);
  assert.deepEqual(gitCalls[2], ['show', `${sha}:services/events-and-sessions/Agentweaver.EventsAndSessions/EventsAndSessionsMigrator.cs`]);
  // Every failure is reported as unknown with a reason; the caller decides what that means.
  assert.match((await read({ readImage: async () => { throw new Error('denied'); } })).unknown, /could not read the image labels: denied/);
  assert.match((await read({ readImage: async () => ({ sourceSha: 'main' }) })).unknown, /no source commit label/);
  assert.match((await read({ exec: fakeGit({ showFails: true }) })).unknown, /could not read .*EventsAndSessionsMigrator\.cs at 1{40}/);
  assert.match((await read({ image: 'ghcr.io/sabbour/agentweaver-events-and-sessions:latest' })).unknown, /not a published/);
  assert.match((await read({ image: `docker.io/other/events@${digest('b')}` })).unknown, /not a published/);
});

test('a target image whose schema range cannot be read stops the run before any change', async () => {
  const fake = appWorld({ schemaRanges: { [digest('a')]: coreRange() } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([
      ...baseArgs, '--events-digest', digest('c'), '--deploy-apps']),
      receiptDir: fake.receiptDir }, fake.deps), /Could not read the schema range of events-and-sessions image .*not in the test registry/);
    assert.ok(!fake.calls.some(call => call.args[4] === 'create'));
  } finally { fake.done(); }
});

test('a target digest built for another schema stops the run before any change', async () => {
  const fake = appWorld({ schemaRanges: { [digest('a')]: coreRange(), [digest('b')]: range(8, 8) } });
  try {
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--deploy-apps']),
      receiptDir: fake.receiptDir }, fake.deps), /accepts schema 8-8, not 13 from the reviewed plan/);
    assert.ok(!fake.calls.some(call => call.args[4] === 'create'));
  } finally { fake.done(); }
});

test('deploy-first moves a service to an image that accepts the current schema before any migration Job', async () => {
  const fake = appWorld({ state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID, 'events-and-sessions.schema': '8' } },
    schemaRanges: { [digest('a')]: coreRange(), [digest('b')]: range(8, 13) } });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.serviceOrder.order, 'deploy-first');
    assert.equal(receipt.readinessGap, undefined);
    const names = receipt.steps.map(step => step.name);
    assert.ok(names.indexOf('app-image-set') < names.indexOf('app-ready'));
    assert.ok(names.indexOf('app-ready') < names.indexOf('orchestrator-migrated'));
    assert.equal(names.filter(name => name === 'app-image-set').length, 1);
  } finally { fake.done(); }
});

test('migrate-first keeps a running image that accepts the target schema when no deploy is asked for', async () => {
  const fake = world({
    appImages: {
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('e')),
    },
    schemaRanges: { [digest('a')]: coreRange(), [digest('b')]: range(13, 13), [digest('e')]: range(8, 13) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.serviceOrder.order, 'migrate-first');
    assert.ok(!receipt.steps.some(step => step.name === 'app-image-set'));
    assert.deepEqual(receipt.steps.filter(step => step.name === 'app-ready').map(step => step.image),
      [imageReference('Agentweaver.Orchestrator', digest('a')),
        imageReference('Agentweaver.EventsAndSessions', digest('e'))]);
  } finally { fake.done(); }
});

test('a readiness timeout after the migration only rolls forward to the same digests', async () => {
  let unready = true;
  const fake = appWorld({ rolloutFails: name => unready && name === 'events-and-sessions' });
  try {
    const args = [...baseArgs, '--execute', '--deploy-apps', '--readiness-timeout-seconds', '60'];
    await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs(args), receiptDir: fake.receiptDir }, fake.deps),
      /events-and-sessions did not become ready within 60 seconds[\s\S]*Do not roll back; rerun the same command to roll forward/);
    const failed = fake.receipts[0].receipt;
    assert.equal(failed.result, 'failed');
    assert.equal(failed.readinessGap.startedAt, '2026-10-22T10:00:00.123Z');
    assert.equal(failed.readinessGap.endedAt, undefined);
    assert.equal(failed.cleanup.lock, true);
    const expected = imageReference('Agentweaver.EventsAndSessions', digest('b'));
    const data = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(data['rollForward.events-and-sessions'], expected);
    assert.equal(data['rollForward.runId'], 'abcdef123456');

    // Other digests, including the old image, are refused before the lock.
    for (const other of ['e', 'f']) {
      const before = fake.calls.length;
      const otherArgs = [...args];
      otherArgs[5] = digest(other);
      await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs(otherArgs), receiptDir: fake.receiptDir }, fake.deps),
      /must roll forward[\s\S]*events-and-sessions=.*sha256:b{64}[\s\S]*Rolling back to older images is not supported/);
      assert.ok(!fake.calls.slice(before).some(call => call.args[4] === 'create' || call.args[4] === 'set'));
    }

    // The same command rolls forward and clears the record; no old image is ever set.
    unready = false;
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs(args), receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.rollForward.pendingFromRun, 'abcdef123456');
    assert.ok(receipt.steps.some(step => step.name === 'roll-forward-cleared'));
    assert.ok(!Object.keys(fake.cluster.get(`configmap/${STATE_NAME}`).data).some(key => key.startsWith('rollForward.')));
    assert.ok(fake.calls.filter(call => call.args[4] === 'set').every(call => call.args.at(-1).endsWith(digest('b'))));
  } finally { fake.done(); }
});

const recordedState = { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } };

test('a workflow identity runs without Azure deployment rights once setup is done', async () => {
  const fake = world({ accountType: 'servicePrincipal', state: recordedState });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.ok(!fake.calls.some(call => call.command === 'az' && ['deployment', 'group'].includes(call.args[0])));
    assert.equal(fake.relayCalls.length, 0);
    const ready = receipt.steps.find(step => step.name === 'migration-identity-ready');
    assert.equal(ready.created, false);
    assert.equal(ready.deployed, false);
    assert.equal(fake.cluster.get('serviceaccount/p1-postgres-migration').metadata.annotations['azure.workload.identity/client-id'], CLIENT_ID);
  } finally { fake.done(); }
});

test('a workflow identity fails closed before the lock when setup is missing', async () => {
  for (const [settings, expected] of [
    [{}, /needs the ownership handover, which needs the PostgreSQL Entra administrator sign-in/],
    [{ federated: false, state: recordedState }, /needs the migration identity, which needs the PostgreSQL Entra administrator sign-in/],
    [{ identityExists: false }, /needs the migration identity and the ownership handover/],
  ]) {
    const fake = world({ accountType: 'servicePrincipal', ...settings });
    try {
      await assert.rejects(runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']),
        receiptDir: fake.receiptDir }, fake.deps), expected);
      assert.match(fake.receipts[0].receipt.error, /npm run db:maintenance:setup -- --execute/);
      assert.ok(!kubectlActions(fake.calls).some(action => ['create', 'apply', 'delete'].includes(action)));
      assert.ok(!fake.calls.some(call => call.command === 'az' && call.args[0] === 'deployment'));
    } finally { fake.done(); }
  }
});

test('--prepare-only sets up identity, egress, and handover, then stops before any Job', async () => {
  const fake = world({ identityExists: false });
  try {
    const receipt = await runDbMaintenance({ ...parseDbMaintenanceArgs(['--prepare-only', '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.scope, 'prepare');
    assert.deepEqual(receipt.steps.map(step => step.name).slice(-4),
      ['lock-acquired', 'migration-identity-ready', 'serviceaccount-and-egress-applied', 'ownership-handover-verified']);
    assert.equal(fake.relayCalls.length, 1);
    assert.ok(!fake.calls.some(call => call.args[4] === 'create' && call.settings.input?.includes('"kind":"Job"')));
    assert.ok(!fake.calls.some(call => call.args[4] === 'get' && call.args[5] === 'deployment'));
    assert.ok(![...fake.cluster.keys()].some(key => key.startsWith('lease/')));
  } finally { fake.done(); }
  assert.throws(() => parseDbMaintenanceArgs(['--prepare-only', ...baseArgs]), /--prepare-only cannot be combined with --environment-digest/);
  assert.throws(() => parseDbMaintenanceArgs(['--prepare-only', '--deploy-apps']), /--deploy-apps/);
});

test('a separate target parses every mode and prepares with its own identity names and rendered values', async () => {
  assert.equal(parseDbMaintenanceArgs(['--prepare-only', '--resource-group', 'awwus2np01']).resourceGroup, 'awwus2np01');
  assert.equal(parseDbMaintenanceArgs(['--release-lock', 'abcdef123456', '--resource-group', 'awwus2np01']).releaseLock,
    'abcdef123456');
  assert.equal(parseDbMaintenanceArgs([...baseArgs, '--resource-group', 'awwus2np01']).resourceGroup, 'awwus2np01');
  assert.throws(() => parseDbMaintenanceArgs(['--prepare-only', '--resource-group', 'other']), /not a registered install target/);

  const fake = world({ identityExists: false });
  try {
    const receipt = await runDbMaintenance({
      ...parseDbMaintenanceArgs(['--prepare-only', '--resource-group', 'awwus2np01', '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.target.postgresHost, 'awwus2np01-pg.postgres.database.azure.com');
    const deploy = fake.calls.find(call => call.command === 'az' && call.args[0] === 'deployment').args;
    assert.ok(deploy.includes('namePrefix=awwus2np01'));
    assert.equal(deploy[deploy.indexOf('--resource-group') + 1], 'awwus2np01');
    assert.ok(fake.calls.some(call => call.command === 'az' && call.args[0] === 'identity' &&
      call.args.includes('awwus2np01-id-identity-broker-migration')));
    assert.equal(fake.relayCalls[0].clusterName, 'awwus2np01-aks');
    assert.equal(fake.relayCalls[0].postgresHost, 'awwus2np01-pg.postgres.database.azure.com');
    const applied = fake.calls.filter(call => call.command === 'kubectl' && call.settings.input)
      .map(call => call.settings.input).join('\n');
    assert.ok(!applied.includes('agentweaver-pg.'), 'rendered manifests keep the default PostgreSQL host');
    assert.ok(applied.includes('awwus2np01-pg.'));
  } finally { fake.done(); }
});

test('a separate target runs the full migration on its own cluster with its own values', async () => {
  const fake = world({ state: { kind: 'ConfigMap', metadata: { name: STATE_NAME },
    data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  probeLog: `${CONNECTIVITY_MARKER} host=awwus2np01-pg.postgres.database.azure.com port=5432\n` });
  try {
    const receipt = await runDbMaintenance({
      ...parseDbMaintenanceArgs([...baseArgs, '--resource-group', 'awwus2np01', '--execute']),
      receiptDir: fake.receiptDir }, fake.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.ok(receipt.steps.some(step => step.name === 'events-and-sessions-migrated'));
    const credentials = fake.calls.find(call => call.command === 'az' && call.args.includes('get-credentials')).args;
    assert.equal(credentials[credentials.indexOf('--name') + 1], 'awwus2np01-aks');
    const applied = fake.calls.filter(call => call.command === 'kubectl' && call.settings.input)
      .map(call => call.settings.input).join('\n');
    assert.ok(applied.includes('"kind":"Job"'));
    assert.ok(!applied.includes('agentweaver-pg.'), 'rendered Jobs keep the default PostgreSQL host');
  } finally { fake.done(); }
});

test('--broker-digest quiesces both services, runs Projects settlement, preserves replicas, and enforces durable floor', async () => {
  const pcImage = `${DB_MAINTENANCE_TARGET.registry}/agentweaver.projects.config@${digest('e')}`;
  const ibImage = imageReference('Agentweaver.Identity.Broker', digest('d'));
  const fake = world({
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME },
      data: { handoverPrincipalObjectId: PRINCIPAL_ID, 'identityBroker.disableFenceRequired': 'true' },
    },
  });
  const baseExec = fake.deps.exec;
  const execWithBrokerDeployments = (command, args, settings) => {
    if (command === 'kubectl') {
      const action = args[4];
      const rest = args.slice(5);
      if (action === 'get' && rest[0] === 'deployment' && (rest[1] === 'projects-config' || rest[1] === 'identity-broker')) {
        return {
          status: 0,
          stdout: JSON.stringify({
            metadata: { name: rest[1] },
            spec: {
              replicas: rest[1] === 'projects-config' ? 3 : 2,
              template: { spec: { containers: [{ image: rest[1] === 'projects-config' ? pcImage : ibImage }] } },
            },
          }),
          stderr: '',
        };
      }
      if (action === 'get' && rest[0] === 'serviceaccount' && rest[1] === 'projects-config-migration') {
        return { status: 0, stdout: CLIENT_ID, stderr: '' };
      }
      if (action === 'get' && rest[0] === 'pods' && rest.includes('-l')) {
        return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
      }
      if (action === 'scale' || action === 'set' || action === 'annotate') {
        fake.calls.push({ command, args, settings });
        return { status: 0, stdout: '', stderr: '' };
      }
    }
    return baseExec(command, args, settings);
  };
  try {
    const args = [...baseArgs, '--broker-digest', digest('f'), '--execute'];
    const capabilityChecks = [];
    const receipt = await runDbMaintenance(
      { ...parseDbMaintenanceArgs(args), receiptDir: fake.receiptDir },
      {
        ...fake.deps,
        exec: execWithBrokerDeployments,
        verifyImageCapability: async entry => { capabilityChecks.push(entry); },
      },
    );
    assert.equal(receipt.result, 'succeeded');
    assert.deepEqual(capabilityChecks.map(c => c.capability), ['identity-broker-disable-fence', 'projects-config-settlement']);
    assert.ok(receipt.steps.some(s => s.name === 'identity-broker-migrated'));
    assert.ok(receipt.steps.some(s => s.name === 'projects-config-credential-operations-settled'));

    const scaleCalls = fake.calls.filter(c => c.command === 'kubectl' && c.args[4] === 'scale')
      .map(c => `${c.args[5]}:${c.args[6]}`);
    assert.deepEqual(scaleCalls, [
      'deployment/projects-config:--replicas=0',
      'deployment/identity-broker:--replicas=0',
      'deployment/projects-config:--replicas=3',
      'deployment/identity-broker:--replicas=2',
    ]);
    const setBrokerImage = fake.calls.findIndex(c => c.command === 'kubectl' && c.args[4] === 'set' &&
      c.args[5] === 'image' && c.args[6] === 'deployment/identity-broker' &&
      c.args[7] === `identity-broker=${imageReference('Agentweaver.Identity.Broker', digest('f'))}`);
    const restoreBroker = fake.calls.findIndex(c => c.command === 'kubectl' && c.args[4] === 'scale' &&
      c.args[5] === 'deployment/identity-broker' && c.args[6] === '--replicas=2');
    assert.ok(setBrokerImage >= 0 && setBrokerImage < restoreBroker);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['identityBroker.disableFenceRequired'], 'true');
  } finally { fake.done(); }
});

test('--broker-digest fails closed before scaling when Projects image lacks settlement or when pod stop times out', async () => {
  const pcImage = `${DB_MAINTENANCE_TARGET.registry}/agentweaver.projects.config@${digest('e')}`;
  const fakeOldPc = world({});
  const baseOldExec = fakeOldPc.deps.exec;
  const oldPcExec = (command, args, settings) => {
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' && args[6] === 'projects-config') {
      return {
        status: 0,
        stdout: JSON.stringify({
          metadata: { name: 'projects-config' },
          spec: { replicas: 1, template: { spec: { containers: [{ image: pcImage }] } } },
        }),
        stderr: '',
      };
    }
    return baseOldExec(command, args, settings);
  };
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--broker-digest', digest('f'), '--execute']), receiptDir: fakeOldPc.receiptDir },
        {
          ...fakeOldPc.deps,
          exec: oldPcExec,
          verifyImageCapability: async ({ capability }) => {
            if (capability === 'projects-config-settlement') throw new Error('missing --settle-credential-operations');
          },
        },
      ),
      /missing --settle-credential-operations/);
    assert.equal(fakeOldPc.calls.some(c => c.command === 'kubectl' && c.args[4] === 'scale'), false);
  } finally { fakeOldPc.done(); }

  const fakeTimeout = world({});
  const baseTimeoutExec = fakeTimeout.deps.exec;
  const timeoutExec = (command, args, settings) => {
    if (command === 'kubectl') {
      const action = args[4];
      const rest = args.slice(5);
      if (action === 'get' && rest[0] === 'deployment' && rest[1] === 'projects-config') {
        return {
          status: 0,
          stdout: JSON.stringify({
            metadata: { name: 'projects-config' },
            spec: { replicas: 1, template: { spec: { containers: [{ image: pcImage }] } } },
          }),
          stderr: '',
        };
      }
      if (action === 'get' && rest[0] === 'serviceaccount' && rest[1] === 'projects-config-migration') {
        return { status: 0, stdout: CLIENT_ID, stderr: '' };
      }
      if (action === 'scale' || action === 'annotate') return { status: 0, stdout: '', stderr: '' };
      if (action === 'get' && rest[0] === 'pods' && rest.includes('app.kubernetes.io/name=projects-config')) {
        return {
          status: 0,
          stdout: JSON.stringify({
            items: [{ metadata: { name: 'projects-config-0', labels: { 'app.kubernetes.io/name': 'projects-config' } } }],
          }),
          stderr: '',
        };
      }
    }
    return baseTimeoutExec(command, args, settings);
  };
  const realNow = Date.now;
  let clock = 1_000_000;
  Date.now = () => (clock += 70_000);
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--broker-digest', digest('f'), '--execute']), receiptDir: fakeTimeout.receiptDir },
        { ...fakeTimeout.deps, exec: timeoutExec, verifyImageCapability: async () => {} },
      ),
      /Timed out waiting for deployment\/projects-config pods to stop/);
    assert.equal(fakeTimeout.calls.some(c => c.command === 'kubectl' && c.args[4] === 'create' &&
      c.settings?.input?.includes('"kind":"Job"') &&
      c.settings?.input?.includes('"image":"ghcr.io/sabbour/agentweaver.identity.broker@')), false);
  } finally {
    Date.now = realNow;
    fakeTimeout.done();
  }
});

function schema18ReadOnlyLedgerPlan() {
  const cloned = structuredClone(plan);
  cloned.environmentVersions = Array.from({ length: 18 }, (_, index) => index + 1);
  const env = cloned.services.find(service => service.service === 'environment');
  const ledgerTables = new Set([
    'platform_policy_apply_reservations',
    'platform_policy_proof_holds',
    'platform_policy_proof_receipts',
  ]);
  const removedTables = new Set([
    'platform_policy_coordination',
    'platform_policy_freezes',
    'platform_policy_target_generations',
    'platform_policy_active_claims',
    'platform_policy_abort_handoffs',
  ]);
  env.tables = env.tables
    .filter(table => !removedTables.has(table.table))
    .map(table => ledgerTables.has(table.table) ? { ...table, privileges: ['SELECT'] } : table);
  return cloned;
}

test('Environment Policy ledger cutover forces a same-schema planned readiness gap and blocks migrations-only', async () => {
  const schema18Plan = schema18ReadOnlyLedgerPlan();
  const schema18PlanSha = p1PostgresPlanHash(schema18Plan);
  const schema18Logs = {
    ...goodLogs,
    environment: `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=environment schema=environment role=agentweaver-id-environment planSha256=${schema18PlanSha} versions=${schema18Plan.environmentVersions.join(',')}\n`,
    orchestrator: `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=orchestrator schema=orchestrator role=agentweaver-id-orchestrator planSha256=${schema18PlanSha} versions=${schema18Plan.coreVersions.join(',')}\n`,
    'events-and-sessions': `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=events-and-sessions schema=events_sessions role=agentweaver-id-events-and-sessions planSha256=${schema18PlanSha} versions=${schema18Plan.eventsVersions.join(',')}\n`,
  };
  const readPlan = () => schema18Plan;
  const oldEnv = imageReference('Agentweaver.Environment', digest('e'));
  const schema18 = {
    'environment.schema': '18',
    'orchestrator.schema': String(Math.max(...plan.coreVersions)),
    'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
    handoverPrincipalObjectId: PRINCIPAL_ID,
  };
  const fakeNoDeploy = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { ...schema18 } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fakeNoDeploy.receiptDir }, { ...fakeNoDeploy.deps, readPlan }),
      /requires --deploy-apps on an existing Environment deployment/);
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']), receiptDir: fakeNoDeploy.receiptDir }, { ...fakeNoDeploy.deps, readPlan }),
      /Environment Policy ledger cutover changes grants at schema 18 and requires --deploy-apps/);
  } finally { fakeNoDeploy.done(); }

  // --migrations-only is also blocked when an existing Environment Deployment already matches the target digest.
  const fakeMatchMigOnly = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { ...schema18 } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']), receiptDir: fakeMatchMigOnly.receiptDir }, { ...fakeMatchMigOnly.deps, readPlan }),
      /Environment Policy ledger cutover changes grants at schema 18 and requires --deploy-apps/);
  } finally { fakeMatchMigOnly.done(); }

  // --migrations-only also rejects if an Environment Deployment appears between preflight and acquiring the lock.
  const fakeAppeared = world({
    appImages: {
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let migEnvChecks = 0;
  const appearedExec = (command, args, settings = {}) => {
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' && args[6] === 'environment') {
      migEnvChecks++;
      if (migEnvChecks >= 2)
        return ok(imageReference('Agentweaver.Environment', digest('d')));
    }
    return fakeAppeared.deps.exec(command, args, settings);
  };
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']), receiptDir: fakeAppeared.receiptDir },
        { ...fakeAppeared.deps, readPlan, exec: appearedExec }),
      /Environment Policy ledger cutover changes grants at schema 18 and requires --deploy-apps/);
  } finally { fakeAppeared.done(); }

  // Fresh install (--migrations-only) rejects when non-terminal environment pods exist even if Deployment is absent.
  const fakeOrphanPod = world({
    appImages: { orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')) },
    ownerPods: { environment: [{ metadata: { name: 'env-orphan-0' }, status: { phase: 'Running' } }] },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--migrations-only', '--execute']), receiptDir: fakeOrphanPod.receiptDir }, { ...fakeOrphanPod.deps, readPlan }),
      /requires zero non-terminal environment pods/);
  } finally { fakeOrphanPod.done(); }

  // Orchestrator Core 047 failure (mismatch or absent) happens BEFORE stopping Environment.
  const fakeOldOrch = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2 },
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18), [digest('f')]: coreRange() },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeOldOrch.receiptDir }, { ...fakeOldOrch.deps, readPlan }),
      /Update the orchestrator Deployment to the reviewed image before Core 047/);
    assert.equal(fakeOldOrch.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' && call.args[5] === 'deployment'), false);
  } finally { fakeOldOrch.done(); }

  const fakeAbsentOrch = world({
    appImages: {
      environment: oldEnv,
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2 },
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeAbsentOrch.receiptDir }, { ...fakeAbsentOrch.deps, readPlan }),
      /Update the orchestrator Deployment to the reviewed image before Core 047/);
    assert.equal(fakeAbsentOrch.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' && call.args[5] === 'deployment'), false);
  } finally { fakeAbsentOrch.done(); }

  // Matching Environment image still requires --deploy-apps and dry-run reports environment-drain and environment-restore.
  const fakeMatchNoDeploy = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fakeMatchNoDeploy.receiptDir }, { ...fakeMatchNoDeploy.deps, readPlan }),
      /requires --deploy-apps on an existing Environment deployment/);
    const dryRun = await runDbMaintenance(
      { ...parseDbMaintenanceArgs([...baseArgs, '--deploy-apps']), receiptDir: fakeMatchNoDeploy.receiptDir },
      { ...fakeMatchNoDeploy.deps, readPlan });
    assert.equal(dryRun.result, 'dry-run-passed');
    assert.ok(dryRun.plannedSteps.includes('environment-drain'));
    assert.ok(dryRun.plannedSteps.includes('environment-restore'));
    assert.ok(dryRun.plannedSteps.indexOf('environment-drain') < dryRun.plannedSteps.indexOf('environment-job'));
    assert.ok(dryRun.plannedSteps.indexOf('events-and-sessions-job') < dryRun.plannedSteps.indexOf('environment-restore'));
  } finally { fakeMatchNoDeploy.done(); }

  // Outage cutover drains Environment via deployment patch, revokes INSERT, rolls to approved digest, restores replicas, and clears recovery.
  const fakeDeploy = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2 },
    ownerPods: {
      environment: [{
        metadata: { name: 'environment-old-0' },
        status: { phase: 'Running' },
        spec: { containers: [{ name: 'environment', image: oldEnv }] },
      }],
    },
    logs: schema18Logs,
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    const receipt = await runDbMaintenance(
      { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeDeploy.receiptDir },
      { ...fakeDeploy.deps, readPlan });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.serviceOrder.order, 'planned-readiness-gap');
    const stepNames = receipt.steps.map(step => step.name);
    assert.ok(stepNames.indexOf('environment-drained') < stepNames.indexOf('environment-migrated'));
    assert.ok(stepNames.indexOf('environment-migrated') < stepNames.indexOf('app-image-set'));
    assert.ok(stepNames.indexOf('app-ready') < stepNames.indexOf('roll-forward-cleared'));
    assert.equal(fakeDeploy.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' &&
      call.args[5] === 'deployment' && call.args[6] === 'environment' && call.args.includes('{"spec":{"replicas":0}}')), true);
    assert.equal(fakeDeploy.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' &&
      call.args[5] === 'deployment' && call.args[6] === 'environment' && call.args.includes('{"spec":{"replicas":2}}')), true);
    assert.equal(fakeDeploy.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.environmentPriorReplicas'], undefined);
    assert.equal(fakeDeploy.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.planSha256'], undefined);
  } finally { fakeDeploy.done(); }

  // Competing scale-up immediately before environment-migration aborts before creating the grant job.
  const fakeScaleRace = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 1 },
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let envReplicaReads = 0;
  const raceExec = (command, args, settings = {}) => {
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' && args[6] === 'environment' &&
        args.includes('jsonpath={.spec.replicas}')) {
      envReplicaReads++;
      if (envReplicaReads >= 3) return ok('1');
    }
    return fakeScaleRace.deps.exec(command, args, settings);
  };
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeScaleRace.receiptDir },
        { ...fakeScaleRace.deps, readPlan, exec: raceExec }),
      /scaled or has active pods immediately before environment-migration/);
    assert.equal(fakeScaleRace.calls.some(call => call.command === 'kubectl' && call.args[4] === 'create' &&
      call.settings?.input?.includes('environment-migration-')), false);
  } finally { fakeScaleRace.done(); }

  // Prior replica count 0 is preserved and restored to 0 (not 1).
  const fakeZeroReplicas = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 0 },
    logs: schema18Logs,
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    const receipt = await runDbMaintenance(
      { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeZeroReplicas.receiptDir },
      { ...fakeZeroReplicas.deps, readPlan });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.steps.find(step => step.name === 'environment-drained')?.priorReplicas, 0);
    assert.equal(fakeZeroReplicas.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' &&
      call.args[5] === 'deployment' && call.args[6] === 'environment' && call.args.includes('{"spec":{"replicas":0}}')), true);
    assert.equal(fakeZeroReplicas.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' &&
      call.args[5] === 'deployment' && call.args[6] === 'environment' && call.args.includes('{"spec":{"replicas":1}}')), false);
  } finally { fakeZeroReplicas.done(); }

  // Stale preflight state (environment image changed before lock) is rejected under the lock.
  const fakeStale = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('e')]: range(18, 18), [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { ...schema18 } },
  });
  let envReads = 0;
  const staleExec = (command, args, settings = {}) => {
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' && args[6] === 'environment' &&
        !args.includes('jsonpath={.spec.replicas}')) {
      envReads++;
      if (envReads >= 2)
        return ok(imageReference('Agentweaver.Environment', digest('d')));
    }
    return fakeStale.deps.exec(command, args, settings);
  };
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeStale.receiptDir },
        { ...fakeStale.deps, readPlan, exec: staleExec }),
      /Deployment environment image changed before acquiring the maintenance lock/);
  } finally { fakeStale.done(); }
});

test('Environment Policy ledger cutover rejects --apps-only image changes and allows exact-digest roll-forward', async () => {
  const schema18Plan = schema18ReadOnlyLedgerPlan();
  const schema18PlanSha = p1PostgresPlanHash(schema18Plan);
  const readPlan = () => schema18Plan;
  const oldEnv = imageReference('Agentweaver.Environment', digest('e'));
  const fakeOld = world({
    appImages: {
      environment: oldEnv,
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']), receiptDir: fakeOld.receiptDir }, { ...fakeOld.deps, readPlan }),
      /--apps-only cannot change the Environment image for the Policy ledger cutover/);
    assert.equal(fakeOld.calls.some(call => call.command === 'kubectl' && call.args[4] === 'set'), false);
  } finally { fakeOld.done(); }

  const fakeUnknown = world({
    appImages: {
      environment: 'ghcr.io/sabbour/agentweaver.environment:latest',
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']), receiptDir: fakeUnknown.receiptDir }, { ...fakeUnknown.deps, readPlan }),
      /--apps-only cannot change the Environment image for the Policy ledger cutover/);
    assert.equal(fakeUnknown.calls.some(call => call.command === 'kubectl' && call.args[4] === 'set'), false);
  } finally { fakeUnknown.done(); }

  // Exact-digest roll-forward after interruption AFTER image write (environment already matches target digest, replicas 0).
  const targetEnv = imageReference('Agentweaver.Environment', digest('d'));
  const targetOrch = imageReference('Agentweaver.Orchestrator', digest('a'));
  const targetEvents = imageReference('Agentweaver.EventsAndSessions', digest('b'));
  const fakeResume = world({
    appImages: {
      environment: targetEnv,
      orchestrator: targetOrch,
      'events-and-sessions': targetEvents,
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
    logs: {
      environment: `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=environment schema=environment role=agentweaver-id-environment planSha256=${schema18PlanSha} versions=${schema18Plan.environmentVersions.join(',')}\n`,
      orchestrator: `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=orchestrator schema=orchestrator role=agentweaver-id-orchestrator planSha256=${schema18PlanSha} versions=${schema18Plan.coreVersions.join(',')}\n`,
      'events-and-sessions': `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED service=events-and-sessions schema=events_sessions role=agentweaver-id-events-and-sessions planSha256=${schema18PlanSha} versions=${schema18Plan.eventsVersions.join(',')}\n`,
    },
    appReplicas: { environment: 0 },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'rollForward.planSha256': schema18PlanSha,
        'rollForward.environmentPriorReplicas': '2',
        'rollForward.environment': targetEnv,
        'rollForward.orchestrator': targetOrch,
        'rollForward.events-and-sessions': targetEvents,
        'rollForward.runId': 'prior-run',
      },
    },
  });
  try {
    await assert.rejects(
      runDbMaintenance({
        ...parseDbMaintenanceArgs(['--environment-digest', digest('e'), '--orchestrator-digest', digest('a'), '--events-digest', digest('b'), '--execute', '--deploy-apps']),
        receiptDir: fakeResume.receiptDir,
      }, { ...fakeResume.deps, readPlan }),
      /must roll forward\. Rerun with the same digests: environment=/);
    const receipt = await runDbMaintenance(
      { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--deploy-apps']), receiptDir: fakeResume.receiptDir },
      { ...fakeResume.deps, readPlan });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.rollForward.pendingFromRun, 'prior-run');
    assert.equal(receipt.rollForward.environmentPriorReplicas, 2);
    assert.equal(fakeResume.calls.some(call => call.command === 'kubectl' && call.args[4] === 'patch' &&
      call.args[5] === 'deployment' && call.args[6] === 'environment' && call.args.includes('{"spec":{"replicas":2}}')), true);
    assert.equal(fakeResume.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.environment'], undefined);
    assert.equal(fakeResume.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.environmentPriorReplicas'], undefined);
    assert.equal(fakeResume.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.planSha256'], undefined);
  } finally { fakeResume.done(); }

  // --apps-only cannot clear a pending Policy ledger recovery record even when environment already matches.
  const fakeAppsOnlyRecovery = world({
    appImages: {
      environment: targetEnv,
      orchestrator: targetOrch,
      'events-and-sessions': targetEvents,
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'rollForward.planSha256': schema18PlanSha,
        'rollForward.environment': targetEnv,
        'rollForward.runId': 'prior-run',
      },
    },
  });
  try {
    await assert.rejects(
      runDbMaintenance({ ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']), receiptDir: fakeAppsOnlyRecovery.receiptDir }, { ...fakeAppsOnlyRecovery.deps, readPlan }),
      /--apps-only cannot clear a pending Policy ledger recovery record/);
    assert.ok(fakeAppsOnlyRecovery.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.environment']);
  } finally { fakeAppsOnlyRecovery.done(); }
});

test('Environment Policy ledger cutover rejects mixed image source revisions or platform digest mismatches', async () => {
  const schema18Plan = schema18ReadOnlyLedgerPlan();
  const readPlan = () => schema18Plan;
  const fakeWrongSha = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    schemaRanges: { [digest('d')]: range(18, 18) },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  try {
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fakeWrongSha.receiptDir },
        { ...fakeWrongSha.deps, readPlan, readImage: async image => ({ digest: image.slice(image.indexOf('@') + 1), sourceSha: 'b'.repeat(40) }) }),
      /revision .* does not match reviewed checkout/);

    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fakeWrongSha.receiptDir },
        { ...fakeWrongSha.deps, readPlan, readImage: async () => ({ digest: digest('9'), sourceSha: 'a'.repeat(40) }) }),
      /platform digest .* does not match approved digest/);

    // --apps-only also verifies all three P1 image source revisions before any write.
    await assert.rejects(
      runDbMaintenance(
        { ...parseDbMaintenanceArgs([...baseArgs, '--execute', '--apps-only']), receiptDir: fakeWrongSha.receiptDir },
        { ...fakeWrongSha.deps, readPlan, readImage: async image => ({
          digest: image.slice(image.indexOf('@') + 1),
          sourceSha: image.includes('agentweaver.orchestrator') ? 'b'.repeat(40) : 'a'.repeat(40),
        }) }),
      /revision .* does not match reviewed checkout/);
  } finally { fakeWrongSha.done(); }
});

test('MAINTENANCE_STATE_READ_OPTIONS preserves owner Deployment fields through real exec redaction while protecting secrets and rejecting invalid values', async () => {
  const validConfigMap = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: {
      name: STATE_NAME,
      resourceVersion: '98765',
      annotations: { secret: 'AccountKey=metadata-secret-value==' },
    },
    binaryData: { raw: 'c2VjcmV0' },
    data: {
      'ownerUpgrade.phase': 'migrations-settled',
      'ownerUpgrade.deployment.environment.uid': '11111111-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.environment.replicas': '2',
      'ownerUpgrade.deployment.environment.originalTemplateSha256': '1'.repeat(64),
      'ownerUpgrade.deployment.orchestrator.uid': '22222222-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.orchestrator.replicas': '0',
      'ownerUpgrade.deployment.orchestrator.originalTemplateSha256': '2'.repeat(64),
      'ownerUpgrade.deployment.events-and-sessions.uid': '33333333-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      'ownerUpgrade.deployment.events-and-sessions.originalTemplateSha256': '3'.repeat(64),
      unrelatedSecret: 'Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk',
      unrelatedConn: 'AccountKey=body-secret-value==',
      multilineConn: 'AccountKey=first-line\nsecond-line',
    },
  };

  // Without the projection, exec.mjs redacts the dotted keys as JWT false positives.
  const unprojected = JSON.parse(
    run(process.execPath, ['-e', `process.stdout.write(${JSON.stringify(JSON.stringify(validConfigMap))})`]).stdout,
  );
  for (const name of ['environment', 'orchestrator', 'events-and-sessions']) {
    assert.equal(unprojected.data[`ownerUpgrade.deployment.${name}.uid`], undefined);
    assert.equal(unprojected.data[`ownerUpgrade.deployment.${name}.replicas`], undefined);
    assert.equal(
      unprojected.data[`ownerUpgrade.deployment.${name}.originalTemplateSha256`],
      undefined,
    );
  }

  // With the projection, valid fields and metadata.resourceVersion survive; secrets and extra metadata do not.
  const projected = JSON.parse(
    run(
      process.execPath,
      ['-e', `process.stdout.write(${JSON.stringify(JSON.stringify(validConfigMap))})`],
      MAINTENANCE_STATE_READ_OPTIONS,
    ).stdout,
  );
  assert.deepEqual(projected.metadata, { resourceVersion: '98765' });
  assert.equal(projected.binaryData, undefined);
  assert.equal(projected.data['ownerUpgrade.phase'], 'migrations-settled');
  assert.equal(projected.data['ownerUpgrade.deployment.environment.uid'], '11111111-2222-4333-8444-555555555555');
  assert.equal(projected.data['ownerUpgrade.deployment.environment.replicas'], '2');
  assert.equal(projected.data['ownerUpgrade.deployment.environment.originalTemplateSha256'], '1'.repeat(64));
  assert.equal(projected.data['ownerUpgrade.deployment.orchestrator.uid'], '22222222-2222-4333-8444-555555555555');
  assert.equal(projected.data['ownerUpgrade.deployment.orchestrator.replicas'], '0');
  assert.equal(projected.data['ownerUpgrade.deployment.orchestrator.originalTemplateSha256'], '2'.repeat(64));
  assert.equal(projected.data['ownerUpgrade.deployment.events-and-sessions.uid'], '33333333-2222-4333-8444-555555555555');
  assert.equal(projected.data['ownerUpgrade.deployment.events-and-sessions.replicas'], '1');
  assert.equal(projected.data['ownerUpgrade.deployment.events-and-sessions.originalTemplateSha256'], '3'.repeat(64));
  assert.equal(projected.data.unrelatedSecret, '[redacted]');
  assert.equal(projected.data.unrelatedConn, '[redacted]');
  assert.equal(projected.data.multilineConn, '[redacted]');
  assert.ok(!JSON.stringify(projected).includes('metadata-secret-value'));
  assert.ok(!JSON.stringify(projected).includes('body-secret-value'));

  // Invalid UUID or replica entries are never restored under the dotted keys.
  const invalidConfigMap = {
    metadata: { resourceVersion: '99' },
    data: {
      'ownerUpgrade.deployment.environment.uid': 'not-a-uuid-AccountKey=leak',
      'ownerUpgrade.deployment.environment.replicas': '-1',
      'ownerUpgrade.deployment.orchestrator.uid': '22222222-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.orchestrator.replicas': '01',
      'ownerUpgrade.deployment.events-and-sessions.replicas': '2.5',
      'ownerUpgrade.deployment.events-and-sessions.originalTemplateSha256': 'not-a-hash',
    },
  };
  const invalidProjected = JSON.parse(
    run(
      process.execPath,
      ['-e', `process.stdout.write(${JSON.stringify(JSON.stringify(invalidConfigMap))})`],
      MAINTENANCE_STATE_READ_OPTIONS,
    ).stdout,
  );
  assert.equal(invalidProjected.data['ownerUpgrade.deployment.environment.uid'], undefined);
  assert.equal(invalidProjected.data['ownerUpgrade.deployment.environment.replicas'], undefined);
  assert.equal(invalidProjected.data['ownerUpgrade.deployment.orchestrator.uid'], '22222222-2222-4333-8444-555555555555');
  assert.equal(invalidProjected.data['ownerUpgrade.deployment.orchestrator.replicas'], undefined);
  assert.equal(invalidProjected.data['ownerUpgrade.deployment.events-and-sessions.replicas'], undefined);
  assert.equal(
    invalidProjected.data[
      'ownerUpgrade.deployment.events-and-sessions.originalTemplateSha256'
    ],
    undefined,
  );
  assert.ok(!JSON.stringify(invalidProjected).includes('leak'));

  // Both preflight and under-Lease rereads in runDbMaintenance pass the projection options.
  const fake = world({
    state: validConfigMap,
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
  });
  try {
    await runDbMaintenance(
      { ...parseDbMaintenanceArgs([...baseArgs, '--execute']), receiptDir: fake.receiptDir },
      {
        ...fake.deps,
        exec: (command, args, settings = {}) => {
          if (command === 'kubectl' && args[4] === 'get' && args[5] === 'configmap' && args[6] === STATE_NAME && args.includes('-o') && args.includes('json')) {
            assert.equal(typeof settings.projectJson, 'function');
            assert.equal(settings.preserveProjectedJson, true);
            const raw = fake.deps.exec(command, args, settings);
            return raw.status === 0
              ? run(process.execPath, ['-e', `process.stdout.write(${JSON.stringify(raw.stdout)})`], settings)
              : raw;
          }
          return fake.deps.exec(command, args, settings);
        },
      },
    );
    const stateReads = fake.calls.filter(
      call => call.command === 'kubectl' && call.args[4] === 'get' && call.args[5] === 'configmap' && call.args[6] === STATE_NAME && call.args.includes('-o') && call.args.includes('json'),
    );
    assert.equal(stateReads.length, 2);
    for (const readCall of stateReads) {
      assert.equal(typeof readCall.settings.projectJson, 'function');
      assert.equal(readCall.settings.preserveProjectedJson, true);
    }
  } finally {
    fake.done();
  }
});

test('settled successor resume accepts exact original rollForward record (including 0 env replicas), rejects partial/mismatched records, and clears only with CAS after readiness', async () => {
  const originalSha = '1'.repeat(40);
  const originalTree = '2'.repeat(40);
  const successorSha = '3'.repeat(40);
  const successorTree = '4'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalImages = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const successorImages = {
    environment: imageReference('Agentweaver.Environment', digest('e')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('c')),
  };
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha,
    candidateTree: originalTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: originalImages,
  });
  const successorOpId = coreOwnerOperationId({
    candidateSha: successorSha,
    candidateTree: successorTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: successorImages,
  });
  const originalRunId = '123456789abc';
  const originalOwnerDigests = {
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const successorOwnerDigests = {
    'agentweaver.environment': digest('e'),
    'agentweaver.orchestrator': digest('f'),
    'agentweaver.eventsandsessions': digest('c'),
  };
  const originalFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(repo => [repo, originalOwnerDigests[repo] ?? digest('1')]));
  const successorFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(repo => [repo, successorOwnerDigests[repo] ?? digest('2')]));
  const originalFinalSpecSha256 = 'a'.repeat(64);
  const successorFinalSpecSha256 = 'b'.repeat(64);
  const matchingRollForward = {
    'rollForward.environment': originalImages.environment,
    'rollForward.orchestrator': originalImages.orchestrator,
    'rollForward.events-and-sessions': originalImages['events-and-sessions'],
    'rollForward.planSha256': REVIEWED_PLAN_SHA256,
    'rollForward.runId': originalRunId,
    'rollForward.since': '2026-10-22T07:55:00.000Z',
    'rollForward.environmentPriorReplicas': '0',
  };
  const baseWorld = ({ rollForwardEntries = matchingRollForward, envReplicas = 0, rolloutFails = false } = {}) => {
    const fake = world({
      appImages: {
        environment: imageReference('Agentweaver.Environment', digest('e')),
        orchestrator: imageReference('Agentweaver.Orchestrator', digest('f')),
        'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('c')),
      },
      appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
      schemaRanges: {
        [digest('e')]: range(22, 22),
        [digest('d')]: range(22, 22),
        [digest('a')]: coreRange(),
        [digest('f')]: coreRange(),
        [digest('b')]: range(13, 13),
        [digest('c')]: range(13, 13),
      },
      rolloutFails,
      state: {
        kind: 'ConfigMap',
        metadata: { name: STATE_NAME, resourceVersion: '10' },
        data: {
          handoverPrincipalObjectId: PRINCIPAL_ID,
          'environment.schema': '22',
          'orchestrator.schema': '54',
          'events-and-sessions.schema': '13',
          'ownerUpgrade.operationId': originalOpId,
          'ownerUpgrade.runId': originalRunId,
          'ownerUpgrade.candidateSha': originalSha,
          'ownerUpgrade.candidateTree': originalTree,
          'ownerUpgrade.target': targetId,
          'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
          'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
          'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
          'ownerUpgrade.phase': 'migrations-settled',
          'ownerUpgrade.image.environment': originalImages.environment,
          'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
          'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
          'ownerUpgrade.completed.environment': 'true',
          'ownerUpgrade.completed.orchestrator': 'true',
          'ownerUpgrade.completed.events-and-sessions': 'true',
          'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
          'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
          'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
          'ownerUpgrade.deployment.environment.uid': 'environment-uid',
          'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
          'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
          'ownerUpgrade.deployment.environment.replicas': String(envReplicas),
          'ownerUpgrade.deployment.orchestrator.replicas': '3',
          'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
          ...rollForwardEntries,
        },
      },
      logs: {
        environment: `${marker('environment', 'environment', plan.environmentVersions)}\n`,
        orchestrator: `${marker('orchestrator', 'orchestrator', plan.coreVersions)}\n`,
        'events-and-sessions': `${marker('events-and-sessions', 'events_sessions', plan.eventsVersions)}\n`,
      },
    });
    for (const [key, jobPrefix] of [
      ['environment', 'environment-migration'],
      ['orchestrator', 'orchestrator-migration'],
      ['events-and-sessions', 'events-and-sessions-migration'],
    ]) {
      const jobName = `${jobPrefix}-${originalOpId}`;
      fake.cluster.set(`job/${jobName}`, {
        apiVersion: 'batch/v1',
        kind: 'Job',
        metadata: { name: jobName, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
        spec: { template: { spec: { containers: [{ name: 'migrator', image: originalImages[key] }] } } },
      });
    }
    fake.cluster.set(`lease/${LOCK_NAME}`, {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, resourceVersion: '5' },
      spec: {
        holderIdentity: `${originalOpId}-prevrun`,
        acquireTime: '2026-10-22T08:00:00.000000Z',
        renewTime: '2026-10-22T08:00:00.000000Z',
        leaseDurationSeconds: 3600,
      },
    });
    return fake;
  };
  const successorDeployments = Object.fromEntries([
    ['environment', successorImages.environment],
    ['orchestrator', successorImages.orchestrator],
    ['events-and-sessions', successorImages['events-and-sessions']],
  ].map(([name, image]) => [name, {
    apiVersion: 'apps/v1',
    kind: 'Deployment',
    metadata: { name },
    spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
  }]));
  const runSuccessor = (fake, execOverride) => runDbMaintenance({
    ...parseDbMaintenanceArgs([
      '--execute',
      '--environment-digest', digest('e'),
      '--orchestrator-digest', digest('f'),
      '--events-digest', digest('c'),
      '--deploy-apps',
      '--receipt-dir', fake.receiptDir,
    ]),
    ownerUpgrade: {
      candidateSha: successorSha,
      candidateTree: successorTree,
      resumeOwnerUpgradeFrom: originalSha,
      originalSha,
      originalTree,
      originalImages: originalFinalImages,
      originalFinalSpecSha256,
      finalImages: successorFinalImages,
      finalSpecSha256: successorFinalSpecSha256,
      deployments: successorDeployments,
    },
  }, {
    ...fake.deps,
    candidateRoot: fake.receiptDir,
    readPlan: () => plan,
    readImage: async image => ({
      digest: image.slice(image.indexOf('@') + 1),
      sourceSha: [digest('e'), digest('f'), digest('c')].some(d => image.includes(d)) ? successorSha : originalSha,
    }),
    exec: (c, a, s = {}) => {
      if (c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD' && s.cwd === fake.receiptDir) return ok(successorSha);
      if (c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')) return ok(successorTree);
      return execOverride ? execOverride(c, a, s) : fake.deps.exec(c, a, s);
    },
  });

  // 1. Matching rollForward record (with 0 env replicas) succeeds and clears rollForward.* with CAS.
  const okWorld = baseWorld();
  try {
    const receipt = await runSuccessor(okWorld);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.rollForward?.pendingFromRun, originalRunId);
    const savedState = okWorld.cluster.get(`configmap/${STATE_NAME}`).data;
    for (const key of Object.keys(matchingRollForward)) {
      assert.equal(Object.hasOwn(savedState, key), false, `${key} should be cleared`);
    }
    assert.equal(savedState['ownerUpgrade.phase'], 'owners-ready');
    assert.equal(savedState['ownerUpgrade.successorOperationId'], successorOpId);
    const jsonClearPatch = okWorld.calls.find(
      call => call.command === 'kubectl' && call.args[4] === 'patch' && call.args[5] === 'configmap' &&
        call.args.includes('--type=json') && call.args.some(arg => arg.includes('"op":"remove"')),
    );
    assert.ok(jsonClearPatch, 'expected resourceVersion CAS JSON patch to remove rollForward keys');
  } finally {
    okWorld.done();
  }

  // 2. Partial, marker-only, empty, or mismatched rollForward records fail before any mutation.
  for (const [label, badEntries, pattern] of [
    ['marker-only since', { 'rollForward.since': '2026-10-22T07:55:00.000Z' }, /Roll-forward runId/],
    ['empty runId', { ...matchingRollForward, 'rollForward.runId': '' }, /Roll-forward runId/],
    ['mismatched runId', { ...matchingRollForward, 'rollForward.runId': '999999999999' }, /Roll-forward runId/],
    ['invalid date', { ...matchingRollForward, 'rollForward.since': '2026-02-30T00:00:00.000Z' }, /valid ISO timestamp/],
    ['mismatched image', { ...matchingRollForward, 'rollForward.environment': successorImages.environment }, /Roll-forward environment/],
    ['mismatched env replicas', { ...matchingRollForward, 'rollForward.environmentPriorReplicas': '2' }, /Roll-forward environmentPriorReplicas/],
  ]) {
    const badWorld = baseWorld({ rollForwardEntries: badEntries });
    try {
      await assert.rejects(runSuccessor(badWorld), pattern, `expected rejection for ${label}`);
      assert.equal(badWorld.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'migrations-settled');
    } finally {
      badWorld.done();
    }
  }

  // 3. A changed original replica count stops recovery before workload writes.
  const lockRaceWorld = baseWorld();
  let stateReadCount = 0;
  try {
    await assert.rejects(runSuccessor(lockRaceWorld, (c, a, s) => {
      if (c === 'kubectl' && a[4] === 'get' && a[5] === 'configmap' && a[6] === STATE_NAME && a.includes('-o')) {
        stateReadCount += 1;
        if (stateReadCount === 2) {
          const cm = lockRaceWorld.cluster.get(`configmap/${STATE_NAME}`);
          cm.data['ownerUpgrade.deployment.environment.replicas'] = '2';
        }
      }
      return lockRaceWorld.deps.exec(c, a, s);
    }), /Cluster state \(ownerUpgrade\.deployment\.environment\.replicas\) changed before acquiring the maintenance lock/);
  } finally {
    lockRaceWorld.done();
  }

  // 4. Race during readiness leaves rollForward.* intact.
  const readinessRaceWorld = baseWorld();
  let readinessStateReadCount = 0;
  try {
    await assert.rejects(runSuccessor(readinessRaceWorld, (c, a, s) => {
      if (c === 'kubectl' && a[4] === 'get' && a[5] === 'configmap' && a[6] === STATE_NAME && a.includes('-o')) {
        readinessStateReadCount += 1;
        if (readinessStateReadCount === 3) {
          const cm = readinessRaceWorld.cluster.get(`configmap/${STATE_NAME}`);
          cm.data['ownerUpgrade.runId'] = '999999999999';
        }
      }
      return readinessRaceWorld.deps.exec(c, a, s);
    }), /changed during core owner readiness/);
    assert.ok(readinessRaceWorld.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.runId']);
  } finally {
    readinessRaceWorld.done();
  }

  // 5. Failed readiness leaves rollForward.* intact.
  const failReadyWorld = baseWorld({
    envReplicas: 2,
    rollForwardEntries: { ...matchingRollForward, 'rollForward.environmentPriorReplicas': '2' },
    rolloutFails: true,
  });
  try {
    await assert.rejects(runSuccessor(failReadyWorld), /exceeded its progress deadline|did not become ready|Deployment environment/i);
    assert.equal(failReadyWorld.cluster.get(`configmap/${STATE_NAME}`).data['rollForward.runId'], originalRunId);
    assert.equal(failReadyWorld.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'migrations-settled');
  } finally {
    failReadyWorld.done();
  }
});

test('core owner upgrade dry run allows clean unmerged operator commit only with explicit opt-in, preserving fetch, receipt, and strict guards', async () => {
  const unmergedHead = 'e'.repeat(40);
  const runWith = ({
    optIn,
    execute = false,
    withOwnerUpgrade = true,
    releaseLock,
    mergeBaseResult = ok(''),
    mergeBaseThrows = false,
    fetchResult = ok(''),
    dirtyDiff = false,
  }) => {
    const fake = world({
      appImages: ownerImages,
      state: {
        kind: 'ConfigMap',
        metadata: { name: STATE_NAME },
        data: { handoverPrincipalObjectId: PRINCIPAL_ID },
      },
    });
    const operatorDir = join(fake.receiptDir, 'operator');
    const candidateDir = join(fake.receiptDir, 'candidate');
    const baseExec = fake.deps.exec;
    const exec = (command, args, settings = {}) => {
      if (command === 'git') {
        if (args[0] === 'diff' && dirtyDiff) return fail('', 1);
        if (args[0] === 'rev-parse' && args[1] === 'HEAD' && settings.cwd === operatorDir) {
          return ok(`${unmergedHead}\n`);
        }
        if (args[0] === 'fetch' && args[2] === 'origin' && args[3] === 'v1') {
          fake.calls.push({ command, args, settings });
          return fetchResult;
        }
        if (args[0] === 'merge-base' && args[1] === '--is-ancestor' && args[2] === unmergedHead) {
          if (mergeBaseThrows) throw new Error('Failed to start git: ENOENT');
          return mergeBaseResult;
        }
      }
      return baseExec(command, args, settings);
    };
    const options = withOwnerUpgrade
      ? ownerArgs({ receiptDir: fake.receiptDir, execute, ...(releaseLock ? { releaseLock } : {}) })
      : {
          ...parseDbMaintenanceArgs([
            ...baseArgs,
            ...(execute ? ['--execute'] : []),
            ...(releaseLock ? ['--release-lock', releaseLock] : []),
          ]),
          execute,
          receiptDir: fake.receiptDir,
        };
    const deps = {
      ...fake.deps,
      repoRoot: operatorDir,
      candidateRoot: candidateDir,
      readPlan: () => plan,
      exec,
      ...(optIn !== undefined ? { allowUnmergedOperatorCommit: optIn } : {}),
    };
    return { fake, run: () => runDbMaintenance(options, deps) };
  };

  // Explicit opt-in + ownerUpgrade + execute:false + no releaseLock allows clean exit-1 non-ancestor.
  const allowed = runWith({ optIn: true, mergeBaseResult: fail('', 1) });
  try {
    const receipt = await allowed.run();
    assert.equal(receipt.result, 'dry-run-passed');
    assert.equal(receipt.mode, 'dry-run');
    assert.equal(receipt.sourceSha, unmergedHead);
    assert.equal(receipt.steps.find(step => step.name === 'source-verified')?.sourceSha, unmergedHead);
    assert.ok(allowed.fake.calls.some(c => c.command === 'git' && c.args[0] === 'fetch' && c.args[3] === 'v1'));
  } finally {
    allowed.fake.done();
  }

  // Absent opt-in, execute:true, standalone (no ownerUpgrade), and releaseLock remain strict.
  for (const [label, cfg] of [
    ['absent opt-in', { optIn: undefined, mergeBaseResult: fail('', 1) }],
    ['false opt-in', { optIn: false, mergeBaseResult: fail('', 1) }],
    ['live execute', { optIn: true, execute: true, mergeBaseResult: fail('', 1) }],
    ['standalone dry-run', { optIn: true, execute: false, withOwnerUpgrade: false, mergeBaseResult: fail('', 1) }],
    ['release-lock', { optIn: true, execute: false, releaseLock: 'abcdef123456', mergeBaseResult: fail('', 1) }],
  ]) {
    const blocked = runWith(cfg);
    try {
      await assert.rejects(blocked.run(), new RegExp(`HEAD ${unmergedHead} is not on origin/v1`), label);
    } finally {
      blocked.fake.done();
    }
  }

  // Git errors, status-1 with stderr, launch failures, fetch failures, and dirty trees still fail.
  for (const [label, cfg, pattern] of [
    ['git exit 128', { optIn: true, mergeBaseResult: fail('fatal: Not a valid object name', 128) }, /Not a valid object name/],
    ['git exit 1 with stderr', { optIn: true, mergeBaseResult: fail('fatal: bad object', 1) }, /fatal: bad object/],
    ['launch failure', { optIn: true, mergeBaseThrows: true }, /Failed to start git: ENOENT/],
    ['fetch failure', { optIn: true, fetchResult: fail('fatal: remote unavailable', 128) }, /Could not fetch origin\/v1/],
    ['dirty working tree', { optIn: true, dirtyDiff: true, mergeBaseResult: fail('', 1) }, /uncommitted changes/],
  ]) {
    const errored = runWith(cfg);
    try {
      await assert.rejects(errored.run(), pattern, label);
    } finally {
      errored.fake.done();
    }
  }
});

test('stopped-Broker requireBoundSuccessor requires exact bound successor, owners-ready, and Broker fence on normal read and under Lease', async () => {
  const originalSha = '3'.repeat(40);
  const originalTree = '4'.repeat(40);
  const successorSha = '5'.repeat(40);
  const successorTree = '6'.repeat(40);
  const originalImages = { ...ownerImages };
  const successorEnvDigest = `sha256:${'e'.repeat(63)}1`;
  const successorOrchDigest = `sha256:${'f'.repeat(63)}2`;
  const successorEventsDigest = `sha256:${'b'.repeat(63)}3`;
  const ownerRepoForKey = {
    'agentweaver.environment': originalImages.environment.split('@')[1],
    'agentweaver.orchestrator': originalImages.orchestrator.split('@')[1],
    'agentweaver.eventsandsessions': originalImages['events-and-sessions'].split('@')[1],
  };
  const successorOwnerDigests = {
    'agentweaver.environment': successorEnvDigest,
    'agentweaver.orchestrator': successorOrchDigest,
    'agentweaver.eventsandsessions': successorEventsDigest,
  };
  const originalFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) =>
    [repo, ownerRepoForKey[repo] ?? digest((i + 1).toString(16))]));
  const successorFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(repo =>
    [repo, successorOwnerDigests[repo] ?? originalFinalImages[repo]]));
  const originalFinalSpecSha256 = '1'.repeat(64);
  const successorFinalSpecSha256 = '2'.repeat(64);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha,
    candidateTree: originalTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: originalImages,
  });
  const successorImages = {
    environment: imageReference('Agentweaver.Environment', successorEnvDigest),
    orchestrator: imageReference('Agentweaver.Orchestrator', successorOrchDigest),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', successorEventsDigest),
  };
  const successorOpId = coreOwnerOperationId({
    candidateSha: successorSha,
    candidateTree: successorTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: successorImages,
  });
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const markerLine = (service, schema, versions) =>
    `${GRANTS_MARKER} service=${service} schema=${schema} role=agentweaver-id-${service} versions=${versions.join(',')} planSha256=${REVIEWED_PLAN_SHA256}`;
  const baseStateData = {
    handoverPrincipalObjectId: PRINCIPAL_ID,
    'environment.schema': String(Math.max(...plan.environmentVersions)),
    'orchestrator.schema': String(Math.max(...plan.coreVersions)),
    'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
    'ownerUpgrade.operationId': originalOpId,
    'ownerUpgrade.candidateSha': originalSha,
    'ownerUpgrade.candidateTree': originalTree,
    'ownerUpgrade.target': targetId,
    'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
    'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
    'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
    'ownerUpgrade.phase': 'owners-ready',
    'ownerUpgrade.image.environment': originalImages.environment,
    'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
    'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
    'ownerUpgrade.completed.environment': 'true',
    'ownerUpgrade.completed.orchestrator': 'true',
    'ownerUpgrade.completed.events-and-sessions': 'true',
    'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
    'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
    'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
    'ownerUpgrade.deployment.environment.uid': 'environment-uid',
    'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
    'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
    'ownerUpgrade.deployment.environment.replicas': '2',
    'ownerUpgrade.deployment.orchestrator.replicas': '3',
    'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
    'ownerUpgrade.successorOperationId': successorOpId,
    'ownerUpgrade.successorSha': successorSha,
    'ownerUpgrade.successorTree': successorTree,
    'ownerUpgrade.successorImages': JSON.stringify(successorImages),
    'ownerUpgrade.successorFinalImages': JSON.stringify(successorFinalImages),
    'ownerUpgrade.successorFinalSpecSha256': successorFinalSpecSha256,
    'identityBroker.disableFenceRequired': 'true',
  };
  const makeFixture = (mutateState, { mutateUnderLease } = {}) => {
    const stateData = { ...baseStateData };
    mutateState?.(stateData);
    const fake = world({
      appImages: { ...successorImages },
      appReplicas: { environment: 2, orchestrator: 3, 'events-and-sessions': 1 },
      schemaRanges: {
        [successorEnvDigest]: range(22, 22),
        [successorOrchDigest]: coreRange(),
        [successorEventsDigest]: range(13, 13),
      },
      state: {
        kind: 'ConfigMap',
        metadata: { name: STATE_NAME, resourceVersion: '10' },
        data: stateData,
      },
      logs: {
        environment: `${markerLine('environment', 'environment', plan.environmentVersions)}\n`,
        orchestrator: `${markerLine('orchestrator', 'orchestrator', plan.coreVersions)}\n`,
        'events-and-sessions': `${markerLine('events-and-sessions', 'events_sessions', plan.eventsVersions)}\n`,
      },
    });
    for (const [key, jobPrefix] of [
      ['environment', 'environment-migration'],
      ['orchestrator', 'orchestrator-migration'],
      ['events-and-sessions', 'events-and-sessions-migration'],
    ]) {
      const jobName = `${jobPrefix}-${originalOpId}`;
      fake.cluster.set(`job/${jobName}`, {
        apiVersion: 'batch/v1',
        kind: 'Job',
        metadata: { name: jobName, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
        spec: { template: { spec: { containers: [{ name: 'migrator', image: originalImages[key] }] } } },
      });
    }
    fake.cluster.set(`lease/${LOCK_NAME}`, {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, resourceVersion: '5' },
      spec: {
        holderIdentity: `${originalOpId}-prevrun`,
        acquireTime: '2026-10-22T08:00:00.000000Z',
        renewTime: '2026-10-22T08:00:00.000000Z',
        leaseDurationSeconds: 3600,
      },
    });
    const successorDeployments = Object.fromEntries(
      Object.entries(successorImages).map(([name, image]) => [
        name,
        {
          apiVersion: 'apps/v1',
          kind: 'Deployment',
          metadata: { name },
          spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
        },
      ]),
    );
    let leaseTakenOver = false;
    const baseExec = fake.deps.exec;
    const exec = (cmd, args, opts) => {
      if (cmd === 'git' && opts?.cwd === fake.receiptDir && args[0] === 'rev-parse' && args[1] === 'HEAD') {
        return { status: 0, stdout: `${successorSha}\n`, stderr: '' };
      }
      if (cmd === 'git' && opts?.cwd === fake.receiptDir && args[0] === 'rev-parse' && args[1]?.endsWith('^{tree}')) {
        return { status: 0, stdout: `${successorTree}\n`, stderr: '' };
      }
      if (mutateUnderLease && cmd === 'kubectl' && args.includes('patch') && args.includes('lease') && args.includes(LOCK_NAME)) {
        const res = baseExec(cmd, args, opts);
        if (res.status === 0 && !leaseTakenOver) {
          leaseTakenOver = true;
          const cm = fake.cluster.get(`configmap/${STATE_NAME}`);
          mutateUnderLease(cm.data);
          cm.metadata.resourceVersion = '11';
        }
        return res;
      }
      return baseExec(cmd, args, opts);
    };
    const opts = {
      ...ownerArgs({
        receiptDir: fake.receiptDir,
        environmentDigest: successorEnvDigest,
        orchestratorDigest: successorOrchDigest,
        eventsDigest: successorEventsDigest,
        execute: true,
      }),
      ownerUpgrade: {
        candidateSha: successorSha,
        candidateTree: successorTree,
        resumeOwnerUpgradeFrom: originalSha,
        originalSha,
        originalTree,
        originalImages: originalFinalImages,
        originalFinalSpecSha256,
        finalImages: successorFinalImages,
        finalSpecSha256: successorFinalSpecSha256,
        deployments: successorDeployments,
        requireBoundSuccessor: true,
      },
    };
    const deps = {
      ...fake.deps,
      exec,
      repoRoot: fake.receiptDir,
      candidateRoot: fake.receiptDir,
      readPlan: () => plan,
      readImage: async image => {
        const imgDigest = image.slice(image.indexOf('@') + 1);
        return {
          digest: imgDigest,
          sourceSha: Object.values(originalImages).some(ref => ref.endsWith(`@${imgDigest}`))
            ? originalSha
            : successorSha,
        };
      },
      now: () => new Date('2026-10-22T10:00:00Z'),
      log() {},
    };
    return { fake, opts, deps };
  };

  for (const [label, mutate, pattern] of [
    ['missing successor binding', d => { delete d['ownerUpgrade.successorOperationId']; }, /requires an existing bound successor/],
    ['mismatched successor binding', d => { d['ownerUpgrade.successorOperationId'] = `upgrade-${'0'.repeat(20)}`; }, /already bound to successor/],
    ['migrations-settled phase', d => { d['ownerUpgrade.phase'] = 'migrations-settled'; }, /requires ownerUpgrade\.phase=owners-ready/],
    ['missing Broker fence', d => { delete d['identityBroker.disableFenceRequired']; }, /requires identityBroker\.disableFenceRequired=true/],
    ['stale successor binding', d => {
      d['ownerUpgrade.successorBoundAt'] = '2026-10-20T08:00:00.000Z';
      d['ownerUpgrade.completedAt'] = '2026-10-20T09:00:00.000Z';
      d['ownerUpgrade.startedAt'] = '2026-10-21T09:00:00.000Z';
      d['ownerUpgrade.finalSourceSha'] = successorSha;
      d['ownerUpgrade.finalSourceTree'] = successorTree;
    }, /requires an existing bound successor/],
  ]) {
    const preflight = makeFixture(mutate);
    try {
      await assert.rejects(runDbMaintenance(preflight.opts, preflight.deps), pattern, `normal read: ${label}`);
    } finally {
      preflight.fake.done();
    }

    const underLease = makeFixture(undefined, { mutateUnderLease: mutate });
    try {
      await assert.rejects(runDbMaintenance(underLease.opts, underLease.deps), pattern, `under Lease: ${label}`);
      const cm = underLease.fake.cluster.get(`configmap/${STATE_NAME}`);
      assert.equal(cm.data['ownerUpgrade.holder'], undefined, `under Lease ${label} must stop before binding/writes`);
    } finally {
      underLease.fake.done();
    }
  }

  const valid = makeFixture();
  try {
    const receipt = await runDbMaintenance(valid.opts, valid.deps);
    assert.equal(receipt.ownerUpgrade.successorOperationId, successorOpId);
    assert.equal(valid.fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'owners-ready');
  } finally {
    valid.fake.done();
  }
});

test('stale successor binding is replaced atomically with CAS, clears closure keys, and skips owner migration Jobs', async () => {
  const originalSha = 'a'.repeat(40);
  const originalTree = 'b'.repeat(40);
  const oldSuccessorSha = '1'.repeat(40);
  const oldSuccessorTree = '2'.repeat(40);
  const newSuccessorSha = 'c'.repeat(40);
  const newSuccessorTree = 'd'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalImages = {
    environment: imageReference('Agentweaver.Environment', digest('1')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('2')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('3')),
  };
  const oldSuccessorImages = {
    environment: imageReference('Agentweaver.Environment', digest('4')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('5')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('6')),
  };
  const newSuccessorImages = {
    environment: imageReference('Agentweaver.Environment', digest('7')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('8')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('9')),
  };
  const originalFinalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('a')])),
    'agentweaver.environment': digest('1'),
    'agentweaver.orchestrator': digest('2'),
    'agentweaver.eventsandsessions': digest('3'),
  };
  const oldSuccessorFinalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('b')])),
    'agentweaver.environment': digest('4'),
    'agentweaver.orchestrator': digest('5'),
    'agentweaver.eventsandsessions': digest('6'),
  };
  const newSuccessorFinalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('7'),
    'agentweaver.orchestrator': digest('8'),
    'agentweaver.eventsandsessions': digest('9'),
  };
  const originalFinalSpecSha256 = 'e'.repeat(64);
  const oldSuccessorFinalSpecSha256 = 'd'.repeat(64);
  const newSuccessorFinalSpecSha256 = 'f'.repeat(64);
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha, candidateTree: originalTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: originalImages,
  });
  const oldSuccessorOpId = coreOwnerOperationId({
    candidateSha: oldSuccessorSha, candidateTree: oldSuccessorTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: oldSuccessorImages,
  });
  const newSuccessorOpId = coreOwnerOperationId({
    candidateSha: newSuccessorSha, candidateTree: newSuccessorTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: newSuccessorImages,
  });
  const baseStaleState = {
    handoverPrincipalObjectId: PRINCIPAL_ID,
    'environment.schema': String(Math.max(...plan.environmentVersions)),
    'orchestrator.schema': String(Math.max(...plan.coreVersions)),
    'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
    'ownerUpgrade.operationId': originalOpId,
    'ownerUpgrade.candidateSha': originalSha,
    'ownerUpgrade.candidateTree': originalTree,
    'ownerUpgrade.target': targetId,
    'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
    'ownerUpgrade.finalSpecSha256': originalFinalSpecSha256,
    'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
    'ownerUpgrade.startedAt': '2026-10-21T09:00:00.000Z',
    'ownerUpgrade.phase': 'migrations-settled',
    'ownerUpgrade.holder': `${originalOpId}-prevrun`,
    'ownerUpgrade.image.environment': originalImages.environment,
    'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
    'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
    'ownerUpgrade.completed.environment': 'true',
    'ownerUpgrade.completed.orchestrator': 'true',
    'ownerUpgrade.completed.events-and-sessions': 'true',
    'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
    'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
    'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
    'ownerUpgrade.deployment.environment.uid': 'environment-uid',
    'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
    'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
    'ownerUpgrade.deployment.environment.replicas': '1',
    'ownerUpgrade.deployment.orchestrator.replicas': '1',
    'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
    'ownerUpgrade.successorOperationId': oldSuccessorOpId,
    'ownerUpgrade.successorSha': oldSuccessorSha,
    'ownerUpgrade.successorTree': oldSuccessorTree,
    'ownerUpgrade.successorImages': JSON.stringify(oldSuccessorImages),
    'ownerUpgrade.successorFinalImages': JSON.stringify(oldSuccessorFinalImages),
    'ownerUpgrade.successorFinalSpecSha256': oldSuccessorFinalSpecSha256,
    'ownerUpgrade.successorBoundAt': '2026-10-20T08:00:00.000Z',
    'ownerUpgrade.completedAt': '2026-10-20T09:00:00.000Z',
    'ownerUpgrade.finalSourceSha': oldSuccessorSha,
    'ownerUpgrade.finalSourceTree': oldSuccessorTree,
  };
  const makeFixture = (mutateState, { execute = true, execOverride } = {}) => {
    const stateData = { ...baseStaleState };
    mutateState?.(stateData);
    const fake = world({
      appImages: { ...originalImages },
      appReplicas: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 },
      schemaRanges: {
        [digest('7')]: range(22, 22),
        [digest('8')]: coreRange(),
        [digest('9')]: range(13, 13),
      },
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '42' }, data: stateData },
      logs: {
        environment: goodLogs.environment,
        orchestrator: goodLogs.orchestrator,
        'events-and-sessions': goodLogs['events-and-sessions'],
      },
    });
    for (const [key, jobPrefix] of [
      ['environment', 'environment-migration'],
      ['orchestrator', 'orchestrator-migration'],
      ['events-and-sessions', 'events-and-sessions-migration'],
    ]) {
      fake.cluster.set(`job/${jobPrefix}-${originalOpId}`, {
        apiVersion: 'batch/v1',
        kind: 'Job',
        metadata: { name: `${jobPrefix}-${originalOpId}`, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
        spec: { template: { spec: { containers: [{ name: jobPrefix, image: originalImages[key] }] } } },
        status: { succeeded: 1, conditions: [{ type: 'Complete', status: 'True' }] },
      });
      fake.cluster.set(`pod/${jobPrefix}-${originalOpId}-pod`, {
        apiVersion: 'v1',
        kind: 'Pod',
        metadata: { name: `${jobPrefix}-${originalOpId}-pod`, labels: { 'job-name': `${jobPrefix}-${originalOpId}` } },
        status: { phase: 'Succeeded' },
      });
    }
    fake.cluster.set(`lease/${LOCK_NAME}`, {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, resourceVersion: '5' },
      spec: {
        holderIdentity: `${originalOpId}-prevrun`,
        acquireTime: '2026-10-21T09:00:00.000000Z',
        renewTime: '2026-10-21T09:00:00.000000Z',
        leaseDurationSeconds: 3600,
      },
    });
    const deployments = Object.fromEntries(Object.entries(newSuccessorImages).map(([name, image]) => [name, {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name },
      spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
    }]));
    const opts = {
      ...parseDbMaintenanceArgs([
        ...(execute ? ['--execute'] : []),
        '--environment-digest', digest('7'),
        '--orchestrator-digest', digest('8'),
        '--events-digest', digest('9'),
        '--deploy-apps',
        '--receipt-dir', fake.receiptDir,
      ]),
      ownerUpgrade: {
        candidateSha: newSuccessorSha,
        candidateTree: newSuccessorTree,
        resumeOwnerUpgradeFrom: originalSha,
        originalSha,
        originalTree,
        originalImages: originalFinalImages,
        originalFinalSpecSha256,
        finalImages: newSuccessorFinalImages,
        finalSpecSha256: newSuccessorFinalSpecSha256,
        deployments,
      },
    };
    const deps = {
      ...fake.deps,
      candidateRoot: fake.receiptDir,
      readPlan: () => plan,
      readImage: async image => ({
        digest: image.slice(image.indexOf('@') + 1),
        sourceSha: Object.values(originalImages).some(ref => ref === image) ? originalSha : newSuccessorSha,
      }),
      now: () => new Date('2026-10-22T10:00:00.000Z'),
      exec: (c, a, s = {}) => {
        if (c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD' && s.cwd === fake.receiptDir) return ok(newSuccessorSha);
        if (c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')) return ok(newSuccessorTree);
        return execOverride ? execOverride(c, a, s) : fake.deps.exec(c, a, s);
      },
      log() {},
    };
    return { fake, opts, deps };
  };

  // 1. Valid stale closure: dry-run passes and execute atomically replaces all 7 successor keys, removes closure keys, and skips migration Jobs.
  const dry = makeFixture(undefined, { execute: false });
  try {
    const dryReceipt = await runDbMaintenance(dry.opts, dry.deps);
    assert.equal(dryReceipt.result, 'dry-run-passed');
    assert.equal(dryReceipt.ownerUpgrade.successorOperationId, newSuccessorOpId);
  } finally {
    dry.fake.done();
  }

  const execOk = makeFixture();
  try {
    const receipt = await runDbMaintenance(execOk.opts, execOk.deps);
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.ownerUpgrade.successorOperationId, newSuccessorOpId);
    const saved = execOk.fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(saved['ownerUpgrade.successorOperationId'], newSuccessorOpId);
    assert.equal(saved['ownerUpgrade.successorSha'], newSuccessorSha);
    assert.equal(saved['ownerUpgrade.successorTree'], newSuccessorTree);
    assert.equal(saved['ownerUpgrade.successorImages'], JSON.stringify(newSuccessorImages));
    assert.equal(saved['ownerUpgrade.successorFinalImages'], JSON.stringify(newSuccessorFinalImages));
    assert.equal(saved['ownerUpgrade.successorFinalSpecSha256'], newSuccessorFinalSpecSha256);
    assert.equal(saved['ownerUpgrade.successorBoundAt'], '2026-10-22T10:00:00.000Z');
    assert.equal(Object.hasOwn(saved, 'ownerUpgrade.finalSourceSha'), false);
    assert.equal(Object.hasOwn(saved, 'ownerUpgrade.finalSourceTree'), false);
    assert.equal(saved['ownerUpgrade.phase'], 'owners-ready');
    assert.equal(execOk.fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'create' && c.args[5] === '-f'), false,
      'must not submit new owner migration Jobs');
    const bindPatchCall = execOk.fake.calls.find(
      c => c.command === 'kubectl' && c.args[4] === 'patch' && c.args[5] === 'configmap' && c.args.includes('--type=json'),
    );
    assert.ok(bindPatchCall, 'expected atomic JSON patch');
    const patchOps = JSON.parse(bindPatchCall.args[bindPatchCall.args.indexOf('-p') + 1]);
    assert.deepEqual(patchOps[0], { op: 'test', path: '/metadata/resourceVersion', value: '42' });
    assert.ok(patchOps.some(op => op.op === 'remove' && op.path === '/data/ownerUpgrade.finalSourceSha'));
    assert.ok(patchOps.some(op => op.op === 'remove' && op.path === '/data/ownerUpgrade.finalSourceTree'));
    assert.ok(patchOps.some(op => op.op === 'remove' && op.path === '/data/ownerUpgrade.completedAt'));
  } finally {
    execOk.fake.done();
  }

  // 2. Incomplete, malformed, closure-mismatched, and out-of-order proofs do not authorize replacement.
  for (const [label, mutate, pattern] of [
    ['missing successorBoundAt', d => { delete d['ownerUpgrade.successorBoundAt']; }, /already bound to successor/],
    ['missing successorImages', d => { delete d['ownerUpgrade.successorImages']; }, /already bound to successor/],
    ['empty successorImages', d => { d['ownerUpgrade.successorImages'] = '{}'; }, /already bound to successor/],
    ['empty successorFinalImages', d => { d['ownerUpgrade.successorFinalImages'] = '{}'; }, /already bound to successor/],
    ['successorImages digest mismatch', d => {
      d['ownerUpgrade.successorImages'] = JSON.stringify({
        ...oldSuccessorImages,
        environment: imageReference('Agentweaver.Environment', digest('f')),
      });
    }, /already bound to successor/],
    ['missing finalSourceSha', d => { delete d['ownerUpgrade.finalSourceSha']; }, /already bound to successor/],
    ['closure sha mismatch', d => { d['ownerUpgrade.finalSourceSha'] = '9'.repeat(40); }, /already bound to successor/],
    ['closure tree mismatch', d => { d['ownerUpgrade.finalSourceTree'] = '9'.repeat(40); }, /already bound to successor/],
    ['malformed completedAt', d => { d['ownerUpgrade.completedAt'] = 'not-a-date'; }, /already bound to successor/],
    ['completedAt before successorBoundAt', d => { d['ownerUpgrade.completedAt'] = '2026-10-20T07:00:00.000Z'; }, /already bound to successor/],
    ['completedAt equal to startedAt', d => { d['ownerUpgrade.completedAt'] = d['ownerUpgrade.startedAt']; }, /already bound to successor/],
    ['completedAt after startedAt', d => { d['ownerUpgrade.completedAt'] = '2026-10-21T10:00:00.000Z'; }, /already bound to successor/],
    ['partial successor without id', d => { delete d['ownerUpgrade.successorOperationId']; }, /Incomplete or malformed successor binding/],
  ]) {
    const bad = makeFixture(mutate);
    try {
      await assert.rejects(runDbMaintenance(bad.opts, bad.deps), pattern, label);
    } finally {
      bad.fake.done();
    }
  }

  // 3. Race before locked read and ConfigMap resourceVersion patch conflict stop before workload changes.
  let preflightReads = 0;
  const raceBeforeLock = makeFixture(undefined, {
    execOverride: (c, a, s) => {
      if (c === 'kubectl' && a[4] === 'get' && a[5] === 'configmap' && a[6] === STATE_NAME) {
        preflightReads += 1;
        if (preflightReads === 2) {
          const cm = structuredClone(raceBeforeLock.fake.cluster.get(`configmap/${STATE_NAME}`));
          cm.data['ownerUpgrade.completedAt'] = '2026-10-20T09:30:00.000Z';
          return ok(JSON.stringify(cm));
        }
      }
      return raceBeforeLock.fake.deps.exec(c, a, s);
    },
  });
  try {
    await assert.rejects(runDbMaintenance(raceBeforeLock.opts, raceBeforeLock.deps),
      /Cluster state \(ownerUpgrade\.completedAt\) changed before acquiring the maintenance lock/);
    assert.equal(raceBeforeLock.fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'scale'), false);
  } finally {
    raceBeforeLock.fake.done();
  }

  const patchConflict = makeFixture(undefined, {
    execOverride: (c, a, s) => {
      if (c === 'kubectl' && a[4] === 'patch' && a[5] === 'configmap' && a.includes('--type=json')) {
        return fail('Error from server: the object has been modified (resourceVersion 42)');
      }
      return patchConflict.fake.deps.exec(c, a, s);
    },
  });
  try {
    await assert.rejects(runDbMaintenance(patchConflict.opts, patchConflict.deps),
      /Could not persist the successor core owner upgrade binding/);
    assert.equal(patchConflict.fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'scale'), false);
  } finally {
    patchConflict.fake.done();
  }

  // 4. Wrapper preflight snapshot A followed by both maintenance reads B (both valid stale) stops before binding patch or workload mutation.
  const wrapperDrift = makeFixture(d => { d['ownerUpgrade.completedAt'] = '2026-10-20T09:30:00.000Z'; });
  wrapperDrift.opts.ownerUpgrade.preflightSuccessorEvidence = {
    ...Object.fromEntries(
      Object.entries(baseStaleState).filter(([k]) =>
        k.startsWith('ownerUpgrade.successor') || k === 'ownerUpgrade.completedAt' ||
        k === 'ownerUpgrade.finalSourceSha' || k === 'ownerUpgrade.finalSourceTree' ||
        k === 'ownerUpgrade.startedAt' || k === 'ownerUpgrade.phase'),
    ),
  };
  try {
    await assert.rejects(runDbMaintenance(wrapperDrift.opts, wrapperDrift.deps),
      /Cluster state \(ownerUpgrade\.completedAt\) changed after deploy-kustomize preflight/);
    assert.equal(wrapperDrift.fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'patch' && c.args[5] === 'configmap'), false);
    assert.equal(wrapperDrift.fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'scale'), false);
  } finally {
    wrapperDrift.fake.done();
  }
});

test('genuinely new owner upgrade clears prior successor and closure keys while same-operation replay preserves them', async () => {
  const prevSha = '1'.repeat(40);
  const prevTree = '2'.repeat(40);
  const newSha = 'a'.repeat(40);
  const newTree = 'b'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const prevImages = {
    environment: imageReference('Agentweaver.Environment', digest('1')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('2')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('3')),
  };
  const newImages = {
    environment: imageReference('Agentweaver.Environment', digest('4')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('5')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('6')),
  };
  const prevOpId = coreOwnerOperationId({
    candidateSha: prevSha, candidateTree: prevTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: prevImages,
  });
  const newOpId = coreOwnerOperationId({
    candidateSha: newSha, candidateTree: newTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: newImages,
  });
  const runNewUpgrade = async (opId, sha, tree, images, digests) => {
    const fake = world({
      appImages: { ...prevImages },
      appReplicas: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 },
      schemaRanges: {
        [digests[0]]: range(22, 22),
        [digests[1]]: coreRange(),
        [digests[2]]: range(13, 13),
      },
      state: {
        kind: 'ConfigMap',
        metadata: { name: STATE_NAME, resourceVersion: '10' },
        data: {
          handoverPrincipalObjectId: PRINCIPAL_ID,
          'environment.schema': String(Math.max(...plan.environmentVersions)),
          'orchestrator.schema': String(Math.max(...plan.coreVersions)),
          'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
          'ownerUpgrade.operationId': prevOpId,
          'ownerUpgrade.candidateSha': prevSha,
          'ownerUpgrade.candidateTree': prevTree,
          'ownerUpgrade.target': targetId,
          'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
          'ownerUpgrade.finalSpecSha256': 'c'.repeat(64),
          'ownerUpgrade.finalImages': JSON.stringify(Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('a')]))),
          'ownerUpgrade.startedAt': '2026-10-20T08:00:00.000Z',
          'ownerUpgrade.phase': 'closed',
          'ownerUpgrade.completedAt': '2026-10-20T09:00:00.000Z',
          'ownerUpgrade.finalSourceSha': prevSha,
          'ownerUpgrade.finalSourceTree': prevTree,
          'ownerUpgrade.completed.environment': 'true',
          'ownerUpgrade.completed.orchestrator': 'true',
          'ownerUpgrade.completed.events-and-sessions': 'true',
          'ownerUpgrade.job.environment': `environment-migration-${prevOpId}`,
          'ownerUpgrade.job.orchestrator': `orchestrator-migration-${prevOpId}`,
          'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${prevOpId}`,
          'ownerUpgrade.deployment.environment.uid': 'environment-uid',
          'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
          'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
          'ownerUpgrade.deployment.environment.replicas': '1',
          'ownerUpgrade.deployment.orchestrator.replicas': '1',
          'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
          'ownerUpgrade.successorOperationId': `upgrade-${'f'.repeat(20)}`,
          'ownerUpgrade.successorSha': prevSha,
          'ownerUpgrade.successorTree': prevTree,
          'ownerUpgrade.successorImages': JSON.stringify(prevImages),
          'ownerUpgrade.successorFinalImages': JSON.stringify(Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('a')]))),
          'ownerUpgrade.successorFinalSpecSha256': 'c'.repeat(64),
          'ownerUpgrade.successorBoundAt': '2026-10-20T08:30:00.000Z',
        },
      },
      logs: {
        environment: goodLogs.environment,
        orchestrator: goodLogs.orchestrator,
        'events-and-sessions': goodLogs['events-and-sessions'],
      },
    });
    const deployments = Object.fromEntries(Object.entries(images).map(([name, image]) => [name, {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name },
      spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
    }]));
    try {
      const receipt = await runDbMaintenance({
        ...parseDbMaintenanceArgs([
          '--execute',
          '--environment-digest', digests[0],
          '--orchestrator-digest', digests[1],
          '--events-digest', digests[2],
          '--deploy-apps',
          '--receipt-dir', fake.receiptDir,
        ]),
        ownerUpgrade: {
          candidateSha: sha,
          candidateTree: tree,
          finalImages: Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('b')])),
          finalSpecSha256: 'd'.repeat(64),
          deployments,
        },
      }, {
        ...fake.deps,
        candidateRoot: fake.receiptDir,
        readPlan: () => plan,
        readImage: async image => ({ digest: image.slice(image.indexOf('@') + 1), sourceSha: sha }),
        now: () => new Date('2026-10-22T10:00:00.000Z'),
        exec: (c, a, s = {}) => {
          if (c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD' && s.cwd === fake.receiptDir) return ok(sha);
          if (c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')) return ok(tree);
          return fake.deps.exec(c, a, s);
        },
        log() {},
      });
      return { receipt, state: fake.cluster.get(`configmap/${STATE_NAME}`).data };
    } finally {
      fake.done();
    }
  };

  const fresh = await runNewUpgrade(newOpId, newSha, newTree, newImages, [digest('4'), digest('5'), digest('6')]);
  assert.equal(fresh.receipt.ownerUpgrade.operationId, newOpId);
  assert.equal(Object.hasOwn(fresh.state, 'ownerUpgrade.successorOperationId'), false);
  assert.equal(Object.hasOwn(fresh.state, 'ownerUpgrade.successorSha'), false);
  assert.equal(Object.hasOwn(fresh.state, 'ownerUpgrade.successorBoundAt'), false);
  assert.equal(Object.hasOwn(fresh.state, 'ownerUpgrade.finalSourceSha'), false);
  assert.equal(Object.hasOwn(fresh.state, 'ownerUpgrade.finalSourceTree'), false);

  const replay = await runNewUpgrade(prevOpId, prevSha, prevTree, prevImages, [digest('1'), digest('2'), digest('3')]);
  assert.equal(replay.receipt.ownerUpgrade.resume, true);
  assert.equal(replay.state['ownerUpgrade.successorOperationId'], `upgrade-${'f'.repeat(20)}`);
  assert.equal(replay.state['ownerUpgrade.finalSourceSha'], prevSha);
});

test('replaceFailedSuccessor: live-shaped dry-run, execute with interrupted takeover holder, preserved rollForward/proof, and ordinary exact retry after bind', async () => {
  const originalSha = '3d0853d9'.padEnd(40, '0');
  const originalTree = '1'.repeat(40);
  const failedSha = 'ad611636'.padEnd(40, '0');
  const failedTree = '2'.repeat(40);
  const newSha = '7'.repeat(40);
  const newTree = '8'.repeat(40);
  const operatorSha = '9'.repeat(40);

  const originalRunId = '91e99ce7fd4d';
  const failedRunId = 'f11111111111';
  const earlierTakeoverRunId = 'e00000000000';
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const planSha256 = p1PostgresPlanHash(plan);
  const targetStr = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;

  const origOwnerDigests = {
    'agentweaver.environment': digest('1'),
    'agentweaver.orchestrator': digest('2'),
    'agentweaver.eventsandsessions': digest('3'),
  };
  const origFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((r, i) => [r, origOwnerDigests[r] ?? digest(((i % 9) + 1).toString(16))]));
  const origImages = {
    environment: imageReference('Agentweaver.Environment', origOwnerDigests['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', origOwnerDigests['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', origOwnerDigests['agentweaver.eventsandsessions']),
  };
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha, candidateTree: originalTree, target: targetStr, planSha256, images: origImages,
  });

  const failedOwnerDigests = {
    'agentweaver.environment': digest('a'),
    'agentweaver.orchestrator': digest('b'),
    'agentweaver.eventsandsessions': digest('c'),
  };
  const failedFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, failedOwnerDigests[r] ?? origFinalImages[r]]));
  const failedImages = {
    environment: imageReference('Agentweaver.Environment', failedOwnerDigests['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', failedOwnerDigests['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', failedOwnerDigests['agentweaver.eventsandsessions']),
  };
  const failedOpId = coreOwnerOperationId({
    candidateSha: failedSha, candidateTree: failedTree, target: targetStr, planSha256, images: failedImages,
  });

  const newEnvDigest = `sha256:${'d'.repeat(63)}4`;
  const newOwnerDigests = {
    'agentweaver.environment': newEnvDigest,
    'agentweaver.orchestrator': failedOwnerDigests['agentweaver.orchestrator'],
    'agentweaver.eventsandsessions': failedOwnerDigests['agentweaver.eventsandsessions'],
  };
  const newFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, newOwnerDigests[r] ?? origFinalImages[r]]));
  const newImages = {
    environment: imageReference('Agentweaver.Environment', newOwnerDigests['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', newOwnerDigests['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', newOwnerDigests['agentweaver.eventsandsessions']),
  };
  const newOpId = coreOwnerOperationId({
    candidateSha: newSha, candidateTree: newTree, target: targetStr, planSha256, images: newImages,
  });
  const newFinalSpecSha256 = 'f'.repeat(64);
  const failedFinalSpecSha256 = 'e'.repeat(64);
  const failedHolder = `${originalOpId}-${failedRunId}`;
  const leasePrevHolder = `${originalOpId}-${earlierTakeoverRunId}`;

  const failedReceipt = {
    runId: failedRunId,
    mode: 'execute',
    scope: 'migrations',
    sourceSha: operatorSha,
    planSha256,
    target: { resourceGroup: DB_MAINTENANCE_TARGET.resourceGroup },
    result: 'failed',
    error: 'unrelated diagnostic error text that must not be parsed',
    ownerUpgrade: {
      operationId: originalOpId,
      successorOperationId: failedOpId,
      candidateSha: failedSha,
      candidateTree: failedTree,
      resumeOwnerUpgradeFrom: originalSha,
      originalSha,
      target: targetStr,
      planSha256,
      images: failedImages,
      finalImages: failedFinalImages,
      finalSpecSha256: failedFinalSpecSha256,
      leaseHolder: failedHolder,
    },
    steps: [
      { name: 'owner-upgrade-successor-bound', at: '2026-10-21T08:05:00.000Z', operationId: originalOpId, successorOperationId: failedOpId },
    ],
  };

  const healthyStatus = (replicas = 1) => ({
    observedGeneration: 3,
    updatedReplicas: replicas,
    readyReplicas: replicas,
    availableReplicas: replicas,
    conditions: [{ type: 'Available', status: 'True' }],
  });
  const failedEnvStatus = {
    observedGeneration: 4,
    updatedReplicas: 1,
    readyReplicas: 0,
    availableReplicas: 0,
    conditions: [{ type: 'Progressing', status: 'False', reason: 'ProgressDeadlineExceeded' }],
  };

  const TEST_P1_JOBS = [
    { key: 'environment', jobName: 'environment-migration', component: 'Agentweaver.Environment', schema: 'environment', planVersions: 'environmentVersions' },
    { key: 'orchestrator', jobName: 'orchestrator-migration', component: 'Agentweaver.Orchestrator', schema: 'orchestrator', planVersions: 'coreVersions' },
    { key: 'events-and-sessions', jobName: 'events-and-sessions-migration', component: 'Agentweaver.EventsAndSessions', schema: 'events_sessions', planVersions: 'eventsVersions' },
  ];
  const fake = world({
    appImages: { ...failedImages },
    appReplicas: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 },
    schemaRanges: {
      [newOwnerDigests['agentweaver.environment']]: range(22, 22),
      [newOwnerDigests['agentweaver.orchestrator']]: coreRange(),
      [newOwnerDigests['agentweaver.eventsandsessions']]: range(13, 13),
    },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '42' },
      data: {
        'environment.schema': String(Math.max(...plan.environmentVersions)),
        'orchestrator.schema': String(Math.max(...plan.coreVersions)),
        'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
        'ownerUpgrade.operationId': originalOpId,
        'ownerUpgrade.candidateSha': originalSha,
        'ownerUpgrade.candidateTree': originalTree,
        'ownerUpgrade.target': targetStr,
        'ownerUpgrade.planSha256': planSha256,
        'ownerUpgrade.finalImages': JSON.stringify(origFinalImages),
        'ownerUpgrade.finalSpecSha256': 'a'.repeat(64),
        'ownerUpgrade.startedAt': '2026-10-21T07:00:00.000Z',
        'ownerUpgrade.phase': 'migrations-settled',
        'ownerUpgrade.runId': originalRunId,
        'ownerUpgrade.holder': failedHolder,
        'ownerUpgrade.image.environment': origImages.environment,
        'ownerUpgrade.image.orchestrator': origImages.orchestrator,
        'ownerUpgrade.image.events-and-sessions': origImages['events-and-sessions'],
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.environment.replicas': '1',
        'ownerUpgrade.deployment.orchestrator.replicas': '1',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
        'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
        'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
        'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
        'ownerUpgrade.completed.environment': 'true',
        'ownerUpgrade.completed.orchestrator': 'true',
        'ownerUpgrade.completed.events-and-sessions': 'true',
        'ownerUpgrade.successorOperationId': failedOpId,
        'ownerUpgrade.successorSha': failedSha,
        'ownerUpgrade.successorTree': failedTree,
        'ownerUpgrade.successorImages': JSON.stringify(failedImages),
        'ownerUpgrade.successorFinalImages': JSON.stringify(failedFinalImages),
        'ownerUpgrade.successorFinalSpecSha256': failedFinalSpecSha256,
        'ownerUpgrade.successorBoundAt': '2026-10-21T08:00:00.000Z',
        'rollForward.runId': originalRunId,
        'rollForward.since': '2026-10-21T07:30:00.000Z',
        'rollForward.planSha256': planSha256,
        'rollForward.environment': origImages.environment,
        'rollForward.orchestrator': origImages.orchestrator,
        'rollForward.events-and-sessions': origImages['events-and-sessions'],
      },
    },
    logs: {
      environment: goodLogs.environment,
      orchestrator: goodLogs.orchestrator,
      'events-and-sessions': goodLogs['events-and-sessions'],
    },
  });
  for (const job of TEST_P1_JOBS) {
    fake.cluster.set(`deployment/${job.key}`, {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: {
        name: job.key,
        uid: `${job.key}-uid`,
        generation: job.key === 'environment' ? 4 : 3,
        resourceVersion: job.key === 'environment' ? '41' : job.key === 'orchestrator' ? '31' : '32',
      },
      spec: {
        replicas: 1,
        template: { spec: { containers: [{ name: job.key, image: failedImages[job.key] }] } },
      },
      status: job.key === 'environment' ? failedEnvStatus : healthyStatus(1),
    });
    fake.cluster.set(`job/${job.jobName}-${originalOpId}`, {
      apiVersion: 'batch/v1',
      kind: 'Job',
      metadata: { name: `${job.jobName}-${originalOpId}`, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
      spec: { template: { spec: { containers: [{ name: job.key, image: origImages[job.key] }] } } },
      status: { succeeded: 1, conditions: [{ type: 'Complete', status: 'True' }] },
    });
    fake.cluster.set(`pod/${job.jobName}-${originalOpId}-pod`, {
      apiVersion: 'v1',
      kind: 'Pod',
      metadata: { name: `${job.jobName}-${originalOpId}-pod`, labels: { 'job-name': `${job.jobName}-${originalOpId}` } },
      status: { phase: 'Succeeded' },
    });
  }
  fake.cluster.set('deployment/projects-config', {
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name: 'projects-config', uid: 'pc-uid', generation: 3, resourceVersion: '33' },
    spec: { replicas: 1, template: { spec: { containers: [{ name: 'projects-config', image: 'ghcr.io/sabbour/agentweaver-projects-config:1' }] } } },
    status: healthyStatus(1),
  });
  fake.cluster.set('deployment/identity-broker', {
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name: 'identity-broker', uid: 'ib-uid', generation: 3, resourceVersion: '34' },
    spec: { replicas: 1, template: { spec: { containers: [{ name: 'identity-broker', image: 'ghcr.io/sabbour/agentweaver-identity-broker:1' }] } } },
    status: healthyStatus(1),
  });
  fake.cluster.set(`lease/${LOCK_NAME}`, {
    apiVersion: 'coordination.k8s.io/v1',
    kind: 'Lease',
    metadata: { name: LOCK_NAME, resourceVersion: '10' },
    spec: {
      holderIdentity: leasePrevHolder,
      acquireTime: '2026-10-21T08:00:00.000000Z',
      renewTime: '2026-10-21T08:00:00.000000Z',
      leaseDurationSeconds: 3600,
    },
  });

  const newDeployments = Object.fromEntries(Object.entries(newImages).map(([name, image]) => [name, {
    apiVersion: 'apps/v1',
    kind: 'Deployment',
    metadata: { name },
    spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
  }]));
  const scopeQueries = [];
  const baseDeps = {
    ...fake.deps,
    candidateRoot: fake.receiptDir,
    readPlan: () => plan,
    readImage: async image => ({
      digest: image.slice(image.indexOf('@') + 1),
      sourceSha: Object.values(origImages).includes(image) ? originalSha : newSha,
    }),
    now: () => new Date('2026-10-21T10:00:00.000Z'),
    exec: (c, a, s = {}) => {
      if (c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD') return ok(newSha);
      if (c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')) return ok(newTree);
      if (c === 'kubectl' && a.includes('get') && a.includes('deployment') && a.includes('json')) {
        const depName = a[a.indexOf('deployment') + 1];
        const dep = fake.cluster.get(`deployment/${depName}`);
        if (dep) return ok(JSON.stringify(dep));
      }
      if (c === 'kubectl' && (a.includes('jobs') || a.includes('pods'))) {
        const labelIdx = a.indexOf('-l');
        if (labelIdx !== -1) scopeQueries.push(a[labelIdx + 1]);
      }
      return fake.deps.exec(c, a, s);
    },
    log() {},
  };
  const makeOpts = (execute, withReplace = true) => ({
    ...parseDbMaintenanceArgs([
      ...(execute ? ['--execute'] : []),
      '--environment-digest', newOwnerDigests['agentweaver.environment'],
      '--orchestrator-digest', newOwnerDigests['agentweaver.orchestrator'],
      '--events-digest', newOwnerDigests['agentweaver.eventsandsessions'],
      '--deploy-apps',
      '--receipt-dir', fake.receiptDir,
    ]),
    ownerUpgrade: {
      candidateSha: newSha,
      candidateTree: newTree,
      resumeOwnerUpgradeFrom: originalSha,
      originalSha,
      originalTree,
      originalImages: origFinalImages,
      originalFinalSpecSha256: 'a'.repeat(64),
      finalImages: newFinalImages,
      finalSpecSha256: newFinalSpecSha256,
      deployments: newDeployments,
      ...(withReplace ? { replaceFailedSuccessor: failedReceipt } : {}),
    },
  });

  try {
    // Default mismatch without --replace-failed-successor fails unchanged.
    await assert.rejects(
      () => runDbMaintenance(makeOpts(false, false), baseDeps),
      /already bound to successor/,
    );

    // Dry-run passes and scopes active work across both holders/run IDs and old/new op IDs.
    const dryReceipt = await runDbMaintenance(makeOpts(false, true), baseDeps);
    assert.equal(dryReceipt.result, 'dry-run-passed');
    assert.equal(dryReceipt.ownerUpgrade.successorOperationId, newOpId);
    for (const expectedScope of [
      `agentweaver.io/db-maintenance-run=${originalOpId}`,
      `agentweaver.io/db-maintenance-run=${failedOpId}`,
      `agentweaver.io/db-maintenance-run=${newOpId}`,
      `agentweaver.io/db-maintenance-run=${leasePrevHolder}`,
      `agentweaver.io/db-maintenance-run=${earlierTakeoverRunId}`,
      `agentweaver.io/db-maintenance-run=${failedHolder}`,
      `agentweaver.io/db-maintenance-run=${failedRunId}`,
    ]) {
      assert.ok(scopeQueries.includes(expectedScope), `missing active-work scope ${expectedScope}`);
    }

    // Execute atomically rebinds 7 fields + holder, carries updated resourceVersion from prepareOwnerRuntime,
    // and interrupts on rollout before owners-ready / rollForward cleanup so exact retry proves true path.
    let failRollout = true;
    let replacedEnvRv;
    const interruptedOpts = makeOpts(true, true);
    interruptedOpts.ownerUpgrade.prepareOwnerRuntime = async ({ validatedOwnerDeployments }) => {
      assert.deepEqual(validatedOwnerDeployments.environment, { uid: 'environment-uid', resourceVersion: '41' });
      return { updatedOwnerDeployments: { environment: { uid: 'environment-uid', resourceVersion: '42' } } };
    };
    await assert.rejects(() => runDbMaintenance(interruptedOpts, {
      ...baseDeps,
      newRunId: () => '223344556677',
      exec: (c, a, s = {}) => {
        if (c === 'kubectl' && a.includes('replace') && !a.includes('--dry-run=server') && s.input?.includes('"name":"environment"')) {
          replacedEnvRv = JSON.parse(s.input).metadata.resourceVersion;
        }
        if (c === 'kubectl' && a.includes('rollout') && a.includes('deployment/environment') && failRollout) {
          return { status: 1, stdout: '', stderr: 'timed out waiting for rollout' };
        }
        return baseDeps.exec(c, a, s);
      },
    }), /did not become ready/);
    assert.equal(replacedEnvRv, '42');
    const savedAfterBind = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(savedAfterBind['ownerUpgrade.phase'], 'migrations-settled');
    assert.equal(savedAfterBind['ownerUpgrade.successorOperationId'], newOpId);
    assert.equal(savedAfterBind['ownerUpgrade.successorSha'], newSha);
    assert.equal(savedAfterBind['ownerUpgrade.successorTree'], newTree);
    assert.equal(savedAfterBind['ownerUpgrade.successorImages'], JSON.stringify(newImages));
    assert.equal(savedAfterBind['ownerUpgrade.successorFinalImages'], JSON.stringify(newFinalImages));
    assert.equal(savedAfterBind['ownerUpgrade.successorFinalSpecSha256'], newFinalSpecSha256);
    assert.equal(savedAfterBind['ownerUpgrade.holder'], `${originalOpId}-223344556677`);
    assert.equal(savedAfterBind['ownerUpgrade.job.environment'], `environment-migration-${originalOpId}`);
    assert.equal(savedAfterBind['rollForward.runId'], originalRunId);
    assert.equal(Object.hasOwn(savedAfterBind, 'ownerUpgrade.completedAt'), false);

    // Ordinary exact retry after interrupted bind (without --replace-failed-successor) succeeds and clears rollForward.
    failRollout = false;
    const lease = fake.cluster.get(`lease/${LOCK_NAME}`);
    lease.spec.renewTime = '2026-10-21T08:00:00.000000Z';
    const retryReceipt = await runDbMaintenance(makeOpts(true, false), {
      ...baseDeps,
      newRunId: () => '334455667788',
    });
    assert.equal(retryReceipt.result, 'succeeded');
    assert.equal(retryReceipt.steps.some(s => s.name.endsWith('-migrated')), false);
    const savedAfterRetry = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(savedAfterRetry['ownerUpgrade.phase'], 'owners-ready');
    assert.equal(Object.hasOwn(savedAfterRetry, 'rollForward.runId'), false);
  } finally {
    fake.done();
  }
});

test('replaceFailedSuccessor: failure guards, drift/race, and CAS conflict stop before overwriting workloads', async () => {
  const originalSha = '3d0853d9'.padEnd(40, '0');
  const originalTree = '1'.repeat(40);
  const failedSha = 'ad611636'.padEnd(40, '0');
  const failedTree = '2'.repeat(40);
  const newSha = '7'.repeat(40);
  const newTree = '8'.repeat(40);
  const originalRunId = '91e99ce7fd4d';
  const failedRunId = 'f11111111111';
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const planSha256 = p1PostgresPlanHash(plan);
  const targetStr = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;

  const TEST_P1_JOBS = [
    { key: 'environment', jobName: 'environment-migration', component: 'Agentweaver.Environment', schema: 'environment', planVersions: 'environmentVersions' },
    { key: 'orchestrator', jobName: 'orchestrator-migration', component: 'Agentweaver.Orchestrator', schema: 'orchestrator', planVersions: 'coreVersions' },
    { key: 'events-and-sessions', jobName: 'events-and-sessions-migration', component: 'Agentweaver.EventsAndSessions', schema: 'events_sessions', planVersions: 'eventsVersions' },
  ];
  const origFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((r, i) => [r, digest(((i % 9) + 1).toString(16))]));
  const origImages = Object.fromEntries(TEST_P1_JOBS.map(j => [j.key, imageReference(j.component, origFinalImages[j.component.toLowerCase()])]));
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha, candidateTree: originalTree, target: targetStr, planSha256, images: origImages,
  });

  const failedFinalImages = { ...origFinalImages, 'agentweaver.environment': digest('a') };
  const failedImages = { ...origImages, environment: imageReference('Agentweaver.Environment', digest('a')) };
  const failedOpId = coreOwnerOperationId({
    candidateSha: failedSha, candidateTree: failedTree, target: targetStr, planSha256, images: failedImages,
  });
  const failedHolder = `${originalOpId}-${failedRunId}`;
  const failedFinalSpecSha256 = 'e'.repeat(64);

  const newFinalImages = {
    ...failedFinalImages,
    'agentweaver.environment': `sha256:${'d'.repeat(63)}4`,
    'agentweaver.orchestrator': `sha256:${'e'.repeat(63)}5`,
    'agentweaver.eventsandsessions': `sha256:${'f'.repeat(63)}6`,
  };
  const newImages = {
    environment: imageReference('Agentweaver.Environment', newFinalImages['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', newFinalImages['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', newFinalImages['agentweaver.eventsandsessions']),
  };

  const makeReceipt = (mutate = () => {}) => {
    const r = {
      runId: failedRunId,
      mode: 'execute',
      sourceSha: '9'.repeat(40),
      planSha256,
      target: { resourceGroup: DB_MAINTENANCE_TARGET.resourceGroup },
      result: 'failed',
      ownerUpgrade: {
        operationId: originalOpId,
        successorOperationId: failedOpId,
        candidateSha: failedSha,
        candidateTree: failedTree,
        target: targetStr,
        planSha256,
        images: failedImages,
        finalImages: failedFinalImages,
        finalSpecSha256: failedFinalSpecSha256,
        leaseHolder: failedHolder,
      },
      steps: [
        { name: 'owner-upgrade-successor-bound', at: '2026-10-21T08:05:00.000Z', operationId: originalOpId, successorOperationId: failedOpId },
      ],
    };
    mutate(r);
    return r;
  };

  const healthyStatus = (replicas = 1) => ({
    observedGeneration: 3, updatedReplicas: replicas, readyReplicas: replicas, availableReplicas: replicas,
    conditions: [{ type: 'Available', status: 'True' }],
  });
  const failedEnvStatus = {
    observedGeneration: 4, updatedReplicas: 1, readyReplicas: 0, availableReplicas: 0,
    conditions: [{ type: 'Progressing', status: 'False', reason: 'ProgressDeadlineExceeded' }],
  };
  const runCase = async ({ mutateState = () => {}, mutateDeploymentExtras = () => {}, receipt = makeReceipt(), execute = false, execWrapper }) => {
    const stateData = {
      'environment.schema': String(Math.max(...plan.environmentVersions)),
      'orchestrator.schema': String(Math.max(...plan.coreVersions)),
      'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
      'ownerUpgrade.operationId': originalOpId,
      'ownerUpgrade.candidateSha': originalSha,
      'ownerUpgrade.candidateTree': originalTree,
      'ownerUpgrade.target': targetStr,
      'ownerUpgrade.planSha256': planSha256,
      'ownerUpgrade.finalImages': JSON.stringify(origFinalImages),
      'ownerUpgrade.finalSpecSha256': 'a'.repeat(64),
      'ownerUpgrade.startedAt': '2026-10-21T07:00:00.000Z',
      'ownerUpgrade.phase': 'migrations-settled',
      'ownerUpgrade.runId': originalRunId,
      'ownerUpgrade.holder': failedHolder,
      'ownerUpgrade.image.environment': origImages.environment,
      'ownerUpgrade.image.orchestrator': origImages.orchestrator,
      'ownerUpgrade.image.events-and-sessions': origImages['events-and-sessions'],
      'ownerUpgrade.deployment.environment.uid': 'environment-uid',
      'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
      'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
      'ownerUpgrade.deployment.environment.replicas': '1',
      'ownerUpgrade.deployment.orchestrator.replicas': '1',
      'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      'ownerUpgrade.job.environment': `environment-migration-${originalOpId}`,
      'ownerUpgrade.job.orchestrator': `orchestrator-migration-${originalOpId}`,
      'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${originalOpId}`,
      'ownerUpgrade.completed.environment': 'true',
      'ownerUpgrade.completed.orchestrator': 'true',
      'ownerUpgrade.completed.events-and-sessions': 'true',
      'ownerUpgrade.successorOperationId': failedOpId,
      'ownerUpgrade.successorSha': failedSha,
      'ownerUpgrade.successorTree': failedTree,
      'ownerUpgrade.successorImages': JSON.stringify(failedImages),
      'ownerUpgrade.successorFinalImages': JSON.stringify(failedFinalImages),
      'ownerUpgrade.successorFinalSpecSha256': failedFinalSpecSha256,
      'ownerUpgrade.successorBoundAt': '2026-10-21T08:00:00.000Z',
      'rollForward.runId': originalRunId,
      'rollForward.since': '2026-10-21T07:30:00.000Z',
      'rollForward.planSha256': planSha256,
      'rollForward.environment': origImages.environment,
      'rollForward.orchestrator': origImages.orchestrator,
      'rollForward.events-and-sessions': origImages['events-and-sessions'],
    };
    mutateState(stateData);
    const deploymentExtras = {
      environment: { metadata: { uid: 'environment-uid', generation: 4, resourceVersion: '41' }, status: failedEnvStatus },
      orchestrator: { metadata: { uid: 'orchestrator-uid', generation: 3, resourceVersion: '31' }, status: healthyStatus(1) },
      'events-and-sessions': { metadata: { uid: 'events-and-sessions-uid', generation: 3, resourceVersion: '32' }, status: healthyStatus(1) },
      'projects-config': { metadata: { uid: 'pc-uid', generation: 3, resourceVersion: '33' }, spec: { replicas: 1 }, status: healthyStatus(1) },
      'identity-broker': { metadata: { uid: 'ib-uid', generation: 3, resourceVersion: '34' }, spec: { replicas: 1 }, status: healthyStatus(1) },
    };
    mutateDeploymentExtras(deploymentExtras);
    const fake = world({
      appImages: { ...failedImages },
      appReplicas: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 },
      schemaRanges: {
        [newFinalImages['agentweaver.environment']]: range(22, 22),
        [newFinalImages['agentweaver.orchestrator']]: coreRange(),
        [newFinalImages['agentweaver.eventsandsessions']]: range(13, 13),
      },
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '42' }, data: stateData },
      logs: {
        environment: goodLogs.environment,
        orchestrator: goodLogs.orchestrator,
        'events-and-sessions': goodLogs['events-and-sessions'],
      },
    });
    for (const job of TEST_P1_JOBS) {
      fake.cluster.set(`deployment/${job.key}`, {
        apiVersion: 'apps/v1',
        kind: 'Deployment',
        metadata: { name: job.key, ...deploymentExtras[job.key].metadata },
        spec: {
          replicas: 1,
          template: { spec: { containers: [{ name: job.key, image: failedImages[job.key] }] } },
        },
        status: deploymentExtras[job.key].status,
      });
      fake.cluster.set(`job/${job.jobName}-${originalOpId}`, {
        apiVersion: 'batch/v1',
        kind: 'Job',
        metadata: { name: `${job.jobName}-${originalOpId}`, labels: { 'agentweaver.io/db-maintenance-run': originalOpId } },
        spec: { template: { spec: { containers: [{ name: job.key, image: origImages[job.key] }] } } },
        status: { succeeded: 1, conditions: [{ type: 'Complete', status: 'True' }] },
      });
      fake.cluster.set(`pod/${job.jobName}-${originalOpId}-pod`, {
        apiVersion: 'v1',
        kind: 'Pod',
        metadata: { name: `${job.jobName}-${originalOpId}-pod`, labels: { 'job-name': `${job.jobName}-${originalOpId}` } },
        status: { phase: 'Succeeded' },
      });
    }
    for (const extraName of ['projects-config', 'identity-broker']) {
      fake.cluster.set(`deployment/${extraName}`, {
        apiVersion: 'apps/v1',
        kind: 'Deployment',
        metadata: { name: extraName, ...deploymentExtras[extraName].metadata },
        spec: {
          ...deploymentExtras[extraName].spec,
          template: { spec: { containers: [{ name: extraName, image: `ghcr.io/sabbour/agentweaver-${extraName}:1` }] } },
        },
        status: deploymentExtras[extraName].status,
      });
    }
    fake.cluster.set(`lease/${LOCK_NAME}`, {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, resourceVersion: '10' },
      spec: { holderIdentity: failedHolder, acquireTime: '2026-10-21T08:00:00.000000Z', renewTime: '2026-10-21T08:00:00.000000Z', leaseDurationSeconds: 3600 },
    });
    const newDeployments = Object.fromEntries(Object.entries(newImages).map(([name, image]) => [name, {
      apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name },
      spec: { replicas: 1, template: { spec: { containers: [{ name, image }] } } },
    }]));
    try {
      await runDbMaintenance({
        ...parseDbMaintenanceArgs([
          ...(execute ? ['--execute'] : []),
          '--environment-digest', newFinalImages['agentweaver.environment'],
          '--orchestrator-digest', newFinalImages['agentweaver.orchestrator'],
          '--events-digest', newFinalImages['agentweaver.eventsandsessions'],
          '--deploy-apps',
          '--receipt-dir', fake.receiptDir,
        ]),
        ownerUpgrade: {
          candidateSha: newSha,
          candidateTree: newTree,
          resumeOwnerUpgradeFrom: originalSha,
          originalSha,
          originalTree,
          originalImages: origFinalImages,
          originalFinalSpecSha256: 'a'.repeat(64),
          finalImages: newFinalImages,
          finalSpecSha256: 'f'.repeat(64),
          deployments: newDeployments,
          replaceFailedSuccessor: receipt,
        },
      }, {
        ...fake.deps,
        candidateRoot: fake.receiptDir,
        readPlan: () => plan,
        readImage: async image => ({
          digest: image.slice(image.indexOf('@') + 1),
          sourceSha: Object.values(origImages).includes(image) ? originalSha : newSha,
        }),
        now: () => new Date('2026-10-21T10:00:00.000Z'),
        exec: (c, a, s = {}) => {
          if (c === 'git' && a[0] === 'rev-parse' && a[1] === 'HEAD') return ok(newSha);
          if (c === 'git' && a[0] === 'rev-parse' && a[1]?.endsWith('^{tree}')) return ok(newTree);
          if (c === 'kubectl' && a.includes('get') && a.includes('deployment') && a.includes('json')) {
            const depName = a[a.indexOf('deployment') + 1];
            const dep = fake.cluster.get(`deployment/${depName}`);
            if (dep) return ok(JSON.stringify(dep));
          }
          return execWrapper ? execWrapper(fake, c, a, s) : fake.deps.exec(c, a, s);
        },
        log() {},
      });
    } finally {
      fake.done();
    }
  };

  await assert.rejects(() => runCase({ receipt: makeReceipt(r => { r.steps.push({ name: 'core-owners-ready', at: '2026-10-21T08:10:00.000Z' }); }) }), /core-owners-ready/);
  await assert.rejects(() => runCase({ receipt: makeReceipt(r => { r.ownerUpgrade.leaseHolder = `${originalOpId}-other`; }) }), /does not match the recorded bound successor state/);
  await assert.rejects(() => runCase({ mutateState: d => { d['ownerUpgrade.phase'] = 'owners-ready'; } }), /phase=migrations-settled/);
  await assert.rejects(() => runCase({ mutateState: d => { d['ownerUpgrade.completedAt'] = '2026-10-21T09:00:00.000Z'; } }), /closure keys are present/);
  await assert.rejects(() => runCase({ mutateState: d => { d['projectsConfig.consumeGuardPending'] = 'true'; } }), /consumeGuardPending/);
  await assert.rejects(() => runCase({ mutateDeploymentExtras: e => { e.environment.status = { ...healthyStatus(1), observedGeneration: 4 }; } }), /ProgressDeadlineExceeded/);
  await assert.rejects(() => runCase({ mutateDeploymentExtras: e => { e.orchestrator.status.readyReplicas = 0; } }), /Deployment orchestrator is not ready/);
  await assert.rejects(() => runCase({ mutateDeploymentExtras: e => { e['identity-broker'].spec.replicas = 0; } }), /Deployment identity-broker must have positive replicas/);
  await assert.rejects(() => runCase({
    mutateDeploymentExtras: e => { e['projects-config'].metadata.annotations = { 'agentweaver.io/local-deploy-restore-replicas': '1' }; },
  }), /restore-replicas annotation/);

  // ConfigMap CAS conflict on bindPatch stops before workload writes.
  await assert.rejects(() => runCase({
    execute: true,
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && a.includes('patch') && a.includes('configmap') && a.includes(STATE_NAME)) {
        fake.cluster.get(`configmap/${STATE_NAME}`).metadata.resourceVersion = '999';
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Could not persist the successor core owner upgrade binding/);

  // Environment gate accepts observed current-generation ProgressDeadlineExceeded even when readyReplicas === replicas (healthy old Pods).
  await runCase({
    mutateDeploymentExtras: e => {
      e.environment.status = {
        observedGeneration: 4,
        updatedReplicas: 1,
        readyReplicas: 1,
        availableReplicas: 1,
        conditions: [{ type: 'Progressing', status: 'False', reason: 'ProgressDeadlineExceeded' }],
      };
    },
  });

  // Displaced pre-takeover holder work appearing after Lease takeover fails closed under lock before state patch.
  let takeoverDone = false;
  await assert.rejects(() => runCase({
    execute: true,
    execWrapper: (fake, c, a, s) => {
      const displacedHolder = `${originalOpId}-earlier00000`;
      if (fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity === failedHolder) {
        fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity = displacedHolder;
      }
      if (takeoverDone && c === 'kubectl' && a.includes('pods') && a.includes(`agentweaver.io/db-maintenance-run=${displacedHolder}`)) {
        return {
          status: 0,
          stdout: JSON.stringify({
            items: [{
              apiVersion: 'v1', kind: 'Pod',
              metadata: { name: 'displaced-pod', labels: { 'agentweaver.io/db-maintenance-run': displacedHolder } },
              status: { phase: 'Running' },
            }],
          }),
          stderr: '',
        };
      }
      if (c === 'kubectl' && a.includes('patch') && a.includes('lease') && a.includes(LOCK_NAME)) {
        const res = fake.deps.exec(c, a, s);
        if (res.status === 0) takeoverDone = true;
        return res;
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Active or unsettled Pod displaced-pod/);

  // Concurrent owner Deployment drift after Gate 2 fails at kubectl replace with validated resourceVersion/UID instead of overwriting.
  await assert.rejects(() => runCase({
    execute: true,
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && a.includes('replace') && !a.includes('--dry-run=server') && s.input?.includes('"name":"environment"')) {
        const parsed = JSON.parse(s.input);
        assert.equal(parsed.metadata.resourceVersion, '41');
        assert.equal(parsed.metadata.uid, 'environment-uid');
        return { status: 1, stdout: '', stderr: 'Error from server (Conflict): Operation cannot be fulfilled on deployments.apps "environment": the object has been modified' };
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Could not restore candidate deployment\/environment.*Conflict/);

  // Retained projectsConfig.consumeGuardPending=true with consumeGuardRequired=true succeeds when no active Projects Job/Pod exists and preserves both keys,
  // even when unrelated Jobs/Pods carry secret-shaped strings in last-applied annotations (projected via real run() before redaction).
  await runCase({
    execute: true,
    mutateState: d => {
      d['projectsConfig.consumeGuardPending'] = 'true';
      d['projectsConfig.consumeGuardRequired'] = 'true';
    },
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('jobs') && !a.includes('-l')) {
        const payload = JSON.stringify({
          items: [
            {
              apiVersion: 'batch/v1',
              kind: 'Job',
              metadata: {
                name: 'unrelated-maintenance-job',
                annotations: {
                  'kubectl.kubernetes.io/last-applied-configuration': JSON.stringify({ args: ['--key=cache-key'] }),
                },
              },
              status: { active: 1 },
            },
            {
              apiVersion: 'batch/v1',
              kind: 'Job',
              metadata: {
                name: 'projects-config-migration-other999',
                labels: { 'agentweaver.io/migration': 'projects-config', 'agentweaver.io/db-maintenance-run': 'other999' },
              },
              status: { succeeded: 1, conditions: [{ type: 'Complete', status: 'True' }] },
            },
            {
              apiVersion: 'batch/v1',
              kind: 'Job',
              metadata: { name: 'projects-config-credential-settlement-other999' },
              status: { failed: 1, conditions: [{ type: 'Failed', status: 'True' }] },
            },
          ],
        });
        return run(process.execPath, ['-e', 'process.stdout.write(process.argv[1])', payload], { check: false, ...s });
      }
      if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('pods') && !a.includes('-l')) {
        const payload = JSON.stringify({
          items: [
            {
              apiVersion: 'v1',
              kind: 'Pod',
              metadata: {
                name: 'projects-config-7f9b-dep',
                annotations: {
                  'kubectl.kubernetes.io/last-applied-configuration': JSON.stringify({ env: [{ value: 'password=secret-val' }] }),
                },
                labels: { 'app.kubernetes.io/name': 'projects-config', 'agentweaver.io/workload': 'projects-config' },
                ownerReferences: [{ kind: 'ReplicaSet', name: 'projects-config-7f9b' }],
              },
              status: { phase: 'Running' },
            },
            {
              apiVersion: 'v1',
              kind: 'Pod',
              metadata: {
                name: 'projects-config-migration-other999-pod',
                labels: { 'job-name': 'projects-config-migration-other999', 'agentweaver.io/migration': 'projects-config' },
              },
              status: { phase: 'Succeeded' },
            },
          ],
        });
        return run(process.execPath, ['-e', 'process.stdout.write(process.argv[1])', payload], { check: false, ...s });
      }
      const res = fake.deps.exec(c, a, s);
      if (c === 'kubectl' && a.includes('replace') && !a.includes('--dry-run=server') && s.input?.includes('"name":"events-and-sessions"')) {
        const stateAfter = fake.cluster.get(`configmap/${STATE_NAME}`)?.data ?? {};
        assert.equal(stateAfter['projectsConfig.consumeGuardPending'], 'true');
        assert.equal(stateAfter['projectsConfig.consumeGuardRequired'], 'true');
      }
      return res;
    },
  });

  // Active independent Projects migration or credential-settlement Job blocks replacement even when both consumeGuard keys are true.
  for (const activeJobName of ['projects-config-migration-other123', 'projects-config-credential-settlement-other456']) {
    await assert.rejects(() => runCase({
      mutateState: d => {
        d['projectsConfig.consumeGuardPending'] = 'true';
        d['projectsConfig.consumeGuardRequired'] = 'true';
      },
      execWrapper: (fake, c, a, s) => {
        if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('jobs') && !a.includes('-l')) {
          return ok(JSON.stringify({
            items: [{
              apiVersion: 'batch/v1',
              kind: 'Job',
              metadata: { name: activeJobName },
              status: { active: 1 },
            }],
          }));
        }
        return fake.deps.exec(c, a, s);
      },
    }), new RegExp(`Projects & Config Job ${activeJobName} is active or unsettled`));
  }

  // Active independent Projects Job Pod without Projects labels is still caught when a conflicting label or earlier ownerRef is present.
  await assert.rejects(() => runCase({
    mutateState: d => {
      d['projectsConfig.consumeGuardPending'] = 'true';
      d['projectsConfig.consumeGuardRequired'] = 'true';
    },
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('pods') && !a.includes('-l')) {
        return ok(JSON.stringify({
          items: [{
            apiVersion: 'v1',
            kind: 'Pod',
            metadata: {
              name: 'projects-config-settlement-pod',
              labels: { 'job-name': 'unrelated-job-name', 'batch.kubernetes.io/job-name': 'unrelated-batch-job' },
              ownerReferences: [
                { kind: 'Job', name: 'unrelated-owner-job' },
                { kind: 'Job', name: 'projects-config-credential-settlement-other789' },
              ],
            },
            status: { phase: 'Running' },
          }],
        }));
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Projects & Config Pod projects-config-settlement-pod is active or unsettled/);

  // Under-Lease race: active Projects Job appearing after Lease takeover fails closed before state patch or workload writes.
  let leaseTakenOverForProjectsGuard = false;
  let statePatchedOnProjectsRace = false;
  await assert.rejects(() => runCase({
    execute: true,
    mutateState: d => {
      d['projectsConfig.consumeGuardPending'] = 'true';
      d['projectsConfig.consumeGuardRequired'] = 'true';
    },
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && a.includes('patch') && a.includes('configmap') && a.includes(STATE_NAME)) {
        statePatchedOnProjectsRace = true;
      }
      if (leaseTakenOverForProjectsGuard && c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('jobs') && !a.includes('-l')) {
        return ok(JSON.stringify({
          items: [{
            apiVersion: 'batch/v1',
            kind: 'Job',
            metadata: { name: 'projects-config-migration-race999', labels: { 'agentweaver.io/migration': 'projects-config' } },
            status: { active: 1 },
          }],
        }));
      }
      if (c === 'kubectl' && a.includes('patch') && a.includes('lease') && a.includes(LOCK_NAME)) {
        const res = fake.deps.exec(c, a, s);
        if (res.status === 0) leaseTakenOverForProjectsGuard = true;
        return res;
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Projects & Config Job projects-config-migration-race999 is active or unsettled/);
  assert.equal(statePatchedOnProjectsRace, false);

  // Unidentifiable or malformed Projects guard inventory is rejected before filtering (both direct and via real run() projection).
  await assert.rejects(() => runCase({
    mutateState: d => {
      d['projectsConfig.consumeGuardPending'] = 'true';
      d['projectsConfig.consumeGuardRequired'] = 'true';
    },
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('jobs') && !a.includes('-l')) {
        return ok(JSON.stringify({ items: [{ apiVersion: 'batch/v1', kind: 'Job', metadata: {} }] }));
      }
      return fake.deps.exec(c, a, s);
    },
  }), /Could not identify Job entry in namespace Jobs inventory/);

  await assert.rejects(() => runCase({
    mutateState: d => {
      d['projectsConfig.consumeGuardPending'] = 'true';
      d['projectsConfig.consumeGuardRequired'] = 'true';
    },
    execWrapper: (fake, c, a, s) => {
      if (c === 'kubectl' && !a.includes('auth') && a.includes('get') && a.includes('jobs') && !a.includes('-l')) {
        const payload = JSON.stringify({ items: [{ apiVersion: 'batch/v1', kind: 'Job', metadata: {} }] });
        return run(process.execPath, ['-e', 'process.stdout.write(process.argv[1])', payload], { check: false, ...s });
      }
      return fake.deps.exec(c, a, s);
    },
  }), /JSON output could not be safely projected/);
});

test('startup cutover check runs ordered after drain, before candidate staging, and does not reuse stale proof on pre-mutation resume', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = 'b'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const opId = coreOwnerOperationId({
    candidateSha, candidateTree, target: targetId, planSha256: REVIEWED_PLAN_SHA256, images,
  });
  const ownerDeployment = (name, img, replicas = 2) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });
  const oldOrch = imageReference('Agentweaver.Orchestrator', digest('a'));
  const oldEnv = imageReference('Agentweaver.Environment', digest('d'));
  const oldEvents = imageReference('Agentweaver.EventsAndSessions', digest('b'));
  const readyMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=ready orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=0 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=0 healthyReadyPlacements=1 settledHistory=2';
  const fake = world({
    appImages: { environment: oldEnv, orchestrator: oldOrch, 'events-and-sessions': oldEvents },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    logs: { ...goodLogs, 'orchestrator-startup-cutover': readyMarker },
    // Pre-mutation resume state with stale proof from an earlier run/target.
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '1' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'ownerUpgrade.operationId': opId,
        'ownerUpgrade.candidateSha': candidateSha,
        'ownerUpgrade.candidateTree': candidateTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': 'f'.repeat(64),
        'ownerUpgrade.finalImages': JSON.stringify(finalImages),
        'ownerUpgrade.phase': 'draining',
        'ownerUpgrade.runId': 'oldrun123456',
        'ownerUpgrade.holder': `${opId}-oldrun123456`,
        'ownerUpgrade.image.environment': images.environment,
        'ownerUpgrade.image.orchestrator': images.orchestrator,
        'ownerUpgrade.image.events-and-sessions': images['events-and-sessions'],
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.orchestrator.replicas': '1',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
        'ownerUpgrade.startupCutoverVerifiedOperationId': 'upgrade-stale0000000000000',
        'ownerUpgrade.startupCutoverVerifiedAt': '2026-01-01T00:00:00.000Z',
      },
    },
  });
  let prepareRuntimeCalled = false;
  try {
    const receipt = await runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fake.receiptDir,
      ownerUpgrade: {
        candidateSha,
        candidateTree,
        resumeOwnerUpgrade: true,
        startupCutoverCheck: {
          required: true,
          oldScheduledSeconds: 100,
          newScheduledSeconds: 100,
          oldTotalSeconds: 180,
          newTotalSeconds: 600,
        },
        finalImages,
        finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
        prepareOwnerRuntime: async () => { prepareRuntimeCalled = true; },
      },
    }, { ...fake.deps, readPlan: () => plan });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(prepareRuntimeCalled, true);
    const stepNames = receipt.steps.map(s => s.name);
    const drainIdx = stepNames.indexOf('core-owners-drained');
    const checkIdx = stepNames.indexOf('startup-cutover-verified');
    const stageIdx = stepNames.indexOf('candidate-owner-templates-staged');
    const runtimeIdx = stepNames.indexOf('owner-runtime-configs-ready');
    assert.ok(drainIdx >= 0 && checkIdx > drainIdx && stageIdx > checkIdx && runtimeIdx > stageIdx);
    const state = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(state['ownerUpgrade.startupCutoverVerifiedOperationId'], opId);
    assert.equal(state['ownerUpgrade.startupCutoverVerifiedRunId'], receipt.runId);
    assert.equal(state['ownerUpgrade.startupCutoverVerifiedBudgets'], '100->100');
    assert.equal(state['ownerUpgrade.startupCutoverPlannedReadyBudgets'], undefined);
    assert.equal(state['ownerUpgrade.startupCutoverVerifiedReadyBudgets'], undefined);
    assert.equal(state['ownerUpgrade.startupCutoverPlannedTotalBudgets'], '180->600');
    assert.equal(state['ownerUpgrade.startupCutoverVerifiedTotalBudgets'], '180->600');
    assert.equal(receipt.ownerUpgrade.startupCutoverCheck.oldReadySeconds, undefined);
    assert.equal(receipt.ownerUpgrade.startupCutoverCheck.newReadySeconds, undefined);
    assert.equal(receipt.ownerUpgrade.startupCutoverCheck.oldTotalSeconds, 180);
    assert.equal(receipt.ownerUpgrade.startupCutoverCheck.newTotalSeconds, 600);
  } finally {
    fake.done();
  }
});

test('startup cutover early refusal cleans check Job, verifies unchanged owners, restores replicas, closes only same operation with CAS, and releases lock', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = 'b'.repeat(40);
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const ownerDeployment = (name, img, replicas = 2) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });
  const oldOrch = imageReference('Agentweaver.Orchestrator', digest('a'));
  const oldEnv = imageReference('Agentweaver.Environment', digest('d'));
  const oldEvents = imageReference('Agentweaver.EventsAndSessions', digest('b'));
  const blockedMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=blocked orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=1 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=1 healthyReadyPlacements=0 settledHistory=0\n' +
    `${STARTUP_CUTOVER_DIAGNOSTIC_MARKER} version=1 unresolvedRoots=1 intentState=pending ` +
    'intentStep=activation runCancellation=cancelled_newer_fence work=native,registration environment=lease';
  const fake = world({
    appImages: { environment: oldEnv, orchestrator: oldOrch, 'events-and-sessions': oldEvents },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    jobOutcome: name => (name.startsWith('orchestrator-startup-cutover-') ? 'Failed' : 'Complete'),
    logs: { ...goodLogs, 'orchestrator-startup-cutover': blockedMarker },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '1' }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let prepareRuntimeCalled = false;
  const consoleMessages = [];
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fake.receiptDir,
      ownerUpgrade: {
        candidateSha,
        candidateTree,
        startupCutoverCheck: {
          required: true,
          oldScheduledSeconds: 100,
          newScheduledSeconds: 100,
          oldReadySeconds: 60,
          newReadySeconds: 30,
        },
        finalImages,
        finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
        prepareOwnerRuntime: async () => { prepareRuntimeCalled = true; },
      },
    }, { ...fake.deps, readPlan: () => plan, log: message => consoleMessages.push(message) }), err => {
      assert.match(err.message, /Startup cutover check refused rollout/);
      assert.doesNotMatch(err.message, /early-refusal recovery kept state and lock/);
      assert.doesNotMatch(err.message, /cancelled_newer_fence|native,registration|environment=lease/);
      return true;
    });

    assert.equal(prepareRuntimeCalled, false);
    assert.equal(fake.calls.some(c => c.command === 'kubectl' && c.args[4] === 'replace' && !c.args.includes('--dry-run=server')), false);
    const envDep = JSON.parse(fake.deps.exec('kubectl', ['', '', '', '', 'get', 'deployment', 'environment', '-o', 'json']).stdout);
    const orchDep = JSON.parse(fake.deps.exec('kubectl', ['', '', '', '', 'get', 'deployment', 'orchestrator', '-o', 'json']).stdout);
    assert.equal(envDep.spec.replicas, 2);
    assert.equal(orchDep.spec.replicas, 1);
    assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), false);
    const state = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(state['ownerUpgrade.phase'], 'closed');
    assert.equal(state['ownerUpgrade.refusalReason'], 'startup-cutover-unresolved');
    assert.deepEqual(fake.receipts[0].receipt.ownerUpgrade.startupCutoverCheck.blockerDiagnostic, {
      version: 1,
      intentState: 'pending',
      intentStep: 'activation',
      runCancellation: 'cancelled_newer_fence',
      work: 'native,registration',
      environment: 'lease',
    });
    assert.equal(
      Object.keys(state).some(key => key.includes('blockerDiagnostic') || key.includes('runCancellation')),
      false);
    assert.equal(consoleMessages.some(message => /cancelled_newer_fence|native,registration/.test(message)), false);
  } finally {
    fake.done();
  }
});

test('startup cutover refusal keeps state and lock on empty kubectl pod inventory or CAS target change', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = 'b'.repeat(40);
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const ownerDeployment = (name, img, replicas = 2) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });
  const blockedMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=blocked orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=1 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=0 healthyReadyPlacements=0 settledHistory=0';

  // Case 1: empty stdout from kubectl get pods must NOT be inferred as zero pods.
  const fakeEmptyPods = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    jobOutcome: name => (name.startsWith('orchestrator-startup-cutover-') ? 'Failed' : 'Complete'),
    logs: { ...goodLogs, 'orchestrator-startup-cutover': blockedMarker },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '1' }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  const emptyPodsExec = (c, a, s) => {
    if (c === 'kubectl' && a[4] === 'get' && a[5] === 'pods' && a.some(x => x.startsWith('job-name='))) {
      return ok('');
    }
    return fakeEmptyPods.deps.exec(c, a, s);
  };
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fakeEmptyPods.receiptDir,
      ownerUpgrade: {
        candidateSha, candidateTree,
        startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
        finalImages, finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
      },
    }, { ...fakeEmptyPods.deps, exec: emptyPodsExec, readPlan: () => plan }), /early-refusal recovery kept state and lock/);
    assert.equal(fakeEmptyPods.cluster.has(`lease/${LOCK_NAME}`), true);
    assert.equal(fakeEmptyPods.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'draining');
  } finally {
    fakeEmptyPods.done();
  }

  // Case 2: concurrent target change in p1-db-maintenance-state before CAS close must NOT clear new state or release lock.
  const fakeTargetChange = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    jobOutcome: name => (name.startsWith('orchestrator-startup-cutover-') ? 'Failed' : 'Complete'),
    logs: { ...goodLogs, 'orchestrator-startup-cutover': blockedMarker },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '1' }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let mutatedTarget = false;
  const targetChangeExec = (c, a, s) => {
    const res = fakeTargetChange.deps.exec(c, a, s);
    if (!mutatedTarget && c === 'kubectl' && a[4] === 'patch' && a[5] === 'deployment' && a[6] === 'orchestrator') {
      mutatedTarget = true;
      const cm = fakeTargetChange.cluster.get(`configmap/${STATE_NAME}`);
      cm.data['ownerUpgrade.target'] = 'other-target';
      cm.metadata.resourceVersion = '999';
    }
    return res;
  };
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fakeTargetChange.receiptDir,
      ownerUpgrade: {
        candidateSha, candidateTree,
        startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
        finalImages, finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
      },
    }, { ...fakeTargetChange.deps, exec: targetChangeExec, readPlan: () => plan }), /early-refusal recovery kept state and lock/);
    assert.equal(fakeTargetChange.cluster.has(`lease/${LOCK_NAME}`), true);
    const cm = fakeTargetChange.cluster.get(`configmap/${STATE_NAME}`);
    assert.equal(cm.data['ownerUpgrade.target'], 'other-target');
    assert.equal(cm.data['ownerUpgrade.phase'], 'draining');
  } finally {
    fakeTargetChange.done();
  }
});

test('same-candidate retry after early refusal starts a fresh attempt (never settled), blocks again while unresolved, and succeeds once settled', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = 'b'.repeat(40);
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const ownerDeployment = (name, img, replicas = 2) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });
  const blockedMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=blocked orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=1 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=0 healthyReadyPlacements=0 settledHistory=0';
  const readyMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=ready orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=0 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=0 healthyReadyPlacements=1 settledHistory=1';

  let checkResolved = false;
  const fake = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    jobOutcome: name => (name.startsWith('orchestrator-startup-cutover-') && !checkResolved ? 'Failed' : 'Complete'),
    logs: { ...goodLogs, 'orchestrator-startup-cutover': blockedMarker },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '1' }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  const dynamicExec = (c, a, s) => {
    if (c === 'kubectl' && a[4] === 'logs' && a[5]?.startsWith('job/orchestrator-startup-cutover-')) {
      return ok(checkResolved ? readyMarker : blockedMarker);
    }
    return fake.deps.exec(c, a, s);
  };
  const makeOpts = () => ({
    ...parseDbMaintenanceArgs([
      '--execute', '--deploy-apps',
      '--environment-digest', digest('d'),
      '--orchestrator-digest', digest('a'),
      '--events-digest', digest('b'),
    ]),
    receiptDir: fake.receiptDir,
    ownerUpgrade: {
      candidateSha, candidateTree,
      startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
      finalImages, finalSpecSha256: 'f'.repeat(64),
      deployments: {
        environment: ownerDeployment('environment', images.environment, 2),
        orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
        'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
      },
      prepareOwnerRuntime: async () => {},
    },
  });
  try {
    // Attempt 1: blocked -> early refusal closes with refusalReason and releases lock.
    await assert.rejects(
      runDbMaintenance(makeOpts(), { ...fake.deps, exec: dynamicExec, readPlan: () => plan }),
      /Startup cutover check refused rollout/);
    assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), false);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.refusalReason'], 'startup-cutover-unresolved');

    // Attempt 2: same candidate while still blocked -> must NOT treat closed-refused as settled; blocks again.
    await assert.rejects(
      runDbMaintenance(makeOpts(), { ...fake.deps, exec: dynamicExec, readPlan: () => plan }),
      /Startup cutover check refused rollout/);
    assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), false);

    // Attempt 3: work settled -> starts fresh attempt, clears refusalReason, passes check, and completes.
    fake.deps.exec('kubectl', [
      '', '', '', '', 'patch', 'deployment', 'events-and-sessions',
      '--type', 'merge', '-p', JSON.stringify({ spec: { replicas: 2 } }),
    ]);
    checkResolved = true;
    const receipt = await runDbMaintenance(makeOpts(), { ...fake.deps, exec: dynamicExec, readPlan: () => plan });
    assert.equal(receipt.result, 'succeeded');
    assert.equal(receipt.ownerUpgrade.originalReplicas['events-and-sessions'], 2);
    assert.equal(
      fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.deployment.events-and-sessions.replicas'],
      '2',
    );
    const stepNames = receipt.steps.map(s => s.name);
    assert.ok(stepNames.includes('owner-upgrade-recorded'));
    assert.ok(stepNames.includes('startup-cutover-verified'));
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.refusalReason'], undefined);
  } finally {
    fake.done();
  }
});

test('settled-origin successor resume refuses before mutation when effective scheduling budget changes', async () => {
  const originalSha = '1'.repeat(40);
  const originalTree = '2'.repeat(40);
  const successorSha = 'a'.repeat(40);
  const successorTree = 'b'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const originalImages = {
    environment: imageReference('Agentweaver.Environment', digest('1')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('2')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('3')),
  };
  const successorImages = {
    environment: imageReference('Agentweaver.Environment', digest('4')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('5')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('6')),
  };
  const originalFinalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('a')])),
    'agentweaver.environment': digest('1'),
    'agentweaver.orchestrator': digest('2'),
    'agentweaver.eventsandsessions': digest('3'),
  };
  const successorFinalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('b')])),
    'agentweaver.environment': digest('4'),
    'agentweaver.orchestrator': digest('5'),
    'agentweaver.eventsandsessions': digest('6'),
  };
  const originalOpId = coreOwnerOperationId({
    candidateSha: originalSha, candidateTree: originalTree, target: targetId,
    planSha256: REVIEWED_PLAN_SHA256, images: originalImages,
  });
  const ownerDeployment = (name, img, replicas = 0) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });
  const fake = world({
    appImages: {
      environment: originalImages.environment,
      orchestrator: originalImages.orchestrator,
      'events-and-sessions': originalImages['events-and-sessions'],
    },
    appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
    lease: {
      apiVersion: 'coordination.k8s.io/v1', kind: 'Lease',
      metadata: { name: LOCK_NAME, namespace: 'agentweaver', resourceVersion: '1' },
      spec: {
        holderIdentity: `${originalOpId}-oldrun123456`,
        acquireTime: '2026-01-01T00:00:00.000000Z',
        renewTime: '2026-01-01T00:00:00.000000Z',
        leaseDurationSeconds: 3600,
      },
    },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '1' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'ownerUpgrade.operationId': originalOpId,
        'ownerUpgrade.candidateSha': originalSha,
        'ownerUpgrade.candidateTree': originalTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': 'e'.repeat(64),
        'ownerUpgrade.finalImages': JSON.stringify(originalFinalImages),
        'ownerUpgrade.phase': 'migrations-settled',
        'ownerUpgrade.runId': 'oldrun123456',
        'ownerUpgrade.holder': `${originalOpId}-oldrun123456`,
        'ownerUpgrade.image.environment': originalImages.environment,
        'ownerUpgrade.image.orchestrator': originalImages.orchestrator,
        'ownerUpgrade.image.events-and-sessions': originalImages['events-and-sessions'],
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.orchestrator.replicas': '1',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      },
    },
  });
  let prepareRuntimeCalled = false;
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('4'),
        '--orchestrator-digest', digest('5'),
        '--events-digest', digest('6'),
      ]),
      receiptDir: fake.receiptDir,
      ownerUpgrade: {
        candidateSha: successorSha,
        candidateTree: successorTree,
        resumeOwnerUpgradeFrom: originalSha,
        originalSha,
        originalTree,
        originalImages: originalFinalImages,
        originalFinalSpecSha256: 'e'.repeat(64),
        startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
        finalImages: successorFinalImages,
        finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', successorImages.environment),
          orchestrator: ownerDeployment('orchestrator', successorImages.orchestrator),
          'events-and-sessions': ownerDeployment('events-and-sessions', successorImages['events-and-sessions']),
        },
        prepareOwnerRuntime: async () => { prepareRuntimeCalled = true; },
      },
    }, { ...fake.deps, readPlan: () => plan }),
    /Settled-origin successor resume cannot change the effective scheduling or Ready budget/);
    assert.equal(prepareRuntimeCalled, false);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.successorOperationId'], undefined);
  } finally {
    fake.done();
  }
});

test('post-stage failure never runs early-refusal replica restore on candidate templates, and owner drift during check Job fails closed retaining state and lock', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = 'b'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = {
    ...Object.fromEntries(IMAGE_REPOSITORIES.map(r => [r, digest('c')])),
    'agentweaver.environment': digest('d'),
    'agentweaver.orchestrator': digest('a'),
    'agentweaver.eventsandsessions': digest('b'),
  };
  const opId = coreOwnerOperationId({
    candidateSha, candidateTree, target: targetId, planSha256: REVIEWED_PLAN_SHA256, images,
  });
  const ownerDeployment = (name, img, replicas = 2) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });

  // Case 1: staging-candidates phase without startupCutoverVerified* must fail closed without restoring replicas.
  const fakePostStage = world({
    appImages: {
      environment: images.environment,
      orchestrator: images.orchestrator,
      'events-and-sessions': images['events-and-sessions'],
    },
    appReplicas: { environment: 0, orchestrator: 0, 'events-and-sessions': 0 },
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '1' },
      data: {
        handoverPrincipalObjectId: PRINCIPAL_ID,
        'ownerUpgrade.operationId': opId,
        'ownerUpgrade.candidateSha': candidateSha,
        'ownerUpgrade.candidateTree': candidateTree,
        'ownerUpgrade.target': targetId,
        'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
        'ownerUpgrade.finalSpecSha256': 'f'.repeat(64),
        'ownerUpgrade.finalImages': JSON.stringify(finalImages),
        'ownerUpgrade.phase': 'staging-candidates',
        'ownerUpgrade.candidateMutationStartedAt': '2026-12-04T00:00:00.000Z',
        'ownerUpgrade.runId': 'oldrun123456',
        'ownerUpgrade.holder': `${opId}-oldrun123456`,
        'ownerUpgrade.image.environment': images.environment,
        'ownerUpgrade.image.orchestrator': images.orchestrator,
        'ownerUpgrade.image.events-and-sessions': images['events-and-sessions'],
        'ownerUpgrade.deployment.environment.uid': 'environment-uid',
        'ownerUpgrade.deployment.environment.replicas': '2',
        'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
        'ownerUpgrade.deployment.orchestrator.replicas': '1',
        'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
        'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      },
    },
  });
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fakePostStage.receiptDir,
      ownerUpgrade: {
        candidateSha, candidateTree,
        resumeOwnerUpgrade: true,
        startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
        finalImages, finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
      },
    }, { ...fakePostStage.deps, readPlan: () => plan }), /already entered candidate mutation without matching startup cutover proof/);
    assert.equal(fakePostStage.cluster.has(`lease/${LOCK_NAME}`), true);
    const envDep = JSON.parse(fakePostStage.deps.exec('kubectl', ['', '', '', '', 'get', 'deployment', 'environment', '-o', 'json']).stdout);
    assert.equal(envDep.spec.replicas, 0);
  } finally {
    fakePostStage.done();
  }

  // Case 2: environment deployment scaled back up DURING the check Job -> fails closed before staging, retains state and lock.
  const readyMarker =
    'STARTUP_CUTOVER_CHECK_RESULT status=ready orchestratorSchema=orchestrator environmentSchema=environment ' +
    'unresolvedRootContinuations=0 unresolvedChildContinuations=0 unresolvedProviderAttempts=0 ' +
    'unresolvedLateCleanups=0 unresolvedNonReadyLeases=0 healthyReadyPlacements=1 settledHistory=0';
  const fakeDriftDuringJob = world({
    appImages: {
      environment: imageReference('Agentweaver.Environment', digest('d')),
      orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
      'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
    },
    appReplicas: { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
    logs: { ...goodLogs, 'orchestrator-startup-cutover': readyMarker },
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '1' }, data: { handoverPrincipalObjectId: PRINCIPAL_ID } },
  });
  let driftedDuringJob = false;
  const driftExec = (c, a, s) => {
    const res = fakeDriftDuringJob.deps.exec(c, a, s);
    if (!driftedDuringJob && c === 'kubectl' && a[4] === 'logs' && a[5]?.startsWith('job/orchestrator-startup-cutover-')) {
      driftedDuringJob = true;
      // Simulate external scale-up of environment while the check Job was running.
      fakeDriftDuringJob.deps.exec('kubectl', ['', '', '', '', 'scale', 'deployment/environment', '--replicas=2']);
    }
    return res;
  };
  try {
    await assert.rejects(runDbMaintenance({
      ...parseDbMaintenanceArgs([
        '--execute', '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fakeDriftDuringJob.receiptDir,
      ownerUpgrade: {
        candidateSha, candidateTree,
        startupCutoverCheck: { required: true, oldScheduledSeconds: 30, newScheduledSeconds: 100 },
        finalImages, finalSpecSha256: 'f'.repeat(64),
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
      },
    }, { ...fakeDriftDuringJob.deps, exec: driftExec, readPlan: () => plan }), /did not remain stopped at zero after startup cutover check/);
    assert.equal(fakeDriftDuringJob.cluster.has(`lease/${LOCK_NAME}`), true);
    assert.equal(fakeDriftDuringJob.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'draining');
  } finally {
    fakeDriftDuringJob.done();
  }
});

test('same-original final handoff passes dry-run and execute with CAS takeover, zero Job/owner/runtime writes, and fails closed on refusals', async () => {
  const candidateSha = 'a'.repeat(40);
  const candidateTree = '8'.repeat(40);
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const images = {
    environment: imageReference('Agentweaver.Environment', digest('d')),
    orchestrator: imageReference('Agentweaver.Orchestrator', digest('a')),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', digest('b')),
  };
  const finalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) => [repo, digest((i + 1).toString(16))]));
  finalImages['agentweaver.environment'] = digest('d');
  finalImages['agentweaver.orchestrator'] = digest('a');
  finalImages['agentweaver.eventsandsessions'] = digest('b');
  const finalSpecSha256 = 'e'.repeat(64);
  const opId = coreOwnerOperationId({
    candidateSha,
    candidateTree,
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images,
  });
  const oldHolder = `${opId}-oldrun123456`;
  const plan = JSON.parse(readFileSync(join(process.cwd(), 'scripts/azure/lib/p1-postgres-plan.json'), 'utf8'));
  const markerLine = (service, schema, versions) =>
    `${GRANTS_MARKER} service=${service} schema=${schema} role=agentweaver-id-${service} versions=${versions.join(',')} planSha256=${REVIEWED_PLAN_SHA256}`;

  const ownerDeployment = (name, img, replicas) => ({
    apiVersion: 'apps/v1', kind: 'Deployment',
    metadata: { name, namespace: 'agentweaver', uid: `${name}-uid`, resourceVersion: '1' },
    spec: { replicas, template: { spec: { containers: [{ name, image: img }] } } },
  });

  const makeFixture = ({
    mutateState,
    mutateLease,
    mutateBroker,
    mutateProjects,
    mutateUnderLease,
    noLease = false,
    omitJob,
    badMarker,
    appImagesOverride,
    appReplicasOverride,
    ownerReadyOverrides,
    extraClusterObjects = [],
  } = {}) => {
    const stateData = {
      handoverPrincipalObjectId: PRINCIPAL_ID,
      'environment.schema': String(Math.max(...plan.environmentVersions)),
      'orchestrator.schema': String(Math.max(...plan.coreVersions)),
      'events-and-sessions.schema': String(Math.max(...plan.eventsVersions)),
      'ownerUpgrade.operationId': opId,
      'ownerUpgrade.candidateSha': candidateSha,
      'ownerUpgrade.candidateTree': candidateTree,
      'ownerUpgrade.target': targetId,
      'ownerUpgrade.planSha256': REVIEWED_PLAN_SHA256,
      'ownerUpgrade.finalSpecSha256': finalSpecSha256,
      'ownerUpgrade.finalImages': JSON.stringify(finalImages),
      'ownerUpgrade.phase': 'owners-ready',
      'ownerUpgrade.completedAt': '2026-10-22T09:50:00.000Z',
      'ownerUpgrade.holder': oldHolder,
      'ownerUpgrade.image.environment': images.environment,
      'ownerUpgrade.image.orchestrator': images.orchestrator,
      'ownerUpgrade.image.events-and-sessions': images['events-and-sessions'],
      'ownerUpgrade.completed.environment': 'true',
      'ownerUpgrade.completed.orchestrator': 'true',
      'ownerUpgrade.completed.events-and-sessions': 'true',
      'ownerUpgrade.job.environment': `environment-migration-${opId}`,
      'ownerUpgrade.job.orchestrator': `orchestrator-migration-${opId}`,
      'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${opId}`,
      'ownerUpgrade.deployment.environment.uid': 'environment-uid',
      'ownerUpgrade.deployment.orchestrator.uid': 'orchestrator-uid',
      'ownerUpgrade.deployment.events-and-sessions.uid': 'events-and-sessions-uid',
      'ownerUpgrade.deployment.environment.replicas': '2',
      'ownerUpgrade.deployment.orchestrator.replicas': '1',
      'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      'identityBroker.disableFenceRequired': 'true',
    };
    mutateState?.(stateData);

    const leaseObj = {
      apiVersion: 'coordination.k8s.io/v1', kind: 'Lease',
      metadata: { name: LOCK_NAME, namespace: 'agentweaver', resourceVersion: '10' },
      spec: {
        holderIdentity: oldHolder,
        acquireTime: '2026-10-22T08:00:00.000000Z',
        renewTime: '2026-10-22T08:00:00.000000Z',
        leaseDurationSeconds: 3600,
      },
    };
    mutateLease?.(leaseObj);

    const fake = world({
      appImages: appImagesOverride ?? images,
      appReplicas: appReplicasOverride ?? { environment: 2, orchestrator: 1, 'events-and-sessions': 1 },
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '5' }, data: stateData },
      ...(noLease ? {} : { lease: leaseObj }),
      logs: {
        environment: badMarker === 'environment'
          ? 'missing marker\n'
          : `${markerLine('environment', 'environment', plan.environmentVersions)}\n`,
        orchestrator: badMarker === 'orchestrator'
          ? 'missing marker\n'
          : `${markerLine('orchestrator', 'orchestrator', plan.coreVersions)}\n`,
        'events-and-sessions': badMarker === 'events-and-sessions'
          ? 'missing marker\n'
          : `${markerLine('events-and-sessions', 'events_sessions', plan.eventsVersions)}\n`,
      },
    });
    const brokerDep = {
      apiVersion: 'apps/v1', kind: 'Deployment',
      metadata: {
        name: 'identity-broker', namespace: 'agentweaver', uid: 'broker-uid', resourceVersion: '42',
        annotations: { 'agentweaver.io/local-deploy-restore-replicas': '1' },
      },
      spec: { replicas: 0, template: { spec: { containers: [{ name: 'identity-broker', image: 'broker:1' }] } } },
    };
    mutateBroker?.(brokerDep);
    if (brokerDep) fake.cluster.set('deployment/identity-broker', brokerDep);

    const projectsDep = {
      apiVersion: 'apps/v1', kind: 'Deployment',
      metadata: {
        name: 'projects-config', namespace: 'agentweaver', uid: 'pc-uid', resourceVersion: '43',
        annotations: { 'agentweaver.io/local-deploy-restore-replicas': '1' },
      },
      spec: { replicas: 0, template: { spec: { containers: [{ name: 'projects-config', image: 'pc:1' }] } } },
    };
    mutateProjects?.(projectsDep);
    if (projectsDep) fake.cluster.set('deployment/projects-config', projectsDep);

    for (const key of ['environment', 'orchestrator', 'events-and-sessions']) {
      if (omitJob === key) continue;
      const jobName = `${key}-migration-${opId}`;
      fake.cluster.set(`job/${jobName}`, {
        apiVersion: 'batch/v1', kind: 'Job',
        metadata: { name: jobName, namespace: 'agentweaver', labels: { 'agentweaver.io/db-maintenance-run': opId } },
        spec: { template: { spec: { containers: [{ name: key, image: images[key] }] } } },
        status: { conditions: [{ type: 'Complete', status: 'True' }] },
      });
    }

    for (const [key, obj] of extraClusterObjects) {
      fake.cluster.set(key, obj);
    }

    let leasePatched = false;
    const ownerReadyStatus = { environment: 2, orchestrator: 1, 'events-and-sessions': 1 };
    const effectiveReplicas = appReplicasOverride ?? ownerReadyStatus;
    const baseExec = fake.deps.exec;
    const exec = (cmd, args, settings) => {
      if (cmd === 'git' && args[0] === 'rev-parse' && args[1] === 'HEAD') return ok(candidateSha);
      if (cmd === 'git' && args[0] === 'rev-parse' && args[1]?.endsWith('^{tree}')) return ok(candidateTree);
      if (cmd === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' &&
          ['environment', 'orchestrator', 'events-and-sessions'].includes(args[6]) &&
          args.includes('-o') && args.includes('json')) {
        const depName = args[6];
        const res = baseExec(cmd, args, settings);
        if (res.status !== 0) return res;
        const dep = JSON.parse(res.stdout);
        const reps = effectiveReplicas[depName] ?? 1;
        dep.metadata.generation = 1;
        dep.status = {
          observedGeneration: 1,
          replicas: reps,
          updatedReplicas: reps,
          readyReplicas: ownerReadyOverrides?.[depName] ?? reps,
          availableReplicas: ownerReadyOverrides?.[depName] ?? reps,
        };
        return ok(JSON.stringify(dep));
      }
      if (cmd === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' &&
          ['identity-broker', 'projects-config'].includes(args[6])) {
        const dep = fake.cluster.get(`deployment/${args[6]}`);
        return dep ? ok(JSON.stringify(dep)) : { status: 1, stdout: '', stderr: `NotFound: deployment/${args[6]}` };
      }
      if (cmd === 'kubectl' && args[4] === 'patch' && args[5] === 'lease') {
        const res = baseExec(cmd, args, settings);
        if (res.status === 0 && !leasePatched) {
          leasePatched = true;
          mutateUnderLease?.(fake);
        }
        return res;
      }
      return baseExec(cmd, args, settings);
    };

    const opts = (execute = true, extraOwner = {}) => ({
      ...parseDbMaintenanceArgs([
        ...(execute ? ['--execute'] : []),
        '--deploy-apps',
        '--environment-digest', digest('d'),
        '--orchestrator-digest', digest('a'),
        '--events-digest', digest('b'),
      ]),
      receiptDir: fake.receiptDir,
      ownerUpgrade: {
        candidateSha,
        candidateTree,
        resumeOwnerUpgrade: true,
        sameOriginalFinalHandoff: true,
        stoppedWorkloadsGuard: {
          'identity-broker': { uid: 'broker-uid', resourceVersion: '42', restoreReplicas: '1' },
          'projects-config': { uid: 'pc-uid', resourceVersion: '43', restoreReplicas: '1' },
        },
        finalImages,
        finalSpecSha256,
        deployments: {
          environment: ownerDeployment('environment', images.environment, 2),
          orchestrator: ownerDeployment('orchestrator', images.orchestrator, 1),
          'events-and-sessions': ownerDeployment('events-and-sessions', images['events-and-sessions'], 1),
        },
        ...extraOwner,
      },
    });
    return { fake, exec, opts };
  };

  // 1. Dry-run returns exact same-original final-handoff plannedSteps with zero writes.
  const dry = makeFixture();
  try {
    const dryReceipt = await runDbMaintenance(dry.opts(false), { ...dry.fake.deps, exec: dry.exec, readPlan: () => plan });
    assert.equal(dryReceipt.result, 'dry-run-passed');
    assert.deepEqual(dryReceipt.plannedSteps, [
      'takeover-lease', 'read-back-runtime-maps', 'readiness', 'final-partial-handoff', 'cleanup', 'receipt',
    ]);
  } finally {
    dry.fake.done();
  }

  // 2. Execute takes over lease via CAS, updates holder via CAS, creates zero Jobs/owner writes/runtime-map calls.
  let prepareCalled = false;
  const pos = makeFixture();
  try {
    const receipt = await runDbMaintenance(
      pos.opts(true, { prepareOwnerRuntime: async () => { prepareCalled = true; } }),
      { ...pos.fake.deps, exec: pos.exec, readPlan: () => plan, newRunId: () => '998877665544' },
    );
    assert.equal(receipt.result, 'succeeded');
    assert.equal(prepareCalled, false);
    assert.equal(receipt.cleanup.lock, 'retained-for-final-handoff');
    assert.equal(receipt.ownerUpgrade.leaseHolder, `${opId}-998877665544`);
    assert.equal(pos.fake.calls.filter(c => c.args[4] === 'create' &&
      JSON.parse(c.settings?.input ?? '{}').kind === 'Job').length, 0);
    assert.equal(pos.fake.calls.filter(c => c.args[4] === 'replace').length, 0);
    assert.equal(pos.fake.calls.filter(c => c.args[4] === 'set').length, 0);
    assert.equal(pos.fake.calls.filter(c => c.args[4] === 'scale').length, 0);
    const savedState = pos.fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(savedState['ownerUpgrade.phase'], 'owners-ready');
    assert.equal(savedState['ownerUpgrade.holder'], `${opId}-998877665544`);
    assert.equal(savedState['ownerUpgrade.successorOperationId'], undefined);
  } finally {
    pos.fake.done();
  }

  // 3. Negative refusals: missing lease, unexpired lease, wrong holder, missing fence, closure/successor, drift, startup budget.
  const cases = [
    ['missing lease', { noLease: true }, /requires an existing expired p1-db-maintenance-lock lease/],
    ['unexpired lease', { mutateLease: l => { l.spec.renewTime = '2026-10-22T09:59:00.000000Z'; } }, /Cannot take over/],
    ['missing broker fence', { mutateState: d => { delete d['identityBroker.disableFenceRequired']; } }, /disableFenceRequired=true/],
    ['closed operation', { mutateState: d => { d['ownerUpgrade.finalSourceSha'] = candidateSha; } }, /closed or refused/],
    ['refused operation', { mutateState: d => { d['ownerUpgrade.refusalReason'] = 'startup-cutover-unresolved'; } }, /closed or refused/],
    ['bound successor present', { mutateState: d => { d['ownerUpgrade.successorOperationId'] = `upgrade-${'f'.repeat(20)}`; } }, /successor binding is present/],
    ['mismatched finalSpecSha256', { mutateState: d => { d['ownerUpgrade.finalSpecSha256'] = '0'.repeat(64); } }, /does not match finalSpecSha256/],
    ['mismatched schema', { mutateState: d => { d['environment.schema'] = '1'; } }, /does not match reviewed plan/],
    ['missing retained job', { omitJob: 'orchestrator' }, /Retained Job orchestrator-migration-/],
    ['bad grants marker', { badMarker: 'environment' }, /grant markers/],
    ['owner replica drift', { appReplicasOverride: { environment: 1, orchestrator: 1, 'events-and-sessions': 1 } }, /does not match the settled original UID, replicas, or image/],
    ['stopped broker not at 0', { mutateBroker: b => { b.spec.replicas = 1; } }, /requires stopped deployment\/identity-broker/],
    ['stopped projects missing annotation', { mutateProjects: p => { delete p.metadata.annotations['agentweaver.io/local-deploy-restore-replicas']; } }, /requires stopped deployment\/projects-config/],
    ['broker drift under lease', { mutateUnderLease: f => { f.cluster.get('deployment/identity-broker').metadata.resourceVersion = '99'; } }, /drifted after preflight/],
    ['zero ready owner refuses before takeover', { ownerReadyOverrides: { orchestrator: 0 } }, /is not ready \(0\/1 ready\)/],
    ['foreign lease refuses before takeover', { mutateLease: l => { l.spec.holderIdentity = 'foreign-run-123'; } }, /Cannot take over/],
    ['unrelated active managed migration job refuses before takeover', {
      extraClusterObjects: [[
        'job/projects-config-migration-unrelated99',
        {
          apiVersion: 'batch/v1', kind: 'Job',
          metadata: { name: 'projects-config-migration-unrelated99', namespace: 'agentweaver' },
          status: { active: 1 },
        },
      ]],
    }, /Active or unsettled managed migration Job projects-config-migration-unrelated99/],
    ['unrelated active managed migration pod refuses before takeover', {
      extraClusterObjects: [[
        'pod/projects-config-credential-settlement-unrelated99-pod',
        {
          apiVersion: 'v1', kind: 'Pod',
          metadata: {
            name: 'projects-config-credential-settlement-unrelated99-pod',
            namespace: 'agentweaver',
            labels: { 'job-name': 'projects-config-credential-settlement-unrelated99' },
          },
          status: { phase: 'Running' },
        },
      ]],
    }, /Active or unsettled managed migration Pod projects-config-credential-settlement-unrelated99-pod/],
  ];
  for (const [label, fixtureOpts, pattern] of cases) {
    const neg = makeFixture(fixtureOpts);
    try {
      await assert.rejects(
        runDbMaintenance(neg.opts(true), { ...neg.fake.deps, exec: neg.exec, readPlan: () => plan }),
        pattern,
        label,
      );
      if (label.includes('before takeover')) {
        assert.equal(
          neg.fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity,
          label.includes('foreign lease') ? 'foreign-run-123' : oldHolder,
        );
      }
    } finally {
      neg.fake.done();
    }
  }

  // Failed ownerUpgrade.holder CAS under lock rolls back Lease to oldHolder.
  const casFail = makeFixture();
  try {
    const casExec = (cmd, args, settings) => {
      if (cmd === 'kubectl' && args[4] === 'patch' && args[5] === 'configmap' && args[6] === STATE_NAME) {
        return { status: 1, stdout: '', stderr: 'Conflict: ConfigMap resourceVersion mismatch' };
      }
      return casFail.exec(cmd, args, settings);
    };
    await assert.rejects(
      runDbMaintenance(casFail.opts(true), { ...casFail.fake.deps, exec: casExec, readPlan: () => plan, newRunId: () => '111122223333' }),
      /Could not record the active same-original final handoff holder/,
    );
    assert.equal(casFail.fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity, oldHolder);
    assert.equal(casFail.fake.receipts[0].receipt.cleanup.lock, 'rolled-back-to-prior-holder');
  } finally {
    casFail.fake.done();
  }

  // Interrupted transfer (expired Lease already moved to opId-interruptedRun while state holder is still oldHolder) recovers cleanly.
  const interrupted = makeFixture({
    mutateLease: l => { l.spec.holderIdentity = `${opId}-interrupted99`; },
  });
  try {
    const recReceipt = await runDbMaintenance(
      interrupted.opts(true),
      { ...interrupted.fake.deps, exec: interrupted.exec, readPlan: () => plan, newRunId: () => '444455556666' },
    );
    assert.equal(recReceipt.result, 'succeeded');
    assert.equal(interrupted.fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity, `${opId}-444455556666`);
    assert.equal(interrupted.fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.holder'], `${opId}-444455556666`);
  } finally {
    interrupted.fake.done();
  }

  // Normal both-running owners-ready resume (without sameOriginalFinalHandoff) preserves existing resume path.
  const bothRunning = makeFixture();
  try {
    const normalOpts = bothRunning.opts(true);
    delete normalOpts.ownerUpgrade.sameOriginalFinalHandoff;
    delete normalOpts.ownerUpgrade.stoppedWorkloadsGuard;
    const normalReceipt = await runDbMaintenance(normalOpts, {
      ...bothRunning.fake.deps, exec: bothRunning.exec, readPlan: () => plan, newRunId: () => '777788889999',
    });
    assert.equal(normalReceipt.result, 'succeeded');
    assert.equal(bothRunning.fake.calls.some(c => c.args[4] === 'replace'), true);
  } finally {
    bothRunning.fake.done();
  }

  const budgetNeg = makeFixture();
  try {
    await assert.rejects(
      runDbMaintenance(
        budgetNeg.opts(true, {
          startupCutoverCheck: {
            required: true,
            oldScheduledSeconds: 100,
            newScheduledSeconds: 100,
            oldReadySeconds: 30,
            newReadySeconds: 60,
          },
        }),
        { ...budgetNeg.fake.deps, exec: budgetNeg.exec, readPlan: () => plan },
      ),
      /Same-original final handoff cannot change the effective scheduling or Ready budget/,
    );
  } finally {
    budgetNeg.fake.done();
  }

  const historical = makeFixture();
  try {
    const historicalReceipt = await runDbMaintenance(
      historical.opts(true, {
        startupCutoverCheck: {
          required: false,
          historicalTransition: true,
          oldScheduledSeconds: 100,
          newScheduledSeconds: 100,
          oldReadySeconds: 30,
          newReadySeconds: 60,
        },
      }),
      { ...historical.fake.deps, exec: historical.exec, readPlan: () => plan },
    );
    assert.equal(historicalReceipt.result, 'succeeded');
  } finally {
    historical.fake.done();
  }

  const invalidReadyMetadata = [
    [
      { required: true, oldScheduledSeconds: 100, newScheduledSeconds: 100, oldReadySeconds: 30 },
      /requires both oldReadySeconds and newReadySeconds/,
    ],
    [
      {
        required: true,
        oldScheduledSeconds: 100,
        newScheduledSeconds: 100,
        oldReadySeconds: 30,
        newReadySeconds: 0,
      },
      /requires positive oldReadySeconds and newReadySeconds/,
    ],
    [
      {
        required: true,
        oldScheduledSeconds: 100,
        newScheduledSeconds: 100,
        oldReadySeconds: 30,
        newReadySeconds: 30,
      },
      /required must match a scheduling, Ready, or Total budget change/,
    ],
    [
      { required: true, oldScheduledSeconds: 100, newScheduledSeconds: 100, oldTotalSeconds: 180 },
      /requires both oldTotalSeconds and newTotalSeconds/,
    ],
    [
      {
        required: true,
        oldScheduledSeconds: 100,
        newScheduledSeconds: 100,
        oldTotalSeconds: 180,
        newTotalSeconds: 0,
      },
      /requires positive oldTotalSeconds and newTotalSeconds/,
    ],
  ];
  for (const [startupCutoverCheck, pattern] of invalidReadyMetadata) {
    const invalid = makeFixture();
    try {
      const invalidOpts = invalid.opts(false, { startupCutoverCheck });
      delete invalidOpts.ownerUpgrade.sameOriginalFinalHandoff;
      delete invalidOpts.ownerUpgrade.stoppedWorkloadsGuard;
      await assert.rejects(
        runDbMaintenance(
          invalidOpts,
          { ...invalid.fake.deps, exec: invalid.exec, readPlan: () => plan },
        ),
        pattern,
      );
    } finally {
      invalid.fake.done();
    }
  }
});

test('same-original recorded resume accepts only the exact freshly recorded operation', () => {
  const expected = {
    candidateSha: 'a'.repeat(40),
    candidateTree: 'b'.repeat(40),
    target: `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
      `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
    finalSpecSha256: 'c'.repeat(64),
    finalImages: Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
      [repository, digest((index + 1).toString(16))])),
  };
  const operationId = coreOwnerOperationId(expected);
  const runId = 'recorded-run';
  const state = {
    'ownerUpgrade.operationId': operationId,
    'ownerUpgrade.candidateSha': expected.candidateSha,
    'ownerUpgrade.candidateTree': expected.candidateTree,
    'ownerUpgrade.target': expected.target,
    'ownerUpgrade.planSha256': expected.planSha256,
    'ownerUpgrade.finalSpecSha256': expected.finalSpecSha256,
    'ownerUpgrade.finalImages': JSON.stringify(expected.finalImages),
    'ownerUpgrade.startedAt': '2026-12-04T05:00:00.000Z',
    'ownerUpgrade.phase': 'recorded',
    'ownerUpgrade.runId': runId,
    'ownerUpgrade.holder': `${operationId}-${runId}`,
    'projectsConfig.consumeGuardPending': 'true',
    'projectsConfig.consumeGuardRequired': 'true',
    'identityBroker.disableFenceRequired': 'true',
    ...Object.fromEntries(Object.entries(ownerDeployments()).flatMap(([name, deployment]) => [
      [`ownerUpgrade.image.${name}`, expected.images[name]],
      [`ownerUpgrade.deployment.${name}.uid`, `${'1'.repeat(8)}-${'2'.repeat(4)}-${'3'.repeat(4)}-${'4'.repeat(4)}-${'5'.repeat(12)}`],
      [`ownerUpgrade.deployment.${name}.replicas`, '1'],
      [
        `ownerUpgrade.deployment.${name}.originalTemplateSha256`,
        createHash('sha256').update(JSON.stringify(deployment.spec.template)).digest('hex'),
      ],
    ])),
  };

  assert.deepEqual(
    verifySameOriginalRecordedOwnerUpgradeState(state, expected),
    { operationId, runId, holder: `${operationId}-${runId}` },
  );
  for (const [label, changed, pattern] of [
    ['phase', { 'ownerUpgrade.phase': 'draining' }, /phase=recorded/],
    ['candidate', { 'ownerUpgrade.candidateSha': '9'.repeat(40) }, /candidateSha/],
    ['holder', { 'ownerUpgrade.holder': `${operationId}-other` }, /holder/],
    ['run', { 'ownerUpgrade.runId': '' }, /holder/],
    ['pending flag', { 'projectsConfig.consumeGuardPending': 'false' }, /consume-guard flags/],
    ['required flag', { 'projectsConfig.consumeGuardRequired': undefined }, /consume-guard flags/],
    ['broker fence', { 'identityBroker.disableFenceRequired': undefined }, /disable fence/],
    ['migration Job', { 'ownerUpgrade.job.environment': 'environment-migration-old' }, /later ownerUpgrade\.job/],
    ['candidate mutation', { 'ownerUpgrade.candidateMutationStartedAt': '2026-12-04T05:01:00.000Z' }, /later ownerUpgrade\.candidate/],
    ['successor', { 'ownerUpgrade.successorOperationId': `upgrade-${'f'.repeat(20)}` }, /later ownerUpgrade\.successor/],
    ['closure', { 'ownerUpgrade.completedAt': '2026-12-04T06:00:00.000Z' }, /later ownerUpgrade\.completed/],
    ['roll-forward', { 'rollForward.runId': 'run1' }, /rollForward\.runId/],
  ]) {
    assert.throws(
      () => verifySameOriginalRecordedOwnerUpgradeState({ ...state, ...changed }, expected),
      pattern,
      label,
    );
  }
});

test('recorded resume uses raw maintenance state and refuses drift before holder or work writes', async () => {
  const expected = {
    candidateSha: 'a'.repeat(40),
    candidateTree: 'b'.repeat(40),
    target: `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
      `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
    finalSpecSha256: 'c'.repeat(64),
    finalImages: Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
      [repository, digest((index + 1).toString(16))])),
  };
  const operationId = coreOwnerOperationId(expected);
  const runId = 'recorded-run';
  const holder = `${operationId}-${runId}`;
  const deploymentEntries = Object.entries(ownerDeployments()).flatMap(([name, deployment], index) => {
    const uid = `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`;
    return [
      [`ownerUpgrade.image.${name}`, ownerImages[name]],
      [`ownerUpgrade.deployment.${name}.uid`, uid],
      [`ownerUpgrade.deployment.${name}.replicas`, '1'],
      [
        `ownerUpgrade.deployment.${name}.originalTemplateSha256`,
        createHash('sha256').update(JSON.stringify(deployment.spec.template)).digest('hex'),
      ],
    ];
  });
  const recordedState = {
    'ownerUpgrade.operationId': operationId,
    'ownerUpgrade.candidateSha': expected.candidateSha,
    'ownerUpgrade.candidateTree': expected.candidateTree,
    'ownerUpgrade.target': expected.target,
    'ownerUpgrade.planSha256': expected.planSha256,
    'ownerUpgrade.finalSpecSha256': expected.finalSpecSha256,
    'ownerUpgrade.finalImages': JSON.stringify(expected.finalImages),
    'ownerUpgrade.startedAt': '2026-10-22T08:00:00.000Z',
    'ownerUpgrade.phase': 'recorded',
    'ownerUpgrade.runId': runId,
    'ownerUpgrade.holder': holder,
    'projectsConfig.consumeGuardPending': 'true',
    'projectsConfig.consumeGuardRequired': 'true',
    'identityBroker.disableFenceRequired': 'true',
    ...Object.fromEntries(deploymentEntries),
  };
  const fake = world({
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '11' },
      data: { ...recordedState },
    },
    lease: {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, uid: 'lease-recorded', resourceVersion: '7' },
      spec: {
        holderIdentity: holder,
        acquireTime: '2026-10-22T08:00:00.000Z',
        renewTime: '2026-10-22T08:00:00.000Z',
        leaseDurationSeconds: 3600,
      },
    },
    appImages: { ...ownerImages },
  });
  try {
    let stateReads = 0;
    let lockedConsumeGuardFingerprints;
    const exec = (command, args, settings) => {
      const base = fake.deps.exec(command, args, settings);
      if (command === 'kubectl' && args[4] === 'get' && args[5] === 'configmap' &&
          args[6] === STATE_NAME && base.status === 0) {
        stateReads += 1;
        if (stateReads >= 2) return fail('forbidden under maintenance lock');
        const raw = JSON.parse(base.stdout);
        const projected = settings?.projectJson ? settings.projectJson(raw) : raw;
        return ok(JSON.stringify(projected));
      }
      if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' &&
          args[7] === '-o' && args[8] === 'json' && ownerImages[args[6]]) {
        const index = Object.keys(ownerImages).indexOf(args[6]);
        const dep = ownerDeployments()[args[6]];
        dep.spec.replicas = JSON.parse(base.stdout).spec.replicas;
        dep.metadata = {
          ...dep.metadata,
          uid: `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`,
          resourceVersion: '3',
          generation: 1,
        };
        const replicas = dep.spec.replicas;
        dep.status = {
          observedGeneration: 1,
          replicas,
          updatedReplicas: replicas,
          readyReplicas: replicas,
          availableReplicas: replicas,
          conditions: [{ type: 'Available', status: replicas > 0 ? 'True' : 'False' }],
        };
        return ok(JSON.stringify(dep));
      }
      return base;
    };
    const opts = ownerArgs();
    opts.ownerUpgrade.resumeOwnerUpgrade = true;
    opts.ownerUpgrade.sameOriginalRecordedResume = true;
    opts.ownerUpgrade.useRawMaintenanceStateReadOptions = true;
    opts.ownerUpgrade.verifyUnderLock = ({ liveStateData, consumeGuardFingerprints }) => {
      lockedConsumeGuardFingerprints = consumeGuardFingerprints;
      verifySameOriginalRecordedOwnerUpgradeState(liveStateData, expected);
    };
    await assert.rejects(
      runDbMaintenance(opts, {
        ...fake.deps,
        exec,
        readPlan: () => plan,
        deleteLease: async () => {
          throw new Error('recorded takeover rollback must not use deletion');
        },
      }),
        /Could not reread p1-db-maintenance-state under lock/,
    );
    assert.equal(lockedConsumeGuardFingerprints, undefined);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.holder'], holder);
    assert.equal(fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity, holder);
    assert.equal(
      fake.calls.some(call => call.command === 'kubectl' &&
        call.args[4] === 'patch' && call.args[5] === 'configmap'),
      false,
    );
    assert.equal(
      fake.calls.some(call => call.command === 'kubectl' &&
        call.args[4] === 'create' && call.args[5] === 'job'),
      false,
    );
  } finally {
    fake.done();
  }
});

test('recorded resume atomically updates holder and runId, then accepts an exact retry', async () => {
  const expected = {
    candidateSha: 'a'.repeat(40),
    candidateTree: 'b'.repeat(40),
    target: `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
      `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
    finalSpecSha256: 'c'.repeat(64),
    finalImages: Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
      [repository, digest((index + 1).toString(16))])),
  };
  const operationId = coreOwnerOperationId(expected);
  const originalRunId = 'recorded-run';
  const originalHolder = `${operationId}-${originalRunId}`;
  const recordedState = {
    'ownerUpgrade.operationId': operationId,
    'ownerUpgrade.candidateSha': expected.candidateSha,
    'ownerUpgrade.candidateTree': expected.candidateTree,
    'ownerUpgrade.target': expected.target,
    'ownerUpgrade.planSha256': expected.planSha256,
    'ownerUpgrade.finalSpecSha256': expected.finalSpecSha256,
    'ownerUpgrade.finalImages': JSON.stringify(expected.finalImages),
    'ownerUpgrade.startedAt': '2026-10-22T08:00:00.000Z',
    'ownerUpgrade.phase': 'recorded',
    'ownerUpgrade.runId': originalRunId,
    'ownerUpgrade.holder': originalHolder,
    'projectsConfig.consumeGuardPending': 'true',
    'projectsConfig.consumeGuardRequired': 'true',
    'identityBroker.disableFenceRequired': 'true',
    ...Object.fromEntries(Object.entries(ownerDeployments()).flatMap(
      ([name, deployment], index) => [
        [`ownerUpgrade.image.${name}`, ownerImages[name]],
        [
          `ownerUpgrade.deployment.${name}.uid`,
          `00000000-0000-4000-8000-${String(index + 20).padStart(12, '0')}`,
        ],
        [`ownerUpgrade.deployment.${name}.replicas`, '1'],
        [
          `ownerUpgrade.deployment.${name}.originalTemplateSha256`,
          createHash('sha256').update(JSON.stringify(deployment.spec.template)).digest('hex'),
        ],
      ],
    )),
  };
  const fake = world({
    state: {
      kind: 'ConfigMap',
      metadata: { name: STATE_NAME, resourceVersion: '11' },
      data: { ...recordedState },
    },
    lease: {
      apiVersion: 'coordination.k8s.io/v1',
      kind: 'Lease',
      metadata: { name: LOCK_NAME, uid: 'lease-recorded-retry', resourceVersion: '7' },
      spec: {
        holderIdentity: originalHolder,
        acquireTime: '2026-10-22T08:00:00.000Z',
        renewTime: '2026-10-22T08:00:00.000Z',
        leaseDurationSeconds: 3600,
      },
    },
    appImages: { ...ownerImages },
  });
  const runIds = ['resume-one', 'resume-two'];
  let failOwnerReadAfterStatePatch = true;
  let deploymentReadFailureInjected = false;
  const exec = (command, args, settings) => {
    const state = fake.cluster.get(`configmap/${STATE_NAME}`);
    if (failOwnerReadAfterStatePatch &&
        state?.data?.['ownerUpgrade.runId'] !== originalRunId &&
        command === 'kubectl' &&
        args[4] === 'get' &&
        args[5] === 'deployment' &&
        args[6] === 'environment' &&
        args[7] === '-o' &&
        args[8] === 'json') {
      failOwnerReadAfterStatePatch = false;
      deploymentReadFailureInjected = true;
      return fail('simulated owner read failure after holder commit');
    }
    const base = fake.deps.exec(command, args, settings);
    if (command === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' &&
        args[7] === '-o' && args[8] === 'json' && ownerImages[args[6]]) {
      const index = Object.keys(ownerImages).indexOf(args[6]);
      const dep = ownerDeployments()[args[6]];
      dep.spec.replicas = JSON.parse(base.stdout).spec.replicas;
      dep.metadata = {
        ...dep.metadata,
        uid: `00000000-0000-4000-8000-${String(index + 20).padStart(12, '0')}`,
        resourceVersion: '3',
        generation: 1,
      };
      const replicas = dep.spec.replicas;
      dep.status = {
        observedGeneration: 1,
        replicas,
        updatedReplicas: replicas,
        readyReplicas: replicas,
        availableReplicas: replicas,
        conditions: [{ type: 'Available', status: replicas > 0 ? 'True' : 'False' }],
      };
      return ok(JSON.stringify(dep));
    }
    return base;
  };
  const run = () => {
    const opts = ownerArgs();
    opts.ownerUpgrade.resumeOwnerUpgrade = true;
    opts.ownerUpgrade.sameOriginalRecordedResume = true;
    opts.ownerUpgrade.useRawMaintenanceStateReadOptions = true;
    return runDbMaintenance(opts, {
      ...fake.deps,
      exec,
      readPlan: () => plan,
      newRunId: () => runIds.shift(),
    });
  };
  try {
    await assert.rejects(run(), /simulated owner read failure after holder commit/);
    assert.equal(deploymentReadFailureInjected, true);
    const firstState = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(firstState['ownerUpgrade.runId'], 'resume-one');
    assert.equal(firstState['ownerUpgrade.holder'], `${operationId}-resume-one`);
    assert.equal(
      fake.cluster.get(`lease/${LOCK_NAME}`).spec.holderIdentity,
      `${operationId}-resume-one`,
    );
    assert.equal(
      fake.calls.some(call => call.command === 'kubectl' &&
        call.args[4] === 'create' && call.args[5] === 'job'),
      false,
    );
    assert.equal(
      fake.calls.some(call => call.command === 'kubectl' && call.args[4] === 'scale'),
      false,
    );

    const retainedLease = fake.cluster.get(`lease/${LOCK_NAME}`);
    retainedLease.spec.renewTime = '2026-10-22T08:00:00.000Z';
    const receipt = await run();
    assert.equal(receipt.result, 'succeeded');
    const finalState = fake.cluster.get(`configmap/${STATE_NAME}`).data;
    assert.equal(finalState['ownerUpgrade.runId'], 'resume-two');
    assert.equal(finalState['ownerUpgrade.holder'], `${operationId}-resume-two`);
    assert.equal(finalState['projectsConfig.consumeGuardPending'], 'true');
    assert.equal(finalState['projectsConfig.consumeGuardRequired'], 'true');
    assert.equal(finalState['identityBroker.disableFenceRequired'], 'true');
  } finally {
    fake.done();
  }
});

test('isClosedOrAbsentFreshOwnerUpgradeState and verifyUnderLock guard fresh owner work before state writes', async () => {
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const opId = coreOwnerOperationId({
    candidateSha: '1'.repeat(40),
    candidateTree: '2'.repeat(40),
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
  });
  const succOpId = coreOwnerOperationId({
    candidateSha: '3'.repeat(40),
    candidateTree: '4'.repeat(40),
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
  });
  const finalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) => [repo, digest((i + 1).toString(16))]));
  const closedSuccessorImages = {
    environment: imageReference('Agentweaver.Environment', finalImages['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', finalImages['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', finalImages['agentweaver.eventsandsessions']),
  };
  const validClosed = {
    'ownerUpgrade.operationId': opId,
    'ownerUpgrade.target': targetId,
    'ownerUpgrade.phase': 'closed',
    'ownerUpgrade.startedAt': '2026-12-04T05:00:00.000Z',
    'ownerUpgrade.completedAt': '2026-12-04T06:00:00.000Z',
    'ownerUpgrade.finalSourceSha': '1'.repeat(40),
    'ownerUpgrade.finalSourceTree': '2'.repeat(40),
  };
  const validClosedSuccessor = {
    ...validClosed,
    'ownerUpgrade.finalSourceSha': '3'.repeat(40),
    'ownerUpgrade.finalSourceTree': '4'.repeat(40),
    'ownerUpgrade.successorOperationId': succOpId,
    'ownerUpgrade.successorSha': '3'.repeat(40),
    'ownerUpgrade.successorTree': '4'.repeat(40),
    'ownerUpgrade.successorImages': JSON.stringify(closedSuccessorImages),
    'ownerUpgrade.successorFinalImages': JSON.stringify(finalImages),
    'ownerUpgrade.successorFinalSpecSha256': '5'.repeat(64),
    'ownerUpgrade.successorBoundAt': '2026-12-04T05:30:00.000Z',
  };
  const validClosedRefused = {
    'ownerUpgrade.operationId': opId,
    'ownerUpgrade.target': targetId,
    'ownerUpgrade.phase': 'closed',
    'ownerUpgrade.startedAt': '2026-12-04T05:00:00.000Z',
    'ownerUpgrade.completedAt': '2026-12-04T06:00:00.000Z',
    'ownerUpgrade.refusalReason': 'startup-cutover-unresolved',
  };
  const validRecoveredStartupRefusal = {
    ...validClosedRefused,
    'projectsConfig.consumeGuardPending': 'true',
    'projectsConfig.consumeGuardRequired': 'true',
  };

  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(undefined, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState({}, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState({ 'projectsConfig.consumeGuardRequired': 'true', 'identityBroker.disableFenceRequired': 'true' }, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(validClosed, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(validClosedSuccessor, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(validClosedRefused, targetId), true);
  assert.equal(
    isRecoveredStartupRefusalFreshOwnerUpgradeState(validRecoveredStartupRefusal, targetId),
    true,
  );
  assert.equal(
    isClosedOrAbsentFreshOwnerUpgradeState(validRecoveredStartupRefusal, targetId),
    false,
  );

  for (const badState of [
    { ...validClosed, 'ownerUpgrade.phase': 'owners-ready' },
    { ...validClosed, 'ownerUpgrade.target': 'other/target' },
    { ...validClosed, 'rollForward.runId': 'abc123' },
    { ...validClosed, 'projectsConfig.consumeGuardPending': 'true' },
    { 'ownerUpgrade.phase': 'closed' },
    { ...validClosedSuccessor, 'ownerUpgrade.successorFinalSpecSha256': undefined },
    { ...validClosedSuccessor, 'ownerUpgrade.finalSourceSha': '9'.repeat(40) },
    { ...validClosedRefused, 'ownerUpgrade.finalSourceSha': '1'.repeat(40) },
  ]) {
    assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(badState, targetId), false);
  }
  for (const badState of [
    undefined,
    {},
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.refusalReason': 'startup-cutover-blocked' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.target': undefined },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.target': 'other/target' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.startedAt': 'not-a-timestamp' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.completedAt': '2026-12-04T04:59:59.000Z' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.operationId': 'upgrade-invalid' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.phase': 'owners-ready' },
    { ...validRecoveredStartupRefusal, 'projectsConfig.consumeGuardPending': undefined },
    { ...validRecoveredStartupRefusal, 'projectsConfig.consumeGuardPending': 'false' },
    { ...validRecoveredStartupRefusal, 'projectsConfig.consumeGuardRequired': undefined },
    { ...validRecoveredStartupRefusal, 'projectsConfig.consumeGuardRequired': '1' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.finalSourceSha': '1'.repeat(40) },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.finalSourceTree': '2'.repeat(40) },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.candidateMutationStartedAt': '2026-12-04T05:30:00.000Z' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.job.environment': 'environment-migration-old' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.completed.orchestrator': 'true' },
    { ...validRecoveredStartupRefusal, 'ownerUpgrade.successorOperationId': succOpId },
    { ...validRecoveredStartupRefusal, 'rollForward.runId': 'run1' },
  ]) {
    assert.equal(isRecoveredStartupRefusalFreshOwnerUpgradeState(badState, targetId), false);
  }

  // verifyUnderLock runs under the acquired maintenance Lease before any ownerUpgrade state writes, owner mutations, or Jobs,
  // and releases only the newly owned Lease with UID/resourceVersion preconditions when refusing pre-write.
  const fake = world({
    state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '11' }, data: { ...validClosed, handoverPrincipalObjectId: PRINCIPAL_ID } },
    appImages: { ...ownerImages },
  });
  try {
    let seenLiveState;
    let deletedLeaseArgs;
    const execWithLeaseUid = (cmd, args, settings) => {
      const res = fake.deps.exec(cmd, args, settings);
      if (cmd === 'kubectl' && args[4] === 'create' && fake.cluster.has(`lease/${LOCK_NAME}`)) {
        const leaseObj = fake.cluster.get(`lease/${LOCK_NAME}`);
        leaseObj.metadata.uid ??= 'lease-uid-3237';
        leaseObj.metadata.resourceVersion ??= '7';
      }
      return res;
    };
    const opts = ownerArgs({ receiptDir: fake.receiptDir });
    opts.ownerUpgrade.verifyUnderLock = async ({ liveStateData }) => {
      seenLiveState = liveStateData;
      assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), true);
      throw new Error('Aborted due to locked recheck drift');
    };
    await assert.rejects(
      runDbMaintenance(opts, {
        ...fake.deps,
        exec: execWithLeaseUid,
        readPlan: () => plan,
        deleteLease: async args => {
          deletedLeaseArgs = args;
          const leaseObj = fake.cluster.get(`lease/${LOCK_NAME}`);
          assert.equal(args.uid, leaseObj.metadata.uid);
          assert.equal(args.resourceVersion, leaseObj.metadata.resourceVersion);
          fake.cluster.delete(`lease/${LOCK_NAME}`);
        },
      }),
      /Aborted due to locked recheck drift/,
    );
    assert.equal(seenLiveState['ownerUpgrade.operationId'], opId);
    assert.equal(deletedLeaseArgs.resourceLabel, LOCK_NAME);
    assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), false);
    assert.equal(fake.receipts[0].receipt.cleanup.lock, true);
    assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['ownerUpgrade.phase'], 'closed');
    assert.equal(fake.calls.some(c => c.args[4] === 'patch' && c.args[5] === 'configmap'), false);
    assert.equal(fake.calls.some(c => c.args[4] === 'create' && c.args[5] === 'job'), false);
    assert.equal(fake.calls.some(c => c.args[4] === 'scale'), false);
  } finally {
    fake.done();
  }
});

test('isSettledConsumeGuardClosedOwnerUpgradeState and verifyNoActiveFreshProjectsConsumeGuardWork enforce settled consume-guard rules', async () => {
  const targetId = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/` +
    `${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const opId = coreOwnerOperationId({
    candidateSha: '1'.repeat(40),
    candidateTree: '2'.repeat(40),
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
  });
  const succOpId = coreOwnerOperationId({
    candidateSha: '3'.repeat(40),
    candidateTree: '4'.repeat(40),
    target: targetId,
    planSha256: REVIEWED_PLAN_SHA256,
    images: ownerImages,
  });
  const finalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((repo, i) => [repo, digest((i + 1).toString(16))]));
  const closedSuccessorImages = {
    environment: imageReference('Agentweaver.Environment', finalImages['agentweaver.environment']),
    orchestrator: imageReference('Agentweaver.Orchestrator', finalImages['agentweaver.orchestrator']),
    'events-and-sessions': imageReference('Agentweaver.EventsAndSessions', finalImages['agentweaver.eventsandsessions']),
  };
  const settledClosed = {
    'ownerUpgrade.operationId': opId,
    'ownerUpgrade.target': targetId,
    'ownerUpgrade.phase': 'closed',
    'ownerUpgrade.startedAt': '2026-12-04T05:00:00.000Z',
    'ownerUpgrade.completedAt': '2026-12-04T06:00:00.000Z',
    'ownerUpgrade.finalSourceSha': '1'.repeat(40),
    'ownerUpgrade.finalSourceTree': '2'.repeat(40),
    'projectsConfig.consumeGuardPending': 'true',
    'projectsConfig.consumeGuardRequired': 'true',
  };
  const settledClosedSuccessor = {
    ...settledClosed,
    'ownerUpgrade.finalSourceSha': '3'.repeat(40),
    'ownerUpgrade.finalSourceTree': '4'.repeat(40),
    'ownerUpgrade.successorOperationId': succOpId,
    'ownerUpgrade.successorSha': '3'.repeat(40),
    'ownerUpgrade.successorTree': '4'.repeat(40),
    'ownerUpgrade.successorImages': JSON.stringify(closedSuccessorImages),
    'ownerUpgrade.successorFinalImages': JSON.stringify(finalImages),
    'ownerUpgrade.successorFinalSpecSha256': '5'.repeat(64),
    'ownerUpgrade.successorBoundAt': '2026-12-04T05:30:00.000Z',
  };

  assert.equal(isSettledConsumeGuardClosedOwnerUpgradeState(settledClosed, targetId), true);
  assert.equal(isSettledConsumeGuardClosedOwnerUpgradeState(settledClosedSuccessor, targetId), true);
  assert.equal(isClosedOrAbsentFreshOwnerUpgradeState(settledClosed, targetId), false);

  for (const badState of [
    undefined,
    {},
    { 'projectsConfig.consumeGuardPending': 'true', 'projectsConfig.consumeGuardRequired': 'true' },
    { ...settledClosed, 'projectsConfig.consumeGuardRequired': undefined },
    { ...settledClosed, 'projectsConfig.consumeGuardPending': 'false' },
    { ...settledClosed, 'projectsConfig.consumeGuardPending': 'true ' },
    { ...settledClosed, 'projectsConfig.consumeGuardRequired': 'false' },
    { ...settledClosed, 'projectsConfig.consumeGuardRequired': '1' },
    { ...settledClosed, 'ownerUpgrade.target': undefined },
    { ...settledClosed, 'ownerUpgrade.target': 'other/target' },
    { ...settledClosed, 'ownerUpgrade.phase': 'owners-ready' },
    { ...settledClosed, 'rollForward.runId': 'run1' },
    {
      ...settledClosed,
      'ownerUpgrade.finalSourceSha': undefined,
      'ownerUpgrade.finalSourceTree': undefined,
      'ownerUpgrade.refusalReason': 'startup-cutover-unresolved',
    },
    { ...settledClosedSuccessor, 'ownerUpgrade.successorFinalSpecSha256': undefined },
  ]) {
    assert.equal(isSettledConsumeGuardClosedOwnerUpgradeState(badState, targetId), false);
  }

  const runInventory = (jobsResult, podsResult) => verifyNoActiveFreshProjectsConsumeGuardWork((args, opts) => {
    const raw = args[1] === 'jobs' ? jobsResult : podsResult;
    if (raw.status !== 0) return raw;
    if (typeof opts?.projectJson === 'function') {
      const projected = opts.projectJson(JSON.parse(raw.stdout));
      return ok(JSON.stringify(projected));
    }
    return raw;
  });

  const jobList = items => ok(JSON.stringify({ apiVersion: 'batch/v1', kind: 'JobList', items }));
  const podList = items => ok(JSON.stringify({ apiVersion: 'v1', kind: 'PodList', items }));

  assert.doesNotThrow(() => runInventory(
    jobList([
      { metadata: { name: 'projects-config-paira-run1' }, status: { active: 0, conditions: [{ type: 'Complete', status: 'True' }] } },
      { metadata: { name: 'unrelated-job', labels: { 'app.kubernetes.io/name': 'other' } }, status: { active: 1 } },
    ]),
    podList([
      {
        metadata: { name: 'projects-config-paira-run1-abc', ownerReferences: [{ kind: 'Job', name: 'projects-config-paira-run1' }] },
        status: { phase: 'Succeeded' },
      },
    ]),
  ));

  for (const [jobsRes, podsRes, pattern] of [
    [
      jobList([{ metadata: { name: 'projects-config-paira-run1' }, status: { active: 1 } }]),
      podList([]),
      /Projects & Config Job projects-config-paira-run1 is active or unsettled/,
    ],
    [
      jobList([]),
      podList([{
        metadata: { name: 'paira-pod-1', ownerReferences: [{ kind: 'Job', name: 'projects-config-paira-run1' }] },
        status: { phase: 'Running' },
      }]),
      /Projects & Config Pod paira-pod-1 is active or unsettled/,
    ],
    [
      ok(JSON.stringify({ apiVersion: 'v1', kind: 'ConfigMap', items: [] })),
      podList([]),
      /Could not read namespace Jobs List\/JobList envelope/,
    ],
    [
      jobList([{ metadata: { name: 'other-job' }, status: { active: '1' } }]),
      podList([]),
      /Malformed status\.active on Job other-job/,
    ],
    [
      jobList([{
        metadata: { name: 'projects-config-paira-run1' },
        status: { active: 1, conditions: [{ type: 'Complete', status: 'True' }] },
      }]),
      podList([]),
      /Contradictory active and terminal status on Job projects-config-paira-run1/,
    ],
    [
      jobList([{
        metadata: { name: 'projects-config-paira-run1' },
        status: { conditions: [{ type: 'Complete', status: 'True' }, { type: 'Failed', status: 'True' }] },
      }]),
      podList([]),
      /Contradictory terminal conditions on Job projects-config-paira-run1/,
    ],
    [
      jobList([{ metadata: { name: 'other-job', labels: { 'agentweaver.io/migration': '' } } }]),
      podList([]),
      /Malformed label agentweaver\.io\/migration/,
    ],
    [
      jobList([]),
      podList([{ metadata: { name: 'pod-1', ownerReferences: [{ kind: 'Job', name: '' }] }, status: { phase: 'Succeeded' } }]),
      /Malformed ownerReferences on Pod pod-1/,
    ],
    [
      jobList([{ metadata: { name: 'job-1' }, status: { conditions: [null] } }]),
      podList([]),
      /Malformed conditions on Job job-1/,
    ],
    [
      fail('forbidden'),
      podList([]),
      /Could not inspect namespace Jobs/,
    ],
  ]) {
    assert.throws(() => runInventory(jobsRes, podsRes), pattern);
  }

  // projectOwnerUpgradeMaintenanceStateConfigMap still redacts secrets even if a lookalike consumeGuardFingerprints sidecar exists.
  const spoofed = projectOwnerUpgradeMaintenanceStateConfigMap({
    apiVersion: 'v1',
    kind: 'ConfigMap',
    data: {
      'projectsConfig.consumeGuardPending': 'Bearer tok1',
      'ownerUpgrade.candidateMutationStartedAt': '2026-12-04T05:30:00.000Z',
      'ownerUpgrade.job.environment': 'environment-migration-old',
      'ownerUpgrade.completed.orchestrator': 'true',
      secretToken: 'Bearer secret-token-value',
    },
    consumeGuardFingerprints: { pending: 'not-a-sha256', required: 'spoofed' },
  });
  assert.equal(spoofed.data['projectsConfig.consumeGuardPending'], '<invalid>');
  assert.equal(spoofed.data['ownerUpgrade.candidateMutationStartedAt'], '<present>');
  assert.equal(spoofed.data['ownerUpgrade.job.environment'], '<present>');
  assert.equal(spoofed.data['ownerUpgrade.completed.orchestrator'], '<present>');
  assert.notEqual(spoofed.data.secretToken, 'Bearer secret-token-value');
  assert.match(spoofed.consumeGuardFingerprints.pending, /^[0-9a-f]{64}$/);
  assert.equal(spoofed.consumeGuardFingerprints.required, undefined);

  // Under the newly acquired Lease, refusing in verifyUnderLock OR in pre-write read-only checks
  // (failed resourceVersion GET, denied locked ConfigMap reread, changed recovery keys, failed owner deployment reread)
  // releases the Lease with UID/RV preconditions; first-write failure retains the Lease.
  for (const [caseName, mode, expectedPattern] of [
    ['verifyUnderLock refusal', 'verify', /Projects & Config Job projects-config-paira-run3 is active or unsettled/],
    ['failed resourceVersion GET after create', 'fail-rv-get', /Could not read lease p1-db-maintenance-lock resourceVersion/],
    ['denied locked ConfigMap reread', 'deny-reread', /Could not reread p1-db-maintenance-state under lock/],
    ['changed recovery key under lock', 'drift-recovery', /Cluster state \(orchestrator\.schema\) changed before acquiring the maintenance lock/],
    ['failed owner deployment reread after verifyUnderLock', 'fail-owner-reread', /replaced after preflight/],
    ['first-write patch failure retains Lease', 'fail-first-write', /Could not record the core owner upgrade/],
  ]) {
    const fake = world({
      state: { kind: 'ConfigMap', metadata: { name: STATE_NAME, resourceVersion: '11' }, data: { ...settledClosed, handoverPrincipalObjectId: PRINCIPAL_ID } },
      appImages: { ...ownerImages },
    });
    try {
      let deletedLeaseArgs;
      let stateReads = 0;
      let envDepReads = 0;
      const execWithLeaseUid = (cmd, args, settings) => {
        if (cmd === 'kubectl' && args[4] === 'get' && args[5] === 'lease' && args[6] === LOCK_NAME &&
            args.includes('jsonpath={.metadata.resourceVersion}') && mode === 'fail-rv-get') {
          return fail('forbidden');
        }
        if (cmd === 'kubectl' && args[4] === 'get' && args[5] === 'configmap' && args[6] === STATE_NAME) {
          stateReads += 1;
          if (stateReads >= 2 && mode === 'deny-reread') {
            return fail('forbidden');
          }
          if (stateReads >= 2 && mode === 'drift-recovery') {
            fake.cluster.get(`configmap/${STATE_NAME}`).data['orchestrator.schema'] = '99';
          }
        }
        if (cmd === 'kubectl' && args[4] === 'get' && args[5] === 'deployment' && args[6] === 'environment' &&
            args.includes('json') && mode === 'fail-owner-reread') {
          envDepReads += 1;
          if (envDepReads >= 2) {
            const res = fake.deps.exec(cmd, args, settings);
            const dep = JSON.parse(res.stdout);
            dep.metadata.uid = 'uid-replaced-after-preflight';
            return ok(JSON.stringify(dep));
          }
        }
        if (cmd === 'kubectl' && args[4] === 'patch' && args[5] === 'configmap' && args[6] === STATE_NAME &&
            mode === 'fail-first-write') {
          return fail('patch conflict');
        }
        const res = fake.deps.exec(cmd, args, settings);
        if (cmd === 'kubectl' && args[4] === 'create' && fake.cluster.has(`lease/${LOCK_NAME}`)) {
          const leaseObj = fake.cluster.get(`lease/${LOCK_NAME}`);
          leaseObj.metadata.uid ??= 'lease-uid-3237-settled';
          leaseObj.metadata.resourceVersion ??= '9';
        }
        return res;
      };
      const opts = ownerArgs({ receiptDir: fake.receiptDir });
      opts.ownerUpgrade.verifyUnderLock = () => {
        if (mode === 'verify') {
          runInventory(
            jobList([{ metadata: { name: 'projects-config-paira-run3' }, status: { active: 1 } }]),
            podList([]),
          );
        }
      };
      await assert.rejects(
        runDbMaintenance(opts, {
          ...fake.deps,
          exec: execWithLeaseUid,
          readPlan: () => plan,
          deleteLease: async args => {
            deletedLeaseArgs = args;
            const leaseObj = fake.cluster.get(`lease/${LOCK_NAME}`);
            assert.equal(args.uid, leaseObj.metadata.uid, caseName);
            assert.equal(args.resourceVersion, leaseObj.metadata.resourceVersion, caseName);
            fake.cluster.delete(`lease/${LOCK_NAME}`);
          },
        }),
        expectedPattern,
        caseName,
      );
      if (mode === 'fail-first-write') {
        assert.equal(deletedLeaseArgs, undefined, caseName);
        assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), true, caseName);
      } else {
        assert.equal(deletedLeaseArgs.resourceLabel, LOCK_NAME, caseName);
        assert.equal(fake.cluster.has(`lease/${LOCK_NAME}`), false, caseName);
        assert.equal(fake.receipts[0].receipt.cleanup.lock, true, caseName);
        assert.equal(fake.calls.some(c => c.args[4] === 'patch' && c.args[5] === 'configmap'), false, caseName);
      }
      assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['projectsConfig.consumeGuardPending'], 'true', caseName);
      assert.equal(fake.cluster.get(`configmap/${STATE_NAME}`).data['projectsConfig.consumeGuardRequired'], 'true', caseName);
    } finally {
      fake.done();
    }
  }
});