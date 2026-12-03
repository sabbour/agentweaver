const PROVIDER_REMOVAL_OVERLAY_KIND = 'agentweaver.provider-removal-overlay';
const NAMESPACE = 'agentweaver';
const PORT = 8446;
const CRL_PORT = 8445;
const PORT_NAME = 'removal-check';
const SECRET_VOLUME_NAME = 'provider-removal';
const CRL_CONFIG_MAP = 'service-backend-crl';
const CRL_MOUNT = '/var/run/service-backend-crl';
const PROJECTS_CONFIG_MAP = 'projects-config-runtime-config';
const BROKER_CONFIG_MAP = 'identity-broker-runtime-config-v4';
const PROJECTS_SECRET = 'projects-config-provider-removal-tls';
const BROKER_SECRET = 'identity-broker-provider-removal-tls';
const PROJECTS_MOUNT = '/var/run/projects-config-provider-removal-tls';
const BROKER_MOUNT = '/var/run/identity-broker-provider-removal-tls';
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
    fail(`The provider removal file ${name} must be a 64-character lowercase SHA-256 hex digest.`);
  }
  return value;
}

/** Reads and validates an off-repo provider removal TLS fingerprint file. */
export function parseProviderRemovalOverlay(text) {
  let overlay;
  try {
    overlay = JSON.parse(text);
  } catch {
    fail('The provider removal file must be valid JSON.');
  }
  requireFields(
    overlay,
    ['kind', 'schemaVersion', 'projectsCertificateSha256', 'brokerCertificateSha256'],
    ['kind', 'schemaVersion', 'projectsCertificateSha256', 'brokerCertificateSha256'],
    'The provider removal file');
  if (overlay.kind !== PROVIDER_REMOVAL_OVERLAY_KIND || overlay.schemaVersion !== 1) {
    fail(`The provider removal file must have kind ${PROVIDER_REMOVAL_OVERLAY_KIND} and schemaVersion 1.`);
  }
  const projectsCertificateSha256 = requirePin(overlay.projectsCertificateSha256, 'projectsCertificateSha256');
  const brokerCertificateSha256 = requirePin(overlay.brokerCertificateSha256, 'brokerCertificateSha256');
  if (projectsCertificateSha256 === brokerCertificateSha256) {
    fail('The provider removal file must supply distinct certificate SHA-256 digests for Projects and Identity Broker.');
  }
  return {
    kind: PROVIDER_REMOVAL_OVERLAY_KIND,
    schemaVersion: 1,
    projectsCertificateSha256,
    brokerCertificateSha256,
  };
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
    fail(`ConfigMap/${configMap.metadata.name} must define a valid non-empty UUID in ${key} for ${label}.`);
  }
  return value;
}

function addSecretMount(deployment, containerName, secretName, mountPath) {
  const spec = deployment.spec?.template?.spec;
  if (!spec || !Array.isArray(spec.volumes) || !Array.isArray(spec.containers)) {
    fail(`Deployment/${deployment.metadata.name} is missing pod volumes or containers.`);
  }
  const volumeName = SECRET_VOLUME_NAME;
  if (spec.volumes.some(v => v.name === volumeName || v.secret?.secretName === secretName)) {
    fail(`Deployment/${deployment.metadata.name} already defines ${secretName}.`);
  }
  spec.volumes.push({
    name: volumeName,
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
  if (container.volumeMounts.some(m => m.name === volumeName || m.mountPath === mountPath)) {
    fail(`Deployment/${deployment.metadata.name} already mounts ${mountPath}.`);
  }
  container.volumeMounts.push({
    name: volumeName,
    mountPath,
    readOnly: true,
  });
  return container;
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

function addContainerPort(container, deploymentName) {
  if (!Array.isArray(container.ports)) {
    fail(`Deployment/${deploymentName} is missing container ports.`);
  }
  if (container.ports.some(p => p.containerPort === PORT || p.name === PORT_NAME)) {
    fail(`Deployment/${deploymentName} already exposes port ${PORT}.`);
  }
  container.ports.push({
    name: PORT_NAME,
    containerPort: PORT,
    protocol: 'TCP',
  });
}

function addServicePort(service) {
  const ports = service.spec?.ports;
  if (!Array.isArray(ports)) fail(`Service/${service.metadata.name} is missing ports.`);
  if (ports.some(p => p.port === PORT || p.name === PORT_NAME)) {
    fail(`Service/${service.metadata.name} already exposes port ${PORT}.`);
  }
  ports.push({
    name: PORT_NAME,
    port: PORT,
    targetPort: PORT_NAME,
    protocol: 'TCP',
  });
}

function setEnvEntries(container, deploymentName, entries) {
  container.env ??= [];
  if (!Array.isArray(container.env)) {
    fail(`Deployment/${deploymentName} container env must be an array.`);
  }
  for (const [name, value] of Object.entries(entries)) {
    if (container.env.some(item => item.name === name)) {
      fail(`Deployment/${deploymentName} already defines env ${name}.`);
    }
    container.env.push({ name, value });
  }
}

function createProjectsRemovalPolicy() {
  return {
    apiVersion: 'cilium.io/v2',
    kind: 'CiliumNetworkPolicy',
    metadata: {
      name: 'projects-config-provider-removal-network',
      namespace: NAMESPACE,
      labels: {
        'agentweaver.io/service': 'projects-config',
      },
    },
    spec: {
      endpointSelector: {
        matchLabels: {
          'agentweaver.io/workload': 'projects-config',
        },
      },
      egress: [
        {
          toEndpoints: [{
            matchLabels: {
              'k8s:io.kubernetes.pod.namespace': 'kube-system',
              'k8s:k8s-app': 'kube-dns',
            },
          }],
          toPorts: [{
            ports: [
              { port: '53', protocol: 'UDP' },
              { port: '53', protocol: 'TCP' },
            ],
            rules: {
              dns: [{ matchName: `identity-broker.${NAMESPACE}.svc.cluster.local` }],
            },
          }],
        },
        {
          toEndpoints: [{
            matchLabels: {
              'k8s:io.kubernetes.pod.namespace': NAMESPACE,
              'agentweaver.io/workload': 'identity-broker',
            },
          }],
          toPorts: [{
            ports: [{ port: String(PORT), protocol: 'TCP' }],
          }],
        },
      ],
    },
  };
}

function createBrokerRemovalPolicy() {
  return {
    apiVersion: 'cilium.io/v2',
    kind: 'CiliumNetworkPolicy',
    metadata: {
      name: 'identity-broker-provider-removal-network',
      namespace: NAMESPACE,
      labels: {
        'agentweaver.io/service': 'identity-broker',
      },
    },
    spec: {
      endpointSelector: {
        matchLabels: {
          'agentweaver.io/workload': 'identity-broker',
        },
      },
      ingress: [{
        fromEndpoints: [{
          matchLabels: {
            'k8s:io.kubernetes.pod.namespace': NAMESPACE,
            'agentweaver.io/workload': 'projects-config',
          },
        }],
        toPorts: [{
          ports: [{ port: String(PORT), protocol: 'TCP' }],
        }],
      }],
    },
  };
}

/** Applies the validated provider removal channel configuration to rendered Kustomize resources. */
export function applyProviderRemovalOverlay(resources, overlay) {
  if (!Array.isArray(resources)) fail('Rendered Kustomize resources must be an array.');
  const projectsConfig = findResource(resources, 'ConfigMap', PROJECTS_CONFIG_MAP);
  const brokerConfig = findResource(resources, 'ConfigMap', BROKER_CONFIG_MAP);
  const projectsDeployment = findResource(resources, 'Deployment', 'projects-config');
  const brokerDeployment = findResource(resources, 'Deployment', 'identity-broker');
  const brokerService = findResource(resources, 'Service', 'identity-broker');

  const projectsPrincipal = requireWorkloadPrincipal(
    projectsConfig, 'ProjectsConfig__Database__WorkloadIdentity__ClientId', 'Projects');
  const brokerPrincipal = requireWorkloadPrincipal(
    brokerConfig, 'IdentityBroker__SecretRedemption__WorkloadIdentityClientId', 'IdentityBroker');
  if (projectsPrincipal === brokerPrincipal) {
    fail('Projects and Identity Broker workload identity client IDs must be distinct.');
  }

  const projectsEntries = {
    ProjectsConfig__ProviderRemovalAcceptanceEnabled: 'true',
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__LocalServiceName: 'Projects',
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__LocalServicePrincipalId: projectsPrincipal,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__LocalCertificatePemPath: `${PROJECTS_MOUNT}/tls.crt`,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__LocalPrivateKeyPemPath: `${PROJECTS_MOUNT}/tls.key`,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__LocalCertificateSha256: overlay.projectsCertificateSha256,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__ListenerPort: String(PORT),
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__PeerServiceName: 'IdentityBroker',
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__PeerServicePrincipalId: brokerPrincipal,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__PeerOwnerAddress: `https://identity-broker.${NAMESPACE}.svc.cluster.local:${PORT}/`,
    ProjectsConfig__ProviderRemovalLegacyCheck__Tls__PeerCertificateSha256Pins__0: overlay.brokerCertificateSha256,
  };
  const sharedCrlEntries = {
    ServiceBackendCrl__LoopbackPort: String(CRL_PORT),
    ServiceBackendCrl__FilePath: `${CRL_MOUNT}/ca.crl`,
  };
  const brokerEnvEntries = {
    Kestrel__Endpoints__ProviderRemovalLegacyCheck__Url: `https://+:${PORT}`,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalServiceName: 'IdentityBroker',
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalServicePrincipalId: brokerPrincipal,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalCertificatePemPath: `${BROKER_MOUNT}/tls.crt`,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalPrivateKeyPemPath: `${BROKER_MOUNT}/tls.key`,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalCertificateSha256: overlay.brokerCertificateSha256,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__ListenerPort: String(PORT),
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerServiceName: 'Projects',
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerServicePrincipalId: projectsPrincipal,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerOwnerAddress: `https://projects-config.${NAMESPACE}.svc.cluster.local:8443/`,
    IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerCertificateSha256Pins__0: overlay.projectsCertificateSha256,
    ...sharedCrlEntries,
  };

  for (const key of Object.keys(projectsEntries)) {
    if (Object.hasOwn(projectsConfig.data ?? {}, key)) {
      fail(`ConfigMap/${PROJECTS_CONFIG_MAP} already defines ${key}.`);
    }
  }
  for (const [key, value] of Object.entries(sharedCrlEntries)) {
    if (Object.hasOwn(projectsConfig.data ?? {}, key) && projectsConfig.data[key] !== value) {
      fail(`ConfigMap/${PROJECTS_CONFIG_MAP} defines conflicting ${key}.`);
    }
  }

  projectsConfig.data = { ...projectsConfig.data, ...projectsEntries, ...sharedCrlEntries };

  addSecretMount(projectsDeployment, 'projects-config', PROJECTS_SECRET, PROJECTS_MOUNT);
  addCrlConfigMapMountIdempotent(projectsDeployment, 'projects-config');

  const brokerContainer = addSecretMount(brokerDeployment, 'identity-broker', BROKER_SECRET, BROKER_MOUNT);
  addCrlConfigMapMountIdempotent(brokerDeployment, 'identity-broker');
  addContainerPort(brokerContainer, 'identity-broker');
  setEnvEntries(brokerContainer, 'identity-broker', brokerEnvEntries);
  addServicePort(brokerService);

  resources.push(createProjectsRemovalPolicy(), createBrokerRemovalPolicy());
}

function hasProjectsRemovalKeys(configMap) {
  const data = configMap?.data;
  if (!data) return false;
  return data.ProjectsConfig__ProviderRemovalAcceptanceEnabled === 'true' ||
    Object.keys(data).some(key => key.startsWith('ProjectsConfig__ProviderRemovalLegacyCheck__'));
}

function hasBrokerRemovalEnv(deployment) {
  const containers = deployment?.spec?.template?.spec?.containers;
  const broker = Array.isArray(containers) ? containers.find(c => c.name === 'identity-broker') : undefined;
  const env = broker?.env;
  if (!Array.isArray(env)) return false;
  return env.some(item =>
    item?.name === 'Kestrel__Endpoints__ProviderRemovalLegacyCheck__Url' ||
    item?.name?.startsWith('IdentityBroker__ProviderRemovalLegacyCheck__'));
}

/** Stops before writes if a live enabled provider removal channel would be removed by redeploy. */
export function requireLiveProviderRemovalPreserved(
  liveProjectsConfig,
  liveBrokerDeployment,
  desiredProjectsConfig,
  desiredBrokerDeployment) {
  const liveProjectsEnabled = hasProjectsRemovalKeys(liveProjectsConfig);
  const liveBrokerEnabled = hasBrokerRemovalEnv(liveBrokerDeployment);
  if (!liveProjectsEnabled && !liveBrokerEnabled) return;

  const desiredProjectsEnabled = desiredProjectsConfig?.data?.ProjectsConfig__ProviderRemovalAcceptanceEnabled === 'true' &&
    Object.keys(desiredProjectsConfig?.data ?? {}).some(key => key.startsWith('ProjectsConfig__ProviderRemovalLegacyCheck__'));
  const desiredBrokerEnabled = hasBrokerRemovalEnv(desiredBrokerDeployment);

  if (!desiredProjectsEnabled || !desiredBrokerEnabled) {
    fail(
      'The live cluster has provider removal enabled, but this deploy would remove it. ' +
      'Supply --provider-removal <file.json> with both certificate SHA-256 digests to retain it.');
  }
}

/** Rejects first enablement with a partial manifest that omits Projects, Identity Broker, or their migrations. */
export function requireFirstEnablementRemovalImages(
  providerRemoval,
  liveProjectsConfig,
  liveBrokerDeployment,
  requestedRepositories) {
  if (!providerRemoval) return;
  const liveProjectsEnabled = hasProjectsRemovalKeys(liveProjectsConfig);
  const liveBrokerEnabled = hasBrokerRemovalEnv(liveBrokerDeployment);
  if (liveProjectsEnabled && liveBrokerEnabled) return;

  const missing = ['agentweaver.projects.config', 'agentweaver.identity.broker']
    .filter(repository => !requestedRepositories.has(repository));
  if (missing.length) {
    fail(
      'Enabling provider removal for the first time requires ' +
      `${missing.join(' and ')} in --image-manifest so feature-capable workloads and migrations run.`);
  }
}

const BROKER_PROVIDER_REMOVAL_ENV_NAMES = new Set([
  'Kestrel__Endpoints__ProviderRemovalLegacyCheck__Url',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalServiceName',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalServicePrincipalId',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalCertificatePemPath',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalPrivateKeyPemPath',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__LocalCertificateSha256',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__ListenerPort',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerServiceName',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerServicePrincipalId',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerOwnerAddress',
  'IdentityBroker__ProviderRemovalLegacyCheck__Tls__PeerCertificateSha256Pins__0',
  'ServiceBackendCrl__LoopbackPort',
  'ServiceBackendCrl__FilePath',
]);

/** Validates any existing Broker provider-removal overlay on a Deployment and strips it for baseline comparison. */
export function validateAndStripBrokerProviderRemovalOverlay(deployment, onConflict) {
  const spec = deployment?.spec?.template?.spec;
  const container = Array.isArray(spec?.containers)
    ? spec.containers.find(c => c?.name === 'identity-broker')
    : undefined;
  if (!spec || !container) return;

  const hasPort = Array.isArray(container.ports) &&
    container.ports.some(p => p?.name === PORT_NAME || p?.containerPort === PORT);
  const hasSecretVol = Array.isArray(spec.volumes) &&
    spec.volumes.some(v => v?.name === SECRET_VOLUME_NAME || v?.secret?.secretName === BROKER_SECRET);
  const hasSecretMount = Array.isArray(container.volumeMounts) &&
    container.volumeMounts.some(m => m?.name === SECRET_VOLUME_NAME || m?.mountPath === BROKER_MOUNT);
  const hasCrlVol = Array.isArray(spec.volumes) &&
    spec.volumes.some(v => v?.name === CRL_CONFIG_MAP || v?.configMap?.name === CRL_CONFIG_MAP);
  const hasCrlMount = Array.isArray(container.volumeMounts) &&
    container.volumeMounts.some(m => m?.name === CRL_CONFIG_MAP || m?.mountPath === CRL_MOUNT);
  const removalEnvs = Array.isArray(container.env)
    ? container.env.filter(e =>
        BROKER_PROVIDER_REMOVAL_ENV_NAMES.has(e?.name) ||
        e?.name?.startsWith('IdentityBroker__ProviderRemovalLegacyCheck__'))
    : [];

  if (!hasPort && !hasSecretVol && !hasSecretMount && !hasCrlVol && !hasCrlMount && removalEnvs.length === 0) {
    return;
  }

  const portMatch = Array.isArray(container.ports) && container.ports.filter(p => p?.name === PORT_NAME || p?.containerPort === PORT);
  if (!portMatch || portMatch.length !== 1 || portMatch[0].name !== PORT_NAME ||
      portMatch[0].containerPort !== PORT || (portMatch[0].protocol ?? 'TCP') !== 'TCP') {
    onConflict('Deployment.spec');
  }
  const secretVols = Array.isArray(spec.volumes) ? spec.volumes.filter(v => v?.name === SECRET_VOLUME_NAME || v?.secret?.secretName === BROKER_SECRET) : [];
  if (secretVols.length !== 1 || secretVols[0].name !== SECRET_VOLUME_NAME ||
      secretVols[0].secret?.secretName !== BROKER_SECRET || secretVols[0].secret?.optional !== false) {
    onConflict('Deployment.spec');
  }
  const secretMounts = Array.isArray(container.volumeMounts) ? container.volumeMounts.filter(m => m?.name === SECRET_VOLUME_NAME || m?.mountPath === BROKER_MOUNT) : [];
  if (secretMounts.length !== 1 || secretMounts[0].name !== SECRET_VOLUME_NAME ||
      secretMounts[0].mountPath !== BROKER_MOUNT || secretMounts[0].readOnly !== true) {
    onConflict('Deployment.spec');
  }
  const crlVols = Array.isArray(spec.volumes) ? spec.volumes.filter(v => v?.name === CRL_CONFIG_MAP || v?.configMap?.name === CRL_CONFIG_MAP) : [];
  if (crlVols.length !== 1 || crlVols[0].name !== CRL_CONFIG_MAP ||
      crlVols[0].configMap?.name !== CRL_CONFIG_MAP || crlVols[0].configMap?.optional !== false) {
    onConflict('Deployment.spec');
  }
  const crlMounts = Array.isArray(container.volumeMounts) ? container.volumeMounts.filter(m => m?.name === CRL_CONFIG_MAP || m?.mountPath === CRL_MOUNT) : [];
  if (crlMounts.length !== 1 || crlMounts[0].name !== CRL_CONFIG_MAP ||
      crlMounts[0].mountPath !== CRL_MOUNT || crlMounts[0].readOnly !== true) {
    onConflict('Deployment.spec');
  }
  if (removalEnvs.length !== BROKER_PROVIDER_REMOVAL_ENV_NAMES.size) {
    onConflict('Deployment.spec');
  }
  const envMap = new Map();
  for (const item of removalEnvs) {
    if (!BROKER_PROVIDER_REMOVAL_ENV_NAMES.has(item.name) || envMap.has(item.name) ||
        typeof item.value !== 'string' || item.value.length === 0 || item.valueFrom !== undefined) {
      onConflict('Deployment.spec');
    }
    envMap.set(item.name, item.value);
  }
  if (envMap.get('Kestrel__Endpoints__ProviderRemovalLegacyCheck__Url') !== `https://+:${PORT}` ||
      envMap.get('ServiceBackendCrl__LoopbackPort') !== String(CRL_PORT) ||
      envMap.get('ServiceBackendCrl__FilePath') !== `${CRL_MOUNT}/ca.crl`) {
    onConflict('Deployment.spec');
  }

  container.ports = container.ports.filter(p => p?.name !== PORT_NAME);
  spec.volumes = spec.volumes.filter(v => v?.name !== SECRET_VOLUME_NAME && v?.name !== CRL_CONFIG_MAP);
  container.volumeMounts = container.volumeMounts.filter(m => m?.name !== SECRET_VOLUME_NAME && m?.name !== CRL_CONFIG_MAP);
  container.env = container.env.filter(e => !BROKER_PROVIDER_REMOVAL_ENV_NAMES.has(e?.name));
}

export { hasBrokerRemovalEnv, hasProjectsRemovalKeys, PROVIDER_REMOVAL_OVERLAY_KIND };
