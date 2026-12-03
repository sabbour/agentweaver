const AGENTHOST_MTLS_OVERLAY_KIND = 'agentweaver.agenthost-mtls-overlay';
const NAMESPACE = 'agentweaver';
const AGENTHOST_CONFIG_MAP = 'agenthost-runtime-v1';
const ENVIRONMENT_CONFIG_MAP = 'environment-runtime-config';
const ORCHESTRATOR_CONFIG_MAP = 'orchestrator-runtime-config';
const GATEWAY_CONFIG_MAP = 'gateway-runtime-config';
const ENVIRONMENT_SECRET = 'environment-agenthost-client-tls';
const ORCHESTRATOR_SECRET = 'orchestrator-agenthost-client-tls';
const GATEWAY_SECRET = 'gateway-agenthost-client-tls';
const ENVIRONMENT_MOUNT = '/var/run/environment-agenthost-client-tls';
const ORCHESTRATOR_MOUNT = '/var/run/orchestrator-agenthost-client-tls';
const GATEWAY_MOUNT = '/var/run/gateway-agenthost-client-tls';
const SHA256_HEX = /^[a-f0-9]{64}$/;

function fail(message) {
  throw new Error(`Kustomize deployment: ${message}`);
}

const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value);

function requirePin(value, name) {
  if (typeof value !== 'string' || !SHA256_HEX.test(value)) {
    fail(`The AgentHost mTLS file ${name} must be a 64-character lowercase SHA-256 hex digest.`);
  }
  return value;
}

/** Reads and validates an off-repo AgentHost mTLS client-certificate fingerprint file. */
export function parseAgentHostMtlsOverlay(text) {
  let overlay;
  try {
    overlay = JSON.parse(text);
  } catch {
    fail('The AgentHost mTLS file must be valid JSON.');
  }
  if (!isObject(overlay)) fail('The AgentHost mTLS file must be a JSON object.');
  const allowed = [
    'kind',
    'schemaVersion',
    'environmentCertificateSha256',
    'orchestratorCertificateSha256',
    'gatewayCertificateSha256',
  ];
  const unexpected = Object.keys(overlay).find(key => !allowed.includes(key));
  if (unexpected) {
    fail(`The AgentHost mTLS file has the unsupported field "${unexpected}". Do not put private keys or Secret data in the file.`);
  }
  if (overlay.kind !== AGENTHOST_MTLS_OVERLAY_KIND || overlay.schemaVersion !== 1) {
    fail(`The AgentHost mTLS file must have kind ${AGENTHOST_MTLS_OVERLAY_KIND} and schemaVersion 1.`);
  }
  const environmentCertificateSha256 = requirePin(
    overlay.environmentCertificateSha256,
    'environmentCertificateSha256');
  const orchestratorCertificateSha256 = requirePin(
    overlay.orchestratorCertificateSha256,
    'orchestratorCertificateSha256');
  const gatewayCertificateSha256 = overlay.gatewayCertificateSha256 === undefined
    ? undefined
    : requirePin(overlay.gatewayCertificateSha256, 'gatewayCertificateSha256');

  const pins = [
    environmentCertificateSha256,
    orchestratorCertificateSha256,
    ...(gatewayCertificateSha256 ? [gatewayCertificateSha256] : []),
  ];
  if (new Set(pins).size !== pins.length) {
    fail('The AgentHost mTLS file must supply distinct certificate SHA-256 digests for each workload.');
  }
  return {
    kind: AGENTHOST_MTLS_OVERLAY_KIND,
    schemaVersion: 1,
    environmentCertificateSha256,
    orchestratorCertificateSha256,
    ...(gatewayCertificateSha256 ? { gatewayCertificateSha256 } : {}),
  };
}

function findResource(resources, kind, name) {
  const resource = resources.find(item =>
    item.kind === kind && item.metadata?.name === name && item.metadata?.namespace === NAMESPACE);
  if (!resource) fail(`Kustomize must render ${kind}/${name} in namespace ${NAMESPACE}.`);
  return resource;
}

function mountClientSecret(deployment, containerName, volumeName, secretName, mountPath) {
  const spec = deployment.spec?.template?.spec;
  if (!spec || !Array.isArray(spec.volumes) || !Array.isArray(spec.containers)) {
    fail(`Deployment/${deployment.metadata.name} is missing pod volumes or containers.`);
  }
  if (spec.volumes.some(v => v.name === volumeName || v.secret?.secretName === secretName)) {
    fail(`Deployment/${deployment.metadata.name} already defines ${secretName}.`);
  }
  spec.volumes.push({
    name: volumeName,
    secret: {
      secretName,
      defaultMode: 288,
      items: [
        { key: 'tls.crt', path: 'tls.crt' },
        { key: 'tls.key', path: 'tls.key' },
      ],
    },
  });
  const container = spec.containers.find(c => c.name === containerName);
  if (!container) fail(`Deployment/${deployment.metadata.name} is missing container ${containerName}.`);
  container.volumeMounts ??= [];
  if (container.volumeMounts.some(m => m.name === volumeName || m.mountPath === mountPath)) {
    fail(`Deployment/${deployment.metadata.name} already mounts ${mountPath}.`);
  }
  container.volumeMounts.push({ name: volumeName, mountPath, readOnly: true });
}

/** Applies the AgentHost clientAuth Secret mounts, caller settings, and AgentHost pins. */
export function applyAgentHostMtlsOverlay(resources, overlay) {
  const agentHostConfigMap = findResource(resources, 'ConfigMap', AGENTHOST_CONFIG_MAP);
  const environmentDeployment = findResource(resources, 'Deployment', 'environment');
  const orchestratorDeployment = findResource(resources, 'Deployment', 'orchestrator');
  const environmentConfigMap = findResource(resources, 'ConfigMap', ENVIRONMENT_CONFIG_MAP);
  const orchestratorConfigMap = findResource(resources, 'ConfigMap', ORCHESTRATOR_CONFIG_MAP);

  let settings;
  try {
    settings = JSON.parse(agentHostConfigMap.data?.['appsettings.json']);
  } catch {
    fail(`ConfigMap/${AGENTHOST_CONFIG_MAP} must contain valid appsettings.json.`);
  }
  if (!settings?.AgentHost?.Authentication) {
    fail(`ConfigMap/${AGENTHOST_CONFIG_MAP} must contain AgentHost.Authentication settings.`);
  }

  const pins = [
    overlay.environmentCertificateSha256,
    overlay.orchestratorCertificateSha256,
    ...(overlay.gatewayCertificateSha256 ? [overlay.gatewayCertificateSha256] : []),
  ];
  settings.AgentHost.Authentication.ClientCertificateSha256Pins = pins;
  agentHostConfigMap.data['appsettings.json'] = JSON.stringify(settings, null, 2);

  mountClientSecret(
    environmentDeployment,
    'environment',
    'environment-agenthost-client-tls',
    ENVIRONMENT_SECRET,
    ENVIRONMENT_MOUNT);
  environmentConfigMap.data = {
    ...(environmentConfigMap.data ?? {}),
    Environment__RuntimeBootstrap__AgentHostClientTls__CertificatePemPath: `${ENVIRONMENT_MOUNT}/tls.crt`,
    Environment__RuntimeBootstrap__AgentHostClientTls__PrivateKeyPemPath: `${ENVIRONMENT_MOUNT}/tls.key`,
    Environment__RuntimeBootstrap__AgentHostClientTls__CertificateSha256: overlay.environmentCertificateSha256,
  };

  mountClientSecret(
    orchestratorDeployment,
    'orchestrator',
    'orchestrator-agenthost-client-tls',
    ORCHESTRATOR_SECRET,
    ORCHESTRATOR_MOUNT);
  orchestratorConfigMap.data = {
    ...(orchestratorConfigMap.data ?? {}),
    Orchestrator__RuntimeBootstrap__AgentHostClientTls__CertificatePemPath: `${ORCHESTRATOR_MOUNT}/tls.crt`,
    Orchestrator__RuntimeBootstrap__AgentHostClientTls__PrivateKeyPemPath: `${ORCHESTRATOR_MOUNT}/tls.key`,
    Orchestrator__RuntimeBootstrap__AgentHostClientTls__CertificateSha256: overlay.orchestratorCertificateSha256,
  };

  const gatewayConfigMap = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === GATEWAY_CONFIG_MAP &&
    resource.metadata?.namespace === NAMESPACE);
  if (gatewayConfigMap?.data?.Gateway__Owners__AgentHost && !overlay.gatewayCertificateSha256) {
    fail(`ConfigMap/${GATEWAY_CONFIG_MAP} enables Gateway__Owners__AgentHost, so --agenthost-mtls must supply gatewayCertificateSha256.`);
  }

  if (overlay.gatewayCertificateSha256) {
    const gatewayDeployment = findResource(resources, 'Deployment', 'gateway');
    if (!gatewayConfigMap) {
      fail(`Kustomize must render ConfigMap/${GATEWAY_CONFIG_MAP} in namespace ${NAMESPACE}.`);
    }
    mountClientSecret(
      gatewayDeployment,
      'gateway',
      'gateway-agenthost-client-tls',
      GATEWAY_SECRET,
      GATEWAY_MOUNT);
    gatewayConfigMap.data = {
      ...(gatewayConfigMap.data ?? {}),
      Gateway__Owners__AgentHostClientTls__CertificatePemPath: `${GATEWAY_MOUNT}/tls.crt`,
      Gateway__Owners__AgentHostClientTls__PrivateKeyPemPath: `${GATEWAY_MOUNT}/tls.key`,
      Gateway__Owners__AgentHostClientTls__CertificateSha256: overlay.gatewayCertificateSha256,
    };
  }
}

export function hasAgentHostMtlsConfig(configMap) {
  if (!configMap?.data) return false;
  if (typeof configMap.data['appsettings.json'] === 'string') {
    try {
      const parsed = JSON.parse(configMap.data['appsettings.json']);
      const pins = parsed?.AgentHost?.Authentication?.ClientCertificateSha256Pins;
      if (Array.isArray(pins) && pins.length > 0) return true;
    } catch {
      return false;
    }
  }
  return Object.keys(configMap.data).some(key =>
    key.startsWith('Environment__RuntimeBootstrap__AgentHostClientTls__') ||
    key.startsWith('Orchestrator__RuntimeBootstrap__AgentHostClientTls__') ||
    key.startsWith('Gateway__Owners__AgentHostClientTls__'));
}

export function requireLiveAgentHostMtlsPreserved(liveConfigMaps, overlay) {
  if (overlay !== undefined) return;
  const hadLiveConfig = liveConfigMaps.some(cm => hasAgentHostMtlsConfig(cm));
  if (hadLiveConfig) {
    fail('The live deployment enables AgentHost mTLS client certificates. Pass --agenthost-mtls <file> so the upgrade preserves the client Secrets and certificate pins.');
  }
}
