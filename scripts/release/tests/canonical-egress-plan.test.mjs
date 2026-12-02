import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { parse } from 'yaml';
import {
  applyCanonicalEgressPlan,
  deployKustomize,
  extractAgentHostModelHosts,
  parseDeployKustomizeArgs,
  stampAgentHostModelEgress,
} from '../deploy-kustomize.mjs';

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
});

test('parseDeployKustomizeArgs accepts canonical mode without --execute and rejects invalid or duplicate flags', () => {
  assert.deepEqual(
    parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'canonical']),
    { imageTag: selectedTag, egressMode: 'canonical', execute: false },
  );
  assert.deepEqual(
    parseDeployKustomizeArgs(['--image-tag', selectedTag, '--egress-mode', 'canonical', '--execute']),
    { imageTag: selectedTag, egressMode: 'canonical', execute: true },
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
    /Canonical egress execution \(--execute\) is disabled/,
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
    assert.equal(result.seedPolicy.metadata.name, 'agenthost-platform-egress');
    assert.equal(
      logs.some(line => /Allowed AgentHost model egress/i.test(line)),
      false,
    );
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
  }
});
