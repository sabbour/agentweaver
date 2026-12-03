import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import {
  applyProviderHostRequestOverlay,
  parseProviderHostRequestOverlay,
} from '../provider-host-request-overlay.mjs';
import {
  PROVIDER_REMOVAL_OVERLAY_KIND,
  applyProviderRemovalOverlay,
  parseProviderRemovalOverlay,
  requireFirstEnablementRemovalImages,
  requireLiveProviderRemovalPreserved,
} from '../provider-removal-overlay.mjs';
import { parseDeployKustomizeArgs, verifyImageCapability } from '../deploy-kustomize.mjs';
import { parseDeployFromCommitArgs } from '../deploy-from-commit.mjs';
import { parseKustomizeResources } from '../kustomize-runtime.mjs';
import { applyTargetValues, targetValuePairs } from '../target-values.mjs';
import {
  buildIdentityBrokerProviderPlan,
  preserveIdentityBrokerProviderSetup,
} from '../../azure/lib/identity-broker-provider-setup.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');

function makeFixtureResources() {
  return [
    {
      apiVersion: 'v1',
      kind: 'ConfigMap',
      metadata: { name: 'projects-config-runtime-config', namespace: 'agentweaver' },
      data: {
        ProjectsConfig__Database__WorkloadIdentity__ClientId: '11111111-1111-1111-1111-111111111111',
      },
    },
    {
      apiVersion: 'v1',
      kind: 'ConfigMap',
      metadata: { name: 'environment-runtime-config', namespace: 'agentweaver' },
      data: {
        Environment__Database__WorkloadIdentity__ClientId: '22222222-2222-2222-2222-222222222222',
      },
    },
    {
      apiVersion: 'v1',
      kind: 'ConfigMap',
      metadata: { name: 'identity-broker-runtime-config-v4', namespace: 'agentweaver' },
      immutable: true,
      data: {
        IdentityBroker__SecretRedemption__WorkloadIdentityClientId: '33333333-3333-3333-3333-333333333333',
      },
    },
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name: 'projects-config', namespace: 'agentweaver' },
      spec: {
        template: {
          spec: {
            volumes: [],
            containers: [{ name: 'projects-config', ports: [{ name: 'https', containerPort: 8443 }], volumeMounts: [] }],
          },
        },
      },
    },
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name: 'environment', namespace: 'agentweaver' },
      spec: {
        template: {
          spec: {
            volumes: [],
            containers: [{ name: 'environment', ports: [{ name: 'https', containerPort: 8443 }], volumeMounts: [] }],
          },
        },
      },
    },
    {
      apiVersion: 'apps/v1',
      kind: 'Deployment',
      metadata: { name: 'identity-broker', namespace: 'agentweaver' },
      spec: {
        template: {
          spec: {
            volumes: [],
            containers: [{
              name: 'identity-broker',
              ports: [{ name: 'https', containerPort: 8443 }, { name: 'hosted-catalog', containerPort: 8444 }],
              env: [{ name: 'Kestrel__Endpoints__Https__Url', value: 'https://+:8443' }],
              volumeMounts: [],
            }],
          },
        },
      },
    },
    {
      apiVersion: 'v1',
      kind: 'Service',
      metadata: { name: 'projects-config', namespace: 'agentweaver' },
      spec: { ports: [{ name: 'https', port: 8443, targetPort: 'https' }] },
    },
    {
      apiVersion: 'v1',
      kind: 'Service',
      metadata: { name: 'environment', namespace: 'agentweaver' },
      spec: { ports: [{ name: 'https', port: 8443, targetPort: 'https' }] },
    },
    {
      apiVersion: 'v1',
      kind: 'Service',
      metadata: { name: 'identity-broker', namespace: 'agentweaver' },
      spec: { ports: [{ name: 'https', port: 443, targetPort: 'https' }, { name: 'hosted-catalog', port: 8444, targetPort: 'hosted-catalog' }] },
    },
  ];
}

test('parseProviderRemovalOverlay validates schema and distinct SHA-256 digests', () => {
  const valid = parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: 'a'.repeat(64),
    brokerCertificateSha256: 'b'.repeat(64),
  }));
  assert.equal(valid.projectsCertificateSha256, 'a'.repeat(64));
  assert.equal(valid.brokerCertificateSha256, 'b'.repeat(64));

  assert.throws(() => parseProviderRemovalOverlay('{bad'), /valid JSON/);
  assert.throws(() => parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: 'a'.repeat(64),
    brokerCertificateSha256: 'b'.repeat(64),
    privateKey: 'nope',
  })), /unsupported field/);
  assert.throws(() => parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: 'a'.repeat(64),
    brokerCertificateSha256: 'a'.repeat(64),
  })), /distinct/);
});

test('applyProviderRemovalOverlay configures Projects, Identity Broker, and Cilium policies without mutating immutable Broker ConfigMap', () => {
  const resources = makeFixtureResources();
  const overlay = parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '1'.repeat(64),
    brokerCertificateSha256: '2'.repeat(64),
  }));

  applyProviderRemovalOverlay(resources, overlay);

  const projectsConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata.name === 'projects-config-runtime-config');
  const brokerConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata.name === 'identity-broker-runtime-config-v4');
  const brokerDeployment = resources.find(r => r.kind === 'Deployment' && r.metadata.name === 'identity-broker');
  const brokerService = resources.find(r => r.kind === 'Service' && r.metadata.name === 'identity-broker');

  assert.equal(projectsConfig.data.ProjectsConfig__ProviderRemovalAcceptanceEnabled, 'true');
  assert.equal(projectsConfig.data.ProjectsConfig__ProviderRemovalLegacyCheck__Tls__ListenerPort, '8446');
  assert.equal(projectsConfig.data.ProjectsConfig__ProviderRemovalLegacyCheck__Tls__PeerOwnerAddress,
    'https://identity-broker.agentweaver.svc.cluster.local:8446/');
  assert.equal(projectsConfig.data.ServiceBackendCrl__LoopbackPort, '8445');

  assert.deepEqual(Object.keys(brokerConfig.data), ['IdentityBroker__SecretRedemption__WorkloadIdentityClientId']);

  const brokerContainer = brokerDeployment.spec.template.spec.containers[0];
  const removalPort = brokerContainer.ports.find(p => p.name === 'removal-check');
  assert.ok(removalPort);
  assert.equal(removalPort.containerPort, 8446);
  assert.ok(removalPort.name.length <= 15);
  assert.match(removalPort.name, /^[a-z0-9]([-a-z0-9]*[a-z0-9])?$/);
  assert.ok(brokerContainer.env.some(e => e.name === 'Kestrel__Endpoints__ProviderRemovalLegacyCheck__Url' && e.value === 'https://+:8446'));
  assert.ok(brokerContainer.env.some(e => e.name === 'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalCertificateSha256' && e.value === '2'.repeat(64)));
  const svcPort = brokerService.spec.ports.find(p => p.name === 'removal-check');
  assert.ok(svcPort);
  assert.equal(svcPort.port, 8446);
  assert.equal(svcPort.targetPort, 'removal-check');
  assert.ok(svcPort.name.length <= 15);

  const projectsPolicy = resources.find(r => r.kind === 'CiliumNetworkPolicy' && r.metadata.name === 'projects-config-provider-removal-network');
  const brokerPolicy = resources.find(r => r.kind === 'CiliumNetworkPolicy' && r.metadata.name === 'identity-broker-provider-removal-network');
  assert.ok(projectsPolicy);
  assert.ok(brokerPolicy);
  assert.equal(projectsPolicy.spec.egress[0].toPorts[0].rules.dns[0].matchName, 'identity-broker.agentweaver.svc.cluster.local');
  assert.equal(projectsPolicy.spec.egress[1].toPorts[0].ports[0].port, '8446');
  assert.equal(brokerPolicy.spec.ingress[0].toPorts[0].ports[0].port, '8446');
});

test('provider-host-request and provider-removal overlays coexist in either order', () => {
  const hostOverlay = parseProviderHostRequestOverlay(JSON.stringify({
    kind: 'agentweaver.provider-host-request-overlay',
    schemaVersion: 1,
    projectsCertificateSha256: '3'.repeat(64),
    environmentCertificateSha256: '4'.repeat(64),
  }));
  const removalOverlay = parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '5'.repeat(64),
    brokerCertificateSha256: '6'.repeat(64),
  }));

  const orderA = makeFixtureResources();
  applyProviderHostRequestOverlay(orderA, hostOverlay);
  applyProviderRemovalOverlay(orderA, removalOverlay);

  const orderB = makeFixtureResources();
  applyProviderRemovalOverlay(orderB, removalOverlay);
  applyProviderHostRequestOverlay(orderB, hostOverlay);

  for (const res of [orderA, orderB]) {
    const pcDep = res.find(r => r.kind === 'Deployment' && r.metadata.name === 'projects-config');
    const crlMounts = pcDep.spec.template.spec.containers[0].volumeMounts.filter(m => m.name === 'service-backend-crl');
    assert.equal(crlMounts.length, 1);
  }
});

test('requireLiveProviderRemovalPreserved and requireFirstEnablementRemovalImages enforce safe rollout', () => {
  const enabled = makeFixtureResources();
  applyProviderRemovalOverlay(enabled, parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '1'.repeat(64),
    brokerCertificateSha256: '2'.repeat(64),
  })));
  const disabled = makeFixtureResources();

  const liveProjects = enabled.find(r => r.kind === 'ConfigMap' && r.metadata.name === 'projects-config-runtime-config');
  const liveBroker = enabled.find(r => r.kind === 'Deployment' && r.metadata.name === 'identity-broker');
  const disabledProjects = disabled.find(r => r.kind === 'ConfigMap' && r.metadata.name === 'projects-config-runtime-config');
  const disabledBroker = disabled.find(r => r.kind === 'Deployment' && r.metadata.name === 'identity-broker');

  assert.throws(() => requireLiveProviderRemovalPreserved(liveProjects, liveBroker, disabledProjects, disabledBroker),
    /Supply --provider-removal/);
  assert.doesNotThrow(() => requireLiveProviderRemovalPreserved(liveProjects, liveBroker, liveProjects, liveBroker));

  assert.throws(() => requireFirstEnablementRemovalImages(
    { kind: PROVIDER_REMOVAL_OVERLAY_KIND },
    disabledProjects,
    disabledBroker,
    new Map([['agentweaver.projects.config', 'sha256:aaa']]),
  ), /agentweaver\.identity\.broker/);
});

test('CLI parsers accept --provider-removal', () => {
  const kustomizeArgs = parseDeployKustomizeArgs([
    '--image-tag', `sha-${'a'.repeat(40)}`,
    '--provider-removal', 'removal.json',
    '--execute',
  ]);
  assert.equal(kustomizeArgs.providerRemoval, 'removal.json');

  const commitArgs = parseDeployFromCommitArgs([
    'a'.repeat(40),
    '--provider-removal', 'removal.json',
    '--execute',
  ]);
  assert.ok(commitArgs.providerRemoval.endsWith('removal.json'));
});

test('preserveIdentityBrokerProviderSetup supports first enablement and certificate rotation while keeping map and UID fence', () => {
  const rendered = execFileSync('kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')], {
    cwd: root, encoding: 'utf8',
  });
  const pairs = targetValuePairs(root, 'agentweaver');
  const baseResources = parseKustomizeResources(applyTargetValues(rendered, pairs)).items;
  const baseBrokerDeployment = baseResources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'identity-broker');
  const baseBrokerMap = baseResources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'identity-broker-runtime-config-v4');

  const plan = buildIdentityBrokerProviderPlan({
    IdentityBroker: {
      WebOrigin: 'https://portal.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io',
      CopilotConnection: {
        ProjectsOwnerAddress: 'https://projects-config.agentweaver.svc.cluster.local:8443/',
        ClientId: 'Iv1.test',
        CallbackUri: 'https://portal.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/auth/github/copilot-app/callback',
        ClientSecretReference: { Id: 'copilot-secret', Version: 'ver1' },
      },
      GitHubRepoApp: {
        OAuthClientId: 'Iv1.repo',
        CallbackUri: 'https://portal.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/auth/github/repo-app/callback',
        AppId: 12345,
        AppSlug: 'agentweaver-test-app',
        PrivateKeySecretId: 'repo-app-key',
        PrivateKeySecretVersion: 'ver2',
      },
    },
    SecretBindings: {
      IdentityBroker__GitHubRepoApp__OAuthClientSecret: {
        SecretKeyRef: { Name: 'identity-broker-client-secrets', Key: 'github-repo-app-secret' },
      },
    },
  }, root, 'agentweaver');

  const managedLive = structuredClone(baseBrokerDeployment);
  plan.configMap.metadata.uid = 'cm-uid-1';
  plan.configMap.metadata.resourceVersion = '10';
  managedLive.metadata.uid = 'live-uid-1';
  managedLive.metadata.resourceVersion = '42';
  managedLive.spec.template.metadata ??= {};
  managedLive.spec.template.metadata.annotations = {
    ...managedLive.spec.template.metadata.annotations,
    ...plan.deployment.podTemplateAnnotations,
  };
  const liveContainer = managedLive.spec.template.spec.containers.find(c => c.name === 'identity-broker');
  liveContainer.envFrom = liveContainer.envFrom.map(item =>
    item.configMapRef ? { ...item, configMapRef: { ...item.configMapRef, name: plan.configMap.metadata.name } } : item);
  liveContainer.env.push(...plan.deployment.env);

  const firstEnablementResources = structuredClone(baseResources);
  applyProviderRemovalOverlay(firstEnablementResources, parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '1'.repeat(64),
    brokerCertificateSha256: '2'.repeat(64),
  })));
  const fence1 = preserveIdentityBrokerProviderSetup(
    firstEnablementResources,
    managedLive,
    name => (name === plan.configMap.metadata.name ? plan.configMap : baseBrokerMap),
    root,
    'agentweaver',
  );
  assert.equal(fence1.deploymentUid, 'live-uid-1');
  assert.equal(fence1.deploymentResourceVersion, '42');
  assert.equal(fence1.configMap, plan.configMap.metadata.name);

  // Simulate rotation: live has old overlay pins, candidate has new overlay pins.
  const rotatedLiveResources = structuredClone(baseResources);
  applyProviderRemovalOverlay(rotatedLiveResources, parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '1'.repeat(64),
    brokerCertificateSha256: '2'.repeat(64),
  })));
  const rotatedLive = rotatedLiveResources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'identity-broker');
  rotatedLive.metadata.uid = 'live-uid-2';
  rotatedLive.metadata.resourceVersion = '43';
  rotatedLive.spec.template.metadata.annotations = {
    ...rotatedLive.spec.template.metadata.annotations,
    ...plan.deployment.podTemplateAnnotations,
  };
  const rotatedLiveContainer = rotatedLive.spec.template.spec.containers.find(c => c.name === 'identity-broker');
  rotatedLiveContainer.envFrom = rotatedLiveContainer.envFrom.map(item =>
    item.configMapRef ? { ...item, configMapRef: { ...item.configMapRef, name: plan.configMap.metadata.name } } : item);
  rotatedLiveContainer.env.push(...plan.deployment.env);

  const rotatedCandidateResources = structuredClone(baseResources);
  applyProviderRemovalOverlay(rotatedCandidateResources, parseProviderRemovalOverlay(JSON.stringify({
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: '3'.repeat(64),
    brokerCertificateSha256: '4'.repeat(64),
  })));
  const fence2 = preserveIdentityBrokerProviderSetup(
    rotatedCandidateResources,
    rotatedLive,
    name => (name === plan.configMap.metadata.name ? plan.configMap : baseBrokerMap),
    root,
    'agentweaver',
  );
  assert.equal(fence2.deploymentUid, 'live-uid-2');
  assert.equal(fence2.deploymentResourceVersion, '43');
  assert.equal(fence2.configMap, plan.configMap.metadata.name);
});

test('verifyImageCapability rejects old digests lacking removal or Broker LoopbackCrl and accepts capable commits', async () => {
  const oldSha = '6337649d202ce43a89b71c245d8744c74062670f';
  const oldTree = execFileSync('git', ['rev-parse', '--verify', `${oldSha}^{tree}`], { cwd: root, encoding: 'utf8' }).trim();
  const fakeExec = (cmd, args) => {
    if (cmd === 'git' && args[0] === 'fetch') return { status: 0, stdout: '', stderr: '' };
    if (cmd === 'git' && args[0] === 'merge-base') return { status: 0, stdout: '', stderr: '' };
    if (cmd === 'git' && args[0] === 'rev-parse') return { status: 0, stdout: `${oldTree}\n`, stderr: '' };
    if (cmd === 'git' && args[0] === 'cat-file') return { status: 0, stdout: '', stderr: '' };
    if (cmd === 'git' && args[0] === 'show') {
      // Simulate old Broker Program.cs without AddLoopbackCrl/MapLoopbackCrl
      return { status: 0, stdout: 'builder.AddProviderRemovalLegacyCheckTls();', stderr: '' };
    }
    return { status: 1, stdout: '', stderr: '' };
  };

  await assert.rejects(
    () => verifyImageCapability({
      image: `ghcr.io/sabbour/agentweaver.identity.broker@sha256:${'a'.repeat(64)}`,
      capability: 'identity-broker-provider-removal',
      root,
      exec: fakeExec,
      readImage: async () => ({ sourceSha: oldSha, sourceTree: oldTree }),
    }),
    /does not support provider removal legacy check and loopback CRL/,
  );

  const capableExec = (cmd, args) => {
    if (cmd === 'git' && args[0] === 'show') {
      return { status: 0, stdout: 'AddLoopbackCrl\nMapLoopbackCrl', stderr: '' };
    }
    return fakeExec(cmd, args);
  };
  await assert.doesNotReject(() => verifyImageCapability({
    image: `ghcr.io/sabbour/agentweaver.identity.broker@sha256:${'a'.repeat(64)}`,
    capability: 'identity-broker-provider-removal',
    root,
    exec: capableExec,
    readImage: async () => ({ sourceSha: oldSha, sourceTree: oldTree }),
  }));
});
