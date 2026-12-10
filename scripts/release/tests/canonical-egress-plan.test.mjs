import assert from 'node:assert/strict';
import { createHash, X509Certificate } from 'node:crypto';
import { chmodSync, cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { parse, parseAllDocuments } from 'yaml';
import { run as realRun } from '../../azure/lib/exec.mjs';
import { OTHER_TEST_CLUSTER_CA_PEM, TEST_CLUSTER_CA_PEM } from '../../azure/p1-native-probes/test-fixtures.mjs';
import {
  applyCanonicalEgressPlan,
  buildProjectsConfigMigrationJob,
  deployKustomize,
  extractAgentHostModelHosts,
  parseApprovedCanonicalPreflightInput,
  parseDeployKustomizeArgs,
  stampAgentHostModelEgress,
} from '../deploy-kustomize.mjs';
import { applyTargetValues, targetValuePairs } from '../target-values.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
const selectedTag = `sha-${'b'.repeat(40)}`;
const agentHostRuntimeConfig = parse(readFileSync(
  path.join(root, 'deploy', 'k8s', 'profiles', 'agenthost', 'runtime-config.example.yaml'), 'utf8',
));
const agentHostModelEgress = parse(readFileSync(
  path.join(root, 'deploy', 'k8s', 'base', 'agenthost-model-egress.yaml'), 'utf8',
));
const environmentRuntimeConfig = JSON.parse(readFileSync(
  path.join(root, 'deploy', 'k8s', 'runtime-configs', 'environment-runtime-config.json'), 'utf8',
));
const baseDefaultDenyResources = parseAllDocuments(readFileSync(
  path.join(root, 'deploy', 'k8s', 'base', 'networkpolicy-default-deny.yaml'), 'utf8',
)).map(doc => doc.toJS());
const allowDnsEgress = baseDefaultDenyResources.find(
  r => r?.kind === 'NetworkPolicy' && r?.metadata?.name === 'allow-dns-egress',
);

function matchesPodSelector(selector, labels = {}) {
  for (const [key, value] of Object.entries(selector.matchLabels ?? {})) {
    if (labels[key] !== value) return false;
  }
  for (const expr of selector.matchExpressions ?? []) {
    const hasKey = Object.hasOwn(labels, expr.key);
    if (expr.operator === 'DoesNotExist' && hasKey) return false;
    if (expr.operator === 'Exists' && !hasKey) return false;
    if (expr.operator === 'In' && (!hasKey || !expr.values?.includes(labels[expr.key]))) return false;
    if (expr.operator === 'NotIn' && hasKey && expr.values?.includes(labels[expr.key])) return false;
  }
  return true;
}

function makeResources(bindings, extraEnvData = {}) {
  const agentHost = structuredClone(agentHostRuntimeConfig);
  const settings = JSON.parse(agentHost.data['appsettings.json']);
  settings.AgentHost.ModelBindings = bindings;
  agentHost.data['appsettings.json'] = JSON.stringify(settings, null, 2);

  const envConfig = structuredClone(environmentRuntimeConfig);
  Object.assign(envConfig.data, extraEnvData);

  return [
    agentHost,
    envConfig,
    structuredClone(agentHostModelEgress),
    structuredClone(allowDnsEgress),
  ];
}

test('default parseDeployKustomizeArgs and stampAgentHostModelEgress output stay unchanged', () => {
  assert.deepEqual(
    parseDeployKustomizeArgs(['--image-tag', selectedTag, '--execute']),
    { imageTag: selectedTag },
  );
  assert.deepEqual(
    parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'legacy', '--execute']),
    { imageTag: selectedTag },
  );
  assert.throws(
    () => parseDeployKustomizeArgs(['--image-tag', selectedTag]),
    /--execute is required/,
  );

  const resources = makeResources({
    alpha: {
      ModelId: 'gpt-4.1',
      SourceMode: 'Byok',
      Provider: { Type: 'openai', BaseUrl: 'https://alpha.openai.azure.com/openai/v1', WireApi: 'responses' },
      SupportedReasoningEfforts: ['medium'],
    },
  });
  const hosts = stampAgentHostModelEgress(resources);
  assert.deepEqual(hosts, ['alpha.openai.azure.com']);
  const policy = resources.find(r => r.kind === 'CiliumNetworkPolicy');
  assert.ok(policy);
  assert.deepEqual(policy.spec.egress[1].toFQDNs, [{ matchName: 'alpha.openai.azure.com' }]);
  const envConfig = resources.find(r => r.metadata?.name === 'environment-runtime-config');
  assert.equal(
    Object.keys(envConfig.data).some(k => k.startsWith('Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__')),
    false,
  );
  const legacyDnsPolicy = resources.find(r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress');
  assert.deepEqual(legacyDnsPolicy.spec.podSelector, {});
});

test('parseDeployKustomizeArgs accepts canonical mode without --execute and rejects invalid or duplicate flags', () => {
  assert.deepEqual(
    parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'canonical']),
    { imageTag: selectedTag, egressMode: 'canonical', execute: false },
  );
  assert.throws(
    () => parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'canonical', '--execute']),
    /--canonical-preflight is required/,
  );
  assert.deepEqual(
    parseDeployKustomizeArgs([
      '--image-tag', selectedTag, '--egress-mode', 'canonical', '--canonical-preflight', 'approved.json', '--execute',
    ]),
    { imageTag: selectedTag, egressMode: 'canonical', execute: true, canonicalPreflight: 'approved.json' },
  );
  assert.deepEqual(
    parseDeployKustomizeArgs([
      '--image-tag', selectedTag,
      '--egress-mode', 'canonical',
      '--log-analytics-workspace-id', 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
    ]),
    {
      imageTag: selectedTag,
      egressMode: 'canonical',
      execute: false,
      logAnalyticsWorkspaceId: 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
    },
  );
  assert.throws(
    () => parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'invalid']),
    /--egress-mode must be legacy or canonical/,
  );
  assert.throws(
    () => parseDeployKustomizeArgs([
      '--image-tag', selectedTag, '--egress-mode', 'canonical', '--egress-mode', 'legacy', '--execute',
    ]),
    /--egress-mode may be specified only once/,
  );
});

test('applyCanonicalEgressPlan hands off validated, deduplicated, sorted hosts, omits legacy policy, and keeps DNS-only seed', () => {
  const resources = makeResources({
    zebra: {
      ModelId: 'gpt-4.1',
      SourceMode: 'Byok',
      Provider: { Type: 'openai', BaseUrl: 'https://zebra.openai.azure.com/openai/v1', WireApi: 'responses' },
      SupportedReasoningEfforts: ['medium'],
    },
    alpha: {
      ModelId: 'gpt-4.1-mini',
      SourceMode: 'Byok',
      Provider: { Type: 'azure', BaseUrl: 'https://alpha.cognitiveservices.azure.com/openai', WireApi: 'responses', AzureApiVersion: '2025-04-01-preview' },
      SupportedReasoningEfforts: ['low'],
    },
    duplicateAlpha: {
      ModelId: 'gpt-4.1-nano',
      SourceMode: 'Byok',
      Provider: { Type: 'openai', BaseUrl: 'https://alpha.cognitiveservices.azure.com/other', WireApi: 'completions' },
      SupportedReasoningEfforts: ['low'],
    },
    copilot: {
      ModelId: 'gpt-5',
      SourceMode: 'HostedCopilot',
      SupportedReasoningEfforts: ['medium'],
    },
  }, {
    Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__99: 'stale.openai.azure.com',
  });

  const plan = applyCanonicalEgressPlan(resources);
  assert.deepEqual(plan.modelHosts, [
    'alpha.cognitiveservices.azure.com',
    'api.business.githubcopilot.com',
    'api.enterprise.githubcopilot.com',
    'api.github.com',
    'api.githubcopilot.com',
    'api.individual.githubcopilot.com',
    'zebra.openai.azure.com',
  ]);
  assert.equal(
    plan.resources.some(r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'agenthost-model-egress'),
    false,
  );
  const envConfig = plan.resources.find(r => r.metadata?.name === 'environment-runtime-config');
  assert.equal(envConfig.data.Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__99, undefined);
  assert.deepEqual(
    Object.entries(envConfig.data)
      .filter(([key]) => key.startsWith('Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__'))
      .sort(([a], [b]) => a.localeCompare(b)),
    plan.modelHosts.map((host, index) => [`Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__${index}`, host]),
  );
  assert.equal(plan.seedPolicy.metadata.name, 'agenthost-platform-egress');
  assert.equal(plan.seedPolicy.spec.egress.length, 1);
  assert.deepEqual(plan.seedPolicy.spec.egress[0].toPorts, [{
    ports: [
      { port: '53', protocol: 'UDP' },
      { port: '53', protocol: 'TCP' },
    ],
  }]);
  const dnsPolicy = plan.resources.find(r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress');
  assert.ok(dnsPolicy);
  assert.deepEqual(dnsPolicy.spec.podSelector, {
    matchExpressions: [{
      key: 'agentweaver.dev/buildtest-role',
      operator: 'DoesNotExist',
    }],
  });
  assert.deepEqual(dnsPolicy.spec.policyTypes, allowDnsEgress.spec.policyTypes);
  assert.deepEqual(dnsPolicy.spec.egress, allowDnsEgress.spec.egress);
  assert.equal(matchesPodSelector(dnsPolicy.spec.podSelector, { 'agentweaver.dev/buildtest-role': 'command' }), false);
  assert.equal(matchesPodSelector(dnsPolicy.spec.podSelector, { 'agentweaver.dev/buildtest-role': 'collector' }), false);
  assert.equal(matchesPodSelector(dnsPolicy.spec.podSelector, { app: 'gateway' }), true);
  assert.equal(matchesPodSelector(dnsPolicy.spec.podSelector, {}), true);
});

test('applyCanonicalEgressPlan rejects missing, duplicate, or altered allow-dns-egress policies', () => {
  const missing = makeResources({}).filter(
    r => !(r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress'),
  );
  assert.throws(
    () => applyCanonicalEgressPlan(missing),
    /Kustomize must render the exact DNS-only NetworkPolicy\/allow-dns-egress in namespace agentweaver/,
  );

  const duplicate = [...makeResources({}), structuredClone(allowDnsEgress)];
  assert.throws(
    () => applyCanonicalEgressPlan(duplicate),
    /Kustomize must render the exact DNS-only NetworkPolicy\/allow-dns-egress in namespace agentweaver/,
  );

  const alteredSelector = makeResources({});
  alteredSelector.find(r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress')
    .spec.podSelector = { matchLabels: { app: 'gateway' } };
  assert.throws(
    () => applyCanonicalEgressPlan(alteredSelector),
    /Kustomize must render the exact DNS-only NetworkPolicy\/allow-dns-egress in namespace agentweaver/,
  );

  const alteredEgress = makeResources({});
  alteredEgress.find(r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress')
    .spec.egress.push({ ports: [{ protocol: 'TCP', port: 443 }] });
  assert.throws(
    () => applyCanonicalEgressPlan(alteredEgress),
    /Kustomize must render the exact DNS-only NetworkPolicy\/allow-dns-egress in namespace agentweaver/,
  );

  const wrongNamespace = makeResources({});
  wrongNamespace.find(r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress')
    .metadata.namespace = 'other';
  assert.throws(
    () => applyCanonicalEgressPlan(wrongNamespace),
    /Kustomize must render the exact DNS-only NetworkPolicy\/allow-dns-egress in namespace agentweaver/,
  );
});

test('applyCanonicalEgressPlan adds no DeployTimeModelHosts keys for empty bindings and rejects invalid hosts', () => {
  const emptyResources = makeResources({}, {
    Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__0: 'stale.openai.azure.com',
  });
  const emptyPlan = applyCanonicalEgressPlan(emptyResources);
  assert.deepEqual(emptyPlan.modelHosts, []);
  const envConfig = emptyPlan.resources.find(r => r.metadata?.name === 'environment-runtime-config');
  assert.equal(
    Object.keys(envConfig.data).some(k => k.startsWith('Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__')),
    false,
  );
  assert.equal(
    emptyPlan.resources.some(r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'agenthost-model-egress'),
    false,
  );

  const invalidResources = makeResources({
    bad: {
      ModelId: 'gpt-4.1',
      SourceMode: 'Byok',
      Provider: { Type: 'openai', BaseUrl: 'https://evil.example.com/v1', WireApi: 'responses' },
      SupportedReasoningEfforts: ['medium'],
    },
  });
  assert.throws(
    () => extractAgentHostModelHosts(invalidResources),
    /must use an HTTPS Azure OpenAI BaseUrl on port 443/,
  );
});

test('canonical --execute and --remove-model-binding stop before any exec or writes', async () => {
  assert.throws(
    () => parseDeployKustomizeArgs([
      '--image-tag', selectedTag, '--egress-mode', 'canonical', '--remove-model-binding', 'old-byok',
    ]),
    /--remove-model-binding cannot be used with --egress-mode canonical/,
  );

  const calls = [];
  const trackingExec = (command, args) => {
    calls.push([command, args]);
    return { status: 0, stdout: '', stderr: '' };
  };

  await assert.rejects(
    deployKustomize(
      { imageTag: selectedTag, egressMode: 'canonical', execute: true },
      { root, exec: trackingExec },
    ),
    /--canonical-preflight is required/,
  );
  await assert.rejects(
    deployKustomize(
      { imageTag: selectedTag, egressMode: 'canonical', execute: false, removeModelBindings: ['old-byok'] },
      { root, exec: trackingExec },
    ),
    /--remove-model-binding cannot be used with --egress-mode canonical/,
  );
  assert.deepEqual(calls, []);
});

test('canonical plan-only deployKustomize renders Kustomize with model-bindings fixture without reporting hosts as allowed', async () => {
  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-canonical-egress-'));
  const overlayPath = path.join(fixtureDir, 'model-bindings.json');
  const baseSettings = JSON.parse(agentHostRuntimeConfig.data['appsettings.json']);
  writeFileSync(overlayPath, JSON.stringify({
    kind: 'agentweaver.model-bindings-overlay',
    schemaVersion: 1,
    baseRevision: baseSettings.AgentHost.ModelBindingsRevision,
    baseModelBindings: baseSettings.AgentHost.ModelBindings,
    revision: 'p1-v1.0.2-test',
    modelBindings: {
      'byok-west': {
        ModelId: 'gpt-4.1',
        SourceMode: 'Byok',
        Provider: {
          Type: 'openai',
          BaseUrl: 'https://west.openai.azure.com/openai/v1',
          WireApi: 'responses',
        },
        SupportedReasoningEfforts: ['medium'],
      },
    },
    rateCard: { id: 'byok-test', version: '2026-12-01' },
    modelRates: { 'gpt-4.1': { input: '2', output: '8' } },
  }, null, 2));

  try {
    const logs = [];
    const result = await deployKustomize(
      {
        imageTag: selectedTag,
        egressMode: 'canonical',
        execute: false,
        modelBindings: overlayPath,
      },
      {
        root,
        log: message => logs.push(message),
      },
    );
    assert.equal(result.egressMode, 'canonical');
    assert.equal(result.executed, false);
    assert.ok(result.modelHosts.includes('west.openai.azure.com'));
    assert.equal(
      result.resources.some(r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'agenthost-model-egress'),
      false,
    );
    const envConfig = result.resources.find(r => r.metadata?.name === 'environment-runtime-config');
    assert.ok(
      Object.values(envConfig.data).includes('west.openai.azure.com'),
    );
    assert.equal(envConfig.data.Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName, undefined);
    const revMap = result.resources.find(r =>
      r.kind === 'ConfigMap' && /^agenthost-runtime-v1-[a-f0-9]{32}\.[a-f0-9]{32}$/.test(r.metadata?.name ?? ''));
    assert.ok(revMap, 'canonical preview must return the finalized revisioned AgentHost ConfigMap');
    const envDep = result.resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'environment');
    const envContainer = envDep.spec.template.spec.containers.find(c => c.name === 'environment');
    assert.equal(
      envContainer.env.find(e => e.name === 'Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName')?.value,
      revMap.metadata.name,
    );
    assert.equal(result.seedPolicy.metadata.name, 'agenthost-platform-egress');
    const renderedDnsPolicy = result.resources.find(
      r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress',
    );
    assert.deepEqual(renderedDnsPolicy.spec.podSelector, {
      matchExpressions: [{
        key: 'agentweaver.dev/buildtest-role',
        operator: 'DoesNotExist',
      }],
    });
    assert.equal(
      logs.some(line => /Allowed AgentHost model egress/i.test(line)),
      false,
    );
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

const SOURCE_SHA = 'a'.repeat(40);
const PLAN_SHA = 'b'.repeat(64);
const POLICY_SHA = 'c'.repeat(64);
const DECISION_SHA = 'd'.repeat(64);
const TEST_CA_SHA = (() => {
  const blocks = [...TEST_CLUSTER_CA_PEM.matchAll(/-----BEGIN CERTIFICATE-----\s*([A-Za-z0-9+/=\s]+?)\s*-----END CERTIFICATE-----/g)];
  const certs = blocks.map(([, body]) => {
    const der = Buffer.from(body.replace(/\s/g, ''), 'base64');
    new X509Certificate(der);
    return der;
  }).sort(Buffer.compare);
  const hash = createHash('sha256').update('agentweaver-p1-cluster-ca-v1\n', 'utf8');
  const len = Buffer.alloc(4);
  len.writeUInt32BE(certs.length);
  hash.update(len);
  for (const cert of certs) {
    const certLen = Buffer.alloc(4);
    certLen.writeUInt32BE(cert.length);
    hash.update(certLen);
    hash.update(cert);
  }
  return hash.digest('hex');
})();
const KUBE_SERVER = 'https://awwus2np01-aks-88n4s6n7.hcp.westus2.azmk8s.io';
const TARGET_RG = 'awwus2np01';
const TENANT_ID = '72f988bf-86f1-41af-91ab-2d7cd011db47';
const SUBSCRIPTION_ID = '90ab3701-83f0-4ba1-a90a-f2e68683adab';
const DECISION_ID = '00000000-0000-0000-0000-000000000011';

function approvedInputFixture(overrides = {}) {
  return {
    schemaVersion: 1,
    target: TARGET_RG,
    kubernetes: {
      apiServer: KUBE_SERVER,
      caSha256: TEST_CA_SHA,
      ...overrides.kubernetes,
    },
    gateway: {
      gatewayUrl: 'https://gateway.example',
      brokerIssuer: 'https://identity.example',
      clientId: 'agentweaver-cli',
      apiAudience: 'https://gateway.example',
      tenantId: TENANT_ID,
      ...overrides.gateway,
    },
    policyPin: {
      policyId: 'canonical',
      revision: 4,
      contentSha256: POLICY_SHA,
      sourceEpoch: 2,
      ...overrides.policyPin,
    },
    freshness: {
      sourceSha: SOURCE_SHA,
      planSha256: PLAN_SHA,
      ...overrides.freshness,
    },
    ...overrides.top,
  };
}

function emptyNamespaceListBody() {
  return JSON.stringify({
    kind: 'NamespaceList',
    apiVersion: 'v1',
    metadata: { resourceVersion: '100' },
    items: [],
  });
}

function freshnessStdout(overrides = {}) {
  const report = {
    mode: 'check-fresh',
    fresh: true,
    writes: false,
    readOnlyInputOnly: true,
    sourceSha: SOURCE_SHA,
    planSha256: PLAN_SHA,
    subscriptionId: SUBSCRIPTION_ID,
    resourceGroup: TARGET_RG,
    resourceGroupId: `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/${TARGET_RG}`,
    postgresServerId:
      `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/${TARGET_RG}/providers/Microsoft.DBforPostgreSQL/flexibleServers/${TARGET_RG}-pg`,
    postgresHost: `${TARGET_RG}-pg.postgres.database.azure.com`,
    connectionHost: `${TARGET_RG}-pg.postgres.database.azure.com`,
    connectionPort: 5432,
    sslMode: 'VerifyFull',
    gssEncryptionMode: 'Disable',
    database: 'agentweaver',
    operator: 'asabbour@microsoft.com',
    allowedExtensions: ['plpgsql'],
    allowedFoundationRoles: [
      `${TARGET_RG}-id-identity-broker`,
      `${TARGET_RG}-id-identity-broker-migration`,
      'foundation_probe_runtime',
    ],
    allowedFoundationSchemas: ['identity_broker', 'foundation_probe'],
    observedFoundationRoles: [],
    observedFoundationSchemas: [],
    ...overrides,
  };
  return `${JSON.stringify(report, null, 2)}\nP1_POSTGRES_TARGET_FRESH writes=false\n`;
}

test('parseDeployKustomizeArgs validates --canonical-preflight and stops --execute before exec', async () => {
  assert.deepEqual(
    parseDeployKustomizeArgs([
      '--image-tag', selectedTag,
      '--egress-mode', 'canonical',
      '--canonical-preflight', 'approved.json',
    ]),
    {
      imageTag: selectedTag,
      egressMode: 'canonical',
      execute: false,
      canonicalPreflight: 'approved.json',
    },
  );
  assert.throws(
    () => parseDeployKustomizeArgs(['--image-tag', selectedTag, '--execute', '--canonical-preflight', 'approved.json']),
    /--canonical-preflight requires --egress-mode canonical/,
  );
  assert.throws(
    () => parseDeployKustomizeArgs([
      '--image-tag', selectedTag, '--egress-mode', 'canonical', '--canonical-preflight', '--other',
    ]),
    /--canonical-preflight requires a file path/,
  );

  const calls = [];
  await assert.rejects(
    deployKustomize(
      {
        imageTag: selectedTag,
        egressMode: 'canonical',
        execute: true,
        canonicalPreflight: 'nonexistent.json',
      },
      { root, exec: (cmd, args) => { calls.push([cmd, args]); return { status: 0, stdout: '', stderr: '' }; } },
    ),
    /ENOENT/,
  );
  assert.deepEqual(calls, []);
});

test('parseApprovedCanonicalPreflightInput rejects duplicate keys, unsafe integers, mismatched target, and unmapped default target', async () => {
  const valid = JSON.stringify(approvedInputFixture());
  assert.equal(parseApprovedCanonicalPreflightInput(valid, TARGET_RG).policyPin.revision, 4);

  assert.throws(
    () => parseApprovedCanonicalPreflightInput(
      '{"schemaVersion":1,"schemaVersion":1}',
      TARGET_RG,
    ),
    /unique keys/,
  );
  assert.throws(
    () => parseApprovedCanonicalPreflightInput(
      valid.replace('"revision":4', '"revision":9007199254740993'),
      TARGET_RG,
    ),
    /safe integers/,
  );
  assert.throws(
    () => parseApprovedCanonicalPreflightInput(valid, 'agentweaver'),
    /does not match --resource-group "agentweaver"/,
  );
  assert.throws(
    () => parseApprovedCanonicalPreflightInput(
      JSON.stringify(approvedInputFixture({
        top: { target: 'agentweaver' },
        kubernetes: { apiServer: 'https://unrelated-cluster.example', caSha256: TEST_CA_SHA },
      })),
      'agentweaver',
    ),
    /Target "agentweaver" has no registered aksApiServer for canonical preflight/,
  );

  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-unmapped-default-'));
  const unmappedPath = path.join(fixtureDir, 'unmapped-default.json');
  writeFileSync(unmappedPath, JSON.stringify(approvedInputFixture({
    top: { target: 'agentweaver' },
    kubernetes: { apiServer: 'https://unrelated-cluster.example', caSha256: TEST_CA_SHA },
  })), 'utf8');
  const calls = [];
  try {
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, canonicalPreflight: unmappedPath },
        { root, exec: (cmd, args) => { calls.push([cmd, args]); return { status: 0, stdout: '', stderr: '' }; } },
      ),
      /Target "agentweaver" has no registered aksApiServer for canonical preflight/,
    );
    assert.deepEqual(calls, []);
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

test('canonical preflight runs twice after final render, pins K8s server/CA via kubectl, verifies CLI/Postgres, and rejects drift/failures', async () => {
  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-canonical-preflight-'));
  const overlayPath = path.join(fixtureDir, 'model-bindings.json');
  const approvedPath = path.join(fixtureDir, 'approved.json');
  const baseSettings = JSON.parse(agentHostRuntimeConfig.data['appsettings.json']);
  writeFileSync(overlayPath, JSON.stringify({
    kind: 'agentweaver.model-bindings-overlay',
    schemaVersion: 1,
    baseRevision: baseSettings.AgentHost.ModelBindingsRevision,
    baseModelBindings: baseSettings.AgentHost.ModelBindings,
    revision: 'p1-v1.0.2-test',
    modelBindings: {
      'byok-west': {
        ModelId: 'gpt-4.1',
        SourceMode: 'Byok',
        Provider: {
          Type: 'openai',
          BaseUrl: 'https://west.openai.azure.com/openai/v1',
          WireApi: 'responses',
        },
        SupportedReasoningEfforts: ['medium'],
      },
    },
    rateCard: { id: 'byok-test', version: '2026-12-01' },
    modelRates: { 'gpt-4.1': { input: '2', output: '8' } },
  }, null, 2));
  writeFileSync(approvedPath, JSON.stringify(approvedInputFixture(), null, 2));

  const encodedCa = Buffer.from(TEST_CLUSTER_CA_PEM, 'utf8').toString('base64');
  const makeHarness = ({
    cluster = { server: `${KUBE_SERVER}/`, 'certificate-authority-data': encodedCa },
    k8sRawResult = () => ({ status: 0, stdout: emptyNamespaceListBody(), stderr: '' }),
    authStatusStdout = () => JSON.stringify({
      isSignedIn: true,
      actorId: 'operator-1',
      issuer: 'https://identity.example',
      clientId: 'agentweaver-cli',
      audience: 'https://gateway.example',
      gateway: 'https://gateway.example',
      tenantId: TENANT_ID,
      scopes: ['openid', 'api.read', 'offline_access'],
      projectId: null,
      runId: null,
    }),
    policyPreflightStdout = (args, pass) => {
      const hosts = [];
      for (let i = 0; i < args.length; i += 1) {
        if (args[i] === '--model-host') hosts.push(args[i + 1]);
      }
      return JSON.stringify({
        policyId: 'canonical',
        revision: 4,
        contentSha256: POLICY_SHA,
        sourceEpoch: 2,
        governanceDecisionId: DECISION_ID,
        governanceDecisionSequence: 7,
        governanceDecisionHash: DECISION_SHA,
        policyMode: 'Allowlist',
        verifiedModelHosts: hosts,
      });
    },
    postgresStdout = () => freshnessStdout(),
  } = {}) => {
    const execCalls = [];
    let policyPass = 0;
    const exec = (command, args, opts = {}) => {
      if (command === 'kubectl' && args[0] === 'kustomize') {
        return realRun(command, args, opts);
      }
      let capturedCa;
      const caIdx = args.indexOf('--certificate-authority');
      if (caIdx >= 0 && args[caIdx + 1]) {
        capturedCa = readFileSync(args[caIdx + 1], 'utf8');
      }
      execCalls.push({ command, args, opts, capturedCa });
      if (command === 'kubectl' && args[0] === 'config' && args[1] === 'current-context') {
        return { status: 0, stdout: `${TARGET_RG}-aks\n`, stderr: '' };
      }
      if (command === 'kubectl' && args[0] === 'config' && args[1] === 'view') {
        assert.equal(args.includes('--flatten'), false);
        if (args.includes('--raw')) {
          assert.equal(args.includes('-o=jsonpath={.clusters[0].cluster.certificate-authority-data}'), true);
          return { status: 0, stdout: `${encodedCa}\n`, stderr: '' };
        }
        return { status: 0, stdout: JSON.stringify([cluster]), stderr: '' };
      }
      if (command === 'kubectl' && args[0] === 'get' && args[1] === '--raw') {
        return k8sRawResult(args, opts);
      }
      if (command === 'agentweaver' && args[0] === 'auth' && args[1] === 'status') {
        return { status: 0, stdout: authStatusStdout(args), stderr: '' };
      }
      if (command === 'agentweaver' && args[0] === 'policy' && args[1] === 'preflight') {
        policyPass += 1;
        return { status: 0, stdout: policyPreflightStdout(args, policyPass), stderr: '' };
      }
      if (command === 'dotnet' && args.includes('--check-fresh')) {
        return { status: 0, stdout: postgresStdout(args, opts), stderr: '' };
      }
      throw new Error(`Unexpected command: ${command} ${args.join(' ')}`);
    };
    return { execCalls, exec };
  };

  const savedGatewayEnv = process.env.AGENTWEAVER_GATEWAY_URL;
  const savedProxyEnv = process.env.HTTPS_PROXY;
  process.env.AGENTWEAVER_GATEWAY_URL = 'https://ambient-evil.example';
  process.env.HTTPS_PROXY = 'http://127.0.0.1:8888';
  try {
    // 1. Happy path (including DATA+OMITTED inline CA flow): 2 read-only passes, sanitized env, exact rendered host set.
    const ok = makeHarness({
      cluster: { server: `${KUBE_SERVER}/`, 'certificate-authority-data': 'DATA+OMITTED' },
    });
    const result = await deployKustomize(
      {
        imageTag: selectedTag,
        egressMode: 'canonical',
        execute: false,
        resourceGroup: TARGET_RG,
        modelBindings: overlayPath,
        canonicalPreflight: approvedPath,
      },
      {
        root,
        exec: ok.exec,
        log: () => {},
      },
    );
    assert.equal(result.executed, false);
    assert.equal(result.preflight.passed, true);
    assert.equal(result.preflight.passes, 2);
    assert.equal(result.preflight.reservation, false);
    const envConfig = result.resources.find(r => r.metadata?.name === 'environment-runtime-config');
    assert.equal(envConfig.data.Environment__PlatformEgress__Mode, 'canonical');
    assert.equal(envConfig.data.Environment__PlatformEgress__Source__Enabled, 'true');
    assert.equal(envConfig.data.Environment__PlatformEgress__Pin__PolicyId, 'canonical');
    assert.equal(envConfig.data.Environment__PlatformEgress__Pin__Revision, '4');
    assert.equal(envConfig.data.Environment__PlatformEgress__Pin__ContentSha256, POLICY_SHA);

    const kubeGetCalls = ok.execCalls.filter(c => c.command === 'kubectl' && c.args[0] === 'get');
    assert.equal(kubeGetCalls.length, 2);
    assert.equal(kubeGetCalls[0].args[2], '/api/v1/namespaces?fieldSelector=metadata.name%3Dagentweaver');
    assert.equal(kubeGetCalls[0].args[kubeGetCalls[0].args.indexOf('--server') + 1], KUBE_SERVER);
    assert.equal(kubeGetCalls[0].args[kubeGetCalls[0].args.indexOf('--tls-server-name') + 1], new URL(KUBE_SERVER).hostname);
    assert.equal(kubeGetCalls[0].args.includes('--insecure-skip-tls-verify=false'), true);
    assert.equal(kubeGetCalls[0].capturedCa, TEST_CLUSTER_CA_PEM);
    assert.equal(kubeGetCalls[0].opts.env.HTTPS_PROXY, undefined);

    const cliCalls = ok.execCalls.filter(c => c.command === 'agentweaver' && c.args[0] === 'policy');
    assert.equal(cliCalls.length, 2);
    assert.equal(cliCalls[0].opts.env.AGENTWEAVER_GATEWAY_URL, undefined);
    assert.ok(cliCalls[0].args.includes('west.openai.azure.com'));

    const pgCalls = ok.execCalls.filter(c => c.command === 'dotnet');
    assert.equal(pgCalls.length, 2);
    assert.equal(pgCalls[0].opts.cwd, root);
    assert.equal(pgCalls[0].opts.env.AGENTWEAVER_INSTALL_TARGET, TARGET_RG);

    // 2. Rejects existing namespace, continued page, permission failure, wrong CA, proxy-url, tls-server-name, insecure TLS.
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        {
          root,
          ...makeHarness({
            k8sRawResult: () => ({
              status: 0,
              stdout: JSON.stringify({
                kind: 'NamespaceList',
                apiVersion: 'v1',
                metadata: { resourceVersion: '100' },
                items: [{ metadata: { name: 'agentweaver' } }],
              }),
              stderr: '',
            }),
          }),
          log: () => {},
        },
      ),
      /Namespace\/agentweaver already exists or is terminating/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        {
          root,
          ...makeHarness({
            k8sRawResult: () => ({
              status: 0,
              stdout: JSON.stringify({
                kind: 'NamespaceList',
                apiVersion: 'v1',
                metadata: { resourceVersion: '100', continue: 'next-page' },
                items: [],
              }),
              stderr: '',
            }),
          }),
          log: () => {},
        },
      ),
      /incomplete NamespaceList page/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ k8sRawResult: () => ({ status: 1, stdout: '', stderr: 'Error from server (Forbidden)' }) }), log: () => {} },
      ),
      /Kubernetes namespace preflight failed/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ cluster: { server: `${KUBE_SERVER}/`, 'certificate-authority-data': Buffer.from(OTHER_TEST_CLUSTER_CA_PEM, 'utf8').toString('base64') } }), log: () => {} },
      ),
      /does not match the approved caSha256/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ cluster: { server: `${KUBE_SERVER}/`, 'proxy-url': 'http://127.0.0.1:8080', 'certificate-authority-data': encodedCa } }), log: () => {} },
      ),
      /configures a proxy override/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ cluster: { server: `${KUBE_SERVER}/`, 'tls-server-name': 'other.example', 'certificate-authority-data': encodedCa } }), log: () => {} },
      ),
      /conflicting tls-server-name override/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ cluster: { server: `${KUBE_SERVER}/`, 'insecure-skip-tls-verify': true, 'certificate-authority-data': encodedCa } }), log: () => {} },
      ),
      /disables TLS certificate verification/,
    );

    // 3. Rejects non-Allowlist policy, missing freshness marker, and pass-to-pass drift.
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        {
          root,
          ...makeHarness({
            policyPreflightStdout: () => JSON.stringify({
              policyId: 'canonical',
              revision: 4,
              contentSha256: POLICY_SHA,
              sourceEpoch: 2,
              governanceDecisionId: DECISION_ID,
              governanceDecisionSequence: 7,
              governanceDecisionHash: DECISION_SHA,
              policyMode: 'DenyAll',
              verifiedModelHosts: [],
            }),
          }),
          log: () => {},
        },
      ),
      /non-Allowlist/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        { root, ...makeHarness({ postgresStdout: () => '{"fresh":true}\n' }), log: () => {} },
      ),
      /P1_POSTGRES_TARGET_FRESH writes=false/,
    );
    await assert.rejects(
      deployKustomize(
        { imageTag: selectedTag, egressMode: 'canonical', execute: false, resourceGroup: TARGET_RG, canonicalPreflight: approvedPath },
        {
          root,
          ...makeHarness({
            policyPreflightStdout: (args, pass) => {
              const hosts = [];
              for (let i = 0; i < args.length; i += 1) {
                if (args[i] === '--model-host') hosts.push(args[i + 1]);
              }
              return JSON.stringify({
                policyId: 'canonical',
                revision: 4,
                contentSha256: POLICY_SHA,
                sourceEpoch: 2,
                governanceDecisionId: DECISION_ID,
                governanceDecisionSequence: pass === 1 ? 7 : 8,
                governanceDecisionHash: DECISION_SHA,
                policyMode: 'Allowlist',
                verifiedModelHosts: hosts,
              });
            },
          }),
          log: () => {},
        },
      ),
      /detected drift between repeated read-only checks/,
    );
  } finally {
    if (savedGatewayEnv === undefined) delete process.env.AGENTWEAVER_GATEWAY_URL;
    else process.env.AGENTWEAVER_GATEWAY_URL = savedGatewayEnv;
    if (savedProxyEnv === undefined) delete process.env.HTTPS_PROXY;
    else process.env.HTTPS_PROXY = savedProxyEnv;
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

test('canonical preflight exercises production exec.mjs subprocess seam without JWT redaction corruption', async () => {
  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-canonical-subprocess-'));
  const binDir = path.join(fixtureDir, 'bin');
  const approvedPath = path.join(fixtureDir, 'approved.json');
  writeFileSync(approvedPath, JSON.stringify(approvedInputFixture(), null, 2));

  const lookup = process.platform === 'win32'
    ? realRun('where.exe', ['kubectl'], { check: false })
    : realRun('sh', ['-c', 'command -v kubectl'], { check: false });
  assert.equal(lookup.status, 0, `kubectl must be available on PATH: ${lookup.stderr}`);
  const realKubectl = lookup.stdout.trim().split(/\r?\n/)[0];
  assert.ok(realKubectl && path.isAbsolute(realKubectl), `Expected absolute kubectl path, got: ${realKubectl}`);
  const encodedCa = Buffer.from(TEST_CLUSTER_CA_PEM, 'utf8').toString('base64');
  const responderPath = path.join(fixtureDir, 'responder.mjs');
  writeFileSync(responderPath, `
import { execFileSync } from 'node:child_process';
const [tool, ...args] = process.argv.slice(2);
if (tool === 'kubectl') {
  if (args[0] === 'kustomize') {
    process.stdout.write(execFileSync(${JSON.stringify(realKubectl)}, args, { encoding: 'utf8' }));
    process.exit(0);
  }
  if (args[0] === 'config' && args[1] === 'current-context') {
    process.stdout.write(${JSON.stringify(`${TARGET_RG}-aks\n`)});
    process.exit(0);
  }
  if (args[0] === 'config' && args[1] === 'view') {
    process.stdout.write(JSON.stringify([{
      server: ${JSON.stringify(KUBE_SERVER)},
      'certificate-authority-data': ${JSON.stringify(encodedCa)},
    }]));
    process.exit(0);
  }
  if (args[0] === 'get' && args[1] === '--raw') {
    process.stdout.write(${JSON.stringify(emptyNamespaceListBody())});
    process.exit(0);
  }
}
if (tool === 'agentweaver') {
  if (args[0] === 'auth' && args[1] === 'status') {
    process.stdout.write(JSON.stringify({
      isSignedIn: true,
      actorId: 'operator-1',
      issuer: 'https://identity.example',
      clientId: 'agentweaver-cli',
      audience: 'https://gateway.example',
      gateway: ${JSON.stringify('https://gateway.example')},
      tenantId: ${JSON.stringify(TENANT_ID)},
      scopes: ['openid', 'api.read', 'offline_access'],
      projectId: null,
      runId: null,
    }));
    process.exit(0);
  }
  if (args[0] === 'policy' && args[1] === 'preflight') {
    const hosts = [];
    for (let i = 0; i < args.length; i += 1) {
      if (args[i] === '--model-host') hosts.push(args[i + 1]);
    }
    process.stdout.write(JSON.stringify({
      policyId: 'canonical',
      revision: 4,
      contentSha256: ${JSON.stringify(POLICY_SHA)},
      sourceEpoch: 2,
      governanceDecisionId: ${JSON.stringify(DECISION_ID)},
      governanceDecisionSequence: 7,
      governanceDecisionHash: ${JSON.stringify(DECISION_SHA)},
      policyMode: 'Allowlist',
      verifiedModelHosts: hosts,
    }));
    process.exit(0);
  }
}
if (tool === 'dotnet' && args.includes('--check-fresh')) {
  process.stdout.write(${JSON.stringify(freshnessStdout())});
  process.exit(0);
}
process.stderr.write('unexpected invocation: ' + tool + ' ' + args.join(' '));
process.exit(1);
`, 'utf8');

  const { mkdirSync } = await import('node:fs');
  mkdirSync(binDir, { recursive: true });
  for (const tool of ['kubectl', 'agentweaver', 'dotnet']) {
    if (process.platform === 'win32') {
      writeFileSync(
        path.join(binDir, `${tool}.cmd`),
        `@echo off\r\n"${process.execPath}" "${responderPath}" ${tool} %*\r\n`,
        'utf8',
      );
    } else {
      const shPath = path.join(binDir, tool);
      writeFileSync(shPath, `#!/bin/sh\nexec "${process.execPath}" "${responderPath}" ${tool} "$@"\n`, 'utf8');
      chmodSync(shPath, 0o755);
    }
  }

  const savedPath = process.env.PATH;
  process.env.PATH = `${binDir}${path.delimiter}${savedPath}`;
  try {
    const result = await deployKustomize(
      {
        imageTag: selectedTag,
        egressMode: 'canonical',
        execute: false,
        resourceGroup: TARGET_RG,
        canonicalPreflight: approvedPath,
      },
      {
        root,
        exec: realRun,
        log: () => {},
      },
    );
    assert.equal(result.executed, false);
    assert.equal(result.preflight.passed, true);
    assert.equal(result.preflight.passes, 2);
    assert.equal(result.preflight.namespace.kind, 'NamespaceList');
    assert.equal(result.preflight.policy.policyMode, 'Allowlist');
    assert.equal(result.preflight.postgres.fresh, true);
  } finally {
    process.env.PATH = savedPath;
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

test('real kubectl config view omits user sentinel and returns DATA+OMITTED non-raw then exact CA with targeted raw jsonpath', () => {
  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-real-kubectl-'));
  const kubeconfigPath = path.join(fixtureDir, 'config');
  const encodedCa = Buffer.from(TEST_CLUSTER_CA_PEM, 'utf8').toString('base64');
  const userSentinel = 'DUMMY_USER_SECRET_SENTINEL_98765';
  writeFileSync(kubeconfigPath, `apiVersion: v1
kind: Config
clusters:
- name: test-cluster
  cluster:
    server: ${KUBE_SERVER}
    certificate-authority-data: ${encodedCa}
contexts:
- name: test-ctx
  context:
    cluster: test-cluster
    user: test-user
current-context: test-ctx
users:
- name: test-user
  user:
    token: ${userSentinel}
`, 'utf8');

  try {
    const nonRaw = realRun('kubectl', [
      'config', 'view', '--kubeconfig', kubeconfigPath, '--minify',
      '--context', 'test-ctx', '-o=jsonpath-as-json={.clusters[0].cluster}',
    ], { cwd: root });
    assert.equal(nonRaw.status, 0);
    assert.equal(nonRaw.stdout.includes(userSentinel), false);
    const parsed = JSON.parse(nonRaw.stdout);
    assert.equal(parsed[0]['certificate-authority-data'], 'DATA+OMITTED');

    const rawCa = realRun('kubectl', [
      'config', 'view', '--kubeconfig', kubeconfigPath, '--minify', '--raw',
      '--context', 'test-ctx', '-o=jsonpath={.clusters[0].cluster.certificate-authority-data}',
    ], { cwd: root });
    assert.equal(rawCa.status, 0);
    assert.equal(rawCa.stdout.includes(userSentinel), false);
    assert.equal(rawCa.stdout.trim(), encodedCa);
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

test('canonical --execute performs guarded fresh install, creates durable target/pin tie, permits exact replay, and blocks existing/changed/out-of-policy targets before writes', async () => {
  const pairs = targetValuePairs(root, TARGET_RG);
  const kustomizedInitial = realRun('kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')], { cwd: root });
  assert.equal(kustomizedInitial.status, 0);
  const initialDocs = parseAllDocuments(applyTargetValues(kustomizedInitial.stdout, pairs)).map(doc => doc.toJS());
  const renderedBrokerMap = initialDocs.find(
    doc => doc?.kind === 'ConfigMap' && doc?.metadata?.name === 'identity-broker-runtime-config-v4');
  assert.ok(renderedBrokerMap);
  const renderedGatewayConfig = initialDocs.find(
    doc => doc?.kind === 'ConfigMap' && doc?.metadata?.name === 'gateway-runtime-config');
  assert.ok(renderedGatewayConfig);
  const targetBrokerIssuer = renderedGatewayConfig.data.Identity__Issuer.replace(/\/+$/, '');
  const targetApiAudience = renderedGatewayConfig.data.Identity__Audience.replace(/\/+$/, '');
  const targetGatewayUrl = 'https://api.6af2d5d83827af00019b70e2.westus2.aksapp.io';

  const fixtureDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-canonical-exec-'));
  const isolatedRoot = path.join(fixtureDir, 'candidate');
  cpSync(path.join(root, 'deploy', 'k8s'), path.join(isolatedRoot, 'deploy', 'k8s'), { recursive: true });
  const approvedPath = path.join(fixtureDir, 'approved.json');
  const approvedNoSourcePath = path.join(fixtureDir, 'approved-no-source.json');
  const overlayPath = path.join(fixtureDir, 'model-bindings.json');
  const baseSettings = JSON.parse(agentHostRuntimeConfig.data['appsettings.json']);
  const policySourceFixture = {
    environmentClientSecretName: 'environment-policy-source-tls',
    environmentClientCertificateSha256: '1'.repeat(64),
    projectsCertificateSha256: '3'.repeat(64),
    backendCaSha256: '2'.repeat(64),
    pinRetireAtUtc: '2099-01-01T00:00:00Z',
  };
  const executeApprovedInput = (overrides = {}) => approvedInputFixture({
    gateway: {
      gatewayUrl: targetGatewayUrl,
      brokerIssuer: targetBrokerIssuer,
      apiAudience: targetApiAudience,
      ...overrides.gateway,
    },
    policyPin: { policyId: 'canonical', revision: 1, contentSha256: POLICY_SHA, ...overrides.policyPin },
    top: { policySource: policySourceFixture, ...overrides.top },
  });
  const withoutSourceEpoch = executeApprovedInput();
  delete withoutSourceEpoch.policyPin.sourceEpoch;
  writeFileSync(approvedPath, JSON.stringify(withoutSourceEpoch, null, 2));
  const noSourceInput = executeApprovedInput();
  delete noSourceInput.policySource;
  writeFileSync(approvedNoSourcePath, JSON.stringify(noSourceInput, null, 2));
  writeFileSync(overlayPath, JSON.stringify({
    kind: 'agentweaver.model-bindings-overlay',
    schemaVersion: 1,
    baseRevision: baseSettings.AgentHost.ModelBindingsRevision,
    baseModelBindings: baseSettings.AgentHost.ModelBindings,
    revision: 'p1-v1.0.2-test',
    modelBindings: {
      'byok-west': {
        ModelId: 'gpt-4.1',
        SourceMode: 'Byok',
        Provider: {
          Type: 'openai',
          BaseUrl: 'https://west.openai.azure.com/openai/v1',
          WireApi: 'responses',
        },
        SupportedReasoningEfforts: ['medium'],
      },
    },
    rateCard: { id: 'byok-test', version: '2026-12-01' },
    modelRates: { 'gpt-4.1': { input: '2', output: '8' } },
  }, null, 2));

  assert.throws(
    () => parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'canonical', '--execute']),
    /--canonical-preflight is required/,
  );
  assert.deepEqual(
    parseDeployKustomizeArgs([
      '--image-tag', selectedTag,
      '--egress-mode', 'canonical',
      '--canonical-preflight', 'approved.json',
      '--execute',
    ]),
    {
      imageTag: selectedTag,
      egressMode: 'canonical',
      execute: true,
      canonicalPreflight: 'approved.json',
    },
  );

  const encodedCa = Buffer.from(TEST_CLUSTER_CA_PEM, 'utf8').toString('base64');
  const digestHex = 'f'.repeat(64);
  const agentHostConfigBytes = Buffer.from(JSON.stringify({
    os: 'linux',
    architecture: 'amd64',
    config: {
      User: '1654:1654',
      Entrypoint: ['dotnet', 'Agentweaver.AgentHost.dll'],
      Labels: {
        'org.opencontainers.image.revision': 'b'.repeat(40),
        'io.agentweaver.source-tree': 'e'.repeat(40),
        'org.opencontainers.image.version': '1.0.0',
      },
    },
  }));
  const agentHostConfigDigest = `sha256:${createHash('sha256').update(agentHostConfigBytes).digest('hex')}`;
  const agentHostLayerBytes = Buffer.from('compressed-layer');
  const agentHostLayerDigest = `sha256:${createHash('sha256').update(agentHostLayerBytes).digest('hex')}`;
  const agentHostManifestBytes = Buffer.from(JSON.stringify({
    schemaVersion: 2,
    mediaType: 'application/vnd.oci.image.manifest.v1+json',
    config: {
      mediaType: 'application/vnd.oci.image.config.v1+json',
      digest: agentHostConfigDigest,
      size: agentHostConfigBytes.length,
    },
    layers: [{
      mediaType: 'application/vnd.oci.image.layer.v1.tar+gzip',
      digest: agentHostLayerDigest,
      size: agentHostLayerBytes.length,
    }],
  }));
  const agentHostDigest = `sha256:${createHash('sha256').update(agentHostManifestBytes).digest('hex')}`;
  const brokerMigrationSa = (() => {
    const kustomized = realRun('kubectl', ['kustomize', path.join(root, 'deploy', 'k8s', 'migrations', 'identity-broker')], { cwd: root });
    assert.equal(kustomized.status, 0);
    const docs = parseAllDocuments(applyTargetValues(kustomized.stdout, pairs)).map(doc => doc.toJS());
    return docs.find(doc => doc?.kind === 'ServiceAccount' && doc?.metadata?.name === 'identity-broker-migration');
  })();
  const brokerMigrationClientId = brokerMigrationSa.metadata.annotations['azure.workload.identity/client-id'];
  const brokerMigrationTenantId = brokerMigrationSa.metadata.annotations['azure.workload.identity/tenant-id'];
  const fetchImpl = async url => {
    const target = String(url);
    if (target.includes('/token')) {
      return new Response(JSON.stringify({ token: 'fake-token' }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      });
    }
    if (target.includes('/manifests/')) {
      return new Response(agentHostManifestBytes, {
        status: 200,
        headers: {
          'content-type': 'application/vnd.oci.image.manifest.v1+json',
          'docker-content-digest': agentHostDigest,
        },
      });
    }
    if (target.includes(`/blobs/${agentHostConfigDigest}`)) {
      return new Response(agentHostConfigBytes, {
        status: 200,
        headers: { 'content-type': 'application/vnd.oci.image.config.v1+json' },
      });
    }
    throw new Error(`Unexpected fetch URL: ${target}`);
  };

  const makeClusterHarness = ({
    namespaceExists = false,
    initialNamespaceAnnotations,
    initialPlatformEgress,
    brokerStaged = true,
    secretsStaged = true,
    denyInstallerRbacResource,
  } = {}) => {
    const writes = [];
    const appliedWorkloads = [];
    const appliedRbac = [];
    const createdResources = new Map();
    const grantedEnvironmentListResources = new Set();
    if (namespaceExists) {
      createdResources.set('Namespace/agentweaver', {
        apiVersion: 'v1',
        kind: 'Namespace',
        metadata: {
          name: 'agentweaver',
          ...(initialNamespaceAnnotations ? { annotations: initialNamespaceAnnotations } : {}),
        },
        status: { phase: 'Active' },
      });
    }
    if (initialPlatformEgress) {
      createdResources.set('CiliumNetworkPolicy/agenthost-platform-egress', initialPlatformEgress);
    }

    const exec = (command, args, opts = {}) => {
      if (command === 'kubectl' && args[0] === 'kustomize') {
        return realRun(command, args, opts);
      }
      if (command === 'docker' && args[0] === 'buildx') {
        const image = args[3] ?? '';
        const digest = image.includes('agentweaver-agenthost') ? agentHostDigest : `sha256:${digestHex}`;
        return { status: 0, stdout: `${digest}\n`, stderr: '' };
      }
      if (command === 'az' && args[0] === 'identity') {
        return {
          status: 0,
          stdout: args.includes('tsv')
            ? '11111111-1111-1111-1111-111111111111\n'
            : JSON.stringify({
              clientId: brokerMigrationClientId,
              tenantId: brokerMigrationTenantId,
            }),
          stderr: '',
        };
      }
      if (command === 'agentweaver') {
        throw new Error(`Unexpected agentweaver CLI call during bootstrap: ${args.join(' ')}`);
      }
      if (command === 'dotnet' && args.includes('--check-fresh')) {
        return { status: 0, stdout: freshnessStdout(), stderr: '' };
      }
      if (command === 'kubectl') {
        if (args[0] === 'config' && args[1] === 'current-context') {
          return { status: 0, stdout: `${TARGET_RG}-aks\n`, stderr: '' };
        }
        if (args[0] === 'config' && args[1] === 'view') {
          if (args.includes('--output')) {
            return { status: 0, stdout: `${KUBE_SERVER}:443\n`, stderr: '' };
          }
          return {
            status: 0,
            stdout: JSON.stringify([{ server: `${KUBE_SERVER}/`, 'certificate-authority-data': encodedCa }]),
            stderr: '',
          };
        }
        if (args[0] === 'auth' && args[1] === 'can-i') {
          if (args.includes('--as') && args[args.indexOf('--as') + 1] === 'system:serviceaccount:agentweaver:environment' &&
              args[2] === 'list' && [
                'networkpolicies.networking.k8s.io',
                'ciliumnetworkpolicies.cilium.io',
                'ciliumclusterwidenetworkpolicies.cilium.io',
              ].includes(args[3])) {
            return {
              status: 0,
              stdout: grantedEnvironmentListResources.has(args[3]) ? 'yes\n' : 'no\n',
              stderr: '',
            };
          }
          if (denyInstallerRbacResource && args[3] === denyInstallerRbacResource) {
            return { status: 0, stdout: 'no\n', stderr: '' };
          }
          return { status: 0, stdout: 'yes\n', stderr: '' };
        }
        if (args[0] === 'api-resources') {
          return { status: 0, stdout: '', stderr: '' };
        }
        if (args[0] === 'get' && args[1] === '--raw') {
          const ns = createdResources.get('Namespace/agentweaver');
          return {
            status: 0,
            stdout: JSON.stringify({
              apiVersion: 'v1',
              kind: 'NamespaceList',
              metadata: { resourceVersion: '100' },
              items: ns ? [ns] : [],
            }),
            stderr: '',
          };
        }
        if (args[0] === 'get') {
          const kind = args[1].toLowerCase();
          const name = args[2];
          if (kind === 'secret') {
            return {
              status: 0,
              stdout: secretsStaged
                ? [
                  'NAME TYPE',
                  'agenthost-tls kubernetes.io/tls',
                  'environment-tls kubernetes.io/tls',
                  'environment-policy-source-tls kubernetes.io/tls',
                  'events-and-sessions-tls kubernetes.io/tls',
                  'gateway-tls kubernetes.io/tls',
                  'identity-broker-internal-tls kubernetes.io/tls',
                  'identity-broker-tls kubernetes.io/tls',
                  'identity-broker-signing Opaque',
                  'knowledge-tls kubernetes.io/tls',
                  'mcp-tls kubernetes.io/tls',
                  'orchestrator-tls kubernetes.io/tls',
                  'projects-config-tls kubernetes.io/tls',
                  'web-tls kubernetes.io/tls',
                  'identity-broker-session-key Opaque',
                  'events-and-sessions-session-key Opaque',
                  'gateway-session-key Opaque',
                  'projects-config-session-key Opaque',
                ].join('\n')
                : 'NAME TYPE\n',
              stderr: '',
            };
          }
          if (kind === 'storageclass') {
            return {
              status: 0,
              stdout: JSON.stringify({
                apiVersion: 'storage.k8s.io/v1',
                kind: 'StorageClass',
                metadata: { name },
                provisioner: 'file.csi.azure.com',
                mountOptions: ['dir_mode=0755', 'file_mode=0644', 'uid=1000', 'gid=1000', 'mfsymlinks', 'cache=strict', 'actimeo=30'],
              }),
              stderr: '',
            };
          }
          if (kind === 'runtimeclass') {
            return {
              status: 0,
              stdout: JSON.stringify({
                apiVersion: 'node.k8s.io/v1',
                kind: 'RuntimeClass',
                metadata: { name },
                scheduling: { nodeSelector: { 'agentweaver.io/pool': 'kata' } },
              }),
              stderr: '',
            };
          }
          if (kind === 'nodes') {
            return {
              status: 0,
              stdout: JSON.stringify({
                items: [{
                  metadata: { name: 'kata-node-1' },
                  spec: { unschedulable: false },
                  status: { conditions: [{ type: 'Ready', status: 'True' }] },
                }],
              }),
              stderr: '',
            };
          }
          if (kind === 'daemonset' && name === 'ama-logs') {
            return {
              status: 0,
              stdout: JSON.stringify({
                metadata: { uid: 'ama-uid', generation: 2 },
                spec: { selector: { matchLabels: { 'ds': 'ama-logs' } } },
                status: { observedGeneration: 2, desiredNumberScheduled: 1, updatedNumberScheduled: 1, numberReady: 1, numberAvailable: 1 },
              }),
              stderr: '',
            };
          }
          if (kind === 'pods' || kind === 'jobs') {
            if (kind === 'pods' && args.includes('--namespace') && args[args.indexOf('--namespace') + 1] === 'kube-system') {
              return {
                status: 0,
                stdout: JSON.stringify({
                  items: [{
                    metadata: { ownerReferences: [{ uid: 'ama-uid' }] },
                    spec: { nodeName: 'kata-node-1' },
                    status: { conditions: [{ type: 'Ready', status: 'True' }] },
                  }],
                }),
                stderr: '',
              };
            }
            return { status: 0, stdout: JSON.stringify({ items: [] }), stderr: '' };
          }
          if (kind === 'pod') {
            return { status: 0, stdout: JSON.stringify({ status: { phase: 'Succeeded' } }), stderr: '' };
          }
          if (kind === 'lease') {
            const lease = createdResources.get('Lease/p1-db-maintenance-lock');
            if (lease) {
              return { status: 0, stdout: JSON.stringify(lease), stderr: '' };
            }
            return { status: 1, stdout: '', stderr: 'Error from server (NotFound): leases.coordination.k8s.io "p1-db-maintenance-lock" not found' };
          }
          if (kind === 'configmap' && name === 'identity-broker-runtime-config-v4') {
            return { status: 0, stdout: brokerStaged ? JSON.stringify(renderedBrokerMap) : '', stderr: '' };
          }
          if (kind === 'configmap') {
            const cm = createdResources.get(`ConfigMap/${name}`);
            return { status: 0, stdout: cm ? JSON.stringify(cm) : '', stderr: '' };
          }
          if (kind.startsWith('ciliumnetworkpolic')) {
            const policy = createdResources.get(`CiliumNetworkPolicy/${name}`);
            return { status: 0, stdout: policy ? JSON.stringify(policy) : '', stderr: '' };
          }
          if (kind === 'serviceaccount') {
            const sa = createdResources.get(`ServiceAccount/${name}`);
            if (args.some(arg => arg.startsWith('--ignore-not-found'))) {
              return { status: 0, stdout: sa ? JSON.stringify(sa) : '', stderr: '' };
            }
            return {
              status: 0,
              stdout: JSON.stringify(sa ?? {
                apiVersion: 'v1',
                kind: 'ServiceAccount',
                metadata: {
                  name,
                  annotations: {
                    'azure.workload.identity/client-id': '11111111-1111-1111-1111-111111111111',
                  },
                },
              }),
              stderr: '',
            };
          }
          return { status: 0, stdout: '', stderr: '' };
        }
        if (args[0] === 'logs') {
          if (args[1]?.startsWith('pod/agentweaver-install-smoke-')) {
            return { status: 0, stdout: 'SMOKE_OK\n', stderr: '' };
          }
          return { status: 0, stdout: '', stderr: '' };
        }
        if (args[0] === 'create') {
          const parsed = opts.input ? parse(opts.input) : undefined;
          if (parsed?.kind === 'List') {
            const smokePod = parsed.items.find(item => item.kind === 'Pod');
            writes.push({ op: 'create-smoke', smokeArgs: smokePod?.spec?.containers?.[0]?.command?.slice(4) ?? [] });
          } else if (parsed?.kind && parsed?.metadata?.name) {
            const key = `${parsed.kind}/${parsed.metadata.name}`;
            if (args.includes('--dry-run=server')) {
              return { status: 0, stdout: `${key}\n`, stderr: '' };
            }
            if (createdResources.has(key) && parsed.kind === 'Namespace' &&
                parsed.metadata.name === 'agentweaver') {
              return { status: 1, stdout: '', stderr: `Error from server (AlreadyExists): ${key} already exists` };
            }
            if (parsed.kind === 'Namespace') {
              assert.ok(args.includes('--server') && args.includes('--certificate-authority') &&
                args.includes('--tls-server-name') && args.includes('--insecure-skip-tls-verify=false'));
            }
            if (parsed.kind === 'Lease') {
              parsed.metadata.uid = 'lease-uid-1';
              parsed.metadata.resourceVersion = '1';
            }
            createdResources.set(key, parsed);
            writes.push({ op: 'create', key });
          } else {
            writes.push({ op: 'create', args });
          }
          return { status: 0, stdout: '', stderr: '' };
        }
        if (args[0] === 'apply') {
          const list = parse(opts.input);
          const items = list.items ?? [];
          if (items.some(i => ['Role', 'RoleBinding', 'ClusterRole', 'ClusterRoleBinding'].includes(i.kind))) {
            assert.equal(appliedWorkloads.length, 0);
            appliedRbac.push(...items);
            for (const item of items) {
              for (const rule of item.rules ?? []) {
                for (const group of rule.apiGroups ?? []) {
                  for (const res of rule.resources ?? []) {
                    grantedEnvironmentListResources.add(`${res}.${group}`);
                  }
                }
              }
            }
            writes.push({ op: 'apply-rbac', count: items.length });
          } else {
            appliedWorkloads.push(...items);
            writes.push({ op: 'apply', count: items.length });
          }
          return { status: 0, stdout: '', stderr: '' };
        }
        if (['delete', 'patch', 'annotate', 'scale'].includes(args[0])) {
          writes.push({ op: args[0], args });
          return { status: 0, stdout: '', stderr: '' };
        }
        if (args[0] === 'wait' || args[0] === 'rollout') {
          return { status: 0, stdout: '', stderr: '' };
        }
      }
      throw new Error(`Unexpected command: ${command} ${args.join(' ')}`);
    };

    return { exec, writes, appliedWorkloads, appliedRbac, createdResources };
  };

  try {
    // 1. Realistic first-run on empty target (missing Broker config & Secrets):
    //    reserves Namespace/agentweaver atomically with canonical pin, then stops before migrations/workloads.
    const stageRequired = makeClusterHarness({ brokerStaged: false, secretsStaged: false });
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: approvedPath,
        },
        {
          root: isolatedRoot,
          exec: stageRequired.exec,
          fetchImpl,
          log: () => {},
          sleep: async () => {},
          verifyImageCapability: async () => {},
          deleteMaintenanceLease: async () => {},
        },
      ),
      /Live ConfigMap\/identity-broker-runtime-config-v4 is missing/,
    );
    const reservedNs = stageRequired.createdResources.get('Namespace/agentweaver');
    assert.ok(reservedNs);
    const rawPin = reservedNs.metadata?.annotations?.['agentweaver.io/canonical-install-pin'];
    assert.ok(rawPin);
    const pinData = JSON.parse(rawPin);
    assert.equal(pinData.target, TARGET_RG);
    assert.equal(pinData.policyId, 'canonical');
    assert.equal(pinData.policyRevision, '1');
    assert.equal(pinData.policyContentSha256, POLICY_SHA);
    assert.equal(pinData.policySourceEpoch, undefined);
    assert.equal(stageRequired.appliedWorkloads.length, 0);

    // 2. Exact replay after staging Broker config and Secrets finishes control-plane deploy before policy approval,
    //    verifies live HTTPRoute, and logs exact owner approval commands.
    const replayLogs = [];
    const replayAfterStaging = makeClusterHarness({
      namespaceExists: true,
      initialNamespaceAnnotations: { 'agentweaver.io/canonical-install-pin': rawPin },
      brokerStaged: true,
      secretsStaged: true,
    });
    const replayResult = await deployKustomize(
      {
        imageTag: selectedTag,
        egressMode: 'canonical',
        execute: true,
        resourceGroup: TARGET_RG,
        agentHostEgressAudit: 'off',
        modelBindings: overlayPath,
        canonicalPreflight: approvedPath,
      },
      {
        root: isolatedRoot,
        exec: replayAfterStaging.exec,
        fetchImpl,
        log: message => replayLogs.push(message),
        sleep: async () => {},
        verifyImageCapability: async () => {},
        deleteMaintenanceLease: async () => {},
      },
    );
    assert.equal(replayResult.egressMode, 'canonical');
    assert.equal(replayResult.executed, true);
    assert.equal(replayResult.canonicalPin.operationDigest, pinData.operationDigest);
    assert.ok(replayResult.modelHosts.includes('west.openai.azure.com'));
    const appliedEnvConfig = replayAfterStaging.appliedWorkloads.find(
      r => r.kind === 'ConfigMap' && r.metadata?.name === 'environment-runtime-config',
    );
    assert.equal(appliedEnvConfig.data.Environment__PlatformEgress__Mode, 'canonical');
    assert.equal(appliedEnvConfig.data.Environment__PlatformEgress__Source__Enabled, 'true');
    assert.equal(appliedEnvConfig.data.Environment__PlatformEgress__Pin__PolicyId, 'canonical');
    assert.equal(appliedEnvConfig.data.Environment__PlatformEgress__Pin__Revision, '1');
    assert.equal(appliedEnvConfig.data.Environment__PlatformEgress__Pin__ContentSha256, POLICY_SHA);
    assert.equal(
      appliedEnvConfig.data.Environment__PlatformEgress__Source__Tls__ClientCertificatePemPath,
      '/var/run/environment-policy-source-tls/tls.crt',
    );
    const appliedProjectsConfig = replayAfterStaging.appliedWorkloads.find(
      r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config',
    );
    assert.equal(appliedProjectsConfig.data.ProjectsConfig__PolicySource__Enabled, 'true');
    assert.equal(replayAfterStaging.appliedRbac.length, 4);
    assert.ok(replayAfterStaging.appliedRbac.some(r => r.kind === 'Role' && r.metadata.name === 'environment-canonical-egress-reader'));
    assert.ok(replayAfterStaging.appliedRbac.some(r => r.kind === 'ClusterRole' && r.metadata.name === 'environment-canonical-egress-reader'));
    assert.equal(
      replayAfterStaging.appliedWorkloads.some(r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'agenthost-model-egress'),
      false,
    );
    const appliedDnsPolicy = replayAfterStaging.appliedWorkloads.find(
      r => r.kind === 'NetworkPolicy' && r.metadata?.name === 'allow-dns-egress',
    );
    assert.deepEqual(appliedDnsPolicy.spec.podSelector, {
      matchExpressions: [{ key: 'agentweaver.dev/buildtest-role', operator: 'DoesNotExist' }],
    });
    const smokeWrite = replayAfterStaging.writes.find(w => w.op === 'create-smoke');
    assert.deepEqual(smokeWrite.smokeArgs, []);
    assert.ok(replayLogs.some(line => line.includes('Control plane is ready with canonical egress restrictions and policy pending')));

    // 3. Missing policySource in approved input stops before any exec or writes.
    const unprovisioned = makeClusterHarness();
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: approvedNoSourcePath,
        },
        { root: isolatedRoot, exec: unprovisioned.exec, fetchImpl, log: () => {} },
      ),
      /must include policySource when --execute is used/,
    );
    assert.deepEqual(unprovisioned.writes, []);

    // 4. Existing target without canonical install pin stops before any writes.
    const existingUnpinned = makeClusterHarness({ namespaceExists: true });
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: approvedPath,
        },
        { root: isolatedRoot, exec: existingUnpinned.exec, fetchImpl, log: () => {} },
      ),
      /already exists without agentweaver\.io\/canonical-install-pin/,
    );
    assert.deepEqual(existingUnpinned.writes, []);

    // 5. Changed policy pin or changed policySource stops before any writes.
    const changedPinData = { ...pinData, policyRevision: '3' };
    const mismatchedPinHarness = makeClusterHarness({
      namespaceExists: true,
      initialNamespaceAnnotations: { 'agentweaver.io/canonical-install-pin': JSON.stringify(changedPinData) },
    });
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: approvedPath,
        },
        { root: isolatedRoot, exec: mismatchedPinHarness.exec, fetchImpl, log: () => {} },
      ),
      /refusing a second or changed target operation/,
    );
    assert.deepEqual(mismatchedPinHarness.writes, []);

    const changedSourcePath = path.join(fixtureDir, 'approved-changed-source.json');
    const changedSourceInput = executeApprovedInput({
      top: {
        policySource: {
          ...policySourceFixture,
          environmentClientCertificateSha256: '9'.repeat(64),
        },
      },
    });
    delete changedSourceInput.policyPin.sourceEpoch;
    writeFileSync(changedSourcePath, JSON.stringify(changedSourceInput, null, 2));
    const mismatchedSourceHarness = makeClusterHarness({
      namespaceExists: true,
      initialNamespaceAnnotations: { 'agentweaver.io/canonical-install-pin': rawPin },
    });
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: changedSourcePath,
        },
        { root: isolatedRoot, exec: mismatchedSourceHarness.exec, fetchImpl, log: () => {} },
      ),
      /refusing a second or changed target operation/,
    );
    assert.deepEqual(mismatchedSourceHarness.writes, []);

    // 6. Mismatched gateway.brokerIssuer or non-canonical/rev-1 policyPin stops before any writes.
    const wrongIssuerPath = path.join(fixtureDir, 'approved-wrong-issuer.json');
    const wrongIssuerInput = executeApprovedInput({
      gateway: { brokerIssuer: 'https://wrong-issuer.example' },
    });
    delete wrongIssuerInput.policyPin.sourceEpoch;
    writeFileSync(wrongIssuerPath, JSON.stringify(wrongIssuerInput, null, 2));
    const wrongIssuerHarness = makeClusterHarness();
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: wrongIssuerPath,
        },
        { root: isolatedRoot, exec: wrongIssuerHarness.exec, fetchImpl, log: () => {} },
      ),
      /does not match ConfigMap\/gateway-runtime-config Identity__Issuer/,
    );
    assert.deepEqual(wrongIssuerHarness.writes, []);

    const wrongRevPath = path.join(fixtureDir, 'approved-wrong-rev.json');
    const wrongRevInput = executeApprovedInput({ policyPin: { revision: 2 } });
    delete wrongRevInput.policyPin.sourceEpoch;
    writeFileSync(wrongRevPath, JSON.stringify(wrongRevInput, null, 2));
    const wrongRevHarness = makeClusterHarness();
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: wrongRevPath,
        },
        { root: isolatedRoot, exec: wrongRevHarness.exec, fetchImpl, log: () => {} },
      ),
      /policyPin\.policyId="canonical" and policyPin\.revision=1/,
    );
    assert.deepEqual(wrongRevHarness.writes, []);

    // 6b. Missing installer RBAC to create canonical Environment read-only grants stops before writes.
    for (const resource of [
      'roles.rbac.authorization.k8s.io',
      'rolebindings.rbac.authorization.k8s.io',
      'clusterroles.rbac.authorization.k8s.io',
      'clusterrolebindings.rbac.authorization.k8s.io',
    ]) {
      const deniedRbac = makeClusterHarness({ denyInstallerRbacResource: resource });
      await assert.rejects(
        deployKustomize(
          {
            imageTag: selectedTag,
            egressMode: 'canonical',
            execute: true,
            resourceGroup: TARGET_RG,
            agentHostEgressAudit: 'off',
            modelBindings: overlayPath,
            canonicalPreflight: approvedPath,
          },
          { root: isolatedRoot, exec: deniedRbac.exec, fetchImpl, log: () => {} },
        ),
        new RegExp(`cannot (?:create|get|patch) ${resource.replaceAll('.', '\\.')}`),
      );
      assert.deepEqual(deniedRbac.writes, []);
    }

    // 7. Non-System-only agenthost-platform-egress stops canonical install.
    const widenedSeed = makeClusterHarness({
      namespaceExists: true,
      initialNamespaceAnnotations: { 'agentweaver.io/canonical-install-pin': rawPin },
      initialPlatformEgress: {
        apiVersion: 'cilium.io/v2',
        kind: 'CiliumNetworkPolicy',
        metadata: { name: 'agenthost-platform-egress', namespace: 'agentweaver' },
        spec: {
          endpointSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
          egress: [{ toFQDNs: [{ matchName: 'extra.example.com' }] }],
        },
      },
    });
    await assert.rejects(
      deployKustomize(
        {
          imageTag: selectedTag,
          egressMode: 'canonical',
          execute: true,
          resourceGroup: TARGET_RG,
          agentHostEgressAudit: 'off',
          modelBindings: overlayPath,
          canonicalPreflight: approvedPath,
        },
        {
          root: isolatedRoot,
          exec: widenedSeed.exec,
          fetchImpl,
          log: () => {},
          sleep: async () => {},
          verifyImageCapability: async () => {},
          deleteMaintenanceLease: async () => {},
        },
      ),
      /is not System-only \(DNS-only\)/,
    );
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});

test('buildProjectsConfigMigrationJob sets canonical egress mode env only for canonical migration jobs', () => {
  const clientId = '11111111-1111-1111-1111-111111111111';
  const exec = (command, args) => {
    if (command === 'kubectl' && args[0] === 'get' && args[1] === 'serviceaccount') {
      return {
        status: 0,
        stdout: JSON.stringify({
          metadata: {
            name: 'projects-config-migration',
            annotations: { 'azure.workload.identity/client-id': clientId },
          },
        }),
        stderr: '',
      };
    }
    if (command === 'az' && args[0] === 'identity' && args[1] === 'show') {
      return { status: 0, stdout: `${clientId}\n`, stderr: '' };
    }
    throw new Error(`Unexpected command: ${command} ${args.join(' ')}`);
  };
  const digests = new Map([['agentweaver.projects.config', `sha256:${'a'.repeat(64)}`]]);
  const registries = new Map([['agentweaver.projects.config', 'ghcr.io/sabbour']]);
  const pairs = targetValuePairs('agentweaver');

  const legacyJob = buildProjectsConfigMigrationJob(
    root, exec, 'ctx', digests, registries, 'agentweaver', pairs, 'projects-config-migration-legacy',
  );
  assert.equal(
    legacyJob.spec.template.spec.containers[0].env.some(e => e.name === 'ProjectsConfig__Migration__EgressMode'),
    false,
  );

  const canonicalJob = buildProjectsConfigMigrationJob(
    root, exec, 'ctx', digests, registries, 'agentweaver', pairs, 'projects-config-migration-canonical',
    undefined, 'run-1', undefined, 'canonical',
  );
  assert.equal(
    canonicalJob.spec.template.spec.containers[0].env.find(e => e.name === 'ProjectsConfig__Migration__EgressMode')?.value,
    'canonical',
  );

  const overrideJob = buildProjectsConfigMigrationJob(
    root, exec, 'ctx', digests, registries, 'agentweaver', pairs, 'projects-config-settlement-canonical',
    ['dotnet', 'Agentweaver.Projects.Config.dll', '--settle-credential-operations'], 'run-1', undefined, 'canonical',
  );
  assert.equal(
    overrideJob.spec.template.spec.containers[0].env.some(e => e.name === 'ProjectsConfig__Migration__EgressMode'),
    false,
  );
});
