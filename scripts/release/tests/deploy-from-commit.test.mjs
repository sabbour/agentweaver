import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { cpSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { IMAGE_REPOSITORIES } from '../image-repositories.mjs';
import {
  DEPLOY_FROM_COMMIT_USAGE,
  deployFromCommit,
  parseDeployFromCommitArgs,
} from '../deploy-from-commit.mjs';
import {
  compareCoreOwnerUpgradeSuccessorSettings,
  computeCoreOwnerCandidateSpecSha256,
  computeSuccessorFinalSpecSha256,
  coreOwnerDesiredReplicas, coreOwnerUpgradeAdmissionResources, finalMigrationRepositories,
  readMaintenanceStateData,
  renderKustomizeSnapshot,
  sourceSupportsConsumeGuard, sourceSupportsPairAVerifier,
  verifyCoreOwnerUpgradeProjectsQuiesce,
  yieldSettledOwnerLease,
} from '../deploy-kustomize.mjs';
import {
  coreOwnerOperationId,
  DB_MAINTENANCE_TARGET,
  REVIEWED_PLAN_SHA256,
} from '../../azure/lib/db-maintenance.mjs';
import { componentImageRepository } from '../image-names.mjs';
import { run } from '../../azure/lib/exec.mjs';
import {
  parseProjectsConfigMigrationArgs,
  runProjectsConfigMigration,
} from '../../azure/lib/projects-config-migration.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
const realPostgresPlanJson = readFileSync(path.join(root, 'scripts', 'azure', 'lib', 'p1-postgres-plan.json'), 'utf8');
const realProgramCs = readFileSync(
  path.join(root, 'services', 'projects-config', 'Agentweaver.Projects.Config', 'Program.cs'),
  'utf8',
);
const sourceSha = 'a'.repeat(40);
const sourceTree = 'b'.repeat(40);
const digestFor = index => `sha256:${index.toString(16).padStart(64, '0')}`;

function checkoutState() {
  return [
    execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }),
    execFileSync('git', ['rev-parse', '--abbrev-ref', 'HEAD'], { cwd: root, encoding: 'utf8' }),
    execFileSync('git', ['status', '--porcelain=v1', '--untracked-files=no'],
      { cwd: root, encoding: 'utf8' }),
  ];
}

function setup({
  ancestor = true, mismatch, addFailure = false, cleanupFailure = false,
  registry = 'ghcr.io/sabbour', consumeGuardSupported = true, maintenanceState = {}, leaseHolder = undefined,
} = {}) {
  const testRoot = path.join(root, `.deploy-from-commit-test-${randomUUID()}`);
  const worktreePath = path.join(testRoot, 'source');
  mkdirSync(testRoot);
  const calls = [];
  let activeLeaseHolder = leaseHolder;
  const digests = Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
    [repository, digestFor(index + 1)]));
  const exec = (name, args, options = {}) => {
    calls.push({ name, args, cwd: options.cwd, input: options.input });
    if (name === 'git' && args[0] === 'fetch') return { status: 0, stdout: '', stderr: '' };
    if (name === 'git' && args[0] === 'merge-base') {
      return { status: ancestor ? 0 : 1, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse') {
      return { status: 0, stdout: `${sourceTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'cat-file' && args[1] === '-e') {
      return { status: consumeGuardSupported ? 0 : 1, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'show') {
      if (!consumeGuardSupported) return { status: 1, stdout: '', stderr: '' };
      if (args[1].endsWith(':scripts/azure/lib/p1-postgres-plan.json')) {
        return { status: 0, stdout: realPostgresPlanJson, stderr: '' };
      }
      if (args[1].endsWith(':services/projects-config/Agentweaver.Projects.Config/Program.cs')) {
        return { status: 0, stdout: realProgramCs, stderr: '' };
      }
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'kubectl') {
      if (args[0] === 'config' && args[1] === 'current-context') {
        return { status: 0, stdout: 'test-ctx\n', stderr: '' };
      }
      if (args[0] === 'config' && args[1] === 'view') {
        return { status: 0, stdout: 'https://test-cluster.example.com\n', stderr: '' };
      }
      if (args[0] === 'get' && args[1] === 'lease') {
        if (activeLeaseHolder) {
          if (args.includes('--output=jsonpath={.spec.holderIdentity}')) {
            return { status: 0, stdout: activeLeaseHolder, stderr: '' };
          }
          return {
            status: 0,
            stdout: JSON.stringify({
              metadata: { uid: 'lease-uid-1', resourceVersion: '1' },
              spec: { holderIdentity: activeLeaseHolder },
            }),
            stderr: '',
          };
        }
        return { status: 1, stdout: '', stderr: 'Error from server (NotFound): leases.coordination.k8s.io "p1-db-maintenance-lock" not found' };
      }
      if (args[0] === 'create' && args.includes('--filename')) {
        const doc = JSON.parse(options.input ?? '{}');
        if (doc.kind === 'Lease') {
          activeLeaseHolder = doc.spec?.holderIdentity;
          return { status: 0, stdout: 'lease.coordination.k8s.io/p1-db-maintenance-lock created', stderr: '' };
        }
      }
      if (args[0] === 'get' && args[1] === 'configmap' && args[2] === 'p1-db-maintenance-state') {
        return { status: 0, stdout: JSON.stringify({ kind: 'ConfigMap', data: maintenanceState }), stderr: '' };
      }
      if (args[0] === 'get' && (args[1] === 'jobs' || args[1] === 'pods')) {
        return { status: 0, stdout: JSON.stringify({ kind: 'List', items: [] }), stderr: '' };
      }
      if (args[0] === 'delete' && args[1] === '--raw') {
        const expectedPath = '/apis/coordination.k8s.io/v1/namespaces/agentweaver/leases/p1-db-maintenance-lock';
        if (args[2] !== expectedPath || !args.includes('--filename') || args[args.indexOf('--filename') + 1] !== '-' ||
            !args.includes('--context')) {
          return { status: 1, stdout: '', stderr: `unexpected raw delete ${args.join(' ')}` };
        }
        const body = JSON.parse(options.input ?? '{}');
        if (body.apiVersion !== 'v1' || body.kind !== 'DeleteOptions' ||
            body.preconditions?.uid !== 'lease-uid-1' ||
            body.preconditions?.resourceVersion !== '1') {
          return { status: 1, stdout: '', stderr: 'Conflict: UID or resourceVersion mismatch' };
        }
        activeLeaseHolder = undefined;
        return { status: 0, stdout: 'lease.coordination.k8s.io "p1-db-maintenance-lock" deleted', stderr: '' };
      }
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'add') {
      mkdirSync(worktreePath);
      if (addFailure) return { status: 1, stdout: '', stderr: 'simulated add failure' };
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'remove') {
      if (cleanupFailure) return { status: 1, stdout: '', stderr: 'simulated removal failure' };
      rmSync(worktreePath, { recursive: true, force: true });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'npm' && args[0] === 'ci') {
      assert.equal(options.cwd, worktreePath);
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'docker' && args[0] === 'buildx') {
      assert.equal(options.cwd, worktreePath);
      const repository = args[3].slice(`${registry}/`.length).split(':')[0];
      return { status: 0, stdout: `${digests[repository]}\n`, stderr: '' };
    }
    assert.fail(`unexpected ${name} ${args.join(' ')}`);
  };
  const verifiedImages = [];
  const verifyImage = async image => {
    verifiedImages.push(image);
    const repository = image.slice(`${registry}/`.length).split('@')[0];
    return {
      sourceSha: mismatch === 'sha' && repository === IMAGE_REPOSITORIES[0]
        ? 'c'.repeat(40) : sourceSha,
      sourceTree: mismatch === 'tree' && repository === IMAGE_REPOSITORIES[0]
        ? 'd'.repeat(40) : sourceTree,
    };
  };
  let deployment;
  const deployKustomize = async (options, overrides) => {
    deployment = {
      root: overrides.root,
      operatorRoot: overrides.operatorRoot,
      context: overrides.context,
      heldMaintenanceRunId: overrides.heldMaintenanceRunId,
      registry: options.registry,
      modelBindings: options.modelBindings,
      providerRemoval: options.providerRemoval,
      removeModelBindings: options.removeModelBindings,
      resourceGroup: options.resourceGroup,
      agentHostEgressAudit: options.agentHostEgressAudit,
      logAnalyticsWorkspaceId: options.logAnalyticsWorkspaceId,
      coreOwnerUpgrade: options.coreOwnerUpgrade,
      resumeCoreOwnerUpgrade: options.resumeCoreOwnerUpgrade,
      candidateSha: options.candidateSha,
      candidateTree: options.candidateTree,
      execute: options.execute,
      images: JSON.parse(readFileSync(options.imageManifest, 'utf8')).images,
    };
  };
  const deleteMaintenanceLease = async ({ context, apiPath, uid, resourceVersion }) => {
    assert.equal(context, 'test-ctx');
    assert.equal(apiPath, '/apis/coordination.k8s.io/v1/namespaces/agentweaver/leases/p1-db-maintenance-lock');
    if (uid !== 'lease-uid-1' || resourceVersion !== '1') {
      throw new Error('Conflict: UID or resourceVersion mismatch');
    }
    activeLeaseHolder = undefined;
  };
  return {
    testRoot, worktreePath, calls, digests, verifiedImages, exec, verifyImage,
    deployKustomize, deleteMaintenanceLease, get deployment() { return deployment; },
    get activeLeaseHolder() { return activeLeaseHolder; },
  };
}

function runDeploy(fixture, registry = 'ghcr.io/sabbour', registryAwareHelper = true,
  modelOptions = {}, modelAwareHelper = true, targetAwareHelper = true, auditAwareHelper = true,
  providerHostRequestAwareHelper = true, providerRateCardAwareHelper = true,
  consumeGuardAwareHelper = true, providerRemovalAwareHelper = true) {
  const auditMode = modelOptions.agentHostEgressAudit ??
    (modelOptions.projectsConfigOnly ? 'off' : 'allowed');
  return deployFromCommit({
    sourceSha,
    registry,
    ...(auditMode === 'off'
      ? {}
      : { logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee' }),
    ...modelOptions,
  }, {
    root,
    worktreePath: fixture.worktreePath,
    exec: fixture.exec,
    verifyImage: fixture.verifyImage,
    deployKustomize: fixture.deployKustomize,
    deleteMaintenanceLease: fixture.deleteMaintenanceLease,
    deployModule: {
      DEPLOY_KUSTOMIZE_REGISTRY_OPTION: registryAwareHelper,
      DEPLOY_KUSTOMIZE_MODEL_BINDINGS_OPTION: modelAwareHelper,
      DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: providerHostRequestAwareHelper,
      DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: providerRateCardAwareHelper,
      DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: providerRemovalAwareHelper,
      DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
      DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
      DEPLOY_KUSTOMIZE_TARGET_OPTION: targetAwareHelper,
      DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
      DEPLOY_KUSTOMIZE_AUDIT_OPTION: auditAwareHelper,
      DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION: true,
      DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: consumeGuardAwareHelper,
    },
  });
}

test('requires one lowercase full commit SHA and explicit execution', () => {
  assert.deepEqual(parseDeployFromCommitArgs([sourceSha, '--execute']), { sourceSha });
  assert.match(DEPLOY_FROM_COMMIT_USAGE,
    /^Usage: npm run azure:deploy-from-commit -- /);
  const scripts = JSON.parse(readFileSync(path.join(root, 'package.json'), 'utf8')).scripts;
  assert.equal(scripts['azure:deploy-from-commit'], 'node scripts/release/deploy-from-commit.mjs');
  assert.deepEqual(Object.keys(scripts).filter(name => name.endsWith('from-commit')),
    ['azure:deploy-from-commit']);
  for (const args of [
    ['A'.repeat(40), '--execute'],
    [`${sourceSha}0`, '--execute'],
    [sourceSha],
    [sourceSha, '--execute', '--execute'],
    [sourceSha, '--registry', 'bad', '--execute'],
    [sourceSha, '--registry', 'ghcr.io/sabbour', '--registry', 'agentweaverasabbour.azurecr.io', '--execute'],
  ]) {
    assert.throws(() => parseDeployFromCommitArgs(args), /Usage:|registry must/);
  }
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha, '--registry', 'agentweaverasabbour.azurecr.io', '--execute',
  ]), { sourceSha, registry: 'agentweaverasabbour.azurecr.io' });
  assert.deepEqual(parseDeployFromCommitArgs([sourceSha, '--core-owner-upgrade', '--dry-run']),
    { sourceSha, coreOwnerUpgrade: true, dryRun: true });
  assert.throws(() => parseDeployFromCommitArgs([sourceSha, '--dry-run']), /--dry-run is available only/);
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--core-owner-upgrade', '--projects-config-only', '--execute',
  ]), /cannot be used with --projects-config-only/);
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--resume-core-owner-upgrade', '--execute',
  ]), /requires --core-owner-upgrade/);
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha, '--core-owner-upgrade', '--resume-core-owner-upgrade', '--execute',
  ]), { sourceSha, coreOwnerUpgrade: true, resumeCoreOwnerUpgrade: true });
});

test('core owner upgrade pins candidate identity and executes through updated operator tools', async () => {
  const fixture = setup();
  try {
    await runDeploy(fixture, undefined, true, { coreOwnerUpgrade: true, dryRun: true,
      agentHostEgressAudit: 'off' });
    assert.equal(fixture.deployment.coreOwnerUpgrade, true);
    assert.equal(fixture.deployment.candidateSha, sourceSha);
    assert.equal(fixture.deployment.candidateTree, sourceTree);
    assert.equal(fixture.deployment.execute, false);
    assert.equal(fixture.deployment.root, fixture.worktreePath);
    assert.equal(fixture.deployment.operatorRoot, root);
    assert.equal(fixture.calls.some(call => call.name === 'git' && call.args[0] === 'worktree' &&
      call.args.includes(sourceSha)), true);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('core owner handoff restores the real candidate kustomization before maintenance clean check', async () => {
  const fixture = setup();
  mkdirSync(path.join(fixture.worktreePath, 'deploy', 'k8s'), { recursive: true });
  cpSync(path.join(root, 'deploy', 'k8s', 'kustomization.yaml'),
    path.join(fixture.worktreePath, 'deploy', 'k8s', 'kustomization.yaml'));
  execFileSync('git', ['init'], { cwd: fixture.worktreePath, stdio: 'ignore' });
  execFileSync('git', ['add', '.'], { cwd: fixture.worktreePath, stdio: 'ignore' });
  execFileSync('git', ['-c', 'user.name=test', '-c', 'user.email=test@example.invalid',
    'commit', '-m', 'fixture'], { cwd: fixture.worktreePath, stdio: 'ignore' });
  try {
    const kustomizationPath = path.join(fixture.worktreePath, 'deploy', 'k8s', 'kustomization.yaml');
    const original = readFileSync(kustomizationPath, 'utf8');
    const source = { images: IMAGE_REPOSITORIES.map(name => ({ name: `ghcr.io/sabbour/${name}` })) };
    const exec = (name, args, options) => {
      assert.equal(name, 'kubectl');
      assert.deepEqual(args.slice(0, 2), ['kustomize', path.join(fixture.worktreePath, 'deploy', 'k8s')]);
      assert.notEqual(readFileSync(kustomizationPath, 'utf8'), original);
      return { status: 0, stdout: 'apiVersion: v1\nkind: List\nitems: []\n', stderr: '' };
    };
    const digests = new Map(IMAGE_REPOSITORIES.map((name, index) => [name, digestFor(index + 1)]));
    const registries = new Map(IMAGE_REPOSITORIES.map(name => [name, 'ghcr.io/sabbour']));
    renderKustomizeSnapshot(exec, fixture.worktreePath, kustomizationPath, original, source,
      digests, registries, []);
    assert.equal(readFileSync(kustomizationPath, 'utf8'), original);
    assert.equal(execFileSync('git', ['status', '--porcelain'], {
      cwd: fixture.worktreePath, encoding: 'utf8',
    }), '');
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

function finalHandoffLease(holder, {
  uid = 'lease-uid-1',
  resourceVersion = '1',
  renewTime = '2026-12-05T10:00:00.000000Z',
} = {}) {
  return {
    metadata: { name: 'p1-db-maintenance-lock', uid, resourceVersion },
    spec: { holderIdentity: holder, leaseDurationSeconds: 3600, renewTime },
  };
}

test('core owner final handoff renews and fences the exclusive Lease with bounded commands', async () => {
  const calls = [];
  const holder = 'upgrade-final-holder';
  const now = Date.parse('2026-12-05T10:30:00.000Z');
  const exec = (name, args, options) => {
    calls.push({ name, args, options });
    if (name === 'kubectl' && args[0] === 'get' && args[1] === 'lease') {
      return { status: 0, stdout: JSON.stringify(finalHandoffLease(holder)), stderr: '' };
    }
    if (name === 'kubectl' && args[0] === 'patch' && args[1] === 'lease') {
      const patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      assert.deepEqual(patch.slice(0, 3), [
        { op: 'test', path: '/metadata/uid', value: 'lease-uid-1' },
        { op: 'test', path: '/metadata/resourceVersion', value: '1' },
        { op: 'test', path: '/spec/holderIdentity', value: holder },
      ]);
      assert.ok(patch.some(operation =>
        operation.op === 'replace' && operation.path === '/spec/leaseDurationSeconds' &&
        operation.value === 3600));
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          resourceVersion: '2',
          renewTime: patch.at(-1).value,
        })),
        stderr: '',
      };
    }
    return { status: 0, stdout: '', stderr: '' };
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  assert.equal(
    renewHeldMaintenanceLease(exec, 'target-context', root, holder, () => now),
    '2',
  );
  assert.equal(calls.length, 2);
  for (const call of calls) {
    assert.equal(call.options.timeout, 20_000);
    assert.ok(call.args.includes('--request-timeout=15s'));
  }
});

test('core owner final handoff adds a first renew timestamp from acquireTime', async () => {
  const holder = 'upgrade-final-holder';
  let patchOperation;
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'lease') {
      return {
        status: 0,
        stdout: JSON.stringify({
          metadata: { uid: 'lease-uid-1', resourceVersion: '1' },
          spec: {
            holderIdentity: holder,
            leaseDurationSeconds: 3600,
            acquireTime: '2026-12-05T10:00:00.000000Z',
          },
        }),
        stderr: '',
      };
    }
    patchOperation = JSON.parse(args[args.indexOf('--patch') + 1]).at(-1);
    return {
      status: 0,
      stdout: JSON.stringify(finalHandoffLease(holder, {
        resourceVersion: '2',
        renewTime: patchOperation.value,
      })),
      stderr: '',
    };
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  renewHeldMaintenanceLease(
    exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.000Z'),
  );
  assert.equal(patchOperation.op, 'add');
});

test('core owner final handoff samples the clock after the Lease read', async () => {
  const holder = 'upgrade-final-holder';
  let now = Date.parse('2026-12-05T10:59:59.000Z');
  let patches = 0;
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'lease') {
      now = Date.parse('2026-12-05T11:00:01.000Z');
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          renewTime: '2026-12-05T10:00:00.000000Z',
        })),
        stderr: '',
      };
    }
    patches += 1;
    assert.fail(`unexpected patch ${args.join(' ')}`);
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  assert.throws(
    () => renewHeldMaintenanceLease(exec, 'target-context', root, holder, () => now),
    /stage=read category=LEASE_EXPIRED attempt=1/,
  );
  assert.equal(patches, 0);
});

test('core owner final handoff rereads after conflict and uses a fresh Lease version', async () => {
  const holder = 'upgrade-final-holder';
  let resourceVersion = '1';
  let patches = 0;
  let reads = 0;
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'lease') {
      reads += 1;
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, { resourceVersion })),
        stderr: '',
      };
    }
    if (args[0] === 'patch' && args[1] === 'lease') {
      patches += 1;
      const patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      if (patches === 1) {
        resourceVersion = '2';
        return { status: 1, stdout: '', stderr: 'Error from server (Conflict): test failed' };
      }
      resourceVersion = '3';
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          resourceVersion,
          renewTime: patch.at(-1).value,
        })),
        stderr: '',
      };
    }
    assert.fail(`unexpected command ${args.join(' ')}`);
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  assert.equal(
    renewHeldMaintenanceLease(
      exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.000Z'),
    ),
    '3',
  );
  assert.equal(reads, 2);
  assert.equal(patches, 2);
});

test('core owner final handoff reconciles a lost write response before retrying in the same second', async () => {
  const holder = 'upgrade-final-holder';
  const renewTimes = [];
  let resourceVersion = '1';
  let patches = 0;
  let appliedRenewTime = '2026-12-05T10:00:00.000000Z';
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'lease') {
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          resourceVersion, renewTime: appliedRenewTime,
        })),
        stderr: '',
      };
    }
    if (args[0] === 'patch' && args[1] === 'lease') {
      patches += 1;
      const patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      renewTimes.push(patch.at(-1).value);
      appliedRenewTime = patch.at(-1).value;
      resourceVersion = String(Number(resourceVersion) + 1);
      if (patches === 1)
        return { status: null, stdout: '', stderr: 'connection reset before response arrived' };
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          resourceVersion, renewTime: appliedRenewTime,
        })),
        stderr: '',
      };
    }
    assert.fail(`unexpected command ${args.join(' ')}`);
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  assert.equal(
    renewHeldMaintenanceLease(
      exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.500Z'),
    ),
    '3',
  );
  assert.equal(patches, 2);
  assert.notEqual(renewTimes[0], renewTimes[1]);
});

test('core owner final handoff retries an empty response resource version as missing confirmation', async () => {
  const holder = 'upgrade-final-holder';
  let patches = 0;
  let reads = 0;
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'lease') {
      reads += 1;
      return { status: 0, stdout: JSON.stringify(finalHandoffLease(holder)), stderr: '' };
    }
    if (args[0] === 'patch' && args[1] === 'lease') {
      patches += 1;
      const patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      return {
        status: 0,
        stdout: JSON.stringify(finalHandoffLease(holder, {
          resourceVersion: patches === 1 ? '' : '2',
          renewTime: patch.at(-1).value,
        })),
        stderr: '',
      };
    }
    assert.fail(`unexpected command ${args.join(' ')}`);
  };
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  assert.equal(
    renewHeldMaintenanceLease(
      exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.000Z'),
    ),
    '2',
  );
  assert.equal(reads, 2);
  assert.equal(patches, 2);
});

test('core owner final handoff classifies Lease command failures safely', async () => {
  const holder = 'upgrade-final-holder';
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  const cases = [
    ['context deadline exceeded', 'TEMPORARY_FAILURE', 2],
    ['WSARecv: An existing connection was forcibly closed by the remote host', 'TEMPORARY_FAILURE', 2],
    ['Error from server (InternalError): failed to renew object', 'TEMPORARY_FAILURE', 2],
    ['{"reason":"InternalError","message":"API server failed"}', 'TEMPORARY_FAILURE', 2],
    ['connection reset: Error from server (Forbidden): access denied', 'ACCESS_DENIED', 1],
    ['context deadline exceeded: Error from server (BadRequest): invalid lease', 'INVALID_INPUT', 1],
  ];
  for (const [diagnostic, category, expectedReads] of cases) {
    let reads = 0;
    const exec = (_name, args) => {
      assert.equal(args[0], 'get');
      reads += 1;
      return { status: 1, stdout: '', stderr: diagnostic };
    };
    assert.throws(
      () => renewHeldMaintenanceLease(
        exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.000Z'),
      ),
      new RegExp(`stage=read category=${category}`),
      diagnostic,
    );
    assert.equal(reads, expectedReads, diagnostic);
  }
});

test('core owner final handoff rejects expired, replaced, denied, and invalid Leases without another write', async () => {
  const holder = 'upgrade-final-holder';
  const { renewHeldMaintenanceLease } = await import('../deploy-kustomize.mjs');
  for (const scenario of ['expired', 'replaced', 'denied', 'invalid']) {
    let reads = 0;
    let patches = 0;
    const exec = (_name, args) => {
      if (args[0] === 'get' && args[1] === 'lease') {
        reads += 1;
        if (scenario === 'denied')
          return { status: 1, stdout: '', stderr: 'Error from server (Forbidden): denied' };
        if (scenario === 'invalid')
          return { status: 1, stdout: '', stderr: 'Error from server (BadRequest): invalid resource' };
        return {
          status: 0,
          stdout: JSON.stringify(finalHandoffLease(holder, {
            uid: scenario === 'replaced' && reads === 2 ? 'replacement-uid' : 'lease-uid-1',
            renewTime: scenario === 'expired'
              ? '2026-12-05T08:00:00.000000Z'
              : '2026-12-05T10:00:00.000000Z',
          })),
          stderr: '',
        };
      }
      if (args[0] === 'patch' && args[1] === 'lease') {
        patches += 1;
        return { status: 1, stdout: '', stderr: 'Error from server (Conflict)' };
      }
      assert.fail(`unexpected command ${args.join(' ')}`);
    };
    const expression = scenario === 'expired' ? /stage=read category=LEASE_EXPIRED/ :
      scenario === 'denied' ? /stage=read category=ACCESS_DENIED/ :
        scenario === 'invalid' ? /stage=read category=INVALID_INPUT/ :
        /stage=read category=LEASE_REPLACED/;
    assert.throws(
      () => renewHeldMaintenanceLease(
        exec, 'target-context', root, holder, () => Date.parse('2026-12-05T10:30:00.000Z'),
      ),
      expression,
    );
    assert.equal(patches, scenario === 'replaced' ? 1 : 0);
  }
});

test('wrapper failure yields its settled owner Lease for an immediate exact retry', () => {
  const holder = 'upgrade-11111111111111111111-abcdef123456';
  const operationId = 'upgrade-11111111111111111111';
  const previousHolder = 'upgrade-11111111111111111111-123456abcdef';
  const now = 1_762_142_400_000;
  let resourceVersion = '42';
  let patch;
  const jobs = ['environment', 'orchestrator', 'events-and-sessions']
    .map(key => ({
      key,
      name: `${key}-migration-${operationId}`,
    }));
  const state = {
    kind: 'ConfigMap',
    data: {
      'ownerUpgrade.operationId': operationId,
      'ownerUpgrade.holder': holder,
      'ownerUpgrade.phase': 'owners-ready',
      ...Object.fromEntries(jobs.flatMap(job => [
        [`ownerUpgrade.job.${job.key}`, job.name],
        [`ownerUpgrade.completed.${job.key}`, 'true'],
      ])),
    },
  };
  const exec = (_name, args) => {
    if (args[0] === 'get' && args[1] === 'configmap') return {
      status: 0, stdout: JSON.stringify(state), stderr: '',
    };
    if (args[0] === 'get' && args[1] === 'lease') return {
      status: 0, stdout: JSON.stringify({
        metadata: { resourceVersion },
        spec: { holderIdentity: holder, leaseDurationSeconds: 3600 },
      }), stderr: '',
    };
    if (args[0] === 'get' && args[1] === 'jobs' && args.some(arg => arg.includes('db-maintenance-run='))) {
      return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'pods' && args.some(arg => arg.includes('db-maintenance-run='))) {
      return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'job') {
      return { status: 0, stdout: JSON.stringify({
        metadata: { name: args[2] },
        status: { conditions: [{ type: 'Complete', status: 'True' }] },
      }), stderr: '' };
    }
    if (args[0] === 'patch' && args[1] === 'lease') {
      patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      resourceVersion = '43';
      return { status: 0, stdout: '', stderr: '' };
    }
    return { status: 1, stdout: '', stderr: `unexpected ${args.join(' ')}` };
  };
  const yielded = yieldSettledOwnerLease(exec, 'target-context', root,
    { runId: holder, resourceVersion: '42', ownsLease: false }, {
      ownerUpgrade: { operationId, previousLeaseHolder: previousHolder },
    }, () => now);
  assert.equal(yielded, true);
  assert.deepEqual(patch.slice(0, 2), [
    { op: 'test', path: '/metadata/resourceVersion', value: '42' },
    { op: 'test', path: '/spec/holderIdentity', value: holder },
  ]);
  const renewTime = patch.find(operation => operation.path === '/spec/renewTime').value;
  assert.ok(now >= Date.parse(renewTime) + 3_600_000);
});

test('wrapper owner handoff fails closed for every old, operation, holder, and run label', () => {
  const holder = 'upgrade-11111111111111111111-abcdef123456';
  const operationId = 'upgrade-11111111111111111111';
  const previousHolder = 'upgrade-11111111111111111111-123456abcdef';
  const scopes = [operationId, holder, 'abcdef123456', previousHolder];
  for (const activeScope of scopes) {
    let patched = false;
    const exec = (_name, args) => {
      if (args[0] === 'get' && args[1] === 'configmap') return {
        status: 0, stdout: JSON.stringify({ data: {
          'ownerUpgrade.operationId': operationId,
          'ownerUpgrade.holder': holder,
          'ownerUpgrade.phase': 'owners-ready',
          'ownerUpgrade.job.environment': `environment-migration-${operationId}`,
          'ownerUpgrade.completed.environment': 'true',
          'ownerUpgrade.job.orchestrator': `orchestrator-migration-${operationId}`,
          'ownerUpgrade.completed.orchestrator': 'true',
          'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${operationId}`,
          'ownerUpgrade.completed.events-and-sessions': 'true',
        } }), stderr: '',
      };
      if (args[0] === 'get' && args[1] === 'lease') return {
        status: 0, stdout: JSON.stringify({
          metadata: { resourceVersion: '42' },
          spec: { holderIdentity: holder, leaseDurationSeconds: 3600 },
        }), stderr: '',
      };
      if (args[0] === 'get' && ['jobs', 'pods'].includes(args[1])) {
        const selected = args.find(arg => arg.startsWith('--selector'))?.split('=')[1];
        const selectorValue = selected ?? args.find(arg =>
          arg.includes('agentweaver.io/db-maintenance-run='))?.split('=')[1];
        return { status: 0, stdout: JSON.stringify({
          items: args[1] === 'pods' && selectorValue === activeScope
            ? [{ metadata: { name: 'active' }, status: { phase: 'Running' } }]
            : [],
        }), stderr: '' };
      }
      if (args[0] === 'get' && args[1] === 'job') return {
        status: 0, stdout: JSON.stringify({
          status: { conditions: [{ type: 'Complete', status: 'True' }] },
        }), stderr: '',
      };
      if (args[0] === 'patch' && args[1] === 'lease') patched = true;
      return { status: 0, stdout: '', stderr: '' };
    };
    assert.equal(yieldSettledOwnerLease(exec, 'target-context', root,
      { runId: holder, resourceVersion: '42' }, {
        ownerUpgrade: { operationId, previousLeaseHolder: previousHolder },
      }, () => 1_762_142_400_000), false, activeScope);
    assert.equal(patched, false, activeScope);
  }
});

test('wrapper owner handoff retains timeout on malformed, missing, or failed evidence and patch', () => {
  for (const scenario of ['malformed-lease', 'null-state', 'items-null', 'job-invalid', 'patch-failed']) {
    let patched = false;
    const holder = 'upgrade-11111111111111111111-abcdef123456';
    const operationId = 'upgrade-11111111111111111111';
    const validState = { data: {
      'ownerUpgrade.operationId': operationId,
      'ownerUpgrade.holder': holder,
      'ownerUpgrade.phase': 'owners-ready',
      'ownerUpgrade.job.environment': `environment-migration-${operationId}`,
      'ownerUpgrade.completed.environment': 'true',
      'ownerUpgrade.job.orchestrator': `orchestrator-migration-${operationId}`,
      'ownerUpgrade.completed.orchestrator': 'true',
      'ownerUpgrade.job.events-and-sessions': `events-and-sessions-migration-${operationId}`,
      'ownerUpgrade.completed.events-and-sessions': 'true',
    } };
    const exec = (_name, args) => {
      if (args[0] === 'get' && args[1] === 'lease') return scenario === 'malformed-lease'
        ? { status: 0, stdout: '{', stderr: '' }
        : { status: 0, stdout: JSON.stringify({
          metadata: { resourceVersion: '42' },
          spec: { holderIdentity: holder, leaseDurationSeconds: 3600 },
        }), stderr: '' };
      if (args[0] === 'get' && args[1] === 'configmap') return {
        status: 0,
        stdout: scenario === 'null-state' ? 'null' : JSON.stringify(validState),
        stderr: '',
      };
      if (args[0] === 'get' && ['jobs', 'pods'].includes(args[1])) return {
        status: 0,
        stdout: JSON.stringify({ items: scenario === 'items-null' ? null : [] }),
        stderr: '',
      };
      if (args[0] === 'get' && args[1] === 'job') return scenario === 'job-invalid'
        ? { status: 0, stdout: '{"status":null}', stderr: '' }
        : { status: 0, stdout: JSON.stringify({
          status: { conditions: [{ type: 'Complete', status: 'True' }] },
        }), stderr: '' };
      if (args[0] === 'patch' && args[1] === 'lease') {
        patched = true;
        return { status: scenario === 'patch-failed' ? 1 : 0, stdout: '', stderr: 'patch failed' };
      }
      return { status: 1, stdout: '', stderr: 'unexpected' };
    };
    assert.equal(yieldSettledOwnerLease(exec, 'target-context', root,
      { runId: holder, resourceVersion: '42' }, { ownerUpgrade: { operationId } },
      () => 1_762_142_400_000), false, scenario);
    assert.equal(patched, scenario === 'patch-failed', scenario);
  }
});

test('core owner final handoff preserves stock migrations but skips the three settled owner Jobs', () => {
  assert.deepEqual(finalMigrationRepositories(IMAGE_REPOSITORIES, false), IMAGE_REPOSITORIES);
  assert.deepEqual(finalMigrationRepositories(IMAGE_REPOSITORIES, true),
    IMAGE_REPOSITORIES.filter(repository => ![
      'agentweaver.environment', 'agentweaver.orchestrator', 'agentweaver.eventsandsessions',
    ].includes(repository)));
});

test('core owner preflight excludes replaced immutable maps from apply and checks unique create admission', () => {
  const map = name => ({ apiVersion: 'v1', kind: 'ConfigMap',
    metadata: { name }, immutable: true, data: {} });
  const deployment = { apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'environment' } };
  const result = coreOwnerUpgradeAdmissionResources(
    { apiVersion: 'v1', kind: 'List', items: [deployment, map('agenthost-runtime-v1'),
      map('environment-runtime-config'), map('orchestrator-runtime-config'),
      map('projects-config-runtime-config'), map('other-runtime-config')] },
    [map('agenthost-runtime-v1'), map('environment-runtime-config'), map('orchestrator-runtime-config')],
    new Set(['projects-config-runtime-config']));
  assert.deepEqual(result.admissionWorkloads.items.map(item => item.metadata.name),
    ['environment', 'other-runtime-config']);
  assert.deepEqual(result.configMapCreates.map(item => item.metadata.name),
    ['agenthost-runtime-v1-admission-check', 'environment-runtime-config-admission-check',
      'orchestrator-runtime-config-admission-check', 'projects-config-runtime-config-admission-check']);
  assert.ok(result.configMapCreates.every(item => item.immutable === true));
});

test('core owner upgrade rejects non-GHCR before target work', async () => {
  const fixture = setup({ registry: 'agentweaverasabbour.azurecr.io' });
  try {
    await assert.rejects(runDeploy(fixture, 'agentweaverasabbour.azurecr.io', true,
      { coreOwnerUpgrade: true, agentHostEgressAudit: 'off' }),
    /supports only the default GHCR registry/);
    assert.equal(fixture.calls.length, 0);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('core owner preflight accepts an unchanged Projects map while keeping quiesce permissions', () => {
  const calls = [];
  const exec = (_command, args) => {
    calls.push(args);
    return { status: 0, stdout: 'yes\n', stderr: '' };
  };
  verifyCoreOwnerUpgradeProjectsQuiesce(exec, 'target-context', root, {
    kind: 'Deployment',
    metadata: { name: 'projects-config' },
    spec: {
      replicas: 1,
      template: { spec: { containers: [{ image: 'ghcr.io/sabbour/agentweaver.projects.config:old' }] } },
    },
  }, { metadata: { name: 'identity-broker' } });
  assert.deepEqual(calls.map(args => args.slice(2, 5)), [
    ['update', 'deployments.apps/identity-broker', '--subresource=scale'],
    ['patch', 'deployments.apps/identity-broker', '--subresource=scale'],
    ['update', 'deployments.apps/projects-config', '--subresource=scale'],
    ['patch', 'deployments.apps/projects-config', '--subresource=scale'],
    ['list', 'pods', '--context'],
  ]);
  const denied = (_command, args) => ({
    status: 0, stdout: args[2] === 'update' ? 'no\n' : 'yes\n', stderr: '',
  });
  assert.throws(() => verifyCoreOwnerUpgradeProjectsQuiesce(
    denied, 'target-context', root, { metadata: { name: 'projects-config' } }),
  /cannot update deployments\.apps\/projects-config --subresource=scale/);
});

test('core owner resume hashes persisted scales instead of live zero replicas', () => {
  const live = { environment: 0, orchestrator: 0, 'events-and-sessions': 0 };
  const state = {
    'ownerUpgrade.candidateSha': sourceSha,
    'ownerUpgrade.candidateTree': sourceTree,
    'ownerUpgrade.phase': 'owners-ready',
    'ownerUpgrade.deployment.environment.replicas': '2',
    'ownerUpgrade.deployment.orchestrator.replicas': '3',
    'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
  };
  assert.deepEqual(coreOwnerDesiredReplicas(live, state, sourceSha, sourceTree),
    { environment: 2, orchestrator: 3, 'events-and-sessions': 1 });
  assert.deepEqual(coreOwnerDesiredReplicas(live, { ...state, 'ownerUpgrade.phase': 'closed' },
    sourceSha, sourceTree), live);
});

test('settled successor resume CLI parses, enforces mutual exclusion, verifies original worktree and images', async () => {
  const originalSha = '3'.repeat(40);
  const originalTree = '4'.repeat(40);
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha, '--core-owner-upgrade', '--resume-core-owner-upgrade-from', originalSha, '--dry-run',
  ]), {
    sourceSha,
    coreOwnerUpgrade: true,
    resumeCoreOwnerUpgradeFrom: originalSha,
    dryRun: true,
  });
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--resume-core-owner-upgrade-from', originalSha, '--execute',
  ]), /requires --core-owner-upgrade/);
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--core-owner-upgrade', '--resume-core-owner-upgrade',
    '--resume-core-owner-upgrade-from', originalSha, '--execute',
  ]), /cannot be used with --resume-core-owner-upgrade/);
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--core-owner-upgrade', '--resume-core-owner-upgrade-from', 'not-a-sha', '--execute',
  ]), /Usage:/);

  const fixture = setup();
  const originalWorktreePath = path.join(fixture.testRoot, 'original-source');
  const originalDigests = Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
    [repository, digestFor(index + 101)]));
  let originalMismatch = false;
  let ancestorOk = true;
  const exec = (name, args, options = {}) => {
    if (name === 'git' && args[0] === 'merge-base' && args[2] === originalSha) {
      return { status: ancestorOk ? 0 : 1, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse' && args[2] === `${originalSha}^{tree}`) {
      return { status: 0, stdout: `${originalTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'add' && args[3] === originalWorktreePath) {
      mkdirSync(originalWorktreePath);
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'remove' && args[3] === originalWorktreePath) {
      rmSync(originalWorktreePath, { recursive: true, force: true });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'docker' && args[0] === 'buildx' && args[3].endsWith(`:sha-${originalSha}`)) {
      const repository = args[3].slice('ghcr.io/sabbour/'.length).split(':')[0];
      return { status: 0, stdout: `${originalDigests[repository]}\n`, stderr: '' };
    }
    return fixture.exec(name, args, options);
  };
  const verifyImage = async image => {
    const repository = image.slice('ghcr.io/sabbour/'.length).split('@')[0];
    const digest = image.slice(image.indexOf('@') + 1);
    if (digest === originalDigests[repository]) {
      return {
        sourceSha: originalMismatch && repository === IMAGE_REPOSITORIES[0] ? 'f'.repeat(40) : originalSha,
        sourceTree: originalTree,
      };
    }
    return fixture.verifyImage(image);
  };
  let capturedOptions;
  const deployKustomize = async (options, overrides) => {
    capturedOptions = options;
    return fixture.deployKustomize(options, overrides);
  };
  const deployModule = {
    DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
    DEPLOY_KUSTOMIZE_MODEL_BINDINGS_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
    DEPLOY_KUSTOMIZE_TARGET_OPTION: true,
    DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
    DEPLOY_KUSTOMIZE_AUDIT_OPTION: true,
    DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION: true,
    DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
  };
  try {
    await assert.rejects(deployFromCommit({
      sourceSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: sourceSha,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, { root, worktreePath: fixture.worktreePath, originalWorktreePath, exec, verifyImage, deployKustomize, deployModule }),
    /requires a successor commit different from the original commit/);

    ancestorOk = false;
    await assert.rejects(deployFromCommit({
      sourceSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, { root, worktreePath: fixture.worktreePath, originalWorktreePath, exec, verifyImage, deployKustomize, deployModule }),
    /ancestor|descend/);
    ancestorOk = true;

    originalMismatch = true;
    await assert.rejects(deployFromCommit({
      sourceSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, { root, worktreePath: fixture.worktreePath, originalWorktreePath, exec, verifyImage, deployKustomize, deployModule }),
    /Original image/);
    assert.equal(existsSync(originalWorktreePath), false);
    assert.equal(existsSync(fixture.worktreePath), false);
    originalMismatch = false;

    await deployFromCommit({
      sourceSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, { root, worktreePath: fixture.worktreePath, originalWorktreePath, exec, verifyImage, deployKustomize, deployModule });
    assert.equal(capturedOptions.resumeCoreOwnerUpgradeFrom, originalSha);
    assert.equal(capturedOptions.originalSha, originalSha);
    assert.equal(capturedOptions.originalTree, originalTree);
    assert.equal(capturedOptions.originalRoot, originalWorktreePath);
    assert.equal(existsSync(originalWorktreePath), false);
    assert.equal(existsSync(fixture.worktreePath), false);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('compareCoreOwnerUpgradeSuccessorSettings allows verified image and image-derived substitutions only', () => {
  const origDigests = new Map(IMAGE_REPOSITORIES.map((repo, i) => [repo, digestFor(i + 1)]));
  const succDigests = new Map(IMAGE_REPOSITORIES.map((repo, i) => [repo, digestFor(i + 51)]));
  const registries = new Map(IMAGE_REPOSITORIES.map(repo => [repo, 'ghcr.io/sabbour']));
  const origTuple = {
    digest: origDigests.get('agentweaver-agenthost'),
    platform: 'linux/amd64',
    compressedPullBytes: 1000,
    image: `ghcr.io/sabbour/agentweaver-agenthost@${origDigests.get('agentweaver-agenthost')}`,
  };
  const succTuple = {
    digest: succDigests.get('agentweaver-agenthost'),
    platform: 'linux/amd64',
    compressedPullBytes: 2000,
    image: `ghcr.io/sabbour/agentweaver-agenthost@${succDigests.get('agentweaver-agenthost')}`,
  };
  const makeResources = (digests, tuple, extraEnv = [], brokerExtra = {}) => [
    {
      apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'environment' },
      spec: {
        replicas: 2,
        template: {
          spec: {
            containers: [{
              name: 'environment',
              image: `ghcr.io/sabbour/agentweaver.environment@${digests.get('agentweaver.environment')}`,
              env: [
                { name: 'Environment__Sandbox__AgentSandbox__ContainerImage', value: tuple.image },
                { name: 'Environment__Sandbox__AgentSandbox__ContainerImagePlatform', value: tuple.platform },
                { name: 'Environment__Sandbox__AgentSandbox__ContainerImageCompressedPullBytes', value: String(tuple.compressedPullBytes) },
                ...extraEnv,
              ],
            }],
          },
        },
      },
    },
    {
      apiVersion: 'v1', kind: 'ConfigMap', metadata: { name: 'agenthost-runtime-v1' }, immutable: true,
      data: {
        'appsettings.json': JSON.stringify({
          AgentHost: { Image: { Digest: tuple.digest, Platform: tuple.platform, CompressedPullBytes: tuple.compressedPullBytes } },
        }, null, 2),
      },
    },
    {
      apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'identity-broker' },
      spec: {
        replicas: 1,
        template: {
          spec: {
            containers: [{
              name: 'identity-broker',
              image: `ghcr.io/sabbour/agentweaver.identity.broker@${digests.get('agentweaver.identity.broker')}`,
              ...brokerExtra,
            }],
          },
        },
      },
    },
  ];

  assert.doesNotThrow(() => compareCoreOwnerUpgradeSuccessorSettings({
    originalResources: makeResources(origDigests, origTuple),
    successorResources: makeResources(succDigests, succTuple),
    originalDigests: origDigests,
    originalRegistries: registries,
    originalAgentHostTuple: origTuple,
    successorDigests: succDigests,
    successorRegistries: registries,
    successorAgentHostTuple: succTuple,
  }));

  assert.throws(() => compareCoreOwnerUpgradeSuccessorSettings({
    originalResources: makeResources(origDigests, origTuple),
    successorResources: makeResources(succDigests, succTuple, [{ name: 'EXTRA', value: '1' }]),
    originalDigests: origDigests,
    originalRegistries: registries,
    originalAgentHostTuple: origTuple,
    successorDigests: succDigests,
    successorRegistries: registries,
    successorAgentHostTuple: succTuple,
  }), /Deployment\/environment/);

  assert.throws(() => compareCoreOwnerUpgradeSuccessorSettings({
    originalResources: makeResources(origDigests, origTuple),
    successorResources: makeResources(succDigests, succTuple, [], { env: [{ name: 'BROKER_DRIFT', value: 'true' }] }),
    originalDigests: origDigests,
    originalRegistries: registries,
    originalAgentHostTuple: origTuple,
    successorDigests: succDigests,
    successorRegistries: registries,
    successorAgentHostTuple: succTuple,
  }), /Deployment\/identity-broker/);
});

test('computeSuccessorFinalSpecSha256 stabilizes Projects replicas on retry and binds effective Broker provider map', () => {
  const makeWorkloads = projectsReplicas => ({
    apiVersion: 'v1',
    kind: 'List',
    items: [
      { apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'projects-config' }, spec: { replicas: projectsReplicas } },
      { apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'environment' }, spec: { replicas: 2 } },
    ],
  });
  const brokerDeployment = { apiVersion: 'apps/v1', kind: 'Deployment', metadata: { name: 'identity-broker' }, spec: { replicas: 1 } };
  const brokerRuntimeConfig = { apiVersion: 'v1', kind: 'ConfigMap', metadata: { name: 'identity-broker-runtime-config-v4' }, data: {} };

  const initialHash = computeSuccessorFinalSpecSha256({
    workloads: makeWorkloads(1),
    renderedProjectsConfigReplicas: 1,
    brokerDeployment,
    brokerRuntimeConfig,
    providerSetup: { configMap: 'identity-broker-runtime-config-v4-aaa' },
  });
  const retryHashWithRestoredScale = computeSuccessorFinalSpecSha256({
    workloads: makeWorkloads(0),
    renderedProjectsConfigReplicas: 1,
    brokerDeployment,
    brokerRuntimeConfig,
    providerSetup: { configMap: 'identity-broker-runtime-config-v4-aaa' },
  });
  assert.equal(retryHashWithRestoredScale, initialHash);

  const driftedBrokerHash = computeSuccessorFinalSpecSha256({
    workloads: makeWorkloads(0),
    renderedProjectsConfigReplicas: 1,
    brokerDeployment,
    brokerRuntimeConfig,
    providerSetup: { configMap: 'identity-broker-runtime-config-v4-bbb' },
  });
  assert.notEqual(driftedBrokerHash, initialHash);
});

test('core owner candidate hash uses rendered Projects replicas instead of live recovery scale', () => {
  const workloads = replicas => ({
    apiVersion: 'v1',
    kind: 'List',
    items: [{
      apiVersion: 'apps/v1', kind: 'Deployment',
      metadata: { name: 'projects-config' }, spec: { replicas },
    }],
  });
  assert.equal(
    computeCoreOwnerCandidateSpecSha256(workloads(3), 1),
    computeCoreOwnerCandidateSpecSha256(workloads(0), 1),
  );
  assert.notEqual(
    computeCoreOwnerCandidateSpecSha256(workloads(3), 1),
    computeCoreOwnerCandidateSpecSha256(workloads(3), 2),
  );
});

test('passes an absolute model bindings file and named removals to the exact-source helper', async () => {
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha, '--model-bindings', 'bindings.json', '--remove-model-binding', 'old', '--execute',
  ]), { sourceSha, modelBindings: path.resolve('bindings.json'), removeModelBindings: ['old'] });
  for (const args of [
    [sourceSha, '--model-bindings', '--execute'],
    [sourceSha, '--model-bindings', 'a.json', '--model-bindings', 'b.json', '--execute'],
    [sourceSha, '--remove-model-binding', 'old', '--remove-model-binding', 'old', '--execute'],
  ]) {
    assert.throws(() => parseDeployFromCommitArgs(args), /Usage:/);
  }

  const fixture = setup();
  const bindings = path.join(fixture.testRoot, 'bindings.json');
  writeFileSync(bindings, '{}');
  try {
    await runDeploy(fixture, undefined, true, { modelBindings: bindings, removeModelBindings: ['old'] });
    assert.equal(fixture.deployment.modelBindings, bindings);
    assert.deepEqual(fixture.deployment.removeModelBindings, ['old']);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('passes a registered separate target and rejects it for an older Kustomize helper', async () => {
  assert.deepEqual(parseDeployFromCommitArgs([sourceSha, '--resource-group', 'awwus2np01', '--execute']),
    { sourceSha, resourceGroup: 'awwus2np01' });
  assert.deepEqual(parseDeployFromCommitArgs([sourceSha, '--resource-group', 'agentweaver', '--execute']),
    { sourceSha });
  for (const args of [
    [sourceSha, '--resource-group', 'unknown', '--execute'],
    [sourceSha, '--resource-group', '--execute'],
    [sourceSha, '--resource-group', 'awwus2np01', '--resource-group', 'awwus2np01', '--execute'],
  ]) {
    assert.throws(() => parseDeployFromCommitArgs(args), /Usage:/);
  }
  const awwusExec = base => (name, args, options) => {
    if (name === 'kubectl' && args[0] === 'config' && args[1] === 'view') {
      return { status: 0, stdout: 'https://awwus2np01-aks-88n4s6n7.hcp.westus2.azmk8s.io:443\n', stderr: '' };
    }
    return base.exec(name, args, options);
  };
  const fixture = setup();
  try {
    await runDeploy({ ...fixture, exec: awwusExec(fixture) }, undefined, true, { resourceGroup: 'awwus2np01' });
    assert.equal(fixture.deployment.resourceGroup, 'awwus2np01');
    const older = setup();
    try {
      await assert.rejects(runDeploy({ ...older, exec: awwusExec(older) }, undefined, true, { resourceGroup: 'awwus2np01' }, true, false),
        /predates install target selection/);
      assert.equal(older.deployment, undefined);
    } finally {
      rmSync(older.testRoot, { recursive: true, force: true });
    }
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('validates and forwards AgentHost egress audit mode to the exact-source helper', async () => {
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha, '--agenthost-egress-audit', 'denied', '--execute',
  ]), { sourceSha, agentHostEgressAudit: 'denied' });
  assert.deepEqual(parseDeployFromCommitArgs([
    sourceSha,
    '--log-analytics-workspace-id', 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
    '--execute',
  ]), {
    sourceSha,
    logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
  });
  assert.throws(() => parseDeployFromCommitArgs([
    sourceSha, '--log-analytics-workspace-id', 'not-a-guid', '--execute',
  ]), /workspace customer ID|Usage:/);
  await assert.rejects(
    deployFromCommit({ sourceSha }),
    /log-analytics-workspace-id is required/);
  for (const args of [
    [sourceSha, '--agenthost-egress-audit', 'all', '--execute'],
    [sourceSha, '--agenthost-egress-audit', '--execute'],
    [sourceSha, '--agenthost-egress-audit', 'off', '--agenthost-egress-audit', 'allowed', '--execute'],
  ]) {
    assert.throws(() => parseDeployFromCommitArgs(args), /AgentHost egress audit|Usage:/);
  }

  const invalid = setup();
  try {
    await assert.rejects(runDeploy(invalid, undefined, true, { agentHostEgressAudit: 'all' }),
      /AgentHost egress audit must be off, allowed, or denied/);
    assert.equal(invalid.calls.length, 0);
  } finally {
    rmSync(invalid.testRoot, { recursive: true, force: true });
  }

  const fixture = setup();
  try {
    await runDeploy(fixture, undefined, true, {
      agentHostEgressAudit: 'denied',
      logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
    });
    assert.equal(fixture.deployment.agentHostEgressAudit, 'denied');
    assert.equal(
      fixture.deployment.logAnalyticsWorkspaceId,
      'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee');
    const older = setup();
    try {
      await assert.rejects(runDeploy(older, undefined, true, { agentHostEgressAudit: 'allowed' },
        true, true, false), /predates AgentHost egress audit support/);
      assert.equal(older.deployment, undefined);
    } finally {
      rmSync(older.testRoot, { recursive: true, force: true });
    }
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('rejects model binding options when the selected source has an older Kustomize helper', async () => {
  const fixture = setup();
  try {
    await assert.rejects(runDeploy(fixture, undefined, true, { removeModelBindings: ['old'] }, false),
      /predates the Kustomize model binding options/);
    assert.equal(fixture.deployment, undefined);
    await assert.rejects(runDeploy(fixture, undefined, true,
      { modelBindings: path.join(fixture.testRoot, 'missing.json') }), /model bindings file does not exist/);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('fetches v1, verifies all image labels, passes only digests, and leaves the caller checkout unchanged', async () => {
  const before = checkoutState();
  const fixture = setup();
  try {
    await runDeploy(fixture);
    assert.equal(fixture.verifiedImages.length, 10);
    assert.deepEqual(fixture.verifiedImages, IMAGE_REPOSITORIES.map((repository, index) =>
      `ghcr.io/sabbour/${repository}@${fixture.digests[repository]}`));
    assert.deepEqual(Object.keys(fixture.deployment.images), IMAGE_REPOSITORIES);
    assert.deepEqual(fixture.deployment.images, fixture.digests);
    assert.equal(fixture.deployment.root, fixture.worktreePath);
    assert.equal(fixture.deployment.agentHostEgressAudit, 'allowed');
    assert.ok(fixture.calls.findIndex(({ name, args }) => name === 'npm' && args[0] === 'ci') <
      fixture.calls.findIndex(({ name }) => name === 'docker'));
    assert.deepEqual(fixture.calls.find(({ name, args }) => name === 'git' && args[0] === 'fetch').args,
      ['fetch', '--no-tags', 'origin', '+refs/heads/v1:refs/remotes/origin/v1']);
    assert.deepEqual(fixture.calls.find(({ name, args }) => name === 'git' && args[0] === 'worktree' &&
      args[1] === 'add').args.slice(2), ['--detach', fixture.worktreePath, sourceSha]);
    assert.equal(fixture.calls.some(({ name, args }) =>
      name === 'git' && ['checkout', 'switch', 'reset'].includes(args[0])), false);
    assert.equal(fixture.calls.find(({ name, args }) => name === 'git' && args[0] === 'fetch').cwd, root);
    assert.equal(fixture.calls.find(({ name, args }) => name === 'git' && args[0] === 'worktree' &&
      args[1] === 'remove').args[2], '--force');
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
  assert.deepEqual(checkoutState(), before);
});

test('selects ACR images and passes the registry to the exact-source helper', async () => {
  const registry = 'agentweaverasabbour.azurecr.io';
  const fixture = setup({ registry });
  try {
    await runDeploy(fixture, registry);
    assert.deepEqual(fixture.verifiedImages, IMAGE_REPOSITORIES.map(repository =>
      `${registry}/${repository}@${fixture.digests[repository]}`));
    assert.equal(fixture.deployment.registry, registry);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('rejects ACR deployment when the selected source has an older Kustomize helper', async () => {
  const registry = 'agentweaverasabbour.azurecr.io';
  const fixture = setup({ registry });
  try {
    await assert.rejects(runDeploy(fixture, registry, false),
      /predates registry-aware Kustomize deployment/);
    assert.equal(fixture.deployment, undefined);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('rejects a commit outside origin/v1 before creating a worktree', async () => {
  const fixture = setup({ ancestor: false });
  try {
    await assert.rejects(runDeploy(fixture), /must be an ancestor of the current origin\/v1/);
    assert.equal(fixture.calls.some(({ args }) => args[0] === 'worktree'), false);
    assert.equal(fixture.calls.some(({ name }) => name === 'npm'), false);
    assert.equal(fixture.deployment, undefined);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('removes a partially created worktree when git worktree add fails', async () => {
  const fixture = setup({ addFailure: true });
  try {
    await assert.rejects(runDeploy(fixture), /simulated add failure/);
    assert.equal(fixture.calls.some(({ args }) => args[0] === 'worktree' &&
      args[1] === 'remove'), true);
    assert.equal(existsSync(fixture.worktreePath), false);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('rejects an image with a different source SHA or source tree and removes the worktree', async t => {
  for (const mismatch of ['sha', 'tree']) {
    await t.test(mismatch, async () => {
      const fixture = setup({ mismatch });
      try {
        await assert.rejects(runDeploy(fixture), /does not match source/);
        assert.equal(fixture.deployment, undefined);
        assert.equal(fixture.calls.some(({ args }) => args[0] === 'worktree' &&
          args[1] === 'remove'), true);
        assert.equal(fixture.verifiedImages.length, 1);
      } finally {
        rmSync(fixture.testRoot, { recursive: true, force: true });
      }
    });
  }
});

test('reports failed worktree cleanup and leaves the directory in place', async () => {
  const fixture = setup({ cleanupFailure: true });
  try {
    await assert.rejects(runDeploy(fixture), error =>
      error.message.includes('Could not remove temporary worktree') &&
      error.message.includes('simulated removal failure') &&
      error.message.includes(fixture.worktreePath));
    assert.equal(fixture.deployment.root, fixture.worktreePath);
    assert.equal(fixture.calls.some(({ args }) => args[0] === 'worktree' &&
      args[1] === 'remove'), true);
    assert.equal(fixture.calls.some(({ name, args }) =>
      name === 'rm' || name === 'rmdir' || args[0] === 'clean'), false);
    assert.equal(existsSync(fixture.worktreePath), true);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('protects an already enabled provider host-request channel before invoking an older deployer even without flag', async () => {
  const setupWithKubectl = ({ liveEnabled = false, apiServer = 'https://default.example:443' } = {}) => {
    const base = setup();
    const baseExec = base.exec;
    base.exec = (name, args, options = {}) => {
      if (name === 'kubectl') {
        base.calls.push({ name, args, cwd: options.cwd });
        if (args[0] === 'config' && args[1] === 'current-context') {
          return { status: 0, stdout: 'test-ctx\n', stderr: '' };
        }
        if (args[0] === 'config' && args[1] === 'view') {
          return { status: 0, stdout: `${apiServer}\n`, stderr: '' };
        }
        if (args[0] === 'get' && args[1] === 'configmap') {
          const cmName = args[2];
          if (liveEnabled && cmName === 'projects-config-runtime-config') {
            return {
              status: 0,
              stdout: JSON.stringify({
                kind: 'ConfigMap',
                metadata: { name: cmName, namespace: 'agentweaver' },
                data: { ProjectsConfig__ProviderHostRequest__Tls__ListenerPort: '8444' },
              }),
              stderr: '',
            };
          }
          return { status: 0, stdout: '', stderr: '' };
        }
      }
      return baseExec(name, args, options);
    };
    return base;
  };

  const enabled = setupWithKubectl({ liveEnabled: true });
  try {
    await assert.rejects(
      runDeploy(enabled, undefined, true, {}, true, true, true, false),
      /live cluster has the private provider host-request channel enabled/);
    assert.equal(enabled.deployment, undefined);
  } finally {
    rmSync(enabled.testRoot, { recursive: true, force: true });
  }

  // Verify --provider-removal forwarding and older-deployer protection when live removal is enabled.
  const removalForward = setupWithKubectl({ liveEnabled: false });
  const removalFile = path.join(removalForward.testRoot, 'removal.json');
  writeFileSync(removalFile, '{"kind":"agentweaver.provider-removal-overlay","schemaVersion":1}');
  try {
    await runDeploy(removalForward, undefined, true, { providerRemoval: removalFile }, true, true, true, false);
    assert.equal(removalForward.deployment.providerRemoval, removalFile);
  } finally {
    rmSync(removalForward.testRoot, { recursive: true, force: true });
  }

  const removalOlder = setupWithKubectl({ liveEnabled: false });
  const origRemovalExec = removalOlder.exec;
  removalOlder.exec = (name, args, options = {}) => {
    if (name === 'kubectl' && args[0] === 'get' && args[1] === 'configmap' && args[2] === 'projects-config-runtime-config') {
      return {
        status: 0,
        stdout: JSON.stringify({
          kind: 'ConfigMap',
          metadata: { name: 'projects-config-runtime-config', namespace: 'agentweaver' },
          data: { ProjectsConfig__ProviderRemovalAcceptanceEnabled: 'true' },
        }),
        stderr: '',
      };
    }
    return origRemovalExec(name, args, options);
  };
  try {
    await assert.rejects(
      runDeploy(removalOlder, undefined, true, {}, true, true, true, true, true, true, false),
      /predates provider removal overlay support/);
  } finally {
    rmSync(removalOlder.testRoot, { recursive: true, force: true });
  }

  const wrongTarget = setupWithKubectl({ liveEnabled: false, apiServer: 'https://wrong-cluster.example:443' });
  try {
    await assert.rejects(
      runDeploy(wrongTarget, undefined, true, { resourceGroup: 'awwus2np01' }, true, true, true, false),
      /does not point at the awwus2np01 cluster/);
    assert.equal(wrongTarget.deployment, undefined);
  } finally {
    rmSync(wrongTarget.testRoot, { recursive: true, force: true });
  }

  const disabled = setupWithKubectl({ liveEnabled: false });
  try {
    await runDeploy(disabled, undefined, true, {}, true, true, true, false);
    assert.equal(disabled.deployment.root, disabled.worktreePath);
  } finally {
    rmSync(disabled.testRoot, { recursive: true, force: true });
  }
});

test('v9: acquires Lease first, rejects historical commit pre-worktree when consumeGuardRequired is set, and hands off heldMaintenanceRunId', async () => {
  const blocked = setup({
    consumeGuardSupported: false,
    maintenanceState: { 'projectsConfig.consumeGuardRequired': 'true' },
  });
  try {
    await assert.rejects(
      runDeploy(blocked),
      /lacks AddNativeAcsProjectPolicyBaselineConsumeGuard/);
    assert.equal(blocked.calls.some(({ name, args }) => name === 'git' && args[0] === 'worktree'), false);
    assert.equal(blocked.calls.some(({ name }) => name === 'npm'), false);
    const leaseCreateIdx = blocked.calls.findIndex(c =>
      c.name === 'kubectl' && c.args.includes('create') && JSON.parse(c.input ?? '{}').kind === 'Lease');
    const stateGetIdx = blocked.calls.findIndex(c =>
      c.name === 'kubectl' && c.args.includes('get') && c.args.includes('configmap'));
    assert.ok(leaseCreateIdx >= 0 && leaseCreateIdx < stateGetIdx);
  } finally {
    rmSync(blocked.testRoot, { recursive: true, force: true });
  }

  const concurrent = setup({ leaseHolder: 'other-run-id' });
  try {
    await assert.rejects(runDeploy(concurrent), /database maintenance lock is held by other-run-id/);
    assert.equal(concurrent.calls.some(({ name, args }) => name === 'git' && args[0] === 'worktree'), false);
  } finally {
    rmSync(concurrent.testRoot, { recursive: true, force: true });
  }

  const ok = setup({ maintenanceState: { 'projectsConfig.consumeGuardRequired': 'true' } });
  try {
    await runDeploy(ok);
    assert.match(ok.deployment.heldMaintenanceRunId, /^[a-f0-9]{12}$/);
  } finally {
    rmSync(ok.testRoot, { recursive: true, force: true });
  }

  // Finding 6: migration-capable source with NO markers still requires DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD.
  const noMarkersOlderDeployer = setup({ maintenanceState: {} });
  const preWorktreeExec = (name, args, options) => {
    if (name === 'git' && args[0] === 'show' && args[1].endsWith(':scripts/release/deploy-kustomize.mjs')) {
      return { status: 0, stdout: 'export const DEPLOY_KUSTOMIZE_REGISTRY_OPTION = true;\n', stderr: '' };
    }
    return noMarkersOlderDeployer.exec(name, args, options);
  };
  try {
    await assert.rejects(
      deployFromCommit({
        sourceSha, registry: 'ghcr.io/sabbour', agentHostEgressAudit: 'off',
      }, {
        root,
        worktreePath: noMarkersOlderDeployer.worktreePath,
        exec: preWorktreeExec,
        verifyImage: noMarkersOlderDeployer.verifyImage,
      }),
      /predates Projects & Config consume-guard deployment support/);
    assert.equal(noMarkersOlderDeployer.calls.some(({ name, args }) => name === 'git' && args[0] === 'worktree'), false);
  } finally {
    rmSync(noMarkersOlderDeployer.testRoot, { recursive: true, force: true });
  }

  // Finding 7: changed Lease UID/resourceVersion preserves new Lease.
  const changedLease = setup({ maintenanceState: { 'projectsConfig.consumeGuardRequired': 'true' } });
  const changedDeleteLease = async () => {
    throw new Error('Kubernetes rejected the version-guarded p1-db-maintenance-lock delete (HTTP 409).');
  };
  try {
    await assert.rejects(
      runDeploy({ ...changedLease, deleteMaintenanceLease: changedDeleteLease }),
      /Could not release p1-db-maintenance-lock/);
  } finally {
    rmSync(changedLease.testRoot, { recursive: true, force: true });
  }

  // Blocker 3: inner deployKustomize retain-Lease decision propagates to outer Lease owner.
  const retainInner = setup({ maintenanceState: { 'projectsConfig.consumeGuardRequired': 'true' } });
  let deleteCalled = false;
  try {
    await assert.rejects(
      deployFromCommit({
        sourceSha,
        registry: 'ghcr.io/sabbour',
        logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
      }, {
        root,
        worktreePath: retainInner.worktreePath,
        exec: retainInner.exec,
        verifyImage: retainInner.verifyImage,
        deleteMaintenanceLease: async () => { deleteCalled = true; },
        deployKustomize: async (_opts, ov) => {
          assert.equal(ov.context, 'test-ctx');
          ov.onRetainLease?.();
          throw new Error('inner job cleanup failed');
        },
        deployModule: {
          DEPLOY_KUSTOMIZE_AUDIT_OPTION: true,
          DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
          DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
        },
      }),
      /retaining p1-db-maintenance-lock.*--release-lock/);
    assert.equal(deleteCalled, false, 'outer Lease must not be released when inner deploy retains it');
  } finally {
    rmSync(retainInner.testRoot, { recursive: true, force: true });
  }

  // Blocker 7: --projects-config-only parses and resolves only agentweaver.projects.config.
  assert.deepEqual(
    parseDeployFromCommitArgs([sourceSha, '--projects-config-only', '--resource-group', 'awwus2np01', '--execute']),
    { sourceSha, projectsConfigOnly: true, resourceGroup: 'awwus2np01' },
  );
  assert.throws(
    () => parseDeployFromCommitArgs([sourceSha, '--projects-config-only', '--projects-config-only', '--execute']),
    /Usage:/,
  );
  const pcOnly = setup({ maintenanceState: { 'projectsConfig.consumeGuardRequired': 'true' } });
  try {
    await runDeploy(pcOnly, 'ghcr.io/sabbour', true, { projectsConfigOnly: true });
    assert.deepEqual(Object.keys(pcOnly.deployment.images), ['agentweaver.projects.config']);
    assert.equal(pcOnly.deployment.context, 'test-ctx');
    assert.equal(pcOnly.deployment.agentHostEgressAudit, 'off');
  } finally {
    rmSync(pcOnly.testRoot, { recursive: true, force: true });
  }

  // Gap 1: historical deployKustomize without DEPLOY_KUSTOMIZE_CONTEXT_OPTION gets a scoped KUBECONFIG.
  const hist = setup({ maintenanceState: {} });
  const prevKubeconfig = process.env.KUBECONFIG;
  let observedKubeconfig;
  let observedKubeconfigText;
  const histExec = (name, args, options) => {
    if (name === 'kubectl' && args[0] === 'config' && args[1] === 'view' && args.includes('--raw')) {
      assert.ok(args.includes('--minify') && args.includes('--context') && args.includes('test-ctx'));
      return { status: 0, stdout: 'apiVersion: v1\nkind: Config\ncurrent-context: test-ctx\n', stderr: '' };
    }
    return hist.exec(name, args, options);
  };
  try {
    await deployFromCommit({
      sourceSha, registry: 'ghcr.io/sabbour', agentHostEgressAudit: 'off',
    }, {
      root,
      worktreePath: hist.worktreePath,
      exec: histExec,
      verifyImage: hist.verifyImage,
      deleteMaintenanceLease: hist.deleteMaintenanceLease,
      deployKustomize: async () => {
        observedKubeconfig = process.env.KUBECONFIG;
        observedKubeconfigText = readFileSync(observedKubeconfig, 'utf8');
      },
      deployModule: {
        DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
        DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
        DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
        DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
      },
    });
    assert.ok(observedKubeconfig && observedKubeconfig !== prevKubeconfig);
    assert.match(observedKubeconfigText, /current-context: test-ctx/);
    assert.equal(existsSync(observedKubeconfig), false, 'scoped kubeconfig must be removed after deploy');
    assert.equal(process.env.KUBECONFIG, prevKubeconfig);
  } finally {
    rmSync(hist.testRoot, { recursive: true, force: true });
  }

  // Gap 2: Pair A verifier Job foreground delete failure retains Lease and stops progression.
  const migrationClientId = '11111111-2222-4333-8444-555555555555';
  const pairADelFail = setup({ consumeGuardSupported: false, maintenanceState: {} });
  const verifierSha = 'e'.repeat(40);
  const verifierTree = 'f'.repeat(40);
  const verifierDigest = digestFor(9);
  const verifierImage = `ghcr.io/sabbour/agentweaver.projects.config@${verifierDigest}`;
  let pairALeaseDeleted = false;
  const pairADelExec = (name, args, options) => {
    if (name === 'git' && args[0] === 'rev-parse' && args[1] === '--verify' &&
        (args[2] === 'refs/remotes/origin/v1' || args[2] === 'refs/remotes/origin/v1^{tree}' ||
          args[2] === `${verifierSha}^{tree}`)) {
      return { status: 0, stdout: args[2] === 'refs/remotes/origin/v1' ? `${verifierSha}\n` : `${verifierTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'cat-file' && args[1] === '-e') {
      return { status: args[2].startsWith(verifierSha) ? 0 : 1, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'show') {
      if (!args[1].startsWith(verifierSha)) return { status: 1, stdout: '', stderr: '' };
      return {
        status: 0,
        stdout: args[1].endsWith(':scripts/azure/lib/p1-postgres-plan.json') ? realPostgresPlanJson : realProgramCs,
        stderr: '',
      };
    }
    if (name === 'docker' && args[0] === 'buildx' && args[3].includes(verifierSha)) {
      return { status: 0, stdout: `${verifierDigest}\n`, stderr: '' };
    }
    if (name === 'kubectl' && args[0] === 'get' && args[1] === 'deployment') return { status: 0, stdout: '', stderr: '' };
    if (name === 'kubectl' && args[0] === 'get' && args[1] === 'serviceaccount') {
      return {
        status: 0,
        stdout: JSON.stringify({
          kind: 'ServiceAccount',
          metadata: { name: 'projects-config-migration', annotations: { 'azure.workload.identity/client-id': migrationClientId } },
        }),
        stderr: '',
      };
    }
    if (name === 'az' && args[0] === 'identity') return { status: 0, stdout: `${migrationClientId}\n`, stderr: '' };
    if (name === 'kubectl' && args[0] === 'create' && args.includes('--filename')) {
      const doc = JSON.parse(options.input ?? '{}');
      if (doc.kind === 'Job') return { status: 0, stdout: 'job created', stderr: '' };
    }
    if (name === 'kubectl' && args[0] === 'wait') return { status: 0, stdout: '', stderr: '' };
    if (name === 'kubectl' && args[0] === 'logs') return { status: 0, stdout: 'PROJECTS_CONFIG_EXACT_PAIR_A\n', stderr: '' };
    if (name === 'kubectl' && args[0] === 'delete' && args[1] === 'job') {
      return { status: 1, stdout: '', stderr: 'delete paira job failed' };
    }
    return pairADelFail.exec(name, args, options);
  };
  try {
    await assert.rejects(
      deployFromCommit({
        sourceSha,
        registry: 'ghcr.io/sabbour',
        logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
      }, {
        root,
        worktreePath: pairADelFail.worktreePath,
        exec: pairADelExec,
        verifyImage: async img => img === verifierImage ? { sourceSha: verifierSha, sourceTree: verifierTree } : pairADelFail.verifyImage(img),
        deleteMaintenanceLease: async () => { pairALeaseDeleted = true; },
        deployKustomize: pairADelFail.deployKustomize,
      }),
      /retaining p1-db-maintenance-lock/);
    assert.equal(pairALeaseDeleted, false);
    assert.equal(pairADelFail.deployment, undefined);
  } finally {
    rmSync(pairADelFail.testRoot, { recursive: true, force: true });
  }

  // Blocker 2: wrong target context fails before any Lease, state, or verifier Job operations.
  const wrongCtx = setup({ maintenanceState: {} });
  const wrongCtxExec = (name, args, options) => {
    if (name === 'kubectl' && args[0] === 'config' && args[1] === 'view') {
      return { status: 0, stdout: 'https://awwus2np01-aks-88n4s6n7.hcp.westus2.azmk8s.io:443\n', stderr: '' };
    }
    return wrongCtx.exec(name, args, options);
  };
  try {
    await assert.rejects(
      deployFromCommit({
        sourceSha,
        registry: 'ghcr.io/sabbour',
        logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
      }, {
        root,
        worktreePath: wrongCtx.worktreePath,
        exec: wrongCtxExec,
        verifyImage: wrongCtx.verifyImage,
      }),
      /does not point at the agentweaver cluster/);
    assert.equal(wrongCtx.calls.some(({ name, args }) =>
      name === 'kubectl' && (args.includes('lease') || args.includes('configmap') || args.includes('job'))), false);
  } finally {
    rmSync(wrongCtx.testRoot, { recursive: true, force: true });
  }

  // Finding 4 / Blocker 3: production Pair A Job path on an old Pair A installation uses configured Job template,
  // source-pinned verifier image from origin/v1, verified workload identity, and PostgreSQL connection string.
  for (const exact of [true, false]) {
    const prodPairA = setup({ consumeGuardSupported: false, maintenanceState: {} });
    const oldPairAImage = `ghcr.io/sabbour/agentweaver.projects.config@${digestFor(8)}`;
    const verifierSha = 'e'.repeat(40);
    const verifierTree = 'f'.repeat(40);
    const verifierDigest = digestFor(9);
    const verifierImage = `ghcr.io/sabbour/agentweaver.projects.config@${verifierDigest}`;
    const createdJobs = [];
    const prodExec = (name, args, options) => {
      if (name === 'git' && args[0] === 'rev-parse' && args[1] === '--verify' && args[2] === 'refs/remotes/origin/v1') {
        return { status: 0, stdout: `${verifierSha}\n`, stderr: '' };
      }
      if (name === 'git' && args[0] === 'rev-parse' && args[1] === '--verify' &&
          (args[2] === 'refs/remotes/origin/v1^{tree}' || args[2] === `${verifierSha}^{tree}`)) {
        return { status: 0, stdout: `${verifierTree}\n`, stderr: '' };
      }
      if (name === 'git' && args[0] === 'cat-file' && args[1] === '-e') {
        return { status: args[2].startsWith(verifierSha) ? 0 : 1, stdout: '', stderr: '' };
      }
      if (name === 'git' && args[0] === 'show') {
        if (!args[1].startsWith(verifierSha)) return { status: 1, stdout: '', stderr: '' };
        return {
          status: 0,
          stdout: args[1].endsWith(':scripts/azure/lib/p1-postgres-plan.json') ? realPostgresPlanJson : realProgramCs,
          stderr: '',
        };
      }
      if (name === 'docker' && args[0] === 'buildx' && args[3] === `ghcr.io/sabbour/agentweaver.projects.config:sha-${verifierSha}`) {
        return { status: 0, stdout: `${verifierDigest}\n`, stderr: '' };
      }
      if (name === 'kubectl' && args[0] === 'get' && args[1] === 'deployment' && args[2] === 'projects-config') {
        return {
          status: 0,
          stdout: JSON.stringify({
            spec: { template: { spec: { containers: [{ image: oldPairAImage }] } } },
          }),
          stderr: '',
        };
      }
      if (name === 'kubectl' && args[0] === 'get' && args[1] === 'serviceaccount' && args[2] === 'projects-config-migration') {
        assert.ok(args.includes('--context') && args.includes('test-ctx'));
        return {
          status: 0,
          stdout: JSON.stringify({
            kind: 'ServiceAccount',
            metadata: {
              name: 'projects-config-migration',
              annotations: { 'azure.workload.identity/client-id': migrationClientId },
            },
          }),
          stderr: '',
        };
      }
      if (name === 'az' && args[0] === 'identity' && args[1] === 'show') {
        return { status: 0, stdout: `${migrationClientId}\n`, stderr: '' };
      }
      if (name === 'kubectl' && args[0] === 'create' && args.includes('--filename')) {
        assert.ok(args.includes('--context') && args.includes('test-ctx'));
        const doc = JSON.parse(options.input ?? '{}');
        if (doc.kind === 'Job') {
          createdJobs.push(doc);
          return { status: 0, stdout: 'job created', stderr: '' };
        }
      }
      if (name === 'kubectl' && args[0] === 'wait') return { status: 0, stdout: '', stderr: '' };
      if (name === 'kubectl' && args[0] === 'logs') {
        return { status: 0, stdout: exact ? 'PROJECTS_CONFIG_EXACT_PAIR_A\n' : 'PROJECTS_CONFIG_PAIR_A_NOT_PROVEN:drift\n', stderr: '' };
      }
      if (name === 'kubectl' && args[0] === 'delete' && args[1] === 'job') {
        assert.ok(args.includes('--context') && args.includes('test-ctx'));
        return { status: 0, stdout: 'job deleted', stderr: '' };
      }
      return prodPairA.exec(name, args, options);
    };
    const prodVerifyImage = async img => img === verifierImage
      ? { sourceSha: verifierSha, sourceTree: verifierTree }
      : prodPairA.verifyImage(img);
    try {
      if (exact) {
        await runDeploy({ ...prodPairA, exec: prodExec, verifyImage: prodVerifyImage });
        assert.ok(prodPairA.deployment);
      } else {
        await assert.rejects(
          runDeploy({ ...prodPairA, exec: prodExec, verifyImage: prodVerifyImage }),
          /exact Pair A could not be verified/);
      }
      assert.equal(createdJobs.length, 1);
      const job = createdJobs[0];
      const container = job.spec.template.spec.containers[0];
      const env = Object.fromEntries((container.env ?? []).map(e => [e.name, e.value]));
      assert.equal(container.image, verifierImage);
      assert.deepEqual(container.command, [
        'dotnet', 'Agentweaver.Projects.Config.dll', '--verify-projects-config-pair-a',
      ]);
      assert.equal(container.args, undefined);
      assert.equal(job.spec.template.spec.serviceAccountName, 'projects-config-migration');
      assert.equal(job.spec.template.metadata.labels['azure.workload.identity/use'], 'true');
      assert.equal(env.ProjectsConfig__Migration__WorkloadIdentity__ClientId, migrationClientId);
      assert.match(env.ConnectionStrings__ProjectsConfigMigration, /SSL Mode=VerifyFull/);
      assert.ok(env.ProjectsConfig__Migration__WorkloadIdentity__TenantId);
      assert.ok(env.ProjectsConfig__Migration__WorkloadIdentity__TokenFilePath);
      const outerKubectlCalls = prodPairA.calls.filter(c =>
        c.name === 'kubectl' && c.args[0] !== 'config');
      assert.ok(outerKubectlCalls.every(c => c.args.includes('--context') && c.args.includes('test-ctx')));
    } finally {
      rmSync(prodPairA.testRoot, { recursive: true, force: true });
    }
  }

  // Fix 1: verify compatibility and verifier availability against actual repo source files (HEAD).
  const headSha = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim();
  const headTree = execFileSync('git', ['rev-parse', 'HEAD^{tree}'], { cwd: root, encoding: 'utf8' }).trim();
  const realGitExec = (cmd, args, opts) => {
    const res = execFileSync(cmd, args, { cwd: opts?.cwd ?? root, encoding: 'utf8' });
    return { status: 0, stdout: res, stderr: '' };
  };
  assert.equal(sourceSupportsConsumeGuard(realGitExec, root, headSha, headTree), true);
  assert.equal(sourceSupportsPairAVerifier((cmd, args, opts) => {
    if (cmd === 'git' && args[0] === 'show' &&
        args[1].endsWith(':services/projects-config/Agentweaver.Projects.Config/Program.cs')) {
      return { status: 0, stdout: realProgramCs, stderr: '' };
    }
    return realGitExec(cmd, args, opts);
  }, root, headSha, headTree), true);
  assert.equal(sourceSupportsPairAVerifier((cmd, args, opts) => {
    if (cmd === 'git' && args[0] === 'show' &&
        args[1].endsWith(':services/projects-config/Agentweaver.Projects.Config/Program.cs')) {
      return { status: 0, stdout: realProgramCs.replaceAll('--verify-projects-config-pair-a', '--other'), stderr: '' };
    }
    return realGitExec(cmd, args, opts);
  }, root, headSha, headTree), false);

  // Finding 3 + Residual 2: historical deployer lost wait with active unlabeled migration Job retains Lease,
  // and manual --release-lock also refuses until the unlabeled Job settles, then succeeds.
  const histActive = setup({ maintenanceState: {} });
  let histActiveLeaseDeleted = false;
  let unlabeledJobComplete = false;
  const histActiveExec = (name, args, options) => {
    if (name === 'kubectl' && args[0] === 'config' && args[1] === 'view' && args.includes('--raw')) {
      return { status: 0, stdout: 'apiVersion: v1\nkind: Config\ncurrent-context: test-ctx\n', stderr: '' };
    }
    if (name === 'kubectl' && args.includes('get') && args.includes('jobs') &&
        !args.some(a => a.includes('agentweaver.io/db-maintenance-run='))) {
      return {
        status: 0,
        stdout: JSON.stringify({
          kind: 'List',
          items: [{
            metadata: { name: 'identity-broker-migration-12345678' },
            status: unlabeledJobComplete
              ? { conditions: [{ type: 'Complete', status: 'True' }] }
              : { active: 1 },
          }],
        }),
        stderr: '',
      };
    }
    if (name === 'kubectl' && args.includes('get') && args.includes('pods') &&
        !args.some(a => a.includes('agentweaver.io/db-maintenance-run='))) {
      return { status: 0, stdout: JSON.stringify({ kind: 'List', items: [] }), stderr: '' };
    }
    return histActive.exec(name, args, options);
  };
  try {
    await assert.rejects(
      deployFromCommit({
        sourceSha, registry: 'ghcr.io/sabbour', agentHostEgressAudit: 'off',
      }, {
        root,
        worktreePath: histActive.worktreePath,
        exec: histActiveExec,
        verifyImage: histActive.verifyImage,
        deleteMaintenanceLease: async () => { histActiveLeaseDeleted = true; },
        deployKustomize: async () => { throw new Error('historical wait disconnected'); },
        deployModule: {
          DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
          DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
        },
      }),
      /Cannot release p1-db-maintenance-lock|cannot release p1-db-maintenance-lock/i);
    assert.equal(histActiveLeaseDeleted, false);

    const heldRunId = histActive.activeLeaseHolder;
    assert.ok(heldRunId);
    const receiptDir = path.join(histActive.testRoot, 'release-lock-receipts');
    const releaseOverrides = {
      root: path.join(histActive.testRoot, 'checkout'),
      exec: (cmd, args, opts) => {
        if (cmd !== 'kubectl') return { status: 0, stdout: '', stderr: '' };
        let stripped = args[0] === '--kubeconfig' ? args.slice(2) : args;
        if (stripped[0] === '--namespace') stripped = stripped.slice(2);
        return histActiveExec('kubectl', stripped, opts);
      },
      withKubeconfig: async (_target, action) => action(['--kubeconfig', 'offline']),
      deleteLease: async () => { histActiveLeaseDeleted = true; },
      log: () => {},
    };
    await assert.rejects(
      runProjectsConfigMigration(
        parseProjectsConfigMigrationArgs(['--release-lock', heldRunId, '--receipt-dir', receiptDir]),
        releaseOverrides,
      ),
      /while its Job or Pods remain active or unknown/);
    assert.equal(histActiveLeaseDeleted, false);

    unlabeledJobComplete = true;
    const releaseReceipt = await runProjectsConfigMigration(
      parseProjectsConfigMigrationArgs(['--release-lock', heldRunId, '--receipt-dir', receiptDir]),
      releaseOverrides,
    );
    assert.equal(releaseReceipt.result, 'succeeded');
    assert.equal(histActiveLeaseDeleted, true);
  } finally {
    rmSync(histActive.testRoot, { recursive: true, force: true });
  }
  const withoutConsumedRevision = JSON.parse(realPostgresPlanJson);
  const pcSvc = withoutConsumedRevision.services.find(s => s.schema === 'projects_config');
  const blTbl = pcSvc.tables.find(t => t.table === 'native_acs_project_policy_baselines');
  blTbl.updateColumns = blTbl.updateColumns.filter(c => c !== 'consumed_revision');
  assert.equal(sourceSupportsConsumeGuard((cmd, args, opts) => {
    if (cmd === 'git' && args[0] === 'show' && args[1].endsWith(':scripts/azure/lib/p1-postgres-plan.json')) {
      return { status: 0, stdout: JSON.stringify(withoutConsumedRevision), stderr: '' };
    }
    return realGitExec(cmd, args, opts);
  }, root, headSha, headTree), false);
});

test('deployFromCommit parses and forwards --egress-mode canonical and --canonical-preflight safely', async () => {
  assert.throws(
    () => parseDeployFromCommitArgs([sourceSha, '--egress-mode', 'canonical', '--execute']),
    /--canonical-preflight is required/,
  );
  assert.throws(
    () => parseDeployFromCommitArgs([sourceSha, '--canonical-preflight', 'approved.json', '--execute']),
    /--canonical-preflight requires --egress-mode canonical/,
  );
  assert.deepEqual(
    parseDeployFromCommitArgs([
      sourceSha, '--egress-mode', 'canonical', '--canonical-preflight', 'approved.json', '--execute',
    ]),
    {
      sourceSha,
      egressMode: 'canonical',
      canonicalPreflight: path.resolve('approved.json'),
    },
  );

  const canonical = setup();
  let capturedDeployOptions;
  let capturedDeployOverrides;
  try {
    await deployFromCommit({
      sourceSha,
      agentHostEgressAudit: 'off',
      egressMode: 'canonical',
      canonicalPreflight: 'approved.json',
    }, {
      root,
      worktreePath: canonical.worktreePath,
      exec: canonical.exec,
      verifyImage: canonical.verifyImage,
      deployKustomize: async (opts, ov) => {
        capturedDeployOptions = opts;
        capturedDeployOverrides = ov;
        return { executed: true, egressMode: 'canonical' };
      },
      deployModule: {
        DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
        DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
        DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
        DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
        DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
        DEPLOY_KUSTOMIZE_CANONICAL_EGRESS_EXECUTE_OPTION: true,
      },
    });
    assert.equal(capturedDeployOptions.egressMode, 'canonical');
    assert.equal(capturedDeployOptions.canonicalPreflight, path.resolve('approved.json'));
    assert.equal(capturedDeployOptions.execute, true);
    assert.equal(capturedDeployOverrides.heldMaintenanceRunId, undefined);
    assert.equal(
      canonical.calls.some(({ name, args }) => name === 'kubectl' && args.includes('lease')),
      false,
    );

    await assert.rejects(
      deployFromCommit({
        sourceSha,
        agentHostEgressAudit: 'off',
        egressMode: 'canonical',
        canonicalPreflight: 'approved.json',
      }, {
        root,
        worktreePath: canonical.worktreePath,
        exec: canonical.exec,
        verifyImage: canonical.verifyImage,
        deployKustomize: async () => ({}),
        deployModule: {
          DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
          DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
          DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
        },
      }),
      /predates canonical egress fresh-install execution support/,
    );
  } finally {
    rmSync(canonical.testRoot, { recursive: true, force: true });
  }
});

test('readMaintenanceStateData preserves valid owner Deployment fields through real exec redaction, drops invalid entries, and handles empty --ignore-not-found output', () => {
  const execWithOutput = output => (command, args, options = {}) => {
    assert.equal(command, 'kubectl');
    assert.ok(args.includes('--ignore-not-found=true'));
    assert.equal(options.allowEmptyJson, true);
    assert.equal(options.preserveProjectedJson, true);
    assert.equal(typeof options.projectJson, 'function');
    return run(process.execPath, ['-e', `process.stdout.write(${JSON.stringify(output)})`], options);
  };

  assert.equal(readMaintenanceStateData(execWithOutput(''), 'test-ctx', process.cwd()), undefined);

  const rawState = JSON.stringify({
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'p1-db-maintenance-state', resourceVersion: '42', annotations: { secret: 'AccountKey=meta==' } },
    data: {
      'ownerUpgrade.phase': 'migrations-settled',
      'ownerUpgrade.deployment.environment.uid': '11111111-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.environment.replicas': '2',
      'ownerUpgrade.deployment.orchestrator.uid': 'invalid-uid',
      'ownerUpgrade.deployment.orchestrator.replicas': '-1',
      'ownerUpgrade.deployment.events-and-sessions.uid': '33333333-2222-4333-8444-555555555555',
      'ownerUpgrade.deployment.events-and-sessions.replicas': '1',
      secretToken: 'Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk',
    },
  });
  const state = readMaintenanceStateData(execWithOutput(rawState), 'test-ctx', process.cwd());
  assert.equal(state['ownerUpgrade.phase'], 'migrations-settled');
  assert.equal(state['ownerUpgrade.deployment.environment.uid'], '11111111-2222-4333-8444-555555555555');
  assert.equal(state['ownerUpgrade.deployment.environment.replicas'], '2');
  assert.equal(state['ownerUpgrade.deployment.orchestrator.uid'], undefined);
  assert.equal(state['ownerUpgrade.deployment.orchestrator.replicas'], undefined);
  assert.equal(state['ownerUpgrade.deployment.events-and-sessions.uid'], '33333333-2222-4333-8444-555555555555');
  assert.equal(state['ownerUpgrade.deployment.events-and-sessions.replicas'], '1');
  assert.equal(state.secretToken, '[redacted]');
});

test('core owner upgrade dry-run opts in to unmerged operator commit only after candidate and original ancestry checks', async () => {
  const originalSha = '1'.repeat(40);
  const originalTree = '2'.repeat(40);
  const successorSha = '3'.repeat(40);
  const successorTree = '4'.repeat(40);

  const deployModule = {
    DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
    DEPLOY_KUSTOMIZE_AUDIT_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
    DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
  };

  for (const [label, extraArgs] of [
    ['fresh dry-run', { coreOwnerUpgrade: true, dryRun: true }],
    ['resume dry-run', { coreOwnerUpgrade: true, resumeCoreOwnerUpgrade: true, dryRun: true }],
  ]) {
    const fixture = setup();
    let capturedOverrides;
    try {
      await deployFromCommit({
        sourceSha,
        agentHostEgressAudit: 'off',
        ...extraArgs,
      }, {
        root,
        worktreePath: fixture.worktreePath,
        exec: fixture.exec,
        verifyImage: fixture.verifyImage,
        deployKustomize: async (opts, ov) => {
          capturedOverrides = ov;
          return fixture.deployKustomize(opts, ov);
        },
        deployModule,
      });
      assert.equal(capturedOverrides?.ownerUpgradeDependencies?.allowUnmergedOperatorCommit, true, label);
      assert.equal(fixture.deployment.execute, false, label);
    } finally {
      rmSync(fixture.testRoot, { recursive: true, force: true });
    }
  }

  // Settled successor resume dry-run also opts in after verifying both candidate and original commits.
  const resumeFixture = setup();
  const originalWorktreePath = path.join(resumeFixture.testRoot, 'original');
  let resumeOverrides;
  const originalDigests = Object.fromEntries(IMAGE_REPOSITORIES.map((repository, index) =>
    [repository, digestFor(index + 101)]));
  const resumeExec = (name, args, options) => {
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'add' && args[3] === originalWorktreePath) {
      mkdirSync(originalWorktreePath);
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'remove' && args[3] === originalWorktreePath) {
      rmSync(originalWorktreePath, { recursive: true, force: true });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse' && args[2] === `${originalSha}^{tree}`) {
      return { status: 0, stdout: `${originalTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse' && args[2] === `${successorSha}^{tree}`) {
      return { status: 0, stdout: `${successorTree}\n`, stderr: '' };
    }
    if (name === 'docker' && args[0] === 'buildx' && args[1] === 'imagetools' && args[3]?.includes(originalSha)) {
      const repository = args[3].slice('ghcr.io/sabbour/'.length).split(':')[0];
      return { status: 0, stdout: `${originalDigests[repository]}\n`, stderr: '' };
    }
    return resumeFixture.exec(name, args, options);
  };
  const resumeVerifyImage = async image => {
    const repository = image.slice('ghcr.io/sabbour/'.length).split('@')[0];
    const digest = image.slice(image.indexOf('@') + 1);
    return digest === originalDigests[repository]
      ? { sourceSha: originalSha, sourceTree: originalTree }
      : { sourceSha: successorSha, sourceTree: successorTree };
  };
  try {
    await deployFromCommit({
      sourceSha: successorSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, {
      root,
      worktreePath: resumeFixture.worktreePath,
      originalWorktreePath,
      exec: resumeExec,
      verifyImage: resumeVerifyImage,
      deployKustomize: async (opts, ov) => {
        resumeOverrides = ov;
        return resumeFixture.deployKustomize(opts, ov);
      },
      deployModule,
    });
    assert.equal(resumeOverrides?.ownerUpgradeDependencies?.allowUnmergedOperatorCommit, true);
    assert.equal(resumeFixture.deployment.execute, false);
  } finally {
    rmSync(resumeFixture.testRoot, { recursive: true, force: true });
  }

  // Candidate or original ancestry failure stops before deployKustomize is ever called.
  for (const [label, failSha, expected] of [
    ['candidate not on origin/v1', successorSha, /selected commit must be an ancestor/],
    ['original not on origin/v1', originalSha, /original commit must be an ancestor/],
  ]) {
    const badFixture = setup();
    let calledDeploy = false;
    try {
      await assert.rejects(
        deployFromCommit({
          sourceSha: successorSha,
          coreOwnerUpgrade: true,
          resumeCoreOwnerUpgradeFrom: originalSha,
          agentHostEgressAudit: 'off',
          dryRun: true,
        }, {
          root,
          worktreePath: badFixture.worktreePath,
          originalWorktreePath: path.join(badFixture.testRoot, 'original'),
          exec: (name, args, options) => {
            if (name === 'git' && args[0] === 'merge-base' && args[2] === failSha && args[3] === 'refs/remotes/origin/v1') {
              return { status: 1, stdout: '', stderr: '' };
            }
            return resumeExec(name, args, options);
          },
          verifyImage: resumeVerifyImage,
          deployKustomize: async () => {
            calledDeploy = true;
            return {};
          },
          deployModule,
        }),
        expected,
        label,
      );
      assert.equal(calledDeploy, false, label);
    } finally {
      rmSync(badFixture.testRoot, { recursive: true, force: true });
    }
  }

  // Live --execute never opts in to unmerged operator commits.
  const liveFixture = setup();
  let liveOverrides;
  try {
    await deployFromCommit({
      sourceSha,
      coreOwnerUpgrade: true,
      agentHostEgressAudit: 'off',
    }, {
      root,
      worktreePath: liveFixture.worktreePath,
      exec: liveFixture.exec,
      verifyImage: liveFixture.verifyImage,
      deployKustomize: async (opts, ov) => {
        liveOverrides = ov;
        return liveFixture.deployKustomize(opts, ov);
      },
      deployModule,
    });
    assert.equal(liveOverrides?.ownerUpgradeDependencies?.allowUnmergedOperatorCommit, undefined);
    assert.equal(liveFixture.deployment.execute, true);
  } finally {
    rmSync(liveFixture.testRoot, { recursive: true, force: true });
  }
});

test('protects an already enabled AgentHost mTLS deployment before invoking an older deployer even without flag', async () => {
  const fixture = setup();
  let calledOlderDeployer = false;
  try {
    await assert.rejects(
      () => deployFromCommit({
        sourceSha,
        registry: 'ghcr.io/sabbour',
        agentHostEgressAudit: 'off',
      }, {
        root,
        worktreePath: fixture.worktreePath,
        exec: (name, args, options) => {
          if (name === 'kubectl' && args[0] === 'get' && args[1] === 'deployment' &&
              args[2] === 'environment') {
            return {
              status: 0,
              stdout: JSON.stringify({
                apiVersion: 'apps/v1',
                kind: 'Deployment',
                metadata: { name: 'environment', namespace: 'agentweaver' },
                spec: {
                  template: {
                    spec: {
                      containers: [{
                        name: 'environment',
                        env: [{
                          name: 'Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName',
                          value: 'agenthost-runtime-v1',
                        }],
                      }],
                    },
                  },
                },
              }),
              stderr: '',
            };
          }
          if (name === 'kubectl' && args[0] === 'get' && args[1] === 'configmap' &&
              ['environment-runtime-config', 'orchestrator-runtime-config', 'gateway-runtime-config'].includes(args[2])) {
            return { status: 0, stdout: '', stderr: '' };
          }
          if (name === 'kubectl' && args[0] === 'get' && args[1] === 'configmap' &&
              args[2] === 'agenthost-runtime-v1') {
            return {
              status: 0,
              stdout: JSON.stringify({
                kind: 'ConfigMap',
                metadata: { name: 'agenthost-runtime-v1', namespace: 'agentweaver' },
                immutable: true,
                data: {
                  'appsettings.json': JSON.stringify({
                    AgentHost: {
                      Authentication: {
                        ClientCertificateSha256Pins: ['1'.repeat(64), '2'.repeat(64)],
                      },
                    },
                  }),
                },
              }),
              stderr: '',
            };
          }
          return fixture.exec(name, args, options);
        },
        verifyImage: fixture.verifyImage,
        deployKustomize: async () => {
          calledOlderDeployer = true;
          return {};
        },
        deployModule: {
          DEPLOY_KUSTOMIZE_REGISTRY_OPTION: true,
          DEPLOY_KUSTOMIZE_MODEL_BINDINGS_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
          DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
          DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: false,
          DEPLOY_KUSTOMIZE_TARGET_OPTION: true,
          DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
          DEPLOY_KUSTOMIZE_AUDIT_OPTION: true,
          DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION: true,
          DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
        },
      }),
      /live cluster has AgentHost mTLS enabled.*predates AgentHost mTLS overlay support/);
    assert.equal(calledOlderDeployer, false);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});

test('--replace-failed-successor parses, checks origin/v1 and descendant ancestry without a third worktree, and forwards receipt path', async () => {
  const originalSha = '3d0853d9'.padEnd(40, '0');
  const originalTree = '1'.repeat(40);
  const failedSha = 'ad611636'.padEnd(40, '0');
  const failedTree = '2'.repeat(40);
  const newSha = sourceSha;
  const receiptPath = path.join(root, 'scripts', 'release', 'tests', '.tmp-3205-receipt.json');

  assert.throws(() => parseDeployFromCommitArgs([
    newSha, '--core-owner-upgrade', '--replace-failed-successor', receiptPath, '--dry-run',
  ]), /requires --resume-core-owner-upgrade-from/);
  assert.throws(() => parseDeployFromCommitArgs([
    newSha, '--core-owner-upgrade', '--resume-core-owner-upgrade', '--replace-failed-successor', receiptPath, '--dry-run',
  ]), /cannot be used with --resume-core-owner-upgrade|requires --resume-core-owner-upgrade-from/);
  assert.deepEqual(parseDeployFromCommitArgs([
    newSha, '--core-owner-upgrade', '--resume-core-owner-upgrade-from', originalSha,
    '--replace-failed-successor', receiptPath, '--dry-run',
  ]), {
    sourceSha: newSha,
    coreOwnerUpgrade: true,
    resumeCoreOwnerUpgradeFrom: originalSha,
    replaceFailedSuccessor: path.resolve(receiptPath),
    dryRun: true,
  });

  const fixture = setup();
  const originalWorktreePath = path.join(fixture.testRoot, 'original-source');
  const targetStr = `${DB_MAINTENANCE_TARGET.subscriptionId}/${DB_MAINTENANCE_TARGET.resourceGroup}/${DB_MAINTENANCE_TARGET.clusterName}/${DB_MAINTENANCE_TARGET.namespace}`;
  const failedFinalImages = Object.fromEntries(IMAGE_REPOSITORIES.map((r, i) => [r, digestFor(i + 201)]));
  const failedImages = Object.fromEntries([
    ['environment', 'Agentweaver.Environment'],
    ['orchestrator', 'Agentweaver.Orchestrator'],
    ['events-and-sessions', 'Agentweaver.EventsAndSessions'],
  ].map(([k, comp]) => [k, `ghcr.io/sabbour/${componentImageRepository(comp)}@${failedFinalImages[comp.toLowerCase()]}`]));
  const originalOpId = `upgrade-${'a'.repeat(20)}`;
  const failedOpId = coreOwnerOperationId({
    candidateSha: failedSha, candidateTree: failedTree, target: targetStr, planSha256: REVIEWED_PLAN_SHA256, images: failedImages,
  });
  const localReceiptPath = path.join(fixture.testRoot, 'failed-receipt.json');
  const expectedParsedReceipt = {
    runId: 'f11111111111',
    mode: 'execute',
    sourceSha: '9'.repeat(40),
    planSha256: REVIEWED_PLAN_SHA256,
    target: { resourceGroup: 'agentweaver' },
    result: 'failed',
    ownerUpgrade: {
      operationId: originalOpId,
      successorOperationId: failedOpId,
      candidateSha: failedSha,
      candidateTree: failedTree,
      target: targetStr,
      planSha256: REVIEWED_PLAN_SHA256,
      images: failedImages,
      finalImages: failedFinalImages,
      finalSpecSha256: 'e'.repeat(64),
      leaseHolder: `${originalOpId}-f11111111111`,
    },
    steps: [
      { name: 'owner-upgrade-successor-bound', at: '2026-10-21T08:05:00.000Z', operationId: originalOpId, successorOperationId: failedOpId },
    ],
  };
  writeFileSync(localReceiptPath, JSON.stringify(expectedParsedReceipt));

  const worktreeAdds = [];
  let capturedOptions;
  let failDescendant = false;
  const exec = (name, args, options = {}) => {
    if (name === 'git' && args[0] === 'merge-base' && args[1] === '--is-ancestor') {
      if (args[2] === failedSha && args[3] === newSha && failDescendant) {
        return { status: 1, stdout: '', stderr: '' };
      }
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse' && args[2] === `${originalSha}^{tree}`) {
      return { status: 0, stdout: `${originalTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'rev-parse' && args[2] === `${failedSha}^{tree}`) {
      return { status: 0, stdout: `${failedTree}\n`, stderr: '' };
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'add') {
      worktreeAdds.push(args[3]);
      if (args[3] === originalWorktreePath) {
        mkdirSync(originalWorktreePath);
        return { status: 0, stdout: '', stderr: '' };
      }
    }
    if (name === 'git' && args[0] === 'worktree' && args[1] === 'remove' && args[3] === originalWorktreePath) {
      rmSync(originalWorktreePath, { recursive: true, force: true });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (name === 'docker' && args[0] === 'buildx' && args[3].endsWith(`:sha-${originalSha}`)) {
      const repository = args[3].slice('ghcr.io/sabbour/'.length).split(':')[0];
      return { status: 0, stdout: `${digestFor(IMAGE_REPOSITORIES.indexOf(repository) + 101)}\n`, stderr: '' };
    }
    return fixture.exec(name, args, options);
  };
  const verifyImage = async (reference, fetchImpl, verifyOptions) => {
    const digest = reference.slice(reference.indexOf('@') + 1);
    const origIdx = IMAGE_REPOSITORIES.findIndex((_, i) => digestFor(i + 101) === digest);
    if (origIdx !== -1) return { sourceSha: originalSha, sourceTree: originalTree, digest };
    return fixture.verifyImage(reference, fetchImpl, verifyOptions);
  };
  const deployModule = {
    DEPLOY_KUSTOMIZE_CONTEXT_OPTION: true,
    DEPLOY_KUSTOMIZE_AUDIT_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION: true,
    DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION: true,
    DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD: true,
    DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION: true,
          DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION: true,
  };

  try {
    await deployFromCommit({
      sourceSha: newSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      replaceFailedSuccessor: localReceiptPath,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, {
      root,
      worktreePath: fixture.worktreePath,
      originalWorktreePath,
      exec,
      verifyImage,
      deployKustomize: async opts => {
        capturedOptions = opts;
        return { executed: false };
      },
      deployModule,
    });
    assert.equal(worktreeAdds.length, 2);
    assert.deepEqual(capturedOptions.replaceFailedSuccessor, expectedParsedReceipt);

    failDescendant = true;
    await assert.rejects(() => deployFromCommit({
      sourceSha: newSha,
      coreOwnerUpgrade: true,
      resumeCoreOwnerUpgradeFrom: originalSha,
      replaceFailedSuccessor: localReceiptPath,
      agentHostEgressAudit: 'off',
      dryRun: true,
    }, {
      root,
      worktreePath: fixture.worktreePath,
      originalWorktreePath,
      exec,
      verifyImage,
      deployKustomize: async () => ({}),
      deployModule,
    }), /must descend from the failed successor/);
  } finally {
    rmSync(fixture.testRoot, { recursive: true, force: true });
  }
});
