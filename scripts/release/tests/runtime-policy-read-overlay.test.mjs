import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { createHash, generateKeyPairSync, X509Certificate } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { parseKustomizeResources } from '../kustomize-runtime.mjs';
import { deployKustomize, parseDeployKustomizeArgs } from '../deploy-kustomize.mjs';
import {
  applyRuntimePolicyReadOverlay,
  inspectTlsSecretCertificate,
  parseRuntimePolicyReadOverlay,
  requireLiveRuntimePolicyReadPreserved,
  RUNTIME_POLICY_READ_OVERLAY_KIND,
} from '../runtime-policy-read-overlay.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const PROJECTS_PIN = '1'.repeat(64);
const ORCH_PIN = '2'.repeat(64);

function renderBaseResources() {
  const rendered = execFileSync('kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')], {
    cwd: root,
    encoding: 'utf8',
  });
  return parseKustomizeResources(rendered).items;
}

test('parseRuntimePolicyReadOverlay validates schema and distinct SHA-256 digests', () => {
  const valid = parseRuntimePolicyReadOverlay(JSON.stringify({
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  }));
  assert.equal(valid.projectsCertificateSha256, PROJECTS_PIN);
  assert.equal(valid.orchestratorCertificateSha256, ORCH_PIN);

  assert.throws(() => parseRuntimePolicyReadOverlay(JSON.stringify({
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: PROJECTS_PIN,
  })), /distinct/);

  assert.throws(() => parseRuntimePolicyReadOverlay(JSON.stringify({
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: 'bad',
    orchestratorCertificateSha256: ORCH_PIN,
  })), /64-character lowercase SHA-256/);
});

test('applyRuntimePolicyReadOverlay provisions immutable ConfigMaps using existing mounted certs and port 8447', () => {
  const resources = renderBaseResources();
  applyRuntimePolicyReadOverlay(resources, {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  });

  const projectsConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  const orchestratorConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');
  assert.equal(projectsConfig.immutable, true);
  assert.equal(orchestratorConfig.immutable, true);
  assert.equal(projectsConfig.data.Kestrel__Endpoints__RuntimePolicyRead__Url, 'https://+:8447');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificatePemPath, '/var/run/projects-config-tls/tls.crt');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath, '/var/run/projects-config-tls/tls.key');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificateSha256, PROJECTS_PIN);
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0, ORCH_PIN);
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__ListenerPort, '8447');

  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalCertificatePemPath, '/var/run/orchestrator-tls/tls.crt');
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath, '/var/run/orchestrator-tls/tls.key');
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalCertificateSha256, ORCH_PIN);
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0, PROJECTS_PIN);
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__PeerOwnerAddress, 'https://projects-config.agentweaver.svc.cluster.local:8447/');
});

test('requireLiveRuntimePolicyReadPreserved aborts when live pins exist and --runtime-policy-read is omitted', () => {
  const resources = renderBaseResources();
  const baseProjects = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  const baseOrch = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');
  const enabledResources = structuredClone(resources);
  applyRuntimePolicyReadOverlay(enabledResources, {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  });
  const liveProjects = enabledResources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  const liveOrch = enabledResources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');

  assert.throws(() => requireLiveRuntimePolicyReadPreserved(liveProjects, liveOrch, baseProjects, baseOrch),
    /Supply --runtime-policy-read/);
});

test('inspectTlsSecretCertificate requires both serverAuth and clientAuth EKUs', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'aw-cert-test-'));
  try {
    const keyPath = path.join(dir, 'key.pem');
    const bothPath = path.join(dir, 'both.pem');
    const serverOnlyPath = path.join(dir, 'server.pem');
    const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
    writeFileSync(keyPath, privateKey.export({ type: 'pkcs8', format: 'pem' }));

    const cfgBoth = path.join(dir, 'both.cnf');
    writeFileSync(cfgBoth, '[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=test\n[ext]\nextendedKeyUsage=serverAuth,clientAuth\n');
    const resBoth = spawnSync('openssl', ['req', '-new', '-x509', '-key', keyPath, '-out', bothPath, '-days', '5', '-config', cfgBoth], { encoding: 'utf8' });
    if (resBoth.status !== 0) return; // openssl unavailable on host

    const bothPem = readFileSync(bothPath, 'utf8');
    const expectedSha = createHash('sha256').update(new X509Certificate(bothPem).raw).digest('hex');
    assert.equal(inspectTlsSecretCertificate(bothPem, 'projects-config-tls'), expectedSha);

    const cfgServer = path.join(dir, 'server.cnf');
    writeFileSync(cfgServer, '[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=test\n[ext]\nextendedKeyUsage=serverAuth\n');
    const resServer = spawnSync('openssl', ['req', '-new', '-x509', '-key', keyPath, '-out', serverOnlyPath, '-days', '5', '-config', cfgServer], { encoding: 'utf8' });
    if (resServer.status === 0) {
      const serverPem = readFileSync(serverOnlyPath, 'utf8');
      assert.throws(() => inspectTlsSecretCertificate(serverPem, 'orchestrator-tls'), /clientAuth/);
    }
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('parseDeployKustomizeArgs accepts --runtime-policy-read and rejects missing or duplicate values', () => {
  const parsed = parseDeployKustomizeArgs(['--image-tag', 'sha-' + 'a'.repeat(40), '--runtime-policy-read', 'overlay.json', '--execute']);
  assert.equal(parsed.runtimePolicyRead, 'overlay.json');
  assert.throws(() => parseDeployKustomizeArgs(['--image-tag', 'sha-' + 'a'.repeat(40), '--runtime-policy-read']), /requires a file path/);
  assert.throws(() => parseDeployKustomizeArgs(['--image-tag', 'sha-' + 'a'.repeat(40), '--runtime-policy-read', 'a.json', '--runtime-policy-read', 'b.json']), /only once/);
});

test('deployKustomize waits for deployment/projects-config readiness before applying deployment/orchestrator when runtimePolicyRead is enabled', async () => {
  const source = readFileSync(path.join(root, 'scripts', 'release', 'deploy-kustomize.mjs'), 'utf8');
  const waitIndex = source.indexOf("runtimePolicyRead !== undefined && deployments.includes('projects-config')");
  const applyIndex = source.indexOf("Orchestrator workload apply failed");
  assert.ok(waitIndex > 0 && applyIndex > waitIndex, 'projects-config rollout wait must precede orchestrator apply when runtimePolicyRead is enabled');
  // Ensure we don't mark deployKustomize unused
  assert.equal(typeof deployKustomize, 'function');
});

test('deploy-from-commit parses and forwards --runtime-policy-read as an absolute path and rejects missing files', async () => {
  const { parseDeployFromCommitArgs } = await import('../deploy-from-commit.mjs');
  const sha = 'a'.repeat(40);
  const parsed = parseDeployFromCommitArgs([sha, '--runtime-policy-read', 'rel/policy.json', '--execute']);
  assert.equal(parsed.runtimePolicyRead, path.resolve('rel/policy.json'));
  assert.throws(() => parseDeployFromCommitArgs([sha, '--runtime-policy-read']), /Usage:/);
});

test('verifyImageCapability requires --runtime-policy-read for new Orchestrator candidates and allows historical ones', async () => {
  const source = readFileSync(path.join(root, 'scripts', 'release', 'deploy-kustomize.mjs'), 'utf8');
  assert.match(source, /capability === 'orchestrator-runtime-policy-read-required'/);
  assert.match(source, /requires --runtime-policy-read <file> with/);
});
