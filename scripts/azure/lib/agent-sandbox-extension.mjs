/**
 * Installs or reuses the Azure-managed Microsoft.AgentSandbox AKS extension.
 * Fails closed on unsupported cluster versions, missing managed identity, missing Kata nodes,
 * legacy/mixed controller ownership, ambiguous reads, or unhealthy extension/API state.
 */
import { redact, run, runAz } from './exec.mjs';
import { installTarget } from './targets.mjs';
import { withP0UserKubeconfig } from './namespace-bootstrap.mjs';

export const EXTENSION_NAME = 'agent-sandbox';
export const EXTENSION_TYPE = 'Microsoft.AgentSandbox';
export const KATA_V2_RUNTIME_CLASS = 'kata-vm-isolation-v2';
export const KATA_V2_HANDLER = 'kata-v2';
export const KATA_V2_NODE_LABEL = 'kubernetes.azure.com/kata-vm-isolation-v2';
export const KATA_V1_RUNTIME_CLASS = 'kata-vm-isolation';
export const KATA_V1_HANDLER = 'kata';
export const KATA_V1_NODE_LABEL = 'kubernetes.azure.com/kata-vm-isolation';
export const KATA_V1_TARGET = 'awwus2np01';
export const KATA_V1_VERSION = '1.0.7';
export const MIN_EXTENSION_VERSION = [1, 0, 7];
export const MIN_KUBERNETES_VERSION = [1, 35];
export const SANDBOX_CRDS = Object.freeze([
  'sandboxes.agents.x-k8s.io',
  'sandboxclaims.extensions.agents.x-k8s.io',
  'sandboxtemplates.extensions.agents.x-k8s.io',
  'sandboxwarmpools.extensions.agents.x-k8s.io',
]);

const COMMAND_TIMEOUT_MS = 35_000;
const GUID_PATTERN = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const REQUIRED_PERMISSIONS = [
  ['get', 'runtimeclasses.node.k8s.io'],
  ['list', 'nodes'],
  ['get', 'customresourcedefinitions.apiextensions.k8s.io'],
  ['list', 'deployments.apps', 'agent-sandbox-system'],
  ['list', 'deployments.apps', 'kube-system'],
  ['list', 'pods', 'agent-sandbox-system'],
  ['list', 'pods', 'kube-system'],
];
const CONTROLLER_NAMESPACES = ['agent-sandbox-system', 'kube-system'];

/** Returns the expected extension and Kata runtime policy for the target. */
export function resolveAgentSandboxExtensionPolicy(resourceGroup) {
  if (resourceGroup === KATA_V1_TARGET) {
    return {
      extensionName: EXTENSION_NAME,
      extensionType: EXTENSION_TYPE,
      kataProfile: 'kata-v1-test-exception',
      runtimeClassName: KATA_V1_RUNTIME_CLASS,
      runtimeHandler: KATA_V1_HANDLER,
      requiredNodeLabel: KATA_V1_NODE_LABEL,
      version: KATA_V1_VERSION,
      autoUpgradeMode: 'none',
      autoUpgradeMinorVersion: false,
    };
  }
  return {
    extensionName: EXTENSION_NAME,
    extensionType: EXTENSION_TYPE,
    kataProfile: 'kata-v2',
    runtimeClassName: KATA_V2_RUNTIME_CLASS,
    runtimeHandler: KATA_V2_HANDLER,
    requiredNodeLabel: KATA_V2_NODE_LABEL,
    version: null,
    autoUpgradeMode: 'compatible',
    autoUpgradeMinorVersion: true,
  };
}

/** Builds the `az k8s-extension create` argument array for Microsoft.AgentSandbox. */
export function buildAgentSandboxExtensionCreateArgs({
  resourceGroup,
  clusterName = `${resourceGroup}-aks`,
  policy = resolveAgentSandboxExtensionPolicy(resourceGroup),
}) {
  const args = [
    'k8s-extension', 'create',
    '--cluster-type', 'managedClusters',
    '--cluster-name', clusterName,
    '--resource-group', resourceGroup,
    '--name', policy.extensionName,
    '--extension-type', policy.extensionType,
    '--scope', 'cluster',
  ];
  if (policy.version !== null) {
    args.push('--version', policy.version);
  }
  if (policy.autoUpgradeMode === 'none') {
    args.push('--auto-upgrade-mode', 'none');
  }
  args.push('-o', 'json');
  return args;
}

function parseJsonResult(result, label) {
  if (result.status !== 0) {
    const detail = redact([result.stderr, result.stdout].filter(Boolean).join('\n').trim());
    throw new Error(`${label} failed${detail ? `: ${detail}` : '.'}`);
  }
  try {
    return JSON.parse(result.stdout);
  } catch {
    throw new Error(`${label} returned malformed JSON.`);
  }
}

function parseVersionParts(raw, expectedParts) {
  if (typeof raw !== 'string') return null;
  const match = expectedParts === 2
    ? /^v?(\d+)\.(\d+)(?:\.\d+)?$/.exec(raw.trim())
    : /^v?(\d+)\.(\d+)\.(\d+)$/.exec(raw.trim());
  if (!match) return null;
  return match.slice(1).map(Number);
}

function isVersionAtLeast(actual, minimum) {
  if (!actual || actual.length < minimum.length) return false;
  for (let i = 0; i < minimum.length; i += 1) {
    if (actual[i] > minimum[i]) return true;
    if (actual[i] < minimum[i]) return false;
  }
  return true;
}

function readExtensionField(extension, field) {
  return extension?.[field] ?? extension?.properties?.[field];
}

function assertValidCluster(cluster, { resourceGroup, subscriptionId, clusterName }) {
  if (!cluster || typeof cluster !== 'object' || Array.isArray(cluster)) {
    throw new Error('AKS cluster lookup returned malformed JSON.');
  }
  const expectedId = `/subscriptions/${subscriptionId}/resourceGroups/${resourceGroup}` +
    `/providers/Microsoft.ContainerService/managedClusters/${clusterName}`;
  if (typeof cluster.id !== 'string' || cluster.id.toLowerCase() !== expectedId.toLowerCase()) {
    throw new Error('AKS cluster response does not match the approved target.');
  }
  const identityType = String(cluster.identity?.type ?? '');
  const hasSystem = /\bSystemAssigned\b/i.test(identityType);
  const hasUser = /\bUserAssigned\b/i.test(identityType);
  const systemPrincipalOk = hasSystem && GUID_PATTERN.test(cluster.identity?.principalId ?? '');
  const userAssignedOk = hasUser && cluster.identity?.userAssignedIdentities &&
    typeof cluster.identity.userAssignedIdentities === 'object' &&
    Object.keys(cluster.identity.userAssignedIdentities).length > 0;
  if (!systemPrincipalOk && !userAssignedOk) {
    throw new Error('AKS cluster must use a managed identity before installing the Agent Sandbox extension.');
  }
  const rawK8sVersion = cluster.currentKubernetesVersion ?? cluster.kubernetesVersion ??
    cluster.properties?.currentKubernetesVersion ?? cluster.properties?.kubernetesVersion;
  const k8sParts = parseVersionParts(rawK8sVersion, 2);
  if (!isVersionAtLeast(k8sParts, MIN_KUBERNETES_VERSION)) {
    throw new Error(
      `AKS Kubernetes version (${rawK8sVersion || 'unknown'}) must be 1.35 or later for Microsoft.AgentSandbox.`,
    );
  }
  const fqdn = cluster.fqdn ?? cluster.properties?.fqdn;
  if (typeof fqdn !== 'string' || !fqdn.trim()) {
    throw new Error('AKS cluster response did not include the API server FQDN.');
  }
  return {
    kubernetesVersion: String(rawK8sVersion).trim(),
    fqdn: fqdn.trim().toLowerCase().replace(/\.$/, ''),
  };
}

function assertValidExtensionState(extension, policy) {
  if (!extension || typeof extension !== 'object' || Array.isArray(extension)) {
    throw new Error('Azure k8s-extension readback returned malformed JSON.');
  }
  const name = extension.name;
  const extensionType = readExtensionField(extension, 'extensionType');
  const provisioningState = readExtensionField(extension, 'provisioningState');
  const version = readExtensionField(extension, 'version');
  const currentVersion = readExtensionField(extension, 'currentVersion');
  const autoUpgradeMinorVersion = readExtensionField(extension, 'autoUpgradeMinorVersion');
  const autoUpgradeMode = readExtensionField(extension, 'autoUpgradeMode');

  if (name !== policy.extensionName ||
      typeof extensionType !== 'string' || extensionType.toLowerCase() !== policy.extensionType.toLowerCase()) {
    throw new Error(`Unexpected Agent Sandbox extension identity (${name ?? 'unknown'}, ${extensionType ?? 'unknown'}).`);
  }
  if (provisioningState !== 'Succeeded') {
    throw new Error(`Microsoft.AgentSandbox extension provisioningState is "${provisioningState ?? 'unknown'}", expected "Succeeded".`);
  }
  const effectiveVersion = currentVersion ?? version;
  const parsedVersion = parseVersionParts(effectiveVersion, 3);
  if (!isVersionAtLeast(parsedVersion, MIN_EXTENSION_VERSION)) {
    throw new Error(`Microsoft.AgentSandbox version "${effectiveVersion ?? 'unknown'}" must be 1.0.7 or later.`);
  }
  if (version && currentVersion && String(version).trim() !== String(currentVersion).trim()) {
    throw new Error(`Microsoft.AgentSandbox currentVersion "${currentVersion}" differs from version "${version}".`);
  }
  if (policy.kataProfile === 'kata-v1-test-exception') {
    if (String(effectiveVersion).trim() !== KATA_V1_VERSION) {
      throw new Error(`Target ${KATA_V1_TARGET} Kata v1 opt-in requires extension version ${KATA_V1_VERSION}, got "${effectiveVersion}".`);
    }
    if (autoUpgradeMinorVersion !== false ||
        (autoUpgradeMode !== undefined && String(autoUpgradeMode).toLowerCase() !== 'none')) {
      throw new Error(`Target ${KATA_V1_TARGET} Kata v1 opt-in requires automatic minor upgrades disabled.`);
    }
  }
  return {
    extensionName: name,
    extensionType: EXTENSION_TYPE,
    version: String(effectiveVersion).trim(),
    autoUpgradeMinorVersion: Boolean(autoUpgradeMinorVersion),
    ...(autoUpgradeMode !== undefined ? { autoUpgradeMode: String(autoUpgradeMode).toLowerCase() } : {}),
    provisioningState,
  };
}

function findMatchingExtensions(extensions, policy) {
  if (!Array.isArray(extensions)) {
    throw new Error('Azure k8s-extension list returned malformed JSON.');
  }
  return extensions.filter(ext => {
    const extName = String(ext?.name ?? '').toLowerCase();
    const extType = String(readExtensionField(ext, 'extensionType') ?? '').toLowerCase();
    return extName === policy.extensionName.toLowerCase() || extType === policy.extensionType.toLowerCase();
  });
}

function isAgentSandboxControllerDeployment(deployment) {
  const name = String(deployment?.metadata?.name ?? '').toLowerCase();
  const labels = deployment?.metadata?.labels ?? {};
  const appName = String(labels['app.kubernetes.io/name'] ?? '').toLowerCase();
  const app = String(labels.app ?? '').toLowerCase();
  return name === 'agent-sandbox-controller' || name === 'agent-sandbox' ||
    appName === 'agent-sandbox' || app === 'agent-sandbox-controller';
}

function isExtensionManagedDeployment(deployment) {
  const labels = deployment?.metadata?.labels ?? {};
  const annotations = deployment?.metadata?.annotations ?? {};
  return Boolean(
    labels['meta.helm.sh/release-name'] ||
    annotations['meta.helm.sh/release-name'] ||
    String(labels['app.kubernetes.io/managed-by'] ?? '').toLowerCase() === 'helm' ||
    Object.keys(labels).some(key => key.startsWith('aks.azure.com/') || key.includes('azure-extensions')) ||
    Object.keys(annotations).some(key => key.startsWith('aks.azure.com/') || key.includes('azure-extensions')),
  );
}

function assertKubernetesApiServer(baseArgs, execKubectl, { resourceGroup, fqdn }) {
  const result = execKubectl([
    ...baseArgs, 'config', 'view', '--minify', '--output', 'jsonpath={.clusters[0].cluster.server}',
  ], { check: false, timeout: COMMAND_TIMEOUT_MS });
  if (result.status !== 0) {
    throw new Error(`Could not inspect kubeconfig API server: ${redact(result.stderr || result.stdout)}`);
  }
  let actualOrigin;
  try {
    actualOrigin = new URL(result.stdout.trim()).origin.toLowerCase();
  } catch {
    throw new Error('Kubeconfig did not expose a valid Kubernetes API server URL.');
  }
  const expectedOrigin = `https://${fqdn}`;
  const expectedOriginWithPort = `https://${fqdn}:443`;
  if (actualOrigin !== expectedOrigin && actualOrigin !== expectedOriginWithPort) {
    throw new Error('Kubeconfig API server does not match the approved AKS cluster FQDN.');
  }
  const targetApiServer = installTarget(resourceGroup)?.aksApiServer;
  if (targetApiServer && new URL(targetApiServer).origin.toLowerCase() !== actualOrigin) {
    throw new Error('Kubeconfig API server does not match the registered target API server.');
  }
}

function readRuntimeClassAndReadyNodes(baseArgs, execKubectl, policy) {
  const { runtimeClassName, runtimeHandler, requiredNodeLabel } = policy;
  const rcResult = execKubectl([
    ...baseArgs, 'get', 'runtimeclass', runtimeClassName, '--ignore-not-found=true', '-o', 'json',
  ], { check: false, timeout: COMMAND_TIMEOUT_MS });
  if (rcResult.status !== 0) {
    throw new Error(`Could not read RuntimeClass/${runtimeClassName}: ${redact(rcResult.stderr || rcResult.stdout)}`);
  }
  if (!rcResult.stdout.trim()) {
    throw new Error(`RuntimeClass/${runtimeClassName} is missing.`);
  }
  let runtimeClass;
  try {
    runtimeClass = JSON.parse(rcResult.stdout);
  } catch {
    throw new Error(`RuntimeClass/${runtimeClassName} returned malformed JSON.`);
  }
  if (runtimeClass?.metadata?.name !== runtimeClassName) {
    throw new Error(`RuntimeClass readback did not match "${runtimeClassName}".`);
  }
  if (runtimeClass?.handler !== runtimeHandler) {
    throw new Error(
      `RuntimeClass/${runtimeClassName} handler is "${runtimeClass?.handler ?? 'unknown'}", expected "${runtimeHandler}".`,
    );
  }
  const nodeSelector = runtimeClass?.scheduling?.nodeSelector;
  if (!nodeSelector || typeof nodeSelector !== 'object' || Array.isArray(nodeSelector) ||
      nodeSelector[requiredNodeLabel] !== 'true') {
    throw new Error(
      `RuntimeClass/${runtimeClassName} must select nodes with ${requiredNodeLabel}=true.`,
    );
  }
  const selector = Object.entries(nodeSelector).map(([key, value]) => `${key}=${value}`).join(',');
  const nodesResult = execKubectl([
    ...baseArgs, 'get', 'nodes', '--selector', selector, '-o', 'json',
  ], { check: false, timeout: COMMAND_TIMEOUT_MS });
  const nodeList = parseJsonResult(nodesResult, `Node lookup for RuntimeClass/${runtimeClassName}`);
  const items = Array.isArray(nodeList?.items) ? nodeList.items : [];
  const readyNodes = items.filter(node =>
    node?.metadata?.labels?.[requiredNodeLabel] === 'true' &&
    node?.spec?.unschedulable !== true &&
    Array.isArray(node?.status?.conditions) &&
    node.status.conditions.some(condition => condition.type === 'Ready' && condition.status === 'True'));
  if (readyNodes.length === 0) {
    throw new Error(`No Ready, schedulable node matches RuntimeClass/${runtimeClassName} (${selector}).`);
  }
  return readyNodes.length;
}

function pickAllowlistedEntries(record, predicate) {
  if (!record || typeof record !== 'object' || Array.isArray(record)) return {};
  return Object.fromEntries(Object.entries(record).filter(([key]) => predicate(key)));
}

function isDeploymentLabelKey(key) {
  return key === 'app.kubernetes.io/name' ||
    key === 'app' ||
    key === 'meta.helm.sh/release-name' ||
    key === 'app.kubernetes.io/managed-by' ||
    key.startsWith('aks.azure.com/') ||
    key.includes('azure-extensions');
}

function isDeploymentAnnotationKey(key) {
  return key === 'meta.helm.sh/release-name' ||
    key.startsWith('aks.azure.com/') ||
    key.includes('azure-extensions');
}

export function projectDeploymentList(list) {
  const items = Array.isArray(list?.items) ? list.items : [];
  return {
    items: items.map(deployment => {
      const projected = {
        metadata: {
          name: deployment?.metadata?.name,
          labels: pickAllowlistedEntries(deployment?.metadata?.labels, isDeploymentLabelKey),
          annotations: pickAllowlistedEntries(deployment?.metadata?.annotations, isDeploymentAnnotationKey),
        },
      };
      if (isAgentSandboxControllerDeployment(projected)) {
        projected.spec = {
          replicas: deployment?.spec?.replicas,
          selector: {
            matchLabels: deployment?.spec?.selector?.matchLabels &&
              typeof deployment.spec.selector.matchLabels === 'object'
              ? deployment.spec.selector.matchLabels
              : {},
          },
        };
        projected.status = {
          readyReplicas: deployment?.status?.readyReplicas,
          availableReplicas: deployment?.status?.availableReplicas,
        };
      }
      return projected;
    }),
  };
}

export function projectPodList(list) {
  const items = Array.isArray(list?.items) ? list.items : [];
  return {
    items: items.map(pod => ({
      metadata: {
        name: pod?.metadata?.name,
        labels: pod?.metadata?.labels && typeof pod.metadata.labels === 'object' ? pod.metadata.labels : {},
      },
      status: {
        phase: pod?.status?.phase,
        conditions: Array.isArray(pod?.status?.conditions)
          ? pod.status.conditions.map(condition => ({ type: condition?.type, status: condition?.status }))
          : [],
      },
    })),
  };
}

function readControllerDeployments(baseArgs, execKubectl) {
  const managed = [];
  const unmanaged = [];
  for (const namespace of CONTROLLER_NAMESPACES) {
    const result = execKubectl([
      ...baseArgs, 'get', 'deployments', '--namespace', namespace, '-o', 'json',
    ], {
      check: false,
      timeout: COMMAND_TIMEOUT_MS,
      projectJson: projectDeploymentList,
      preserveProjectedJson: true,
    });
    const list = parseJsonResult(result, `Deployment lookup in namespace ${namespace}`);
    const items = Array.isArray(list?.items) ? list.items : [];
    for (const deployment of items) {
      if (!isAgentSandboxControllerDeployment(deployment)) continue;
      const entry = { namespace, deployment };
      if (isExtensionManagedDeployment(deployment)) managed.push(entry);
      else unmanaged.push(entry);
    }
  }
  return { managed, unmanaged };
}

function readSandboxCrds(baseArgs, execKubectl) {
  const existing = [];
  const missing = [];
  const unestablished = [];
  for (const crdName of SANDBOX_CRDS) {
    const result = execKubectl([
      ...baseArgs, 'get', 'crd', crdName, '--ignore-not-found=true', '-o', 'json',
    ], { check: false, timeout: COMMAND_TIMEOUT_MS });
    if (result.status !== 0) {
      throw new Error(`Could not read CRD/${crdName}: ${redact(result.stderr || result.stdout)}`);
    }
    if (!result.stdout.trim()) {
      missing.push(crdName);
      continue;
    }
    let crd;
    try {
      crd = JSON.parse(result.stdout);
    } catch {
      throw new Error(`CRD/${crdName} returned malformed JSON.`);
    }
    existing.push(crdName);
    const established = Array.isArray(crd?.status?.conditions) &&
      crd.status.conditions.some(condition => condition.type === 'Established' && condition.status === 'True');
    if (!established) unestablished.push(crdName);
  }
  return { existing, missing, unestablished };
}

function assertControllerReady(baseArgs, execKubectl, managedDeployments) {
  if (managedDeployments.length !== 1) {
    throw new Error(
      `Expected one Azure-managed Agent Sandbox controller deployment, found ${managedDeployments.length}.`,
    );
  }
  const { namespace, deployment } = managedDeployments[0];
  const name = deployment?.metadata?.name;
  const desired = deployment?.spec?.replicas ?? 1;
  const ready = deployment?.status?.readyReplicas ?? 0;
  const available = deployment?.status?.availableReplicas ?? 0;
  if (desired < 1 || ready < desired || available < 1) {
    throw new Error(`Agent Sandbox controller deployment ${namespace}/${name} is not ready (${ready}/${desired} ready).`);
  }
  const podsResult = execKubectl([
    ...baseArgs, 'get', 'pods', '--namespace', namespace, '-o', 'json',
  ], {
    check: false,
    timeout: COMMAND_TIMEOUT_MS,
    projectJson: projectPodList,
    preserveProjectedJson: true,
  });
  const podList = parseJsonResult(podsResult, `Pod lookup in namespace ${namespace}`);
  const pods = Array.isArray(podList?.items) ? podList.items : [];
  const selectorLabels = Object.entries(deployment?.spec?.selector?.matchLabels ?? {});
  const ownedReadyPods = pods.filter(pod => {
    const labels = pod?.metadata?.labels ?? {};
    const matchesSelector = selectorLabels.length > 0 &&
      selectorLabels.every(([key, value]) => labels[key] === value);
    const isReady = pod?.status?.phase === 'Running' &&
      Array.isArray(pod?.status?.conditions) &&
      pod.status.conditions.some(condition => condition.type === 'Ready' && condition.status === 'True');
    return matchesSelector && isReady;
  });
  if (ownedReadyPods.length < 1) {
    throw new Error(`Agent Sandbox controller deployment ${namespace}/${name} has no Ready pod.`);
  }
  return `${namespace}/${name}`;
}

/**
 * Installs or reuses the Azure-managed Microsoft.AgentSandbox extension on an approved AKS cluster.
 */
export function installAgentSandboxExtension({
  resourceGroup,
  subscriptionId,
  clusterName = `${resourceGroup}-aks`,
  execAz = runAz,
  execKubelogin = (args, options) => run('kubelogin', args, options),
  execKubectl = (args, options) => run('kubectl', args, options),
}) {
  const policy = resolveAgentSandboxExtensionPolicy(resourceGroup);
  const cluster = parseJsonResult(
    execAz(['aks', 'show', '--resource-group', resourceGroup, '--name', clusterName, '-o', 'json'], { check: false }),
    'AKS cluster lookup',
  );
  const { kubernetesVersion, fqdn } = assertValidCluster(cluster, { resourceGroup, subscriptionId, clusterName });

  const listResult = execAz([
    'k8s-extension', 'list',
    '--cluster-type', 'managedClusters',
    '--cluster-name', clusterName,
    '--resource-group', resourceGroup,
    '-o', 'json',
  ], { check: false });
  const extensions = parseJsonResult(listResult, 'Azure k8s-extension list');
  const matching = findMatchingExtensions(extensions, policy);
  if (matching.length > 1) {
    throw new Error('Multiple Agent Sandbox or conflicting extensions exist on the cluster.');
  }
  const existingExtension = matching[0] ?? null;
  if (existingExtension) {
    assertValidExtensionState(existingExtension, policy);
  }

  let readyNodeCount = 0;
  withP0UserKubeconfig({ resourceGroup, subscriptionId, clusterName }, baseArgs => {
    assertKubernetesApiServer(baseArgs, execKubectl, { resourceGroup, fqdn });
    readyNodeCount = readRuntimeClassAndReadyNodes(baseArgs, execKubectl, policy);
    const { managed, unmanaged } = readControllerDeployments(baseArgs, execKubectl);
    if (unmanaged.length > 0) {
      throw new Error(
        'An upstream or legacy Agent Sandbox controller already owns the cluster. ' +
        'Pause Sandbox writers and remove only the conflicting controller objects while keeping the ' +
        'Sandbox API definitions, workspace storage share, and agentweaver namespace; the installer does not auto-uninstall.',
      );
    }
    if (!existingExtension && managed.length > 0) {
      throw new Error(
        'An existing Agent Sandbox controller deployment is present without Microsoft.AgentSandbox. ' +
        'Refusing mixed ownership.',
      );
    }
    const crds = readSandboxCrds(baseArgs, execKubectl);
    if (!existingExtension && crds.unestablished.length > 0) {
      throw new Error(
        `Retained Agent Sandbox CRDs are not Established (${crds.unestablished.join(', ')}). ` +
        'Refusing install on unestablished API definitions.',
      );
    }
  }, {
    execAz,
    execKubelogin,
    execKubectl,
    requiredPermissions: REQUIRED_PERMISSIONS,
    permissionContext: 'Agent Sandbox extension preflight',
  });

  let action;
  if (!existingExtension) {
    const createResult = execAz(buildAgentSandboxExtensionCreateArgs({ resourceGroup, clusterName, policy }), {
      check: false,
    });
    parseJsonResult(createResult, 'Azure Microsoft.AgentSandbox extension create');
    action = 'installed';
  } else {
    action = 'reused';
  }

  const showResult = execAz([
    'k8s-extension', 'show',
    '--cluster-type', 'managedClusters',
    '--cluster-name', clusterName,
    '--resource-group', resourceGroup,
    '--name', policy.extensionName,
    '-o', 'json',
  ], { check: false });
  const verifiedExtension = assertValidExtensionState(
    parseJsonResult(showResult, 'Azure Microsoft.AgentSandbox extension readback'),
    policy,
  );

  let controllerDeployment;
  withP0UserKubeconfig({ resourceGroup, subscriptionId, clusterName }, baseArgs => {
    assertKubernetesApiServer(baseArgs, execKubectl, { resourceGroup, fqdn });
    const { managed, unmanaged } = readControllerDeployments(baseArgs, execKubectl);
    if (unmanaged.length > 0) {
      throw new Error('Detected unmanaged Agent Sandbox controller alongside Microsoft.AgentSandbox.');
    }
    controllerDeployment = assertControllerReady(baseArgs, execKubectl, managed);
    const crds = readSandboxCrds(baseArgs, execKubectl);
    if (crds.missing.length > 0 || crds.unestablished.length > 0) {
      const problems = [
        ...crds.missing.map(name => `${name} (missing)`),
        ...crds.unestablished.map(name => `${name} (not Established)`),
      ];
      throw new Error(`Required Agent Sandbox CRDs are not ready: ${problems.join(', ')}.`);
    }
  }, {
    execAz,
    execKubelogin,
    execKubectl,
    requiredPermissions: REQUIRED_PERMISSIONS,
    permissionContext: 'Agent Sandbox extension verification',
  });

  return {
    action,
    ...verifiedExtension,
    kataProfile: policy.kataProfile,
    runtimeClassName: policy.runtimeClassName,
    kubernetesVersion,
    readyNodeCount,
    controllerDeployment,
    sandboxApis: [...SANDBOX_CRDS],
  };
}
