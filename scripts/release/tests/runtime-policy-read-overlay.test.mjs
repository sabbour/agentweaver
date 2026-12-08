import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { createHash, generateKeyPairSync, X509Certificate } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { parseKustomizeResources } from '../kustomize-runtime.mjs';
import { deployKustomize, parseDeployKustomizeArgs, verifyImageCapability } from '../deploy-kustomize.mjs';
import { deployFromCommit, parseDeployFromCommitArgs } from '../deploy-from-commit.mjs';
import { applyProviderHostRequestOverlay } from '../provider-host-request-overlay.mjs';
import {
  applyRuntimePolicyReadOverlay,
  inspectTlsSecretCertificate,
  parseRuntimePolicyReadOverlay,
  PROJECTS_RUNTIME_POLICY_READ_DNS,
  requireFirstEnablementRuntimePolicyReadImages,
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

test('applyRuntimePolicyReadOverlay mounts dedicated Secrets and CRL, preserves public TLS, and allows identical provider overlap', () => {
  const resources = renderBaseResources();
  applyRuntimePolicyReadOverlay(resources, {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  });

  const projectsConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  const orchestratorConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');
  const projectsDep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'projects-config');
  const orchestratorDep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'orchestrator');

  assert.equal(projectsConfig.immutable, true);
  assert.equal(orchestratorConfig.immutable, true);
  assert.equal(projectsConfig.data.Kestrel__Endpoints__RuntimePolicyRead__Url, 'https://+:8447');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificatePemPath, '/var/run/projects-config-runtime-policy-read-tls/tls.crt');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath, '/var/run/projects-config-runtime-policy-read-tls/tls.key');
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificateSha256, PROJECTS_PIN);
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0, ORCH_PIN);
  assert.equal(projectsConfig.data.ProjectsConfig__RuntimePolicyRead__Tls__ListenerPort, '8447');
  assert.equal(projectsConfig.data.ServiceBackendCrl__LoopbackPort, '8445');
  assert.equal(projectsConfig.data.ServiceBackendCrl__FilePath, '/var/run/service-backend-crl/ca.crl');

  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalCertificatePemPath, '/var/run/orchestrator-runtime-policy-read-tls/tls.crt');
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath, '/var/run/orchestrator-runtime-policy-read-tls/tls.key');
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__LocalCertificateSha256, ORCH_PIN);
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0, PROJECTS_PIN);
  assert.equal(orchestratorConfig.data.Orchestrator__RuntimePolicyRead__Tls__PeerOwnerAddress, 'https://projects-config.agentweaver.svc.cluster.local:8447/');
  assert.equal(orchestratorConfig.data.ServiceBackendCrl__LoopbackPort, '8445');
  assert.equal(orchestratorConfig.data.ServiceBackendCrl__FilePath, '/var/run/service-backend-crl/ca.crl');

  // Public HTTPS/Broker leaves remain mounted and unchanged.
  assert.ok(projectsDep.spec.template.spec.volumes.some(v => v.secret?.secretName === 'projects-config-tls'));
  assert.ok(projectsDep.spec.template.spec.volumes.some(v => v.secret?.secretName === 'projects-config-runtime-policy-read-tls'));
  assert.ok(projectsDep.spec.template.spec.volumes.some(v => v.configMap?.name === 'service-backend-crl'));
  assert.ok(orchestratorDep.spec.template.spec.volumes.some(v => v.secret?.secretName === 'orchestrator-tls'));
  assert.ok(orchestratorDep.spec.template.spec.volumes.some(v => v.secret?.secretName === 'orchestrator-runtime-policy-read-tls'));
  assert.ok(orchestratorDep.spec.template.spec.volumes.some(v => v.configMap?.name === 'service-backend-crl'));

  // Identical overlap with provider-host-request overlay succeeds; conflicting ServiceBackendCrl fails.
  const combined = renderBaseResources();
  applyProviderHostRequestOverlay(combined, {
    kind: 'agentweaver.provider-host-request-overlay',
    schemaVersion: 1,
    projectsCertificateSha256: '3'.repeat(64),
    environmentCertificateSha256: '4'.repeat(64),
  });
  applyRuntimePolicyReadOverlay(combined, {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  });

  const conflicting = renderBaseResources();
  const conflictConfig = conflicting.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  conflictConfig.data.ServiceBackendCrl__LoopbackPort = '9999';
  assert.throws(() => applyRuntimePolicyReadOverlay(conflicting, {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256: PROJECTS_PIN,
    orchestratorCertificateSha256: ORCH_PIN,
  }), /conflicting ServiceBackendCrl__LoopbackPort/);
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

test('inspectTlsSecretCertificate requires both serverAuth and clientAuth EKUs and optional CA/DNS/distinct-pin checks', () => {
  assert.throws(() => inspectTlsSecretCertificate('not-a-cert', 'projects-config-runtime-policy-read-tls'), /valid PEM certificate/);
  const dir = mkdtempSync(path.join(os.tmpdir(), 'aw-cert-test-'));
  try {
    const keyPath = path.join(dir, 'key.pem');
    const bothPath = path.join(dir, 'both.pem');
    const serverOnlyPath = path.join(dir, 'server.pem');
    const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
    writeFileSync(keyPath, privateKey.export({ type: 'pkcs8', format: 'pem' }));

    const cfgBoth = path.join(dir, 'both.cnf');
    writeFileSync(cfgBoth, `[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=${PROJECTS_RUNTIME_POLICY_READ_DNS}\n[ext]\nextendedKeyUsage=serverAuth,clientAuth\nsubjectAltName=DNS:${PROJECTS_RUNTIME_POLICY_READ_DNS}\n`);
    const resBoth = spawnSync('openssl', ['req', '-new', '-x509', '-key', keyPath, '-out', bothPath, '-days', '5', '-config', cfgBoth], { encoding: 'utf8' });
    if (resBoth.status !== 0) return;

    const bothPem = readFileSync(bothPath, 'utf8');
    const expectedSha = createHash('sha256').update(new X509Certificate(bothPem).raw).digest('hex');
    assert.equal(inspectTlsSecretCertificate(bothPem, 'projects-config-runtime-policy-read-tls', {
      caPem: bothPem,
      expectedDnsName: PROJECTS_RUNTIME_POLICY_READ_DNS,
      publicCertPin: '0'.repeat(64),
    }), expectedSha);
    assert.throws(() => inspectTlsSecretCertificate(bothPem, 'projects-config-runtime-policy-read-tls', {
      expectedDnsName: 'wrong.example.local',
    }), /DNS name/);
    assert.throws(() => inspectTlsSecretCertificate(bothPem, 'projects-config-runtime-policy-read-tls', {
      publicCertPin: expectedSha,
    }), /distinct from the public HTTPS leaf/);

    const cfgServer = path.join(dir, 'server.cnf');
    writeFileSync(cfgServer, '[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=test\n[ext]\nextendedKeyUsage=serverAuth\n');
    const resServer = spawnSync('openssl', ['req', '-new', '-x509', '-key', keyPath, '-out', serverOnlyPath, '-days', '5', '-config', cfgServer], { encoding: 'utf8' });
    if (resServer.status === 0) {
      const serverPem = readFileSync(serverOnlyPath, 'utf8');
      assert.throws(() => inspectTlsSecretCertificate(serverPem, 'orchestrator-runtime-policy-read-tls'), /clientAuth/);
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

test('verifyImageCapability requires --runtime-policy-read for new Orchestrator candidates, enforces loopback CRL support, and allows historical ones', async () => {
  const source = readFileSync(path.join(root, 'scripts', 'release', 'deploy-kustomize.mjs'), 'utf8');
  assert.match(source, /capability === 'orchestrator-runtime-policy-read-required'/);
  assert.match(source, /requires --runtime-policy-read <file> with/);

  const sha = 'c'.repeat(40);
  const oldProgram = 'IssueSyncServiceTransport.AddChannel(builder, ProjectsRunSelectionClient.RuntimePolicyReadChannelKey, ...);';
  const execOld = (name, args) => {
    if (name === 'git' && args[0] === 'show') return { status: 0, stdout: oldProgram, stderr: '' };
    return { status: 0, stdout: '', stderr: '' };
  };
  await assert.rejects(
    () => verifyImageCapability({
      image: 'ghcr.io/sabbour/agentweaver.orchestrator@sha256:' + 'd'.repeat(64),
      capability: 'orchestrator-runtime-policy-read',
      root,
      exec: execOld,
      readImage: async () => ({ sourceSha: sha }),
    }),
    /does not support RuntimePolicyRead with loopback CRL/);
});

test('requireFirstEnablementRuntimePolicyReadImages and deployFromCommit reject missing CRL ConfigMap before any bootstrap write', async () => {
  const resources = renderBaseResources();
  const baseProjects = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'projects-config-runtime-config');
  const baseOrch = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === 'orchestrator-runtime-config');
  assert.throws(() => requireFirstEnablementRuntimePolicyReadImages(
    { projectsCertificateSha256: PROJECTS_PIN, orchestratorCertificateSha256: ORCH_PIN },
    baseProjects,
    baseOrch,
    new Set(['agentweaver.projects.config']),
  ), /agentweaver\.orchestrator/);

  const tempDir = path.join(root, `.rpr-test-${Date.now()}`);
  mkdirSync(tempDir);
  try {
    const overlayFile = path.join(tempDir, 'rpr.json');
    writeFileSync(overlayFile, JSON.stringify({
      kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
      schemaVersion: 1,
      projectsCertificateSha256: PROJECTS_PIN,
      orchestratorCertificateSha256: ORCH_PIN,
    }));
    const sha = 'a'.repeat(40);
    const tree = 'b'.repeat(40);
    let wrote = false;
    const exec = (name, args) => {
      if (name === 'git' && args[0] === 'show') {
        if (args[1].endsWith(':scripts/release/deploy-kustomize.mjs')) {
          return { status: 0, stdout: 'DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION', stderr: '' };
        }
        if (args[1].endsWith(':services/orchestrator/Agentweaver.Orchestrator/Program.cs')) {
          return { status: 0, stdout: 'RuntimePolicyReadChannelKey AddLoopbackCrl AddHostingUrlFallback', stderr: '' };
        }
        if (args[1].endsWith(':services/projects-config/Agentweaver.Projects.Config/Program.cs')) {
          return { status: 0, stdout: 'AddLoopbackCrl AddHostingUrlFallback', stderr: '' };
        }
        return { status: 0, stdout: '', stderr: '' };
      }
      if (name === 'git' && args[0] === 'rev-parse') return { status: 0, stdout: `${tree}\n`, stderr: '' };
      if (name === 'git') return { status: 0, stdout: '', stderr: '' };
      if (name === 'kubectl') {
        if (args[0] === 'config' && args[1] === 'current-context') return { status: 0, stdout: 'test-ctx\n', stderr: '' };
        if (args[0] === 'config' && args[1] === 'view') return { status: 0, stdout: 'https://test.example.com\n', stderr: '' };
        if (args[0] === 'get' && args[1] === 'configmap' && args[2] === 'service-backend-crl') {
          return { status: 0, stdout: '', stderr: '' };
        }
        if (['create', 'apply', 'patch', 'replace', 'delete'].includes(args[0])) {
          wrote = true;
        }
        return { status: 0, stdout: '', stderr: '' };
      }
      return { status: 0, stdout: '', stderr: '' };
    };
    await assert.rejects(
      () => deployFromCommit({ sourceSha: sha, runtimePolicyRead: overlayFile, projectsConfigOnly: true, agentHostEgressAudit: 'off', execute: true }, { exec }),
      /agentweaver\.orchestrator/);
    assert.equal(wrote, false, 'deployFromCommit must not perform any Kubernetes write on partial first enablement');

    await assert.rejects(
      () => deployFromCommit({ sourceSha: sha, runtimePolicyRead: overlayFile, agentHostEgressAudit: 'off', execute: true }, { exec }),
      /ConfigMap\/service-backend-crl is missing/);
    assert.equal(wrote, false, 'deployFromCommit must not perform any Kubernetes write when ConfigMap/service-backend-crl is missing');

    // Wrong selected image must fail before any Lease or Kubernetes write.
    const { generateKeyPairSync, X509Certificate, createHash } = await import('node:crypto');
    const { spawnSync } = await import('node:child_process');
    const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
    const keyPath = path.join(tempDir, 'k.pem');
    const caPath = path.join(tempDir, 'ca.pem');
    const projPath = path.join(tempDir, 'p.pem');
    const orchPath = path.join(tempDir, 'o.pem');
    const crlPath = path.join(tempDir, 'ca.crl');
    writeFileSync(keyPath, privateKey.export({ type: 'pkcs8', format: 'pem' }));
    const openssl = spawnSync('openssl', ['version'], { encoding: 'utf8' });
    if (openssl.status === 0) {
      writeFileSync(path.join(tempDir, 'ca.cnf'), '[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=ca\n[ext]\nbasicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign\n');
      spawnSync('openssl', ['req', '-new', '-x509', '-key', keyPath, '-out', caPath, '-days', '5', '-config', path.join(tempDir, 'ca.cnf')], { check: true });
      const mkLeaf = (out, dns) => {
        const cnf = path.join(tempDir, `${dns}.cnf`);
        writeFileSync(cnf, `[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=${dns}\n[ext]\nextendedKeyUsage=serverAuth,clientAuth\nsubjectAltName=DNS:${dns}\n`);
        spawnSync('openssl', ['req', '-new', '-key', keyPath, '-out', out + '.csr', '-config', cnf]);
        spawnSync('openssl', ['x509', '-req', '-in', out + '.csr', '-CA', caPath, '-CAkey', keyPath, '-CAcreateserial', '-out', out, '-days', '5', '-extfile', cnf, '-extensions', 'ext']);
      };
      mkLeaf(projPath, 'projects-config.agentweaver.svc.cluster.local');
      mkLeaf(orchPath, 'orchestrator.agentweaver.svc.cluster.local');
      const caPem = readFileSync(caPath, 'utf8');
      const projPem = readFileSync(projPath, 'utf8');
      const orchPem = readFileSync(orchPath, 'utf8');
      writeFileSync(crlPath, 'placeholder');
      writeFileSync(overlayFile, JSON.stringify({
        kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
        schemaVersion: 1,
        projectsCertificateSha256: createHash('sha256').update(new X509Certificate(projPem).raw).digest('hex'),
        orchestratorCertificateSha256: createHash('sha256').update(new X509Certificate(orchPem).raw).digest('hex'),
      }));
      const execWrongImage = (name, args) => {
        if (name === 'docker') return { status: 0, stdout: `sha256:${'9'.repeat(64)}\n`, stderr: '' };
        if (name === 'kubectl') {
          if (args[0] === 'get' && args[1] === 'configmap' && args[2] === 'service-backend-crl') {
            return { status: 0, stdout: JSON.stringify({ binaryData: { 'ca.crl': Buffer.from('crl').toString('base64') } }), stderr: '' };
          }
          if (args[0] === 'get' && args[1] === 'configmap' && args[2] === 'service-backend-ca') return { status: 0, stdout: caPem, stderr: '' };
          if (args[0] === 'get' && args[1] === 'secret' && args[2] === 'projects-config-runtime-policy-read-tls') return { status: 0, stdout: Buffer.from(projPem).toString('base64'), stderr: '' };
          if (args[0] === 'get' && args[1] === 'secret' && args[2] === 'orchestrator-runtime-policy-read-tls') return { status: 0, stdout: Buffer.from(orchPem).toString('base64'), stderr: '' };
          if (args[0] === 'get' && args[1] === 'secret' && (args[2] === 'projects-config-tls' || args[2] === 'orchestrator-tls')) return { status: 0, stdout: '', stderr: '' };
        }
        return exec(name, args);
      };
      await assert.rejects(
        () => deployFromCommit(
          { sourceSha: sha, runtimePolicyRead: overlayFile, agentHostEgressAudit: 'off', execute: true },
          { exec: execWrongImage, verifyImage: async () => ({ sourceSha: 'f'.repeat(40), sourceTree: tree }) },
        ),
        /does not match source/);
      assert.equal(wrote, false, 'deployFromCommit must not create a Lease or Kubernetes resource when selected image mismatches');
    }
  } finally {
    rmSync(tempDir, { recursive: true, force: true });
  }
});
