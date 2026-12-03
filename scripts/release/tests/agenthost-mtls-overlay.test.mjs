import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseAllDocuments } from 'yaml';
import {
  applyAgentHostMtlsOverlay,
  parseAgentHostMtlsOverlay,
  requireLiveAgentHostMtlsPreserved,
} from '../agenthost-mtls-overlay.mjs';
import { applyProviderHostRequestOverlay, parseProviderHostRequestOverlay } from '../provider-host-request-overlay.mjs';
import { applyProviderRemovalOverlay, parseProviderRemovalOverlay } from '../provider-removal-overlay.mjs';
import { deployKustomize, parseDeployKustomizeArgs, verifyImageCapability } from '../deploy-kustomize.mjs';
import { parseDeployFromCommitArgs } from '../deploy-from-commit.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const ENV_PIN = '1'.repeat(64);
const ORCH_PIN = '2'.repeat(64);
const GW_PIN = '3'.repeat(64);

function renderOfflineKustomize() {
  const rendered = execFileSync('kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')], {
    cwd: root,
    encoding: 'utf8',
  });
  return parseAllDocuments(rendered).map(doc => doc.toJSON());
}

test('parseAgentHostMtlsOverlay validates schema and distinct SHA-256 digests', () => {
  const valid = parseAgentHostMtlsOverlay(JSON.stringify({
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: ENV_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
    gatewayCertificateSha256: GW_PIN,
  }));
  assert.equal(valid.environmentCertificateSha256, ENV_PIN);
  assert.equal(valid.orchestratorCertificateSha256, ORCH_PIN);
  assert.equal(valid.gatewayCertificateSha256, GW_PIN);

  assert.throws(() => parseAgentHostMtlsOverlay(JSON.stringify({
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: ENV_PIN,
    orchestratorCertificateSha256: ENV_PIN,
  })), /distinct certificate SHA-256/);

  assert.throws(() => parseAgentHostMtlsOverlay(JSON.stringify({
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: 'not-hex',
    orchestratorCertificateSha256: ORCH_PIN,
  })), /64-character lowercase SHA-256/);
});

test('applyAgentHostMtlsOverlay configures Environment, Orchestrator, Gateway, and AgentHost on rendered Kustomize and coexists with #3194 overlays', () => {
  const resources = renderOfflineKustomize();
  const mtls = parseAgentHostMtlsOverlay(JSON.stringify({
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: ENV_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
    gatewayCertificateSha256: GW_PIN,
  }));
  const hostReq = parseProviderHostRequestOverlay(JSON.stringify({
    kind: 'agentweaver.provider-host-request-overlay',
    schemaVersion: 1,
    projectsCertificateSha256: '4'.repeat(64),
    environmentCertificateSha256: '5'.repeat(64),
  }));
  const removal = parseProviderRemovalOverlay(JSON.stringify({
    kind: 'agentweaver.provider-removal-overlay',
    schemaVersion: 1,
    projectsCertificateSha256: '6'.repeat(64),
    brokerCertificateSha256: '7'.repeat(64),
  }));

  applyProviderHostRequestOverlay(resources, hostReq);
  applyProviderRemovalOverlay(resources, removal);
  applyAgentHostMtlsOverlay(resources, mtls);

  const agentHostMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'agenthost-runtime-v1');
  const envMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'environment-runtime-config');
  const orchMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');
  const gwMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'gateway-runtime-config');
  const agentHostSettings = JSON.parse(agentHostMap.data['appsettings.json']);

  assert.equal(
    agentHostSettings.AgentHost.Authentication.Audience,
    envMap.data.Environment__Authentication__Audience);
  assert.deepEqual(
    agentHostSettings.AgentHost.Authentication.ClientCertificateSha256Pins,
    [ENV_PIN, ORCH_PIN, GW_PIN]);
  assert.equal(
    envMap.data.Environment__RuntimeBootstrap__AgentHostClientTls__CertificateSha256,
    ENV_PIN);
  assert.equal(
    orchMap.data.Orchestrator__RuntimeBootstrap__AgentHostClientTls__CertificateSha256,
    ORCH_PIN);
  assert.equal(
    gwMap.data.Gateway__Owners__AgentHostClientTls__CertificateSha256,
    GW_PIN);

  for (const [depName, secretName] of [
    ['environment', 'environment-agenthost-client-tls'],
    ['orchestrator', 'orchestrator-agenthost-client-tls'],
    ['gateway', 'gateway-agenthost-client-tls'],
  ]) {
    const dep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === depName);
    assert.ok(dep.spec.template.spec.volumes.some(v => v.secret?.secretName === secretName));
  }
});

test('requireLiveAgentHostMtlsPreserved aborts before writes when live pins exist and --agenthost-mtls is omitted', () => {
  const resources = renderOfflineKustomize();
  applyAgentHostMtlsOverlay(resources, {
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: ENV_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  });
  const liveAgentHostMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'agenthost-runtime-v1');
  assert.throws(
    () => requireLiveAgentHostMtlsPreserved([liveAgentHostMap], undefined),
    /Pass --agenthost-mtls/);
});

test('deploy CLI parsers accept --agenthost-mtls and reject invalid usage', () => {
  const parsed = parseDeployKustomizeArgs([
    '--image-tag', 'sha-0123456789abcdef0123456789abcdef01234567',
    '--agenthost-mtls', 'mtls.json',
    '--execute',
  ]);
  assert.equal(parsed.agentHostMtls, 'mtls.json');

  assert.throws(() => parseDeployKustomizeArgs([
    '--image-tag', 'sha-0123456789abcdef0123456789abcdef01234567',
    '--agenthost-mtls', '--execute',
  ]), /requires a file path/);

  const commitParsed = parseDeployFromCommitArgs([
    '0123456789abcdef0123456789abcdef01234567',
    '--agenthost-mtls', 'mtls.json',
    '--execute',
  ]);
  assert.equal(commitParsed.agentHostMtls, path.resolve('mtls.json'));
});

test('deployKustomize execute aborts before any Kubernetes write when --agenthost-mtls Secrets are missing', async () => {
  const scratch = mkdtempSync(path.join(tmpdir(), 'aw-3190-deploy-'));
  const isolatedRoot = path.join(scratch, 'candidate');
  cpSync(path.join(root, 'deploy', 'k8s'), path.join(isolatedRoot, 'deploy', 'k8s'), { recursive: true });
  const mtlsPath = path.join(scratch, 'agenthost-mtls.json');
  writeFileSync(mtlsPath, JSON.stringify({
    kind: 'agentweaver.agenthost-mtls-overlay',
    schemaVersion: 1,
    environmentCertificateSha256: ENV_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  }));
  const configText = JSON.stringify({
    architecture: 'amd64',
    os: 'linux',
    config: {
      User: '1654:1654',
      Entrypoint: ['dotnet', 'Agentweaver.AgentHost.dll'],
      Labels: {
        'org.opencontainers.image.revision': 'a'.repeat(40),
        'io.agentweaver.source-tree': 'b'.repeat(40),
        'org.opencontainers.image.version': '1.1.1',
      },
    },
  });
  const configDigest = `sha256:${createHash('sha256').update(configText).digest('hex')}`;
  const manifestText = JSON.stringify({
    schemaVersion: 2,
    mediaType: 'application/vnd.oci.image.manifest.v1+json',
    config: { mediaType: 'application/vnd.oci.image.config.v1+json', size: Buffer.byteLength(configText), digest: configDigest },
    layers: [{ mediaType: 'application/vnd.oci.image.layer.v1.tar+gzip', size: 123456, digest: 'sha256:' + 'c'.repeat(64) }],
  });
  const manifestDigest = `sha256:${createHash('sha256').update(manifestText).digest('hex')}`;
  const writes = [];
  try {
    await assert.rejects(
      () => deployKustomize({
        imageTag: 'sha-' + 'a'.repeat(40),
        agentHostMtls: mtlsPath,
        execute: true,
        agentHostEgressAudit: 'off',
      }, {
        root: isolatedRoot,
        heldMaintenanceRunId: 'test-run-3190',
        exec: (cmd, args) => {
          if (cmd === 'kubectl' && args[0] !== 'auth' &&
              args.some(a => ['apply', 'create', 'delete', 'patch', 'replace'].includes(a))) {
            writes.push([cmd, ...args]);
          }
          if (cmd === 'kubectl' && args[0] === 'config') {
            return { status: 0, stdout: 'test-context\n', stderr: '' };
          }
          if (cmd === 'kubectl' && args[0] === 'kustomize') {
            return {
              status: 0,
              stdout: execFileSync('kubectl', ['kustomize', path.join(isolatedRoot, 'deploy', 'k8s')], { cwd: isolatedRoot, encoding: 'utf8' }),
              stderr: '',
            };
          }
          if (cmd === 'kubectl' && args[0] === 'auth' && args[1] === 'can-i') {
            return { status: 0, stdout: 'yes\n', stderr: '' };
          }
          if (cmd === 'kubectl' && args[0] === 'get') {
            if (args.includes('runtimeclass') || args.includes('runtimeclass/kata-vm-isolation')) {
              return { status: 0, stdout: JSON.stringify({ handler: 'kata' }), stderr: '' };
            }
            if (args.includes('storageclass') || args.includes('storageclass/agentweaver-workspace-azurefile')) {
              return {
                status: 0,
                stdout: JSON.stringify({
                  provisioner: 'file.csi.azure.com',
                  reclaimPolicy: 'Delete',
                  volumeBindingMode: 'Immediate',
                  allowVolumeExpansion: true,
                  mountOptions: [
                    'dir_mode=0755', 'file_mode=0644', 'uid=1000', 'gid=1000',
                    'mfsymlinks', 'cache=strict', 'actimeo=30',
                  ],
                  parameters: { skuName: 'Premium_LRS' },
                }),
                stderr: '',
              };
            }
            if (args.includes('configmap/service-backend-ca')) {
              return { status: 0, stdout: 'service-backend-ca\n', stderr: '' };
            }
            if (args.includes('nodes')) {
              return {
                status: 0,
                stdout: JSON.stringify({
                  items: [{ metadata: { name: 'n1', labels: { 'topology.kubernetes.io/region': 'westus2' } } }],
                }),
                stderr: '',
              };
            }
            if (args.some(a => a.startsWith('daemonset'))) {
              return {
                status: 0,
                stdout: args.some(a => a.includes('jsonpath'))
                  ? '1 1 1 1\n'
                  : JSON.stringify({
                    metadata: { generation: 1 },
                    status: {
                      observedGeneration: 1,
                      desiredNumberScheduled: 1,
                      numberReady: 1,
                      numberAvailable: 1,
                      updatedNumberScheduled: 1,
                      currentNumberScheduled: 1,
                    },
                  }),
                stderr: '',
              };
            }
            if (args.includes('lease')) {
              return {
                status: 0,
                stdout: JSON.stringify({
                  metadata: { name: 'p1-db-maintenance-lock', uid: 'uid-1', resourceVersion: '1' },
                  spec: { holderIdentity: 'test-run-3190', leaseDurationSeconds: 1800 },
                }),
                stderr: '',
              };
            }
            if (args.includes('configmap') && args.includes('identity-broker-runtime-config-v4')) {
              const renderedBroker = renderOfflineKustomize().find(
                r => r.kind === 'ConfigMap' && r.metadata?.name === 'identity-broker-runtime-config-v4');
              return { status: 0, stdout: JSON.stringify(renderedBroker), stderr: '' };
            }
            if (args.includes('secret')) {
              return {
                status: 0,
                stdout: [
                  'agenthost-tls kubernetes.io/tls',
                  'environment-tls kubernetes.io/tls',
                  'events-and-sessions-tls kubernetes.io/tls',
                  'gateway-tls kubernetes.io/tls',
                  'identity-broker-internal-tls kubernetes.io/tls',
                  'identity-broker-signing Opaque',
                  'identity-broker-tls kubernetes.io/tls',
                  'knowledge-tls kubernetes.io/tls',
                  'mcp-tls kubernetes.io/tls',
                  'orchestrator-tls kubernetes.io/tls',
                  'projects-config-tls kubernetes.io/tls',
                  'identity-broker-client-secrets Opaque',
                ].join('\n'),
                stderr: '',
              };
            }
            return { status: 0, stdout: '', stderr: '' };
          }
          if (cmd === 'docker') {
            return { status: 0, stdout: `${manifestDigest}\n`, stderr: '' };
          }
          return { status: 0, stdout: '{}', stderr: '' };
        },
        verifyImageCapability: async () => {},
        fetchImpl: async url => {
          const target = String(url);
          if (target.includes('token')) {
            return new Response(JSON.stringify({ token: 'test-token' }), {
              status: 200,
              headers: { 'content-type': 'application/json' },
            });
          }
          if (target.includes('/blobs/')) {
            return new Response(configText, {
              status: 200,
              headers: { 'content-type': 'application/vnd.oci.image.config.v1+json' },
            });
          }
          return new Response(manifestText, {
            status: 200,
            headers: {
              'content-type': 'application/vnd.oci.image.manifest.v1+json',
              'docker-content-digest': manifestDigest,
            },
          });
        },
      }),
      /environment-agenthost-client-tls/);
    assert.deepEqual(writes, []);
  } finally {
    rmSync(scratch, { recursive: true, force: true });
  }
});

test('applyAgentHostMtlsOverlay rejects Gateway__Owners__AgentHost without gatewayCertificateSha256 and Cilium keeps narrow callers', () => {
  const resources = renderOfflineKustomize();
  const gwMap = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'gateway-runtime-config');
  gwMap.data.Gateway__Owners__AgentHost = 'https://agenthost-runtime.agentweaver.svc.cluster.local:8443/';
  assert.throws(
    () => applyAgentHostMtlsOverlay(resources, {
      kind: 'agentweaver.agenthost-mtls-overlay',
      schemaVersion: 1,
      environmentCertificateSha256: ENV_PIN,
      orchestratorCertificateSha256: ORCH_PIN,
    }),
    /must supply gatewayCertificateSha256/);

  const ingress = resources.find(
    r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'agenthost-environment-ingress');
  assert.ok(ingress);
  const workloads = ingress.spec.ingress
    .flatMap(rule => rule.fromEndpoints ?? [])
    .map(ep => ep.matchLabels['agentweaver.io/workload'])
    .sort();
  assert.deepEqual(workloads, ['environment', 'gateway', 'orchestrator']);

  const orchOwner = resources.find(
    r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'orchestrator-owner-network');
  assert.ok(orchOwner);
  const orchEgressWorkloads = orchOwner.spec.egress
    .flatMap(rule => rule.toEndpoints ?? [])
    .map(ep => ep.matchLabels['agentweaver.io/workload']);
  assert.ok(orchEgressWorkloads.includes('agenthost'));

  const brokerIssuerEgress = resources.find(
    r => r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'broker-issuer-egress');
  assert.ok(brokerIssuerEgress);
  const dnsNames = brokerIssuerEgress.spec.egress[0].toPorts[0].rules.dns.map(d => d.matchName);
  assert.ok(dnsNames.includes('agenthost-runtime.agentweaver.svc.cluster.local'));
});

test('verifyImageCapability enforces exact AgentHost and caller mTLS compatibility', async () => {
  const newSha = 'a'.repeat(40);
  const oldSha = 'b'.repeat(40);
  const makeExec = () => (cmd, args) => {
    if (cmd === 'git' && args[0] === 'fetch') return { status: 0, stdout: '', stderr: '' };
    if (cmd === 'git' && args[0] === 'merge-base') return { status: 0, stdout: '', stderr: '' };
    if (cmd === 'git' && args[0] === 'show') {
      const target = args[1];
      if (target === `${newSha}:services/agenthost/Agentweaver.AgentHost/Program.cs`) {
        return { status: 0, stdout: 'ClientCertificateSha256Pins', stderr: '' };
      }
      if (target === `${oldSha}:services/agenthost/Agentweaver.AgentHost/Program.cs`) {
        return { status: 0, stdout: 'builder.Configuration.GetSection("AgentHost")', stderr: '' };
      }
      if (target.startsWith(`${newSha}:`) && target.endsWith('Program.cs')) {
        return { status: 0, stdout: 'AgentHostClientTls', stderr: '' };
      }
      if (target.startsWith(`${oldSha}:`) && target.endsWith('Program.cs')) {
        return { status: 0, stdout: 'CreateTrustedOwnerHandler', stderr: '' };
      }
    }
    return { status: 1, stdout: '', stderr: 'missing' };
  };

  await assert.rejects(
    () => verifyImageCapability({
      image: 'ghcr.io/sabbour/agentweaver-agenthost@sha256:' + '1'.repeat(64),
      capability: 'agenthost-mtls',
      root,
      exec: makeExec(),
      readImage: async () => ({ sourceSha: oldSha }),
    }),
    /does not support pinned service mTLS/);

  await assert.rejects(
    () => verifyImageCapability({
      image: 'ghcr.io/sabbour/agentweaver-agenthost@sha256:' + '2'.repeat(64),
      capability: 'agenthost-legacy-audience-compatible',
      root,
      exec: makeExec(),
      readImage: async () => ({ sourceSha: newSha }),
    }),
    /requires --agenthost-mtls/);

  for (const capability of [
    'environment-agenthost-mtls',
    'orchestrator-agenthost-mtls',
    'gateway-agenthost-mtls',
  ]) {
    await assert.rejects(
      () => verifyImageCapability({
        image: 'ghcr.io/sabbour/service@sha256:' + '3'.repeat(64),
        capability,
        root,
        exec: makeExec(),
        readImage: async () => ({ sourceSha: oldSha }),
      }),
      /does not support AgentHost client mTLS/);

    await assert.doesNotReject(() => verifyImageCapability({
      image: 'ghcr.io/sabbour/service@sha256:' + '4'.repeat(64),
      capability,
      root,
      exec: makeExec(),
      readImage: async () => ({ sourceSha: newSha }),
    }));
  }
});

test('deployKustomize aborts before writes when new AgentHost image omits --agenthost-mtls and preserves ConfigureEndpoint for old image without overlay', async () => {
  const manifestText = JSON.stringify({
    schemaVersion: 2,
    mediaType: 'application/vnd.oci.image.manifest.v1+json',
    config: {
      mediaType: 'application/vnd.oci.image.config.v1+json',
      size: 0,
      digest: '',
    },
    layers: [{ mediaType: 'application/vnd.oci.image.layer.v1.tar+gzip', size: 123456, digest: 'sha256:' + 'c'.repeat(64) }],
  });
  const configText = JSON.stringify({
    architecture: 'amd64',
    os: 'linux',
    config: {
      User: '1654:1654',
      Entrypoint: ['dotnet', 'Agentweaver.AgentHost.dll'],
      Labels: {
        'org.opencontainers.image.revision': 'a'.repeat(40),
        'io.agentweaver.source-tree': 'b'.repeat(40),
        'org.opencontainers.image.version': '1.1.1',
      },
    },
  });
  const configDigest = `sha256:${createHash('sha256').update(configText).digest('hex')}`;
  const fullManifest = manifestText.replace('"size":0,"digest":""', `"size":${Buffer.byteLength(configText)},"digest":"${configDigest}"`);
  const manifestDigest = `sha256:${createHash('sha256').update(fullManifest).digest('hex')}`;

  const scratch = mkdtempSync(path.join(tmpdir(), 'aw-3190-deploy-legacy-'));
  const isolatedRoot = path.join(scratch, 'candidate');
  cpSync(path.join(root, 'deploy', 'k8s'), path.join(isolatedRoot, 'deploy', 'k8s'), { recursive: true });
  const writes = [];
  try {
    await assert.rejects(
      () => deployKustomize({
        imageTag: 'sha-' + 'a'.repeat(40),
        execute: true,
        agentHostEgressAudit: 'off',
      }, {
        root: isolatedRoot,
        heldMaintenanceRunId: 'test-run-3190',
        exec: (cmd, args) => {
          if (cmd === 'kubectl' && args[0] !== 'auth' &&
              args.some(a => ['apply', 'create', 'delete', 'patch', 'replace'].includes(a))) {
            writes.push([cmd, ...args]);
          }
          if (cmd === 'kubectl' && args[0] === 'config') return { status: 0, stdout: 'test-context\n', stderr: '' };
          if (cmd === 'kubectl' && args[0] === 'auth' && args[1] === 'can-i') return { status: 0, stdout: 'yes\n', stderr: '' };
          if (cmd === 'kubectl' && args[0] === 'kustomize') {
            return {
              status: 0,
              stdout: execFileSync('kubectl', ['kustomize', path.join(isolatedRoot, 'deploy', 'k8s')], { cwd: isolatedRoot, encoding: 'utf8' }),
              stderr: '',
            };
          }
        if (cmd === 'kubectl' && args[0] === 'get') {
          if (args.includes('runtimeclass') || args.includes('runtimeclass/kata-vm-isolation')) {
            return { status: 0, stdout: JSON.stringify({ handler: 'kata' }), stderr: '' };
          }
          if (args.includes('storageclass') || args.includes('storageclass/agentweaver-workspace-azurefile')) {
            return {
              status: 0,
              stdout: JSON.stringify({
                provisioner: 'file.csi.azure.com',
                reclaimPolicy: 'Delete',
                volumeBindingMode: 'Immediate',
                allowVolumeExpansion: true,
                mountOptions: [
                  'dir_mode=0755', 'file_mode=0644', 'uid=1000', 'gid=1000',
                  'mfsymlinks', 'cache=strict', 'actimeo=30',
                ],
                parameters: { skuName: 'Premium_LRS' },
              }),
              stderr: '',
            };
          }
          if (args.includes('nodes')) {
            return {
              status: 0,
              stdout: JSON.stringify({ items: [{ metadata: { name: 'n1', labels: { 'topology.kubernetes.io/region': 'westus2' } } }] }),
              stderr: '',
            };
          }
          if (args.some(a => a.startsWith('daemonset'))) {
            return {
              status: 0,
              stdout: args.some(a => a.includes('jsonpath'))
                ? '1 1 1 1\n'
                : JSON.stringify({
                  metadata: { generation: 1 },
                  status: {
                    observedGeneration: 1,
                    desiredNumberScheduled: 1,
                    numberReady: 1,
                    numberAvailable: 1,
                    updatedNumberScheduled: 1,
                    currentNumberScheduled: 1,
                  },
                }),
              stderr: '',
            };
          }
          if (args.includes('lease')) {
            return {
              status: 0,
              stdout: JSON.stringify({
                metadata: { name: 'p1-db-maintenance-lock', uid: 'uid-1', resourceVersion: '1' },
                spec: { holderIdentity: 'test-run-3190', leaseDurationSeconds: 1800 },
              }),
              stderr: '',
            };
          }
          if (args.includes('configmap') && args.includes('identity-broker-runtime-config-v4')) {
            const renderedBroker = renderOfflineKustomize().find(
              r => r.kind === 'ConfigMap' && r.metadata?.name === 'identity-broker-runtime-config-v4');
            return { status: 0, stdout: JSON.stringify(renderedBroker), stderr: '' };
          }
          if (args.includes('secret')) {
            return {
              status: 0,
              stdout: [
                'agenthost-tls kubernetes.io/tls',
                'environment-tls kubernetes.io/tls',
                'events-and-sessions-tls kubernetes.io/tls',
                'gateway-tls kubernetes.io/tls',
                'identity-broker-internal-tls kubernetes.io/tls',
                'identity-broker-signing Opaque',
                'identity-broker-tls kubernetes.io/tls',
                'knowledge-tls kubernetes.io/tls',
                'mcp-tls kubernetes.io/tls',
                'orchestrator-tls kubernetes.io/tls',
                'projects-config-tls kubernetes.io/tls',
                'identity-broker-client-secrets Opaque',
              ].join('\n'),
              stderr: '',
            };
          }
          return { status: 0, stdout: '', stderr: '' };
        }
        if (cmd === 'docker') return { status: 0, stdout: `${manifestDigest}\n`, stderr: '' };
        return { status: 0, stdout: '{}', stderr: '' };
      },
      verifyImageCapability: async ({ capability }) => {
        if (capability === 'agenthost-legacy-audience-compatible') {
          throw new Error('Kustomize deployment: AgentHost image requires --agenthost-mtls <file>.');
        }
      },
      fetchImpl: async url => {
        const target = String(url);
        if (target.includes('token')) {
          return new Response(JSON.stringify({ token: 'test-token' }), {
            status: 200,
            headers: { 'content-type': 'application/json' },
          });
        }
        if (target.includes('/blobs/')) {
          return new Response(configText, {
            status: 200,
            headers: { 'content-type': 'application/vnd.oci.image.config.v1+json' },
          });
        }
        return new Response(fullManifest, {
          status: 200,
          headers: {
            'content-type': 'application/vnd.oci.image.manifest.v1+json',
            'docker-content-digest': manifestDigest,
          },
        });
      },
    }),
      /requires --agenthost-mtls/);
    assert.deepEqual(writes, []);
  } finally {
    rmSync(scratch, { recursive: true, force: true });
  }
});
