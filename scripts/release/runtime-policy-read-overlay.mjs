import { createHash, X509Certificate } from 'node:crypto';

export const RUNTIME_POLICY_READ_OVERLAY_KIND = 'agentweaver.runtime-policy-read-overlay';

const NAMESPACE = 'agentweaver';
const PORT = 8447;
const CRL_PORT = 8445;
const CRL_CONFIG_MAP = 'service-backend-crl';
const CRL_MOUNT = '/var/run/service-backend-crl';
const PROJECTS_CONFIG_MAP = 'projects-config-runtime-config';
const ORCHESTRATOR_CONFIG_MAP = 'orchestrator-runtime-config';
const PROJECTS_SECRET = 'projects-config-runtime-policy-read-tls';
const ORCHESTRATOR_SECRET = 'orchestrator-runtime-policy-read-tls';
const PROJECTS_MOUNT = '/var/run/projects-config-runtime-policy-read-tls';
const ORCHESTRATOR_MOUNT = '/var/run/orchestrator-runtime-policy-read-tls';
const SECRET_VOLUME_NAME = 'runtime-policy-read';
export const PROJECTS_RUNTIME_POLICY_READ_DNS = `projects-config.${NAMESPACE}.svc.cluster.local`;
export const ORCHESTRATOR_RUNTIME_POLICY_READ_DNS = `orchestrator.${NAMESPACE}.svc.cluster.local`;
const SERVER_AUTH_OID = '1.3.6.1.5.5.7.3.1';
const CLIENT_AUTH_OID = '1.3.6.1.5.5.7.3.2';
const SHA256_HEX = /^[a-f0-9]{64}$/;
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function fail(message) {
  throw new Error(`Kustomize deployment: ${message}`);
}

const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value);

function requireFields(value, allowed, required, location) {
  if (!isObject(value)) fail(`${location} must be a JSON object.`);
  const unexpected = Object.keys(value).find(key => !allowed.includes(key));
  if (unexpected) {
    fail(`${location} has the unsupported field "${unexpected}". Do not put private keys or Secret data in the file.`);
  }
  const missing = required.find(key => value[key] === undefined);
  if (missing) fail(`${location} must set "${missing}".`);
}

function requirePin(value, name) {
  if (typeof value !== 'string' || !SHA256_HEX.test(value)) {
    fail(`The runtime policy read file ${name} must be a 64-character lowercase SHA-256 hex digest.`);
  }
  return value;
}

/** Reads and validates an off-repo runtime policy read TLS fingerprint file. */
export function parseRuntimePolicyReadOverlay(text) {
  let overlay;
  try {
    overlay = JSON.parse(text);
  } catch {
    fail('The runtime policy read file must be valid JSON.');
  }
  requireFields(
    overlay,
    ['kind', 'schemaVersion', 'projectsCertificateSha256', 'orchestratorCertificateSha256'],
    ['kind', 'schemaVersion', 'projectsCertificateSha256', 'orchestratorCertificateSha256'],
    'The runtime policy read file');
  if (overlay.kind !== RUNTIME_POLICY_READ_OVERLAY_KIND || overlay.schemaVersion !== 1) {
    fail(`The runtime policy read file must have kind ${RUNTIME_POLICY_READ_OVERLAY_KIND} and schemaVersion 1.`);
  }
  const projectsCertificateSha256 = requirePin(overlay.projectsCertificateSha256, 'projectsCertificateSha256');
  const orchestratorCertificateSha256 = requirePin(overlay.orchestratorCertificateSha256, 'orchestratorCertificateSha256');
  if (projectsCertificateSha256 === orchestratorCertificateSha256) {
    fail('The runtime policy read file must supply distinct certificate SHA-256 digests for Projects and Orchestrator.');
  }
  return {
    kind: RUNTIME_POLICY_READ_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256,
    orchestratorCertificateSha256,
  };
}

/** Validates a public PEM certificate for EKUs, validity, and optional CA/DNS/distinct-pin checks. */
export function inspectTlsSecretCertificate(pemText, secretName, optionsOrNow = Date.now()) {
  const { now = Date.now(), caPem, expectedDnsName, publicCertPin } =
    isObject(optionsOrNow) ? optionsOrNow : { now: optionsOrNow };
  if (typeof pemText !== 'string' || !pemText.includes('BEGIN CERTIFICATE')) {
    fail(`Secret/${secretName} must contain a valid PEM certificate in tls.crt.`);
  }
  let cert;
  try {
    cert = new X509Certificate(pemText);
  } catch {
    fail(`Secret/${secretName} tls.crt is not a valid X.509 certificate.`);
  }
  if (cert.validFromDate.getTime() > now || cert.validToDate.getTime() <= now) {
    fail(`Secret/${secretName} tls.crt is expired or not yet valid.`);
  }
  const eku = cert.keyUsage ?? [];
  if (!eku.includes(SERVER_AUTH_OID) || !eku.includes(CLIENT_AUTH_OID)) {
    fail(`Secret/${secretName} tls.crt must include both serverAuth (${SERVER_AUTH_OID}) and clientAuth (${CLIENT_AUTH_OID}) extended key usages.`);
  }
  if (caPem !== undefined) {
    let caCert;
    try {
      caCert = new X509Certificate(caPem);
    } catch {
      fail('ConfigMap/service-backend-ca ca.crt is not a valid X.509 certificate.');
    }
    if (!cert.checkIssued(caCert) || !cert.verify(caCert.publicKey)) {
      fail(`Secret/${secretName} tls.crt is not issued by ConfigMap/service-backend-ca.`);
    }
  }
  if (expectedDnsName !== undefined && !cert.checkHost(expectedDnsName)) {
    fail(`Secret/${secretName} tls.crt must match DNS name ${expectedDnsName}.`);
  }
  const sha256 = createHash('sha256').update(cert.raw).digest('hex');
  if (publicCertPin !== undefined && sha256 === publicCertPin) {
    fail(`Secret/${secretName} must use a dedicated certificate distinct from the public HTTPS leaf.`);
  }
  return sha256;
}

function findResource(resources, kind, name) {
  const resource = resources.find(item =>
    item.kind === kind && item.metadata?.name === name && item.metadata?.namespace === NAMESPACE);
  if (!resource) fail(`Kustomize must render ${kind}/${name} in namespace ${NAMESPACE}.`);
  return resource;
}

function requireWorkloadPrincipal(configMap, key, label) {
  const value = configMap.data?.[key];
  if (typeof value !== 'string' || !UUID_PATTERN.test(value) || value === '00000000-0000-0000-0000-000000000000') {
    fail(`ConfigMap/${configMap.metadata.name} must define a valid non-zero UUID in ${key} for ${label}.`);
  }
  return value;
}

function requirePublicPort(deployment, containerName, expectedPort) {
  const spec = deployment.spec?.template?.spec;
  const container = spec?.containers?.find(c => c.name === containerName);
  if (!container || !Array.isArray(container.ports) || !container.ports.some(p => p.containerPort === expectedPort)) {
    fail(`Deployment/${deployment.metadata.name} must expose containerPort ${expectedPort}.`);
  }
}

function addSecretMount(deployment, containerName, secretName, mountPath) {
  const spec = deployment.spec?.template?.spec;
  if (!spec || !Array.isArray(spec.volumes) || !Array.isArray(spec.containers)) {
    fail(`Deployment/${deployment.metadata.name} is missing pod volumes or containers.`);
  }
  if (spec.volumes.some(v => v.name === SECRET_VOLUME_NAME || v.secret?.secretName === secretName)) {
    fail(`Deployment/${deployment.metadata.name} already defines ${secretName}.`);
  }
  spec.volumes.push({
    name: SECRET_VOLUME_NAME,
    secret: {
      secretName,
      optional: false,
      defaultMode: 288,
      items: [
        { key: 'tls.crt', path: 'tls.crt' },
        { key: 'tls.key', path: 'tls.key' },
      ],
    },
  });
  const container = spec.containers.find(c => c.name === containerName);
  if (!container || !Array.isArray(container.volumeMounts)) {
    fail(`Deployment/${deployment.metadata.name} is missing container ${containerName}.`);
  }
  if (container.volumeMounts.some(m => m.name === SECRET_VOLUME_NAME || m.mountPath === mountPath)) {
    fail(`Deployment/${deployment.metadata.name} already mounts ${mountPath}.`);
  }
  container.volumeMounts.push({
    name: SECRET_VOLUME_NAME,
    mountPath,
    readOnly: true,
  });
}

function addCrlConfigMapMountIdempotent(deployment, containerName) {
  const spec = deployment.spec?.template?.spec;
  if (!spec || !Array.isArray(spec.volumes) || !Array.isArray(spec.containers)) {
    fail(`Deployment/${deployment.metadata.name} is missing pod volumes or containers.`);
  }
  const existingVol = spec.volumes.find(v => v.name === CRL_CONFIG_MAP || v.configMap?.name === CRL_CONFIG_MAP);
  if (existingVol) {
    if (existingVol.name !== CRL_CONFIG_MAP || existingVol.configMap?.name !== CRL_CONFIG_MAP) {
      fail(`Deployment/${deployment.metadata.name} has a conflicting ${CRL_CONFIG_MAP} volume.`);
    }
  } else {
    spec.volumes.push({
      name: CRL_CONFIG_MAP,
      configMap: {
        name: CRL_CONFIG_MAP,
        optional: false,
        items: [{ key: 'ca.crl', path: 'ca.crl' }],
      },
    });
  }
  const container = spec.containers.find(c => c.name === containerName);
  if (!container || !Array.isArray(container.volumeMounts)) {
    fail(`Deployment/${deployment.metadata.name} is missing container ${containerName}.`);
  }
  const existingMount = container.volumeMounts.find(m => m.name === CRL_CONFIG_MAP || m.mountPath === CRL_MOUNT);
  if (existingMount) {
    if (existingMount.name !== CRL_CONFIG_MAP || existingMount.mountPath !== CRL_MOUNT || existingMount.readOnly !== true) {
      fail(`Deployment/${deployment.metadata.name} has a conflicting ${CRL_MOUNT} mount.`);
    }
  } else {
    container.volumeMounts.push({
      name: CRL_CONFIG_MAP,
      mountPath: CRL_MOUNT,
      readOnly: true,
    });
  }
}

/** Applies the validated RuntimePolicyRead mTLS channel settings to rendered Kustomize resources. */
export function applyRuntimePolicyReadOverlay(resources, overlay) {
  if (!Array.isArray(resources)) fail('Rendered Kustomize resources must be an array.');
  const projectsConfig = findResource(resources, 'ConfigMap', PROJECTS_CONFIG_MAP);
  const orchestratorConfig = findResource(resources, 'ConfigMap', ORCHESTRATOR_CONFIG_MAP);
  const projectsDeployment = findResource(resources, 'Deployment', 'projects-config');
  const orchestratorDeployment = findResource(resources, 'Deployment', 'orchestrator');
  const projectsService = findResource(resources, 'Service', 'projects-config');

  if (projectsConfig.immutable !== true || orchestratorConfig.immutable !== true) {
    fail(`ConfigMap/${PROJECTS_CONFIG_MAP} and ConfigMap/${ORCHESTRATOR_CONFIG_MAP} must remain immutable.`);
  }

  requirePublicPort(projectsDeployment, 'projects-config', PORT);
  if (!Array.isArray(projectsService.spec?.ports) || !projectsService.spec.ports.some(p => p.port === PORT)) {
    fail(`Service/projects-config must expose port ${PORT}.`);
  }

  const projectsPrincipal = requireWorkloadPrincipal(
    projectsConfig, 'ProjectsConfig__Database__WorkloadIdentity__ClientId', 'Projects');
  const orchestratorPrincipal = requireWorkloadPrincipal(
    orchestratorConfig, 'Orchestrator__Database__WorkloadIdentity__ClientId', 'Orchestrator');
  if (projectsPrincipal === orchestratorPrincipal) {
    fail('Projects and Orchestrator workload identity client IDs must be distinct.');
  }

  const sharedCrlEntries = {
    ServiceBackendCrl__LoopbackPort: String(CRL_PORT),
    ServiceBackendCrl__FilePath: `${CRL_MOUNT}/ca.crl`,
  };
  const projectsEntries = {
    Kestrel__Endpoints__RuntimePolicyRead__Url: `https://+:${PORT}`,
    ProjectsConfig__RuntimePolicyRead__Tls__LocalServiceName: 'Projects',
    ProjectsConfig__RuntimePolicyRead__Tls__LocalServicePrincipalId: projectsPrincipal,
    ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificatePemPath: `${PROJECTS_MOUNT}/tls.crt`,
    ProjectsConfig__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath: `${PROJECTS_MOUNT}/tls.key`,
    ProjectsConfig__RuntimePolicyRead__Tls__LocalCertificateSha256: overlay.projectsCertificateSha256,
    ProjectsConfig__RuntimePolicyRead__Tls__ListenerPort: String(PORT),
    ProjectsConfig__RuntimePolicyRead__Tls__PeerServiceName: 'Orchestrator',
    ProjectsConfig__RuntimePolicyRead__Tls__PeerServicePrincipalId: orchestratorPrincipal,
    ProjectsConfig__RuntimePolicyRead__Tls__PeerOwnerAddress: `https://${ORCHESTRATOR_RUNTIME_POLICY_READ_DNS}:${PORT}/`,
    ProjectsConfig__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0: overlay.orchestratorCertificateSha256,
  };
  const orchestratorEntries = {
    Orchestrator__RuntimePolicyRead__Tls__LocalServiceName: 'Orchestrator',
    Orchestrator__RuntimePolicyRead__Tls__LocalServicePrincipalId: orchestratorPrincipal,
    Orchestrator__RuntimePolicyRead__Tls__LocalCertificatePemPath: `${ORCHESTRATOR_MOUNT}/tls.crt`,
    Orchestrator__RuntimePolicyRead__Tls__LocalPrivateKeyPemPath: `${ORCHESTRATOR_MOUNT}/tls.key`,
    Orchestrator__RuntimePolicyRead__Tls__LocalCertificateSha256: overlay.orchestratorCertificateSha256,
    Orchestrator__RuntimePolicyRead__Tls__ListenerPort: String(PORT),
    Orchestrator__RuntimePolicyRead__Tls__PeerServiceName: 'Projects',
    Orchestrator__RuntimePolicyRead__Tls__PeerServicePrincipalId: projectsPrincipal,
    Orchestrator__RuntimePolicyRead__Tls__PeerOwnerAddress: `https://${PROJECTS_RUNTIME_POLICY_READ_DNS}:${PORT}/`,
    Orchestrator__RuntimePolicyRead__Tls__PeerCertificateSha256Pins__0: overlay.projectsCertificateSha256,
  };

  for (const key of Object.keys(projectsEntries)) {
    if (Object.hasOwn(projectsConfig.data ?? {}, key)) {
      fail(`ConfigMap/${PROJECTS_CONFIG_MAP} already defines ${key}.`);
    }
  }
  for (const key of Object.keys(orchestratorEntries)) {
    if (Object.hasOwn(orchestratorConfig.data ?? {}, key)) {
      fail(`ConfigMap/${ORCHESTRATOR_CONFIG_MAP} already defines ${key}.`);
    }
  }
  for (const [key, value] of Object.entries(sharedCrlEntries)) {
    if (Object.hasOwn(projectsConfig.data ?? {}, key) && projectsConfig.data[key] !== value) {
      fail(`ConfigMap/${PROJECTS_CONFIG_MAP} defines conflicting ${key}.`);
    }
    if (Object.hasOwn(orchestratorConfig.data ?? {}, key) && orchestratorConfig.data[key] !== value) {
      fail(`ConfigMap/${ORCHESTRATOR_CONFIG_MAP} defines conflicting ${key}.`);
    }
  }

  projectsConfig.data = { ...projectsConfig.data, ...projectsEntries, ...sharedCrlEntries };
  orchestratorConfig.data = { ...orchestratorConfig.data, ...orchestratorEntries, ...sharedCrlEntries };

  addSecretMount(projectsDeployment, 'projects-config', PROJECTS_SECRET, PROJECTS_MOUNT);
  addSecretMount(orchestratorDeployment, 'orchestrator', ORCHESTRATOR_SECRET, ORCHESTRATOR_MOUNT);
  addCrlConfigMapMountIdempotent(projectsDeployment, 'projects-config');
  addCrlConfigMapMountIdempotent(orchestratorDeployment, 'orchestrator');
}

export function hasRuntimePolicyReadKeys(configMap, prefix) {
  const data = configMap?.data;
  if (!data) return false;
  return Object.keys(data).some(key =>
    key === 'Kestrel__Endpoints__RuntimePolicyRead__Url' || key.startsWith(prefix));
}

/** Stops before writes if a live enabled RuntimePolicyRead channel would be removed by redeploy. */
export function requireLiveRuntimePolicyReadPreserved(
  liveProjectsConfig,
  liveOrchestratorConfig,
  desiredProjectsConfig,
  desiredOrchestratorConfig) {
  const liveProjectsEnabled = hasRuntimePolicyReadKeys(liveProjectsConfig, 'ProjectsConfig__RuntimePolicyRead__');
  const liveOrchestratorEnabled = hasRuntimePolicyReadKeys(liveOrchestratorConfig, 'Orchestrator__RuntimePolicyRead__');
  if (!liveProjectsEnabled && !liveOrchestratorEnabled) return;

  const desiredProjectsEnabled = hasRuntimePolicyReadKeys(desiredProjectsConfig, 'ProjectsConfig__RuntimePolicyRead__') &&
    Object.hasOwn(desiredProjectsConfig?.data ?? {}, 'Kestrel__Endpoints__RuntimePolicyRead__Url');
  const desiredOrchestratorEnabled = hasRuntimePolicyReadKeys(desiredOrchestratorConfig, 'Orchestrator__RuntimePolicyRead__');

  if (!desiredProjectsEnabled || !desiredOrchestratorEnabled) {
    fail(
      'The live cluster has the private RuntimePolicyRead channel enabled, but this deploy would remove it. ' +
      'Supply --runtime-policy-read <file.json> with both certificate SHA-256 digests to retain it.');
  }
}

/** Rejects first enablement with a partial manifest that omits Projects or Orchestrator. */
export function requireFirstEnablementRuntimePolicyReadImages(
  runtimePolicyRead,
  liveProjectsConfig,
  liveOrchestratorConfig,
  requestedRepositories) {
  if (!runtimePolicyRead) return;
  const liveProjectsEnabled = hasRuntimePolicyReadKeys(liveProjectsConfig, 'ProjectsConfig__RuntimePolicyRead__');
  const liveOrchestratorEnabled = hasRuntimePolicyReadKeys(liveOrchestratorConfig, 'Orchestrator__RuntimePolicyRead__');
  if (liveProjectsEnabled && liveOrchestratorEnabled) return;

  const missing = ['agentweaver.projects.config', 'agentweaver.orchestrator']
    .filter(repository => !requestedRepositories.has(repository));
  if (missing.length) {
    fail(
      'Enabling the private RuntimePolicyRead channel for the first time requires ' +
      `${missing.join(' and ')} in --image-manifest so feature-capable workloads run.`);
  }
}
