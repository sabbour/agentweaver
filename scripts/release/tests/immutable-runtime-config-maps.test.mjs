import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import test from 'node:test';

import {
  AGENTHOST_CONFIG_MAP_REVISION_NAME,
  AGENTHOST_CONFIG_MAP_SETTING,
  agentHostRuntimeConfigMapName,
  ensureDesiredAgentHostRuntimeConfigMap,
  finalizeAgentHostRuntimeConfigMap,
  findImmutableRuntimeConfigMapReplacements,
  replaceImmutableRuntimeConfigMaps,
  resolveActiveAgentHostConfigMap,
} from '../immutable-runtime-config-maps.mjs';
import { activateOrchestratorRuntimeConfig } from '../deploy-kustomize.mjs';

const namespace = 'agentweaver';
const name = 'projects-config-runtime-config';
const testScratchRoot = path.resolve('.test-scratch', 'release-tests');

function desiredMap(name, value) {
  return {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name, namespace },
    immutable: true,
    data: { Setting: value },
  };
}

// A minimal API server records what kubectl actually sends, so an invalid CLI flag or a
// dropped request body fails here instead of only on a live cluster.
async function startApiServer(statusFor) {
  const requests = [];
  const server = http.createServer((request, response) => {
    let body = '';
    request.on('data', chunk => { body += chunk; });
    request.on('end', () => {
      requests.push({ method: request.method, url: request.url, body });
      const status = statusFor(request);
      response.statusCode = status;
      response.setHeader('content-type', 'application/json');
      response.end(JSON.stringify(status < 300
        ? { kind: 'Status', apiVersion: 'v1', status: 'Success' }
        : { kind: 'Status', apiVersion: 'v1', status: 'Failure', reason: 'Conflict', code: status,
          message: 'Precondition failed: UID in precondition does not match' }));
    });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  fs.mkdirSync(testScratchRoot, { recursive: true });
  const directory = path.join(
    testScratchRoot, `immutable-map-${process.pid}-${Math.random().toString(16).slice(2)}`,
  );
  fs.mkdirSync(directory);
  const kubeconfig = path.join(directory, 'config');
  fs.writeFileSync(kubeconfig, [
    'apiVersion: v1', 'kind: Config',
    'clusters:', '- name: test', '  cluster:', `    server: http://127.0.0.1:${server.address().port}`,
    'contexts:', '- name: test', '  context:', '    cluster: test', '    user: test',
    'current-context: test', 'users:', '- name: test', '  user: {}', '',
  ].join('\n'));
  return {
    requests,
    kubeconfig,
    async close() {
      await new Promise(resolve => server.close(resolve));
      fs.rmSync(directory, { recursive: true, force: true });
    },
  };
}

function runKubectl(kubeconfig, args, input) {
  return new Promise((resolve, reject) => {
    const child = spawn('kubectl', ['--kubeconfig', kubeconfig, '--namespace', namespace, ...args]);
    let stdout = '';
    let stderr = '';
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', reject);
    child.on('close', status => resolve({ status, stdout, stderr }));
    child.stdin.end(input ?? '');
  });
}

// Plans one replacement, then runs the guarded delete through real kubectl while the
// live reads and the create stay scripted.
async function replaceWithRealDelete(api) {
  const desired = desiredMap(name, 'new');
  const live = {
    ...desiredMap(name, 'old'),
    metadata: { name, namespace, uid: 'live-uid', resourceVersion: '42' },
  };
  const calls = [];
  let created;
  const run = (command, args, settings = {}) => {
    calls.push({ args, input: settings.input });
    if (args[0] === 'get' && args.includes('--output=name')) return `configmap/${args[2]}`;
    if (args[0] === 'get') {
      const current = args[2] === name ? (created ?? live) : desiredMap(args[2], 'same');
      return JSON.stringify(settings.projectJson(current));
    }
    if (args[0] === 'create') {
      created = JSON.parse(settings.input);
      return '';
    }
    throw new Error(`unexpected kubectl ${args.join(' ')}`);
  };
  const replacements = findImmutableRuntimeConfigMapReplacements({
    items: [
      desired,
      desiredMap('agenthost-runtime-v1', 'same'),
      desiredMap('environment-runtime-config', 'same'),
      desiredMap('gateway-runtime-config', 'same'),
      desiredMap('orchestrator-runtime-config', 'same'),
    ],
  }, namespace, { root: '.', run });
  assert.deepEqual(replacements.map(resource => resource.metadata.name), [name]);

  const pending = [];
  const runWithRealDelete = (command, args, settings = {}) => {
    if (args[0] !== 'delete') return run(command, args, settings);
    calls.push({ args, input: settings.input });
    pending.push(runKubectl(api.kubeconfig, args, settings.input));
    return '';
  };
  replaceImmutableRuntimeConfigMaps(replacements, namespace, { root: '.', run: runWithRealDelete });
  return { calls, created, results: await Promise.all(pending) };
}

test('guarded ConfigMap delete sends uid and resourceVersion preconditions through real kubectl', async () => {
  const api = await startApiServer(() => 200);
  try {
    const { calls, created, results } = await replaceWithRealDelete(api);
    assert.deepEqual(results.map(result => result.status), [0], results.map(result => result.stderr).join('\n'));
    assert.deepEqual(api.requests.map(({ method, url }) => [method, url]), [
      ['DELETE', `/api/v1/namespaces/${namespace}/configmaps/${name}`],
    ]);
    assert.deepEqual(JSON.parse(api.requests[0].body), {
      kind: 'DeleteOptions',
      apiVersion: 'v1',
      preconditions: { uid: 'live-uid', resourceVersion: '42' },
    });
    const order = calls.map(({ args }) => args[0]).filter(verb => verb === 'delete' || verb === 'create');
    assert.deepEqual(order, ['delete', 'create']);
    assert.equal(created.data.Setting, 'new');
  } finally {
    await api.close();
  }
});

test('kubectl reports a failed guarded delete when the live ConfigMap changed', async () => {
  const api = await startApiServer(() => 409);
  try {
    const { results } = await replaceWithRealDelete(api);
    assert.notEqual(results[0].status, 0);
    assert.match(results[0].stderr, /Precondition failed|Conflict|409/);
  } finally {
    await api.close();
  }
});

test('run-binding replacement scope allows only its two runtime ConfigMaps', () => {
  const replaceableNames = new Set([
    'identity-broker-runtime-config-v4',
    'projects-config-runtime-config',
  ]);
  const desired = [
    ...[...replaceableNames].map(name => desiredMap(name, 'new')),
    desiredMap('agenthost-runtime-v1', 'same'),
  ];
  const run = (_command, args, settings = {}) => {
    const name = args[2];
    if (args[0] !== 'get') throw new Error(`unexpected kubectl ${args.join(' ')}`);
    if (args.includes('--output=name')) return `configmap/${name}`;
    const live = desiredMap(name, replaceableNames.has(name) ? 'old' : 'same');
    live.metadata.uid = `uid-${name}`;
    live.metadata.resourceVersion = '42';
    return JSON.stringify(settings.projectJson(live));
  };
  const replacements = findImmutableRuntimeConfigMapReplacements(
    { items: desired }, namespace, { root: '.', run, replaceableNames },
  );
  assert.deepEqual(replacements.map(resource => resource.metadata.name), [...replaceableNames]);

  const driftOutsideScope = [
    ...desired,
    desiredMap('gateway-runtime-config', 'new'),
  ];
  assert.throws(() => findImmutableRuntimeConfigMapReplacements(
    { items: driftOutsideScope }, namespace, {
      root: '.',
      run: (_command, args, settings = {}) => {
        const name = args[2];
        if (args.includes('--output=name')) return `configmap/${name}`;
        const live = desiredMap(name, name === 'gateway-runtime-config' ? 'old' :
          replaceableNames.has(name) ? 'old' : 'same');
        live.metadata.uid = `uid-${name}`;
        live.metadata.resourceVersion = '42';
        return JSON.stringify(settings.projectJson(live));
      },
      replaceableNames,
    }),
  /Not eligible for guarded replacement: gateway-runtime-config/);
});

test('Orchestrator replacement drains all consumers, waits, and rechecks before guarded write', async () => {
  const targetName = 'orchestrator-runtime-config';
  const desired = desiredMap(targetName, 'new');
  const live = {
    ...desiredMap(targetName, 'old'),
    metadata: { name: targetName, namespace, uid: 'orchestrator-map-uid', resourceVersion: '42' },
  };
  let replicas = 0;
  let consumer = {
    metadata: { name: 'custom-orchestrator-consumer', labels: { unrelated: 'true' } },
    status: { phase: 'Running' },
    spec: { containers: [{
      name: 'consumer', envFrom: [{ configMapRef: { name: targetName } }],
    }] },
  };
  const liveCalls = [];
  const planRun = (_command, args, settings = {}) => {
    if (args[0] === 'get' && args.includes('--output=name')) return `configmap/${targetName}`;
    if (args[0] === 'get') return JSON.stringify(settings.projectJson(live));
    throw new Error(`unexpected planning kubectl ${args.join(' ')}`);
  };
  const [replacement] = findImmutableRuntimeConfigMapReplacements(
    { items: [desired] }, namespace, {
      root: '.', run: planRun, replaceableNames: new Set([targetName]),
    },
  );
  const exec = (_command, args) => {
    liveCalls.push(args);
    if (args[0] === 'get' && args[1] === 'configmap') {
      return { status: 0, stdout: JSON.stringify(live), stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'deployment') {
      return {
        status: 0,
        stdout: JSON.stringify({ metadata: { name: 'orchestrator' }, spec: { replicas } }),
        stderr: '',
      };
    }
    if (args[0] === 'get' && args[1] === 'pods') {
      return { status: 0, stdout: JSON.stringify({ items: consumer ? [consumer] : [] }), stderr: '' };
    }
    throw new Error(`unexpected live kubectl ${args.join(' ')}`);
  };
  const writeCalls = [];
  let created = false;
  const mapRun = (_command, args, settings = {}) => {
    writeCalls.push({ args, input: settings.input });
    if (args[0] === 'delete') return '';
    if (args[0] === 'create') {
      created = true;
      return '';
    }
    if (args[0] === 'get') {
      return JSON.stringify(settings.projectJson(created ? desired : live));
    }
    throw new Error(`unexpected replacement kubectl ${args.join(' ')}`);
  };
  const sleeps = [];
  await activateOrchestratorRuntimeConfig(exec, 'ctx', '.', desired, replacement, false, async value => {
    sleeps.push(value);
    if (value === 5_000) consumer = undefined;
  }, () => {}, mapRun, () => sleeps.reduce((sum, value) => sum + value, 0));

  assert.deepEqual(sleeps, [5_000, 70_000]);
  assert.equal(replicas, 0);
  assert.equal(liveCalls.some(call => call[0] === 'scale'), false);
  assert.deepEqual(writeCalls.map(call => call.args[0]), ['delete', 'create', 'get']);
  const deleteIndex = liveCalls.findLastIndex(call => call[0] === 'get' && call[1] === 'pods');
  assert.ok(deleteIndex >= 0, 'consumer absence must be checked again after the cache wait');
  assert.match(writeCalls[0].input, /orchestrator-map-uid/);
});

test('failed Orchestrator create leaves it stopped and an exact retry repairs the missing map', async () => {
  const targetName = 'orchestrator-runtime-config';
  const desired = desiredMap(targetName, 'new');
  let live;
  let replicas = 0;
  let createFails = true;
  const exec = (_command, args) => {
    if (args[0] === 'get' && args[1] === 'configmap') {
      return { status: 0, stdout: live ? JSON.stringify(live) : '', stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'deployment') {
      return {
        status: 0, stdout: JSON.stringify({ metadata: { name: 'orchestrator' }, spec: { replicas } }), stderr: '',
      };
    }
    if (args[0] === 'get' && args[1] === 'pods') {
      return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
    }
    if (args[0] === 'scale') {
      replicas = 0;
      return { status: 0, stdout: '', stderr: '' };
    }
    throw new Error(`unexpected live kubectl ${args.join(' ')}`);
  };
  const mapRun = (_command, args, settings = {}) => {
    if (args[0] === 'create') {
      if (createFails) throw new Error('simulated create failure');
      live = JSON.parse(settings.input);
      return '';
    }
    if (args[0] === 'get') return JSON.stringify(settings.projectJson(live));
    throw new Error(`unexpected replacement kubectl ${args.join(' ')}`);
  };
  await assert.rejects(activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, undefined, true, async () => {}, () => {}, mapRun,
  ), /simulated create failure/);
  assert.equal(replicas, 0);

  createFails = false;
  await activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, undefined, true, async () => {}, () => {}, mapRun,
  );
  assert.equal(live.data.Setting, 'new');
});

test('an exact active Orchestrator map does not create an outage', async () => {
  const desired = desiredMap('orchestrator-runtime-config', 'same');
  const calls = [];
  const exec = (_command, args) => {
    calls.push(args);
    return { status: 0, stdout: JSON.stringify(desired), stderr: '' };
  };
  let sleeps = 0;
  await activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, undefined, false, async () => { sleeps += 1; },
    () => {}, () => assert.fail('no write expected'),
  );
  assert.equal(sleeps, 0);
  assert.deepEqual(calls.map(call => call.slice(0, 3)), [
    ['get', 'configmap', 'orchestrator-runtime-config'],
  ]);
});

test('a running Orchestrator fails closed instead of scaling itself for map repair', async () => {
  const desired = desiredMap('orchestrator-runtime-config', 'new');
  const live = desiredMap('orchestrator-runtime-config', 'old');
  const calls = [];
  const exec = (_command, args) => {
    calls.push(args);
    if (args[0] === 'get' && args[1] === 'configmap') {
      return { status: 0, stdout: JSON.stringify(live), stderr: '' };
    }
    return {
      status: 0,
      stdout: JSON.stringify({ metadata: { name: 'orchestrator' }, spec: { replicas: 2 } }),
      stderr: '',
    };
  };
  await assert.rejects(activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, undefined, false, async () => {},
    () => {}, () => assert.fail('no write expected'),
  ), /must already be stopped at zero/);
  assert.equal(calls.some(call => call[0] === 'scale'), false);
});

test('a consumer that appears during the cache wait blocks the Orchestrator write', async () => {
  const desired = desiredMap('orchestrator-runtime-config', 'new');
  const live = desiredMap('orchestrator-runtime-config', 'old');
  let consumerAppeared = false;
  const writes = [];
  const exec = (_command, args) => {
    if (args[0] === 'get' && args[1] === 'configmap') {
      return { status: 0, stdout: JSON.stringify(live), stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'deployment') {
      return {
        status: 0,
        stdout: JSON.stringify({ metadata: { name: 'orchestrator' }, spec: { replicas: 0 } }),
        stderr: '',
      };
    }
    if (args[0] === 'get' && args[1] === 'pods') {
      return {
        status: 0,
        stdout: JSON.stringify({
          items: consumerAppeared ? [{
            status: { phase: 'Running' },
            spec: { containers: [{
              envFrom: [{ configMapRef: { name: 'orchestrator-runtime-config' } }],
            }] },
          }] : [],
        }),
        stderr: '',
      };
    }
    throw new Error(`unexpected kubectl ${args.join(' ')}`);
  };
  await assert.rejects(activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, undefined, false, async milliseconds => {
      if (milliseconds === 70_000) consumerAppeared = true;
    }, () => {}, (_command, args) => {
      writes.push(args);
      return '';
    },
  ), /An active Pod still consumes/);
  assert.deepEqual(writes, []);
});

test('settled exact retry recreates a missing Orchestrator map after a failed create', async () => {
  const desired = desiredMap('orchestrator-runtime-config', 'new');
  let live = {
    ...desiredMap('orchestrator-runtime-config', 'old'),
    metadata: { name: 'orchestrator-runtime-config', namespace, uid: 'old-uid', resourceVersion: '42' },
  };
  let createAttempts = 0;
  let readbacks = 0;
  const exec = (_command, args) => {
    if (args[0] === 'get' && args[1] === 'configmap') {
      return { status: 0, stdout: live ? JSON.stringify(live) : '', stderr: '' };
    }
    if (args[0] === 'get' && args[1] === 'deployment') {
      return {
        status: 0,
        stdout: JSON.stringify({ metadata: { name: 'orchestrator' }, spec: { replicas: 0 } }),
        stderr: '',
      };
    }
    if (args[0] === 'get' && args[1] === 'pods') {
      return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
    }
    throw new Error(`unexpected live kubectl ${args.join(' ')}`);
  };
  const mapRun = (_command, args, settings = {}) => {
    if (args[0] === 'delete') {
      live = undefined;
      return '';
    }
    if (args[0] === 'create') {
      createAttempts += 1;
      if (createAttempts === 1) throw new Error('simulated create failure');
      live = JSON.parse(settings.input);
      return '';
    }
    if (args[0] === 'get') {
      readbacks += 1;
      return JSON.stringify(settings.projectJson(live));
    }
    throw new Error(`unexpected replacement kubectl ${args.join(' ')}`);
  };
  const [replacement] = findImmutableRuntimeConfigMapReplacements(
    { items: [desired] }, namespace, {
      root: '.',
      run: (_command, args, settings = {}) => args.includes('--output=name')
        ? 'configmap/orchestrator-runtime-config'
        : JSON.stringify(settings.projectJson(live)),
      replaceableNames: new Set(['orchestrator-runtime-config']),
    },
  );
  const noWait = async () => {};
  await assert.rejects(activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, replacement, false, noWait, () => {}, mapRun,
  ), /simulated create failure/);
  assert.equal(live, undefined);

  await activateOrchestratorRuntimeConfig(
    exec, 'ctx', '.', desired, false, true, noWait, () => {}, mapRun,
  );
  assert.equal(createAttempts, 2);
  assert.equal(readbacks, 1, 'the retry must read back the recreated map before owner restoration');
  assert.equal(live.data.Setting, 'new');
});

test('AgentHost ConfigMap revision name is content-derived, ignores metadata/key order, and changes on data/binaryData edits', () => {
  const base = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'agenthost-runtime-v1', namespace, labels: { a: '1' } },
    immutable: true,
    data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}', extra: 'one' },
    binaryData: { b: 'AQI=', a: 'AQ==' },
  };
  const reordered = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'other-name', namespace, annotations: { note: 'ignored' } },
    immutable: false,
    data: { extra: 'one', 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}' },
    binaryData: { a: 'AQ==', b: 'AQI=' },
  };
  const nameA = agentHostRuntimeConfigMapName(base);
  const nameB = agentHostRuntimeConfigMapName(reordered);
  assert.match(nameA, AGENTHOST_CONFIG_MAP_REVISION_NAME);
  assert.equal(nameA, nameB);

  const changedData = { ...base, data: { ...base.data, extra: 'two' } };
  const changedBinary = { ...base, binaryData: { a: 'AQ==', b: 'AQM=' } };
  assert.notEqual(agentHostRuntimeConfigMapName(changedData), nameA);
  assert.notEqual(agentHostRuntimeConfigMapName(changedBinary), nameA);
});

test('finalizeAgentHostRuntimeConfigMap renames the logical map and sets Deployment/environment literal env', () => {
  const resources = [
    {
      apiVersion: 'v1',
      kind: 'ConfigMap',
      metadata: { name: 'agenthost-runtime-v1', namespace },
      immutable: true,
      data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}' },
    },
    {
      apiVersion: 'v1',
      kind: 'ConfigMap',
      metadata: { name: 'environment-runtime-config', namespace },
      immutable: true,
      data: { [AGENTHOST_CONFIG_MAP_SETTING]: 'agenthost-runtime-v1' },
    },
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name: 'environment', namespace },
      spec: {
        template: {
          spec: {
            containers: [{
              name: 'environment',
              env: [{ name: AGENTHOST_CONFIG_MAP_SETTING, value: 'agenthost-runtime-v1' }],
            }],
          },
        },
      },
    },
  ];
  const { configMap, revisionName } = finalizeAgentHostRuntimeConfigMap(resources, { namespace });
  assert.match(revisionName, AGENTHOST_CONFIG_MAP_REVISION_NAME);
  assert.equal(configMap.metadata.name, revisionName);
  assert.equal(resources[1].data[AGENTHOST_CONFIG_MAP_SETTING], undefined);
  assert.equal(
    resources[2].spec.template.spec.containers[0].env.find(e => e.name === AGENTHOST_CONFIG_MAP_SETTING)?.value,
    revisionName,
  );
});

test('ensureDesiredAgentHostRuntimeConfigMap reuses matching revisions, handles AlreadyExists race, and rejects mismatch or mutable objects without deleting', () => {
  const desired = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'agenthost-runtime-v1', namespace },
    immutable: true,
    data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}' },
  };
  desired.metadata.name = agentHostRuntimeConfigMapName(desired);
  const revisionName = desired.metadata.name;

  // Concurrent AlreadyExists race with matching object succeeds on readback.
  let live;
  const raceExec = (_cmd, args, opts) => {
    if (args[0] === 'get' && args[1] === 'configmap' && args[2] === revisionName) {
      return { status: 0, stdout: live ? JSON.stringify(live) : '', stderr: '' };
    }
    if (args[0] === 'create') {
      live = JSON.parse(opts.input);
      return { status: 1, stdout: '', stderr: `Error from server (AlreadyExists): configmaps "${revisionName}" already exists` };
    }
    throw new Error(`unexpected ${args.join(' ')}`);
  };
  const raced = ensureDesiredAgentHostRuntimeConfigMap(desired, namespace, { exec: raceExec, context: 'ctx', root: '.' });
  assert.equal(raced.metadata.name, revisionName);

  // Reuse existing matching object without create or delete.
  const reuseCalls = [];
  const reused = ensureDesiredAgentHostRuntimeConfigMap(desired, namespace, {
    exec: (_cmd, args) => {
      reuseCalls.push(args[0]);
      return { status: 0, stdout: JSON.stringify(desired), stderr: '' };
    },
    context: 'ctx',
    root: '.',
  });
  assert.deepEqual(reuseCalls, ['get']);
  assert.equal(reused.metadata.name, revisionName);

  // Reject mutable or differing data without deleting.
  for (const badLive of [
    { ...desired, immutable: false },
    { ...desired, data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":9}}' } },
  ]) {
    const badCalls = [];
    assert.throws(() => ensureDesiredAgentHostRuntimeConfigMap(desired, namespace, {
      exec: (_cmd, args) => {
        badCalls.push(args[0]);
        return { status: 0, stdout: JSON.stringify(badLive), stderr: '' };
      },
      context: 'ctx',
      root: '.',
    }));
    assert.deepEqual(badCalls, ['get']);
  }
});

test('resolveActiveAgentHostConfigMap handles fresh, revisioned, legacy, interrupted restore-marker, and rejects malformed/missing', () => {
  assert.equal(resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: undefined,
    liveEnvironmentConfig: undefined,
  }), undefined);

  const revMap = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'agenthost-runtime-v1', namespace },
    immutable: true,
    data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}' },
  };
  revMap.metadata.name = agentHostRuntimeConfigMapName(revMap);
  const revDep = {
    spec: {
      template: {
        spec: {
          containers: [{ name: 'environment', env: [{ name: AGENTHOST_CONFIG_MAP_SETTING, value: revMap.metadata.name }] }],
        },
      },
    },
  };
  const resolvedRev = resolveActiveAgentHostConfigMap({
    exec: (_cmd, args) => ({ status: 0, stdout: args[2] === revMap.metadata.name ? JSON.stringify(revMap) : '', stderr: '' }),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: revDep,
    liveEnvironmentConfig: undefined,
  });
  assert.equal(resolvedRev.metadata.name, revMap.metadata.name);

  // Interrupted restore-marker on legacy template falls back to agenthost-runtime-v1 when environment-runtime-config is absent
  // OR already replaced with candidate (key removed), while rejecting unrelated data or non-stopped deployments.
  const legacyMap = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'agenthost-runtime-v1', namespace },
    immutable: true,
    data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":4}}' },
  };
  const interruptedLegacyDep = {
    metadata: { annotations: { 'agentweaver.io/local-deploy-restore-replicas': '2' } },
    spec: { replicas: 0, template: { spec: { containers: [{ name: 'environment', env: [] }] } } },
  };
  const candidateEnvConfig = {
    apiVersion: 'v1',
    kind: 'ConfigMap',
    metadata: { name: 'environment-runtime-config', namespace },
    immutable: true,
    data: { Environment__Sandbox__AgentSandbox__Namespace: 'agentweaver' },
  };
  const resolvedInterrupted = resolveActiveAgentHostConfigMap({
    exec: (_cmd, args) => ({ status: 0, stdout: args[2] === 'agenthost-runtime-v1' ? JSON.stringify(legacyMap) : '', stderr: '' }),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: interruptedLegacyDep,
    liveEnvironmentConfig: undefined,
    desiredEnvironmentConfig: candidateEnvConfig,
  });
  assert.equal(resolvedInterrupted.metadata.name, 'agenthost-runtime-v1');

  const resolvedInterruptedCandidateEnv = resolveActiveAgentHostConfigMap({
    exec: (_cmd, args) => ({ status: 0, stdout: args[2] === 'agenthost-runtime-v1' ? JSON.stringify(legacyMap) : '', stderr: '' }),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: interruptedLegacyDep,
    liveEnvironmentConfig: candidateEnvConfig,
    desiredEnvironmentConfig: candidateEnvConfig,
  });
  assert.equal(resolvedInterruptedCandidateEnv.metadata.name, 'agenthost-runtime-v1');

  // Unrelated environment-runtime-config data, missing desiredEnvironmentConfig when liveEnvConfig exists,
  // or non-stopped legacy deployment must reject.
  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: interruptedLegacyDep,
    liveEnvironmentConfig: { ...candidateEnvConfig, data: { Unrelated: 'true' } },
    desiredEnvironmentConfig: candidateEnvConfig,
  }), /missing Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName/);

  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: interruptedLegacyDep,
    liveEnvironmentConfig: candidateEnvConfig,
    desiredEnvironmentConfig: undefined,
  }), /missing Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName/);

  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: { ...interruptedLegacyDep, spec: { ...interruptedLegacyDep.spec, replicas: 1 } },
    liveEnvironmentConfig: candidateEnvConfig,
    desiredEnvironmentConfig: candidateEnvConfig,
  }), /missing Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName/);

  // Partial first-install replay: EnvCM matching candidate with no Deployment returns undefined only when allowFirstInstallReplay is true.
  assert.equal(resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: undefined,
    liveEnvironmentConfig: candidateEnvConfig,
    desiredEnvironmentConfig: candidateEnvConfig,
    allowFirstInstallReplay: true,
  }), undefined);

  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: undefined,
    liveEnvironmentConfig: candidateEnvConfig,
    desiredEnvironmentConfig: candidateEnvConfig,
    allowFirstInstallReplay: false,
  }), /missing Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName/);

  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: undefined,
    liveEnvironmentConfig: { ...candidateEnvConfig, data: { Unrelated: 'true' } },
    desiredEnvironmentConfig: candidateEnvConfig,
    allowFirstInstallReplay: true,
  }), /missing Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName/);

  // Hash mismatch on revisioned map fails.
  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => ({
      status: 0,
      stdout: JSON.stringify({ ...revMap, data: { 'appsettings.json': '{"AgentHost":{"MaximumPendingTurns":9}}' } }),
      stderr: '',
    }),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: revDep,
    liveEnvironmentConfig: undefined,
  }), /does not match its content hash/);

  // Malformed reference fails.
  assert.throws(() => resolveActiveAgentHostConfigMap({
    exec: () => assert.fail('no kubectl expected'),
    context: 'ctx',
    root: '.',
    namespace,
    liveEnvironmentDeployment: {
      spec: { template: { spec: { containers: [{ name: 'environment', env: [{ name: AGENTHOST_CONFIG_MAP_SETTING, value: 'bad-name' }] }] } } },
    },
    liveEnvironmentConfig: undefined,
  }), /malformed/);
});
