import { createHash } from 'node:crypto';

export const LOGICAL_AGENTHOST_RUNTIME_CONFIG = 'agenthost-runtime-v1';
export const AGENTHOST_CONFIG_MAP_REVISION_NAME = /^agenthost-runtime-v1-([a-f0-9]{32})\.([a-f0-9]{32})$/;
export const AGENTHOST_CONFIG_MAP_SETTING = 'Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName';
const RESTORE_REPLICAS_ANNOTATION = 'agentweaver.io/local-deploy-restore-replicas';

export const REPLACEABLE_IMMUTABLE_RUNTIME_CONFIG_MAPS = new Set([
  'environment-runtime-config',
  'projects-config-runtime-config',
  'gateway-runtime-config',
  'orchestrator-runtime-config',
]);

export const IMMUTABLE_RUNTIME_CONFIG_MAP_ROLLOUT_DEPLOYMENTS = new Map([
  ['environment-runtime-config', ['environment']],
  ['projects-config-runtime-config', ['projects-config']],
  ['gateway-runtime-config', ['gateway']],
  ['orchestrator-runtime-config', ['orchestrator']],
]);

export const IMMUTABLE_RUNTIME_CONFIG_MAP_ROLLOUT_DEPLOYMENT_NAMES = new Set(
  [...IMMUTABLE_RUNTIME_CONFIG_MAP_ROLLOUT_DEPLOYMENTS.values()].flat(),
);

const replacementIdentity = new WeakMap();

function configMapDataDigest(data) {
  const entries = Object.entries(data ?? {}).sort(([left], [right]) => left.localeCompare(right));
  return createHash('sha256').update(JSON.stringify(entries)).digest('hex');
}

export function projectRuntimeConfigMap(resource) {
  return {
    kind: resource.kind,
    name: resource.metadata?.name,
    namespace: resource.metadata?.namespace,
    uid: resource.metadata?.uid,
    resourceVersion: resource.metadata?.resourceVersion,
    immutable: resource.immutable,
    dataDigest: configMapDataDigest(resource.data),
    binaryDataDigest: configMapDataDigest(resource.binaryData),
  };
}

function reject(message, fail) {
  if (fail) fail(message);
  throw new Error(message);
}

export function findImmutableRuntimeConfigMapReplacements(installationManifest, namespace, {
  root, run, fail, replaceableNames = REPLACEABLE_IMMUTABLE_RUNTIME_CONFIG_MAPS,
}) {
  const replacements = [];
  const unapprovedChanges = [];
  const allowedReplacements = new Set(replaceableNames);
  const desiredMaps = installationManifest.items.filter(resource =>
    resource.kind === 'ConfigMap' && resource.immutable === true);

  for (const name of allowedReplacements) {
    const desired = desiredMaps.find(resource => resource.metadata?.name === name);
    if (!desired || desired.metadata?.namespace !== namespace) {
      reject(`source bundle must include immutable ConfigMap/${name} in namespace ${namespace}`, fail);
    }
  }

  // Compare every immutable source map so the replacement allow-list cannot hide an unapproved change.
  for (const desired of desiredMaps) {
    const name = desired.metadata?.name;
    if (typeof name !== 'string' || desired.metadata?.namespace !== namespace) {
      reject(`source bundle contains an immutable ConfigMap outside namespace ${namespace}`, fail);
    }
    const currentName = run('kubectl', [
      'get', 'configmap', name, '--namespace', namespace, '--ignore-not-found', '--output=name',
    ], { cwd: root });
    if (!currentName) continue;
    if (currentName !== `configmap/${name}`) {
      reject(`live ConfigMap lookup returned an unexpected resource for ${name}`, fail);
    }
    const currentText = run('kubectl', [
      'get', 'configmap', name, '--namespace', namespace, '--output=json',
    ], {
      cwd: root,
      projectJson: projectRuntimeConfigMap,
      preserveProjectedJson: true,
    });
    let current;
    try {
      current = JSON.parse(currentText);
    } catch (error) {
      reject(`ConfigMap/${name} projection is not valid JSON: ${error.message}`, fail);
    }
    if (current.kind !== 'ConfigMap' || current.name !== name || current.namespace !== namespace ||
        typeof current.dataDigest !== 'string' || typeof current.binaryDataDigest !== 'string') {
      reject(`live ConfigMap/${name} does not match its explicitly managed namespace and name`, fail);
    }
    if (current.immutable !== true) {
      reject(`live ConfigMap/${name} is not immutable as required by the source bundle`, fail);
    }
    const desiredProjection = projectRuntimeConfigMap(desired);
    if (current.dataDigest === desiredProjection.dataDigest &&
        current.binaryDataDigest === desiredProjection.binaryDataDigest) continue;
    if (!allowedReplacements.has(name)) {
      unapprovedChanges.push(name);
      continue;
    }
    replacementIdentity.set(desired, { uid: current.uid, resourceVersion: current.resourceVersion });
    replacements.push(desired);
  }
  if (unapprovedChanges.length > 0) {
    const changedNames = [...replacements.map(resource => resource.metadata.name), ...unapprovedChanges];
    reject(
      `changed immutable ConfigMaps: ${changedNames.join(', ')}. ` +
        `Not eligible for guarded replacement: ${unapprovedChanges.join(', ')}. ` +
        'Follow the reviewed maintenance procedure in ' +
        'docs/reference/runtime-configuration.md#update-an-immutable-configmap.',
      fail,
    );
  }
  return replacements;
}

export function verifyImmutableRuntimeConfigMapReplacementPermissions(replacements, namespace, {
  root, run, fail,
}) {
  for (const { metadata } of replacements) {
    const name = metadata.name;
    // Check create before delete because replacement removes the old object first.
    for (const [verb, resource] of [
      ['get', `configmaps/${name}`],
      ['create', 'configmaps'],
      ['delete', `configmaps/${name}`],
    ]) {
      const allowed = run('kubectl', [
        'auth', 'can-i', verb, resource, '--namespace', namespace,
      ], { cwd: root }).trim().toLowerCase();
      if (allowed !== 'yes') {
        reject(`Kubernetes authorization must allow ${verb} ${resource} in namespace ${namespace} ` +
          `before replacing ConfigMap/${name}`, fail);
      }
    }
  }
}

export function replaceImmutableRuntimeConfigMaps(replacements, namespace, { root, run, fail }) {
  for (const resource of replacements) {
    const name = resource.metadata?.name;
    const identity = replacementIdentity.get(resource);
    if (typeof name !== 'string' || resource.metadata?.namespace !== namespace ||
        typeof identity?.uid !== 'string' || !identity.uid ||
        typeof identity.resourceVersion !== 'string' || !identity.resourceVersion) {
      reject('immutable ConfigMap replacement is missing its exact source object or live identity', fail);
    }
    // Bind deletion to the live object observed during planning so a concurrent change cannot be removed.
    // `kubectl delete` has no preconditions flag, so send a raw DELETE whose DeleteOptions body
    // carries the uid and resourceVersion; the API server rejects the delete if either changed.
    const deletePath = `/api/v1/namespaces/${encodeURIComponent(namespace)}` +
      `/configmaps/${encodeURIComponent(name)}`;
    run('kubectl', ['delete', '--raw', deletePath, '--filename', '-'], {
      cwd: root,
      input: JSON.stringify({
        kind: 'DeleteOptions',
        apiVersion: 'v1',
        preconditions: { uid: identity.uid, resourceVersion: identity.resourceVersion },
      }),
    });
    run('kubectl', ['create', '--filename', '-', '--namespace', namespace], {
      cwd: root, input: JSON.stringify(resource),
    });
    const readback = run('kubectl', [
      'get', 'configmap', name, '--namespace', namespace, '--output=json',
    ], {
      cwd: root,
      projectJson: projectRuntimeConfigMap,
      preserveProjectedJson: true,
    });
    let actual;
    try {
      actual = JSON.parse(readback);
    } catch (error) {
      reject(`replacement ConfigMap/${name} readback is not valid JSON: ${error.message}`, fail);
    }
    const expected = projectRuntimeConfigMap(resource);
    if (actual.kind !== 'ConfigMap' || actual.name !== name || actual.namespace !== namespace ||
        actual.immutable !== true || actual.dataDigest !== expected.dataDigest ||
        actual.binaryDataDigest !== expected.binaryDataDigest) {
      reject(`replacement ConfigMap/${name} does not match the source-owned data`, fail);
    }
  }
}

export function verifyImmutableRuntimeConfigMap(resource, namespace, { root, run, fail }) {
  const name = resource.metadata?.name;
  const readback = run('kubectl', [
    'get', 'configmap', name, '--namespace', namespace, '--output=json',
  ], {
    cwd: root,
    projectJson: projectRuntimeConfigMap,
    preserveProjectedJson: true,
  });
  let actual;
  try {
    actual = JSON.parse(readback);
  } catch (error) {
    reject(`ConfigMap/${name} readback is not valid JSON: ${error.message}`, fail);
  }
  const expected = projectRuntimeConfigMap(resource);
  if (actual.kind !== 'ConfigMap' || actual.name !== name || actual.namespace !== namespace ||
      actual.immutable !== true || actual.dataDigest !== expected.dataDigest ||
      actual.binaryDataDigest !== expected.binaryDataDigest) {
    reject(`ConfigMap/${name} does not match the source-owned data`, fail);
  }
}

export function isAgentHostRuntimeConfigMapName(name) {
  return name === LOGICAL_AGENTHOST_RUNTIME_CONFIG || AGENTHOST_CONFIG_MAP_REVISION_NAME.test(name ?? '');
}

function sortedConfigMapEntries(entries, label, fail) {
  if (entries === undefined) return [];
  if (entries === null || typeof entries !== 'object' || Array.isArray(entries)) {
    reject(`ConfigMap ${label} must be a string map.`, fail);
  }
  const pairs = [];
  for (const [key, value] of Object.entries(entries)) {
    if (typeof value !== 'string') {
      reject(`ConfigMap ${label}[${key}] must be a string.`, fail);
    }
    pairs.push([key, value]);
  }
  return pairs.sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0));
}

export function agentHostRuntimeConfigMapDigest(resource, fail) {
  const payload = [
    sortedConfigMapEntries(resource?.data, 'data', fail),
    sortedConfigMapEntries(resource?.binaryData, 'binaryData', fail),
  ];
  return createHash('sha256').update(JSON.stringify(payload), 'utf8').digest('hex');
}

export function agentHostRuntimeConfigMapName(resource, fail) {
  const digest = agentHostRuntimeConfigMapDigest(resource, fail);
  return `${LOGICAL_AGENTHOST_RUNTIME_CONFIG}-${digest.slice(0, 32)}.${digest.slice(32)}`;
}

export function finalizeAgentHostRuntimeConfigMap(resources, { namespace = 'agentweaver', fail } = {}) {
  const matches = resources.filter(resource =>
    resource?.kind === 'ConfigMap' && resource.metadata?.name === LOGICAL_AGENTHOST_RUNTIME_CONFIG);
  if (matches.length !== 1) {
    reject(`Kustomize must render exactly one ConfigMap/${LOGICAL_AGENTHOST_RUNTIME_CONFIG}.`, fail);
  }
  const agentHostMap = matches[0];
  if (agentHostMap.metadata?.namespace !== namespace || agentHostMap.immutable !== true) {
    reject(`ConfigMap/${LOGICAL_AGENTHOST_RUNTIME_CONFIG} must be immutable in namespace ${namespace}.`, fail);
  }
  const rawSettings = agentHostMap.data?.['appsettings.json'];
  if (typeof rawSettings !== 'string') {
    reject(`ConfigMap/${LOGICAL_AGENTHOST_RUNTIME_CONFIG} must contain appsettings.json.`, fail);
  }
  let parsedSettings;
  try {
    parsedSettings = JSON.parse(rawSettings);
  } catch {
    reject(`ConfigMap/${LOGICAL_AGENTHOST_RUNTIME_CONFIG} must contain valid appsettings.json.`, fail);
  }
  if (!parsedSettings || typeof parsedSettings !== 'object' || Array.isArray(parsedSettings)) {
    reject(`ConfigMap/${LOGICAL_AGENTHOST_RUNTIME_CONFIG} appsettings.json must be a JSON object.`, fail);
  }

  const revisionName = agentHostRuntimeConfigMapName(agentHostMap, fail);
  agentHostMap.metadata.name = revisionName;

  const envDeployment = resources.find(resource =>
    resource?.kind === 'Deployment' && resource.metadata?.name === 'environment' &&
    resource.metadata?.namespace === namespace);
  const envContainer = envDeployment?.spec?.template?.spec?.containers?.find(c => c?.name === 'environment');
  if (!envContainer) {
    reject('Kustomize must render the Environment container to set the AgentHost ConfigMap revision.', fail);
  }
  const existingEntries = (envContainer.env ?? []).filter(entry => entry?.name === AGENTHOST_CONFIG_MAP_SETTING);
  if (existingEntries.length > 1) {
    reject(`Kustomize rendered duplicate Environment setting ${AGENTHOST_CONFIG_MAP_SETTING}.`, fail);
  }
  const updatedEntry = {
    ...(existingEntries[0] ?? {}),
    name: AGENTHOST_CONFIG_MAP_SETTING,
    value: revisionName,
  };
  delete updatedEntry.valueFrom;
  envContainer.env = [
    ...(envContainer.env ?? []).filter(entry => entry?.name !== AGENTHOST_CONFIG_MAP_SETTING),
    updatedEntry,
  ];

  const envConfigMap = resources.find(resource =>
    resource?.kind === 'ConfigMap' && resource.metadata?.name === 'environment-runtime-config' &&
    resource.metadata?.namespace === namespace);
  if (envConfigMap?.data && Object.hasOwn(envConfigMap.data, AGENTHOST_CONFIG_MAP_SETTING)) {
    delete envConfigMap.data[AGENTHOST_CONFIG_MAP_SETTING];
  }

  return { configMap: agentHostMap, revisionName };
}

function readLiveAgentHostMap(exec, context, root, namespace, name, fail) {
  const result = exec('kubectl', [
    'get', 'configmap', name, '--ignore-not-found=true', '--output=json',
    '--context', context, '--namespace', namespace,
  ], { check: false, cwd: root });
  if (result.status !== 0) {
    reject(`Could not read ConfigMap/${name}: ${(result.stderr || result.stdout || `exit ${result.status}`).trim()}`, fail);
  }
  const text = typeof result.stdout === 'string' ? result.stdout.trim() : '';
  if (!text) return undefined;
  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch (error) {
    reject(`Kubernetes returned invalid JSON for ConfigMap/${name}: ${error.message}`, fail);
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed) ||
      parsed.kind !== 'ConfigMap' || parsed.metadata?.name !== name ||
      parsed.metadata?.namespace !== namespace) {
    reject(`Live ConfigMap/${name} does not match its expected namespace and name.`, fail);
  }
  if (parsed.immutable !== true) {
    reject(`Live ConfigMap/${name} is not immutable as required by the source bundle.`, fail);
  }
  return parsed;
}

export function ensureDesiredAgentHostRuntimeConfigMap(resource, namespace, {
  exec, context, root, fail, readOnly = false,
}) {
  const name = resource?.metadata?.name;
  if (typeof name !== 'string' || !AGENTHOST_CONFIG_MAP_REVISION_NAME.test(name) ||
      resource?.kind !== 'ConfigMap' || resource?.metadata?.namespace !== namespace ||
      resource?.immutable !== true) {
    reject(`Desired AgentHost ConfigMap must be immutable with a valid revision name in namespace ${namespace}.`, fail);
  }
  const expectedDigest = agentHostRuntimeConfigMapDigest(resource, fail);
  if (agentHostRuntimeConfigMapName(resource, fail) !== name) {
    reject(`Desired AgentHost ConfigMap/${name} does not match its content digest.`, fail);
  }

  const assertMatches = (actual) => {
    const actualDigest = agentHostRuntimeConfigMapDigest(actual, fail);
    if (actualDigest !== expectedDigest) {
      reject(`ConfigMap/${name} already exists in namespace ${namespace} with differing data.`, fail);
    }
    return actual;
  };

  const existing = readLiveAgentHostMap(exec, context, root, namespace, name, fail);
  if (existing) {
    return assertMatches(existing);
  }
  if (readOnly) {
    reject(`ConfigMap/${name} is absent in namespace ${namespace} and cannot be created during a read-only handoff.`, fail);
  }

  const created = exec('kubectl', [
    'create', '--filename', '-', '--context', context, '--namespace', namespace,
  ], { check: false, cwd: root, input: JSON.stringify(resource) });
  if (created.status !== 0) {
    const diagnostic = (created.stderr || created.stdout || `exit ${created.status}`).trim();
    if (!/already\s*exists/i.test(diagnostic)) {
      reject(`Could not create ConfigMap/${name}: ${diagnostic}`, fail);
    }
  }
  const readback = readLiveAgentHostMap(exec, context, root, namespace, name, fail);
  if (!readback) {
    reject(`ConfigMap/${name} could not be read back after creation.`, fail);
  }
  return assertMatches(readback);
}

function sameEnvironmentConfigData(left, right) {
  if (!left || !right || left.immutable !== true || right.immutable !== true) return false;
  return agentHostRuntimeConfigMapDigest(left) === agentHostRuntimeConfigMapDigest(right);
}

export function resolveActiveAgentHostConfigMap({
  exec, context, root, namespace = 'agentweaver', liveEnvironmentDeployment, liveEnvironmentConfig,
  desiredEnvironmentConfig, allowFirstInstallReplay = false, fail,
}) {
  if (!liveEnvironmentDeployment && !liveEnvironmentConfig) {
    return undefined;
  }
  let activeName;
  if (liveEnvironmentDeployment) {
    const containers = liveEnvironmentDeployment.spec?.template?.spec?.containers ?? [];
    const envContainer = containers.find(c => c?.name === 'environment') ?? containers[0];
    const matches = (envContainer?.env ?? []).filter(entry => entry?.name === AGENTHOST_CONFIG_MAP_SETTING);
    if (matches.length > 1) {
      reject(`Live Deployment/environment has duplicate ${AGENTHOST_CONFIG_MAP_SETTING} entries.`, fail);
    }
    if (matches.length === 1) {
      const entry = matches[0];
      if (entry.valueFrom !== undefined || typeof entry.value !== 'string' || !entry.value.trim()) {
        reject(`Live Deployment/environment has a malformed ${AGENTHOST_CONFIG_MAP_SETTING} setting.`, fail);
      }
      activeName = entry.value;
    } else if (liveEnvironmentConfig && Object.hasOwn(liveEnvironmentConfig.data ?? {}, AGENTHOST_CONFIG_MAP_SETTING)) {
      activeName = liveEnvironmentConfig.data[AGENTHOST_CONFIG_MAP_SETTING];
      if (typeof activeName !== 'string' || !activeName.trim()) {
        reject(`Live ConfigMap/environment-runtime-config has a malformed ${AGENTHOST_CONFIG_MAP_SETTING}.`, fail);
      }
    } else if (liveEnvironmentDeployment.spec?.replicas === 0 &&
        liveEnvironmentDeployment.metadata?.annotations?.[RESTORE_REPLICAS_ANNOTATION] !== undefined &&
        (!liveEnvironmentConfig ||
          (desiredEnvironmentConfig && sameEnvironmentConfigData(liveEnvironmentConfig, desiredEnvironmentConfig)))) {
      activeName = LOGICAL_AGENTHOST_RUNTIME_CONFIG;
    } else if (liveEnvironmentConfig) {
      reject(`Live ConfigMap/environment-runtime-config is missing ${AGENTHOST_CONFIG_MAP_SETTING}.`, fail);
    } else {
      reject(`Live ConfigMap/environment-runtime-config is missing on an established installation.`, fail);
    }
  } else if (Object.hasOwn(liveEnvironmentConfig.data ?? {}, AGENTHOST_CONFIG_MAP_SETTING)) {
    activeName = liveEnvironmentConfig.data[AGENTHOST_CONFIG_MAP_SETTING];
    if (typeof activeName !== 'string' || !activeName.trim()) {
      reject(`Live ConfigMap/environment-runtime-config is missing ${AGENTHOST_CONFIG_MAP_SETTING}.`, fail);
    }
  } else if (allowFirstInstallReplay && desiredEnvironmentConfig &&
      sameEnvironmentConfigData(liveEnvironmentConfig, desiredEnvironmentConfig)) {
    return undefined;
  } else {
    reject(`Live ConfigMap/environment-runtime-config is missing ${AGENTHOST_CONFIG_MAP_SETTING}.`, fail);
  }

  if (!isAgentHostRuntimeConfigMapName(activeName)) {
    reject(`Active AgentHost ConfigMap reference "${activeName}" is malformed.`, fail);
  }
  const activeMap = readLiveAgentHostMap(exec, context, root, namespace, activeName, fail);
  if (!activeMap) {
    reject(`Active AgentHost ConfigMap/${activeName} is missing on an established installation.`, fail);
  }
  if (AGENTHOST_CONFIG_MAP_REVISION_NAME.test(activeName)) {
    const expectedName = agentHostRuntimeConfigMapName(activeMap, fail);
    if (expectedName !== activeName) {
      reject(`Active AgentHost ConfigMap/${activeName} does not match its content hash (${expectedName}).`, fail);
    }
  }
  return activeMap;
}
