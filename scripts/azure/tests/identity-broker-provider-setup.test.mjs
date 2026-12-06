import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, unlinkSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { parse as parseYaml, stringify } from 'yaml';
import { run } from '../lib/exec.mjs';
import {
  activateIdentityBrokerProviderSetup,
  buildIdentityBrokerProviderPlan,
  IdentityBrokerProviderSetupError,
  migrateIdentityBrokerProviderSetup,
  parseIdentityBrokerProviderInput,
  preserveIdentityBrokerProviderSetup,
} from '../lib/identity-broker-provider-setup.mjs';
import { applyTargetValues, targetValuePairs } from '../../release/target-values.mjs';
import { setupIdentityBrokerProviders } from '../deploy.mjs';

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const input = {
  IdentityBroker: {
    WebOrigin: 'https://portal.example.test',
    CopilotConnection: {
      ProjectsOwnerAddress: 'https://projects.example.test/',
      ClientId: 'copilot-client-id',
      CallbackUri: 'https://portal.example.test/auth/github/copilot-app/callback',
      ClientSecretReference: {
        Id: 'copilot-client-secret',
        Version: '0123456789abcdef0123456789abcdef',
      },
    },
    GitHubRepoApp: {
      OAuthClientId: 'repo-app-client-id',
      CallbackUri: 'https://portal.example.test/auth/github/repo-app/callback',
      AppId: 12345,
      AppSlug: 'agentweaver',
      PrivateKeySecretId: 'repo-app-private-key',
      PrivateKeySecretVersion: '0123456789abcdef0123456789abcdef',
    },
  },
  SecretBindings: {
    IdentityBroker__GitHubRepoApp__OAuthClientSecret: {
      SecretKeyRef: { Name: 'github-repo-app-oauth', Key: 'oauth-client-secret' },
    },
  },
};

const target = {
  resourceGroup: 'agentweaver',
  subscriptionId: '00000000-0000-4000-8000-000000000001',
  allowedSubscriptionId: '00000000-0000-4000-8000-000000000001',
  tenantId: '00000000-0000-4000-8000-000000000002',
  allowedTenantId: '00000000-0000-4000-8000-000000000002',
  expectedConfigResourceVersion: 'config-rv-1',
  expectedDeploymentResourceVersion: 'deployment-rv-1',
  repoRoot,
};

const sourceMapPath = join(repoRoot, 'deploy', 'k8s', 'runtime-configs',
  'identity-broker-runtime-config.json');
const sourceDeploymentPath = join(repoRoot, 'deploy', 'k8s', 'base',
  'identity-broker', 'deployment.yaml');

function sourceObjects(pairs = []) {
  const configMap = JSON.parse(applyTargetValues(readFileSync(sourceMapPath, 'utf8'), pairs));
  const deployment = parseYaml(applyTargetValues(readFileSync(sourceDeploymentPath, 'utf8'), pairs));
  deployment.spec.template.spec.containers
    .find(container => container.name === 'identity-broker').image =
      `ghcr.io/sabbour/agentweaver.identity.broker@sha256:${'a'.repeat(64)}`;
  const rendered = [configMap, deployment].map(value => stringify(value)).join('---\n');
  return { configMap, deployment, rendered };
}

function liveResources({ activeMap, activeName, providers = false, drift = false, pairs } = {}) {
  const source = sourceObjects(pairs);
  const configMap = structuredClone(source.configMap);
  configMap.metadata.uid = 'base-map-uid';
  configMap.metadata.resourceVersion = target.expectedConfigResourceVersion;
  const deployment = structuredClone(source.deployment);
  deployment.metadata.uid = 'broker-deployment-uid';
  deployment.metadata.resourceVersion = target.expectedDeploymentResourceVersion;
  deployment.metadata.generation = 1;
  deployment.status = {
    observedGeneration: 1,
    replicas: 1,
    updatedReplicas: 1,
    readyReplicas: 1,
    availableReplicas: 1,
  };
  if (activeName) {
    deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name = activeName;
  }
  if (providers && activeMap) {
    deployment.spec.template.spec.containers[0].env.push(...buildIdentityBrokerProviderPlan(input, repoRoot).deployment.env);
    deployment.spec.template.metadata.annotations = {
      ...(deployment.spec.template.metadata.annotations ?? {}),
      'agentweaver.io/provider-setup-fingerprint':
        buildIdentityBrokerProviderPlan(input, repoRoot).deployment.podTemplateAnnotations[
          'agentweaver.io/provider-setup-fingerprint'],
    };
  }
  if (drift) deployment.spec.replicas = 2;
  return { configMap, deployment, activeMap, source };
}

function createKubectlFixture(options = {}) {
  const state = liveResources(options);
  const applySecretKeyRefReadback = deployment => {
    if (!options.readbackSecretKeyRef) return;
    const entry = deployment.spec.template.spec.containers[0].env.find(item =>
      item.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret');
    if (entry) {
      entry.valueFrom.secretKeyRef =
        options.readbackSecretKeyRef(structuredClone(entry.valueFrom.secretKeyRef));
    }
  };
  applySecretKeyRefReadback(state.deployment);
  const events = [];
  const apiCalls = [];
  const maps = new Map([[state.configMap.metadata.name, state.configMap]]);
  if (options.activeMap) maps.set(options.activeMap.metadata.name, options.activeMap);
  let createdMap;
  let patchedBody;
  let patched = false;
  let rolloutOptions;
  const execKubectl = (args, settings = {}) => {
    if (args[0] === 'kustomize') {
      return { status: 0, stdout: state.source.rendered, stderr: '' };
    }
    if (args.includes('can-i')) return { status: 0, stdout: 'yes\n', stderr: '' };
    const command = args.findIndex(value => ['get', 'create', 'patch', 'rollout'].includes(value));
    const action = args[command];
    if (command >= 0) {
      assert.equal(args[args.indexOf('--namespace') + 1], 'agentweaver',
        `${action} must name the agentweaver namespace`);
      assert.ok(args.includes('--namespace'), `${action} must name the agentweaver namespace`);
      apiCalls.push({ args, settings });
    }
    if (action === 'get') {
      const resource = args[command + 1];
      const name = args[command + 2];
      if (resource === 'configmaps') {
        const map = maps.get(name);
        if (!map && options.emptyOptionalReadThroughRun && args.includes('--ignore-not-found')) {
          return run(process.execPath, ['-e', ''], settings);
        }
        if (!map && options.emptyRequiredReadThroughRun && !args.includes('--ignore-not-found')) {
          return run(process.execPath, ['-e', ''], settings);
        }
        return { status: 0, stdout: map ? JSON.stringify(map) : '', stderr: '' };
      }
      if (resource === 'deployments') {
        return { status: 0, stdout: JSON.stringify(state.deployment), stderr: '' };
      }
    }
    if (action === 'create') {
      events.push('create-configmap');
      createdMap = JSON.parse(settings.input);
      createdMap.metadata.uid = 'new-provider-map-uid';
      createdMap.metadata.resourceVersion = 'provider-map-rv-1';
      maps.set(createdMap.metadata.name, createdMap);
      return { status: 0, stdout: `configmap/${createdMap.metadata.name}\n`, stderr: '' };
    }
    if (action === 'patch') {
      events.push('patch-deployment');
      if (options.failPatch) return { status: 1, stdout: '', stderr: 'redacted patch failure' };
      const patch = JSON.parse(args[args.indexOf('--patch') + 1]);
      patchedBody = patch;
      for (const operation of patch) {
        if (operation.path.endsWith('/configMapRef/name')) {
          state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name = operation.value;
        } else if (operation.path.endsWith('/env')) {
          state.deployment.spec.template.spec.containers[0].env = operation.value;
        } else if (operation.path === '/spec/template/metadata/annotations') {
          state.deployment.spec.template.metadata.annotations = operation.value;
        }
      }
      state.deployment.metadata.resourceVersion = 'deployment-rv-2';
      state.deployment.metadata.generation = 2;
      applySecretKeyRefReadback(state.deployment);
      state.deployment.status = {
        observedGeneration: 2,
        replicas: 1,
        updatedReplicas: 1,
        readyReplicas: 1,
        availableReplicas: 1,
      };
      patched = true;
      return { status: 0, stdout: JSON.stringify(state.deployment), stderr: '' };
    }
    if (action === 'rollout') {
      events.push('rollout');
      rolloutOptions = settings;
      if (options.failRollout) return { status: 1, stdout: '', stderr: 'redacted rollout failure' };
      return { status: 0, stdout: 'deployment successfully rolled out\n', stderr: '' };
    }
    throw new Error(`Unexpected kubectl command: ${args.slice(command).join(' ')}`);
  };
  const guarded = [];
  const kubeconfigs = [];
  const dependencies = {
    execKubectl,
    execAz: () => { throw new Error('Azure must not be used by the test.'); },
    guardTarget: value => { guarded.push(value); },
    withKubeconfig: (value, runAction) => { kubeconfigs.push(value); return runAction(['--kubeconfig', 'fixture']); },
  };
  return {
    state, maps, events, apiCalls, dependencies, guarded, kubeconfigs,
    get createdMap() { return createdMap; },
    get patched() { return patched; },
    get patchedBody() { return patchedBody; },
    get rolloutOptions() { return rolloutOptions; },
  };
}

function expectProviderError(action, code, field, redactedValue) {
  assert.throws(action, error => {
    assert.ok(error instanceof IdentityBrokerProviderSetupError);
    assert.equal(error.error, code);
    if (field) assert.equal(error.details.field, field);
    if (redactedValue) assert.equal(JSON.stringify(error.toJSON()).includes(redactedValue), false);
    return true;
  });
}

test('renders a deterministic offline plan with explicit secret references and registration URLs', async () => {
  const inputPath = join(dirname(fileURLToPath(import.meta.url)), `.provider-input-${process.pid}.json`);
  const outputPath = join(dirname(fileURLToPath(import.meta.url)), `.provider-plan-${process.pid}.json`);
  writeFileSync(inputPath, JSON.stringify(input), { flag: 'wx' });
  let externalCalls = 0;
  try {
    const result = await setupIdentityBrokerProviders({
      identityBrokerProviderConfig: inputPath,
      identityBrokerProviderMode: 'render',
      identityBrokerProviderOutput: outputPath,
      repoRoot,
      execute: false,
    }, {
      execAz: () => { externalCalls += 1; throw new Error('unexpected Azure access'); },
      execKubectl: () => { externalCalls += 1; throw new Error('unexpected Kubernetes access'); },
    });
    const plan = JSON.parse(readFileSync(outputPath, 'utf8'));
    const secretEnv = plan.deployment.env.find(entry =>
      entry.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret');
    assert.equal(result.mode, 'render');
    assert.equal(plan.configMap.immutable, true);
    assert.equal(plan.configMap.data.IdentityBroker__WebOrigin, input.IdentityBroker.WebOrigin);
    assert.equal(secretEnv.value, undefined);
    assert.deepEqual(secretEnv.valueFrom.secretKeyRef, {
      name: 'github-repo-app-oauth', key: 'oauth-client-secret', optional: false,
    });
    assert.deepEqual(result.registrationChecklist.map(item => [item.field, item.value]), [
      ['Redirect URI', 'https://portal.example.test/auth/github/copilot-app/callback'],
      ['Redirect URI', 'https://portal.example.test/auth/github/repo-app/callback'],
      ['Setup URL', 'https://portal.example.test/auth/github/repo-app/callback'],
    ]);
    assert.equal(externalCalls, 0);
    assert.equal(readFileSync(outputPath, 'utf8'), `${JSON.stringify(plan, null, 2)}\n`);
  } finally {
    unlinkSync(inputPath);
    try { unlinkSync(outputPath); } catch { }
  }
});

test('rejects duplicate, unknown, empty, and incomplete provider input without echoing values', () => {
  expectProviderError(() => parseIdentityBrokerProviderInput(
    '{"IdentityBroker":{"WebOrigin":"https://one.test","WebOrigin":"https://two.test"}}'),
  'identity_broker_provider_input_invalid', '$');
  const unknown = structuredClone(input);
  unknown.IdentityBroker.GitHubRepoApp.PrivateKey = 'do-not-echo-this-value';
  expectProviderError(() => buildIdentityBrokerProviderPlan(unknown, repoRoot),
    'identity_broker_provider_input_invalid', 'IdentityBroker.GitHubRepoApp.PrivateKey',
    'do-not-echo-this-value');
  const empty = structuredClone(input);
  empty.IdentityBroker.CopilotConnection.ClientId = '';
  expectProviderError(() => buildIdentityBrokerProviderPlan(empty, repoRoot),
    'identity_broker_provider_input_invalid', 'IdentityBroker.CopilotConnection.ClientId');
  const partial = structuredClone(input);
  delete partial.IdentityBroker.GitHubRepoApp.AppSlug;
  expectProviderError(() => buildIdentityBrokerProviderPlan(partial, repoRoot),
    'identity_broker_provider_input_invalid', 'IdentityBroker.GitHubRepoApp.AppSlug');
});

test('validates owner roots and native Key Vault secret identifiers', () => {
  const nestedOwner = structuredClone(input);
  nestedOwner.IdentityBroker.CopilotConnection.ProjectsOwnerAddress =
    'https://projects.example.test/api/';
  expectProviderError(() => buildIdentityBrokerProviderPlan(nestedOwner, repoRoot),
    'identity_broker_provider_input_invalid',
    'IdentityBroker.CopilotConnection.ProjectsOwnerAddress');

  const invalidReferences = [
    ['URL-shaped ID', value => {
      value.IdentityBroker.CopilotConnection.ClientSecretReference.Id =
        'https://vault.example.test/secrets/client';
    }, 'IdentityBroker.CopilotConnection.ClientSecretReference.Id'],
    ['Key Vault path', value => {
      value.IdentityBroker.GitHubRepoApp.PrivateKeySecretId = 'repo/app-key';
    }, 'IdentityBroker.GitHubRepoApp.PrivateKeySecretId'],
    ['unsupported version character', value => {
      value.IdentityBroker.CopilotConnection.ClientSecretReference.Version = 'version?1';
    }, 'IdentityBroker.CopilotConnection.ClientSecretReference.Version'],
    ['oversized version', value => {
      value.IdentityBroker.GitHubRepoApp.PrivateKeySecretVersion = 'v'.repeat(257);
    }, 'IdentityBroker.GitHubRepoApp.PrivateKeySecretVersion'],
    ['oversized Key Vault name', value => {
      value.IdentityBroker.GitHubRepoApp.PrivateKeySecretId = 'a'.repeat(128);
    }, 'IdentityBroker.GitHubRepoApp.PrivateKeySecretId'],
  ];
  for (const [name, change, field] of invalidReferences) {
    const invalid = structuredClone(input);
    change(invalid);
    expectProviderError(() => buildIdentityBrokerProviderPlan(invalid, repoRoot),
      'identity_broker_provider_input_invalid', field);
  }

  const boundary = structuredClone(input);
  boundary.IdentityBroker.CopilotConnection.ClientSecretReference.Id = 'a'.repeat(127);
  boundary.IdentityBroker.CopilotConnection.ClientSecretReference.Version = 'v'.repeat(256);
  assert.doesNotThrow(() => buildIdentityBrokerProviderPlan(boundary, repoRoot));
});

test('offline render rejects an omitted provider section when the source has broad secret envFrom', () => {
  const omitted = structuredClone(input);
  delete omitted.IdentityBroker.GitHubRepoApp;
  delete omitted.SecretBindings;
  expectProviderError(() => buildIdentityBrokerProviderPlan(omitted, repoRoot),
    'identity_broker_provider_source_conflict', 'IdentityBroker.GitHubRepoApp');
});

test('activation treats empty projected output from an optional read as absent before creating the map', async () => {
  const fixture = createKubectlFixture({ emptyOptionalReadThroughRun: true });
  const result = await activateIdentityBrokerProviderSetup(input, target, fixture.dependencies);
  assert.equal(result.changed, true);
  assert.equal(result.configMapCreated, true);
  assert.equal(fixture.createdMap.immutable, true);
  assert.equal(result.configMapUid, 'new-provider-map-uid');
  assert.equal(fixture.patched, true);
  assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
  assert.equal(fixture.state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name,
    result.configMap);
  assert.deepEqual(fixture.state.deployment.spec.template.spec.containers[0].envFrom[1], {
    secretRef: { name: 'identity-broker-client-secrets', optional: true },
  });
  const secretEnv = fixture.state.deployment.spec.template.spec.containers[0].env.find(entry =>
    entry.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret');
  assert.equal(secretEnv.value, undefined);
  assert.deepEqual(secretEnv.valueFrom.secretKeyRef, {
    name: 'github-repo-app-oauth', key: 'oauth-client-secret', optional: false,
  });
  assert.deepEqual(fixture.patchedBody.slice(0, 3), [
    { op: 'test', path: '/metadata/uid', value: 'broker-deployment-uid' },
    { op: 'test', path: '/metadata/resourceVersion', value: target.expectedDeploymentResourceVersion },
    {
      op: 'test',
      path: '/spec/template/spec/containers/0/envFrom/0/configMapRef/name',
      value: 'identity-broker-runtime-config-v4',
    },
  ]);
  assert.equal(fixture.apiCalls.every(call =>
    call.args.includes('--namespace') && call.args[call.args.indexOf('--namespace') + 1] === 'agentweaver'), true);
  const missingMapRead = fixture.apiCalls.find(call =>
    call.args.includes('--ignore-not-found') && call.args[call.args.indexOf('get') + 1] === 'configmaps');
  assert.equal(missingMapRead.settings.allowEmptyJson, true);
  assert.equal(fixture.rolloutOptions.timeout, 190_000);
});

test('required preflight reads remain strict when kubectl returns empty projected output', async () => {
  const fixture = createKubectlFixture({ emptyRequiredReadThroughRun: true });
  fixture.maps.delete('identity-broker-runtime-config-v4');
  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, fixture.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_activation_partial');
    assert.equal(error.details.phase, 'preflight');
    assert.match(error.details.cause, /JSON output could not be safely projected/);
    return true;
  });
  assert.deepEqual(fixture.events, []);
});

test('preflight errors expose a bounded cause and redact secret-shaped values', async () => {
  const fixture = createKubectlFixture();
  const secret = ['a'.repeat(12), 'b'.repeat(12), 'c'.repeat(12)].join('.');
  const execKubectl = (args, settings) => {
    if (args.includes('get') && args[args.indexOf('get') + 1] === 'configmaps' &&
        args[args.indexOf('get') + 2] === 'identity-broker-runtime-config-v4') {
      throw new Error(`Read failed; ${secret}; ${'x'.repeat(300)}`);
    }
    return fixture.dependencies.execKubectl(args, settings);
  };
  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, {
    ...fixture.dependencies, execKubectl,
  }), error => {
    assert.equal(error.details.phase, 'preflight');
    assert.ok(error.details.cause.startsWith('Read failed;'));
    assert.equal(error.details.cause.length, 256);
    assert.ok(error.details.cause.includes('[redacted]'));
    assert.ok(!error.details.cause.includes(secret));
    return true;
  });
  assert.deepEqual(fixture.events, []);
});

test('a separate target renders, activates, and preserves provider setup from its own values', async () => {
  const pairs = targetValuePairs(repoRoot, 'awwus2np01');
  const separate = { ...target, resourceGroup: 'awwus2np01' };
  const vaultHost = 'IdentityBroker__SecretRedemption__VaultHost';
  assert.equal(buildIdentityBrokerProviderPlan(input, repoRoot, 'awwus2np01').configMap.data[vaultHost],
    'awwus2np01-kv1.vault.azure.net');
  expectProviderError(() => buildIdentityBrokerProviderPlan(input, repoRoot, 'other'),
    'identity_broker_provider_input_invalid', '--resource-group');

  const fixture = createKubectlFixture({ pairs });
  const result = await activateIdentityBrokerProviderSetup(input, separate, fixture.dependencies);
  assert.equal(result.changed, true);
  assert.equal(fixture.createdMap.data[vaultHost], 'awwus2np01-kv1.vault.azure.net');
  assert.equal(fixture.guarded[0].keyVaultName, 'awwus2np01-kv1');
  assert.equal(fixture.kubeconfigs[0].clusterName, 'awwus2np01-aks');

  const candidate = structuredClone(sourceObjects(pairs).deployment);
  const readConfigMap = name => fixture.maps.get(name);
  assert.equal(preserveIdentityBrokerProviderSetup([candidate], fixture.state.deployment, readConfigMap,
    repoRoot, 'awwus2np01').configMap, result.configMap);
  assert.throws(() => preserveIdentityBrokerProviderSetup([structuredClone(sourceObjects(pairs).deployment)],
    fixture.state.deployment, readConfigMap, repoRoot), IdentityBrokerProviderSetupError);

  const defaultSource = createKubectlFixture();
  await assert.rejects(activateIdentityBrokerProviderSetup(input, separate, defaultSource.dependencies),
    error => error.error === 'identity_broker_provider_source_conflict');
  assert.deepEqual(defaultSource.events, []);
  await assert.rejects(activateIdentityBrokerProviderSetup(input, { ...target, resourceGroup: 'other' },
    createKubectlFixture().dependencies), error => error.details.field === '--resource-group');
});

test('activation is a no-op for the exact current successor and rejects stale revisions or drift', async () => {
  const plan = buildIdentityBrokerProviderPlan(input, repoRoot);
  const activeMap = structuredClone(plan.configMap);
  activeMap.metadata.uid = 'active-map-uid';
  activeMap.metadata.resourceVersion = 'active-map-rv';
  const noOp = createKubectlFixture({ activeMap, activeName: activeMap.metadata.name, providers: true });
  const noOpResult = await activateIdentityBrokerProviderSetup(input, target, noOp.dependencies);
  assert.equal(noOpResult.changed, false);
  assert.deepEqual(noOp.events, []);

  const stale = createKubectlFixture();
  await assert.rejects(activateIdentityBrokerProviderSetup(input, {
    ...target, expectedConfigResourceVersion: 'stale',
  }, stale.dependencies), error => error.error === 'identity_broker_provider_revision_conflict');
  assert.deepEqual(stale.events, []);

  const drift = createKubectlFixture({ drift: true });
  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, drift.dependencies),
    error => error.error === 'identity_broker_provider_source_conflict' &&
      error.details.field === 'Deployment.spec');
  assert.deepEqual(drift.events, []);
});

test('activation accepts reordered secretKeyRef keys on readback and retry', async () => {
  const fixture = createKubectlFixture({
    readbackSecretKeyRef: ref => ({
      key: ref.key,
      name: ref.name,
      optional: ref.optional,
    }),
  });
  const activated = await activateIdentityBrokerProviderSetup(input, target, fixture.dependencies);
  assert.equal(activated.changed, true);

  const retried = await activateIdentityBrokerProviderSetup(input, {
    ...target,
    expectedDeploymentResourceVersion: 'deployment-rv-2',
  }, fixture.dependencies);
  assert.equal(retried.changed, false);
  assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
});

test('activation readback rejects changed secretKeyRef values', async () => {
  for (const [field, value] of [['name', 'different-secret'], ['key', 'different-key'],
    ['optional', true]]) {
    const fixture = createKubectlFixture({
      readbackSecretKeyRef: ref => ({ ...ref, [field]: value }),
    });
    await assert.rejects(activateIdentityBrokerProviderSetup(input, target, fixture.dependencies), error => {
      assert.equal(error.error, 'identity_broker_provider_activation_partial');
      assert.equal(error.details.phase, 'reading_back');
      return true;
    }, `${field} mismatch must fail readback`);
    assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
  }
});

test('managed provider setup pins the OAuth Secret binding but allows non-secret updates', async () => {
  const plan = buildIdentityBrokerProviderPlan(input, repoRoot);
  const activeMap = structuredClone(plan.configMap);
  activeMap.metadata.uid = 'active-map-uid';
  activeMap.metadata.resourceVersion = 'active-map-rv';

  const changedBinding = structuredClone(input);
  changedBinding.SecretBindings.IdentityBroker__GitHubRepoApp__OAuthClientSecret
    .SecretKeyRef.Name = 'github-repo-app-oauth-next';
  const rejected = createKubectlFixture({
    activeMap, activeName: activeMap.metadata.name, providers: true,
  });
  await assert.rejects(activateIdentityBrokerProviderSetup(
    changedBinding, target, rejected.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_source_conflict');
    assert.equal(error.details.field,
      'Deployment.env.IdentityBroker__GitHubRepoApp__OAuthClientSecret');
    return true;
  });
  assert.deepEqual(rejected.events, []);

  const nonSecretUpdate = structuredClone(input);
  nonSecretUpdate.IdentityBroker.CopilotConnection.ClientId = 'updated-copilot-client';
  const accepted = createKubectlFixture({
    activeMap, activeName: activeMap.metadata.name, providers: true,
  });
  const result = await activateIdentityBrokerProviderSetup(nonSecretUpdate, target, accepted.dependencies);
  assert.equal(result.changed, true);
  assert.equal(accepted.state.deployment.spec.template.spec.containers[0].env
    .find(entry => entry.name === 'IdentityBroker__CopilotConnection__ClientId').value,
  'updated-copilot-client');
  assert.deepEqual(accepted.state.deployment.spec.template.spec.containers[0].env
    .find(entry => entry.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret')
    .valueFrom.secretKeyRef, {
    name: 'github-repo-app-oauth', key: 'oauth-client-secret', optional: false,
  });
});

test('a retry reports an existing provider rollout failure instead of returning no-op', async () => {
  const plan = buildIdentityBrokerProviderPlan(input, repoRoot);
  const activeMap = structuredClone(plan.configMap);
  activeMap.metadata.uid = 'active-map-uid';
  activeMap.metadata.resourceVersion = 'active-map-rv';
  const fixture = createKubectlFixture({ activeMap, activeName: activeMap.metadata.name, providers: true });
  fixture.state.deployment.status.readyReplicas = 0;
  fixture.state.deployment.status.availableReplicas = 0;

  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, fixture.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_activation_partial');
    assert.equal(error.details.phase, 'existing_rollout_not_ready');
    assert.equal(error.details.resources.activeConfigMap, activeMap.metadata.name);
    assert.equal(error.details.resources.configMapUid, activeMap.metadata.uid);
    assert.equal(error.details.resources.readyReplicas, 0);
    return true;
  });
  assert.deepEqual(fixture.events, []);
});

test('activation reports a failed patch only after safe readback and keeps the old reference', async () => {
  const fixture = createKubectlFixture({ failPatch: true });
  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, fixture.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_activation_partial');
    assert.equal(error.details.phase, 'activating_deployment');
    assert.equal(error.details.resources.activeConfigMap, 'identity-broker-runtime-config-v4');
    assert.equal(error.details.resources.deploymentResourceVersion, target.expectedDeploymentResourceVersion);
    assert.equal(JSON.stringify(error.toJSON()).includes('redacted patch failure'), false);
    return true;
  });
  assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment']);
  assert.equal(fixture.state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name,
    'identity-broker-runtime-config-v4');
});

test('activation reports the new active map and Deployment readback when rollout fails', async () => {
  const fixture = createKubectlFixture({ failRollout: true });
  const plan = buildIdentityBrokerProviderPlan(input, repoRoot);
  await assert.rejects(activateIdentityBrokerProviderSetup(input, target, fixture.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_activation_partial');
    assert.equal(error.details.phase, 'waiting_for_rollout');
    assert.equal(error.details.resources.activeConfigMap, plan.configMap.metadata.name);
    assert.equal(error.details.resources.configMapUid, 'new-provider-map-uid');
    assert.equal(error.details.resources.deploymentResourceVersion, 'deployment-rv-2');
    assert.equal(error.details.resources.deploymentGeneration, 2);
    assert.equal(error.details.resources.observedGeneration, 2);
    assert.equal(JSON.stringify(error.toJSON()).includes('redacted rollout failure'), false);
    return true;
  });
  assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
  assert.ok(fixture.maps.has('identity-broker-runtime-config-v4'));
  assert.equal(fixture.state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name,
    plan.configMap.metadata.name);
});

function sha256Hex(value) {
  const sort = item => (item && typeof item === 'object' && !Array.isArray(item)
    ? Object.fromEntries(Object.entries(item).sort(([a], [b]) => a.localeCompare(b)).map(([k, v]) => [k, sort(v)]))
    : item);
  return createHash('sha256').update(JSON.stringify(sort(value))).digest('hex');
}

// Historical v3 base ConfigMap data from commit d5871baa627181f0f5043d62b397405fc1232841
// (deploy/k8s/runtime-configs/identity-broker-runtime-config.json before #2636).
const HISTORICAL_V3_BASE_DATA = {
  ConnectionStrings__IdentityBroker: 'Host=agentweaver-pg.postgres.database.azure.com;Database=agentweaver;Username=agentweaver-id-identity-broker;SSL Mode=VerifyFull',
  IdentityBroker__Clients__0__ClientId: 'identity-acceptance-5860d27c-cc2d-4097-8f0a-680316cc5b46',
  IdentityBroker__Clients__0__DisplayName: 'P0 acceptance 5860d27c-cc2d-4097-8f0a-680316cc5b46',
  IdentityBroker__Clients__0__RedirectUris__0: 'http://127.0.0.1:49187/callback',
  IdentityBroker__Clients__0__Resources__0: 'https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/',
  IdentityBroker__Clients__0__Scopes__0: 'openid',
  IdentityBroker__Clients__0__Scopes__1: 'profile',
  IdentityBroker__Clients__0__Scopes__2: 'email',
  IdentityBroker__Clients__0__Scopes__3: 'api.read',
  IdentityBroker__Clients__0__Scopes__4: 'offline_access',
  IdentityBroker__Clients__0__Type: 'Public',
  IdentityBroker__Clients__1__ClientId: 'agentweaver-web',
  IdentityBroker__Clients__1__DisplayName: 'Agentweaver Web',
  IdentityBroker__Clients__1__RedirectUris__0: 'https://portal.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/auth/callback',
  IdentityBroker__Clients__1__Resources__0: 'https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/',
  IdentityBroker__Clients__1__Scopes__0: 'openid',
  IdentityBroker__Clients__1__Scopes__1: 'profile',
  IdentityBroker__Clients__1__Scopes__2: 'email',
  IdentityBroker__Clients__1__Scopes__3: 'api.read',
  IdentityBroker__Clients__1__Scopes__4: 'offline_access',
  IdentityBroker__Clients__1__Scopes__5: 'projects.admin',
  IdentityBroker__Clients__1__Scopes__6: 'projects.orchestrator',
  IdentityBroker__Clients__1__Type: 'Public',
  IdentityBroker__Clients__2__ClientId: 'agentweaver-cli',
  IdentityBroker__Clients__2__DisplayName: 'Agentweaver CLI',
  IdentityBroker__Clients__2__RedirectUris__0: 'http://127.0.0.1:49173/oauth/callback',
  IdentityBroker__Clients__2__Resources__0: 'https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/',
  IdentityBroker__Clients__2__Scopes__0: 'openid',
  IdentityBroker__Clients__2__Scopes__1: 'api.read',
  IdentityBroker__Clients__2__Scopes__2: 'offline_access',
  IdentityBroker__Clients__2__Type: 'Public',
  IdentityBroker__DataProtectionKeyPath: '/var/lib/identity-broker/key-ring',
  IdentityBroker__ExternalProvider__Authority: 'https://login.microsoftonline.com/72f988bf-86f1-41af-91ab-2d7cd011db47/v2.0',
  IdentityBroker__ExternalProvider__ClientId: '3b682024-2c59-4497-aff2-fc6335d12d97',
  IdentityBroker__Issuer: 'https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/',
  IdentityBroker__RunBinding__ProjectsAudience: 'https://projects.agentweaver.io/run-binding',
  IdentityBroker__RunBinding__ProjectsOwnerAddress: 'https://projects-config.agentweaver.svc.cluster.local:8443/',
  IdentityBroker__RunBinding__ProjectsServerCertificateSha256: 'd55bd61d14cd86a3b00a6911d763561bb904000be5b433d065d11d600d6e9fe9',
  IdentityBroker__RunBinding__ProjectsTrustBundleSha256: 'e156c1bdf3fee14ae46ef716267a9cd9a876eee4d22eeaf5b6f2b22e19d8a43a',
  IdentityBroker__RuntimeBootstrap__OrchestratorOwnerAddress: 'https://orchestrator.agentweaver.svc.cluster.local:8443/',
  IdentityBroker__RuntimeBootstrap__EnvironmentOwnerAddress: 'https://environment.agentweaver.svc.cluster.local:8443/',
  IdentityBroker__RuntimeBootstrap__BootstrapLifetime: '00:01:00',
  IdentityBroker__RuntimeBootstrap__SourceLifetime: '00:02:00',
  IdentityBroker__WebOrigin: 'https://portal.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io',
  IdentityBroker__SecretRedemption__Audience: 'https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/',
  IdentityBroker__SecretRedemption__VaultHost: 'agentweaver-kv-v1.vault.azure.net',
  IdentityBroker__SecretRedemption__VaultUri: 'https://agentweaver-kv-v1.vault.azure.net/',
  IdentityBroker__SecretRedemption__WorkloadIdentityClientId: '4ee7e4e8-f5c8-445a-9fa4-5cf13afdb067',
  IdentityBroker__SecretRedemption__WorkloadIdentityTenantId: '72f988bf-86f1-41af-91ab-2d7cd011db47',
  IdentityBroker__SecretRedemption__WorkloadIdentityTokenFilePath: '/var/run/secrets/azure/tokens/azure-identity-token',
};

function buildHistoricalV3State(resourceGroup = 'agentweaver', providerInput = input) {
  const pairs = targetValuePairs(repoRoot, resourceGroup);
  const v4Plan = buildIdentityBrokerProviderPlan(providerInput, repoRoot, resourceGroup);
  const historicalBaseData = JSON.parse(applyTargetValues(JSON.stringify(HISTORICAL_V3_BASE_DATA), pairs));
  const currentBase = sourceObjects(pairs).configMap.data;
  const differingKeys = [...new Set([...Object.keys(historicalBaseData), ...Object.keys(currentBase)])]
    .filter(key => historicalBaseData[key] !== currentBase[key])
    .sort();
  assert.deepEqual(differingKeys, resourceGroup === 'agentweaver'
    ? [
        'IdentityBroker__RuntimeBootstrap__SourceLifetime',
        'IdentityBroker__SecretRedemption__ByokVaultHost',
        'IdentityBroker__SecretRedemption__ByokVaultUri',
      ]
    : [
        'IdentityBroker__RuntimeBootstrap__SourceLifetime',
        'IdentityBroker__SecretRedemption__ByokVaultHost',
      ]);

  const v3ProviderData = {};
  for (const entry of v4Plan.deployment.env) {
    if (Object.hasOwn(entry, 'value')) v3ProviderData[entry.name] = entry.value;
  }
  const sortedV3Data = Object.fromEntries(
    Object.entries({ ...historicalBaseData, ...v3ProviderData }).sort(([a], [b]) => a.localeCompare(b)));
  const v3Name = `identity-broker-runtime-config-v3-${sha256Hex(sortedV3Data).slice(0, 16)}`;
  const v3Map = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: {
      name: v3Name,
      namespace: 'agentweaver',
      uid: 'v3-map-uid',
      resourceVersion: 'v3-map-rv',
      labels: {
        'agentweaver.io/service': 'identity-broker',
        'agentweaver.io/managed-by': 'installer',
        'agentweaver.io/provider-setup': 'true',
      },
    },
    immutable: true,
    data: sortedV3Data,
  };
  const secretEntry = v4Plan.deployment.env.find(e => e.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret');
  const secretKeyRef = secretEntry
    ? { name: secretEntry.valueFrom.secretKeyRef.name, key: secretEntry.valueFrom.secretKeyRef.key }
    : null;
  const v3Fingerprint = sha256Hex({
    configMapName: v3Name,
    configMapDataHash: sha256Hex(sortedV3Data),
    secretKeyRef,
  });
  const fixture = createKubectlFixture({ activeMap: v3Map, activeName: v3Name, pairs });
  fixture.state.deployment.spec.template.spec.containers[0].env.push(...v4Plan.deployment.env);
  fixture.state.deployment.spec.template.metadata.annotations = {
    ...(fixture.state.deployment.spec.template.metadata.annotations ?? {}),
    'agentweaver.io/provider-setup-fingerprint': v3Fingerprint,
  };
  return { fixture, v3Map, v3Name, v3Fingerprint, v4Plan, pairs };
}

test('migrate upgrades historical v3 provider map to v4 for both target renderings and passes preflight', async () => {
  for (const resourceGroup of ['agentweaver', 'awwus2np01']) {
    const { fixture, v3Name, v3Fingerprint, v4Plan, pairs } = buildHistoricalV3State(resourceGroup);
    const migrateTarget = { ...target, resourceGroup };
    const candidateBefore = structuredClone(sourceObjects(pairs).deployment);
    assert.throws(() => preserveIdentityBrokerProviderSetup(
      [candidateBefore], fixture.state.deployment, name => fixture.maps.get(name), repoRoot, resourceGroup),
    error => error.error === 'identity_broker_provider_source_conflict' &&
      error.details.field === 'Deployment.envFrom.configMapRef');

    const result = await setupIdentityBrokerProviders({
      ...migrateTarget,
      identityBrokerProviderMode: 'migrate',
      expectedSourceConfigMap: v3Name,
      expectedSourceFingerprint: v3Fingerprint,
    }, fixture.dependencies);

    assert.equal(result.changed, true);
    assert.equal(result.configMapCreated, true);
    assert.equal(result.deploymentUpdated, true);
    assert.equal(result.previousConfigMap, v3Name);
    assert.equal(result.configMap, v4Plan.configMap.metadata.name);
    assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
    assert.ok(fixture.maps.has(v3Name), 'v3 ConfigMap must be retained');
    assert.equal(fixture.patchedBody.some(op => op.path.endsWith('/env')), false,
      'migrate must not rewrite Deployment env');
    const migratedMap = fixture.maps.get(result.configMap);
    assert.equal(migratedMap.data.IdentityBroker__SecretRedemption__ByokVaultHost,
      v4Plan.configMap.data.IdentityBroker__SecretRedemption__ByokVaultHost);
    assert.equal(Object.hasOwn(migratedMap.data, 'IdentityBroker__SecretRedemption__ByokVaultUri'),
      resourceGroup === 'agentweaver');

    const candidateAfter = structuredClone(sourceObjects(pairs).deployment);
    const preserved = preserveIdentityBrokerProviderSetup(
      [candidateAfter], fixture.state.deployment, name => fixture.maps.get(name), repoRoot, resourceGroup);
    assert.equal(preserved.configMap, result.configMap);

    const noop = await migrateIdentityBrokerProviderSetup({
      ...migrateTarget,
      expectedDeploymentResourceVersion: fixture.state.deployment.metadata.resourceVersion,
      expectedSourceConfigMap: v3Name,
      expectedSourceFingerprint: v3Fingerprint,
    }, fixture.dependencies);
    assert.equal(noop.changed, false);
    assert.equal(noop.configMap, result.configMap);
    assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);
  }
});

test('migrate upgrades a 00:02:00 v4 provider map to 00:10:00, preserves provider settings, and rejects drift', async () => {
  const pairs = targetValuePairs(repoRoot, 'agentweaver');
  const v4Plan = buildIdentityBrokerProviderPlan(input, repoRoot, 'agentweaver');
  const priorV4Data = {
    ...v4Plan.configMap.data,
    IdentityBroker__RuntimeBootstrap__SourceLifetime: '00:02:00',
  };
  const sortedPriorData = Object.fromEntries(
    Object.entries(priorV4Data).sort(([a], [b]) => a.localeCompare(b)));
  const priorV4Name = `identity-broker-runtime-config-v4-${sha256Hex(sortedPriorData).slice(0, 16)}`;
  const priorV4Map = {
    ...structuredClone(v4Plan.configMap),
    metadata: {
      ...structuredClone(v4Plan.configMap.metadata),
      name: priorV4Name,
      uid: 'prior-v4-map-uid',
      resourceVersion: 'prior-v4-map-rv',
    },
    data: sortedPriorData,
  };
  const secretEntry = v4Plan.deployment.env.find(e => e.name === 'IdentityBroker__GitHubRepoApp__OAuthClientSecret');
  const secretKeyRef = { name: secretEntry.valueFrom.secretKeyRef.name, key: secretEntry.valueFrom.secretKeyRef.key };
  const priorV4Fingerprint = sha256Hex({
    configMapName: priorV4Name,
    configMapDataHash: sha256Hex(sortedPriorData),
    secretKeyRef,
  });

  const fixture = createKubectlFixture({ activeMap: priorV4Map, activeName: priorV4Name, pairs });
  fixture.state.deployment.spec.template.spec.containers[0].env.push(...v4Plan.deployment.env);
  fixture.state.deployment.spec.template.metadata.annotations = {
    ...(fixture.state.deployment.spec.template.metadata.annotations ?? {}),
    'agentweaver.io/provider-setup-fingerprint': priorV4Fingerprint,
  };

  // Deploy preflight must reject the 00:02:00 active map against the 00:10:00 canonical source.
  const candidateBefore = structuredClone(sourceObjects(pairs).deployment);
  assert.throws(() => preserveIdentityBrokerProviderSetup(
    [candidateBefore], fixture.state.deployment, name => fixture.maps.get(name), repoRoot, 'agentweaver'),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'ConfigMap.data.IdentityBroker__RuntimeBootstrap__SourceLifetime');

  const result = await setupIdentityBrokerProviders({
    ...target,
    identityBrokerProviderMode: 'migrate',
    expectedSourceConfigMap: priorV4Name,
    expectedSourceFingerprint: priorV4Fingerprint,
  }, fixture.dependencies);

  assert.equal(result.changed, true);
  assert.equal(result.previousConfigMap, priorV4Name);
  assert.equal(result.configMap, v4Plan.configMap.metadata.name);
  assert.notEqual(result.configMap, priorV4Name);
  assert.ok(fixture.maps.has(priorV4Name), 'previous v4 ConfigMap must be retained for rollback');
  assert.equal(fixture.maps.get(result.configMap).data.IdentityBroker__RuntimeBootstrap__SourceLifetime, '00:10:00');
  assert.equal(fixture.patchedBody.some(op => op.path.endsWith('/env')), false,
    'migrate must preserve existing Deployment provider env and SecretKeyRef');

  const candidateAfter = structuredClone(sourceObjects(pairs).deployment);
  const preserved = preserveIdentityBrokerProviderSetup(
    [candidateAfter], fixture.state.deployment, name => fixture.maps.get(name), repoRoot, 'agentweaver');
  assert.equal(preserved.configMap, result.configMap);

  const noop = await migrateIdentityBrokerProviderSetup({
    ...target,
    expectedDeploymentResourceVersion: fixture.state.deployment.metadata.resourceVersion,
    expectedSourceConfigMap: priorV4Name,
    expectedSourceFingerprint: priorV4Fingerprint,
  }, fixture.dependencies);
  assert.equal(noop.changed, false);
  assert.equal(noop.configMap, result.configMap);
  assert.deepEqual(fixture.events, ['create-configmap', 'patch-deployment', 'rollout']);

  // Reject a v4 predecessor that does not have the exact historical 00:02:00 SourceLifetime.
  const currentV4Fixture = createKubectlFixture({
    activeMap: {
      ...structuredClone(v4Plan.configMap),
      metadata: { ...structuredClone(v4Plan.configMap.metadata), uid: 'cur-uid', resourceVersion: 'cur-rv' },
    },
    activeName: v4Plan.configMap.metadata.name,
    pairs,
  });
  currentV4Fixture.state.deployment.spec.template.spec.containers[0].env.push(...v4Plan.deployment.env);
  currentV4Fixture.state.deployment.spec.template.metadata.annotations = {
    ...(currentV4Fixture.state.deployment.spec.template.metadata.annotations ?? {}),
    'agentweaver.io/provider-setup-fingerprint': v4Plan.deployment.podTemplateAnnotations['agentweaver.io/provider-setup-fingerprint'],
  };
  await assert.rejects(migrateIdentityBrokerProviderSetup({
    ...target,
    expectedSourceConfigMap: v4Plan.configMap.metadata.name,
    expectedSourceFingerprint: v4Plan.deployment.podTemplateAnnotations['agentweaver.io/provider-setup-fingerprint'],
  }, currentV4Fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'ConfigMap.data.IdentityBroker__RuntimeBootstrap__SourceLifetime');
});

test('migrate rejects v3 drift, vault tampering, unknown maps, stale revisions, and unready rollouts', async () => {
  // Drift: live v3 map contains ByokVaultHost or tampered VaultHost
  const withByok = buildHistoricalV3State('agentweaver');
  withByok.v3Map.data.IdentityBroker__SecretRedemption__ByokVaultHost = 'tampered.vault.azure.net';
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: withByok.v3Name, expectedSourceFingerprint: withByok.v3Fingerprint },
    withByok.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict');
  assert.deepEqual(withByok.fixture.events, []);

  // Drift: Deployment.spec.replicas changed
  const withDrift = buildHistoricalV3State('agentweaver');
  withDrift.fixture.state.deployment.spec.replicas = 2;
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: withDrift.v3Name, expectedSourceFingerprint: withDrift.v3Fingerprint },
    withDrift.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.spec');
  assert.deepEqual(withDrift.fixture.events, []);

  // Drift: expectedSourceFingerprint mismatch on first run
  const badFingerprint = buildHistoricalV3State('agentweaver');
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: badFingerprint.v3Name, expectedSourceFingerprint: '0'.repeat(64) },
    badFingerprint.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.metadata.annotations.agentweaver.io/provider-setup-fingerprint');
  assert.deepEqual(badFingerprint.fixture.events, []);

  // Stale revision
  const stale = buildHistoricalV3State('agentweaver');
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    {
      ...target,
      expectedConfigResourceVersion: 'stale-rv',
      expectedSourceConfigMap: stale.v3Name,
      expectedSourceFingerprint: stale.v3Fingerprint,
    },
    stale.fixture.dependencies),
  error => error.error === 'identity_broker_provider_revision_conflict' &&
    error.details.field === '--expected-identity-broker-config-resource-version');
  assert.deepEqual(stale.fixture.events, []);

  // Unconfigured base map (unknown for migrate)
  const unconfigured = createKubectlFixture();
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    {
      ...target,
      expectedSourceConfigMap: 'identity-broker-runtime-config-v3-0123456789abcdef',
      expectedSourceFingerprint: '0'.repeat(64),
    },
    unconfigured.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.envFrom.configMapRef');
  assert.deepEqual(unconfigured.events, []);

  // Unready v3 rollout stops before any write
  const unreadyV3 = buildHistoricalV3State('agentweaver');
  unreadyV3.fixture.state.deployment.status.readyReplicas = 0;
  unreadyV3.fixture.state.deployment.status.availableReplicas = 0;
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: unreadyV3.v3Name, expectedSourceFingerprint: unreadyV3.v3Fingerprint },
    unreadyV3.fixture.dependencies),
  error => error.error === 'identity_broker_provider_activation_partial' &&
    error.details.phase === 'existing_rollout_not_ready');
  assert.deepEqual(unreadyV3.fixture.events, []);
});

test('migrate reuses staged v4 map on retry and stops on unready active v4 rollout', async () => {
  const { fixture, v3Name, v3Fingerprint, v4Plan } = buildHistoricalV3State('agentweaver');
  const stagedV4 = structuredClone(v4Plan.configMap);
  stagedV4.metadata.uid = 'staged-v4-uid';
  stagedV4.metadata.resourceVersion = 'staged-v4-rv';
  fixture.maps.set(stagedV4.metadata.name, stagedV4);

  const retried = await migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: v3Name, expectedSourceFingerprint: v3Fingerprint },
    fixture.dependencies);
  assert.equal(retried.changed, true);
  assert.equal(retried.configMapCreated, false);
  assert.equal(retried.configMap, stagedV4.metadata.name);
  assert.equal(retried.configMapUid, 'staged-v4-uid');
  assert.deepEqual(fixture.events, ['patch-deployment', 'rollout']);

  fixture.state.deployment.status.readyReplicas = 0;
  fixture.state.deployment.status.availableReplicas = 0;
  await assert.rejects(migrateIdentityBrokerProviderSetup({
    ...target,
    expectedDeploymentResourceVersion: fixture.state.deployment.metadata.resourceVersion,
    expectedSourceConfigMap: v3Name,
    expectedSourceFingerprint: v3Fingerprint,
  }, fixture.dependencies), error => error.error === 'identity_broker_provider_activation_partial' &&
    error.details.phase === 'existing_rollout_not_ready' &&
    error.details.resources.activeConfigMap === stagedV4.metadata.name);

  const failing = buildHistoricalV3State('agentweaver');
  const failingFixture = createKubectlFixture({
    activeMap: failing.v3Map,
    activeName: failing.v3Name,
    failRollout: true,
  });
  failingFixture.state.deployment.spec.template.spec.containers[0].env.push(...failing.v4Plan.deployment.env);
  failingFixture.state.deployment.spec.template.metadata.annotations = {
    ...(failingFixture.state.deployment.spec.template.metadata.annotations ?? {}),
    'agentweaver.io/provider-setup-fingerprint': failing.v3Fingerprint,
  };
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: failing.v3Name, expectedSourceFingerprint: failing.v3Fingerprint },
    failingFixture.dependencies), error => {
    assert.equal(error.error, 'identity_broker_provider_activation_partial');
    assert.equal(error.details.phase, 'waiting_for_rollout');
    assert.equal(error.details.resources.activeConfigMap, failing.v4Plan.configMap.metadata.name);
    assert.equal(error.details.resources.deploymentResourceVersion, 'deployment-rv-2');
    return true;
  });
  assert.ok(failingFixture.maps.has(failing.v3Name), 'v3 ConfigMap must be retained on rollout failure');

  // Two valid v3 predecessors exist in the namespace: mismatch on first execution or replay is rejected
  const otherInput = structuredClone(input);
  otherInput.IdentityBroker.CopilotConnection.ClientId = 'other-copilot-client-id';
  const otherV3 = buildHistoricalV3State('agentweaver', otherInput);
  const otherV4Plan = buildIdentityBrokerProviderPlan(otherInput, repoRoot);
  const otherV4Map = structuredClone(otherV4Plan.configMap);
  otherV4Map.metadata.uid = 'other-v4-uid';
  otherV4Map.metadata.resourceVersion = 'other-v4-rv';

  const twoPredecessors = buildHistoricalV3State('agentweaver');
  twoPredecessors.fixture.maps.set(otherV3.v3Name, otherV3.v3Map);
  twoPredecessors.fixture.maps.set(otherV4Map.metadata.name, otherV4Map);
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: otherV3.v3Name, expectedSourceFingerprint: otherV3.v3Fingerprint },
    twoPredecessors.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.envFrom.configMapRef');

  twoPredecessors.fixture.state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name =
    otherV4Map.metadata.name;
  twoPredecessors.fixture.state.deployment.spec.template.spec.containers[0].env = [
    ...twoPredecessors.fixture.state.deployment.spec.template.spec.containers[0].env.filter(e =>
      !otherV4Plan.deployment.env.some(p => p.name === e.name)),
    ...otherV4Plan.deployment.env,
  ];
  twoPredecessors.fixture.state.deployment.spec.template.metadata.annotations[
    'agentweaver.io/provider-setup-fingerprint'] =
    otherV4Plan.deployment.podTemplateAnnotations['agentweaver.io/provider-setup-fingerprint'];
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    {
      ...target,
      expectedSourceConfigMap: twoPredecessors.v3Name,
      expectedSourceFingerprint: twoPredecessors.v3Fingerprint,
    },
    twoPredecessors.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.envFrom.configMapRef');

  // Replay rejects same ConfigMap name/data when only SecretKeyRef was replaced before retry
  const rotatedSecretInput = structuredClone(input);
  rotatedSecretInput.SecretBindings.IdentityBroker__GitHubRepoApp__OAuthClientSecret.SecretKeyRef.Key =
    'rotated-oauth-client-secret';
  const rotatedV4Plan = buildIdentityBrokerProviderPlan(rotatedSecretInput, repoRoot);
  const rotatedReplay = buildHistoricalV3State('agentweaver');
  const rotatedV4Map = structuredClone(rotatedV4Plan.configMap);
  rotatedV4Map.metadata.uid = 'rotated-v4-uid';
  rotatedV4Map.metadata.resourceVersion = 'rotated-v4-rv';
  rotatedReplay.fixture.maps.set(rotatedV4Map.metadata.name, rotatedV4Map);
  rotatedReplay.fixture.state.deployment.spec.template.spec.containers[0].envFrom[0].configMapRef.name =
    rotatedV4Map.metadata.name;
  rotatedReplay.fixture.state.deployment.spec.template.spec.containers[0].env = [
    ...rotatedReplay.fixture.state.deployment.spec.template.spec.containers[0].env.filter(e =>
      !rotatedV4Plan.deployment.env.some(p => p.name === e.name)),
    ...rotatedV4Plan.deployment.env,
  ];
  rotatedReplay.fixture.state.deployment.spec.template.metadata.annotations[
    'agentweaver.io/provider-setup-fingerprint'] =
    rotatedV4Plan.deployment.podTemplateAnnotations['agentweaver.io/provider-setup-fingerprint'];
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    {
      ...target,
      expectedSourceConfigMap: rotatedReplay.v3Name,
      expectedSourceFingerprint: rotatedReplay.v3Fingerprint,
    },
    rotatedReplay.fixture.dependencies),
  error => error.error === 'identity_broker_provider_source_conflict' &&
    error.details.field === 'Deployment.metadata.annotations.agentweaver.io/provider-setup-fingerprint');

  // Total replicas mismatch (old-ready/new-unready overlap) is rejected before write and on readback
  const overlapPre = buildHistoricalV3State('agentweaver');
  overlapPre.fixture.state.deployment.status.replicas = 2;
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    { ...target, expectedSourceConfigMap: overlapPre.v3Name, expectedSourceFingerprint: overlapPre.v3Fingerprint },
    overlapPre.fixture.dependencies),
  error => error.error === 'identity_broker_provider_activation_partial' &&
    error.details.phase === 'existing_rollout_not_ready');
  assert.deepEqual(overlapPre.fixture.events, []);

  const overlapReadback = buildHistoricalV3State('agentweaver');
  const origExecOverlap = overlapReadback.fixture.dependencies.execKubectl;
  let patchedOverlap = false;
  await assert.rejects(migrateIdentityBrokerProviderSetup(
    {
      ...target,
      expectedSourceConfigMap: overlapReadback.v3Name,
      expectedSourceFingerprint: overlapReadback.v3Fingerprint,
    }, {
      ...overlapReadback.fixture.dependencies,
      execKubectl: (args, settings) => {
        const res = origExecOverlap(args, settings);
        if (args.includes('patch')) patchedOverlap = true;
        if (patchedOverlap && args.includes('get') && args.includes('deployments')) {
          const dep = JSON.parse(res.stdout);
          dep.status.replicas = 2;
          return { ...res, stdout: JSON.stringify(dep) };
        }
        return res;
      },
    }), error => error.error === 'identity_broker_provider_activation_partial' &&
    error.details.phase === 'reading_back');

  // Final readback rejects a superseding rollout whose generation or UID differs from patch response
  for (const mutate of [
    dep => { dep.metadata.generation = 3; dep.status.observedGeneration = 3; },
    dep => { dep.metadata.uid = 'superseding-uid'; },
  ]) {
    const superseded = buildHistoricalV3State('agentweaver');
    const origExec = superseded.fixture.dependencies.execKubectl;
    let sawPatch = false;
    await assert.rejects(migrateIdentityBrokerProviderSetup(
      {
        ...target,
        expectedSourceConfigMap: superseded.v3Name,
        expectedSourceFingerprint: superseded.v3Fingerprint,
      }, {
        ...superseded.fixture.dependencies,
        execKubectl: (args, settings) => {
          const res = origExec(args, settings);
          if (args.includes('patch')) sawPatch = true;
          if (sawPatch && args.includes('get') && args.includes('deployments')) {
            const dep = JSON.parse(res.stdout);
            mutate(dep);
            return { ...res, stdout: JSON.stringify(dep) };
          }
          return res;
        },
      }), error => error.error === 'identity_broker_provider_activation_partial' &&
      error.details.phase === 'reading_back');
  }
});
