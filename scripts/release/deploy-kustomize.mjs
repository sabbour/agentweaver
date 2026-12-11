#!/usr/bin/env node
import { spawn } from 'node:child_process';
import { createHash, randomUUID, X509Certificate } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { parse, stringify } from 'yaml';
import { parseKustomizeResources } from './kustomize-runtime.mjs';
import {
  AGENTHOST_CONFIG_MAP_REVISION_NAME,
  AGENTHOST_CONFIG_MAP_SETTING,
  ensureDesiredAgentHostRuntimeConfigMap,
  findImmutableRuntimeConfigMapReplacements,
  finalizeAgentHostRuntimeConfigMap,
  isAgentHostRuntimeConfigMapName,
  replaceImmutableRuntimeConfigMaps,
  resolveActiveAgentHostConfigMap,
  verifyImmutableRuntimeConfigMapReplacementPermissions,
  verifyImmutableRuntimeConfigMap,
} from './immutable-runtime-config-maps.mjs';
import { IMAGE_REPOSITORIES } from './image-repositories.mjs';
import { DEFAULT_REGISTRY, measureAgentHostRegistryImage, parseRegistryTarget, verifyServiceRegistryImage } from './registry.mjs';
import { run, redact } from '../azure/lib/exec.mjs';
import {
  dbMaintenanceTarget,
  FRESH_QUOTA_STATE_READ_OPTIONS,
  hasPartialSuccessorBindingWithoutId,
  isClosedOrAbsentFreshOwnerUpgradeState,
  isRecoveredStartupRefusalFreshOwnerUpgradeState,
  isSettledConsumeGuardClosedOwnerUpgradeState,
  isStaleSuccessorBinding,
  MAINTENANCE_STATE_READ_OPTIONS,
  ownerOperationTarget,
  parseFailedSuccessorReceipt,
  pickSuccessorPreflightEvidence,
  projectFreshQuotaMaintenanceStateConfigMap,
  REVIEWED_PLAN_SHA256,
  runDbMaintenance,
  validateFailedSuccessorReceipt,
  verifyNoActiveFreshProjectsConsumeGuardWork,
  verifySameOriginalRecordedOwnerUpgradeState,
} from '../azure/lib/db-maintenance.mjs';
import { preserveIdentityBrokerProviderSetup } from '../azure/lib/identity-broker-provider-setup.mjs';
import { p1PostgresTarget } from '../azure/lib/p1-postgres-plan.mjs';
import { INSTALL_TARGETS, installTarget } from '../azure/lib/targets.mjs';
import { applyTargetValues, targetValuePairs } from './target-values.mjs';
import {
  applyModelBindingsOverlay,
  parseModelBindingsOverlay,
  requireLiveAzureCostPreserved,
  stampEventsRuntimeConfigDigest,
} from './model-bindings-overlay.mjs';
import {
  applyProviderHostRequestOverlay,
  parseProviderHostRequestOverlay,
  requireFirstEnablementImages,
  requireLiveProviderHostRequestPreserved,
} from './provider-host-request-overlay.mjs';
import {
  applyProviderRateCardOverlay,
  parseProviderRateCardOverlay,
  requireFirstEnablementRateCardImages,
  requireLiveProviderRateCardPreserved,
  verifyClusterOidcIssuer,
} from './provider-rate-card-overlay.mjs';
import {
  applyProviderRemovalOverlay,
  hasBrokerRemovalEnv,
  hasProjectsRemovalKeys,
  parseProviderRemovalOverlay,
  requireFirstEnablementRemovalImages,
  requireLiveProviderRemovalPreserved,
} from './provider-removal-overlay.mjs';
import {
  applyAgentHostMtlsOverlay,
  parseAgentHostMtlsOverlay,
  requireLiveAgentHostMtlsPreserved,
} from './agenthost-mtls-overlay.mjs';
import {
  applyRuntimePolicyReadOverlay,
  inspectTlsSecretCertificate,
  ORCHESTRATOR_RUNTIME_POLICY_READ_DNS,
  parseRuntimePolicyReadOverlay,
  PROJECTS_RUNTIME_POLICY_READ_DNS,
  requireFirstEnablementRuntimePolicyReadImages,
  requireLiveRuntimePolicyReadPreserved,
} from './runtime-policy-read-overlay.mjs';

export const DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION = true;

const NAMESPACE = 'agentweaver';
const BROKER_RUNTIME_CONFIG = 'identity-broker-runtime-config-v4';
const PROJECTS_CONFIG_RUNTIME_CONFIG = 'projects-config-runtime-config';
const ORCHESTRATOR_RUNTIME_CONFIG = 'orchestrator-runtime-config';
const PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION = 'agentweaver.io/local-deploy-restore-replicas';
const AGENTHOST_RUNTIME_CONFIG = 'agenthost-runtime-v1';
const ENVIRONMENT_RUNTIME_CONFIG = 'environment-runtime-config';
const SCHEDULING_BUDGET_KEY = 'Environment__Sandbox__AgentSandbox__StartupBudgets__ScheduledSeconds';
const READY_BUDGET_KEY = 'Environment__Sandbox__AgentSandbox__StartupBudgets__ReadySeconds';

function effectiveStartupBudgetSeconds(deployment, runtimeConfigMap, key, label) {
  const container = deployment?.spec?.template?.spec?.containers?.find(c => c.name === 'environment')
    ?? deployment?.spec?.template?.spec?.containers?.[0];
  const envEntry = container?.env?.find(entry => entry.name === key);
  if (!envEntry && Array.isArray(container?.envFrom) && container.envFrom.length > 0) {
    const lastSource = container.envFrom.at(-1);
    const lastMapName = lastSource?.configMapRef?.name;
    if (lastSource?.prefix !== undefined || lastSource?.secretRef !== undefined ||
        lastMapName !== runtimeConfigMap?.metadata?.name) {
      fail(`Effective ${label} ${key} cannot be resolved safely from envFrom; ` +
        'the canonical runtime ConfigMap must be the last source.');
    }
  }
  let rawValue;
  if (envEntry) {
    if (envEntry.valueFrom !== undefined || typeof envEntry.value !== 'string') {
      fail(`Effective ${label} ${key} cannot be resolved from env valueFrom.`);
    }
    rawValue = envEntry.value;
  } else {
    rawValue = runtimeConfigMap?.data?.[key];
  }
  if (typeof rawValue !== 'string' || !/^[1-9]\d*$/.test(rawValue)) {
    fail(`Effective ${label} ${key} is missing or invalid ("${rawValue ?? ''}").`);
  }
  return Number(rawValue);
}

export function effectiveSchedulingBudgetSeconds(deployment, runtimeConfigMap, label = 'environment') {
  return effectiveStartupBudgetSeconds(deployment, runtimeConfigMap, SCHEDULING_BUDGET_KEY, label);
}

export function effectiveReadyBudgetSeconds(deployment, runtimeConfigMap, label = 'environment') {
  return effectiveStartupBudgetSeconds(deployment, runtimeConfigMap, READY_BUDGET_KEY, label);
}

function parseStartupBudgetTransition(raw, label) {
  const match = /^([1-9]\d*)->([1-9]\d*)$/.exec(raw ?? '');
  if (!match) fail(`${label} is missing or invalid ("${raw ?? ''}").`);
  return { oldSeconds: Number(match[1]), newSeconds: Number(match[2]) };
}

export function startupCutoverCheckForBudgets(
  liveScheduledSeconds, desiredScheduledSeconds, liveReadySeconds, desiredReadySeconds,
) {
  const readyChanged = liveReadySeconds !== desiredReadySeconds;
  return {
    required: liveScheduledSeconds !== desiredScheduledSeconds || readyChanged,
    oldScheduledSeconds: liveScheduledSeconds,
    newScheduledSeconds: desiredScheduledSeconds,
    ...(readyChanged ? {
      oldReadySeconds: liveReadySeconds,
      newReadySeconds: desiredReadySeconds,
    } : {}),
  };
}

function startupCutoverCandidateMutationStarted(state) {
  return ['staging-candidates', 'owners-staged-at-zero', 'runtime-configs-ready']
    .includes(state?.['ownerUpgrade.phase']) ||
    Boolean(state?.['ownerUpgrade.candidateMutationStartedAt']);
}
const EVENTS_RUNTIME_CONFIG = 'events-and-sessions-runtime-config';
const RUNTIME_CONFIG_MAPS = new Set([ENVIRONMENT_RUNTIME_CONFIG]);
const AGENTHOST_CONFIGURATION_ENDPOINT =
  'https://agenthost-runtime.agentweaver.svc.cluster.local:8443/runtime/v1/configure';
const AGENT_SANDBOX_ENV_PREFIX = 'Environment__Sandbox__AgentSandbox__';
const AGENT_SANDBOX_IMAGE_SETTING = `${AGENT_SANDBOX_ENV_PREFIX}ContainerImage`;
const AGENT_SANDBOX_PLATFORM_SETTING = `${AGENT_SANDBOX_ENV_PREFIX}ContainerImagePlatform`;
const AGENT_SANDBOX_COMPRESSED_BYTES_SETTING =
  `${AGENT_SANDBOX_ENV_PREFIX}ContainerImageCompressedPullBytes`;
const ENVIRONMENT_SERVICE_ACCOUNT = 'system:serviceaccount:agentweaver:environment';
const rbacEntries = (group, resource, verbs, options = {}) => verbs.map(verb => ({
  verb,
  resource: group ? `${resource}.${group}` : resource,
  ...options,
}));
export const ENVIRONMENT_RBAC_REQUIREMENTS = [
  ...rbacEntries('extensions.agents.x-k8s.io', 'sandboxclaims', ['get', 'list', 'create', 'patch', 'delete']),
  ...rbacEntries('extensions.agents.x-k8s.io', 'sandboxtemplates', ['get', 'create', 'delete']),
  ...rbacEntries('extensions.agents.x-k8s.io', 'sandboxwarmpools', ['get', 'create', 'delete']),
  ...rbacEntries('agents.x-k8s.io', 'sandboxes', ['get', 'list']),
  ...rbacEntries('', 'pods', ['get', 'list', 'create', 'patch', 'delete']),
  ...rbacEntries('', 'services', ['get']),
  ...rbacEntries('', 'events', ['list']),
  ...rbacEntries('', 'persistentvolumeclaims', ['get', 'create', 'delete']),
  ...rbacEntries('cilium.io', 'ciliumnetworkpolicies', ['get', 'create', 'update', 'delete']),
  ...rbacEntries('cilium.io', 'ciliumnetworkpolicies', ['patch'], {
    resourceName: 'agenthost-platform-egress',
  }),
  ...rbacEntries('', 'pods', ['get'], { subresource: 'log' }),
  ...rbacEntries('', 'pods', ['create'], { subresource: 'exec' }),
  ...rbacEntries('', 'pods', ['create'], { subresource: 'attach' }),
  ...rbacEntries('node.k8s.io', 'runtimeclasses', ['get'], {
    resourceName: 'kata-vm-isolation', cluster: true,
  }),
  ...rbacEntries('storage.k8s.io', 'storageclasses', ['get'], { cluster: true }),
  ...rbacEntries('', 'persistentvolumes', ['get', 'patch'], { cluster: true }),
];
const DEPLOYMENTS = [
  'identity-broker',
  'events-and-sessions',
  'gateway',
  'mcp',
  'web',
  'orchestrator',
  'environment',
  'knowledge',
  'projects-config',
];
const P1_MIGRATION_IMAGES = [
  ['environment-migration', 'agentweaver.environment'],
  ['orchestrator-migration', 'agentweaver.orchestrator'],
  ['events-and-sessions-migration', 'agentweaver.eventsandsessions'],
];
export function finalMigrationRepositories(selectedRepositories, coreOwnerUpgrade = false) {
  const repositories = [...selectedRepositories];
  return coreOwnerUpgrade
    ? repositories.filter(repository =>
      !P1_MIGRATION_IMAGES.some(([, ownerRepository]) => ownerRepository === repository))
    : repositories;
}
export function coreOwnerUpgradeAdmissionResources(
  workloads,
  replacements,
  missingRuntimeMaps,
  { omitSmokeQuota = false, excludeApplyMaps = [] } = {},
) {
  const replaced = new Set([
    ...replacements.map(resource => resource.metadata.name),
    ...missingRuntimeMaps,
  ]);
  const excluded = new Set([...replaced, ...excludeApplyMaps]);
  const admissionWorkloads = {
    ...workloads,
    items: workloads.items.filter(resource =>
      (resource.kind !== 'ConfigMap' || !excluded.has(resource.metadata?.name)) &&
      !(omitSmokeQuota && resource.kind === 'ResourceQuota' && resource.metadata?.name === SMOKE_QUOTA_NAME)),
  };
  const configMapCreates = workloads.items
    .filter(resource => resource.kind === 'ConfigMap' && replaced.has(resource.metadata?.name))
    .map(resource => ({
      ...resource,
      metadata: { ...resource.metadata, name: `${resource.metadata.name}-admission-check` },
    }));
  return { admissionWorkloads, configMapCreates };
}
export function coreOwnerDesiredReplicas(liveReplicas, state, candidateSha, candidateTree) {
  const sameOperation = state?.['ownerUpgrade.candidateSha'] === candidateSha &&
    state?.['ownerUpgrade.candidateTree'] === candidateTree &&
    state?.['ownerUpgrade.phase'] !== 'closed';
  return Object.fromEntries(Object.entries(liveReplicas).map(([name, replicas]) => {
    const persisted = Number(state?.[`ownerUpgrade.deployment.${name}.replicas`]);
    return [name, sameOperation && Number.isInteger(persisted) && persisted >= 0 ? persisted : replicas];
  }));
}

export function computeSuccessorFinalSpecSha256({
  workloads,
  renderedProjectsConfigReplicas,
  brokerDeployment,
  brokerRuntimeConfig,
  providerSetup,
}) {
  const stableWorkloads = {
    ...workloads,
    items: workloads.items.map(item => {
      if (renderedProjectsConfigReplicas !== undefined &&
          item?.kind === 'Deployment' && item?.metadata?.name === 'projects-config') {
        return { ...item, spec: { ...item.spec, replicas: renderedProjectsConfigReplicas } };
      }
      return item;
    }),
  };
  return createHash('sha256').update(JSON.stringify({
    workloads: stableWorkloads,
    brokerDeployment: brokerDeployment ?? null,
    brokerRuntimeConfig: brokerRuntimeConfig ?? null,
    brokerProviderConfigMap: providerSetup?.configMap ?? null,
  })).digest('hex');
}

export function computeCoreOwnerCandidateSpecSha256(workloads, renderedProjectsConfigReplicas) {
  const stableWorkloads = {
    ...workloads,
    items: workloads.items.map(item => {
      if (renderedProjectsConfigReplicas !== undefined &&
          item?.kind === 'Deployment' && item?.metadata?.name === 'projects-config') {
        return { ...item, spec: { ...item.spec, replicas: renderedProjectsConfigReplicas } };
      }
      return item;
    }),
  };
  return createHash('sha256').update(JSON.stringify(stableWorkloads)).digest('hex');
}

function normalizeContainerImages(containers, imageMap) {
  if (!Array.isArray(containers)) return;
  for (const container of containers) {
    if (typeof container?.image === 'string' && imageMap.has(container.image)) {
      container.image = `<verified-image:${imageMap.get(container.image)}>`;
    }
  }
}

function normalizeCoreOwnerUpgradeResources(
  resources,
  { digests, registries, agentHostTuple, agentHostConfigMapName },
) {
  const imageMap = new Map();
  for (const [repository, digest] of digests.entries()) {
    const registry = registries.get(repository) ?? DEFAULT_REGISTRY;
    imageMap.set(`${imageName(registry, repository)}@${digest}`, repository);
  }
  return resources.filter(Boolean).map(resource => {
    const item = structuredClone(resource);
    normalizeContainerImages(item.spec?.template?.spec?.containers, imageMap);
    normalizeContainerImages(item.spec?.template?.spec?.initContainers, imageMap);
    normalizeContainerImages(item.spec?.template?.spec?.ephemeralContainers, imageMap);
    normalizeContainerImages(item.spec?.jobTemplate?.spec?.template?.spec?.containers, imageMap);
    normalizeContainerImages(item.spec?.jobTemplate?.spec?.template?.spec?.initContainers, imageMap);
    normalizeContainerImages(item.spec?.containers, imageMap);
    if (item.kind === 'Deployment' && item.metadata?.name === 'environment') {
      const envContainer = item.spec?.template?.spec?.containers?.find(c => c.name === 'environment');
      if (envContainer && Array.isArray(envContainer.env) && agentHostTuple) {
        const filteredEnv = [];
        for (const entry of envContainer.env) {
          if (entry.name === AGENT_SANDBOX_IMAGE_SETTING && entry.value === agentHostTuple.image) {
            entry.value = '<agenthost-tuple:image>';
          } else if (entry.name === AGENT_SANDBOX_PLATFORM_SETTING && entry.value === agentHostTuple.platform) {
            entry.value = '<agenthost-tuple:platform>';
          } else if (entry.name === AGENT_SANDBOX_COMPRESSED_BYTES_SETTING &&
              entry.value === String(agentHostTuple.compressedPullBytes)) {
            entry.value = '<agenthost-tuple:compressedPullBytes>';
          } else if (entry.name === AGENTHOST_CONFIG_MAP_SETTING &&
              agentHostConfigMapName && entry.value === agentHostConfigMapName) {
            continue;
          }
          filteredEnv.push(entry);
        }
        envContainer.env = filteredEnv;
      }
    }
    if (item.kind === 'ConfigMap' && item.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG &&
        item.data && agentHostConfigMapName &&
        item.data[AGENTHOST_CONFIG_MAP_SETTING] === agentHostConfigMapName) {
      delete item.data[AGENTHOST_CONFIG_MAP_SETTING];
    }
    const isAgentHostMap = item.kind === 'ConfigMap' &&
      (item.metadata?.name === AGENTHOST_RUNTIME_CONFIG ||
        AGENTHOST_CONFIG_MAP_REVISION_NAME.test(item.metadata?.name ?? ''));
    if (isAgentHostMap &&
        (!agentHostConfigMapName || item.metadata?.name === agentHostConfigMapName) &&
        typeof item.data?.['appsettings.json'] === 'string' && agentHostTuple) {
      item.metadata.name = '<agenthost-config-map>';
      const settings = JSON.parse(item.data['appsettings.json']);
      if (settings?.AgentHost?.Image?.Digest === agentHostTuple.digest &&
          settings.AgentHost.Image.Platform === agentHostTuple.platform &&
          settings.AgentHost.Image.CompressedPullBytes === agentHostTuple.compressedPullBytes) {
        settings.AgentHost.Image = '<agenthost-tuple:Image>';
        item.data['appsettings.json'] = JSON.stringify(settings, null, 2);
      }
    }
    return item;
  });
}

export function compareCoreOwnerUpgradeSuccessorSettings({
  originalResources,
  successorResources,
  originalDigests,
  originalRegistries,
  originalAgentHostTuple,
  originalAgentHostConfigMapName,
  successorDigests,
  successorRegistries,
  successorAgentHostTuple,
  successorAgentHostConfigMapName,
}) {
  const normalizedOriginal = normalizeCoreOwnerUpgradeResources(originalResources, {
    digests: originalDigests,
    registries: originalRegistries,
    agentHostTuple: originalAgentHostTuple,
    agentHostConfigMapName: originalAgentHostConfigMapName,
  });
  const normalizedSuccessor = normalizeCoreOwnerUpgradeResources(successorResources, {
    digests: successorDigests,
    registries: successorRegistries,
    agentHostTuple: successorAgentHostTuple,
    agentHostConfigMapName: successorAgentHostConfigMapName,
  });
  const label = item => `${item?.kind ?? 'Unknown'}/${item?.metadata?.name ?? 'unnamed'}`;
  const origByKey = new Map(normalizedOriginal.map(item => [label(item), item]));
  const succByKey = new Map(normalizedSuccessor.map(item => [label(item), item]));
  for (const key of new Set([...origByKey.keys(), ...succByKey.keys()])) {
    if (!origByKey.has(key)) {
      fail(`Successor core owner upgrade adds unexpected resource ${key}.`);
    }
    if (!succByKey.has(key)) {
      fail(`Successor core owner upgrade removes expected resource ${key}.`);
    }
    if (!isDeepStrictEqual(origByKey.get(key), succByKey.get(key))) {
      fail(`Successor core owner upgrade changes settings in ${key} beyond verified images and image-derived values.`);
    }
  }
}
const MIGRATION_IMAGES = new Set([
  'agentweaver.identity.broker',
  ...P1_MIGRATION_IMAGES.map(([, repository]) => repository),
  'agentweaver.projects.config',
]);
const DEPLOYMENT_NAME = /^[a-z0-9](?:[-a-z0-9]*[a-z0-9])?$/;
const IMAGE_TAG = /^sha-[a-f0-9]{40}$/;
const IMAGE_DIGEST = /^sha256:[a-f0-9]{64}$/;
const JOB_TIMEOUT = '15m';
const POD_TERMINATION_TIMEOUT_MS = 5 * 60_000;
const IMMUTABLE_CONFIGMAP_CACHE_WAIT_MS = 70_000;
const CLIENT_ID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const APPLY_RESOURCES = [
  ['', 'resourcequotas'],
  ['', 'limitranges'],
  ['', 'serviceaccounts'],
  ['', 'configmaps'],
  ['', 'services'],
  ['', 'networkpolicies'],
  ['cilium.io', 'ciliumnetworkpolicies'],
  ['gateway.networking.k8s.io', 'httproutes'],
];
const REQUIRED_AUTHORIZATION = [
  ...APPLY_RESOURCES.flatMap(([group, resource]) =>
    ['create', 'get', 'patch'].map(verb => [verb, group ? `${resource}.${group}` : resource])),
  ...['create', 'get', 'list', 'watch'].map(verb => [verb, 'jobs.batch']),
  ...['get', 'list', 'watch'].map(verb => [verb, 'pods']),
  ['get', 'pods/log'],
  ['get', 'serviceaccounts'],
  ['get', 'configmaps'],
  ['create', 'deployments.apps'],
];

export const DEPLOY_KUSTOMIZE_USAGE = `Usage: npm run deploy:kustomize -- --image-manifest <file.json> [--registry <registry>] [model options] --execute
   or: npm run deploy:kustomize -- --image-tag sha-<git-commit> [--registry <registry>] [model options] --execute
   or: npm run deploy:kustomize -- --image-tag sha-<git-commit> [model options] --egress-mode canonical

Model options:
  --model-bindings <file.json>         Add the environment BYOK model bindings in this file.
  --remove-model-binding <reference>   Remove this live BYOK model binding. You can repeat it.
  --provider-host-request <file.json>  Enable the private provider host-request channel with these pins.
  --provider-rate-card <file.json>     Enable the private Projects-to-Events rate-card channel.
  --provider-removal <file.json>       Enable provider removal acceptance and the private legacy-claim check channel.
  --agenthost-mtls <file.json>         Enable pinned AgentHost inbound mTLS client certificates and pins.
  --runtime-policy-read <file.json>    Enable the private RuntimePolicyRead channel between Projects and Orchestrator.
  --egress-mode <mode>                 legacy (default) or canonical (plan-only without --execute; guarded fresh install with --execute and --canonical-preflight).
  --canonical-preflight <file.json>    Approved canonical input file. Required for canonical --execute; also runs read-only preflight in plan-only mode.

Audit option:
  --agenthost-egress-audit <mode>      off, allowed, or denied. Default allowed.
  --log-analytics-workspace-id <guid>  Workspace customer ID from monitorWorkspaceId. Required
                                       when audit mode is allowed or denied.

Target option:
  --resource-group <name>              Registered install target. Default agentweaver. The selected
                                       kubectl context must point at the API server of that target.

The manifest selects published images to update; omitted images keep their
currently deployed references. The command checks the cluster prerequisites and required Secrets, creates
the provider-owned AgentHost egress seed and workspace StorageClass when each
is missing, runs migrations for selected services, applies namespaced
Kustomize resources, waits for every Deployment rollout, and then runs a
sandbox smoke check.
`;
export const DEPLOY_KUSTOMIZE_REGISTRY_OPTION = true;
export const DEPLOY_KUSTOMIZE_MODEL_BINDINGS_OPTION = true;
export const DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION = true;
export const DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION = true;
export const DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION = true;
export const DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION = true;
export const DEPLOY_KUSTOMIZE_TARGET_OPTION = true;
export const DEPLOY_KUSTOMIZE_CONTEXT_OPTION = true;
export const DEPLOY_KUSTOMIZE_AUDIT_OPTION = true;
export const DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD = true;
export const DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION = true;
export const DEPLOY_KUSTOMIZE_CANONICAL_EGRESS_EXECUTE_OPTION = true;
export const DEPLOY_KUSTOMIZE_CORE_OWNER_UPGRADE = true;
const GUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

function fail(message) {
  throw new Error(`Kustomize deployment: ${message}`);
}

export function parseDeployKustomizeArgs(argv) {
  let imageTag;
  let imageManifest;
  let registry = DEFAULT_REGISTRY;
  let hasRegistry = false;
  let execute = false;
  let modelBindings;
  let providerHostRequest;
  let providerRateCard;
  let providerRemoval;
  let agentHostMtls;
  let runtimePolicyRead;
  let resourceGroup;
  let agentHostEgressAudit = 'allowed';
  let hasAgentHostEgressAudit = false;
  let logAnalyticsWorkspaceId;
  let egressMode = 'legacy';
  let hasEgressMode = false;
  let canonicalPreflight;
  const removeModelBindings = [];
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--execute') execute = true;
    else if (arg === '--resource-group') {
      if (resourceGroup !== undefined) fail('--resource-group may be specified only once.');
      resourceGroup = argv[++index];
      if (!installTarget(resourceGroup)) fail('--resource-group must name a registered install target.');
    }
    else if (arg === '--egress-mode') {
      if (hasEgressMode) fail('--egress-mode may be specified only once.');
      hasEgressMode = true;
      egressMode = argv[++index];
      if (!['legacy', 'canonical'].includes(egressMode)) {
        fail('--egress-mode must be legacy or canonical.');
      }
    }
    else if (arg === '--agenthost-egress-audit') {
      if (hasAgentHostEgressAudit) fail('--agenthost-egress-audit may be specified only once.');
      hasAgentHostEgressAudit = true;
      agentHostEgressAudit = argv[++index];
      if (!['off', 'allowed', 'denied'].includes(agentHostEgressAudit)) {
        fail('--agenthost-egress-audit must be off, allowed, or denied.');
      }
    }
    else if (arg === '--log-analytics-workspace-id') {
      if (logAnalyticsWorkspaceId !== undefined) {
        fail('--log-analytics-workspace-id may be specified only once.');
      }
      logAnalyticsWorkspaceId = argv[++index];
      if (!GUID.test(logAnalyticsWorkspaceId ?? '')) {
        fail('--log-analytics-workspace-id must be a Log Analytics workspace customer ID.');
      }
    }
    else if (arg === '--model-bindings') {
      if (modelBindings !== undefined) fail('--model-bindings may be specified only once.');
      modelBindings = argv[++index];
      if (!modelBindings || modelBindings.startsWith('--')) fail('--model-bindings requires a file path.');
    } else if (arg === '--provider-host-request') {
      if (providerHostRequest !== undefined) fail('--provider-host-request may be specified only once.');
      providerHostRequest = argv[++index];
      if (!providerHostRequest || providerHostRequest.startsWith('--')) {
        fail('--provider-host-request requires a file path.');
      }
    } else if (arg === '--provider-rate-card') {
      if (providerRateCard !== undefined) fail('--provider-rate-card may be specified only once.');
      providerRateCard = argv[++index];
      if (!providerRateCard || providerRateCard.startsWith('--')) {
        fail('--provider-rate-card requires a file path.');
      }
    } else if (arg === '--provider-removal') {
      if (providerRemoval !== undefined) fail('--provider-removal may be specified only once.');
      providerRemoval = argv[++index];
      if (!providerRemoval || providerRemoval.startsWith('--')) {
        fail('--provider-removal requires a file path.');
      }
    } else if (arg === '--agenthost-mtls') {
      if (agentHostMtls !== undefined) fail('--agenthost-mtls may be specified only once.');
      agentHostMtls = argv[++index];
      if (!agentHostMtls || agentHostMtls.startsWith('--')) {
        fail('--agenthost-mtls requires a file path.');
      }
    } else if (arg === '--runtime-policy-read') {
      if (runtimePolicyRead !== undefined) fail('--runtime-policy-read may be specified only once.');
      runtimePolicyRead = argv[++index];
      if (!runtimePolicyRead || runtimePolicyRead.startsWith('--')) {
        fail('--runtime-policy-read requires a file path.');
      }
    } else if (arg === '--remove-model-binding') {
      const reference = argv[++index];
      if (!reference || reference.startsWith('--')) fail('--remove-model-binding requires a model reference.');
      if (removeModelBindings.includes(reference)) fail(`--remove-model-binding names ${reference} more than once.`);
      removeModelBindings.push(reference);
    } else if (arg === '--image-tag') {
      if (imageTag !== undefined) fail('--image-tag may be specified only once.');
      imageTag = argv[++index];
    } else if (arg === '--image-manifest') {
      if (imageManifest !== undefined) fail('--image-manifest may be specified only once.');
      imageManifest = argv[++index];
      if (!imageManifest || imageManifest.startsWith('--')) fail('--image-manifest requires a file path.');
    } else if (arg === '--canonical-preflight') {
      if (canonicalPreflight !== undefined) fail('--canonical-preflight may be specified only once.');
      canonicalPreflight = argv[++index];
      if (!canonicalPreflight || canonicalPreflight.startsWith('--')) {
        fail('--canonical-preflight requires a file path.');
      }
    } else if (arg === '--registry') {
      if (hasRegistry || argv[index + 1] === undefined || argv[index + 1].startsWith('--')) {
        fail('--registry requires a registry login server.');
      }
      hasRegistry = true;
      registry = argv[++index];
      try {
        parseRegistryTarget(registry);
      } catch {
        fail('registry must be ghcr.io/sabbour or an Azure Container Registry login server.');
      }
    } else fail(`unknown argument "${arg}".`);
  }
  if ((imageTag === undefined) === (imageManifest === undefined)) {
    fail('provide exactly one of --image-manifest or --image-tag.');
  }
  if (imageTag !== undefined && !IMAGE_TAG.test(imageTag ?? '')) {
    fail('--image-tag must be a normal sha-<40-character-commit> image tag.');
  }
  if (!execute && egressMode !== 'canonical') {
    fail('--execute is required to run migrations and apply workloads.');
  }
  if (egressMode === 'canonical' && removeModelBindings.length) {
    fail('--remove-model-binding cannot be used with --egress-mode canonical.');
  }
  if (canonicalPreflight !== undefined && egressMode !== 'canonical') {
    fail('--canonical-preflight requires --egress-mode canonical.');
  }
  if (egressMode === 'canonical' && execute && canonicalPreflight === undefined) {
    fail('--canonical-preflight is required when --egress-mode canonical is used with --execute.');
  }
  const options = {
    ...(registry === DEFAULT_REGISTRY ? {} : { registry }),
    ...(modelBindings === undefined ? {} : { modelBindings }),
    ...(providerHostRequest === undefined ? {} : { providerHostRequest }),
    ...(providerRateCard === undefined ? {} : { providerRateCard }),
    ...(providerRemoval === undefined ? {} : { providerRemoval }),
    ...(agentHostMtls === undefined ? {} : { agentHostMtls }),
    ...(runtimePolicyRead === undefined ? {} : { runtimePolicyRead }),
    ...(removeModelBindings.length ? { removeModelBindings } : {}),
    ...(resourceGroup === undefined || resourceGroup === 'agentweaver' ? {} : { resourceGroup }),
    ...(hasAgentHostEgressAudit ? { agentHostEgressAudit } : {}),
    ...(logAnalyticsWorkspaceId === undefined ? {} : { logAnalyticsWorkspaceId }),
    ...(egressMode === 'canonical' ? { egressMode, execute } : {}),
    ...(canonicalPreflight === undefined ? {} : { canonicalPreflight }),
  };
  return imageManifest === undefined
    ? { imageTag, ...options }
    : { imageManifest, ...options };
}

export function parseImageManifest(source) {
  let manifest;
  try {
    parse(source, { uniqueKeys: true });
    manifest = JSON.parse(source);
  } catch (error) {
    fail(`image manifest must be valid JSON with unique keys: ${error.message}`);
  }
  if (!manifest || Array.isArray(manifest) || typeof manifest !== 'object' ||
      Object.keys(manifest).length !== 1 || !manifest.images || Array.isArray(manifest.images) ||
      typeof manifest.images !== 'object') {
    fail('image manifest must contain only an "images" object mapping repository names to tags or digests.');
  }
  const entries = Object.entries(manifest.images);
  if (!entries.length) fail('image manifest must select at least one image.');
  const images = new Map();
  for (const [repository, reference] of entries) {
    if (!IMAGE_REPOSITORIES.includes(repository)) {
      fail(`image manifest contains unknown repository "${repository}".`);
    }
    if (typeof reference !== 'string' || (!IMAGE_TAG.test(reference) && !IMAGE_DIGEST.test(reference))) {
      fail(`image manifest reference for ${repository} must be sha-<40-character-commit> or sha256:<64-hex-digest>.`);
    }
    images.set(repository, reference);
  }
  return images;
}

function must(exec, command, args, options, action) {
  const result = exec(command, args, { check: false, ...options });
  if (result.status !== 0) {
    const diagnostic = (result.stderr || result.stdout || `exit ${result.status}`).trim();
    fail(`${action}: ${diagnostic}`);
  }
  return result;
}

function kubectl(exec, context, args, root, action, options = {}) {
  return must(exec, 'kubectl', [...args, '--context', context, '--namespace', NAMESPACE],
    { cwd: root, ...options }, action);
}

function verifyAuthorization(exec, context, root, migrationsRequired) {
  for (const [verb, resource] of REQUIRED_AUTHORIZATION) {
    if (!migrationsRequired && ['jobs.batch', 'pods', 'pods/log'].includes(resource)) continue;
    const result = kubectl(exec, context, ['auth', 'can-i', verb, resource], root,
      `Could not check Kubernetes permission ${verb} ${resource}`);
    if (result.stdout.trim() !== 'yes') {
      fail(`The selected identity cannot ${verb} ${resource} in namespace ${NAMESPACE}.`);
    }
  }
  for (const name of DEPLOYMENTS)
    for (const verb of ['get', 'list', 'patch', 'watch']) {
      const result = kubectl(exec, context, [
        'auth', 'can-i', verb, `deployment/${name}`,
      ], root, `Could not check Kubernetes permission ${verb} deployment/${name}`);
      if (result.stdout.trim() !== 'yes')
        fail(`The selected identity cannot ${verb} deployment/${name} in namespace ${NAMESPACE}.`);
    }
}

export function verifyCoreOwnerUpgradeProjectsQuiesce(exec, context, root, projectsDeployment, liveBroker) {
  const deployments = [liveBroker && 'identity-broker', projectsDeployment && 'projects-config'].filter(Boolean);
  if (!deployments.length) return;
  for (const { verb, resource, subresource } of [
    ...deployments.flatMap(name => ['update', 'patch'].map(verb => ({
      verb, resource: `deployments.apps/${name}`, subresource: 'scale',
    }))),
    { verb: 'list', resource: 'pods' },
  ]) {
    const args = ['auth', 'can-i', verb, resource];
    if (subresource) args.push(`--subresource=${subresource}`);
    const permission = `${verb} ${resource}${subresource ? ` --subresource=${subresource}` : ''}`;
    const result = kubectl(exec, context, args, root,
      `Could not preflight Kubernetes permission ${permission} for Projects & Config quiesce`);
    if (result.stdout.trim() !== 'yes')
      fail(`The selected identity cannot ${permission} for the guarded Projects & Config cutover.`);
  }
}

const CANONICAL_ENVIRONMENT_RBAC_ROLE = 'environment-canonical-egress-reader';
const CANONICAL_ENVIRONMENT_RBAC_REQUIREMENTS = [
  ...rbacEntries('networking.k8s.io', 'networkpolicies', ['list']),
  ...rbacEntries('cilium.io', 'ciliumnetworkpolicies', ['list']),
  ...rbacEntries('cilium.io', 'ciliumclusterwidenetworkpolicies', ['list'], { cluster: true }),
];
const CANONICAL_INSTALLER_RBAC_PERMISSIONS = [
  ['create', 'roles.rbac.authorization.k8s.io', false],
  ['get', 'roles.rbac.authorization.k8s.io', false],
  ['patch', 'roles.rbac.authorization.k8s.io', false],
  ['create', 'rolebindings.rbac.authorization.k8s.io', false],
  ['get', 'rolebindings.rbac.authorization.k8s.io', false],
  ['patch', 'rolebindings.rbac.authorization.k8s.io', false],
  ['create', 'clusterroles.rbac.authorization.k8s.io', true],
  ['get', 'clusterroles.rbac.authorization.k8s.io', true],
  ['patch', 'clusterroles.rbac.authorization.k8s.io', true],
  ['create', 'clusterrolebindings.rbac.authorization.k8s.io', true],
  ['get', 'clusterrolebindings.rbac.authorization.k8s.io', true],
  ['patch', 'clusterrolebindings.rbac.authorization.k8s.io', true],
];

function checkEnvironmentRbacRequirements(exec, context, root, requirements) {
  for (const { verb, resource, resourceName, subresource, cluster } of requirements) {
    const target = resourceName ? `${resource}/${resourceName}` : resource;
    const args = ['auth', 'can-i', verb, target];
    if (subresource) args.push(`--subresource=${subresource}`);
    args.push('--as', ENVIRONMENT_SERVICE_ACCOUNT);
    if (!cluster) args.push('--namespace', NAMESPACE);
    args.push('--context', context);
    const result = exec('kubectl', args, { check: false, cwd: root });
    const answer = result.stdout.trim().toLowerCase();
    const denied = /^no(?:\s|$)/.test(answer);
    if (result.status !== 0 && !denied) {
      fail(`Could not check effective permission ${verb} ${target}` +
        `${subresource ? ` --subresource=${subresource}` : ''} for ${ENVIRONMENT_SERVICE_ACCOUNT}; ` +
        `the selected identity must be allowed to impersonate that ServiceAccount: ` +
        `${(result.stderr || result.stdout || `exit ${result.status}`).trim()}`);
    }
    if (answer !== 'yes') {
      fail(`${ENVIRONMENT_SERVICE_ACCOUNT} lacks effective permission ${verb} ${target}` +
        `${subresource ? ` --subresource=${subresource}` : ''}` +
        `${cluster ? ' at cluster scope' : ` in namespace ${NAMESPACE}`}. ` +
        `Ask a Kubernetes administrator to apply ` +
        `deploy/k8s/proposed/environment-agent-sandbox-rbac.yaml from the selected source commit, ` +
        `then retry deployment.`);
    }
  }
}

function verifyEnvironmentRuntimeAuthorization(exec, context, root, { canonical = false } = {}) {
  checkEnvironmentRbacRequirements(exec, context, root, ENVIRONMENT_RBAC_REQUIREMENTS);
  if (!canonical) return;
  for (const [verb, resource, cluster] of CANONICAL_INSTALLER_RBAC_PERMISSIONS) {
    const args = ['auth', 'can-i', verb, resource, '--context', context];
    if (!cluster) args.push('--namespace', NAMESPACE);
    const result = exec('kubectl', args, { check: false, cwd: root });
    if (result.status !== 0 || result.stdout.trim().toLowerCase() !== 'yes') {
      fail(`The selected identity cannot ${verb} ${resource}` +
        `${cluster ? ' at cluster scope' : ` in namespace ${NAMESPACE}`}; ` +
        'this permission is required to install canonical Environment read-only RBAC grants.');
    }
  }
}

function applyAndVerifyCanonicalEnvironmentRbac(exec, context, root, log) {
  const rbacList = {
    apiVersion: 'v1',
    kind: 'List',
    items: [
      {
        apiVersion: 'rbac.authorization.k8s.io/v1',
        kind: 'Role',
        metadata: { name: CANONICAL_ENVIRONMENT_RBAC_ROLE, namespace: NAMESPACE },
        rules: [
          { apiGroups: ['networking.k8s.io'], resources: ['networkpolicies'], verbs: ['list'] },
          { apiGroups: ['cilium.io'], resources: ['ciliumnetworkpolicies'], verbs: ['list'] },
        ],
      },
      {
        apiVersion: 'rbac.authorization.k8s.io/v1',
        kind: 'RoleBinding',
        metadata: { name: CANONICAL_ENVIRONMENT_RBAC_ROLE, namespace: NAMESPACE },
        subjects: [{ kind: 'ServiceAccount', name: 'environment', namespace: NAMESPACE }],
        roleRef: {
          apiGroup: 'rbac.authorization.k8s.io',
          kind: 'Role',
          name: CANONICAL_ENVIRONMENT_RBAC_ROLE,
        },
      },
      {
        apiVersion: 'rbac.authorization.k8s.io/v1',
        kind: 'ClusterRole',
        metadata: { name: CANONICAL_ENVIRONMENT_RBAC_ROLE },
        rules: [
          { apiGroups: ['cilium.io'], resources: ['ciliumclusterwidenetworkpolicies'], verbs: ['list'] },
        ],
      },
      {
        apiVersion: 'rbac.authorization.k8s.io/v1',
        kind: 'ClusterRoleBinding',
        metadata: { name: CANONICAL_ENVIRONMENT_RBAC_ROLE },
        subjects: [{ kind: 'ServiceAccount', name: 'environment', namespace: NAMESPACE }],
        roleRef: {
          apiGroup: 'rbac.authorization.k8s.io',
          kind: 'ClusterRole',
          name: CANONICAL_ENVIRONMENT_RBAC_ROLE,
        },
      },
    ],
  };
  must(exec, 'kubectl', ['apply', '--filename', '-', '--context', context], {
    cwd: root, input: stringify(rbacList),
  }, 'Could not apply canonical Environment read-only RBAC grants');
  checkEnvironmentRbacRequirements(exec, context, root, CANONICAL_ENVIRONMENT_RBAC_REQUIREMENTS);
  log(`Applied and verified canonical read-only list RBAC (${CANONICAL_ENVIRONMENT_RBAC_ROLE}) for ${ENVIRONMENT_SERVICE_ACCOUNT}.`);
}

const PROPOSED_SANDBOX_RBAC_NAME = 'environment-agent-sandbox-runtime-proposed';

function hasInstallerRbacPermission(exec, context, root, verb, resource) {
  const result = exec('kubectl', [
    'auth', 'can-i', verb, resource, '--namespace', NAMESPACE, '--context', context,
  ], { check: false, cwd: root });
  return result.status === 0 && result.stdout.trim().toLowerCase() === 'yes';
}

function liveEnvironmentPodAgentHostState(exec, context, root, liveEnvironmentDeployment) {
  const selectorLabels = liveEnvironmentDeployment?.spec?.selector?.matchLabels;
  const selector = selectorLabels && Object.keys(selectorLabels).length
    ? Object.entries(selectorLabels).map(([key, value]) => `${key}=${value}`).join(',')
    : 'agentweaver.io/workload=environment';
  const result = exec('kubectl', [
    'get', 'pods', '--selector', selector, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { check: false, cwd: root });
  if (result.status !== 0 || !result.stdout.trim()) {
    return { ok: false, names: [], hasActivePods: true };
  }
  try {
    const parsed = JSON.parse(result.stdout);
    if (!Array.isArray(parsed?.items)) {
      return { ok: false, names: [], hasActivePods: true };
    }
    const activePods = parsed.items.filter(pod => !['Succeeded', 'Failed'].includes(pod?.status?.phase));
    const names = new Set();
    let hasLegacyActivePod = false;
    for (const pod of activePods) {
      const containers = [
        ...(pod?.spec?.containers ?? []),
        ...(pod?.spec?.initContainers ?? []),
      ];
      let foundOnPod = false;
      for (const container of containers) {
        for (const entry of container?.env ?? []) {
          if (entry?.name === AGENTHOST_CONFIG_MAP_SETTING &&
              typeof entry.value === 'string' &&
              isAgentHostRuntimeConfigMapName(entry.value)) {
            names.add(entry.value);
            foundOnPod = true;
          }
        }
      }
      if (!foundOnPod) hasLegacyActivePod = true;
    }
    return { ok: true, names: [...names], hasActivePods: activePods.length > 0, hasLegacyActivePod };
  } catch {
    return { ok: false, names: [], hasActivePods: true };
  }
}

function verifyEffectiveAgentHostConfigMapGet(exec, context, root, names) {
  for (const resourceName of names) {
    const args = ['auth', 'can-i', 'get', `configmaps/${resourceName}`,
      '--as', ENVIRONMENT_SERVICE_ACCOUNT, '--namespace', NAMESPACE, '--context', context];
    const result = exec('kubectl', args, { check: false, cwd: root });
    const answer = result.stdout.trim().toLowerCase();
    const denied = /^no(?:\s|$)/.test(answer);
    if (result.status !== 0 && !denied) {
      fail(`Could not check effective permission get configmaps/${resourceName} for ${ENVIRONMENT_SERVICE_ACCOUNT}; ` +
        `the selected identity must be allowed to impersonate that ServiceAccount: ` +
        `${(result.stderr || result.stdout || `exit ${result.status}`).trim()}`);
    }
    if (answer !== 'yes') {
      fail(`${ENVIRONMENT_SERVICE_ACCOUNT} lacks effective permission get configmaps/${resourceName} ` +
        `in namespace ${NAMESPACE}. Ask a Kubernetes administrator to apply ` +
        `deploy/k8s/proposed/environment-agent-sandbox-rbac.yaml with configmaps resourceNames ` +
        `[${names.join(', ')}], then retry deployment.`);
    }
  }
}

function isDedicatedAgentHostConfigMapRule(rule) {
  return Array.isArray(rule?.apiGroups) && rule.apiGroups.length === 1 && rule.apiGroups[0] === '' &&
    Array.isArray(rule?.resources) && rule.resources.length === 1 && rule.resources[0] === 'configmaps' &&
    Array.isArray(rule?.verbs) && rule.verbs.length === 1 && rule.verbs[0] === 'get' &&
    Array.isArray(rule?.resourceNames) && rule.resourceNames.length > 0 &&
    rule.resourceNames.every(name => isAgentHostRuntimeConfigMapName(name));
}

function findDedicatedAgentHostRuleIndex(rules) {
  const indices = [];
  for (let i = 0; i < rules.length; i += 1) {
    if (isDedicatedAgentHostConfigMapRule(rules[i])) indices.push(i);
  }
  if (indices.length > 1) {
    fail(`Role/${PROPOSED_SANDBOX_RBAC_NAME} has multiple dedicated AgentHost configmaps get rules; refusing ambiguous RBAC update.`);
  }
  return indices.length === 1 ? indices[0] : -1;
}

function ensureAgentHostConfigMapRoleBinding(exec, context, root, log) {
  if (!hasInstallerRbacPermission(exec, context, root, 'get', 'rolebindings.rbac.authorization.k8s.io') ||
      !hasInstallerRbacPermission(exec, context, root, 'create', 'rolebindings.rbac.authorization.k8s.io')) {
    return;
  }
  const bindingRead = exec('kubectl', [
    'get', 'rolebinding', PROPOSED_SANDBOX_RBAC_NAME, '--ignore-not-found=true',
    '--namespace', NAMESPACE, '--context', context, '--output=name',
  ], { check: false, cwd: root });
  if (bindingRead.status === 0 && !bindingRead.stdout.trim()) {
    const binding = {
      apiVersion: 'rbac.authorization.k8s.io/v1',
      kind: 'RoleBinding',
      metadata: { name: PROPOSED_SANDBOX_RBAC_NAME, namespace: NAMESPACE },
      subjects: [{ kind: 'ServiceAccount', name: 'environment', namespace: NAMESPACE }],
      roleRef: {
        apiGroup: 'rbac.authorization.k8s.io',
        kind: 'Role',
        name: PROPOSED_SANDBOX_RBAC_NAME,
      },
    };
    must(exec, 'kubectl', ['create', '--filename', '-', '--namespace', NAMESPACE, '--context', context], {
      cwd: root, input: stringify(binding),
    }, `Could not create RoleBinding/${PROPOSED_SANDBOX_RBAC_NAME}`);
    log(`Created RoleBinding/${PROPOSED_SANDBOX_RBAC_NAME}.`);
  }
}

function ensureAgentHostConfigMapRbacGrant(
  exec, context, root, desiredName, priorName, liveEnvironmentDeployment, log,
) {
  const podState = liveEnvironmentPodAgentHostState(exec, context, root, liveEnvironmentDeployment);
  const canReadRole = hasInstallerRbacPermission(exec, context, root, 'get', 'roles.rbac.authorization.k8s.io');
  const canPatchRole = hasInstallerRbacPermission(exec, context, root, 'patch', 'roles.rbac.authorization.k8s.io');

  let existingRole;
  let existingRuleIndex = -1;
  let currentNames = [];
  if (canReadRole) {
    const roleRead = exec('kubectl', [
      'get', 'role', PROPOSED_SANDBOX_RBAC_NAME, '--ignore-not-found=true',
      '--namespace', NAMESPACE, '--context', context, '--output=json',
    ], { check: false, cwd: root });
    if (roleRead.status !== 0) {
      fail(`Could not read Role/${PROPOSED_SANDBOX_RBAC_NAME}: ${(roleRead.stderr || roleRead.stdout || '').trim()}`);
    }
    if (roleRead.stdout.trim()) {
      try {
        existingRole = JSON.parse(roleRead.stdout);
      } catch {
        fail(`Kubernetes returned invalid JSON for Role/${PROPOSED_SANDBOX_RBAC_NAME}.`);
      }
      const rules = Array.isArray(existingRole.rules) ? existingRole.rules : [];
      existingRuleIndex = findDedicatedAgentHostRuleIndex(rules);
      currentNames = existingRuleIndex >= 0 ? rules[existingRuleIndex].resourceNames : [];
    }
  }

  const requiredSet = new Set();
  if (!podState.ok) {
    for (const name of currentNames) requiredSet.add(name);
    if (priorName) requiredSet.add(priorName);
  } else {
    for (const name of podState.names) requiredSet.add(name);
    if (podState.hasLegacyActivePod) {
      for (const name of currentNames) requiredSet.add(name);
    }
    if (priorName && priorName !== desiredName &&
        (liveEnvironmentDeployment?.spec?.replicas > 0 || podState.hasActivePods)) {
      requiredSet.add(priorName);
    }
  }
  requiredSet.add(desiredName);
  const requiredNames = [...requiredSet];

  if (existingRole) {
    const matches = currentNames.length === requiredNames.length &&
      requiredNames.every(name => currentNames.includes(name));
    if (!matches && canPatchRole) {
      const rules = Array.isArray(existingRole.rules) ? existingRole.rules : [];
      const nextRules = structuredClone(rules);
      if (existingRuleIndex >= 0) {
        nextRules[existingRuleIndex].resourceNames = requiredNames;
      } else {
        nextRules.push({
          apiGroups: [''],
          resources: ['configmaps'],
          resourceNames: requiredNames,
          verbs: ['get'],
        });
      }
      const patch = [
        ...(existingRole.metadata?.resourceVersion
          ? [{ op: 'test', path: '/metadata/resourceVersion', value: existingRole.metadata.resourceVersion }]
          : []),
        { op: 'replace', path: '/rules', value: nextRules },
      ];
      must(exec, 'kubectl', [
        'patch', 'role', PROPOSED_SANDBOX_RBAC_NAME, '--type=json', '--patch', JSON.stringify(patch),
        '--namespace', NAMESPACE, '--context', context,
      ], { cwd: root }, `Could not update Role/${PROPOSED_SANDBOX_RBAC_NAME} for AgentHost ConfigMap access`);
      log(`Updated Role/${PROPOSED_SANDBOX_RBAC_NAME} configmaps get grant to [${requiredNames.join(', ')}].`);
    }
    ensureAgentHostConfigMapRoleBinding(exec, context, root, log);
    verifyEffectiveAgentHostConfigMapGet(exec, context, root, requiredNames);
    return;
  }

  if (canReadRole) {
    const canCreateRole = hasInstallerRbacPermission(exec, context, root, 'create', 'roles.rbac.authorization.k8s.io');
    const canReadBinding = hasInstallerRbacPermission(exec, context, root, 'get', 'rolebindings.rbac.authorization.k8s.io');
    const canCreateBinding = hasInstallerRbacPermission(exec, context, root, 'create', 'rolebindings.rbac.authorization.k8s.io');
    if (canCreateRole && canReadBinding && canCreateBinding) {
      const narrowRole = {
        apiVersion: 'rbac.authorization.k8s.io/v1',
        kind: 'Role',
        metadata: { name: PROPOSED_SANDBOX_RBAC_NAME, namespace: NAMESPACE },
        rules: [{
          apiGroups: [''],
          resources: ['configmaps'],
          resourceNames: requiredNames,
          verbs: ['get'],
        }],
      };
      must(exec, 'kubectl', ['create', '--filename', '-', '--namespace', NAMESPACE, '--context', context], {
        cwd: root, input: stringify(narrowRole),
      }, `Could not create Role/${PROPOSED_SANDBOX_RBAC_NAME}`);
      log(`Created narrow Role/${PROPOSED_SANDBOX_RBAC_NAME} configmaps get grant for [${requiredNames.join(', ')}].`);
      ensureAgentHostConfigMapRoleBinding(exec, context, root, log);
    }
  }

  verifyEffectiveAgentHostConfigMapGet(exec, context, root, requiredNames);
}

function pruneAgentHostConfigMapRbacGrant(exec, context, root, desiredName, liveEnvironmentDeployment, log) {
  if (!hasInstallerRbacPermission(exec, context, root, 'get', 'roles.rbac.authorization.k8s.io') ||
      !hasInstallerRbacPermission(exec, context, root, 'patch', 'roles.rbac.authorization.k8s.io')) {
    return;
  }
  const podState = liveEnvironmentPodAgentHostState(exec, context, root, liveEnvironmentDeployment);
  if (!podState.ok || podState.names.some(name => name !== desiredName) || podState.hasLegacyActivePod) {
    return;
  }
  const roleRead = exec('kubectl', [
    'get', 'role', PROPOSED_SANDBOX_RBAC_NAME, '--ignore-not-found=true',
    '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { check: false, cwd: root });
  if (roleRead.status !== 0 || !roleRead.stdout.trim()) return;
  let role;
  try {
    role = JSON.parse(roleRead.stdout);
  } catch {
    return;
  }
  const rules = Array.isArray(role.rules) ? role.rules : [];
  const ruleIndex = findDedicatedAgentHostRuleIndex(rules);
  if (ruleIndex < 0) return;
  const currentNames = rules[ruleIndex].resourceNames;
  if (currentNames.length === 1 && currentNames[0] === desiredName) return;
  const nextRules = structuredClone(rules);
  nextRules[ruleIndex].resourceNames = [desiredName];
  const patch = [
    ...(role.metadata?.resourceVersion
      ? [{ op: 'test', path: '/metadata/resourceVersion', value: role.metadata.resourceVersion }]
      : []),
    { op: 'replace', path: '/rules', value: nextRules },
  ];
  must(exec, 'kubectl', [
    'patch', 'role', PROPOSED_SANDBOX_RBAC_NAME, '--type=json', '--patch', JSON.stringify(patch),
    '--namespace', NAMESPACE, '--context', context,
  ], { cwd: root }, `Could not prune prior AgentHost ConfigMap grant on Role/${PROPOSED_SANDBOX_RBAC_NAME}`);
  verifyEffectiveAgentHostConfigMapGet(exec, context, root, [desiredName]);
  log(`Pruned Role/${PROPOSED_SANDBOX_RBAC_NAME} configmaps get grant to steady-state [${desiredName}].`);
}

const WORKSPACE_MOUNT_OPTIONS = [
  'dir_mode=0755', 'file_mode=0644', 'uid=1000', 'gid=1000', 'mfsymlinks', 'cache=strict', 'actimeo=30',
];
const WORKSPACE_STORAGE_CLASS_FILE = path.join('deploy', 'k8s', 'cluster', 'workspace-storageclass.yaml');
const KATA_POOL_REMEDY = 'Run the infrastructure deployment (npm run azure:deploy) to create the kata node pool.';
const SMOKE_LABEL = 'agentweaver.io/install-smoke-check';
const SMOKE_QUOTA_NAME = 'agentweaver-quota';
const EGRESS_AUDIT_LABEL = 'agentweaver.dev/managed-by';
const EGRESS_AUDIT_OWNER = 'agentweaver';
const EGRESS_AUDIT_COLLECTOR = 'agentweaver-agenthost-egress';
const EGRESS_AUDIT_API_RESOURCE = 'containernetworklogs.acn.azure.com';
const SMOKE_OWNER_LABEL = '0'.repeat(40);
const SMOKE_AUTHORIZATION = [
  ...['create', 'get', 'list', 'delete'].flatMap(verb => [[verb, 'pods'], [verb, 'persistentvolumeclaims']]),
  ['get', 'pods/log'],
];
const SMOKE_POLLS = 120;
const SMOKE_POLL_MILLISECONDS = 5000;
const SMOKE_POD_DEADLINE_SECONDS = 900;

/** Reads one cluster-scoped object with the Environment identity; returns undefined when it does not exist. */
function readClusterResourceAsEnvironment(exec, context, root, kind, name) {
  const result = exec('kubectl', ['get', kind, name, '--ignore-not-found=true', '--output=json',
    '--as', ENVIRONMENT_SERVICE_ACCOUNT, '--context', context], { check: false, cwd: root });
  if (result.status !== 0) {
    fail(`Could not read ${kind}/${name} as ${ENVIRONMENT_SERVICE_ACCOUNT}: ` +
      `${(result.stderr || result.stdout || `exit ${result.status}`).trim()}`);
  }
  if (!result.stdout.trim()) return undefined;
  try {
    return JSON.parse(result.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for ${kind}/${name}.`);
  }
}

/**
 * Checks smoke-check permissions, the workspace StorageClass, and sandbox RuntimeClass before cluster writes.
 * Also checks Azure Monitor readiness. If the RuntimeClass has a node selector, at least one matching Ready,
 * schedulable node is required.
 * Returns the product StorageClass to create when it is missing.
 */
function verifyClusterPrerequisites(exec, context, root, resources, auditMode, log) {
  const data = resources.find(resource => resource.kind === 'ConfigMap' &&
    resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG)?.data ?? {};
  const storageClassName = data.Environment__Storage__AzureFiles__StorageClassName;
  const runtimeClassName = data[`${AGENT_SANDBOX_ENV_PREFIX}RuntimeClassName`];
  if (!storageClassName || !runtimeClassName) {
    fail(`ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} must name the workspace StorageClass and sandbox RuntimeClass.`);
  }

  for (const [verb, resource] of SMOKE_AUTHORIZATION) {
    const result = kubectl(exec, context, ['auth', 'can-i', verb, resource], root,
      `Could not check Kubernetes permission ${verb} ${resource}`);
    if (result.stdout.trim() !== 'yes') {
      fail(`The selected identity cannot ${verb} ${resource} in namespace ${NAMESPACE}; ` +
        'this permission is required for the install smoke check.');
    }
  }

  let createStorageClass;
  const storageClass = readClusterResourceAsEnvironment(exec, context, root, 'storageclass', storageClassName);
  if (!storageClass) {
    const productClass = parse(readFileSync(path.join(root, WORKSPACE_STORAGE_CLASS_FILE), 'utf8'));
    if (productClass?.metadata?.name !== storageClassName) {
      fail(`StorageClass/${storageClassName} is missing. Create it before the deployment, ` +
        `or use the product StorageClass in ${WORKSPACE_STORAGE_CLASS_FILE}.`);
    }
    requireClusterPermission(exec, context, root, 'create', 'storageclasses',
      `create the missing StorageClass/${storageClassName}`);
    createStorageClass = productClass;
  } else {
    const mountOptions = storageClass.mountOptions ?? [];
    if (storageClass.provisioner !== 'file.csi.azure.com' ||
        mountOptions.length !== WORKSPACE_MOUNT_OPTIONS.length ||
        WORKSPACE_MOUNT_OPTIONS.some(option => !mountOptions.includes(option))) {
      fail(`StorageClass/${storageClassName} must use file.csi.azure.com with exactly these mount options: ` +
        `${WORKSPACE_MOUNT_OPTIONS.join(', ')}. These fields cannot change after creation: ` +
        'delete the StorageClass when no workspace volume uses it, then run the deployment again.');
    }
  }

  const runtimeClass = readClusterResourceAsEnvironment(exec, context, root, 'runtimeclass', runtimeClassName);
  if (!runtimeClass) fail(`RuntimeClass/${runtimeClassName} is missing. ${KATA_POOL_REMEDY}`);
  const selector = Object.entries(runtimeClass.scheduling?.nodeSelector ?? {})
    .map(([key, value]) => `${key}=${value}`).join(',');
  let sandboxNodeNames = new Set();
  if (selector) {
    requireClusterPermission(exec, context, root, 'list', 'nodes',
      `check for RuntimeClass/${runtimeClassName} nodes`);
    const output = must(exec, 'kubectl', ['get', 'nodes', '--selector', selector, '--output=json',
      '--context', context], { cwd: root }, 'Could not list sandbox nodes').stdout;
    let nodes;
    try {
      nodes = JSON.parse(output).items ?? [];
    } catch {
      fail('Kubernetes returned invalid JSON for the sandbox node list.');
    }
    const schedulable = nodes.filter(node => node.spec?.unschedulable !== true &&
      node.status?.conditions?.some(condition => condition.type === 'Ready' && condition.status === 'True'));
    if (!schedulable.length) {
      fail(`No Ready, schedulable node matches RuntimeClass/${runtimeClassName} (${selector}); ` +
        `${nodes.length} matching node(s) found. ${KATA_POOL_REMEDY}`);
    }
    sandboxNodeNames = new Set(nodes.map(node => node.metadata?.name).filter(Boolean));
  }
  verifyAzureMonitorAgent(exec, context, root, log, sandboxNodeNames, auditMode);
  return { storageClassName, runtimeClassName, createStorageClass };
}

function nonNegativeQuotaCount(value) {
  if (typeof value !== 'string' || !/^(?:0|[1-9]\d*)$/.test(value)) return;
  const count = Number(value);
  return Number.isSafeInteger(count) ? count : undefined;
}

const QUOTA_BINARY_UNITS = new Map([
  ['', 1n],
  ['Ki', 1024n],
  ['Mi', 1024n ** 2n],
  ['Gi', 1024n ** 3n],
  ['Ti', 1024n ** 4n],
  ['Pi', 1024n ** 5n],
  ['Ei', 1024n ** 6n],
]);

function quotaMemoryBytes(value) {
  if (typeof value !== 'string') return;
  const match = /^(0|[1-9]\d*)(Ki|Mi|Gi|Ti|Pi|Ei)?$/.exec(value);
  if (!match) return;
  return BigInt(match[1]) * QUOTA_BINARY_UNITS.get(match[2] ?? '');
}

function quotaCpuMillicores(value) {
  if (typeof value !== 'string') return;
  const match = /^(0|[1-9]\d*)(m)?$/.exec(value);
  if (!match) return;
  return match[2] === 'm' ? BigInt(match[1]) : BigInt(match[1]) * 1000n;
}

const TEST_QUOTA_OMISSION_TARGET = 'awwus2np01';
const EXPECTED_TEST_QUOTA_API_SERVER = installTarget(TEST_QUOTA_OMISSION_TARGET)?.aksApiServer;

function quotaHardWithoutPvc(hard) {
  if (!isPlainObject(hard)) return undefined;
  const copy = { ...hard };
  delete copy.persistentvolumeclaims;
  return copy;
}

function quotaHardWithoutPreservedResources(hard) {
  const copy = quotaHardWithoutPvc(hard);
  if (copy) {
    delete copy['requests.memory'];
    delete copy['requests.cpu'];
    delete copy['limits.cpu'];
  }
  return copy;
}

function quotaLabelsObject(metadata) {
  if (!Object.hasOwn(metadata, 'labels')) return {};
  if (!isPlainObject(metadata.labels) ||
      !Object.values(metadata.labels).every(value => typeof value === 'string')) {
    return undefined;
  }
  return metadata.labels;
}

function readLiveSmokeQuota(exec, context, root) {
  const read = exec('kubectl', [
    'get', 'resourcequota', SMOKE_QUOTA_NAME, '--output=json',
    '--context', context, '--namespace', NAMESPACE,
  ], { check: false, cwd: root });
  if (read.status !== 0) {
    fail(`Could not read live ResourceQuota/${SMOKE_QUOTA_NAME}: ` +
      `${redact((read.stderr || read.stdout || `exit ${read.status}`).trim())}`);
  }
  let live;
  try { live = JSON.parse(read.stdout || ''); } catch {
    fail(`Kubernetes returned invalid JSON for ResourceQuota/${SMOKE_QUOTA_NAME}.`);
  }
  if (live?.apiVersion !== 'v1' || live.kind !== 'ResourceQuota' ||
      live.metadata?.name !== SMOKE_QUOTA_NAME || live.metadata?.namespace !== NAMESPACE ||
      live.spec?.scopes !== undefined &&
        (!Array.isArray(live.spec.scopes) || live.spec.scopes.length !== 0) ||
      live.spec?.scopeSelector !== undefined) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} evidence is incomplete, invalid, or unexpectedly scoped.`);
  }
  const liveHard = nonNegativeQuotaCount(live.status?.hard?.persistentvolumeclaims);
  const liveSpecHard = nonNegativeQuotaCount(live.spec?.hard?.persistentvolumeclaims);
  const used = nonNegativeQuotaCount(live.status?.used?.persistentvolumeclaims);
  if (liveHard === undefined || used === undefined || liveSpecHard !== liveHard) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} has invalid persistentvolumeclaims status or hard limit.`);
  }
  const liveSpecMemory = live.spec?.hard?.['requests.memory'];
  const liveStatusMemory = live.status?.hard?.['requests.memory'];
  const liveSpecMemoryBytes = quotaMemoryBytes(liveSpecMemory);
  const liveStatusMemoryBytes = quotaMemoryBytes(liveStatusMemory);
  if (liveSpecMemoryBytes === undefined || liveStatusMemoryBytes === undefined ||
      liveSpecMemory !== liveStatusMemory) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} has missing, invalid, unsupported, or disagreeing requests.memory evidence.`);
  }
  const liveSpecCpuRequests = live.spec?.hard?.['requests.cpu'];
  const liveStatusCpuRequests = live.status?.hard?.['requests.cpu'];
  const liveSpecCpuRequestsMillicores = quotaCpuMillicores(liveSpecCpuRequests);
  const liveStatusCpuRequestsMillicores = quotaCpuMillicores(liveStatusCpuRequests);
  if (liveSpecCpuRequestsMillicores === undefined || liveStatusCpuRequestsMillicores === undefined ||
      liveSpecCpuRequests !== liveStatusCpuRequests) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} has missing, invalid, unsupported, or disagreeing requests.cpu evidence.`);
  }
  const liveSpecCpuLimits = live.spec?.hard?.['limits.cpu'];
  const liveStatusCpuLimits = live.status?.hard?.['limits.cpu'];
  const liveSpecCpuLimitsMillicores = quotaCpuMillicores(liveSpecCpuLimits);
  const liveStatusCpuLimitsMillicores = quotaCpuMillicores(liveStatusCpuLimits);
  if (liveSpecCpuLimitsMillicores === undefined || liveStatusCpuLimitsMillicores === undefined ||
      liveSpecCpuLimits !== liveStatusCpuLimits) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} has missing, invalid, unsupported, or disagreeing limits.cpu evidence.`);
  }
  return {
    live,
    liveHard,
    used,
    liveSpecMemoryBytes,
    liveSpecCpuRequestsMillicores,
    liveSpecCpuLimitsMillicores,
  };
}

export function assertInstallSmokeQuota(exec, context, root, resources, {
  eligibleForTestQuotaOmission = false,
  requireTestQuotaOmissionIfHigher = false,
  alwaysOmitEligibleQuota = false,
} = {}) {
  const renderedMatches = resources.filter(resource =>
    resource?.kind === 'ResourceQuota' && resource.metadata?.name === SMOKE_QUOTA_NAME);
  if (renderedMatches.length !== 1) {
    fail(`Kustomize must render exactly one ResourceQuota/${SMOKE_QUOTA_NAME}.`);
  }
  const [rendered] = renderedMatches;
  if (rendered.apiVersion !== 'v1' || rendered.metadata?.namespace !== NAMESPACE ||
      rendered.spec?.scopes !== undefined &&
        (!Array.isArray(rendered.spec.scopes) || rendered.spec.scopes.length !== 0) ||
      rendered.spec?.scopeSelector !== undefined) {
    fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} is unexpectedly scoped or invalid.`);
  }
  const renderedHard = nonNegativeQuotaCount(rendered.spec?.hard?.persistentvolumeclaims);
  if (renderedHard === undefined) {
    fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} has invalid persistentvolumeclaims quota.`);
  }
  const renderedMemoryBytes = quotaMemoryBytes(rendered.spec?.hard?.['requests.memory']);
  if (renderedMemoryBytes === undefined) {
    fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} has invalid requests.memory quota.`);
  }
  const renderedRequestsCpuMillicores = quotaCpuMillicores(rendered.spec?.hard?.['requests.cpu']);
  if (renderedRequestsCpuMillicores === undefined) {
    fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} has invalid requests.cpu quota.`);
  }
  const renderedLimitsCpuMillicores = quotaCpuMillicores(rendered.spec?.hard?.['limits.cpu']);
  if (renderedLimitsCpuMillicores === undefined) {
    fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} has invalid limits.cpu quota.`);
  }

  const {
    live,
    liveHard,
    used,
    liveSpecMemoryBytes,
    liveSpecCpuRequestsMillicores,
    liveSpecCpuLimitsMillicores,
  } = readLiveSmokeQuota(exec, context, root);
  if (liveSpecMemoryBytes < renderedMemoryBytes) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} requests.memory is lower than rendered requests.memory; refusing candidate admission.`);
  }
  if (liveSpecCpuRequestsMillicores < renderedRequestsCpuMillicores) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} requests.cpu is lower than rendered requests.cpu; refusing candidate admission.`);
  }
  if (liveSpecCpuLimitsMillicores < renderedLimitsCpuMillicores) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} limits.cpu is lower than rendered limits.cpu; refusing candidate admission.`);
  }
  const preservesRaisedMemoryOrCpu =
    liveSpecMemoryBytes > renderedMemoryBytes ||
    liveSpecCpuRequestsMillicores > renderedRequestsCpuMillicores ||
    liveSpecCpuLimitsMillicores > renderedLimitsCpuMillicores;
  const omitQuota = eligibleForTestQuotaOmission &&
    (alwaysOmitEligibleQuota || liveHard > renderedHard || preservesRaisedMemoryOrCpu);
  if (omitQuota) {
    const renderedLabels = isPlainObject(rendered.metadata) ? quotaLabelsObject(rendered.metadata) : undefined;
    if (!Object.keys(rendered).every(key =>
          key === 'apiVersion' || key === 'kind' || key === 'metadata' || key === 'spec') ||
        !isPlainObject(rendered.metadata) ||
        !Object.keys(rendered.metadata).every(key => key === 'name' || key === 'namespace' || key === 'labels') ||
        renderedLabels === undefined ||
        !isPlainObject(rendered.spec) ||
        !Object.keys(rendered.spec).every(key => key === 'hard' || key === 'scopes') ||
        !isPlainObject(rendered.spec.hard)) {
      fail(`Rendered ResourceQuota/${SMOKE_QUOTA_NAME} does not match the expected unscoped quota shape.`);
    }
    const liveLabels = quotaLabelsObject(live.metadata);
    if (liveLabels === undefined || !isDeepStrictEqual(liveLabels, renderedLabels)) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} labels differ from rendered quota.`);
    }
    if (!isPlainObject(live.spec?.hard) || !isPlainObject(live.status?.hard) ||
        !isDeepStrictEqual(live.spec.hard, live.status.hard)) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} spec.hard and status.hard do not agree.`);
    }
    const renderedOtherHard = quotaHardWithoutPreservedResources(rendered.spec.hard);
    const liveOtherHard = quotaHardWithoutPreservedResources(live.spec.hard);
    if (!isDeepStrictEqual(liveOtherHard, renderedOtherHard)) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} differs from rendered quota outside persistentvolumeclaims.`);
    }
    if (preservesRaisedMemoryOrCpu && !alwaysOmitEligibleQuota && liveHard < renderedHard) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} persistentvolumeclaims limit ${liveHard} ` +
        `is below rendered limit ${renderedHard}; refusing raised-quota omission.`);
    }
    const uid = live.metadata?.uid;
    if (typeof uid !== 'string' || uid.length === 0) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} is missing metadata.uid.`);
    }
    if (used + 1 > liveHard) {
      fail(`The install smoke check needs one persistentvolumeclaim, but ResourceQuota/${SMOKE_QUOTA_NAME} ` +
        `has ${used} in use and an effective hard limit of ${liveHard} (live ${liveHard}, rendered ${renderedHard}). ` +
        'Retained workspaces still count. Obtain approved capacity or owner-authorized workspace cleanup, then rerun.');
    }
    return {
      used,
      liveHard,
      renderedHard,
      omitQuota: true,
      uid,
      renderedOtherHard,
      renderedLabels,
      preservesRaisedMemoryOrCpu,
      liveSpecMemoryBytes,
      liveSpecCpuRequestsMillicores,
      liveSpecCpuLimitsMillicores,
      liveSpecHard: structuredClone(live.spec.hard),
      liveStatusHard: structuredClone(live.status.hard),
    };
  }
  if (used + 1 > liveHard || used + 1 > renderedHard) {
    const limit = Math.min(liveHard, renderedHard);
    fail(`The install smoke check needs one persistentvolumeclaim, but ResourceQuota/${SMOKE_QUOTA_NAME} ` +
      `has ${used} in use and an effective hard limit of ${limit} (live ${liveHard}, rendered ${renderedHard}). ` +
      'Retained workspaces still count. Obtain approved capacity or owner-authorized workspace cleanup, then rerun.');
  }
  if (requireTestQuotaOmissionIfHigher && liveHard > renderedHard) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} persistentvolumeclaims limit ${liveHard} ` +
      `exceeds rendered limit ${renderedHard}, but the required omission evidence is invalid; refusing candidate admission.`);
  }
  if (preservesRaisedMemoryOrCpu) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} requests.memory or CPU exceeds rendered quota, ` +
      'but the required omission evidence is invalid; refusing candidate admission.');
  }
  return { used, liveHard, renderedHard };
}

function verifyPreservedTestQuota(exec, context, root, preserved, {
  requireExactLimit = preserved.requireExactLimit === true,
} = {}) {
  const {
    live,
    liveHard,
    used,
    liveSpecMemoryBytes,
    liveSpecCpuRequestsMillicores,
    liveSpecCpuLimitsMillicores,
  } = readLiveSmokeQuota(exec, context, root);
  if (live.metadata?.uid !== preserved.uid) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} UID changed from ${preserved.uid} to ${live.metadata?.uid ?? 'none'}; refusing workload apply.`);
  }
  const liveLabels = quotaLabelsObject(live.metadata);
  if (liveLabels === undefined || !isDeepStrictEqual(liveLabels, preserved.renderedLabels)) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} labels changed; refusing workload apply.`);
  }
  if (!isPlainObject(live.spec?.hard) || !isPlainObject(live.status?.hard) ||
      !isDeepStrictEqual(live.spec.hard, live.status.hard)) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} spec.hard and status.hard no longer agree; refusing workload apply.`);
  }
  if (preserved.preservesRaisedMemoryOrCpu) {
    if (!isDeepStrictEqual(live.spec.hard, preserved.liveSpecHard) ||
        !isDeepStrictEqual(live.status.hard, preserved.liveStatusHard) ||
        liveSpecMemoryBytes !== preserved.liveSpecMemoryBytes ||
        liveSpecCpuRequestsMillicores !== preserved.liveSpecCpuRequestsMillicores ||
        liveSpecCpuLimitsMillicores !== preserved.liveSpecCpuLimitsMillicores) {
      fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} hard fields changed while preserving raised requests.memory or CPU; refusing workload apply.`);
    }
  } else if (!isDeepStrictEqual(quotaHardWithoutPreservedResources(live.spec.hard), preserved.renderedOtherHard) ||
      liveSpecMemoryBytes !== preserved.liveSpecMemoryBytes ||
      liveSpecCpuRequestsMillicores !== preserved.liveSpecCpuRequestsMillicores ||
      liveSpecCpuLimitsMillicores !== preserved.liveSpecCpuLimitsMillicores) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} changed outside persistentvolumeclaims; refusing workload apply.`);
  }
  if (liveHard !== preserved.liveHard && requireExactLimit) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} persistentvolumeclaims limit changed from ${preserved.liveHard} to ${liveHard}; refusing workload apply.`);
  }
  if (liveHard < preserved.liveHard && !requireExactLimit) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} persistentvolumeclaims limit decreased from ${preserved.liveHard} to ${liveHard}; refusing workload apply.`);
  }
  if (used + 1 > liveHard) {
    fail(`Live ResourceQuota/${SMOKE_QUOTA_NAME} no longer has a free persistentvolumeclaim slot (${used}/${liveHard}); refusing workload apply.`);
  }
}

function isMaintenanceLeaseAbsent(exec, context, root) {
  const leaseRead = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { check: false, cwd: root });
  return leaseRead.status !== 0 && /NotFound/i.test(leaseRead.stderr ?? '');
}

function isDeploymentReadyAndAvailableAtCurrentGeneration(deployment) {
  if (!deployment || typeof deployment !== 'object') return false;
  const replicas = deployment.spec?.replicas;
  const generation = deployment.metadata?.generation;
  if (!Number.isSafeInteger(replicas) || replicas <= 0 ||
      !Number.isInteger(generation) || generation <= 0 ||
      deployment.status?.observedGeneration !== generation) {
    return false;
  }
  if (deployment.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !== undefined) {
    return false;
  }
  const conditions = Array.isArray(deployment.status?.conditions) ? deployment.status.conditions : [];
  if (conditions.some(c => c?.type === 'Progressing' && c?.status === 'False' && c?.reason === 'ProgressDeadlineExceeded')) {
    return false;
  }
  const availableCondition = conditions.find(c => c?.type === 'Available');
  if (availableCondition && availableCondition.status !== 'True') {
    return false;
  }
  return deployment.status?.replicas === replicas &&
    deployment.status?.updatedReplicas === replicas &&
    deployment.status?.readyReplicas === replicas &&
    deployment.status?.availableReplicas === replicas;
}

function verifyRecoveredFreshQuotaOwnerDeployments(exec, context, root, stateData) {
  for (const name of ['environment', 'orchestrator']) {
    const expectedUid = stateData?.[`ownerUpgrade.deployment.${name}.uid`];
    const replicasValue = stateData?.[`ownerUpgrade.deployment.${name}.replicas`];
    if (typeof expectedUid !== 'string' ||
        !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(expectedUid) ||
        typeof replicasValue !== 'string' || !/^(?:0|[1-9]\d*)$/.test(replicasValue)) {
      fail(`Recovered startup refusal requires the recorded deployment/${name} UID and replica count.`);
    }
    const live = readExistingDeployment(exec, context, root, name);
    if (live?.metadata?.uid !== expectedUid ||
        live?.spec?.replicas !== Number(replicasValue) ||
        !isDeploymentReadyAndAvailableAtCurrentGeneration(live)) {
      fail(`deployment/${name} does not match the recovered startup refusal UID, replicas, and current ready state.`);
    }
  }
}

function verifyRecordedOwnerDeployments(exec, context, root, stateData) {
  for (const name of ['environment', 'orchestrator', 'events-and-sessions']) {
    const expectedUid = stateData?.[`ownerUpgrade.deployment.${name}.uid`];
    const expectedReplicas = stateData?.[`ownerUpgrade.deployment.${name}.replicas`];
    const expectedTemplateSha256 =
      stateData?.[`ownerUpgrade.deployment.${name}.originalTemplateSha256`];
    const live = readExistingDeployment(exec, context, root, name);
    const liveTemplateSha256 = createHash('sha256')
      .update(JSON.stringify(live?.spec?.template ?? null))
      .digest('hex');
    if (live?.metadata?.uid !== expectedUid ||
        live?.spec?.replicas !== Number(expectedReplicas) ||
        liveTemplateSha256 !== expectedTemplateSha256 ||
        !isDeploymentReadyAndAvailableAtCurrentGeneration(live)) {
      fail(
        `deployment/${name} does not match the recorded original UID, replicas, template, and ready state.`,
      );
    }
  }
}

function verifyExpiredRecordedResumeLease(exec, context, root, stateData, now) {
  const read = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context,
    '--output=json',
  ], { check: false, cwd: root });
  if (read.status !== 0) {
    fail(`Same-original recorded resume requires an existing expired Lease/${MAINTENANCE_LEASE_NAME}.`);
  }
  let lease;
  try { lease = JSON.parse(read.stdout || '{}'); } catch {
    fail(`Kubernetes returned invalid JSON for Lease/${MAINTENANCE_LEASE_NAME}.`);
  }
  const holder = lease.spec?.holderIdentity;
  const duration = Number(lease.spec?.leaseDurationSeconds) * 1000;
  const renewed = Date.parse(lease.spec?.renewTime ?? lease.spec?.acquireTime ?? '');
  if (!lease.metadata?.uid || !lease.metadata?.resourceVersion ||
      holder !== stateData?.['ownerUpgrade.holder'] ||
      !Number.isFinite(duration) || duration <= 0 ||
      !Number.isFinite(renewed) || now() < renewed + duration) {
    fail(
      `Same-original recorded resume requires the original expired Lease/${MAINTENANCE_LEASE_NAME} holder.`,
    );
  }
}

const AZURE_MONITOR_REMEDY = 'Run the infrastructure deployment (node scripts/azure/deploy.mjs --execute) to enable ' +
  'the AKS Azure Monitor add-on, wait until DaemonSet/ama-logs is ready, then run this deployment again.';
const REGION_LABEL = 'topology.kubernetes.io/region';

/**
 * Requires DaemonSet/ama-logs to be settled and ready unless it is missing on a non-empty cluster whose nodes
 * all have region labels matching `^[a-z0-9]+euap$` (case-insensitive), or it is settled with the desired
 * number of owned pods and at least one unready pod, all on sandbox nodes. The sandbox-node exception logs a warning.
 */
function verifyAzureMonitorAgent(exec, context, root, log, sandboxNodeNames, auditMode) {
  const permission = exec('kubectl', ['auth', 'can-i', 'get', 'daemonsets.apps/ama-logs',
    '--namespace', 'kube-system', '--context', context], { check: false, cwd: root });
  if (permission.status !== 0 || permission.stdout.trim().toLowerCase() !== 'yes') {
    fail('The selected identity cannot get daemonsets.apps/ama-logs in namespace kube-system; ' +
      'this permission is required to check the AKS Azure Monitor add-on.');
  }
  const output = must(exec, 'kubectl', ['get', 'daemonset', 'ama-logs', '--namespace', 'kube-system',
    '--ignore-not-found=true', '--output=json', '--context', context], { cwd: root },
  'Could not read DaemonSet/ama-logs').stdout;
  if (!output.trim()) {
    if (canaryRegionCluster(exec, context, root)) {
      if (auditMode !== 'off') {
        fail('AgentHost egress audit requires DaemonSet/ama-logs, but it is missing on this canary-region cluster.');
      }
      log('Warning: DaemonSet/ama-logs is missing and every node is in a canary (EUAP) region. The AKS Azure Monitor ' +
        'add-on is not available in this layout; Container Insights, ContainerNetworkLogs, and egress audit data ' +
        'are not collected.');
      return;
    }
    fail(`DaemonSet/ama-logs is missing in namespace kube-system. ${AZURE_MONITOR_REMEDY}`);
  }
  let daemonSet;
  try {
    daemonSet = JSON.parse(output);
  } catch {
    fail('Kubernetes returned invalid JSON for DaemonSet/ama-logs.');
  }
  const status = daemonSet.status ?? {};
  const desired = status.desiredNumberScheduled ?? 0;
  const notReady = `DaemonSet/ama-logs is not ready (${status.numberReady ?? 0}/${desired} ready).`;
  const settled = desired >= 1 && status.updatedNumberScheduled === desired &&
    (status.observedGeneration ?? 0) >= (daemonSet.metadata?.generation ?? 1);
  if (settled && status.numberReady === desired && status.numberAvailable === desired) {
    if (auditMode !== 'off') {
      if (!sandboxNodeNames.size) {
        fail('AgentHost egress audit requires sandbox nodes selected by the RuntimeClass.');
      }
      const missing = sandboxNodesWithoutReadyAmaLogs(exec, context, root, daemonSet, sandboxNodeNames);
      if (missing.length) {
        fail('AgentHost egress audit requires a ready, DaemonSet-owned ama-logs pod on every sandbox node; ' +
          `missing or unready on: ${missing.join(', ')}. ${AZURE_MONITOR_REMEDY}`);
      }
    }
    return;
  }
  if (!settled || !sandboxNodeNames.size) fail(`${notReady} ${AZURE_MONITOR_REMEDY}`);
  const skipped = sandboxOnlyUnreadyNodes(exec, context, root, daemonSet, sandboxNodeNames, notReady);
  if (!skipped) fail(`${notReady} ${AZURE_MONITOR_REMEDY}`);
  if (auditMode !== 'off') {
    fail(`${notReady} AgentHost egress audit requires DaemonSet/ama-logs to be ready on sandbox nodes. ` +
      AZURE_MONITOR_REMEDY);
  }
  log(`Warning: DaemonSet/ama-logs is not ready on sandbox node(s) ${skipped.join(', ')}. The agent is ready on ` +
    'every other node. This is a known AKS add-on failure on Kata VM isolation nodes. Container Insights, ' +
    'ContainerNetworkLogs, and egress audit data from these nodes are not collected.');
}

/**
 * Returns the sorted sandbox node names that have an unready agent pod, when every agent pod exists and only
 * pods on sandbox nodes are unready. Returns undefined in every other case.
 */
function sandboxOnlyUnreadyNodes(exec, context, root, daemonSet, sandboxNodeNames, notReady) {
  const owned = listOwnedAmaLogsPods(exec, context, root, daemonSet, notReady);
  if (!owned || owned.length !== daemonSet.status.desiredNumberScheduled) return undefined;
  const unready = owned.filter(pod => !pod.status?.conditions?.some(condition =>
    condition.type === 'Ready' && condition.status === 'True'));
  if (!unready.length || unready.some(pod => !sandboxNodeNames.has(pod.spec?.nodeName))) return undefined;
  return [...new Set(unready.map(pod => pod.spec.nodeName))].sort();
}

function sandboxNodesWithoutReadyAmaLogs(exec, context, root, daemonSet, sandboxNodeNames) {
  const owned = listOwnedAmaLogsPods(exec, context, root, daemonSet, 'AgentHost egress audit readiness check failed.');
  const readyNodes = new Set((owned ?? [])
    .filter(pod => pod.status?.conditions?.some(condition =>
      condition.type === 'Ready' && condition.status === 'True'))
    .map(pod => pod.spec?.nodeName)
    .filter(Boolean));
  return [...sandboxNodeNames].filter(nodeName => !readyNodes.has(nodeName)).sort();
}

function listOwnedAmaLogsPods(exec, context, root, daemonSet, notReady) {
  const permission = exec('kubectl', ['auth', 'can-i', 'list', 'pods', '--namespace', 'kube-system',
    '--context', context], { check: false, cwd: root });
  if (permission.status !== 0 || permission.stdout.trim().toLowerCase() !== 'yes') {
    fail(`${notReady} The selected identity cannot list pods in namespace kube-system; this permission is ` +
      'required to check ama-logs pod readiness on sandbox nodes.');
  }
  const labels = Object.entries(daemonSet.spec?.selector?.matchLabels ?? {})
    .map(([key, value]) => `${key}=${value}`).join(',');
  if (!labels || !daemonSet.metadata?.uid) return undefined;
  const output = must(exec, 'kubectl', ['get', 'pods', '--namespace', 'kube-system', '--selector', labels,
    '--output=json', '--context', context], { cwd: root }, 'Could not list ama-logs pods').stdout;
  let pods;
  try {
    pods = JSON.parse(output).items;
  } catch {
    fail('Kubernetes returned invalid JSON for the ama-logs pod list.');
  }
  if (!Array.isArray(pods)) return undefined;
  return pods.filter(pod => pod.metadata?.ownerReferences?.some(owner => owner.uid === daemonSet.metadata.uid));
}

/** True only when the unfiltered node list is not empty and every node has a canary-region label. */
function canaryRegionCluster(exec, context, root) {
  requireClusterPermission(exec, context, root, 'list', 'nodes', 'check the cluster region');
  const output = must(exec, 'kubectl', ['get', 'nodes', '--output=json', '--context', context], { cwd: root },
    'Could not list nodes').stdout;
  let nodes;
  try {
    nodes = JSON.parse(output).items;
  } catch {
    fail('Kubernetes returned invalid JSON for the node list.');
  }
  return Array.isArray(nodes) && nodes.length > 0 &&
    nodes.every(node => /^[a-z0-9]+euap$/i.test(node.metadata?.labels?.[REGION_LABEL] ?? ''));
}

function requireClusterPermission(exec, context, root, verb, resource, purpose) {
  const permission = exec('kubectl', ['auth', 'can-i', verb, resource, '--context', context],
    { check: false, cwd: root });
  if (permission.status !== 0 || permission.stdout.trim().toLowerCase() !== 'yes') {
    fail(`The selected identity cannot ${verb} ${resource} at cluster scope; ` +
      `this permission is required to ${purpose}.`);
  }
}

async function availableLoopbackPort() {
  const server = createServer();
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}

export async function deleteKubernetesResourceWithPreconditions(
  { context, baseArgs = [], root, apiPath, uid, resourceVersion, resourceLabel = 'resource' },
  overrides = {},
) {
  const port = await (overrides.availableLoopbackPort ?? availableLoopbackPort)();
  const proxyArgs = [
    'proxy', `--port=${port}`, '--address=127.0.0.1',
    ...(context ? ['--context', context] : []),
    ...baseArgs,
  ];
  const proxy = (overrides.spawn ?? spawn)('kubectl', proxyArgs, {
    cwd: root, stdio: 'ignore', windowsHide: true,
  });
  const request = overrides.fetch ?? fetch;
  let spawnError;
  proxy.once('error', error => { spawnError = error; });
  const baseUrl = `http://127.0.0.1:${port}`;

  try {
    let ready = false;
    for (let attempt = 0; attempt < 40; attempt += 1) {
      if (spawnError) throw new Error(`Could not start kubectl proxy: ${spawnError.message}`);
      if (proxy.exitCode !== null) throw new Error('kubectl proxy stopped before it became ready.');
      try {
        const response = await request(`${baseUrl}/version`, { signal: AbortSignal.timeout(250) });
        await response.arrayBuffer();
        if (response.ok) {
          ready = true;
          break;
        }
      } catch {
        await new Promise(resolve => setTimeout(resolve, 100));
      }
    }
    if (!ready) throw new Error('kubectl proxy did not become ready.');
    // kubectl delete has no precondition flag; its authenticated proxy accepts Kubernetes DeleteOptions.
    const response = await request(`${baseUrl}${apiPath}`, {
      method: 'DELETE',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({
        apiVersion: 'v1',
        kind: 'DeleteOptions',
        preconditions: { uid, resourceVersion },
      }),
      signal: AbortSignal.timeout(10_000),
    });
    if (!response.ok) {
      throw new Error(`Kubernetes rejected the version-guarded ${resourceLabel} delete (HTTP ${response.status}).`);
    }
  } finally {
    if (proxy.exitCode === null && proxy.signalCode === null) {
      const closed = new Promise(resolve => proxy.once('close', resolve));
      proxy.kill();
      await closed;
    }
  }
}

export async function deleteContainerNetworkLog({ context, root, uid, resourceVersion }, overrides = {}) {
  return deleteKubernetesResourceWithPreconditions({
    context,
    root,
    apiPath: `/apis/acn.azure.com/v1alpha1/containernetworklogs/${EGRESS_AUDIT_COLLECTOR}`,
    uid,
    resourceVersion,
    resourceLabel: 'collector',
  }, overrides);
}

function agentHostEgressCollector(auditMode) {
  if (!['allowed', 'denied'].includes(auditMode)) {
    fail('AgentHost egress audit collector requires allowed or denied mode.');
  }
  return {
    apiVersion: 'acn.azure.com/v1alpha1',
    kind: 'ContainerNetworkLog',
    metadata: {
      name: EGRESS_AUDIT_COLLECTOR,
      labels: { [EGRESS_AUDIT_LABEL]: EGRESS_AUDIT_OWNER },
    },
    spec: {
      includefilters: [{
        name: 'agenthost-egress',
        from: {
          namespacedPod: ['agentweaver/'],
          labelSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
        },
        protocol: ['tcp', 'udp', 'dns'],
        verdict: auditMode === 'denied' ? ['dropped'] : ['dropped', 'forwarded'],
      }],
      aggregation: { additionalFields: ['source.labels', 'IP.destination', 'destination_names'] },
    },
  };
}

function stampEnvironmentEgressAudit(
  resources, auditMode, workspaceId, updateEnvironment, liveEnvironmentConfig) {
  const runtime = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
  const enabled = 'Environment__EgressAudit__ContainerNetworkLogs__Enabled';
  const resourceId = 'Environment__EgressAudit__ContainerNetworkLogs__ClusterResourceId';
  const workspace = 'Environment__EgressAudit__ContainerNetworkLogs__WorkspaceId';
  const auditKeys = [enabled, resourceId, workspace];
  if (!runtime?.data) fail(`ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} is missing runtime data.`);
  if (!updateEnvironment) {
    for (const key of auditKeys) {
      if (typeof liveEnvironmentConfig?.data?.[key] === 'string') {
        runtime.data[key] = liveEnvironmentConfig.data[key];
      } else {
        delete runtime.data[key];
      }
    }
    return;
  }
  if (!runtime.data[resourceId]) {
    fail(`ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} must name the AgentHost egress audit cluster.`);
  }
  runtime.data[enabled] = auditMode === 'off' ? 'false' : 'true';
  if (auditMode === 'off') {
    delete runtime.data[workspace];
    return;
  }
  if (!GUID.test(workspaceId ?? '')) {
    fail('--log-analytics-workspace-id is required when AgentHost egress audit is enabled.');
  }
  runtime.data[workspace] = workspaceId;
}

async function reconcileAgentHostEgressCollector(exec, context, root, auditMode, log,
  deleteCollector = deleteContainerNetworkLog, dryRun = false) {
  const resources = must(exec, 'kubectl', ['api-resources', '--api-group=acn.azure.com', '--output=name',
    '--context', context], { cwd: root }, 'Could not discover ACNS container network logs').stdout
    .split(/\s+/).filter(Boolean);
  const available = resources.includes(EGRESS_AUDIT_API_RESOURCE);
  if (!available) {
    if (auditMode === 'off') return;
    fail('The ACNS ContainerNetworkLog API is unavailable; enable ACNS observability before the workload deploy.');
  }

  requireClusterPermission(exec, context, root, 'get', EGRESS_AUDIT_API_RESOURCE,
    'inspect the AgentHost egress collector');
  const read = must(exec, 'kubectl', ['get', EGRESS_AUDIT_API_RESOURCE, EGRESS_AUDIT_COLLECTOR,
    '--ignore-not-found=true', '--output=json', '--context', context], { cwd: root },
  'Could not read the AgentHost egress collector');
  let existing;
  if (read.stdout.trim()) {
    try { existing = JSON.parse(read.stdout); } catch { fail('Kubernetes returned invalid AgentHost egress collector JSON.'); }
  }
  const owned = existing?.metadata?.labels?.[EGRESS_AUDIT_LABEL] === EGRESS_AUDIT_OWNER;
  if (existing && !owned) {
    if (auditMode !== 'off') fail(`ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR} is not managed by Agentweaver.`);
    log(`Kept unowned ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR}.`);
    return;
  }
  if (auditMode === 'off') {
    if (!existing) return;
    requireClusterPermission(exec, context, root, 'delete', EGRESS_AUDIT_API_RESOURCE,
      'remove the Agentweaver egress collector');
    const { uid, resourceVersion } = existing.metadata ?? {};
    if (typeof uid !== 'string' || !uid || typeof resourceVersion !== 'string' || !resourceVersion) {
      fail(`ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR} has no UID or resourceVersion; refusing to delete it.`);
    }
    if (dryRun) return;
    await deleteCollector({ context, root, uid, resourceVersion });
    log(`Removed ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR}.`);
    return;
  }

  const desired = agentHostEgressCollector(auditMode);
  if (!existing) {
    requireClusterPermission(exec, context, root, 'create', EGRESS_AUDIT_API_RESOURCE,
      'create the AgentHost egress collector');
    if (dryRun) {
      must(exec, 'kubectl', ['create', '--dry-run=server', '--filename', '-', '--context', context],
        { cwd: root, input: stringify(desired) },
        'The AgentHost egress collector create is not admitted');
      return;
    }
    must(exec, 'kubectl', ['create', '--filename', '-', '--context', context], { cwd: root,
      input: stringify(desired) }, 'Could not create the AgentHost egress collector');
    log(`Created ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR} in ${auditMode} mode.`);
    return;
  }

  const { uid, resourceVersion } = existing.metadata ?? {};
  if (typeof uid !== 'string' || !uid || typeof resourceVersion !== 'string' || !resourceVersion) {
    fail(`ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR} has no UID or resourceVersion; refusing to update it.`);
  }
  requireClusterPermission(exec, context, root, 'patch', EGRESS_AUDIT_API_RESOURCE,
    'reconcile the AgentHost egress collector');
  const ownerLabelPath = `/metadata/labels/${EGRESS_AUDIT_LABEL.replace(/~/g, '~0').replace(/\//g, '~1')}`;
  const patch = [
    { op: 'test', path: '/metadata/uid', value: uid },
    { op: 'test', path: '/metadata/resourceVersion', value: resourceVersion },
    { op: 'test', path: ownerLabelPath, value: EGRESS_AUDIT_OWNER },
    { op: 'replace', path: '/spec', value: desired.spec },
  ];
  if (dryRun) {
    must(exec, 'kubectl', ['patch', EGRESS_AUDIT_API_RESOURCE, EGRESS_AUDIT_COLLECTOR,
      '--dry-run=server', '--type=json', '--patch', JSON.stringify(patch), '--context', context], { cwd: root },
    'Could not validate AgentHost egress collector reconciliation');
    return;
  }
  must(exec, 'kubectl', ['patch', EGRESS_AUDIT_API_RESOURCE, EGRESS_AUDIT_COLLECTOR,
    '--type=json', '--patch', JSON.stringify(patch), '--context', context], { cwd: root },
  'Could not reconcile the AgentHost egress collector');
  log(`Reconciled ContainerNetworkLog/${EGRESS_AUDIT_COLLECTOR} in ${auditMode} mode.`);
}

function smokePodFailure(pod) {
  const scheduled = pod.status?.conditions?.find(condition => condition.type === 'PodScheduled');
  if (scheduled?.status === 'False') return `not scheduled: ${scheduled.reason ?? ''} ${scheduled.message ?? ''}`.trim();
  const waiting = pod.status?.containerStatuses?.find(status => status.state?.waiting)?.state.waiting;
  if (waiting) return `waiting: ${waiting.reason ?? ''} ${waiting.message ?? ''}`.trim();
  return `phase ${pod.status?.phase ?? 'unknown'}`;
}

const SMOKE_FAILURES = {
  dns: 'could not resolve environment.agentweaver.svc.cluster.local; check cluster DNS and the AgentHost DNS egress rules',
  'environment-connect': 'could not open TCP 8443 to Environment; check the agenthost-egress and ' +
    'environment-agenthost-ingress network policies',
  'storage-write': 'could not write and read a file on the workspace volume',
  'storage-symlink': 'could not create a symbolic link on the workspace volume; the mfsymlinks mount option is missing',
  'storage-owner': 'workspace files are not owned by UID 1000; check the uid and gid mount options',
  'egress-deny': 'the denied AgentHost smoke connection reached 192.0.2.1:443',
};

/**
 * Returns one keyless probe URL (`<BaseUrl path>/models`) for each BYOK endpoint host in the applied
 * AgentHost runtime map. It reads only the configured BaseUrls, not the egress policy, and drops
 * any query string or fragment so that no value from them reaches the network.
 */
export function byokEndpointProbeUrls(resources) {
  const runtimeConfig = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === AGENTHOST_RUNTIME_CONFIG);
  let bindings;
  try {
    bindings = JSON.parse(runtimeConfig?.data?.['appsettings.json'])?.AgentHost?.ModelBindings ?? {};
  } catch {
    fail(`ConfigMap/${AGENTHOST_RUNTIME_CONFIG} must contain valid appsettings.json.`);
  }
  const urls = new Map();
  for (const [reference, binding] of Object.entries(bindings)) {
    if (binding?.SourceMode !== 'Byok') continue;
    let endpoint;
    try {
      endpoint = new URL(binding.Provider?.BaseUrl);
    } catch {
      endpoint = undefined;
    }
    if (!endpoint || endpoint.protocol !== 'https:' || endpoint.username || endpoint.password ||
        !DNS_NAME.test(endpoint.hostname)) {
      fail(`BYOK model binding ${reference} must use an HTTPS BaseUrl with a DNS host name.`);
    }
    if (!urls.has(endpoint.host)) {
      urls.set(endpoint.host, `${endpoint.origin}${endpoint.pathname.replace(/\/+$/, '')}/models`);
    }
  }
  return [...urls.values()];
}

// The fragment removes the suffix git adds, so libcurl sends GET <url>.
export const BYOK_SMOKE_LOOP = [
  'for url in "$@"; do',
  '  host="${url#https://}"; host="${host%%/*}"',
  '  status="$(GIT_TRACE_CURL=1 GIT_TRACE_CURL_NO_DATA=1 GIT_TERMINAL_PROMPT=0 GIT_ASKPASS=/bin/false ' +
    'GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null timeout 30 git ls-remote "$url#" 2>&1 >/dev/null ' +
    String.raw`| awk '$3 == "=>" && $4 == "Send" && $5 == "header:" && $NF ~ /^HTTP\/[0-9.]+$/ && $6 ~ /^[A-Z]+$/ { get = ($6 == "GET"); next } get && $3 == "<=" && $4 == "Recv" && $5 == "header:" && $6 ~ /^HTTP\/[0-9.]+$/ && $7 ~ /^[2-5][0-9][0-9]$/ { print $7; exit }')"`,
  '  [ -n "$status" ] || fail "byok:$host"',
  '  echo "SMOKE_BYOK $host $status"',
  'done',
].join('\n');

/**
 * Starts a short-lived pod with the AgentHost labels, sandbox RuntimeClass, and a workspace volume.
 * The pod uses the same network policies as real AgentHost pods. It has no token, Secret, or settings.
 */
async function runInstallSmokeCheck(
  exec, context, root, prerequisites, image, probeUrls, auditMode, sleep, log, guardedCoreOwner = false,
) {
  const name = `agentweaver-install-smoke-${randomUUID().slice(0, 8)}`;
  const selector = `${SMOKE_LABEL}=true`;
  kubectl(exec, context, ['delete', 'pods,persistentvolumeclaims', '--selector', selector,
    '--ignore-not-found=true', '--wait=false'], root, 'Could not delete earlier install smoke check resources');
  const labels = {
    'app.kubernetes.io/name': 'agenthost',
    'agentweaver.io/service': 'agenthost',
    'agentweaver.io/workload': 'agenthost',
    'agentweaver.io/identity-client': 'true',
    [SMOKE_LABEL]: 'true',
    ...(auditMode === 'off' ? {} : { 'agentweaver.dev/sandbox-owner': SMOKE_OWNER_LABEL }),
  };
  const script = [
    'fail() { echo "SMOKE_FAIL $1"; exit 1; }',
    'getent hosts environment.agentweaver.svc.cluster.local >/dev/null || fail dns',
    'timeout 10 bash -c ": </dev/tcp/environment.agentweaver.svc.cluster.local/8443" || fail environment-connect',
    'echo ok > /workspace/smoke.txt && [ "$(cat /workspace/smoke.txt)" = ok ] || fail storage-write',
    'ln -s smoke.txt /workspace/smoke-link && [ "$(cat /workspace/smoke-link)" = ok ] || fail storage-symlink',
    '[ "$(stat -c %u /workspace/smoke.txt)" = 1000 ] || fail storage-owner',
    ...(auditMode === 'off' ? [] : [
      `echo "SMOKE_EGRESS_PROBE ${SMOKE_OWNER_LABEL} 192.0.2.1:443"`,
      'timeout 5 bash -c ": </dev/tcp/192.0.2.1/443" >/dev/null 2>&1 && fail egress-deny',
    ]),
    BYOK_SMOKE_LOOP,
    'echo SMOKE_OK',
  ].join('\n');
  const manifest = {
    apiVersion: 'v1',
    kind: 'List',
    items: [{
      apiVersion: 'v1',
      kind: 'PersistentVolumeClaim',
      metadata: { name, namespace: NAMESPACE, labels: { [SMOKE_LABEL]: 'true' } },
      spec: {
        accessModes: ['ReadWriteMany'],
        storageClassName: prerequisites.storageClassName,
        resources: { requests: { storage: '1Gi' } },
      },
    }, {
      apiVersion: 'v1',
      kind: 'Pod',
      metadata: { name, namespace: NAMESPACE, labels },
      spec: {
        runtimeClassName: prerequisites.runtimeClassName,
        restartPolicy: 'Never',
        automountServiceAccountToken: false,
        enableServiceLinks: false,
        activeDeadlineSeconds: SMOKE_POD_DEADLINE_SECONDS,
        securityContext: {
          runAsUser: 1000,
          runAsGroup: 1000,
          fsGroup: 1000,
          runAsNonRoot: true,
          seccompProfile: { type: 'RuntimeDefault' },
        },
        containers: [{
          name: 'smoke',
          image,
          command: ['/bin/bash', '-c', script, 'smoke', ...probeUrls],
          resources: {
            requests: { cpu: '100m', memory: '128Mi' },
            limits: { cpu: '250m', memory: '256Mi' },
          },
          securityContext: {
            allowPrivilegeEscalation: false,
            readOnlyRootFilesystem: true,
            capabilities: { drop: ['ALL'] },
          },
          volumeMounts: [{ name: 'workspace', mountPath: '/workspace' }],
        }],
        volumes: [{ name: 'workspace', persistentVolumeClaim: { claimName: name } }],
      },
    }],
  };
  log(`Starting install smoke check pod ${name} with RuntimeClass/${prerequisites.runtimeClassName}.`);
  try {
    const created = exec('kubectl', ['create', '--filename', '-', '--context', context, '--namespace', NAMESPACE],
      { check: false, cwd: root, input: stringify(manifest) });
    if (created.status !== 0) {
      const diagnostic = (created.stderr || created.stdout || `exit ${created.status}`).trim();
      if (/exceeded quota/i.test(diagnostic)) {
        if (guardedCoreOwner && /persistentvolumeclaims/i.test(diagnostic)) {
          fail('The namespace ResourceQuota has no room for the install smoke check (1 pod, 1 PVC, ' +
            '100m CPU, 128Mi memory). Retained workspaces still count. Obtain approved capacity or owner-authorized ' +
            `workspace cleanup, then run the deployment again. Kubernetes admission refused the claim: ${diagnostic}`);
        }
        fail('The namespace ResourceQuota has no room for the install smoke check (1 pod, 1 PVC, ' +
          `100m CPU, 128Mi memory). Wait for running sandboxes to finish, then run the deployment again: ${diagnostic}`);
      }
      fail(`Could not create the install smoke check: ${diagnostic}`);
    }
    let pod;
    for (let poll = 0; poll < SMOKE_POLLS; poll += 1) {
      const output = kubectl(exec, context, ['get', 'pod', name, '--output=json'], root,
        'Could not read the install smoke check pod').stdout;
      try {
        pod = JSON.parse(output);
      } catch {
        fail('Kubernetes returned invalid JSON for the install smoke check pod.');
      }
      if (['Succeeded', 'Failed'].includes(pod.status?.phase)) break;
      await sleep(SMOKE_POLL_MILLISECONDS);
    }
    const phase = pod?.status?.phase;
    if (!['Succeeded', 'Failed'].includes(phase)) {
      fail(`The install smoke check pod did not finish in ${SMOKE_POLLS * SMOKE_POLL_MILLISECONDS / 60000} ` +
        `minutes (${smokePodFailure(pod ?? {})}). Check the Kata node pool and StorageClass/` +
        `${prerequisites.storageClassName}.`);
    }
    const logs = kubectl(exec, context, ['logs', `pod/${name}`], root,
      'Could not read the install smoke check logs').stdout;
    for (const [, host, status] of logs.matchAll(/^SMOKE_BYOK (\S+) (\d{3})$/gm)) {
      log(['401', '403'].includes(status)
        ? `BYOK endpoint ${host} answered HTTP ${status} without a key: DNS, egress, and TLS work.`
        : `Warning: BYOK endpoint ${host} answered HTTP ${status} without a key (expected 401 or 403). ` +
          'DNS, egress, and TLS work; check that the BaseUrl is correct.');
    }
    if (phase === 'Succeeded' && /^SMOKE_OK$/m.test(logs)) {
      log('Install smoke check passed: AgentHost DNS and the workspace volume work in the sandbox runtime.');
      return;
    }
    const reason = logs.match(/^SMOKE_FAIL (\S+)$/m)?.[1];
    const byokHost = reason?.startsWith('byok:') ? reason.slice(5) : undefined;
    fail(`Install smoke check failed: the AgentHost-labelled sandbox pod ` +
      (byokHost
        ? `got no HTTPS response from BYOK endpoint ${byokHost} (DNS, proxy, connection, or TLS failure, or a ` +
          '30-second timeout); check DNS for the host, the proxy, the AgentHost model egress policy, and TLS.'
        : `${SMOKE_FAILURES[reason] ?? `stopped in phase ${phase} without a result`}.`));
  } finally {
    const cleanup = exec('kubectl', ['delete', `pod/${name}`, `persistentvolumeclaim/${name}`,
      '--ignore-not-found=true', '--wait=false', '--context', context, '--namespace', NAMESPACE],
    { check: false, cwd: root });
    if (cleanup.status !== 0) log(`Could not delete install smoke check resources ${name}; delete them manually.`);
  }
}

function requiredSecrets(resources) {
  const required = new Map([['agenthost-tls', 'kubernetes.io/tls']]);
  const add = (name, tls = false) => {
    if (tls) required.set(name, 'kubernetes.io/tls');
    else if (!required.has(name)) required.set(name, undefined);
  };
  for (const resource of resources) {
    if (resource.kind !== 'Deployment') continue;
    const spec = resource.spec?.template?.spec ?? {};
    for (const volume of spec.volumes ?? []) {
      const secret = volume.secret;
      if (!secret?.secretName || secret.optional === true) continue;
      const keys = new Set((secret.items ?? []).map(item => item.key));
      add(secret.secretName, keys.has('tls.crt') && keys.has('tls.key'));
    }
    for (const container of [...(spec.initContainers ?? []), ...(spec.containers ?? [])]) {
      for (const setting of container.env ?? []) {
        const reference = setting.valueFrom?.secretKeyRef;
        if (reference?.name && reference.optional !== true) add(reference.name);
      }
      for (const source of container.envFrom ?? []) {
        if (source.secretRef?.name && source.secretRef.optional !== true) add(source.secretRef.name);
      }
    }
  }
  return required;
}

function verifyRequiredSecrets(exec, context, root, resources) {
  const required = requiredSecrets(resources);
  const result = kubectl(exec, context, [
    'get', 'secret', ...required.keys(), '--ignore-not-found=true', '--output=wide',
  ], root, 'Could not check required Secret metadata');
  const live = new Map(result.stdout.trim().split(/\r?\n/).map(line => line.trim().split(/\s+/))
    .filter(([name]) => name && name !== 'NAME').map(([name, type]) => [name, type]));
  const problems = [];
  for (const [name, type] of required) {
    if (!live.has(name)) problems.push(`Secret/${name} is missing`);
    else if (type && live.get(name) !== type) problems.push(`Secret/${name} must have type ${type}`);
  }
  if (problems.length) {
    fail(`Required Secrets are not ready in namespace ${NAMESPACE}: ${problems.join('; ')}. ` +
      'The operator must provide them before deployment; see deploy/k8s/README.md.');
  }
}

function verifyServiceBackendCrlConfigMap(exec, context, root) {
  const result = kubectl(exec, context, [
    'get', 'configmap', 'service-backend-crl', '--ignore-not-found=true', '--output=json',
  ], root, 'Could not read ConfigMap/service-backend-crl');
  const source = typeof result.stdout === 'string' ? result.stdout.trim() : '';
  if (!source) {
    fail(`ConfigMap/service-backend-crl is missing in namespace ${NAMESPACE}; create it with a nonempty ca.crl before deployment.`);
  }
  let configMap;
  try {
    configMap = JSON.parse(source);
  } catch {
    fail('Kubernetes returned invalid JSON for ConfigMap/service-backend-crl.');
  }
  const dataCrl = configMap?.data?.['ca.crl'];
  const binaryCrl = configMap?.binaryData?.['ca.crl'];
  const hasCrl = (typeof dataCrl === 'string' && dataCrl.length > 0) ||
    (typeof binaryCrl === 'string' && binaryCrl.length > 0);
  if (!hasCrl) {
    fail(`ConfigMap/service-backend-crl in namespace ${NAMESPACE} must contain a nonempty ca.crl entry.`);
  }
}

export function verifyRuntimePolicyReadClusterInputs({ exec, context, root, runtimePolicyRead, now = Date.now }) {
  verifyServiceBackendCrlConfigMap(exec, context, root);
  const caPem = kubectl(exec, context, [
    'get', 'configmap', 'service-backend-ca', '--output=jsonpath={.data.ca\\.crt}',
  ], root, 'Could not read ConfigMap/service-backend-ca').stdout.trim();
  const readCertPem = (secretName, optional = false) => {
    const args = ['get', 'secret', secretName, ...(optional ? ['--ignore-not-found=true'] : []), '--output=jsonpath={.data.tls\\.crt}'];
    const b64 = kubectl(exec, context, args, root, `Could not read public certificate from Secret/${secretName}`).stdout.trim();
    return b64 ? Buffer.from(b64, 'base64').toString('utf8') : undefined;
  };
  const publicPin = (secretName) => {
    const pem = readCertPem(secretName, true);
    return pem ? createHash('sha256').update(new X509Certificate(pem).raw).digest('hex') : undefined;
  };
  const projPin = inspectTlsSecretCertificate(readCertPem('projects-config-runtime-policy-read-tls'), 'projects-config-runtime-policy-read-tls', {
    now: now(), caPem, expectedDnsName: PROJECTS_RUNTIME_POLICY_READ_DNS, publicCertPin: publicPin('projects-config-tls'),
  });
  const orchPin = inspectTlsSecretCertificate(readCertPem('orchestrator-runtime-policy-read-tls'), 'orchestrator-runtime-policy-read-tls', {
    now: now(), caPem, expectedDnsName: ORCHESTRATOR_RUNTIME_POLICY_READ_DNS, publicCertPin: publicPin('orchestrator-tls'),
  });
  if (projPin !== runtimePolicyRead.projectsCertificateSha256) {
    fail('Secret/projects-config-runtime-policy-read-tls does not match --runtime-policy-read projectsCertificateSha256.');
  }
  if (orchPin !== runtimePolicyRead.orchestratorCertificateSha256) {
    fail('Secret/orchestrator-runtime-policy-read-tls does not match --runtime-policy-read orchestratorCertificateSha256.');
  }
}

function verifyRuntimeConfigActivationAuthorization(exec, context, root, deploymentName) {
  for (const { verb, resource, subresource } of [
    { verb: 'update', resource: `deployments.apps/${deploymentName}`, subresource: 'scale' },
    { verb: 'patch', resource: `deployments.apps/${deploymentName}`, subresource: 'scale' },
    ...(deploymentName === 'environment' ? [{ verb: 'patch', resource: 'deployment/environment' }] : []),
    { verb: 'list', resource: 'pods' },
  ]) {
    const args = ['auth', 'can-i', verb, resource];
    if (subresource) args.push(`--subresource=${subresource}`);
    const permission = `${verb} ${resource}${subresource ? ` --subresource=${subresource}` : ''}`;
    const result = kubectl(exec, context, args, root,
      `Could not check Kubernetes permission ${permission} for ${deploymentName} activation`);
    if (result.stdout.trim().toLowerCase() !== 'yes') {
      fail(`The selected identity cannot ${permission} in namespace ${NAMESPACE}; ` +
        `this permission is required before ${deploymentName} activation.`);
    }
  }
}

function verifyEnvironmentActivationAuthorization(exec, context, root) {
  verifyRuntimeConfigActivationAuthorization(exec, context, root, 'environment');
}

function readResource(exec, context, kind, name, root) {
  const result = kubectl(exec, context, ['get', kind, name, '--output=json'], root,
    `Required ${kind}/${name} is unavailable`);
  try {
    return JSON.parse(result.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for ${kind}/${name}.`);
  }
}

function readExistingRuntimeConfigMap(exec, context, root) {
  return readExistingNamedRuntimeConfigMap(exec, context, root, PROJECTS_CONFIG_RUNTIME_CONFIG);
}

function readExistingNamedRuntimeConfigMap(exec, context, root, name) {
  const result = kubectl(exec, context, [
    'get', 'configmap', name, '--ignore-not-found=true', '--output=json',
  ], root, `Could not read ConfigMap/${name}`);
  if (!result.stdout.trim()) return undefined;
  let resource;
  try {
    resource = JSON.parse(result.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for ConfigMap/${name}.`);
  }
  if (resource.kind !== 'ConfigMap' || resource.metadata?.name !== name ||
      resource.metadata?.namespace !== NAMESPACE) {
    fail(`Kubernetes returned an unexpected object for ConfigMap/${name}.`);
  }
  return resource;
}

function readExistingProjectsConfigDeployment(exec, context, root) {
  return readExistingDeployment(exec, context, root, 'projects-config');
}

function readExistingDeployment(exec, context, root, name) {
  const result = kubectl(exec, context, [
    'get', 'deployment', name, '--ignore-not-found=true', '--output=json',
  ], root, `Could not read deployment/${name}`);
  if (!result.stdout.trim()) return undefined;
  try {
    return JSON.parse(result.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for deployment/${name}.`);
  }
}

function sameConfigMapData(left, right) {
  const leftData = left.data ?? {};
  const rightData = right.data ?? {};
  return Object.keys(leftData).length === Object.keys(rightData).length &&
    Object.entries(leftData).every(([key, value]) => rightData[key] === value);
}

function sameNormalizedJson(left, right) {
  if (left === right) return true;
  if (left === null || right === null || typeof left !== typeof right) return false;
  if (Array.isArray(left)) {
    return Array.isArray(right) && left.length === right.length &&
      left.every((item, index) => sameNormalizedJson(item, right[index]));
  }
  if (typeof left === 'object') {
    const leftKeys = Object.keys(left).filter(key => left[key] !== undefined).sort();
    const rightKeys = Object.keys(right).filter(key => right[key] !== undefined).sort();
    return leftKeys.length === rightKeys.length &&
      leftKeys.every((key, index) => key === rightKeys[index] && sameNormalizedJson(left[key], right[key]));
  }
  return false;
}

function sameAppliedDeploymentSpec(liveSpec, returnedSpec, desiredSpec) {
  if (!liveSpec || typeof liveSpec !== 'object') return false;
  if (returnedSpec && typeof returnedSpec === 'object') {
    return sameNormalizedJson(liveSpec, returnedSpec);
  }
  if (liveSpec.replicas !== desiredSpec?.replicas) return false;
  const liveContainers = liveSpec.template?.spec?.containers ?? [];
  const desiredContainers = desiredSpec?.template?.spec?.containers ?? [];
  return desiredContainers.every(desired => {
    const live = liveContainers.find(container => container.name === desired.name);
    return live && live.image === desired.image;
  });
}

function sameRuntimeConfig(left, right) {
  return left.immutable === right.immutable &&
    sameConfigMapData(left, right) &&
    sameConfigMapData(left.binaryData === undefined ? {} : { data: left.binaryData },
      right.binaryData === undefined ? {} : { data: right.binaryData });
}

function configMapReferences(deployment) {
  const podSpec = deployment.spec?.template?.spec ?? deployment.spec;
  const containers = [
    ...(Array.isArray(podSpec?.containers) ? podSpec.containers : []),
    ...(Array.isArray(podSpec?.initContainers) ? podSpec.initContainers : []),
    ...(Array.isArray(podSpec?.ephemeralContainers) ? podSpec.ephemeralContainers : []),
  ].filter(container => container && typeof container === 'object' && !Array.isArray(container));
  const references = new Set();
  for (const container of containers) {
    for (const source of Array.isArray(container.envFrom) ? container.envFrom : []) {
      if (source && typeof source === 'object' &&
          typeof source.configMapRef?.name === 'string') references.add(source.configMapRef.name);
    }
    for (const setting of Array.isArray(container.env) ? container.env : []) {
      const name = setting?.valueFrom?.configMapKeyRef?.name;
      if (typeof name === 'string') references.add(name);
    }
  }
  for (const volume of Array.isArray(podSpec?.volumes) ? podSpec.volumes : []) {
    if (!volume || typeof volume !== 'object' || Array.isArray(volume)) continue;
    if (typeof volume.configMap?.name === 'string') references.add(volume.configMap.name);
    for (const source of Array.isArray(volume.projected?.sources) ? volume.projected.sources : []) {
      if (!source || typeof source !== 'object' || Array.isArray(source)) continue;
      if (typeof source.configMap?.name === 'string') references.add(source.configMap.name);
    }
  }
  return references;
}

function findBrokerRuntimeConfig(resources) {
  const namedResources = resources.filter(resource =>
    resource && typeof resource === 'object' &&
    resource.metadata?.name === BROKER_RUNTIME_CONFIG);
  if (namedResources.length !== 1) {
    fail(`Kustomize must render exactly one ConfigMap/${BROKER_RUNTIME_CONFIG}.`);
  }
  const runtimeConfig = namedResources[0];
  if (runtimeConfig.apiVersion !== 'v1' || runtimeConfig.kind !== 'ConfigMap' ||
      runtimeConfig.metadata?.namespace !== NAMESPACE || runtimeConfig.immutable !== true) {
    fail(`Kustomize must render immutable v1 ConfigMap/${BROKER_RUNTIME_CONFIG} in namespace ${NAMESPACE}.`);
  }
  const deployments = resources.filter(resource =>
    resource && typeof resource === 'object' &&
    resource.kind === 'Deployment' && resource.metadata?.name === 'identity-broker');
  if (deployments.length !== 1 || deployments[0].apiVersion !== 'apps/v1' ||
      deployments[0].metadata?.namespace !== NAMESPACE ||
      !configMapReferences(deployments[0]).has(BROKER_RUNTIME_CONFIG)) {
    fail(`Kustomize must render deployment/identity-broker with a reference to ConfigMap/${BROKER_RUNTIME_CONFIG}.`);
  }
  return runtimeConfig;
}

function configMapStringData(resource, field, differences) {
  const values = resource[field];
  if (values === undefined) return {};
  if (!values || typeof values !== 'object' || Array.isArray(values)) {
    differences.add(field);
    return {};
  }
  for (const [key, value] of Object.entries(values)) {
    if (typeof value !== 'string') differences.add(`${field}[${key}]`);
  }
  return values;
}

function brokerRuntimeConfigDifferences(live, candidate) {
  const differences = new Set();
  for (const field of ['apiVersion', 'kind']) {
    if (live[field] !== candidate[field]) differences.add(field);
  }
  for (const field of ['name', 'namespace']) {
    if (live.metadata?.[field] !== candidate.metadata?.[field]) differences.add(`metadata.${field}`);
  }
  if (live.immutable !== true || candidate.immutable !== true) differences.add('immutable');
  for (const field of ['data', 'binaryData']) {
    const liveValues = configMapStringData(live, field, differences);
    const candidateValues = configMapStringData(candidate, field, differences);
    for (const key of new Set([...Object.keys(liveValues), ...Object.keys(candidateValues)])) {
      if (!Object.hasOwn(liveValues, key) || !Object.hasOwn(candidateValues, key) ||
          liveValues[key] !== candidateValues[key]) {
        differences.add(`${field}[${key}]`);
      }
    }
  }
  return [...differences].sort();
}

function canProjectStoppedBrokerForPreservation(liveDeployment, candidateDeployment, options, priorState) {
  if (!options?.coreOwnerUpgrade ||
      !priorState ||
      typeof priorState !== 'object' ||
      typeof options.candidateSha !== 'string' ||
      !/^[0-9a-f]{40}$/.test(options.candidateSha) ||
      typeof options.candidateTree !== 'string' ||
      !/^[0-9a-f]{40}$/.test(options.candidateTree)) {
    return undefined;
  }
  const isSameOriginalHandoff = options.resumeCoreOwnerUpgrade === true &&
    options.resumeCoreOwnerUpgradeFrom === undefined;
  if (isSameOriginalHandoff) {
    if (priorState['ownerUpgrade.candidateSha'] !== options.candidateSha ||
        priorState['ownerUpgrade.candidateTree'] !== options.candidateTree ||
        priorState['ownerUpgrade.phase'] !== 'owners-ready' ||
        priorState['identityBroker.disableFenceRequired'] !== 'true' ||
        priorState['ownerUpgrade.successorOperationId'] ||
        hasPartialSuccessorBindingWithoutId(priorState) ||
        ['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree', 'ownerUpgrade.refusalReason']
          .some(key => Object.hasOwn(priorState, key) && priorState[key] !== undefined)) {
      return undefined;
    }
  } else {
    if (typeof options.resumeCoreOwnerUpgradeFrom !== 'string' ||
        !/^[0-9a-f]{40}$/.test(options.resumeCoreOwnerUpgradeFrom) ||
        options.originalSha !== options.resumeCoreOwnerUpgradeFrom ||
        typeof options.originalTree !== 'string' ||
        !/^[0-9a-f]{40}$/.test(options.originalTree)) {
      return undefined;
    }
    if (isStaleSuccessorBinding(priorState) ||
        priorState['ownerUpgrade.candidateSha'] !== options.originalSha ||
        priorState['ownerUpgrade.candidateTree'] !== options.originalTree ||
        !/^upgrade-[0-9a-f]{20}$/.test(priorState['ownerUpgrade.successorOperationId'] ?? '') ||
        priorState['ownerUpgrade.successorSha'] !== options.candidateSha ||
        priorState['ownerUpgrade.successorTree'] !== options.candidateTree ||
        priorState['ownerUpgrade.phase'] !== 'owners-ready' ||
        priorState['identityBroker.disableFenceRequired'] !== 'true') {
      return undefined;
    }
  }
  if (liveDeployment?.spec?.replicas !== 0) return undefined;
  const saved = liveDeployment.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
  if (typeof saved !== 'string' || !/^(?:0|[1-9]\d*)$/.test(saved)) return undefined;
  const renderedReplicas = candidateDeployment?.spec?.replicas ?? 1;
  if (!Number.isSafeInteger(renderedReplicas) || Number(saved) !== renderedReplicas) return undefined;
  return saved;
}

function preflightBrokerRuntimeConfig(
  exec, context, root, candidate, resources, resourceGroup, options = {}, priorState = undefined,
) {
  let result;
  try {
    result = exec('kubectl', [
      'get', 'configmap', BROKER_RUNTIME_CONFIG, '--ignore-not-found=true', '--output=json',
      '--context', context, '--namespace', NAMESPACE,
    ], { check: false, cwd: root });
  } catch {
    fail(`Could not read ConfigMap/${BROKER_RUNTIME_CONFIG} for the Broker preflight.`);
  }
  if (!result || result.status !== 0) {
    fail(`Could not read ConfigMap/${BROKER_RUNTIME_CONFIG} for the Broker preflight.`);
  }
  const source = typeof result.stdout === 'string' ? result.stdout.trim() : '';
  if (!source) {
    fail(`Live ConfigMap/${BROKER_RUNTIME_CONFIG} is missing; the Broker preflight requires an exact match.`);
  }
  let live;
  try {
    live = JSON.parse(source);
  } catch {
    fail(`Kubernetes returned invalid JSON for ConfigMap/${BROKER_RUNTIME_CONFIG} during the Broker preflight.`);
  }
  if (!live || typeof live !== 'object' || Array.isArray(live)) {
    fail(`Kubernetes returned an invalid object for ConfigMap/${BROKER_RUNTIME_CONFIG} during the Broker preflight.`);
  }
  const differences = brokerRuntimeConfigDifferences(live, candidate);
  if (differences.length) {
    fail(`Live ConfigMap/${BROKER_RUNTIME_CONFIG} differs from the rendered candidate: ${differences.join(', ')}.`);
  }
  const liveDeployment = readExistingDeployment(exec, context, root, 'identity-broker');
  if (!liveDeployment) return undefined;
  const candidateDeployment = resources.find(resource =>
    resource?.kind === 'Deployment' && resource.metadata?.name === 'identity-broker');
  const savedReplicas = canProjectStoppedBrokerForPreservation(
    liveDeployment, candidateDeployment, options, priorState);
  const deploymentForPreservation = savedReplicas !== undefined
    ? (() => {
        const projected = structuredClone(liveDeployment);
        projected.spec = { ...projected.spec, replicas: Number(savedReplicas) };
        return projected;
      })()
    : liveDeployment;
  const preserved = preserveIdentityBrokerProviderSetup(resources, deploymentForPreservation, name =>
    name === BROKER_RUNTIME_CONFIG
      ? live
      : readExistingNamedRuntimeConfigMap(exec, context, root, name), root, resourceGroup);
  const activeConfigMap = preserved?.configMap
    ? readExistingNamedRuntimeConfigMap(exec, context, root, preserved.configMap)
    : undefined;
  return {
    ...preserved,
    baseConfigMapUid: live.metadata?.uid,
    baseConfigMap: live,
    activeConfigMap,
    ...(savedReplicas !== undefined
      ? { projectedStoppedBroker: true, projectedRestoreReplicas: savedReplicas }
      : {}),
  };
}

function deploymentReplicas(deployment, name = 'projects-config') {
  const saved = deployment.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
  if (saved !== undefined) {
    if (!/^(0|[1-9]\d*)$/.test(saved)) {
      fail(`deployment/${name} has an invalid ${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION} annotation.`);
    }
    return Number(saved);
  }
  const replicas = deployment.spec?.replicas ?? 1;
  if (!Number.isSafeInteger(replicas) || replicas < 0) {
    fail(`deployment/${name} has an invalid replica count.`);
  }
  return replicas;
}

function deploymentSelector(deployment, name = 'projects-config') {
  const labels = deployment.spec?.selector?.matchLabels;
  if (!labels || !Object.keys(labels).length) {
    fail(`deployment/${name} has no pod selector for safe ConfigMap replacement.`);
  }
  return Object.entries(labels).map(([key, value]) => `${key}=${value}`).join(',');
}

function isRetainedProjectsConfigMigrationPod(pod) {
  if (!pod || typeof pod !== 'object') return false;
  const owners = pod.metadata?.ownerReferences;
  const owner = Array.isArray(owners) && owners.find(reference =>
    reference && typeof reference === 'object' &&
    reference.apiVersion === 'batch/v1' && reference.kind === 'Job' && reference.controller === true);
  if (pod.status?.phase !== 'Succeeded' ||
      pod.metadata?.labels?.['agentweaver.io/migration'] !== 'projects-config' ||
      pod.spec?.serviceAccountName !== 'projects-config-migration' ||
      !owner || typeof owner.uid !== 'string' || !owner.uid.trim() ||
      !/^projects-config-(?:migration|credential-settlement)-[a-f0-9]{8}$/.test(owner.name ?? '')) {
    return false;
  }

  const spec = pod.spec;
  if (!Array.isArray(spec.containers) || !spec.containers.length ||
      [spec.initContainers, spec.ephemeralContainers, spec.volumes]
        .some(value => value !== undefined && !Array.isArray(value))) return false;
  const referencesRuntimeConfig = container => {
    if (!container || typeof container !== 'object' ||
        [container.envFrom, container.env].some(value => value !== undefined && !Array.isArray(value))) {
      return true;
    }
    return (container.envFrom ?? []).some(source => {
      if (!source || typeof source !== 'object') return true;
      const reference = source.configMapRef;
      return reference !== undefined && (!reference || typeof reference !== 'object' ||
        typeof reference.name !== 'string' || reference.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
    }) || (container.env ?? []).some(setting => {
      if (!setting || typeof setting !== 'object') return true;
      const valueFrom = setting.valueFrom;
      if (valueFrom === undefined) return false;
      if (!valueFrom || typeof valueFrom !== 'object') return true;
      const reference = valueFrom.configMapKeyRef;
      return reference !== undefined && (!reference || typeof reference !== 'object' ||
        typeof reference.name !== 'string' || reference.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
    });
  };
  if ([
    ...(spec.containers ?? []),
    ...(spec.initContainers ?? []),
    ...(spec.ephemeralContainers ?? []),
  ].some(referencesRuntimeConfig)) return false;
  return !(spec.volumes ?? []).some(volume => {
    if (!volume || typeof volume !== 'object') return true;
    const configMap = volume.configMap;
    if (configMap !== undefined && (!configMap || typeof configMap !== 'object' ||
        typeof configMap.name !== 'string' || configMap.name === PROJECTS_CONFIG_RUNTIME_CONFIG)) return true;
    const projected = volume.projected;
    if (projected === undefined) return false;
    if (!projected || typeof projected !== 'object' || !Array.isArray(projected.sources)) return true;
    return projected.sources.some(source => {
      if (!source || typeof source !== 'object') return true;
      const reference = source.configMap;
      return reference !== undefined && (!reference || typeof reference !== 'object' ||
        typeof reference.name !== 'string' || reference.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
    });
  });
}

async function waitForDeploymentPodsToStop(
  exec, context, root, selector, sleep, name = 'projects-config',
  ignorePod = () => false, now = Date.now,
) {
  const deadline = now() + POD_TERMINATION_TIMEOUT_MS;
  for (;;) {
    const result = kubectl(exec, context, [
      'get', 'pods', '--selector', selector, '--output=json',
    ], root, `Could not check deployment/${name} Pods`);
    let pods;
    try {
      pods = JSON.parse(result.stdout).items;
    } catch {
      fail(`Kubernetes returned invalid Pod list JSON while stopping deployment/${name}.`);
    }
    if (!Array.isArray(pods)) fail(`Kubernetes returned an invalid Pod list for deployment/${name}.`);
    if (!pods.some(pod => !ignorePod(pod))) return;
    if (now() >= deadline) {
      fail(`Timed out waiting for deployment/${name} Pods to terminate.`);
    }
    await sleep(5_000);
  }
}

function activeRuntimeConfigConsumers(pods, configMapName) {
  return pods.filter(pod =>
    !['Succeeded', 'Failed'].includes(pod.status?.phase) &&
    configMapReferences(pod).has(configMapName));
}

async function waitForRuntimeConfigConsumersToStop(
  exec, context, root, configMapName, sleep, now = Date.now,
) {
  const deadline = now() + POD_TERMINATION_TIMEOUT_MS;
  for (;;) {
    const result = kubectl(exec, context, [
      'get', 'pods', '--output=json',
    ], root, `Could not check consumers of ConfigMap/${configMapName}`);
    let pods;
    try {
      pods = JSON.parse(result.stdout).items;
    } catch {
      fail(`Kubernetes returned invalid Pod list JSON while draining ConfigMap/${configMapName}.`);
    }
    if (!Array.isArray(pods)) fail(`Kubernetes returned an invalid Pod list for ConfigMap/${configMapName}.`);
    if (activeRuntimeConfigConsumers(pods, configMapName).length === 0) return;
    if (now() >= deadline) {
      fail(`Timed out waiting for Pods that consume ConfigMap/${configMapName} to terminate.`);
    }
    await sleep(5_000);
  }
}

export async function activateOrchestratorRuntimeConfig(
  exec, context, root, desired, replacement, missing, sleep, log, mapRun, now = Date.now,
) {
  const current = readExistingNamedRuntimeConfigMap(
    exec, context, root, ORCHESTRATOR_RUNTIME_CONFIG);
  if (current && sameRuntimeConfig(current, desired)) return;

  const live = readExistingDeployment(exec, context, root, 'orchestrator');
  if (!live) fail('Core owner runtime activation requires deployment/orchestrator.');
  if (live.spec?.replicas !== 0) {
    fail('Deployment/orchestrator must already be stopped at zero before ConfigMap replacement.');
  }
  await waitForRuntimeConfigConsumersToStop(
    exec, context, root, ORCHESTRATOR_RUNTIME_CONFIG, sleep, now);
  const drained = readExistingDeployment(exec, context, root, 'orchestrator');
  if (drained?.spec?.replicas !== 0) {
    fail('Deployment/orchestrator did not reach zero replicas before ConfigMap cache drain.');
  }
  await sleep(IMMUTABLE_CONFIGMAP_CACHE_WAIT_MS);

  const stopped = readExistingDeployment(exec, context, root, 'orchestrator');
  if (stopped?.spec?.replicas !== 0) {
    fail('Deployment/orchestrator did not remain stopped at zero replicas before ConfigMap replacement.');
  }
  const consumers = kubectl(exec, context, [
    'get', 'pods', '--output=json',
  ], root, `Could not recheck consumers of ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG}`);
  let pods;
  try {
    pods = JSON.parse(consumers.stdout).items;
  } catch {
    fail(`Kubernetes returned invalid Pod list JSON before replacing ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG}.`);
  }
  if (!Array.isArray(pods) || activeRuntimeConfigConsumers(pods, ORCHESTRATOR_RUNTIME_CONFIG).length > 0) {
    fail(`An active Pod still consumes ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG}; deployment/orchestrator remains stopped.`);
  }

  const refreshed = readExistingNamedRuntimeConfigMap(
    exec, context, root, ORCHESTRATOR_RUNTIME_CONFIG);
  if (refreshed && sameRuntimeConfig(refreshed, desired)) return;
  if (replacement) {
    replaceImmutableRuntimeConfigMaps([replacement], NAMESPACE, { root, run: mapRun, fail });
  } else if (missing && !refreshed) {
    mapRun('kubectl', ['create', '--filename', '-', '--namespace', NAMESPACE], {
      cwd: root, input: JSON.stringify(desired),
    });
    verifyImmutableRuntimeConfigMap(desired, NAMESPACE, { root, run: mapRun, fail });
  } else {
    fail(`ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG} changed after preflight; retry the exact operation.`);
  }
  log(`Activated immutable ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG} while deployment/orchestrator remains stopped.`);
}

async function activateRuntimeConfig(exec, context, root, runtimeConfig, deployment, sleep, log, now,
  { restoreReplicas = true } = {}) {
  const replicas = deploymentReplicas(deployment);
  const selector = deploymentSelector(deployment);
  const marker = deployment.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
  if (marker === undefined) {
    kubectl(exec, context, [
      'annotate', 'deployment/projects-config',
      `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}=${replicas}`, '--overwrite',
    ], root, 'Could not save deployment/projects-config replicas for ConfigMap recovery');
  }

  try {
    kubectl(exec, context, ['scale', 'deployment/projects-config', '--replicas=0'], root,
      'Could not stop deployment/projects-config for immutable ConfigMap replacement');
    await waitForDeploymentPodsToStop(exec, context, root, selector, sleep, 'projects-config',
      isRetainedProjectsConfigMigrationPod, now);
    await sleep(IMMUTABLE_CONFIGMAP_CACHE_WAIT_MS);

    const current = readExistingRuntimeConfigMap(exec, context, root);
    if (!current || !sameRuntimeConfig(current, runtimeConfig)) {
      if (current) {
        kubectl(exec, context, ['delete', 'configmap', PROJECTS_CONFIG_RUNTIME_CONFIG], root,
          `Could not delete ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}`);
      }
      kubectl(exec, context, ['create', '--filename', '-'], root,
        `Could not create ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}`,
        { input: stringify(runtimeConfig) });
      log(`Recreated immutable ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}.`);
    }

    if (restoreReplicas) {
      kubectl(exec, context, ['scale', 'deployment/projects-config', `--replicas=${replicas}`], root,
        'Could not restore deployment/projects-config replicas after ConfigMap replacement');
    }
    return replicas;
  } catch (error) {
    let recoveryFailure;
    try {
      if (restoreReplicas && readExistingRuntimeConfigMap(exec, context, root)) {
        kubectl(exec, context, ['scale', 'deployment/projects-config', `--replicas=${replicas}`], root,
          'Could not restore deployment/projects-config after ConfigMap replacement failed');
      } else if (!readExistingRuntimeConfigMap(exec, context, root)) {
        recoveryFailure = 'The ConfigMap is absent; deployment/projects-config remains stopped. Rerun the deploy command to recover.';
      }
    } catch (restoreError) {
      recoveryFailure = restoreError.message;
    }
    if (recoveryFailure) {
      throw new Error(`${error.message}; ${recoveryFailure}`);
    }
    throw error;
  }
}

async function activateEnvironmentRuntimeConfigs(
  exec, context, root, desiredMaps, replacements, missingNames, deployment, sleep, log, mapRun,
  { restoreReplicas = true, guardedTarget = undefined } = {},
) {
  const replicas = deploymentReplicas(deployment, 'environment');
  const selector = deploymentSelector(deployment, 'environment');
  const marker = deployment.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
  let patchedDeployment;
  if (guardedTarget) {
    const escapedKey = PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION.replaceAll('~', '~0').replaceAll('/', '~1');
    const patch = [
      { op: 'test', path: '/metadata/uid', value: guardedTarget.uid },
      { op: 'test', path: '/metadata/resourceVersion', value: guardedTarget.resourceVersion },
      ...(marker === undefined
        ? [deployment.metadata?.annotations
          ? { op: 'add', path: `/metadata/annotations/${escapedKey}`, value: String(replicas) }
          : { op: 'add', path: '/metadata/annotations', value: { [PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION]: String(replicas) } }]
        : []),
      { op: 'replace', path: '/spec/replicas', value: 0 },
    ];
    const patchedResult = kubectl(exec, context, [
      'patch', 'deployment/environment', '--type=json', '--patch', JSON.stringify(patch), '--output=json',
    ], root, 'Could not stop deployment/environment with validated preconditions for AgentHost ConfigMap recovery');
    try {
      patchedDeployment = JSON.parse(patchedResult.stdout || '{}');
    } catch {
      fail('Kubernetes returned invalid JSON after patching deployment/environment for AgentHost ConfigMap recovery.');
    }
    if (patchedDeployment?.metadata?.uid !== guardedTarget.uid ||
        !Number.isInteger(patchedDeployment?.metadata?.generation) ||
        patchedDeployment.metadata.generation <= 0 ||
        !patchedDeployment?.metadata?.resourceVersion) {
      fail('Patched deployment/environment is missing its validated UID, generation, or resulting resourceVersion.');
    }
  } else {
    if (marker === undefined) {
      kubectl(exec, context, [
        'annotate', 'deployment/environment',
        `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}=${replicas}`, '--overwrite',
      ], root, 'Could not save deployment/environment replicas for AgentHost ConfigMap recovery');
    }

    kubectl(exec, context, ['scale', 'deployment/environment', '--replicas=0'], root,
      'Could not stop deployment/environment for immutable ConfigMap replacement');
  }

  try {
    await waitForDeploymentPodsToStop(exec, context, root, selector, sleep, 'environment');
    await sleep(IMMUTABLE_CONFIGMAP_CACHE_WAIT_MS);
    replaceImmutableRuntimeConfigMaps(replacements, NAMESPACE, { root, run: mapRun, fail });
    for (const resource of desiredMaps) {
      if (missingNames.has(resource.metadata.name)) {
        kubectl(exec, context, ['create', '--filename', '-'], root,
          `Could not create ConfigMap/${resource.metadata.name}`, { input: JSON.stringify(resource) });
      }
    }
    for (const resource of desiredMaps) {
      const current = readExistingNamedRuntimeConfigMap(exec, context, root, resource.metadata.name);
      if (!current || !sameRuntimeConfig(current, resource)) {
        fail(`ConfigMap/${resource.metadata.name} does not match the desired runtime settings after replacement.`);
      }
    }
    if (restoreReplicas) {
      kubectl(exec, context, ['scale', 'deployment/environment', `--replicas=${replicas}`], root,
        'Could not restore deployment/environment replicas after ConfigMap replacement');
    }
    let guardedResult;
    if (patchedDeployment) {
      const reread = readExistingDeployment(exec, context, root, 'environment');
      if (!reread ||
          reread.metadata?.uid !== guardedTarget.uid ||
          reread.metadata?.generation !== patchedDeployment.metadata.generation ||
          !isDeepStrictEqual(reread.spec, patchedDeployment.spec) ||
          !isDeepStrictEqual(reread.metadata?.labels ?? {}, patchedDeployment.metadata?.labels ?? {}) ||
          !isDeepStrictEqual(reread.metadata?.annotations ?? {}, patchedDeployment.metadata?.annotations ?? {}) ||
          typeof reread.metadata?.resourceVersion !== 'string' ||
          !reread.metadata.resourceVersion) {
        fail('Deployment environment drifted after guarded scale-to-zero during AgentHost ConfigMap recovery.');
      }
      guardedResult = {
        uid: reread.metadata.uid,
        resourceVersion: reread.metadata.resourceVersion,
      };
    }
    log(`Activated the AgentHost runtime ConfigMaps on deployment/environment${restoreReplicas ? '.' : ' while it remains stopped.'}`);
    return guardedResult;
  } catch (error) {
    let recoveryFailure;
    try {
      const mapsReady = desiredMaps.every(resource => {
        const current = readExistingNamedRuntimeConfigMap(exec, context, root, resource.metadata.name);
        return current && sameRuntimeConfig(current, resource);
      });
      if (mapsReady && restoreReplicas) {
        kubectl(exec, context, ['scale', 'deployment/environment', `--replicas=${replicas}`], root,
          'Could not restore deployment/environment after ConfigMap activation failed');
      } else if (!mapsReady) {
        recoveryFailure = 'The AgentHost runtime ConfigMap pair is absent or incomplete; ' +
          'deployment/environment remains stopped. Rerun the deploy command to recover.';
      }
    } catch (restoreError) {
      recoveryFailure = restoreError.message;
    }
    if (recoveryFailure) throw new Error(`${error.message}; ${recoveryFailure}`);
    throw error;
  }
}

function prepareJob(resource, { image, name }) {
  const job = structuredClone(resource);
  job.metadata.name = name;
  job.spec.ttlSecondsAfterFinished ??= 3600;
  job.spec.template.metadata.labels ??= {};
  const container = job.spec.template.spec.containers[0];
  if (!container) fail(`Migration Job ${name} has no container.`);
  container.image = image;
  return job;
}

function imageName(registry, repository) {
  return `${registry}/${repository}`;
}

function migrationImage(digests, repository, registries) {
  const digest = digests.get(repository);
  if (!digest) fail(`No published image digest was resolved for ${repository}.`);
  return `${imageName(registries.get(repository), repository)}@${digest}`;
}

function resolveImageDigest(exec, root, repository, reference, registry) {
  const image = `${imageName(registry, repository)}${IMAGE_DIGEST.test(reference) ? `@${reference}` : `:${reference}`}`;
  const result = must(exec, 'docker', [
    'buildx', 'imagetools', 'inspect', image, '--format', '{{.Manifest.Digest}}',
  ], { cwd: root }, `Could not read ${image}`);
  const digest = result.stdout.trim();
  if (!IMAGE_DIGEST.test(digest) || (IMAGE_DIGEST.test(reference) && digest !== reference)) {
    fail(`Registry returned an invalid digest for ${image}.`);
  }
  return digest;
}

function deployedImageReference(value) {
  if (typeof value !== 'string') return undefined;
  const slash = value.indexOf('/');
  if (slash < 0) return undefined;
  const host = value.slice(0, slash);
  const registry = host === 'ghcr.io' ? DEFAULT_REGISTRY : host;
  try {
    parseRegistryTarget(registry);
  } catch {
    return undefined;
  }
  if (!value.startsWith(`${registry}/`)) return undefined;
  const reference = value.slice(`${registry}/`.length);
  for (const repository of IMAGE_REPOSITORIES) {
    if (reference.startsWith(`${repository}:`)) {
      const tag = reference.slice(repository.length + 1);
      if (!IMAGE_TAG.test(tag)) fail(`Current deployment has an invalid image tag for ${repository}.`);
      return { repository, reference: tag, registry };
    }
    if (reference.startsWith(`${repository}@`)) {
      const digest = reference.slice(repository.length + 1);
      if (!IMAGE_DIGEST.test(digest)) fail(`Current deployment has an invalid image digest for ${repository}.`);
      return { repository, reference: digest, registry };
    }
  }
  return undefined;
}

function currentImageReferences(exec, context, root, repositories) {
  const needed = new Set(repositories);
  const found = new Map();
  let agentHostSettings = [];
  for (const name of DEPLOYMENTS) {
    const deployment = readResource(exec, context, 'deployment', name, root);
    const containers = [
      ...(deployment.spec?.template?.spec?.containers ?? []),
      ...(deployment.spec?.template?.spec?.initContainers ?? []),
    ];
    if (name === 'environment') {
      agentHostSettings = containers
        .filter(container => container.name === 'environment')
        .flatMap(container => (container.env ?? [])
          .filter(setting => setting.name?.startsWith(AGENT_SANDBOX_ENV_PREFIX))
          .map(setting => structuredClone(setting)));
    }
    const values = containers.flatMap(container => [
      container.image,
      ...(container.env ?? []).map(setting => setting.value),
    ]);
    for (const value of values) {
      const image = deployedImageReference(value);
      if (!image || !needed.has(image.repository)) continue;
      const existing = found.get(image.repository);
      if (existing && (existing.reference !== image.reference || existing.registry !== image.registry)) {
        fail(`Current deployment has conflicting image references for ${image.repository}; include it in the manifest.`);
      }
      found.set(image.repository, { reference: image.reference, registry: image.registry });
    }
  }
  for (const repository of needed) {
    if (!found.has(repository)) {
      fail(`Could not find the currently deployed image for ${repository}; include it in the manifest.`);
    }
  }
  return { references: found, agentHostSettings };
}

function liveAgentHostTuple(settings, digest, registry) {
  const values = new Map();
  for (const setting of settings) {
    if (values.has(setting.name)) fail(`Current deployment has duplicate AgentHost environment setting ${setting.name}.`);
    values.set(setting.name, setting.value);
  }
  const image = values.get(AGENT_SANDBOX_IMAGE_SETTING);
  const currentImage = deployedImageReference(image);
  if (!currentImage || currentImage.repository !== 'agentweaver-agenthost' ||
      !IMAGE_DIGEST.test(currentImage.reference ?? '') || currentImage.reference !== digest ||
      !IMAGE_DIGEST.test(digest ?? '')) {
    fail(`Current deployment has no valid immutable ${AGENT_SANDBOX_IMAGE_SETTING} reference ` +
      `matching the resolved digest; include agentweaver-agenthost in the manifest.`);
  }
  const platform = values.get(AGENT_SANDBOX_PLATFORM_SETTING);
  if (platform !== 'linux/amd64') {
    fail(`Current deployment has no supported ${AGENT_SANDBOX_PLATFORM_SETTING} value.`);
  }
  const bytesText = values.get(AGENT_SANDBOX_COMPRESSED_BYTES_SETTING);
  const compressedPullBytes = Number(bytesText);
  if (typeof bytesText !== 'string' || !/^[1-9]\d*$/.test(bytesText) ||
      !Number.isSafeInteger(compressedPullBytes)) {
    fail(`Current deployment has no valid positive ${AGENT_SANDBOX_COMPRESSED_BYTES_SETTING} value.`);
  }
  return {
    digest,
    platform,
    compressedPullBytes,
    image: `${imageName(registry, 'agentweaver-agenthost')}@${digest}`,
  };
}

function preserveLiveAgentHostSettings(resources, settings, tuple) {
  const environment = resources.find(resource =>
    resource.kind === 'Deployment' && resource.metadata?.name === 'environment');
  const container = environment?.spec?.template?.spec?.containers?.find(value => value.name === 'environment');
  if (!container) fail('Kustomize must render the Environment container to preserve AgentHost settings.');
  if (!settings.some(setting => setting.name === AGENT_SANDBOX_IMAGE_SETTING)) {
    fail(`Current deployment is missing ${AGENT_SANDBOX_IMAGE_SETTING}; include agentweaver-agenthost in the manifest.`);
  }
  const preservedSettings = settings.map(setting => ({
    ...setting,
    ...(setting.name === AGENT_SANDBOX_IMAGE_SETTING ? { value: tuple.image } : {}),
    ...(setting.name === AGENT_SANDBOX_PLATFORM_SETTING ? { value: tuple.platform } : {}),
    ...(setting.name === AGENT_SANDBOX_COMPRESSED_BYTES_SETTING
      ? { value: String(tuple.compressedPullBytes) } : {}),
  }));
  const have = new Set(preservedSettings.map(setting => setting.name));
  for (const [name, value] of [
    [AGENT_SANDBOX_IMAGE_SETTING, tuple.image],
    [AGENT_SANDBOX_PLATFORM_SETTING, tuple.platform],
    [AGENT_SANDBOX_COMPRESSED_BYTES_SETTING, String(tuple.compressedPullBytes)],
  ]) {
    if (!have.has(name)) preservedSettings.push({ name, value });
  }
  container.env = [
    ...(container.env ?? []).filter(setting => !setting.name?.startsWith(AGENT_SANDBOX_ENV_PREFIX)),
    ...preservedSettings,
  ];
}

/**
 * Stop a deployment that would remove a live BYOK model binding, or change one without a new model
 * binding revision. A removal is allowed only when the operator names the reference and the revision
 * changes. BYOK bindings come from a model bindings file (`--model-bindings`) or the source files.
 */
export function requireLiveByokBindingsPreserved(live, desired, removals = []) {
  if (!live) {
    if (removals.length) {
      fail(`--remove-model-binding names ${removals.join(', ')}, but no live ConfigMap/${AGENTHOST_RUNTIME_CONFIG} exists.`);
    }
    return;
  }
  const settings = (resource, label) => {
    try {
      return JSON.parse(resource?.data?.['appsettings.json'] ?? '{}')?.AgentHost ?? {};
    } catch {
      fail(`${label} ConfigMap/${AGENTHOST_RUNTIME_CONFIG} must contain valid appsettings.json.`);
    }
  };
  const current = settings(live, 'Live');
  const next = settings(desired, 'Rendered');
  const revised = next.ModelBindingsRevision !== current.ModelBindingsRevision;
  const liveByok = new Set(Object.entries(current.ModelBindings ?? {})
    .filter(([, binding]) => binding?.SourceMode === 'Byok').map(([reference]) => reference));
  const invalid = removals.filter(reference =>
    !liveByok.has(reference) || next.ModelBindings?.[reference]?.SourceMode === 'Byok');
  if (invalid.length) {
    fail(`--remove-model-binding names ${invalid.join(', ')}, which is not a live BYOK binding that this ` +
      'deploy removes.');
  }
  if (removals.length && !revised) {
    fail('A BYOK model binding can be removed only with a new model binding revision.');
  }
  const lost = Object.entries(current.ModelBindings ?? {})
    .filter(([, binding]) => binding?.SourceMode === 'Byok')
    .filter(([reference, binding]) => {
      const rendered = next.ModelBindings?.[reference];
      return revised ? rendered?.SourceMode !== 'Byok' : !isDeepStrictEqual(rendered, binding);
    })
    .map(([reference]) => reference)
    .filter(reference => !removals.includes(reference));
  if (lost.length) {
    fail(`The rendered ConfigMap/${AGENTHOST_RUNTIME_CONFIG} would remove or change live BYOK model ` +
      `binding(s) ${lost.join(', ')}. To keep them, deploy with --model-bindings <file> and the model ` +
      'bindings file from `agentweaver models byok plan --overlay-output`. To remove them, deploy with ' +
      '--remove-model-binding <reference>.');
  }
}

function stampAgentHostRuntime(resources, tuple, { usePlatformAudience = true } = {}) {
  const environment = resources.find(resource =>
    resource.kind === 'Deployment' && resource.metadata?.name === 'environment');
  const container = environment?.spec?.template?.spec?.containers?.find(value => value.name === 'environment');
  if (!container) fail('Kustomize must render the Environment container to stamp AgentHost image facts.');
  const runtimeConfig = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === AGENTHOST_RUNTIME_CONFIG);
  if (!runtimeConfig || runtimeConfig.metadata?.namespace !== NAMESPACE || runtimeConfig.immutable !== true) {
    fail(`Kustomize must render immutable ConfigMap/${AGENTHOST_RUNTIME_CONFIG} in namespace ${NAMESPACE}.`);
  }
  let settings;
  try {
    settings = JSON.parse(runtimeConfig.data?.['appsettings.json']);
  } catch {
    fail(`ConfigMap/${AGENTHOST_RUNTIME_CONFIG} must contain valid appsettings.json.`);
  }
  if (!settings.AgentHost || !settings.AgentHost.Authentication) {
    fail(`ConfigMap/${AGENTHOST_RUNTIME_CONFIG} must contain AgentHost settings.`);
  }
  let targetAudience = AGENTHOST_CONFIGURATION_ENDPOINT;
  if (usePlatformAudience) {
    const environmentConfig = resources.find(resource =>
      resource.kind === 'ConfigMap' && resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
    const platformAudience = environmentConfig?.data?.Environment__Authentication__Audience;
    if (!platformAudience || !platformAudience.startsWith('https://')) {
      fail(`ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} must define an HTTPS Environment__Authentication__Audience.`);
    }
    targetAudience = platformAudience;
  }
  settings.AgentHost.ConfigureEndpoint = AGENTHOST_CONFIGURATION_ENDPOINT;
  settings.AgentHost.Authentication.Audience = targetAudience;
  settings.AgentHost.MaximumPendingTurns = 4;
  settings.AgentHost.Image = {
    Digest: tuple.digest,
    Platform: tuple.platform,
    CompressedPullBytes: tuple.compressedPullBytes,
  };
  runtimeConfig.data['appsettings.json'] = JSON.stringify(settings, null, 2);

  const stamped = new Map();
  for (const [name, value] of [
    [AGENT_SANDBOX_IMAGE_SETTING, tuple.image],
    [AGENT_SANDBOX_PLATFORM_SETTING, tuple.platform],
    [AGENT_SANDBOX_COMPRESSED_BYTES_SETTING, String(tuple.compressedPullBytes)],
  ]) {
    const matches = (container.env ?? []).filter(setting => setting.name === name);
    if (matches.length > 1) fail(`Kustomize rendered duplicate Environment setting ${name}.`);
    stamped.set(name, { ...(matches[0] ?? {}), name, value });
  }
  container.env = [
    ...(container.env ?? []).filter(setting => !stamped.has(setting.name)),
    ...stamped.values(),
  ];
}

const AGENTHOST_MODEL_EGRESS_POLICY = 'agenthost-model-egress';
const ALLOW_DNS_EGRESS_POLICY = 'allow-dns-egress';
const BUILDTEST_ROLE_LABEL = 'agentweaver.dev/buildtest-role';
const EXPECTED_ALLOW_DNS_EGRESS_SPEC = {
  podSelector: {},
  policyTypes: ['Egress'],
  egress: [{
    to: [{
      namespaceSelector: {
        matchLabels: { 'kubernetes.io/metadata.name': 'kube-system' },
      },
      podSelector: {
        matchLabels: { 'k8s-app': 'kube-dns' },
      },
    }],
    ports: [
      { protocol: 'UDP', port: 53 },
      { protocol: 'TCP', port: 53 },
    ],
  }],
};
const BYOK_HOST_SUFFIXES = ['.openai.azure.com', '.cognitiveservices.azure.com', '.services.ai.azure.com'];
// The Copilot CLI reads endpoints.api from api.github.com/copilot_internal/user. The value depends
// on the Copilot plan of the user; api.githubcopilot.com is the default.
const COPILOT_MODEL_HOSTS = [
  'api.github.com',
  'api.githubcopilot.com',
  'api.individual.githubcopilot.com',
  'api.business.githubcopilot.com',
  'api.enterprise.githubcopilot.com',
];
const DNS_NAME = /^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/;

const DEPLOY_TIME_MODEL_HOST_PREFIX = 'Environment__NetworkPolicy__Cilium__DeployTimeModelHosts__';
const CANONICAL_PLATFORM_EGRESS_MODE_KEY = 'Environment__PlatformEgress__Mode';
const CANONICAL_PLATFORM_EGRESS_SOURCE_ENABLED_KEY = 'Environment__PlatformEgress__Source__Enabled';
const CANONICAL_PLATFORM_EGRESS_PIN_POLICY_ID_KEY = 'Environment__PlatformEgress__Pin__PolicyId';
const CANONICAL_PLATFORM_EGRESS_PIN_REVISION_KEY = 'Environment__PlatformEgress__Pin__Revision';
const CANONICAL_PLATFORM_EGRESS_PIN_SHA_KEY = 'Environment__PlatformEgress__Pin__ContentSha256';
const CANONICAL_INSTALL_PIN_ANNOTATION = 'agentweaver.io/canonical-install-pin';

/**
 * Extracts, validates, deduplicates, and sorts the HTTPS model hosts from the rendered
 * AgentHost runtime ConfigMap (`HostedCopilot` and `Byok` bindings).
 */
export function extractAgentHostModelHosts(resources) {
  const runtimeConfig = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === AGENTHOST_RUNTIME_CONFIG);
  let bindings;
  try {
    bindings = JSON.parse(runtimeConfig?.data?.['appsettings.json'])?.AgentHost?.ModelBindings ?? {};
  } catch {
    fail(`ConfigMap/${AGENTHOST_RUNTIME_CONFIG} must contain valid appsettings.json.`);
  }
  const hosts = new Set();
  for (const [reference, binding] of Object.entries(bindings)) {
    if (binding?.SourceMode === 'HostedCopilot') {
      for (const host of COPILOT_MODEL_HOSTS) hosts.add(host);
      continue;
    }
    if (binding?.SourceMode !== 'Byok') continue;
    let endpoint;
    try {
      endpoint = new URL(binding.Provider?.BaseUrl);
    } catch {
      endpoint = undefined;
    }
    const host = endpoint?.hostname;
    if (!endpoint || endpoint.protocol !== 'https:' || endpoint.port !== '' ||
        endpoint.username || endpoint.password || !DNS_NAME.test(host) ||
        !BYOK_HOST_SUFFIXES.some(suffix => host.endsWith(suffix))) {
      fail(`BYOK model binding ${reference} must use an HTTPS Azure OpenAI BaseUrl on port 443. ` +
        'Fix it with `agentweaver models byok plan`.');
    }
    hosts.add(host);
  }
  return [...hosts].sort();
}

/**
 * Allow AgentHost to reach exactly the HTTPS hosts of the BYOK model bindings in the rendered
 * AgentHost runtime map, and the GitHub Copilot hosts when the map has a HostedCopilot binding.
 * The checked-in policy allows only DNS, so this derives the hosts from
 * the same map that AgentHost reads and removes hosts when bindings are removed.
 */
export function stampAgentHostModelEgress(resources) {
  const sortedHosts = extractAgentHostModelHosts(resources);
  const policies = resources.filter(resource =>
    resource.kind === 'CiliumNetworkPolicy' && resource.metadata?.name === AGENTHOST_MODEL_EGRESS_POLICY);
  const policy = policies[0];
  const dnsRule = policy?.spec?.egress?.[0];
  if (policies.length !== 1 || policy.metadata?.namespace !== NAMESPACE ||
      policy.spec?.endpointSelector?.matchLabels?.['agentweaver.io/workload'] !== 'agenthost' ||
      policy.spec.egress?.length !== 1 || !dnsRule?.toEndpoints || dnsRule.toPorts?.length !== 1 ||
      dnsRule.toPorts[0].rules) {
    fail(`Kustomize must render the DNS-only CiliumNetworkPolicy/${AGENTHOST_MODEL_EGRESS_POLICY} ` +
      `for AgentHost in namespace ${NAMESPACE}.`);
  }
  if (!sortedHosts.length) return [];
  const names = sortedHosts.map(matchName => ({ matchName }));
  dnsRule.toPorts[0].rules = { dns: names };
  policy.spec.egress.push({
    toFQDNs: names.map(name => ({ ...name })),
    toPorts: [{ ports: [{ port: '443', protocol: 'TCP' }] }],
  });
  return sortedHosts;
}

/**
 * Prepares the canonical fresh-dev egress render: validates, deduplicates, and sorts model hosts
 * from `ConfigMap/agenthost-runtime-v1`, writes them into `ConfigMap/environment-runtime-config`
 * (or adds no keys when empty), omits `CiliumNetworkPolicy/agenthost-model-egress` from the
 * returned resource list, excludes `agentweaver.dev/buildtest-role` Pods from
 * `NetworkPolicy/allow-dns-egress`, and preserves the DNS-only `agenthost-platform-egress` seed.
 */
export function applyCanonicalEgressPlan(resources, approvedPreflight) {
  const modelHosts = extractAgentHostModelHosts(resources);
  const environmentConfigs = resources.filter(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
  if (environmentConfigs.length !== 1 || !environmentConfigs[0].data ||
      typeof environmentConfigs[0].data !== 'object' || Array.isArray(environmentConfigs[0].data)) {
    fail(`Kustomize must render exactly one ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} with data.`);
  }
  const dnsPolicies = resources.filter(resource =>
    resource.kind === 'NetworkPolicy' && resource.metadata?.name === ALLOW_DNS_EGRESS_POLICY);
  const dnsPolicy = dnsPolicies[0];
  if (dnsPolicies.length !== 1 || dnsPolicy.apiVersion !== 'networking.k8s.io/v1' ||
      dnsPolicy.metadata?.namespace !== NAMESPACE ||
      !isDeepStrictEqual(dnsPolicy.spec, EXPECTED_ALLOW_DNS_EGRESS_SPEC)) {
    fail(`Kustomize must render the exact DNS-only NetworkPolicy/${ALLOW_DNS_EGRESS_POLICY} ` +
      `in namespace ${NAMESPACE}.`);
  }
  dnsPolicy.spec.podSelector = {
    matchExpressions: [{
      key: BUILDTEST_ROLE_LABEL,
      operator: 'DoesNotExist',
    }],
  };
  const envData = environmentConfigs[0].data;
  for (const key of Object.keys(envData)) {
    if (key.startsWith(DEPLOY_TIME_MODEL_HOST_PREFIX)) delete envData[key];
  }
  modelHosts.forEach((host, index) => {
    envData[`${DEPLOY_TIME_MODEL_HOST_PREFIX}${index}`] = host;
  });
  envData[CANONICAL_PLATFORM_EGRESS_MODE_KEY] = 'canonical';
  if (approvedPreflight?.policyPin) {
    envData[CANONICAL_PLATFORM_EGRESS_SOURCE_ENABLED_KEY] = 'true';
    envData[CANONICAL_PLATFORM_EGRESS_PIN_POLICY_ID_KEY] = approvedPreflight.policyPin.policyId;
    envData[CANONICAL_PLATFORM_EGRESS_PIN_REVISION_KEY] = String(approvedPreflight.policyPin.revision);
    envData[CANONICAL_PLATFORM_EGRESS_PIN_SHA_KEY] = approvedPreflight.policyPin.contentSha256;
  }
  const filteredResources = resources.filter(resource =>
    !(resource.kind === 'CiliumNetworkPolicy' && resource.metadata?.name === AGENTHOST_MODEL_EGRESS_POLICY));
  return {
    resources: filteredResources,
    modelHosts,
    seedPolicy: structuredClone(AGENTHOST_PLATFORM_EGRESS_SEED),
  };
}

const HEX_40 = /^[0-9a-f]{40}$/;
const HEX_64 = /^[0-9a-f]{64}$/;
const CLUSTER_IDENTITY_PREFIX = 'agentweaver-p1-cluster-ca-v1\n';
const POSTGRES_FRESH_MARKER = 'P1_POSTGRES_TARGET_FRESH writes=false';
const KUBECTL_PROXY_ENV_VARS = [
  'HTTP_PROXY',
  'HTTPS_PROXY',
  'ALL_PROXY',
  'NO_PROXY',
];
const CLI_TARGET_ENV_VARS = [
  'AGENTWEAVER_GATEWAY_URL',
  'AGENTWEAVER_BROKER_ISSUER',
  'AGENTWEAVER_CLIENT_ID',
  'AGENTWEAVER_API_AUDIENCE',
  'AGENTWEAVER_TENANT_ID',
  'AGENTWEAVER_PROJECT_ID',
  'AGENTWEAVER_RUN_ID',
  'AGENTWEAVER_P1_SETUP_TOKEN',
  'AGENTWEAVER_CLI_PATH',
];

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function assertExactKeys(value, expectedKeys, label) {
  if (!isPlainObject(value) ||
      Object.keys(value).length !== expectedKeys.length ||
      expectedKeys.some(key => !Object.hasOwn(value, key))) {
    fail(`${label} must be a JSON object with exact keys: ${expectedKeys.join(', ')}.`);
  }
}

export function parseStrictJson(source, label) {
  if (typeof source !== 'string' || !source.trim()) {
    fail(`${label} must be non-empty JSON.`);
  }
  try {
    parse(source, { uniqueKeys: true });
    return JSON.parse(source, (_key, value) => {
      if (typeof value === 'number' && !Number.isSafeInteger(value)) {
        throw new Error('unsafe integer or non-integer number');
      }
      return value;
    });
  } catch (error) {
    fail(`${label} must be valid JSON with unique keys and safe integers: ${redact(error.message)}`);
  }
}

function validateHttpsUrl(value, label, originOnly) {
  if (typeof value !== 'string' || !value.trim() || value.length > 512) {
    fail(`${label} must be a non-empty HTTPS URL.`);
  }
  let parsed;
  try {
    parsed = new URL(value);
  } catch {
    fail(`${label} must be a valid HTTPS URL.`);
  }
  if (parsed.protocol !== 'https:' || parsed.username || parsed.password || parsed.search || parsed.hash) {
    fail(`${label} must be an HTTPS URL without userinfo, query, or fragment.`);
  }
  if (originOnly && parsed.pathname !== '/') {
    fail(`${label} must be an HTTPS origin without a path.`);
  }
  return originOnly ? parsed.origin : value.replace(/\/+$/, '');
}

export function parseApprovedCanonicalPreflightInput(
  source,
  expectedResourceGroup = 'agentweaver',
  { requireSourceEpoch = true } = {},
) {
  const input = parseStrictJson(source, 'approved canonical preflight input');
  const allowedTopKeys = ['schemaVersion', 'target', 'kubernetes', 'gateway', 'policyPin', 'freshness', 'policySource'];
  const requiredTopKeys = ['schemaVersion', 'target', 'kubernetes', 'gateway', 'policyPin', 'freshness'];
  if (!isPlainObject(input) ||
      Object.keys(input).some(key => !allowedTopKeys.includes(key)) ||
      requiredTopKeys.some(key => !Object.hasOwn(input, key))) {
    fail('approved canonical preflight input must be a JSON object with keys: ' +
      `${requiredTopKeys.join(', ')} (optional: policySource).`);
  }
  if (input.schemaVersion !== 1) {
    fail('approved canonical preflight input schemaVersion must be 1.');
  }
  const registered = installTarget(input.target);
  if (typeof input.target !== 'string' || !registered) {
    fail('approved canonical preflight input target must name a registered install target.');
  }
  if (input.target !== expectedResourceGroup) {
    fail(`approved canonical preflight input target "${input.target}" does not match --resource-group "${expectedResourceGroup}".`);
  }

  assertExactKeys(input.kubernetes, ['apiServer', 'caSha256'],
    'approved canonical preflight kubernetes config');
  const apiServer = validateHttpsUrl(input.kubernetes.apiServer, 'kubernetes.apiServer', true);
  const parsedApiServer = new URL(input.kubernetes.apiServer);
  if (parsedApiServer.port && parsedApiServer.port !== '443') {
    fail('kubernetes.apiServer must use port 443.');
  }
  if (!registered.aksApiServer) {
    fail(`Target "${input.target}" has no registered aksApiServer for canonical preflight.`);
  }
  if (new URL(registered.aksApiServer).origin !== apiServer) {
    fail(`kubernetes.apiServer does not match registered target ${input.target}.`);
  }
  if (typeof input.kubernetes.caSha256 !== 'string' || !HEX_64.test(input.kubernetes.caSha256)) {
    fail('kubernetes.caSha256 must be a 64-character lowercase SHA-256 hex digest.');
  }

  assertExactKeys(input.gateway, ['gatewayUrl', 'brokerIssuer', 'clientId', 'apiAudience', 'tenantId'],
    'approved canonical preflight gateway config');
  const gatewayUrl = validateHttpsUrl(input.gateway.gatewayUrl, 'gateway.gatewayUrl', true);
  const brokerIssuer = validateHttpsUrl(input.gateway.brokerIssuer, 'gateway.brokerIssuer', false);
  const clientId = input.gateway.clientId;
  if (typeof clientId !== 'string' || !clientId || clientId.length > 128 || /\s/.test(clientId)) {
    fail('gateway.clientId must be a non-empty identifier without whitespace.');
  }
  const apiAudience = input.gateway.apiAudience;
  if (typeof apiAudience !== 'string' || !apiAudience || apiAudience.length > 512 || /\s/.test(apiAudience)) {
    fail('gateway.apiAudience must be a non-empty audience without whitespace.');
  }
  if (typeof input.gateway.tenantId !== 'string' || !GUID.test(input.gateway.tenantId)) {
    fail('gateway.tenantId must be a valid tenant GUID.');
  }

  const allowedPinKeys = ['policyId', 'revision', 'contentSha256', 'sourceEpoch'];
  const requiredPinKeys = requireSourceEpoch
    ? allowedPinKeys
    : ['policyId', 'revision', 'contentSha256'];
  if (!isPlainObject(input.policyPin) ||
      Object.keys(input.policyPin).some(key => !allowedPinKeys.includes(key)) ||
      requiredPinKeys.some(key => !Object.hasOwn(input.policyPin, key))) {
    fail(`approved canonical preflight policyPin must be a JSON object with keys: ${requiredPinKeys.join(', ')}.`);
  }
  if (typeof input.policyPin.policyId !== 'string' || !input.policyPin.policyId.trim() ||
      input.policyPin.policyId.length > 128) {
    fail('policyPin.policyId must be a non-empty policy identifier.');
  }
  if (!Number.isSafeInteger(input.policyPin.revision) || input.policyPin.revision <= 0) {
    fail('policyPin.revision must be a safe positive integer.');
  }
  if (typeof input.policyPin.contentSha256 !== 'string' || !HEX_64.test(input.policyPin.contentSha256)) {
    fail('policyPin.contentSha256 must be a 64-character lowercase SHA-256 hex string.');
  }
  if (input.policyPin.sourceEpoch !== undefined &&
      (!Number.isSafeInteger(input.policyPin.sourceEpoch) || input.policyPin.sourceEpoch < 0)) {
    fail('policyPin.sourceEpoch must be a safe non-negative integer.');
  }

  assertExactKeys(input.freshness, ['sourceSha', 'planSha256'],
    'approved canonical preflight freshness');
  if (typeof input.freshness.sourceSha !== 'string' || !HEX_40.test(input.freshness.sourceSha)) {
    fail('freshness.sourceSha must be a 40-character lowercase Git SHA.');
  }
  if (typeof input.freshness.planSha256 !== 'string' || !HEX_64.test(input.freshness.planSha256)) {
    fail('freshness.planSha256 must be a 64-character lowercase SHA-256 hex string.');
  }

  let policySource;
  if (input.policySource !== undefined) {
    assertExactKeys(input.policySource, [
      'environmentClientSecretName',
      'environmentClientCertificateSha256',
      'projectsCertificateSha256',
      'backendCaSha256',
      'pinRetireAtUtc',
    ], 'approved canonical preflight policySource');
    const secretName = input.policySource.environmentClientSecretName;
    if (typeof secretName !== 'string' || !DEPLOYMENT_NAME.test(secretName) ||
        secretName === 'environment-tls') {
      fail('policySource.environmentClientSecretName must be a dedicated Kubernetes TLS Secret name.');
    }
    const envCertSha = input.policySource.environmentClientCertificateSha256;
    const projectsCertSha = input.policySource.projectsCertificateSha256;
    const backendCaSha = input.policySource.backendCaSha256;
    if (typeof envCertSha !== 'string' || !HEX_64.test(envCertSha) ||
        typeof projectsCertSha !== 'string' || !HEX_64.test(projectsCertSha) ||
        typeof backendCaSha !== 'string' || !HEX_64.test(backendCaSha)) {
      fail('policySource certificate and CA SHA-256 digests must be 64-character lowercase hex strings.');
    }
    if (envCertSha === projectsCertSha) {
      fail('policySource.environmentClientCertificateSha256 and projectsCertificateSha256 must be distinct.');
    }
    const retireAt = input.policySource.pinRetireAtUtc;
    if (typeof retireAt !== 'string' || !retireAt.endsWith('Z') || !Number.isFinite(Date.parse(retireAt))) {
      fail('policySource.pinRetireAtUtc must be a UTC ISO-8601 timestamp ending in Z.');
    }
    policySource = {
      environmentClientSecretName: secretName,
      environmentClientCertificateSha256: envCertSha,
      projectsCertificateSha256: projectsCertSha,
      backendCaSha256: backendCaSha,
      pinRetireAtUtc: retireAt,
    };
  }

  return {
    schemaVersion: 1,
    target: input.target,
    kubernetes: {
      apiServer,
      caSha256: input.kubernetes.caSha256,
    },
    gateway: {
      gatewayUrl,
      brokerIssuer,
      clientId,
      apiAudience,
      tenantId: input.gateway.tenantId.toLowerCase(),
    },
    policyPin: {
      policyId: input.policyPin.policyId,
      revision: input.policyPin.revision,
      contentSha256: input.policyPin.contentSha256,
      ...(input.policyPin.sourceEpoch !== undefined ? { sourceEpoch: input.policyPin.sourceEpoch } : {}),
    },
    freshness: {
      sourceSha: input.freshness.sourceSha,
      planSha256: input.freshness.planSha256,
    },
    ...(policySource ? { policySource } : {}),
  };
}

function parseClusterCaPem(pem) {
  if (typeof pem !== 'string' || pem.trim().length === 0) {
    fail('The Kubernetes cluster CA certificate is unavailable.');
  }
  const blockPattern = /-----BEGIN CERTIFICATE-----\s*([A-Za-z0-9+/=\s]+?)\s*-----END CERTIFICATE-----/g;
  const blocks = [...pem.matchAll(blockPattern)];
  const remainder = pem.replace(blockPattern, '');
  if (blocks.length === 0 ||
      remainder.split(/\r?\n/).some(line => line.trim() && !line.trim().startsWith('#'))) {
    fail('The Kubernetes cluster CA bundle is invalid.');
  }
  const certificates = [...new Map(blocks.map(([, body]) => {
    const encoded = body.replace(/\s/g, '');
    const der = Buffer.from(encoded, 'base64');
    if (der.length === 0 || der.toString('base64') !== encoded) {
      fail('The Kubernetes cluster CA bundle is invalid.');
    }
    try {
      new X509Certificate(der);
    } catch {
      fail('The Kubernetes cluster CA bundle contains an invalid X.509 certificate.');
    }
    return [der.toString('hex'), der];
  })).values()].sort(Buffer.compare);

  const hash = createHash('sha256').update(CLUSTER_IDENTITY_PREFIX, 'utf8');
  const length = Buffer.alloc(4);
  length.writeUInt32BE(certificates.length);
  hash.update(length);
  for (const certificate of certificates) {
    const certLen = Buffer.alloc(4);
    certLen.writeUInt32BE(certificate.length);
    hash.update(certLen);
    hash.update(certificate);
  }
  return { caPem: pem, caSha256: hash.digest('hex') };
}

function readClusterPublicCaPem(cluster, exec, context, root, env) {
  let encodedCa = cluster['certificate-authority-data'];
  if (encodedCa === 'DATA+OMITTED') {
    const rawCaRes = exec('kubectl', [
      'config', 'view', '--minify', '--raw',
      '--context', context, '-o=jsonpath={.clusters[0].cluster.certificate-authority-data}',
    ], { check: false, cwd: root, env });
    if (rawCaRes.status !== 0) {
      fail(`Could not read Kubernetes cluster CA data: ${redact((rawCaRes.stderr || rawCaRes.stdout || '').trim())}`);
    }
    encodedCa = rawCaRes.stdout.trim();
    if (!encodedCa || encodedCa === 'DATA+OMITTED') {
      fail('The selected Kubernetes context did not return inline cluster CA certificate data.');
    }
  }
  if (typeof encodedCa === 'string' && encodedCa.length > 0) {
    const caData = Buffer.from(encodedCa, 'base64');
    if (caData.length === 0 || caData.toString('base64') !== encodedCa) {
      fail('The selected Kubernetes context has an invalid base64 cluster CA certificate.');
    }
    return parseClusterCaPem(caData.toString('utf8'));
  }
  if (typeof cluster['certificate-authority'] === 'string' && cluster['certificate-authority'].trim().length > 0) {
    let pem;
    try {
      pem = readFileSync(cluster['certificate-authority'], 'utf8');
    } catch {
      fail('Could not read the Kubernetes cluster CA file.');
    }
    return parseClusterCaPem(pem);
  }
  fail('The selected Kubernetes context has no cluster CA certificate.');
}

function verifyKubernetesClusterTrust(cluster, resourceGroup, approvedKube, exec, context, root, env) {
  if (!isPlainObject(cluster) || typeof cluster.server !== 'string') {
    fail('The selected Kubernetes context has no valid cluster entry.');
  }
  if (cluster['insecure-skip-tls-verify'] === true) {
    fail('The selected Kubernetes context disables TLS certificate verification.');
  }
  if (cluster['proxy-url'] !== undefined) {
    fail('The selected Kubernetes context configures a proxy override.');
  }
  let parsed;
  try {
    parsed = new URL(cluster.server);
  } catch {
    fail('The selected Kubernetes context has no valid API server URL.');
  }
  if (parsed.protocol !== 'https:' || parsed.username || parsed.password ||
      parsed.search || parsed.hash || parsed.pathname !== '/' ||
      (parsed.port && parsed.port !== '443')) {
    fail('The selected Kubernetes context must use an HTTPS API server URL on port 443.');
  }
  if (cluster['tls-server-name'] !== undefined && cluster['tls-server-name'] !== parsed.hostname) {
    fail('The selected Kubernetes context has a conflicting tls-server-name override.');
  }
  if (parsed.origin !== approvedKube.apiServer) {
    fail(`The selected Kubernetes context server ${parsed.origin} does not match approved apiServer ${approvedKube.apiServer}.`);
  }
  const expected = installTarget(resourceGroup)?.aksApiServer;
  if (!expected || parsed.origin !== new URL(expected).origin) {
    fail(`The selected Kubernetes context server ${cluster.server} does not match registered target ${resourceGroup}.`);
  }
  const { caPem, caSha256 } = readClusterPublicCaPem(cluster, exec, context, root, env);
  if (caSha256 !== approvedKube.caSha256) {
    fail('The selected Kubernetes cluster CA digest does not match the approved caSha256.');
  }
  return { server: parsed.origin, hostname: parsed.hostname, caPem, caSha256 };
}

function kubectlChildEnv() {
  const env = { ...process.env };
  const excluded = new Set(KUBECTL_PROXY_ENV_VARS);
  for (const key of Object.keys(env)) {
    if (excluded.has(key.toUpperCase())) delete env[key];
  }
  return env;
}

function readVerifiedKubernetesClusterTrust(exec, context, root, resourceGroup, approvedKube, env) {
  const clusterRes = exec('kubectl', [
    'config', 'view', '--minify',
    '--context', context, '-o=jsonpath-as-json={.clusters[0].cluster}',
  ], { check: false, cwd: root, env });
  if (clusterRes.status !== 0) {
    fail(`Could not read Kubernetes cluster trust: ${redact((clusterRes.stderr || clusterRes.stdout || '').trim())}`);
  }
  const clusters = parseStrictJson(clusterRes.stdout, 'Kubernetes cluster trust');
  if (!Array.isArray(clusters) || clusters.length !== 1) {
    fail('The selected Kubernetes context is ambiguous.');
  }
  return verifyKubernetesClusterTrust(clusters[0], resourceGroup, approvedKube, exec, context, root, env);
}

function verifyCanonicalNamespaceAbsent(exec, context, root, resourceGroup, approvedKube) {
  const env = kubectlChildEnv();
  const { server, hostname, caPem, caSha256 } = readVerifiedKubernetesClusterTrust(
    exec, context, root, resourceGroup, approvedKube, env);

  const caDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-kube-ca-'));
  const caFile = path.join(caDir, 'ca.pem');
  let listRes;
  try {
    writeFileSync(caFile, caPem, 'utf8');
    listRes = exec('kubectl', [
      'get', '--raw', `/api/v1/namespaces?fieldSelector=${encodeURIComponent(`metadata.name=${NAMESPACE}`)}`,
      '--context', context,
      '--server', server,
      '--certificate-authority', caFile,
      '--tls-server-name', hostname,
      '--insecure-skip-tls-verify=false',
      '--request-timeout=15s',
    ], { check: false, cwd: root, env });
  } finally {
    rmSync(caDir, { recursive: true, force: true });
  }

  const postReadTrust = readVerifiedKubernetesClusterTrust(
    exec, context, root, resourceGroup, approvedKube, env);
  if (postReadTrust.server !== server || postReadTrust.caSha256 !== caSha256) {
    fail('Kubernetes cluster trust drifted during the namespace preflight read.');
  }

  if (listRes.status !== 0) {
    fail(`Kubernetes namespace preflight failed: ${redact((listRes.stderr || listRes.stdout || `exit ${listRes.status}`).trim())}`);
  }
  const list = parseStrictJson(listRes.stdout, 'Kubernetes NamespaceList');
  if (!isPlainObject(list) ||
      list.apiVersion !== 'v1' ||
      list.kind !== 'NamespaceList' ||
      !Array.isArray(list.items) ||
      !isPlainObject(list.metadata)) {
    fail('Kubernetes returned an invalid or unexpected NamespaceList response.');
  }
  if ((typeof list.metadata.continue === 'string' && list.metadata.continue.length > 0) ||
      list.metadata.continue !== undefined && typeof list.metadata.continue !== 'string' ||
      (list.metadata.remainingItemCount !== undefined && list.metadata.remainingItemCount !== 0)) {
    fail('Kubernetes returned an incomplete NamespaceList page.');
  }
  if (list.items.length > 0) {
    fail(`Namespace/${NAMESPACE} already exists or is terminating; fresh install requires it to be absent.`);
  }

  return {
    context,
    server,
    caSha256,
    apiVersion: 'v1',
    kind: 'NamespaceList',
    itemsCount: 0,
  };
}

function resolveAgentweaverCliPath(overrides) {
  if (typeof overrides.cliPath === 'string' && overrides.cliPath.length > 0) {
    return overrides.cliPath;
  }
  const configured = process.env.AGENTWEAVER_CLI_PATH;
  if (configured !== undefined) {
    if (typeof configured !== 'string' || !path.isAbsolute(configured)) {
      fail('AGENTWEAVER_CLI_PATH must be an absolute path to the agentweaver executable.');
    }
    const expectedName = process.platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';
    if (path.basename(configured).toLowerCase() !== expectedName) {
      fail(`AGENTWEAVER_CLI_PATH must name ${expectedName}.`);
    }
    return path.resolve(configured);
  }
  return 'agentweaver';
}

function cliChildEnv() {
  const env = { ...process.env };
  const excluded = new Set(CLI_TARGET_ENV_VARS);
  for (const key of Object.keys(env)) {
    if (excluded.has(key.toUpperCase())) delete env[key];
  }
  return env;
}

function verifyCanonicalPolicyPreflight(exec, root, gateway, policyPin, modelHosts, overrides) {
  const cliPath = resolveAgentweaverCliPath(overrides);
  const env = cliChildEnv();
  const targetArgs = [
    '--gateway-url', gateway.gatewayUrl,
    '--broker-issuer', gateway.brokerIssuer,
    '--client-id', gateway.clientId,
    '--api-audience', gateway.apiAudience,
    '--tenant-id', gateway.tenantId,
  ];

  const authRes = exec(cliPath, ['auth', 'status', '--scope', 'api.read', ...targetArgs],
    { check: false, cwd: root, env });
  if (authRes.status !== 0) {
    fail(`CLI auth status check failed: ${redact((authRes.stderr || authRes.stdout || `exit ${authRes.status}`).trim())}`);
  }
  const authStatus = parseStrictJson(authRes.stdout, 'CLI auth status');
  const expectedIssuerOrigin = new URL(gateway.brokerIssuer).origin;
  if (!isPlainObject(authStatus) ||
      authStatus.isSignedIn !== true ||
      typeof authStatus.actorId !== 'string' || !authStatus.actorId.trim() ||
      authStatus.issuer !== expectedIssuerOrigin ||
      authStatus.clientId !== gateway.clientId ||
      authStatus.audience !== gateway.apiAudience ||
      authStatus.gateway !== gateway.gatewayUrl ||
      typeof authStatus.tenantId !== 'string' ||
      authStatus.tenantId.toLowerCase() !== gateway.tenantId.toLowerCase() ||
      authStatus.projectId !== null ||
      authStatus.runId !== null) {
    fail('CLI auth status is not signed in or does not match the trusted Gateway/Broker configuration.');
  }

  const preflightArgs = [
    'policy', 'preflight',
    '--scope', 'platform',
    '--policy-id', policyPin.policyId,
    '--revision', String(policyPin.revision),
    '--content-sha256', policyPin.contentSha256,
    '--source-epoch', String(policyPin.sourceEpoch),
    ...modelHosts.flatMap(host => ['--model-host', host]),
    ...targetArgs,
  ];
  const policyRes = exec(cliPath, preflightArgs, { check: false, cwd: root, env });
  if (policyRes.status !== 0) {
    fail(`Platform Policy preflight failed: ${redact((policyRes.stderr || policyRes.stdout || `exit ${policyRes.status}`).trim())}`);
  }
  const policy = parseStrictJson(policyRes.stdout, 'Platform Policy preflight');
  if (!isPlainObject(policy) ||
      policy.policyId !== policyPin.policyId ||
      policy.revision !== policyPin.revision ||
      policy.contentSha256 !== policyPin.contentSha256 ||
      policy.sourceEpoch !== policyPin.sourceEpoch ||
      typeof policy.governanceDecisionId !== 'string' ||
      !GUID.test(policy.governanceDecisionId) ||
      policy.governanceDecisionId === '00000000-0000-0000-0000-000000000000' ||
      !Number.isSafeInteger(policy.governanceDecisionSequence) ||
      policy.governanceDecisionSequence <= 0 ||
      typeof policy.governanceDecisionHash !== 'string' ||
      !HEX_64.test(policy.governanceDecisionHash) ||
      policy.policyMode !== 'Allowlist' ||
      !Array.isArray(policy.verifiedModelHosts) ||
      policy.verifiedModelHosts.some(host => typeof host !== 'string' || !host.trim())) {
    fail('Platform Policy preflight returned a mismatched, non-Allowlist, or invalid result.');
  }
  const uniqueVerifiedHosts = new Set(policy.verifiedModelHosts);
  if (uniqueVerifiedHosts.size !== policy.verifiedModelHosts.length) {
    fail('Platform Policy preflight returned duplicate verifiedModelHosts.');
  }
  const sortedVerifiedHosts = [...policy.verifiedModelHosts].sort();
  const sortedRenderedHosts = [...modelHosts].sort();
  if (!isDeepStrictEqual(sortedVerifiedHosts, sortedRenderedHosts)) {
    fail('Platform Policy preflight verifiedModelHosts does not match the rendered model host set.');
  }

  return {
    actorId: authStatus.actorId,
    policyId: policy.policyId,
    revision: policy.revision,
    contentSha256: policy.contentSha256,
    sourceEpoch: policy.sourceEpoch,
    governanceDecisionId: policy.governanceDecisionId,
    governanceDecisionSequence: policy.governanceDecisionSequence,
    governanceDecisionHash: policy.governanceDecisionHash,
    policyMode: policy.policyMode,
    verifiedModelHosts: sortedVerifiedHosts,
  };
}

function verifyCanonicalPostgresFreshness(exec, root, resourceGroup, freshness) {
  const expectedTarget = p1PostgresTarget(resourceGroup);
  const projectPath = path.join(root, 'tools', 'P1PostgresInitializer', 'P1PostgresInitializer.csproj');
  const result = exec('dotnet', [
    'run', '--project', projectPath, '--no-launch-profile', '--',
    '--check-fresh',
    '--source-sha', freshness.sourceSha,
    '--plan-sha256', freshness.planSha256,
  ], {
    check: false,
    cwd: root,
    env: { ...process.env, AGENTWEAVER_INSTALL_TARGET: resourceGroup },
    timeout: 600_000,
  });
  if (result.status !== 0) {
    fail(`PostgreSQL freshness check failed: ${redact((result.stderr || result.stdout || `exit ${result.status}`).trim())}`);
  }
  const lines = (result.stdout ?? '').replace(/\r\n/g, '\n').trimEnd().split('\n');
  const marker = lines.pop()?.trim();
  if (marker !== POSTGRES_FRESH_MARKER) {
    fail(`PostgreSQL freshness check did not emit the exact ${POSTGRES_FRESH_MARKER} marker.`);
  }
  const report = parseStrictJson(lines.join('\n'), 'PostgreSQL freshness report');
  const expectedGroupId = `/subscriptions/${expectedTarget.subscriptionId}/resourceGroups/${resourceGroup}`;
  const expectedServerId =
    `${expectedGroupId}/providers/Microsoft.DBforPostgreSQL/flexibleServers/${resourceGroup}-pg`;
  if (!isPlainObject(report) ||
      report.mode !== 'check-fresh' ||
      report.fresh !== true ||
      report.writes !== false ||
      report.readOnlyInputOnly !== true ||
      report.sourceSha !== freshness.sourceSha ||
      report.planSha256 !== freshness.planSha256 ||
      report.resourceGroup !== resourceGroup ||
      typeof report.subscriptionId !== 'string' ||
      report.subscriptionId.toLowerCase() !== expectedTarget.subscriptionId.toLowerCase() ||
      typeof report.resourceGroupId !== 'string' ||
      report.resourceGroupId.toLowerCase() !== expectedGroupId.toLowerCase() ||
      typeof report.postgresServerId !== 'string' ||
      report.postgresServerId.toLowerCase() !== expectedServerId.toLowerCase() ||
      report.postgresHost !== expectedTarget.postgresHost ||
      report.connectionHost !== expectedTarget.postgresHost ||
      report.connectionPort !== 5432 ||
      report.sslMode !== 'VerifyFull' ||
      report.gssEncryptionMode !== 'Disable' ||
      report.database !== expectedTarget.database ||
      report.operator !== expectedTarget.operatorName) {
    fail('PostgreSQL freshness report did not match the expected fresh, read-only target identity.');
  }
  return report;
}

async function runCanonicalPreflight(exec, context, root, resourceGroup, approvedInput, modelHosts, overrides) {
  const runOnce = () => {
    const namespace = verifyCanonicalNamespaceAbsent(
      exec, context, root, resourceGroup, approvedInput.kubernetes);
    const policy = verifyCanonicalPolicyPreflight(
      exec, root, approvedInput.gateway, approvedInput.policyPin, modelHosts, overrides);
    const postgres = verifyCanonicalPostgresFreshness(
      exec, root, resourceGroup, approvedInput.freshness);
    return { namespace, policy, postgres };
  };

  const first = runOnce();
  const second = runOnce();
  if (!isDeepStrictEqual(first, second)) {
    fail('Canonical preflight detected drift between repeated read-only checks.');
  }
  return {
    passed: true,
    passes: 2,
    reservation: false,
    ...first,
  };
}

export function buildCanonicalInstallPinData(approvedPreflight, modelHosts, digests) {
  const sortedModelHosts = [...modelHosts].sort();
  const sortedImages = Object.fromEntries(
    [...digests.entries()].sort(([a], [b]) => a.localeCompare(b)),
  );
  const modelHostsSha256 = createHash('sha256')
    .update(JSON.stringify(sortedModelHosts), 'utf8')
    .digest('hex');
  const pinIdentity = {
    policyId: approvedPreflight.policyPin.policyId,
    revision: approvedPreflight.policyPin.revision,
    contentSha256: approvedPreflight.policyPin.contentSha256,
  };
  const operationDigest = createHash('sha256')
    .update(JSON.stringify({
      schemaVersion: 1,
      target: approvedPreflight.target,
      kubernetes: approvedPreflight.kubernetes,
      gateway: approvedPreflight.gateway,
      policyPin: pinIdentity,
      freshness: approvedPreflight.freshness,
      policySource: approvedPreflight.policySource ?? null,
      modelHosts: sortedModelHosts,
      images: sortedImages,
    }), 'utf8')
    .digest('hex');
  return {
    schemaVersion: '1',
    target: approvedPreflight.target,
    kubernetesApiServer: approvedPreflight.kubernetes.apiServer,
    kubernetesCaSha256: approvedPreflight.kubernetes.caSha256,
    policyId: approvedPreflight.policyPin.policyId,
    policyRevision: String(approvedPreflight.policyPin.revision),
    policyContentSha256: approvedPreflight.policyPin.contentSha256,
    sourceSha: approvedPreflight.freshness.sourceSha,
    planSha256: approvedPreflight.freshness.planSha256,
    modelHostsSha256,
    operationDigest,
  };
}

function kubectlWithPinnedTrust(exec, context, root, resourceGroup, approvedKube, args, options = {}) {
  const env = kubectlChildEnv();
  const { server, hostname, caPem, caSha256 } = readVerifiedKubernetesClusterTrust(
    exec, context, root, resourceGroup, approvedKube, env);
  const caDir = mkdtempSync(path.join(tmpdir(), 'agentweaver-kube-ca-'));
  const caFile = path.join(caDir, 'ca.pem');
  let res;
  try {
    writeFileSync(caFile, caPem, 'utf8');
    res = exec('kubectl', [
      ...args,
      '--context', context,
      '--server', server,
      '--certificate-authority', caFile,
      '--tls-server-name', hostname,
      '--insecure-skip-tls-verify=false',
      '--request-timeout=15s',
    ], { check: false, cwd: root, env, ...options });
  } finally {
    rmSync(caDir, { recursive: true, force: true });
  }
  const postTrust = readVerifiedKubernetesClusterTrust(
    exec, context, root, resourceGroup, approvedKube, env);
  if (postTrust.server !== server || postTrust.caSha256 !== caSha256) {
    fail('Kubernetes cluster trust drifted during the pinned Kubernetes operation.');
  }
  return res;
}

function readCanonicalNamespaceList(exec, context, root, resourceGroup, approvedKube) {
  const listRes = kubectlWithPinnedTrust(
    exec, context, root, resourceGroup, approvedKube,
    ['get', '--raw', `/api/v1/namespaces?fieldSelector=${encodeURIComponent(`metadata.name=${NAMESPACE}`)}`],
  );
  if (listRes.status !== 0) {
    fail(`Kubernetes namespace preflight failed: ${redact((listRes.stderr || listRes.stdout || `exit ${listRes.status}`).trim())}`);
  }
  const list = parseStrictJson(listRes.stdout, 'Kubernetes NamespaceList');
  if (!isPlainObject(list) ||
      list.apiVersion !== 'v1' ||
      list.kind !== 'NamespaceList' ||
      !Array.isArray(list.items) ||
      !isPlainObject(list.metadata)) {
    fail('Kubernetes returned an invalid or unexpected NamespaceList response.');
  }
  if ((typeof list.metadata.continue === 'string' && list.metadata.continue.length > 0) ||
      (list.metadata.continue !== undefined && typeof list.metadata.continue !== 'string') ||
      (list.metadata.remainingItemCount !== undefined && list.metadata.remainingItemCount !== 0)) {
    fail('Kubernetes returned an incomplete NamespaceList page.');
  }
  return list;
}

function mountCoversFile(mounts, volumes, filePath, requireSecret = false) {
  if (typeof filePath !== 'string' || !filePath.startsWith('/')) return false;
  const normalized = path.posix.normalize(filePath);
  for (const mount of mounts ?? []) {
    const mountPath = typeof mount?.mountPath === 'string' ? path.posix.normalize(mount.mountPath) : '';
    if (!mountPath || !mountPath.startsWith('/')) continue;
    if (normalized !== mountPath && !normalized.startsWith(mountPath.endsWith('/') ? mountPath : `${mountPath}/`)) {
      continue;
    }
    const volume = (volumes ?? []).find(v => v?.name === mount.name);
    if (!volume) continue;
    if (requireSecret && !volume.secret?.secretName) continue;
    if (!requireSecret && !volume.secret?.secretName && !volume.configMap?.name) continue;
    return true;
  }
  return false;
}

const POLICY_SOURCE_TLS_MOUNT = '/var/run/environment-policy-source-tls';

export function applyCanonicalPolicySourceWiring(resources, policySource) {
  if (!policySource) return;
  const envDeployment = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'environment');
  const envPodSpec = envDeployment?.spec?.template?.spec;
  const envContainer = envPodSpec?.containers?.find(c => c?.name === 'environment');
  const envConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
  const projectsConfig = resources.find(r =>
    r.kind === 'ConfigMap' && r.metadata?.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
  if (!envPodSpec || !envContainer || !envConfig?.data || !projectsConfig?.data) {
    fail('Kustomize must render Deployment/environment and runtime ConfigMaps for canonical policySource wiring.');
  }
  if (!envPodSpec.volumes.some(v => v.name === 'policy-source-tls')) {
    envPodSpec.volumes.push({
      name: 'policy-source-tls',
      secret: {
        secretName: policySource.environmentClientSecretName,
        optional: false,
        defaultMode: 288,
        items: [
          { key: 'tls.crt', path: 'tls.crt' },
          { key: 'tls.key', path: 'tls.key' },
        ],
      },
    });
  }
  if (!envContainer.volumeMounts.some(m => m.name === 'policy-source-tls')) {
    envContainer.volumeMounts.push({
      name: 'policy-source-tls',
      mountPath: POLICY_SOURCE_TLS_MOUNT,
      readOnly: true,
    });
  }
  Object.assign(envConfig.data, {
    Environment__PlatformEgress__Source__Enabled: 'true',
    Environment__PlatformEgress__Source__Tls__ClientCertificatePemPath: `${POLICY_SOURCE_TLS_MOUNT}/tls.crt`,
    Environment__PlatformEgress__Source__Tls__ClientPrivateKeyPemPath: `${POLICY_SOURCE_TLS_MOUNT}/tls.key`,
    Environment__PlatformEgress__Source__Tls__ClientCertificateSha256: policySource.environmentClientCertificateSha256,
    Environment__PlatformEgress__Source__Tls__BackendCaSha256: policySource.backendCaSha256,
    Environment__PlatformEgress__Source__Tls__ProjectsPins__0__Sha256: policySource.projectsCertificateSha256,
    Environment__PlatformEgress__Source__Tls__ProjectsPins__0__RetireAtUtc: policySource.pinRetireAtUtc,
  });
  Object.assign(projectsConfig.data, {
    ProjectsConfig__PolicySource__Enabled: 'true',
    ProjectsConfig__PolicySource__BackendCaSha256: policySource.backendCaSha256,
    ProjectsConfig__PolicySource__EnvironmentPins__0__Sha256: policySource.environmentClientCertificateSha256,
    ProjectsConfig__PolicySource__EnvironmentPins__0__RetireAtUtc: policySource.pinRetireAtUtc,
  });
}

export function verifyCanonicalRuntimeSourceConfig(resources, now = Date.now) {
  const envConfig = resources.find(r => r.kind === 'ConfigMap' && r.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
  const envData = envConfig?.data ?? {};
  const envDeployment = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'environment');
  const envPodSpec = envDeployment?.spec?.template?.spec;
  const envContainer = envPodSpec?.containers?.find(c => c?.name === 'environment');
  const envValues = { ...envData };
  for (const entry of envContainer?.env ?? []) {
    if (typeof entry?.name === 'string' && typeof entry?.value === 'string') {
      envValues[entry.name] = entry.value;
    }
  }
  if (envValues[CANONICAL_PLATFORM_EGRESS_SOURCE_ENABLED_KEY] !== 'true') {
    fail(`${CANONICAL_PLATFORM_EGRESS_SOURCE_ENABLED_KEY} must be "true" in canonical mode.`);
  }
  const tlsPrefix = 'Environment__PlatformEgress__Source__Tls__';
  const clientCertPath = envValues[`${tlsPrefix}ClientCertificatePemPath`];
  const clientKeyPath = envValues[`${tlsPrefix}ClientPrivateKeyPemPath`];
  const clientCertSha = envValues[`${tlsPrefix}ClientCertificateSha256`];
  const backendCaPath = envValues[`${tlsPrefix}BackendCaPemPath`] ?? '/var/run/service-backend-ca/ca.crt';
  const backendCaSha = envValues[`${tlsPrefix}BackendCaSha256`];
  const pin0Sha = envValues[`${tlsPrefix}ProjectsPins__0__Sha256`];
  const pin0Retire = envValues[`${tlsPrefix}ProjectsPins__0__RetireAtUtc`];
  if (!clientCertPath?.startsWith('/') || !clientKeyPath?.startsWith('/') ||
      !HEX_64.test((clientCertSha ?? '').toLowerCase()) ||
      !HEX_64.test((backendCaSha ?? '').toLowerCase()) ||
      !HEX_64.test((pin0Sha ?? '').toLowerCase()) ||
      typeof pin0Retire !== 'string' || !pin0Retire.endsWith('Z') ||
      !Number.isFinite(Date.parse(pin0Retire)) || Date.parse(pin0Retire) <= now()) {
    fail('Canonical mode requires a complete Environment:PlatformEgress:Source:Tls profile ' +
      '(ClientCertificatePemPath, ClientPrivateKeyPemPath, ClientCertificateSha256, BackendCaSha256, ' +
      'and active ProjectsPins__0) on ConfigMap/environment-runtime-config.');
  }
  if (!mountCoversFile(envContainer?.volumeMounts, envPodSpec?.volumes, clientCertPath, true) ||
      !mountCoversFile(envContainer?.volumeMounts, envPodSpec?.volumes, clientKeyPath, true) ||
      !mountCoversFile(envContainer?.volumeMounts, envPodSpec?.volumes, backendCaPath, false)) {
    fail('Deployment/environment must mount the Secret-backed Environment:PlatformEgress:Source:Tls client ' +
      'certificate, private key, and backend CA files.');
  }
  const projectsBase = envValues.ProjectsConfig__BaseAddress;
  if (projectsBase !== 'https://projects-config.agentweaver.svc.cluster.local:8443/') {
    fail('ConfigMap/environment-runtime-config must set ProjectsConfig__BaseAddress to ' +
      'https://projects-config.agentweaver.svc.cluster.local:8443/.');
  }
  const projectsConfig = resources.find(r =>
    r.kind === 'ConfigMap' && r.metadata?.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
  const projectsDeployment = resources.find(r =>
    r.kind === 'Deployment' && r.metadata?.name === 'projects-config');
  const projectsValues = { ...(projectsConfig?.data ?? {}) };
  const projectsContainer = projectsDeployment?.spec?.template?.spec?.containers?.find(
    c => c?.name === 'projects-config');
  for (const entry of projectsContainer?.env ?? []) {
    if (typeof entry?.name === 'string' && typeof entry?.value === 'string') {
      projectsValues[entry.name] = entry.value;
    }
  }
  if (projectsValues.ProjectsConfig__PolicySource__Enabled !== 'true') {
    fail('ProjectsConfig__PolicySource__Enabled must be "true" when Environment:PlatformEgress:Source:Enabled is true.');
  }
  const envEgress = resources.find(r =>
    r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'environment-agenthost-egress');
  const projectsNet = resources.find(r =>
    r.kind === 'CiliumNetworkPolicy' && r.metadata?.name === 'projects-config-network');
  const hasEnvToProjects = (envEgress?.spec?.egress ?? []).some(rule =>
    (rule.toEndpoints ?? []).some(ep => ep.matchLabels?.['agentweaver.io/workload'] === 'projects-config') &&
    (rule.toPorts ?? []).some(tp => (tp.ports ?? []).some(p => String(p.port) === '8443' && p.protocol === 'TCP')));
  const hasProjectsFromEnv = (projectsNet?.spec?.ingress ?? []).some(rule =>
    (rule.fromEndpoints ?? []).some(ep => ep.matchLabels?.['agentweaver.io/workload'] === 'environment') &&
    (rule.toPorts ?? []).some(tp => (tp.ports ?? []).some(p => String(p.port) === '8443' && p.protocol === 'TCP')));
  if (!hasEnvToProjects || !hasProjectsFromEnv) {
    fail('CiliumNetworkPolicy rules must allow environment -> projects-config on TCP 8443 for canonical Policy source reads.');
  }
}

export function verifyCanonicalGatewaySettings(resources, gateway) {
  const gatewayConfig = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === 'gateway-runtime-config');
  const renderedIssuer = gatewayConfig?.data?.Identity__Issuer;
  if (renderedIssuer && new URL(gateway.brokerIssuer).origin !== new URL(renderedIssuer).origin) {
    fail(`approved gateway.brokerIssuer (${gateway.brokerIssuer}) does not match ` +
      `ConfigMap/gateway-runtime-config Identity__Issuer (${renderedIssuer}).`);
  }
  const renderedAudience = gatewayConfig?.data?.Identity__Audience;
  if (renderedAudience &&
      gateway.apiAudience.replace(/\/+$/, '') !== renderedAudience.replace(/\/+$/, '')) {
    fail(`approved gateway.apiAudience (${gateway.apiAudience}) does not match ` +
      `ConfigMap/gateway-runtime-config Identity__Audience (${renderedAudience}).`);
  }
  const envConfig = resources.find(resource =>
    resource.kind === 'ConfigMap' && resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
  const renderedTenant = envConfig?.data?.Environment__Database__WorkloadIdentity__TenantId;
  if (renderedTenant && gateway.tenantId.toLowerCase() !== renderedTenant.toLowerCase()) {
    fail(`approved gateway.tenantId (${gateway.tenantId}) does not match ` +
      `ConfigMap/${ENVIRONMENT_RUNTIME_CONFIG} tenant (${renderedTenant}).`);
  }
}

async function ensureCanonicalFreshInstallOrReplay(
  exec, context, root, resourceGroup, approvedPreflight, resources, modelHosts, digests, log,
) {
  const expectedPin = buildCanonicalInstallPinData(approvedPreflight, modelHosts, digests);
  const namespaceList = readCanonicalNamespaceList(
    exec, context, root, resourceGroup, approvedPreflight.kubernetes);
  if (namespaceList.items.length === 0) {
    const runBootstrapCheckOnce = () => {
      const list = readCanonicalNamespaceList(
        exec, context, root, resourceGroup, approvedPreflight.kubernetes);
      if (list.items.length > 0) {
        fail(`Namespace/${NAMESPACE} already exists or is terminating; fresh install requires it to be absent.`);
      }
      const postgres = verifyCanonicalPostgresFreshness(
        exec, root, resourceGroup, approvedPreflight.freshness);
      return { itemsCount: 0, postgres };
    };
    const first = runBootstrapCheckOnce();
    const second = runBootstrapCheckOnce();
    if (!isDeepStrictEqual(first, second)) {
      fail('Canonical fresh install preflight detected drift between repeated read-only checks.');
    }
    requireClusterPermission(exec, context, root, 'create', 'namespaces',
      'create the fresh target namespace');
    const namespaceResource = structuredClone(resources.find(resource =>
      resource.kind === 'Namespace' && resource.metadata?.name === NAMESPACE));
    if (!namespaceResource) {
      fail(`Kustomize must render Namespace/${NAMESPACE} for canonical fresh install.`);
    }
    namespaceResource.metadata.annotations = {
      ...(namespaceResource.metadata.annotations ?? {}),
      [CANONICAL_INSTALL_PIN_ANNOTATION]: JSON.stringify(expectedPin),
    };
    const createRes = kubectlWithPinnedTrust(
      exec, context, root, resourceGroup, approvedPreflight.kubernetes,
      ['create', '--filename', '-'],
      { input: stringify(namespaceResource) },
    );
    if (createRes.status !== 0) {
      fail(`Could not create Namespace/${NAMESPACE}: ${redact((createRes.stderr || createRes.stdout || `exit ${createRes.status}`).trim())}`);
    }
    log(`Created Namespace/${NAMESPACE} with atomic canonical install pin for target ` +
      `${approvedPreflight.target} (policy ${approvedPreflight.policyPin.policyId} rev ` +
      `${approvedPreflight.policyPin.revision}).`);
    return { replay: false, pin: expectedPin };
  }
  if (namespaceList.items.length !== 1) {
    fail(`Kubernetes returned an unexpected NamespaceList for Namespace/${NAMESPACE}.`);
  }
  const namespaceObj = namespaceList.items[0];
  if (namespaceObj?.status?.phase === 'Terminating' || namespaceObj?.metadata?.deletionTimestamp) {
    fail(`Namespace/${NAMESPACE} is terminating; canonical fresh install requires an absent or active matching pinned target.`);
  }
  const rawPin = namespaceObj?.metadata?.annotations?.[CANONICAL_INSTALL_PIN_ANNOTATION];
  if (typeof rawPin !== 'string' || !rawPin.trim()) {
    fail(`Namespace/${NAMESPACE} already exists without ${CANONICAL_INSTALL_PIN_ANNOTATION}; ` +
      'canonical fresh install refuses existing targets.');
  }
  let existingPin;
  try {
    existingPin = parseStrictJson(rawPin, `Namespace/${NAMESPACE} ${CANONICAL_INSTALL_PIN_ANNOTATION}`);
  } catch (error) {
    fail(`Namespace/${NAMESPACE} has an invalid ${CANONICAL_INSTALL_PIN_ANNOTATION} annotation: ${error.message}`);
  }
  if (!isDeepStrictEqual(existingPin, expectedPin)) {
    fail(`Existing ${CANONICAL_INSTALL_PIN_ANNOTATION} on Namespace/${NAMESPACE} does not match the target, ` +
      'policy pin, or operation; refusing a second or changed target operation.');
  }
  const verifyTrustOnce = () => readVerifiedKubernetesClusterTrust(
    exec, context, root, resourceGroup, approvedPreflight.kubernetes, kubectlChildEnv());
  const firstTrust = verifyTrustOnce();
  const secondTrust = verifyTrustOnce();
  if (firstTrust.server !== secondTrust.server || firstTrust.caSha256 !== secondTrust.caSha256) {
    fail('Canonical replay preflight detected Kubernetes cluster trust drift.');
  }
  log(`Verified exact canonical install pin replay for target ${approvedPreflight.target} ` +
    `(policy ${approvedPreflight.policyPin.policyId} rev ${approvedPreflight.policyPin.revision}).`);
  return { replay: true, pin: expectedPin };
}

const AGENTHOST_PLATFORM_EGRESS_POLICY = 'agenthost-platform-egress';
const AGENTHOST_PLATFORM_EGRESS_SEED = {
  apiVersion: 'cilium.io/v2',
  kind: 'CiliumNetworkPolicy',
  metadata: {
    name: AGENTHOST_PLATFORM_EGRESS_POLICY,
    namespace: NAMESPACE,
    labels: { 'agentweaver.io/service': 'agenthost' },
  },
  spec: {
    endpointSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
    egress: [{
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
      }],
    }],
  },
};

/** Creates the provider-owned DNS seed when absent; in canonical mode, requires any existing policy to be System-only (DNS-only). */
export function ensureAgentHostPlatformEgressSeed(exec, context, root, { requireSystemOnly = false } = {}) {
  const existing = kubectl(exec, context, [
    'get', 'ciliumnetworkpolicies.cilium.io', AGENTHOST_PLATFORM_EGRESS_POLICY,
    '--ignore-not-found=true', '--output=json',
  ], root, `Could not read CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY}`);
  if (existing.stdout.trim()) {
    let policy;
    try {
      policy = JSON.parse(existing.stdout);
    } catch {
      fail(`Kubernetes returned invalid JSON for CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY}.`);
    }
    if (policy.apiVersion !== 'cilium.io/v2' || policy.kind !== 'CiliumNetworkPolicy' ||
        policy.metadata?.name !== AGENTHOST_PLATFORM_EGRESS_POLICY ||
        policy.metadata?.namespace !== NAMESPACE) {
      fail(`Kubernetes returned an unexpected object for CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY}.`);
    }
    if (requireSystemOnly && !isDeepStrictEqual(policy.spec, AGENTHOST_PLATFORM_EGRESS_SEED.spec)) {
      fail(`CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} is not System-only (DNS-only); ` +
        'refusing canonical install.');
    }
    return false;
  }

  const created = exec('kubectl', [
    'create', '--filename', '-', '--context', context, '--namespace', NAMESPACE,
  ], { check: false, cwd: root, input: stringify(AGENTHOST_PLATFORM_EGRESS_SEED) });
  if (created.status === 0) return true;
  const diagnostic = (created.stderr || created.stdout || `exit ${created.status}`).trim();
  if (/^Error from server \(AlreadyExists\):/m.test(diagnostic)) return false;
  fail(`Could not create CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY}: ${diagnostic}`);
}

function findJob(resources, name) {
  const matches = resources.filter(resource =>
    resource.kind === 'Job' && resource.metadata?.name === name);
  if (matches.length !== 1) fail(`Kustomize must render exactly one Job/${name}.`);
  return matches[0];
}

function findMigrationResource(resources, kind, name) {
  const matches = resources.filter(resource =>
    resource.kind === kind && resource.metadata?.name === name);
  if (matches.length !== 1) fail(`Kustomize must render exactly one ${kind}/${name}.`);
  return matches[0];
}

function brokerMigrationResourceDifferences(expected, actual) {
  const fields = [];
  for (const field of ['apiVersion', 'kind']) {
    if (actual[field] !== expected[field]) fields.push(field);
  }
  for (const field of ['name', 'namespace']) {
    if (actual.metadata?.[field] !== expected.metadata?.[field]) fields.push(`metadata.${field}`);
  }
  for (const field of ['labels', 'annotations']) {
    for (const [key, value] of Object.entries(expected.metadata?.[field] ?? {})) {
      if (actual.metadata?.[field]?.[key] !== value) fields.push(`metadata.${field}.${key}`);
    }
  }

  if (expected.kind === 'ServiceAccount') {
    if ((actual.automountServiceAccountToken ?? true) !==
        (expected.automountServiceAccountToken ?? true)) {
      fields.push('automountServiceAccountToken');
    }
  } else if (expected.kind === 'CiliumNetworkPolicy') {
    if (!isDeepStrictEqual(actual.spec, expected.spec)) fields.push('spec');
    if (!isDeepStrictEqual(actual.specs ?? [], expected.specs ?? [])) fields.push('specs');
  } else if (expected.kind === 'ConfigMap') {
    const expectedData = expected.data ?? {};
    const actualData = actual.data ?? {};
    for (const key of new Set([...Object.keys(expectedData), ...Object.keys(actualData)])) {
      if (actualData[key] !== expectedData[key]) fields.push(`data.${key}`);
    }
    const expectedBinaryData = expected.binaryData ?? {};
    const actualBinaryData = actual.binaryData ?? {};
    for (const key of new Set([...Object.keys(expectedBinaryData), ...Object.keys(actualBinaryData)])) {
      if (actualBinaryData[key] !== expectedBinaryData[key]) fields.push(`binaryData.${key}`);
    }
  }
  return fields;
}

function requireMatchingBrokerMigrationResource(expected, actual) {
  const fields = brokerMigrationResourceDifferences(expected, actual);
  if (fields.length) {
    fail(`Existing ${expected.kind}/${expected.metadata.name} conflicts with the rendered Broker migration resource ` +
      `(different fields: ${fields.join(', ')}).`);
  }
}

function readExistingBrokerMigrationResource(exec, context, resource, root) {
  const name = resource.metadata.name;
  const kind = resource.kind.toLowerCase();
  const result = kubectl(exec, context, [
    'get', kind, name, '--ignore-not-found=true', '--output=json',
  ], root, `Could not read ${resource.kind}/${name}`);
  if (!result.stdout.trim()) return undefined;
  try {
    return JSON.parse(result.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for ${resource.kind}/${name}.`);
  }
}

function ensureBrokerMigrationResources(resources, exec, context, root, log) {
  const missing = [];
  for (const resource of resources) {
    const existing = readExistingBrokerMigrationResource(exec, context, resource, root);
    if (!existing) {
      missing.push(resource);
      continue;
    }
    requireMatchingBrokerMigrationResource(resource, existing);
    log(`Using existing ${resource.kind}/${resource.metadata.name}.`);
  }

  const preflighted = [];
  for (const resource of missing) {
    const name = `${resource.kind}/${resource.metadata.name}`;
    const result = exec('kubectl', [
      'create', '--dry-run=server', '--field-manager', 'agentweaver-db-maintenance',
      '--filename', '-', '--output=name',
      '--context', context, '--namespace', NAMESPACE,
    ], { check: false, cwd: root, input: stringify(resource) });
    if (result.status === 0) {
      preflighted.push(resource);
      continue;
    }

    const diagnostic = (result.stderr || result.stdout || `exit ${result.status}`).trim();
    if (!/already exists/i.test(diagnostic)) {
      fail(`Could not validate ${name}: ${diagnostic}`);
    }
    const raced = readExistingBrokerMigrationResource(exec, context, resource, root);
    if (!raced) fail(`Could not read ${name} after another deploy created it.`);
    requireMatchingBrokerMigrationResource(resource, raced);
    log(`Using existing ${name}.`);
  }

  for (const resource of preflighted) {
    const name = `${resource.kind}/${resource.metadata.name}`;
    const result = exec('kubectl', [
      'create', '--field-manager', 'agentweaver-db-maintenance', '--filename', '-',
      '--context', context, '--namespace', NAMESPACE,
    ], { check: false, cwd: root, input: stringify(resource) });
    if (result.status !== 0) {
      const diagnostic = (result.stderr || result.stdout || `exit ${result.status}`).trim();
      if (!/already exists/i.test(diagnostic)) {
        fail(`Could not create ${name}: ${diagnostic}`);
      }
      const raced = readExistingBrokerMigrationResource(exec, context, resource, root);
      if (!raced) fail(`Could not read ${name} after another deploy created it.`);
      requireMatchingBrokerMigrationResource(resource, raced);
      log(`Using existing ${name}.`);
      continue;
    }
    const created = readExistingBrokerMigrationResource(exec, context, resource, root);
    if (!created) fail(`Kubernetes did not return ${name} after creation.`);
    requireMatchingBrokerMigrationResource(resource, created);
    log(`Created ${name}.`);
  }
}

/**
 * Fails unless the kubectl context points at the selected target's API server. The default target
 * only has to avoid every other registered target, so its existing contexts keep working.
 */
export function assertTargetContext(exec, context, root, resourceGroup = 'agentweaver') {
  const server = must(exec, 'kubectl', ['config', 'view', '--minify', '--context', context,
    '--output', 'jsonpath={.clusters[0].cluster.server}'], { cwd: root },
  'Could not read the API server of the selected kubectl context').stdout.trim();
  const expected = installTarget(resourceGroup)?.aksApiServer;
  if (resourceGroup !== 'agentweaver' ? server !== expected
    : Object.values(INSTALL_TARGETS).some(target => target.aksApiServer && target.aksApiServer === server)) {
    fail(`kubectl context ${context} does not point at the ${resourceGroup} cluster.`);
  }
  return server;
}

function migrationJobs(
  root, exec, context, digests, registries, selectedRepositories, resourceGroup, pairs, runId, egressMode = 'legacy',
) {
  const selected = new Set(selectedRepositories);
  const jobs = [];
  let brokerMigrationResources;
  if (selected.has('agentweaver.identity.broker')) {
    const rendered = must(exec, 'kubectl', [
      'kustomize', path.join(root, 'deploy', 'k8s', 'migrations', 'identity-broker'),
    ], { cwd: root }, 'Broker migration Job rendering failed').stdout;
    const resources = parseKustomizeResources(applyTargetValues(rendered, pairs)).items;
    const serviceAccount = findMigrationResource(resources, 'ServiceAccount', 'identity-broker-migration');
    const egress = findMigrationResource(resources, 'CiliumNetworkPolicy', 'identity-broker-migration-egress');
    const configMap = findMigrationResource(resources, 'ConfigMap', 'identity-broker-migration-config');
    const clientId = serviceAccount.metadata?.annotations?.['azure.workload.identity/client-id'];
    const tenantId = serviceAccount.metadata?.annotations?.['azure.workload.identity/tenant-id'];
    if (!CLIENT_ID.test(clientId ?? '') || !CLIENT_ID.test(tenantId ?? '')) {
      fail('The rendered Broker migration ServiceAccount has an invalid workload identity.');
    }
    const identityResult = must(exec, 'az', [
      'identity', 'show', '--resource-group', resourceGroup,
      '--name', `${resourceGroup}-id-identity-broker-migration`,
      '--query', '{clientId:clientId,tenantId:tenantId}', '--output', 'json',
    ], { cwd: root }, 'Could not read the Broker migration identity');
    let identity;
    try {
      identity = JSON.parse(identityResult.stdout);
    } catch {
      fail('Azure CLI returned invalid Broker migration identity details.');
    }
    if (!CLIENT_ID.test(identity?.clientId ?? '') || !CLIENT_ID.test(identity?.tenantId ?? '')) {
      fail('Azure CLI did not return a valid Broker migration identity.');
    }
    if (clientId !== identity.clientId || tenantId !== identity.tenantId ||
        configMap.data?.IdentityBroker__Migration__WorkloadIdentityClientId !== clientId ||
        configMap.data?.IdentityBroker__Migration__WorkloadIdentityTenantId !== tenantId) {
      fail('The rendered Broker migration identity does not match the Azure identity in the selected subscription and target.');
    }
    serviceAccount.metadata.annotations['azure.workload.identity/client-id'] = identity.clientId;
    serviceAccount.metadata.annotations['azure.workload.identity/tenant-id'] = identity.tenantId;
    configMap.data.IdentityBroker__Migration__WorkloadIdentityClientId = identity.clientId;
    configMap.data.IdentityBroker__Migration__WorkloadIdentityTenantId = identity.tenantId;
    brokerMigrationResources = [serviceAccount, egress, configMap];
    jobs.push(prepareJob(findJob(resources, 'identity-broker-migration'), {
      image: migrationImage(digests, 'agentweaver.identity.broker', registries),
      name: `identity-broker-migration-${randomUUID().slice(0, 8)}`,
    }));
  }

  const p1Selected = P1_MIGRATION_IMAGES.filter(([, repository]) => selected.has(repository));
  if (p1Selected.length) {
    const rendered = must(exec, 'kubectl', [
      'kustomize', path.join(root, 'deploy', 'k8s', 'migrations', 'p1-postgres'),
    ], { cwd: root }, 'P1 migration Job rendering failed').stdout;
    const resources = parseKustomizeResources(applyTargetValues(rendered, pairs)).items;
    const identity = readResource(exec, context, 'serviceaccount', 'p1-postgres-migration', root);
    const clientId = identity.metadata?.annotations?.['azure.workload.identity/client-id'];
    if (!CLIENT_ID.test(clientId ?? '')) {
      fail('ServiceAccount/p1-postgres-migration has no configured workload identity client ID.');
    }
    jobs.push(...p1Selected.map(([name, repository]) => {
      const job = prepareJob(findJob(resources, name), {
        image: migrationImage(digests, repository, registries),
        name: `${name}-${randomUUID().slice(0, 8)}`,
      });
      for (const entry of job.spec.template.spec.containers[0].env ?? []) {
        if (entry.name.endsWith('__WorkloadIdentity__ClientId')) entry.value = clientId;
      }
      return job;
    }));
  }

  if (selected.has('agentweaver.identity.broker')) {
    const settleJob = buildProjectsConfigSettlementJob(
      root, exec, context, digests, registries, resourceGroup, pairs,
    );
    jobs.push(settleJob);
  }

  if (selected.has('agentweaver.projects.config')) {
    jobs.push(buildProjectsConfigMigrationJob(
      root, exec, context, digests, registries, resourceGroup, pairs,
      `projects-config-migration-${randomUUID().slice(0, 8)}`,
      undefined,
      runId,
      undefined,
      egressMode,
    ));
  }
  return { jobs, brokerMigrationResources };
}

export function buildProjectsConfigMigrationJob(
  root, exec, context, digests, registries, resourceGroup, pairs, name, commandOverride, runId, imageOverride,
  egressMode = 'legacy',
) {
  const projectsConfig = parse(applyTargetValues(readFileSync(path.join(root, 'deploy', 'k8s', 'migrations',
    'projects-config', 'job.yaml'), 'utf8'), pairs));
  const identity = readResource(exec, context, 'serviceaccount', 'projects-config-migration', root);
  const clientId = identity.metadata?.annotations?.['azure.workload.identity/client-id'];
  const expectedClientId = must(exec, 'az', [
    'identity', 'show', '--resource-group', resourceGroup, '--name', `${resourceGroup}-id-projects-config-migration`,
    '--query', 'clientId', '-o', 'tsv',
  ], { cwd: root }, 'Could not read the Projects & Config migration identity').stdout.trim();
  if (!CLIENT_ID.test(expectedClientId) || clientId !== expectedClientId) {
    fail('ServiceAccount/projects-config-migration does not name the approved migration identity.');
  }
  const job = prepareJob(projectsConfig, {
    image: imageOverride ?? migrationImage(digests, 'agentweaver.projects.config', registries),
    name,
  });
  if (typeof runId === 'string' && runId.length > 0) {
    job.metadata.labels = { ...(job.metadata.labels ?? {}), [MAINTENANCE_RUN_LABEL]: runId };
    job.spec.template.metadata = {
      ...(job.spec.template.metadata ?? {}),
      labels: { ...(job.spec.template.metadata?.labels ?? {}), [MAINTENANCE_RUN_LABEL]: runId },
    };
  }
  const container = job.spec.template.spec.containers[0];
  if (commandOverride) container.command = commandOverride;
  if (egressMode === 'canonical' && !commandOverride) {
    container.env = [
      ...(container.env ?? []).filter(entry => entry.name !== 'ProjectsConfig__Migration__EgressMode'),
      { name: 'ProjectsConfig__Migration__EgressMode', value: 'canonical' },
    ];
  }
  const setting = container.env
    .find(entry => entry.name === 'ProjectsConfig__Migration__WorkloadIdentity__ClientId');
  if (!setting) fail('Projects Config migration Job has no workload identity client ID setting.');
  setting.value = clientId;
  const connectionSetting = container.env
    .find(entry => entry.name === 'ConnectionStrings__ProjectsConfigMigration');
  if (!connectionSetting?.value) {
    fail('Projects Config migration Job has no PostgreSQL migration connection string.');
  }
  if (job.spec.template.metadata?.labels?.['azure.workload.identity/use'] !== 'true') {
    fail('Projects Config migration Job has no azure.workload.identity/use label.');
  }
  return job;
}

function buildProjectsConfigSettlementJob(root, exec, context, digests, registries, resourceGroup, pairs, runId) {
  return buildProjectsConfigMigrationJob(
    root, exec, context, digests, registries, resourceGroup, pairs,
    `projects-config-credential-settlement-${randomUUID().slice(0, 8)}`,
    ['dotnet', 'Agentweaver.Projects.Config.dll', '--settle-credential-operations'],
    runId,
  );
}

const CONSUME_GUARD_MIGRATION =
  'services/projects-config/Agentweaver.Projects.Config/Migrations/20261128012056_AddNativeAcsProjectPolicyBaselineConsumeGuard.cs';
const POSTGRES_PLAN_SOURCE = 'scripts/azure/lib/p1-postgres-plan.json';
const PROJECTS_CONFIG_PROGRAM_SOURCE = 'services/projects-config/Agentweaver.Projects.Config/Program.cs';

export function sourceSupportsConsumeGuard(exec, root, sourceSha, sourceTree) {
  if (!/^[0-9a-f]{40}$/.test(sourceSha ?? '')) return false;
  if (sourceTree !== undefined) {
    const treeCheck = exec('git', ['rev-parse', '--verify', `${sourceSha}^{tree}`], { check: false, cwd: root });
    if (treeCheck.status !== 0 || treeCheck.stdout.trim() !== sourceTree) return false;
  }
  const hasMigration = exec('git', ['cat-file', '-e', `${sourceSha}:${CONSUME_GUARD_MIGRATION}`],
    { check: false, cwd: root }).status === 0;
  if (!hasMigration) return false;
  const planRes = exec('git', ['show', `${sourceSha}:${POSTGRES_PLAN_SOURCE}`], { check: false, cwd: root });
  if (planRes.status !== 0) return false;
  try {
    const plan = JSON.parse(planRes.stdout);
    const service = plan?.services?.find(s => s?.schema === 'projects_config');
    const table = service?.tables?.find(t => t?.table === 'native_acs_project_policy_baselines');
    return Array.isArray(table?.updateColumns) && table.updateColumns.includes('consumed_revision');
  } catch {
    return false;
  }
}

export function sourceSupportsPairAVerifier(exec, root, sourceSha, sourceTree) {
  if (!/^[0-9a-f]{40}$/.test(sourceSha ?? '')) return false;
  if (sourceTree !== undefined) {
    const treeCheck = exec('git', ['rev-parse', '--verify', `${sourceSha}^{tree}`], { check: false, cwd: root });
    if (treeCheck.status !== 0 || treeCheck.stdout.trim() !== sourceTree) return false;
  }
  const programRes = exec('git', ['show', `${sourceSha}:${PROJECTS_CONFIG_PROGRAM_SOURCE}`],
    { check: false, cwd: root });
  return programRes.status === 0 && programRes.stdout.includes('--verify-projects-config-pair-a');
}

export async function verifyImageCapability({
  image, capability, root, exec,
  readImage = reference => verifyServiceRegistryImage(reference),
}) {
  let sourceSha;
  let sourceTree;
  try {
    ({ sourceSha, sourceTree } = await readImage(image));
  } catch (error) {
    fail(`Could not verify ${capability} for ${image}: ${redact(error.message)}`);
  }
  if (!/^[0-9a-f]{40}$/.test(sourceSha ?? '')) {
    fail(`Image ${image} has no valid source commit label for ${capability}.`);
  }
  exec('git', ['fetch', '--quiet', '--no-tags', 'origin', '+refs/heads/v1:refs/remotes/origin/v1'],
    { check: false, cwd: root });
  if (exec('git', ['merge-base', '--is-ancestor', sourceSha, 'refs/remotes/origin/v1'], { check: false, cwd: root }).status !== 0) {
    fail(`Image ${image} commit ${sourceSha} is not an ancestor of origin/v1.`);
  }
  if (sourceTree !== undefined) {
    const treeCheck = exec('git', ['rev-parse', '--verify', `${sourceSha}^{tree}`], { check: false, cwd: root });
    if (treeCheck.status !== 0 || treeCheck.stdout.trim() !== sourceTree) {
      fail(`Image ${image} tree ${sourceTree} does not match commit ${sourceSha}.`);
    }
  }
  if (capability === 'projects-config-settlement') {
    const shown = exec('git', ['show', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/Program.cs`],
      { check: false, cwd: root });
    if (shown.status !== 0 || !shown.stdout.includes('--settle-credential-operations')) {
      fail(`Projects & Config image ${image} (${sourceSha}) does not support --settle-credential-operations; ` +
        'co-deploy a capable agentweaver.projects.config image.');
    }
    return;
  } else if (capability === 'projects-config-consume-guard') {
    if (!sourceSupportsConsumeGuard(exec, root, sourceSha, sourceTree)) {
      fail(`Projects & Config image ${image} (${sourceSha}) lacks AddNativeAcsProjectPolicyBaselineConsumeGuard.`);
    }
    return;
  } else if (capability === 'projects-config-pair-a-verifier') {
    if (!sourceSupportsPairAVerifier(exec, root, sourceSha, sourceTree)) {
      fail(`Projects & Config image ${image} (${sourceSha}) lacks --verify-projects-config-pair-a.`);
    }
    return;
  }
  if (capability === 'identity-broker-disable-fence') {
    const hasMigration = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/identity/Agentweaver.Identity.Broker/Migrations/20261124020000_AddCredentialDisableClaims.cs`,
    ], { check: false, cwd: root });
    if (hasMigration.status !== 0) {
      fail(`Identity Broker rollback guard blocks ${image} (${sourceSha}): ` +
        'the database requires AddCredentialDisableClaims.');
    }
    return;
  }
  if (capability === 'projects-config-rate-card') {
    const hasClient = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/RuntimeRateCardOwnerClient.cs`,
    ], { check: false, cwd: root });
    if (hasClient.status !== 0) {
      fail(`Projects & Config image ${image} (${sourceSha}) does not support private Events rate-card reads; ` +
        'co-deploy a capable agentweaver.projects.config image.');
    }
    return;
  }
  if (capability === 'events-and-sessions-rate-card') {
    const hasEndpoint = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/events-and-sessions/Agentweaver.EventsAndSessions/Cost/RuntimeRateCardOwnerReadEndpoint.cs`,
    ], { check: false, cwd: root });
    if (hasEndpoint.status !== 0) {
      fail(`Events & Sessions image ${image} (${sourceSha}) does not support private Projects rate-card reads; ` +
        'co-deploy a capable agentweaver.eventsandsessions image.');
    }
    return;
  }
  if (capability === 'projects-config-provider-removal') {
    const hasClient = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/ModelProviderRemovalLegacyCheckClient.cs`,
    ], { check: false, cwd: root });
    const program = exec('git', [
      'show', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/Program.cs`,
    ], { check: false, cwd: root });
    if (hasClient.status !== 0 || program.status !== 0 || !program.stdout.includes('AddLoopbackCrl')) {
      fail(`Projects & Config image ${image} (${sourceSha}) does not support provider removal and loopback CRL; ` +
        'co-deploy a capable agentweaver.projects.config image.');
    }
    return;
  }
  if (capability === 'agenthost-mtls') {
    const program = exec('git', [
      'show', `${sourceSha}:services/agenthost/Agentweaver.AgentHost/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status !== 0 || !program.stdout.includes('ClientCertificateSha256Pins')) {
      fail(`AgentHost image ${image} (${sourceSha}) does not support pinned service mTLS; ` +
        'co-deploy a capable agentweaver.agenthost image or omit --agenthost-mtls.');
    }
    return;
  }
  if (capability === 'agenthost-legacy-audience-compatible') {
    const program = exec('git', [
      'show', `${sourceSha}:services/agenthost/Agentweaver.AgentHost/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status === 0 && program.stdout.includes('ClientCertificateSha256Pins')) {
      fail(`AgentHost image ${image} (${sourceSha}) requires --agenthost-mtls <file> with ` +
        'environmentCertificateSha256 and orchestratorCertificateSha256.');
    }
    return;
  }
  if (capability === 'orchestrator-runtime-policy-read') {
    const program = exec('git', [
      'show', `${sourceSha}:services/orchestrator/Agentweaver.Orchestrator/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status !== 0 ||
        !program.stdout.includes('RuntimePolicyReadChannelKey') ||
        !program.stdout.includes('AddLoopbackCrl') ||
        !program.stdout.includes('AddHostingUrlFallback')) {
      fail(`Orchestrator image ${image} (${sourceSha}) does not support RuntimePolicyRead with loopback CRL; ` +
        'co-deploy a capable agentweaver.orchestrator image or omit --runtime-policy-read.');
    }
    return;
  }
  if (capability === 'orchestrator-runtime-policy-read-required') {
    const program = exec('git', [
      'show', `${sourceSha}:services/orchestrator/Agentweaver.Orchestrator/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status === 0 && program.stdout.includes('RuntimePolicyReadChannelKey')) {
      fail(`Orchestrator image ${image} (${sourceSha}) requires --runtime-policy-read <file> with ` +
        'projectsCertificateSha256 and orchestratorCertificateSha256.');
    }
    return;
  }
  if (capability === 'projects-config-runtime-policy-read') {
    const hasEndpoints = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/RuntimePolicyReadEndpoints.cs`,
    ], { check: false, cwd: root });
    const program = exec('git', [
      'show', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/Program.cs`,
    ], { check: false, cwd: root });
    if (hasEndpoints.status !== 0 ||
        program.status !== 0 ||
        !program.stdout.includes('AddLoopbackCrl') ||
        !program.stdout.includes('AddHostingUrlFallback')) {
      fail(`Projects & Config image ${image} (${sourceSha}) does not support RuntimePolicyRead with loopback CRL; ` +
        'co-deploy a capable agentweaver.projects.config image.');
    }
    return;
  }
  if (capability === 'environment-agenthost-mtls') {
    const program = exec('git', [
      'show', `${sourceSha}:services/environment/Agentweaver.Environment/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status !== 0 || !program.stdout.includes('AgentHostClientTls')) {
      fail(`Environment image ${image} (${sourceSha}) does not support AgentHost client mTLS; ` +
        'co-deploy a capable agentweaver.environment image.');
    }
    return;
  }
  if (capability === 'orchestrator-agenthost-mtls') {
    const program = exec('git', [
      'show', `${sourceSha}:services/orchestrator/Agentweaver.Orchestrator/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status !== 0 || !program.stdout.includes('AgentHostClientTls')) {
      fail(`Orchestrator image ${image} (${sourceSha}) does not support AgentHost client mTLS; ` +
        'co-deploy a capable agentweaver.orchestrator image.');
    }
    return;
  }
  if (capability === 'gateway-agenthost-mtls') {
    const program = exec('git', [
      'show', `${sourceSha}:services/gateway/Agentweaver.Gateway/Program.cs`,
    ], { check: false, cwd: root });
    if (program.status !== 0 || !program.stdout.includes('AgentHostClientTls')) {
      fail(`Gateway image ${image} (${sourceSha}) does not support AgentHost client mTLS; ` +
        'co-deploy a capable agentweaver.gateway image.');
    }
    return;
  }
  if (capability === 'identity-broker-provider-removal') {
    const hasEndpoint = exec('git', [
      'cat-file', '-e', `${sourceSha}:services/identity/Agentweaver.Identity.Broker/ProviderRemovalLegacyCheckComposition.cs`,
    ], { check: false, cwd: root });
    const program = exec('git', [
      'show', `${sourceSha}:services/identity/Agentweaver.Identity.Broker/Program.cs`,
    ], { check: false, cwd: root });
    if (hasEndpoint.status !== 0 || program.status !== 0 ||
        !program.stdout.includes('AddLoopbackCrl') || !program.stdout.includes('MapLoopbackCrl')) {
      fail(`Identity Broker image ${image} (${sourceSha}) does not support provider removal legacy check and loopback CRL; ` +
        'co-deploy a capable agentweaver.identity.broker image.');
    }
    return;
  }
  fail(`Unknown image capability ${capability}.`);
}

export function readMaintenanceStateData(exec, context, root) {
  const result = kubectl(exec, context, [
    'get', 'configmap', 'p1-db-maintenance-state', '--ignore-not-found=true', '--output=json',
  ], root, 'Could not read p1-db-maintenance-state', {
    ...MAINTENANCE_STATE_READ_OPTIONS,
    allowEmptyJson: true,
  });
  if (!result.stdout.trim()) return undefined;
  try {
    return JSON.parse(result.stdout).data ?? {};
  } catch {
    fail('Kubernetes returned invalid JSON for ConfigMap/p1-db-maintenance-state.');
  }
}

function readFreshQuotaMaintenanceState(exec, context, root) {
  const result = kubectl(exec, context, [
    'get', 'configmap', 'p1-db-maintenance-state', '--ignore-not-found=true', '--output=json',
  ], root, 'Could not read p1-db-maintenance-state', {
    ...FRESH_QUOTA_STATE_READ_OPTIONS,
    allowEmptyJson: true,
  });
  if (!result.stdout.trim()) return { data: undefined, consumeGuardFingerprints: {} };
  let parsed;
  try {
    parsed = JSON.parse(result.stdout);
  } catch {
    fail('Kubernetes returned invalid JSON for ConfigMap/p1-db-maintenance-state.');
  }
  const projected = projectFreshQuotaMaintenanceStateConfigMap(parsed);
  return {
    data: projected.data ?? {},
    consumeGuardFingerprints: projected.consumeGuardFingerprints ?? {},
  };
}

function persistBrokerDisableFenceRequired(exec, context, root) {
  const existing = readMaintenanceStateData(exec, context, root);
  if (existing?.['identityBroker.disableFenceRequired'] === 'true') return;
  if (existing !== undefined) {
    kubectl(exec, context, [
      'patch', 'configmap', 'p1-db-maintenance-state', '--type=merge',
      '-p', JSON.stringify({ data: { 'identityBroker.disableFenceRequired': 'true' } }),
    ], root, 'Could not record identityBroker.disableFenceRequired in p1-db-maintenance-state');
  } else {
    kubectl(exec, context, ['create', '--filename', '-'], root,
      'Could not create ConfigMap/p1-db-maintenance-state for identityBroker.disableFenceRequired', {
        input: JSON.stringify({
          apiVersion: 'v1',
          kind: 'ConfigMap',
          metadata: { name: 'p1-db-maintenance-state', namespace: NAMESPACE },
          data: { 'identityBroker.disableFenceRequired': 'true' },
        }),
      });
  }
}

const MAINTENANCE_LEASE_NAME = 'p1-db-maintenance-lock';
const MAINTENANCE_RUN_LABEL = 'agentweaver.io/db-maintenance-run';

function persistMaintenanceStateEntries(exec, context, root, entries) {
  const existing = readMaintenanceStateData(exec, context, root);
  if (existing !== undefined) {
    kubectl(exec, context, [
      'patch', 'configmap', 'p1-db-maintenance-state', '--type=merge',
      '-p', JSON.stringify({ data: entries }),
    ], root, 'Could not update p1-db-maintenance-state');
  } else {
    const nonNull = Object.fromEntries(Object.entries(entries).filter(([, v]) => v !== null));
    if (Object.keys(nonNull).length === 0) return;
    kubectl(exec, context, ['create', '--filename', '-'], root,
      'Could not create ConfigMap/p1-db-maintenance-state', {
        input: JSON.stringify({
          apiVersion: 'v1',
          kind: 'ConfigMap',
          metadata: { name: 'p1-db-maintenance-state', namespace: NAMESPACE },
          data: nonNull,
        }),
      });
  }
}

function acquireOrVerifyMaintenanceLease(exec, context, root, heldMaintenanceRunId, now) {
  if (typeof heldMaintenanceRunId === 'string' && heldMaintenanceRunId.length > 0) {
    const leaseRead = exec('kubectl', [
      'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
    ], { check: false, cwd: root });
    if (leaseRead.status !== 0) {
      fail(`Expected held database maintenance Lease ${MAINTENANCE_LEASE_NAME} for run ${heldMaintenanceRunId}.`);
    }

    let lease;
    try { lease = JSON.parse(leaseRead.stdout || ''); } catch { fail(`Could not parse ${MAINTENANCE_LEASE_NAME}.`); }
    if (lease?.spec?.holderIdentity !== heldMaintenanceRunId ||
        !lease.metadata?.resourceVersion) {
      fail(`Database maintenance Lease ${MAINTENANCE_LEASE_NAME} is held by ${lease.spec?.holderIdentity ?? 'unknown'}, not ${heldMaintenanceRunId}.`);
    }
    return {
      runId: heldMaintenanceRunId,
      ownsLease: false,
      resourceVersion: lease.metadata.resourceVersion,
    };
  }
  const existing = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { check: false, cwd: root });
  if (existing.status === 0) {
    let lease;
    try { lease = JSON.parse(existing.stdout || ''); } catch { fail(`Could not parse ${MAINTENANCE_LEASE_NAME}.`); }
    fail(`Database maintenance lock is held by ${lease?.spec?.holderIdentity ?? 'an unknown run'}.`);
  }
  if (!/NotFound/i.test(existing.stderr ?? '')) {
    fail(`Could not inspect ${MAINTENANCE_LEASE_NAME}: ${redact(existing.stderr ?? '')}`);
  }
  const runId = randomUUID().replaceAll('-', '').slice(0, 12);
  kubectl(exec, context, ['create', '--filename', '-'], root,
    `Could not acquire ${MAINTENANCE_LEASE_NAME}`, {
      input: JSON.stringify({
        apiVersion: 'coordination.k8s.io/v1',
        kind: 'Lease',
        metadata: {
          name: MAINTENANCE_LEASE_NAME,
          namespace: NAMESPACE,
          labels: { [MAINTENANCE_RUN_LABEL]: runId },
        },
        spec: {
          holderIdentity: runId,
          acquireTime: new Date(now()).toISOString().replace(/\.\d+Z$/, '.000000Z'),
        },
      }),
    });
  return { runId, ownsLease: true, resourceVersion: '1' };
}

const TRANSIENT_LEASE_RENEWAL_PATTERNS = Object.freeze([
  /\bconnection (?:aborted|reset)\b/,
  /\b(?:econnreset|econnrefused|etimedout|esockettimedout|enotfound|eai_again|epipe)\b/,
  /\bwsarecv\b|\bforcibly closed by the remote host\b/,
  /\bcontext deadline exceeded\b/,
  /\btemporary failure in name resolution\b/,
  /\btimed out\b/,
  /\btimeout\b/,
  /\btoo many requests\b/,
  /\bthrottl/,
  /\bservice unavailable\b/,
  /\bbad gateway\b/,
  /\bgateway timeout\b/,
  /\binternal server error\b/,
  /\bserver failed to authenticate\b/,
  /\bunexpected eof\b/,
  /\binternalerror\b|\binternal error\b/,
  /\b(?:http|status(?:\s+code)?|code|error)\D{0,3}\b(?:429|500|502|503|504)\b/,
]);
const LEASE_ACCESS_DENIAL_PATTERN =
  /\b(?:forbidden|unauthorized|access denied|permission denied)\b|\b(?:401|403)\b/;
const LEASE_INVALID_INPUT_PATTERN =
  /\b(?:badrequest|invalid|unprocessable entity)\b|\b(?:400|422)\b/;
const LEASE_CONFLICT_PATTERN = /\bconflict\b|\b(?:test failed|409)\b/;

function leaseRenewalFailureCategory(result) {
  const diagnostic = [
    result?.error?.name,
    result?.error?.code,
    result?.error?.message,
    result?.stderr,
    result?.stdout,
  ].filter(Boolean).join(' ').toLowerCase();
  if (LEASE_ACCESS_DENIAL_PATTERN.test(diagnostic)) return 'ACCESS_DENIED';
  if (LEASE_INVALID_INPUT_PATTERN.test(diagnostic)) return 'INVALID_INPUT';
  if (LEASE_CONFLICT_PATTERN.test(diagnostic)) return 'CONFLICT';
  if (result?.error?.code === 'ETIMEDOUT' ||
      TRANSIENT_LEASE_RENEWAL_PATTERNS.some(pattern => pattern.test(diagnostic)))
    return 'TEMPORARY_FAILURE';
  return 'COMMAND_FAILED';
}

function readHeldMaintenanceLease(exec, context, root, runId, expectedUid, now) {
  let result;
  try {
    result = exec('kubectl', [
      'get', 'lease', MAINTENANCE_LEASE_NAME,
      '--namespace', NAMESPACE, '--context', context, '--output=json', '--request-timeout=15s',
    ], { check: false, cwd: root, timeout: 20_000 });
  } catch (error) {
    return { failure: leaseRenewalFailureCategory({ error }) };
  }
  if (result.status !== 0) return { failure: leaseRenewalFailureCategory(result) };

  let lease;
  try { lease = JSON.parse(result.stdout || ''); } catch { return { failure: 'INVALID_LEASE' }; }
  const nowMs = Number(now());
  if (!Number.isFinite(nowMs)) return { failure: 'INVALID_CLOCK' };
  const uid = lease?.metadata?.uid;
  const resourceVersion = lease?.metadata?.resourceVersion;
  const duration = Number(lease?.spec?.leaseDurationSeconds);
  const observedTime = Date.parse(lease?.spec?.renewTime ?? lease?.spec?.acquireTime ?? '');
  if (typeof uid !== 'string' || uid.length === 0 ||
      typeof resourceVersion !== 'string' || resourceVersion.length === 0 ||
      !Number.isFinite(duration) || duration <= 0 || !Number.isInteger(duration) ||
      !Number.isFinite(observedTime))
    return { failure: 'INVALID_LEASE' };
  if (lease.spec?.holderIdentity !== runId) return { failure: 'LEASE_HOLDER_CHANGED' };
  if (expectedUid !== undefined && uid !== expectedUid) return { failure: 'LEASE_REPLACED' };
  if (observedTime + duration * 1000 <= nowMs) return { failure: 'LEASE_EXPIRED' };
  return { lease, observedTime, nowMs };
}

function freshLeaseRenewTime(nowMs, observedTime) {
  return new Date(Math.max(nowMs, observedTime + 1))
    .toISOString()
    .replace(/\.(\d{3})Z$/, '.$1000Z');
}

export function renewHeldMaintenanceLease(exec, context, root, runId, now = () => Date.now()) {
  let expectedUid;
  for (let attempt = 1; attempt <= 2; attempt++) {
    const observed = readHeldMaintenanceLease(exec, context, root, runId, expectedUid, now);
    if (observed.failure) {
      if (attempt === 1 &&
          ['CONFLICT', 'TEMPORARY_FAILURE'].includes(observed.failure)) continue;
      fail(`Could not renew ${MAINTENANCE_LEASE_NAME}: stage=read category=${observed.failure} attempt=${attempt}.`);
    }
    const { lease, observedTime, nowMs } = observed;
    expectedUid ??= lease.metadata.uid;
    const patch = [
      { op: 'test', path: '/metadata/uid', value: lease.metadata.uid },
      { op: 'test', path: '/metadata/resourceVersion', value: lease.metadata.resourceVersion },
      { op: 'test', path: '/spec/holderIdentity', value: runId },
      { op: 'replace', path: '/spec/leaseDurationSeconds', value: 3600 },
      {
        op: Object.hasOwn(lease.spec, 'renewTime') ? 'replace' : 'add',
        path: '/spec/renewTime',
        value: freshLeaseRenewTime(nowMs, observedTime),
      },
    ];

    let renewed;
    try {
      renewed = exec('kubectl', [
        'patch', 'lease', MAINTENANCE_LEASE_NAME, '--type=json', '--patch', JSON.stringify(patch),
        '--namespace', NAMESPACE, '--context', context, '--output=json', '--request-timeout=15s',
      ], { check: false, cwd: root, timeout: 20_000 });
    } catch (error) {
      renewed = { error };
    }
    let result;
    try { result = renewed.status === 0 ? JSON.parse(renewed.stdout || '') : undefined; } catch {
      result = undefined;
    }
    const responseResourceVersion = result?.metadata?.resourceVersion;
    if (renewed.status === 0 &&
        result?.metadata?.uid === lease.metadata.uid &&
        result.spec?.holderIdentity === runId &&
        typeof responseResourceVersion === 'string' &&
        responseResourceVersion.length > 0 &&
        responseResourceVersion === responseResourceVersion.trim() &&
        responseResourceVersion !== lease.metadata.resourceVersion &&
        result.spec?.renewTime === patch.at(-1).value) {
      return responseResourceVersion;
    }

    const category = renewed.status === 0
      ? 'CONFIRMATION_MISSING'
      : leaseRenewalFailureCategory(renewed);
    if (attempt === 1 && ['CONFLICT', 'TEMPORARY_FAILURE', 'CONFIRMATION_MISSING'].includes(category))
      continue;
    fail(`Could not fence the final handoff with ${MAINTENANCE_LEASE_NAME}: stage=write ` +
      `category=${category} attempt=${attempt}.`);
  }
  throw new Error('unreachable');
}

const HISTORICAL_MIGRATION_JOB_NAME =
  /^(?:identity-broker-migration|environment-migration|orchestrator-migration|events-and-sessions-migration|projects-config-migration|projects-config-credential-settlement)-/;

export function isMaintenanceRunSettled(
  exec,
  { context, baseArgs = [], root, runId, runIds, checkUnlabeledMigrationJobs = false },
) {
  const contextArgs = context ? ['--context', context] : [];
  const readItems = args => {
    const result = exec('kubectl', args, { check: false, cwd: root });
    if (result.status !== 0) return undefined;
    try {
      const inventory = JSON.parse(result.stdout || '');
      return inventory && Array.isArray(inventory.items) ? inventory.items : undefined;
    } catch {
      return undefined;
    }
  };
  for (const scope of new Set(runIds ?? [runId].filter(Boolean))) {
    const jobs = readItems([
      ...baseArgs, 'get', 'jobs', ...contextArgs, '--namespace', NAMESPACE,
      '--selector', `${MAINTENANCE_RUN_LABEL}=${scope}`, '--output=json',
    ]);
    if (!jobs || jobs.some(j => !(Array.isArray(j.status?.conditions) &&
      j.status.conditions.some(c => (c.type === 'Complete' || c.type === 'Failed') && c.status === 'True')))) {
      return false;
    }
    const pods = readItems([
      ...baseArgs, 'get', 'pods', ...contextArgs, '--namespace', NAMESPACE,
      '--selector', `${MAINTENANCE_RUN_LABEL}=${scope}`, '--output=json',
    ]);
    if (!pods || pods.some(p => !['Succeeded', 'Failed'].includes(p.status?.phase))) {
      return false;
    }
  }
  if (!checkUnlabeledMigrationJobs) return true;
  const allJobsRes = exec('kubectl', [
    ...baseArgs, 'get', 'jobs', ...contextArgs, '--namespace', NAMESPACE, '--output=json',
  ], { check: false, cwd: root });
  if (allJobsRes.status !== 0) return false;
  let allJobs;
  try {
    const inventory = JSON.parse(allJobsRes.stdout || '');
    if (!Array.isArray(inventory?.items)) return false;
    allJobs = inventory.items;
  } catch { return false; }
  allJobs = allJobs.filter(j =>
    HISTORICAL_MIGRATION_JOB_NAME.test(j.metadata?.name ?? '') ||
    Boolean(j.metadata?.labels?.['agentweaver.io/migration']));
  if (allJobs.some(j => !(Array.isArray(j.status?.conditions) && j.status.conditions.some(c =>
    (c.type === 'Complete' || c.type === 'Failed') && c.status === 'True')))) {
    return false;
  }
  const allPodsRes = exec('kubectl', [
    ...baseArgs, 'get', 'pods', ...contextArgs, '--namespace', NAMESPACE, '--output=json',
  ], { check: false, cwd: root });
  if (allPodsRes.status !== 0) return false;
  let allPods;
  try {
    const inventory = JSON.parse(allPodsRes.stdout || '');
    if (!Array.isArray(inventory?.items)) return false;
    allPods = inventory.items;
  } catch { return false; }
  allPods = allPods.filter(p =>
    HISTORICAL_MIGRATION_JOB_NAME.test(p.metadata?.labels?.['job-name'] ?? '') ||
    Boolean(p.metadata?.labels?.['agentweaver.io/migration']));
  return !allPods.some(p => !['Succeeded', 'Failed'].includes(p.status?.phase));
}

function isProjectsConfigMaintenanceSettled(exec, context, root, runId) {
  return isMaintenanceRunSettled(exec, { context, root, runId });
}

export function yieldSettledOwnerLease(exec, context, root, leaseState, ownerUpgradeReceipt, now) {
  const stateRes = exec('kubectl', [
    'get', 'configmap', 'p1-db-maintenance-state', '--namespace', NAMESPACE,
    '--context', context, '--output=json',
  ], { check: false, cwd: root });
  const leaseRes = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE,
    '--context', context, '--output=json',
  ], { check: false, cwd: root });
  if (stateRes.status !== 0 || leaseRes.status !== 0) return false;

  let state;
  let lease;
  try {
    state = JSON.parse(stateRes.stdout || '');
    lease = JSON.parse(leaseRes.stdout || '');
  } catch {
    return false;
  }
  const data = state?.data;
  const owner = ownerUpgradeReceipt?.ownerUpgrade;
  if (!data || typeof data !== 'object' || Array.isArray(data) ||
      !lease || typeof lease !== 'object' || Array.isArray(lease) ||
      !lease.metadata?.resourceVersion || lease.metadata.resourceVersion !== leaseState.resourceVersion ||
      lease.spec?.holderIdentity !== leaseState.runId || Number(lease.spec?.leaseDurationSeconds) !== 3600 ||
      data['ownerUpgrade.phase'] !== 'owners-ready' ||
      data['ownerUpgrade.operationId'] !== owner?.operationId ||
      data['ownerUpgrade.holder'] !== leaseState.runId) {
    return false;
  }

  const rawRunId = leaseState.runId.startsWith(`${owner.operationId}-`)
    ? leaseState.runId.slice(owner.operationId.length + 1) : undefined;
  if (!isMaintenanceRunSettled(exec, {
    context,
    root,
    runIds: [owner.operationId, leaseState.runId, rawRunId, owner.previousLeaseHolder],
  })) return false;
  for (const key of ['environment', 'orchestrator', 'events-and-sessions']) {
    const name = data[`ownerUpgrade.job.${key}`];
    if (data[`ownerUpgrade.completed.${key}`] !== 'true' || typeof name !== 'string' || !name) return false;
    const jobRes = exec('kubectl', [
      'get', 'job', name, '--namespace', NAMESPACE, '--context', context, '--output=json',
    ], { check: false, cwd: root });
    if (jobRes.status !== 0) return false;
    try {
      const job = JSON.parse(jobRes.stdout || '');
      if (!job || !Array.isArray(job.status?.conditions) ||
          !job.status.conditions.some(condition =>
            condition.type === 'Complete' && condition.status === 'True')) return false;
    } catch {
      return false;
    }
  }

  const expired = new Date(new Date(now()).getTime() - 3_601_000)
    .toISOString().replace(/\.\d+Z$/, '.000000Z');
  const patched = exec('kubectl', [
    'patch', 'lease', MAINTENANCE_LEASE_NAME, '--type=json', '--patch', JSON.stringify([
      { op: 'test', path: '/metadata/resourceVersion', value: lease.metadata.resourceVersion },
      { op: 'test', path: '/spec/holderIdentity', value: leaseState.runId },
      { op: 'replace', path: '/spec/renewTime', value: expired },
    ]),
    '--namespace', NAMESPACE, '--context', context,
  ], { check: false, cwd: root });
  return patched.status === 0;
}

async function releaseMaintenanceLease(exec, context, root, runId, deleteLease = deleteKubernetesResourceWithPreconditions) {
  if (!isProjectsConfigMaintenanceSettled(exec, context, root, runId)) {
    fail(`Cannot release ${MAINTENANCE_LEASE_NAME} for ${runId} while its Job or Pods remain active or unknown; ` +
      `settle them and run npm run db:maintenance:projects-config -- --release-lock ${runId}.`);
  }
  const leaseRes = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { check: false, cwd: root });
  if (leaseRes.status !== 0) {
    fail(`Could not inspect ${MAINTENANCE_LEASE_NAME} before release.`);
  }
  const lease = JSON.parse(leaseRes.stdout || '{}');
  const uid = lease.metadata?.uid;
  const resourceVersion = lease.metadata?.resourceVersion;
  if (lease.spec?.holderIdentity !== runId || !uid || !resourceVersion) {
    fail(`${MAINTENANCE_LEASE_NAME} changed holder or metadata before release (${lease.spec?.holderIdentity ?? 'unknown'}).`);
  }
  const apiPath = `/apis/coordination.k8s.io/v1/namespaces/${encodeURIComponent(NAMESPACE)}/leases/${encodeURIComponent(MAINTENANCE_LEASE_NAME)}`;
  try {
    await deleteLease({
      context,
      root,
      apiPath,
      uid,
      resourceVersion,
      resourceLabel: MAINTENANCE_LEASE_NAME,
    });
  } catch (error) {
    fail(`Could not release ${MAINTENANCE_LEASE_NAME}: ${redact(error.message)}`);
  }
}

async function runProjectsConfigPairAVerifierJob(
  exec, context, root, digests, registries, resourceGroup, pairs, runId,
  verifyCapability, verifierImage, onRetainLease = () => {},
) {
  let candidateImage = verifierImage;
  if (!candidateImage) {
    const existing = readExistingDeployment(exec, context, root, 'projects-config');
    const liveImage = existing?.spec?.template?.spec?.containers?.[0]?.image;
    if (typeof liveImage === 'string' && liveImage.length > 0) {
      try {
        await verifyCapability({ image: liveImage, capability: 'projects-config-pair-a-verifier', root, exec });
        candidateImage = liveImage;
      } catch {
        candidateImage = undefined;
      }
    }
  }
  if (!candidateImage) {
    const projectsImage = imageName(registries.get('agentweaver.projects.config'), 'agentweaver.projects.config') +
      `@${digests.get('agentweaver.projects.config')}`;
    try {
      await verifyCapability({ image: projectsImage, capability: 'projects-config-pair-a-verifier', root, exec });
      candidateImage = projectsImage;
    } catch {
      candidateImage = undefined;
    }
  }
  if (!candidateImage) return false;
  const jobName = `projects-config-paira-${runId}`;
  const job = buildProjectsConfigMigrationJob(
    root, exec, context, digests, registries, resourceGroup, pairs,
    jobName,
    ['dotnet', 'Agentweaver.Projects.Config.dll', '--verify-projects-config-pair-a'],
    runId,
    candidateImage,
  );
  delete job.spec.template.spec.containers[0].args;
  let passed = false;
  let verifierError;
  try {
    kubectl(exec, context, ['create', '--filename', '-'], root,
      'Could not create Pair A verification Job', { input: stringify(job) });
    const waitRes = exec('kubectl', [
      'wait', '--for=condition=complete', `job/${jobName}`,
      '--namespace', NAMESPACE, '--context', context, '--timeout=120s',
    ], { check: false, cwd: root });
    if (waitRes.status === 0) {
      const logsRes = exec('kubectl', [
        'logs', `job/${jobName}`, '--namespace', NAMESPACE, '--context', context, '--tail=10',
      ], { check: false, cwd: root });
      passed = logsRes.status === 0 && logsRes.stdout.includes('PROJECTS_CONFIG_EXACT_PAIR_A');
    }
  } catch (error) {
    verifierError = error;
  } finally {
    const deleted = exec('kubectl', [
      'delete', 'job', jobName, '--namespace', NAMESPACE, '--context', context,
      '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
    ], { check: false, cwd: root });
    if (deleted.status !== 0 || !isProjectsConfigMaintenanceSettled(exec, context, root, runId)) {
      onRetainLease();
      const cleanupError = new Error(
        `Kustomize deployment: Could not clean up Pair A verification Job ${jobName}; ` +
        `retain ${MAINTENANCE_LEASE_NAME} and run npm run db:maintenance:projects-config -- --release-lock ${runId}.`,
      );
      cleanupError.retainMaintenanceLease = true;
      throw verifierError
        ? new AggregateError([verifierError, cleanupError], `${verifierError.message}; ${cleanupError.message}`)
        : cleanupError;
    }
  }
  if (verifierError) throw verifierError;
  return passed;
}

async function assertProjectsConfigConsumeGuard(
  exec, context, root, digests, registries, resourceGroup, pairs, runId,
  verifyCapability, verifyExactPairA, verifierImage, onRetainLease,
) {
  const data = readMaintenanceStateData(exec, context, root);
  const projectsImage = imageName(registries.get('agentweaver.projects.config'), 'agentweaver.projects.config') +
    `@${digests.get('agentweaver.projects.config')}`;
  const pending = data?.['projectsConfig.consumeGuardPending'] === 'true';
  const required = data?.['projectsConfig.consumeGuardRequired'] === 'true';
  if (pending || required) {
    await verifyCapability({ image: projectsImage, capability: 'projects-config-consume-guard', root, exec });
    return true;
  }
  try {
    await verifyCapability({ image: projectsImage, capability: 'projects-config-consume-guard', root, exec });
    return true;
  } catch (error) {
    const exactPairA = typeof verifyExactPairA === 'function'
      ? Boolean(await verifyExactPairA({ exec, context, root, projectsImage }))
      : await runProjectsConfigPairAVerifierJob(
        exec, context, root, digests, registries, resourceGroup, pairs, runId,
        verifyCapability, verifierImage, onRetainLease,
      );
    if (exactPairA) return false;
    fail(`Projects & Config consume-guard rollback check blocked ${projectsImage}: ` +
      `p1-db-maintenance-state lacks consumeGuard markers and exact Pair A could not be verified (${redact(error.message)}).`);
  }
}

async function quiesceProjectsConfigConsumeCutover(
  exec, context, root, sleep, log, verifyCapability, onScaledDown = () => {},
) {
  const existing = readExistingDeployment(exec, context, root, 'projects-config');
  if (!existing) return undefined;
  const liveImage = existing.spec?.template?.spec?.containers?.[0]?.image;
  if (typeof liveImage === 'string' && liveImage.length > 0) {
    try {
      await verifyCapability({ image: liveImage, capability: 'projects-config-consume-guard', root, exec });
      return undefined;
    } catch {
      // Fall through to scale down incompatible deployment/projects-config before migration.
    }
  }
  const pods = JSON.parse(kubectl(exec, context, [
    'get', 'pods', '-l', 'app.kubernetes.io/name=projects-config', '-o', 'json',
  ], root, 'Could not inspect Projects & Config pods before consume-guard cutover').stdout || '{}');
  const activePods = (pods.items ?? []).filter(pod => !isRetainedProjectsConfigMigrationPod(pod));
  const marker = existing.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
  const savedReplicas = typeof marker === 'string' && /^(0|[1-9]\d*)$/.test(marker)
    ? Number(marker)
    : undefined;
  const replicas = Number.isInteger(existing.spec?.replicas) ? existing.spec.replicas : 1;
  if (replicas <= 0 && activePods.length === 0) {
    return savedReplicas;
  }
  const priorReplicas = savedReplicas ?? replicas;
  if (savedReplicas === undefined) {
    kubectl(exec, context, [
      'annotate', 'deployment/projects-config',
      `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}=${priorReplicas}`, '--overwrite',
    ], root, 'Could not save deployment/projects-config replicas before consume-guard migration');
  }
  kubectl(exec, context, ['scale', 'deployment/projects-config', '--replicas=0'], root,
    'Could not scale down deployment/projects-config before consume-guard migration');
  onScaledDown(priorReplicas);
  for (let attempt = 0; attempt < 24; attempt += 1) {
    const remaining = JSON.parse(kubectl(exec, context, [
      'get', 'pods', '-l', 'app.kubernetes.io/name=projects-config', '-o', 'json',
    ], root, 'Could not check Projects & Config pod shutdown').stdout || '{}');
    if (!(remaining.items ?? []).some(pod => !isRetainedProjectsConfigMigrationPod(pod))) {
      log(`Scaled deployment/projects-config from ${priorReplicas} to 0 before consume-guard migration.`);
      return priorReplicas;
    }
    await sleep(5_000);
  }
  fail('Timed out waiting for deployment/projects-config pods to stop before consume-guard migration.');
}

async function assertBrokerRollbackGuard(exec, context, root, digests, registries, verifyCapability) {
  const data = readMaintenanceStateData(exec, context, root);
  if (data?.['identityBroker.disableFenceRequired'] !== 'true') return;
  const target = imageName(registries.get('agentweaver.identity.broker'), 'agentweaver.identity.broker') +
    `@${digests.get('agentweaver.identity.broker')}`;
  await verifyCapability({ image: target, capability: 'identity-broker-disable-fence', root, exec });
}

async function quiesceCredentialCutover(exec, context, root, sleep, log, now, options = {}) {
  const {
    deployments = ['identity-broker', 'projects-config'],
    projectedBrokerGuard = undefined,
    projectedProjectsConfigGuard = undefined,
  } = options;
  const priorReplicas = {};
  const annotated = [];
  for (const [name, ignorePod] of [
    ['identity-broker', () => false],
    ['projects-config', isRetainedProjectsConfigMigrationPod],
  ]) {
    if (!deployments.includes(name)) continue;
    const existing = readExistingDeployment(exec, context, root, name);
    const guard = name === 'identity-broker'
      ? projectedBrokerGuard
      : name === 'projects-config'
        ? projectedProjectsConfigGuard
        : undefined;
    if (guard) {
      if (!existing ||
          existing.metadata?.uid !== guard.uid ||
          existing.metadata?.resourceVersion !== guard.resourceVersion ||
          existing.spec?.replicas !== 0 ||
          existing.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !==
            guard.restoreReplicas) {
        fail(`deployment/${name} changed after preflight during ${name === 'identity-broker' ? 'stopped-Broker' : 'stopped-workload'} recovery; refusing credential cutover.`);
      }
      priorReplicas[name] = Number(guard.restoreReplicas);
      annotated.push(name);
      const selector = deploymentSelector(existing, name);
      await waitForDeploymentPodsToStop(exec, context, root, selector, sleep, name, ignorePod, now);
      log(`Stopped deployment/${name} (prior replicas=${priorReplicas[name]}) for credential cutover quiescence.`);
      continue;
    }
    if (!existing) continue;
    const marker = existing.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
    if (typeof marker === 'string' && /^\d+$/.test(marker)) {
      priorReplicas[name] = Number(marker);
    } else {
      priorReplicas[name] = Number.isInteger(existing.spec?.replicas) ? existing.spec.replicas : 1;
      kubectl(exec, context, [
        'annotate', `deployment/${name}`,
        `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}=${priorReplicas[name]}`, '--overwrite',
      ], root, `Could not save deployment/${name} replicas before credential migration`);
    }
    annotated.push(name);
    const selector = deploymentSelector(existing, name);
    if (existing.spec?.replicas !== 0) {
      kubectl(exec, context, ['scale', `deployment/${name}`, '--replicas=0'], root,
        `Could not stop deployment/${name} before credential migration`);
    }
    await waitForDeploymentPodsToStop(exec, context, root, selector, sleep, name, ignorePod, now);
    log(`Stopped deployment/${name} (prior replicas=${priorReplicas[name]}) for credential cutover quiescence.`);
  }
  return { priorReplicas, annotated };
}

function applyImageDigests(kustomization, digests, registries) {
  if (!Array.isArray(kustomization?.images) || kustomization.images.length !== IMAGE_REPOSITORIES.length) {
    fail('deploy/k8s must pin exactly the ten published image repositories.');
  }
  const seen = new Set();
  for (const image of kustomization.images) {
    if (!image || typeof image.name !== 'string' || seen.has(image.name)) {
      fail('deploy/k8s contains an invalid or duplicate image pin.');
    }
    seen.add(image.name);
    const repository = image.name.slice(`${DEFAULT_REGISTRY}/`.length);
    if (!IMAGE_REPOSITORIES.includes(repository) || image.name !== `${DEFAULT_REGISTRY}/${repository}`) {
      fail(`Unexpected Kustomize image repository ${image.name}.`);
    }
    image.newName = imageName(registries.get(repository), repository);
    image.digest = digests.get(repository);
    delete image.newTag;
  }
  if (IMAGE_REPOSITORIES.some(repository => !seen.has(`${DEFAULT_REGISTRY}/${repository}`))) {
    fail('deploy/k8s is missing a published image repository.');
  }
}

const PRE_LEDGER_SETTLEMENT_ERROR =
  'Npgsql.PostgresException (0x80004005): 42P01: relation "projects_config.model_provider_credential_operations" does not exist';
const JOB_TIMEOUT_MS = 15 * 60_000;
const JOB_POLL_INTERVAL_MS = 5_000;
const preLedgerSettlementErrors = new WeakSet();

function isTerminalFailedSettlementJob(job, jobError) {
  return (job.spec?.template?.spec?.containers?.length ?? 0) === 1 &&
    preLedgerSettlementErrors.has(jobError);
}

async function runSettlementMigrationJob(job, exec, context, root, log, sleep, now) {
  const name = job.metadata.name;
  const expectedContainerName = job.spec?.template?.spec?.containers?.length === 1
    ? job.spec.template.spec.containers[0].name
    : undefined;
  kubectl(exec, context, ['create', '--filename', '-'], root, `Could not create migration Job ${name}`,
    { input: stringify(job) });
  const deadline = now() + JOB_TIMEOUT_MS;
  while (true) {
    const jobRes = exec('kubectl', [
      'get', 'job', name, '--namespace', NAMESPACE, '--context', context, '--output=json',
    ], { check: false, cwd: root });
    if (jobRes.status === 0 && jobRes.stdout) {
      let liveJob;
      try {
        liveJob = JSON.parse(jobRes.stdout);
      } catch {
        liveJob = undefined;
      }
      const liveJobUid = liveJob?.metadata?.name === name ? liveJob.metadata.uid : undefined;
      const conditions = liveJobUid ? liveJob.status?.conditions ?? [] : [];
      if (conditions.some(c => c?.type === 'Complete' && c?.status === 'True')) {
        log(`Migration Job ${name} completed.`);
        return;
      }
      const failedCond = conditions.find(c => c?.type === 'Failed' && c?.status === 'True');
      if (failedCond) {
        let matchedPreLedgerError = false;
        let fallbackLogText = '';
        if (expectedContainerName) {
          const podsRes = exec('kubectl', [
            'get', 'pods', '--selector', `job-name=${name}`, '--namespace', NAMESPACE,
            '--context', context, '--output=json',
          ], { check: false, cwd: root });
          if (podsRes.status === 0 && podsRes.stdout) {
            try {
              const pods = JSON.parse(podsRes.stdout).items ?? [];
              const ownedPods = pods.filter(pod =>
                (pod.metadata?.ownerReferences ?? []).some(ref =>
                  ref?.kind === 'Job' && ref?.name === name && ref?.uid === liveJobUid));
              if (ownedPods.length === 1) {
                const pod = ownedPods[0];
                const containers = pod.spec?.containers ?? [];
                if (containers.length === 1 && containers[0]?.name === expectedContainerName) {
                  const logs = exec('kubectl', [
                    'logs', `pod/${pod.metadata.name}`, '--container', expectedContainerName,
                    '--namespace', NAMESPACE, '--context', context,
                  ], { check: false, cwd: root });
                  if (logs.status === 0 &&
                      typeof logs.stdout === 'string' &&
                      logs.stdout.includes(PRE_LEDGER_SETTLEMENT_ERROR) &&
                      failedCond.reason !== 'DeadlineExceeded' &&
                      !conditions.some(c => c?.type === 'Complete' && c?.status === 'True')) {
                    matchedPreLedgerError = true;
                  }
                  fallbackLogText = redact((logs.stdout || logs.stderr || '').trim());
                }
              }
            } catch {
              // Ignore malformed pod list JSON; matchedPreLedgerError remains false.
            }
          }
        }
        if (!fallbackLogText) {
          const logs = exec('kubectl', [
            'logs', `job/${name}`, '--all-containers=true', '--context', context, '--namespace', NAMESPACE,
          ], { check: false, cwd: root });
          fallbackLogText = redact((logs.stdout || logs.stderr || '').trim());
        }
        const reason = failedCond.reason ? ` (${failedCond.reason})` : '';
        const error = new Error(
          `Kustomize deployment: Migration Job ${name} failed${reason}${fallbackLogText ? `\n${fallbackLogText}` : ''}`,
        );
        if (matchedPreLedgerError) preLedgerSettlementErrors.add(error);
        throw error;
      }
    }
    if (now() >= deadline) {
      const logs = exec('kubectl', [
        'logs', `job/${name}`, '--all-containers=true', '--context', context, '--namespace', NAMESPACE,
      ], { check: false, cwd: root });
      const output = redact((logs.stdout || logs.stderr || '').trim());
      fail(`Migration Job ${name} timed out waiting for completion${output ? `\n${output}` : ''}`);
    }
    await sleep(JOB_POLL_INTERVAL_MS);
  }
}

function runMigrationJob(job, exec, context, root, log) {
  const name = job.metadata.name;
  kubectl(exec, context, ['create', '--filename', '-'], root, `Could not create migration Job ${name}`,
    { input: stringify(job) });
  const wait = exec('kubectl', [
    'wait', '--for=condition=complete', `job/${name}`, `--timeout=${JOB_TIMEOUT}`,
    '--context', context, '--namespace', NAMESPACE,
  ], { check: false, cwd: root });
  if (wait.status !== 0) {
    const logs = exec('kubectl', [
      'logs', `job/${name}`, '--all-containers=true', '--context', context, '--namespace', NAMESPACE,
    ], { check: false, cwd: root });
    const output = redact((logs.stdout || logs.stderr || '').trim());
    fail(`Migration Job ${name} failed: ${(wait.stderr || wait.stdout || '').trim()}${output ? `\n${output}` : ''}`);
  }

  log(`Migration Job ${name} completed.`);
}

export function renderKustomizeSnapshot(
  exec, root, kustomizationPath, original, kustomization, digests, registries, pairs,
) {
  applyImageDigests(kustomization, digests, registries);
  writeFileSync(kustomizationPath, stringify(kustomization));
  try {
    return applyTargetValues(must(exec, 'kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')],
      { cwd: root }, 'Kustomize rendering failed').stdout, pairs);
  } finally {
    writeFileSync(kustomizationPath, original);
  }
}

export async function deployKustomize(options, overrides = {}) {
  const root = overrides.root ?? process.cwd();
  const exec = overrides.exec ?? run;
  const fetchImpl = overrides.fetchImpl ?? exec.fetchImpl ?? globalThis.fetch;
  const log = overrides.log ?? (message => console.log(message));
  const now = overrides.now ?? Date.now;
  const auditMode = options.agentHostEgressAudit ?? 'allowed';
  if (!['off', 'allowed', 'denied'].includes(auditMode)) {
    fail('AgentHost egress audit must be off, allowed, or denied.');
  }
  const egressMode = options.egressMode ?? 'legacy';
  if (options.coreOwnerUpgrade) {
    if (!/^[0-9a-f]{40}$/.test(options.candidateSha ?? '') ||
        !/^[0-9a-f]{40}$/.test(options.candidateTree ?? '')) {
      fail('Core owner upgrade requires an exact candidate commit and tree.');
    }
    if (options.resumeCoreOwnerUpgradeFrom !== undefined) {
      if (options.resumeCoreOwnerUpgrade) {
        fail('--resume-core-owner-upgrade-from cannot be used with --resume-core-owner-upgrade.');
      }
      if (!/^[0-9a-f]{40}$/.test(options.resumeCoreOwnerUpgradeFrom) ||
          options.originalSha !== options.resumeCoreOwnerUpgradeFrom ||
          !/^[0-9a-f]{40}$/.test(options.originalTree ?? '') ||
          !options.originalRoot || !options.originalImageManifest) {
        fail('Successor core owner upgrade requires exact original commit, tree, worktree, and image manifest.');
      }
    } else if (options.replaceFailedSuccessor !== undefined) {
      fail('--replace-failed-successor requires --resume-core-owner-upgrade-from.');
    }
    if (egressMode !== 'legacy') {
      fail('Core owner upgrade currently supports the legacy handoff only.');
    }
  } else if (options.replaceFailedSuccessor !== undefined) {
    fail('--replace-failed-successor requires --core-owner-upgrade and --resume-core-owner-upgrade-from.');
  }
  if (!['legacy', 'canonical'].includes(egressMode)) {
    fail('--egress-mode must be legacy or canonical.');
  }
  if (egressMode === 'canonical' && options.execute !== false && options.canonicalPreflight === undefined) {
    fail('--canonical-preflight is required when --egress-mode canonical is used with --execute.');
  }
  const selectedRegistry = options.registry ?? DEFAULT_REGISTRY;
  try {
    parseRegistryTarget(selectedRegistry);
  } catch {
    fail('registry must be ghcr.io/sabbour or an Azure Container Registry login server.');
  }
  const removals = options.removeModelBindings ?? [];
  if (egressMode === 'canonical' && removals.length) {
    fail('--remove-model-binding cannot be used with --egress-mode canonical.');
  }
  if (options.canonicalPreflight !== undefined && egressMode !== 'canonical') {
    fail('--canonical-preflight requires --egress-mode canonical.');
  }
  const resourceGroup = options.resourceGroup ?? 'agentweaver';
  const failedSuccessorReceipt = options.replaceFailedSuccessor === undefined
    ? undefined
    : (() => {
      const parsed = typeof options.replaceFailedSuccessor === 'string'
        ? parseFailedSuccessorReceipt(
            readFileSync(path.resolve(root, options.replaceFailedSuccessor), 'utf8'),
          )
        : validateFailedSuccessorReceipt(options.replaceFailedSuccessor);
      const expectedTarget = dbMaintenanceTarget(resourceGroup);
      const expectedTargetString =
        `${expectedTarget.subscriptionId}/${expectedTarget.resourceGroup}/` +
        `${expectedTarget.clusterName}/${expectedTarget.namespace}`;
      if (parsed.ownerUpgrade.target !== expectedTargetString) {
        fail('Failed successor maintenance receipt target does not match the selected target.');
      }
      if (parsed.ownerUpgrade.candidateSha === options.candidateSha) {
        fail('--replace-failed-successor requires a new candidate commit different from the failed successor.');
      }
      if (parsed.ownerUpgrade.candidateSha === options.originalSha) {
        fail('Failed successor maintenance receipt candidateSha cannot equal the original commit.');
      }
      if (parsed.ownerUpgrade.originalSha !== undefined &&
          parsed.ownerUpgrade.originalSha !== options.originalSha) {
        fail('Failed successor maintenance receipt originalSha does not match --resume-core-owner-upgrade-from.');
      }
      return parsed;
    })();
  const approvedPreflight = options.canonicalPreflight === undefined ? undefined
    : parseApprovedCanonicalPreflightInput(
      readFileSync(path.resolve(root, options.canonicalPreflight), 'utf8'),
      resourceGroup,
      { requireSourceEpoch: options.execute === false },
    );
  if (egressMode === 'canonical' && options.execute !== false) {
    if (!approvedPreflight?.policySource) {
      fail('approved canonical preflight input must include policySource when --execute is used.');
    }
    if (approvedPreflight.policyPin.policyId !== 'canonical' || approvedPreflight.policyPin.revision !== 1) {
      fail('Canonical fresh install requires policyPin.policyId="canonical" and policyPin.revision=1.');
    }
  }
  const modelBindings = options.modelBindings === undefined ? undefined
    : parseModelBindingsOverlay(readFileSync(path.resolve(root, options.modelBindings), 'utf8'));
  const providerHostRequest = options.providerHostRequest === undefined ? undefined
    : parseProviderHostRequestOverlay(readFileSync(path.resolve(root, options.providerHostRequest), 'utf8'));
  const providerRateCard = options.providerRateCard === undefined ? undefined
    : parseProviderRateCardOverlay(readFileSync(path.resolve(root, options.providerRateCard), 'utf8'));
  const providerRemoval = options.providerRemoval === undefined ? undefined
    : parseProviderRemovalOverlay(readFileSync(path.resolve(root, options.providerRemoval), 'utf8'));
  const agentHostMtls = options.agentHostMtls === undefined ? undefined
    : parseAgentHostMtlsOverlay(readFileSync(path.resolve(root, options.agentHostMtls), 'utf8'));
  const runtimePolicyRead = options.runtimePolicyRead === undefined ? undefined
    : parseRuntimePolicyReadOverlay(readFileSync(path.resolve(root, options.runtimePolicyRead), 'utf8'));
  const requestedImages = options.imageManifest === undefined
    ? new Map(IMAGE_REPOSITORIES.map(repository => [repository, options.imageTag]))
    : parseImageManifest(readFileSync(path.resolve(root, options.imageManifest), 'utf8'));

  if (egressMode === 'canonical' && options.execute === false) {
    const pairs = targetValuePairs(root, resourceGroup);
    const rendered = applyTargetValues(must(exec, 'kubectl', ['kustomize', path.join(root, 'deploy', 'k8s')],
      { cwd: root }, 'Kustomize rendering failed').stdout, pairs);
    const resources = parseKustomizeResources(rendered).items;
    if (modelBindings) {
      const merged = applyModelBindingsOverlay(resources, modelBindings);
      log(`Added environment model binding(s) ${merged.references.join(', ')} at revision ${merged.revision}.`);
    }
    if (providerHostRequest) {
      applyProviderHostRequestOverlay(resources, providerHostRequest);
      log('Enabled private provider host-request channel between Projects and Environment.');
    }
    if (providerRateCard) {
      applyProviderRateCardOverlay(resources, providerRateCard);
      log('Enabled private Projects-to-Events rate-card authentication and network wiring.');
    }
    if (providerRemoval) {
      applyProviderRemovalOverlay(resources, providerRemoval);
      log('Enabled provider removal acceptance and private legacy-claim check channel.');
    }
    if (agentHostMtls) {
      applyAgentHostMtlsOverlay(resources, agentHostMtls);
      log('Enabled pinned AgentHost service mTLS client certificates.');
    }
    if (runtimePolicyRead) {
      applyRuntimePolicyReadOverlay(resources, runtimePolicyRead);
      log('Enabled private RuntimePolicyRead channel between Projects and Orchestrator.');
    }
    stampEventsRuntimeConfigDigest(resources);
    const canonical = applyCanonicalEgressPlan(resources, approvedPreflight);
    finalizeAgentHostRuntimeConfigMap(canonical.resources, { namespace: NAMESPACE, fail });
    log(canonical.modelHosts.length
      ? `Prepared ${canonical.modelHosts.length} deploy-time model host(s) for Environment canonical egress ` +
        `configuration (${canonical.modelHosts.join(', ')}); omitted CiliumNetworkPolicy/${AGENTHOST_MODEL_EGRESS_POLICY} ` +
        `and kept DNS-only CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} seed.`
      : `No HostedCopilot or BYOK model bindings; omitted CiliumNetworkPolicy/${AGENTHOST_MODEL_EGRESS_POLICY}, ` +
        `added no DeployTimeModelHosts keys, and kept DNS-only CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} seed.`);
    let preflight;
    if (approvedPreflight) {
      const context = overrides.context ?? must(exec, 'kubectl', ['config', 'current-context'], { cwd: root },
        'Could not read the selected kubectl context').stdout.trim();
      if (!context) fail('No kubectl context is selected.');
      preflight = await runCanonicalPreflight(
        exec, context, root, resourceGroup, approvedPreflight, canonical.modelHosts, overrides);
      log(`Canonical preflight passed (2 read-only passes, no reservation): namespace/${NAMESPACE} absent (empty NamespaceList), ` +
        `policy ${preflight.policy.policyId} rev ${preflight.policy.revision} Allowlist matched ` +
        `${preflight.policy.verifiedModelHosts.length} host(s), PostgreSQL target ${resourceGroup} fresh.`);
    }
    return {
      egressMode: 'canonical',
      executed: false,
      namespace: NAMESPACE,
      modelHosts: canonical.modelHosts,
      resources: canonical.resources,
      seedPolicy: canonical.seedPolicy,
      ...(preflight === undefined ? {} : { preflight }),
    };
  }
  if (requestedImages.has('agentweaver.environment') &&
      auditMode !== 'off' &&
      !GUID.test(options.logAnalyticsWorkspaceId ?? '')) {
    fail('--log-analytics-workspace-id is required when the Environment image egress audit is enabled.');
  }
  const digests = new Map();
  const registries = new Map();
  for (const [repository, reference] of requestedImages) {
    registries.set(repository, selectedRegistry);
    digests.set(repository, resolveImageDigest(exec, root, repository, reference, selectedRegistry));
  }

  const context = overrides.context ?? must(exec, 'kubectl', ['config', 'current-context'], { cwd: root },
    'Could not read the selected kubectl context').stdout.trim();
  if (!context) fail('No kubectl context is selected.');
  const pairs = targetValuePairs(root, resourceGroup);
  const contextApiServer = assertTargetContext(exec, context, root, resourceGroup);
  if (providerRateCard) {
    verifyClusterOidcIssuer(exec, context, root, providerRateCard);
  }
  verifyAuthorization(exec, context, root,
    [...requestedImages.keys()].some(repository => MIGRATION_IMAGES.has(repository)));
  verifyEnvironmentRuntimeAuthorization(exec, context, root, { canonical: egressMode === 'canonical' });
  const needsProjectsConfigMigrationGuard =
    requestedImages.has('agentweaver.projects.config') ||
    Boolean(overrides.heldMaintenanceRunId);
  let leaseState;
  let retainLeaseOnExit = false;
  let ownerFinalCommitted = false;
  let deploymentError;
  let ownerUpgradeReceipt;
  let isSameOriginalFinalHandoff = false;
  let isSameOriginalRecordedResume = false;
  let stoppedWorkloadsGuard;
  let preservedTestQuota;
  let freshPreflightQuota;
  try {
    const missingRepositories = IMAGE_REPOSITORIES.filter(repository => !digests.has(repository));
    let liveAgentHostSettings;
    let agentHostTuple;
    if (missingRepositories.length) {
      const current = currentImageReferences(exec, context, root, missingRepositories);
      for (const [repository, { reference, registry }] of current.references) {
        registries.set(repository, registry);
        digests.set(repository, resolveImageDigest(exec, root, repository, reference, registry));
      }
      if (!requestedImages.has('agentweaver-agenthost')) {
        liveAgentHostSettings = current.agentHostSettings;
        agentHostTuple = liveAgentHostTuple(liveAgentHostSettings,
          digests.get('agentweaver-agenthost'), registries.get('agentweaver-agenthost'));
      }
    }
    if (requestedImages.has('agentweaver-agenthost')) {
      const measured = await measureAgentHostRegistryImage(
        `${imageName(registries.get('agentweaver-agenthost'), 'agentweaver-agenthost')}@` +
          digests.get('agentweaver-agenthost'),
        fetchImpl, undefined, overrides.registryOptions);
      agentHostTuple = {
        digest: measured.digest,
        platform: measured.platform,
        compressedPullBytes: measured.compressedPullBytes,
        image: measured.image,
      };
      digests.set('agentweaver-agenthost', measured.digest);
    }

    const kustomizationPath = path.join(root, 'deploy', 'k8s', 'kustomization.yaml');
    const originalKustomization = readFileSync(kustomizationPath, 'utf8');
    try {
    const kustomization = parse(originalKustomization);
    const rendered = renderKustomizeSnapshot(
      exec, root, kustomizationPath, originalKustomization, kustomization, digests, registries, pairs);
    let resources = parseKustomizeResources(rendered).items;
    const deployments = resources.filter(resource => resource.kind === 'Deployment')
      .map(resource => resource.metadata?.name);
    if (deployments.length !== DEPLOYMENTS.length || deployments.some(name => !DEPLOYMENT_NAME.test(name ?? '')) ||
        new Set(deployments).size !== deployments.length ||
        DEPLOYMENTS.some(name => !deployments.includes(name))) {
      fail('Kustomize must render exactly the nine named v1 Deployments.');
    }
    if (!agentHostTuple) fail('No validated AgentHost image tuple is available for the runtime ConfigMaps.');
    if (modelBindings) {
      const merged = applyModelBindingsOverlay(resources, modelBindings);
      log(`Added environment model binding(s) ${merged.references.join(', ')} at revision ${merged.revision}.`);
    }
    if (providerHostRequest) {
      applyProviderHostRequestOverlay(resources, providerHostRequest);
      log('Enabled private provider host-request channel between Projects and Environment.');
    }
    if (providerRateCard) {
      applyProviderRateCardOverlay(resources, providerRateCard);
      log('Enabled private Projects-to-Events rate-card authentication and network wiring.');
    }
    if (providerRemoval) {
      applyProviderRemovalOverlay(resources, providerRemoval);
      log('Enabled provider removal acceptance and private legacy-claim check channel.');
    }
    stampEventsRuntimeConfigDigest(resources);
    if (liveAgentHostSettings) {
      preserveLiveAgentHostSettings(resources, liveAgentHostSettings, agentHostTuple);
    }
    stampAgentHostRuntime(resources, agentHostTuple, { usePlatformAudience: agentHostMtls !== undefined });
    if (agentHostMtls) {
      applyAgentHostMtlsOverlay(resources, agentHostMtls);
      log('Enabled pinned AgentHost service mTLS client certificates.');
    }
    if (runtimePolicyRead) {
      applyRuntimePolicyReadOverlay(resources, runtimePolicyRead);
      log('Enabled private RuntimePolicyRead channel between Projects and Orchestrator.');
    }
    const probeUrls = egressMode === 'canonical' ? [] : byokEndpointProbeUrls(resources);
    const prerequisites = verifyClusterPrerequisites(exec, context, root, resources, auditMode, log);
    const verifyCapability = overrides.verifyImageCapability ?? verifyImageCapability;
    const runtimeConfig = resources.find(resource => resource.kind === 'ConfigMap' &&
      resource.metadata?.name === PROJECTS_CONFIG_RUNTIME_CONFIG);
    if (!runtimeConfig) fail(`Kustomize must render ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}.`);
    const desiredOrchestratorConfig = resources.find(resource => resource.kind === 'ConfigMap' &&
      resource.metadata?.name === ORCHESTRATOR_RUNTIME_CONFIG);
    const liveProjectsConfig = readExistingNamedRuntimeConfigMap(
      exec, context, root, PROJECTS_CONFIG_RUNTIME_CONFIG);
    const liveOrchestratorConfig = readExistingNamedRuntimeConfigMap(
      exec, context, root, ORCHESTRATOR_RUNTIME_CONFIG);
    requireLiveRuntimePolicyReadPreserved(
      liveProjectsConfig,
      liveOrchestratorConfig,
      runtimeConfig,
      desiredOrchestratorConfig);
    requireFirstEnablementRuntimePolicyReadImages(
      runtimePolicyRead,
      liveProjectsConfig,
      liveOrchestratorConfig,
      requestedImages);
    if (runtimePolicyRead) {
      verifyRuntimePolicyReadClusterInputs({ exec, context, root, runtimePolicyRead, now });
    } else if (providerHostRequest || providerRemoval) {
      verifyServiceBackendCrlConfigMap(exec, context, root);
    }
    const isFreshCoreOwnerUpgrade = Boolean(
      options.coreOwnerUpgrade &&
      !options.resumeCoreOwnerUpgrade &&
      !options.resumeCoreOwnerUpgradeFrom,
    );
    const isSameOriginalResume = Boolean(
      options.coreOwnerUpgrade &&
      options.resumeCoreOwnerUpgrade &&
      !options.resumeCoreOwnerUpgradeFrom,
    );
    const mayDeferSmokeQuota = Boolean(
      options.coreOwnerUpgrade &&
      !options.resumeCoreOwnerUpgradeFrom &&
      resourceGroup === TEST_QUOTA_OMISSION_TARGET &&
      NAMESPACE === 'agentweaver' &&
      EXPECTED_TEST_QUOTA_API_SERVER &&
      contextApiServer === EXPECTED_TEST_QUOTA_API_SERVER,
    );
    if (options.coreOwnerUpgrade && !mayDeferSmokeQuota) {
      const quota = assertInstallSmokeQuota(exec, context, root, resources);
      log(`Install smoke quota preflight passed: ${quota.used + 1}/${quota.liveHard} live and ` +
        `${quota.used + 1}/${quota.renderedHard} rendered PVC slots after the smoke claim.`);
    }
    let modelHosts;
    let canonicalPin;
    if (egressMode === 'canonical') {
      const canonical = applyCanonicalEgressPlan(resources, approvedPreflight);
      resources = canonical.resources;
      modelHosts = canonical.modelHosts;
      applyCanonicalPolicySourceWiring(resources, approvedPreflight.policySource);
      verifyCanonicalRuntimeSourceConfig(resources, now);
      verifyCanonicalGatewaySettings(resources, approvedPreflight.gateway);
      log(modelHosts.length
        ? `Prepared ${modelHosts.length} deploy-time model host(s) for Environment canonical egress ` +
          `configuration (${modelHosts.join(', ')}); omitted CiliumNetworkPolicy/${AGENTHOST_MODEL_EGRESS_POLICY} ` +
          `and kept DNS-only CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} seed.`
        : `No HostedCopilot or BYOK model bindings; omitted CiliumNetworkPolicy/${AGENTHOST_MODEL_EGRESS_POLICY}, ` +
          `added no DeployTimeModelHosts keys, and kept DNS-only CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} seed.`);
    } else {
      modelHosts = stampAgentHostModelEgress(resources);
      log(modelHosts.length
        ? `Allowed AgentHost model egress to ${modelHosts.join(', ')} on TCP 443.`
        : 'No HostedCopilot or BYOK model bindings; AgentHost model egress allows DNS only.');
    }
    const {
      configMap: desiredAgentHostMap,
      revisionName: desiredAgentHostMapName,
    } = finalizeAgentHostRuntimeConfigMap(resources, { namespace: NAMESPACE, fail });
    if (egressMode === 'canonical') {
      const pinState = await ensureCanonicalFreshInstallOrReplay(
        exec, context, root, resourceGroup, approvedPreflight, resources, modelHosts, digests, log);
      canonicalPin = pinState.pin;
    }
    if (runtimePolicyRead) {
      for (const [depName, capability] of [
        ['projects-config', 'projects-config-runtime-policy-read'],
        ['orchestrator', 'orchestrator-runtime-policy-read'],
      ]) {
        const dep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === depName);
        const image = dep?.spec?.template?.spec?.containers?.[0]?.image;
        if (typeof image === 'string' && image.length > 0) {
          await verifyCapability({ image, capability, root, exec });
        }
      }
    } else {
      const orchDep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === 'orchestrator');
      const orchImage = orchDep?.spec?.template?.spec?.containers?.[0]?.image;
      if (typeof orchImage === 'string' && orchImage.length > 0) {
        await verifyCapability({
          image: orchImage,
          capability: 'orchestrator-runtime-policy-read-required',
          root,
          exec,
        });
      }
    }
    if (needsProjectsConfigMigrationGuard && !options.coreOwnerUpgrade) {
      leaseState = acquireOrVerifyMaintenanceLease(exec, context, root, overrides.heldMaintenanceRunId, now);
    }
    const brokerRuntimeConfig = findBrokerRuntimeConfig(resources);
    const rawBrokerRuntimeConfig = structuredClone(brokerRuntimeConfig);
    const rawBrokerDeployment = structuredClone(resources.find(resource =>
      resource.kind === 'Deployment' && resource.metadata?.name === 'identity-broker'));
    const priorState = options.coreOwnerUpgrade
      ? readMaintenanceStateData(exec, context, root)
      : undefined;
    const providerSetup = preflightBrokerRuntimeConfig(
      exec, context, root, brokerRuntimeConfig, resources, resourceGroup, options, priorState);
    if (providerSetup?.configMap) {
      log(`Preserved Identity Broker provider setup from ConfigMap/${providerSetup.configMap}.`);
    }
    verifyRequiredSecrets(exec, context, root, resources);
    const brokerDeployment = resources.find(resource =>
      resource.kind === 'Deployment' && resource.metadata?.name === 'identity-broker');
    const desiredRuntimeMaps = resources.filter(resource =>
      resource.kind === 'ConfigMap' && RUNTIME_CONFIG_MAPS.has(resource.metadata?.name));
    if (desiredRuntimeMaps.length !== RUNTIME_CONFIG_MAPS.size ||
        desiredRuntimeMaps.some(resource => resource.metadata?.namespace !== NAMESPACE || resource.immutable !== true)) {
      fail('Kustomize must render the immutable Environment runtime ConfigMap in namespace agentweaver.');
    }
    const existingRuntimeMaps = new Map([...RUNTIME_CONFIG_MAPS].map(name => [
      name, readExistingNamedRuntimeConfigMap(exec, context, root, name),
    ]));
    const liveEnvironmentDeployment = readExistingDeployment(exec, context, root, 'environment');
    const liveEnvironmentConfig = existingRuntimeMaps.get(ENVIRONMENT_RUNTIME_CONFIG);
    stampEnvironmentEgressAudit(
      resources,
      auditMode,
      options.logAnalyticsWorkspaceId,
      requestedImages.has('agentweaver.environment'),
      liveEnvironmentConfig);
    const desiredEnvironmentConfig = desiredRuntimeMaps.find(
      resource => resource.metadata.name === ENVIRONMENT_RUNTIME_CONFIG);
    const activeAgentHostMap = resolveActiveAgentHostConfigMap({
      exec,
      context,
      root,
      namespace: NAMESPACE,
      liveEnvironmentDeployment,
      liveEnvironmentConfig,
      desiredEnvironmentConfig,
      allowFirstInstallReplay: Boolean(canonicalPin),
      fail,
    });
    const activeAgentHostMapName = activeAgentHostMap?.metadata?.name;
    requireLiveByokBindingsPreserved(activeAgentHostMap, desiredAgentHostMap, removals);
    requireLiveProviderHostRequestPreserved(
      liveProjectsConfig,
      liveEnvironmentConfig,
      runtimeConfig,
      desiredEnvironmentConfig);
    requireFirstEnablementImages(
      providerHostRequest,
      liveProjectsConfig,
      liveEnvironmentConfig,
      requestedImages);
    const liveEventsConfig = readExistingNamedRuntimeConfigMap(exec, context, root, EVENTS_RUNTIME_CONFIG);
    const desiredEventsConfig = resources.find(resource =>
      resource.kind === 'ConfigMap' && resource.metadata?.name === EVENTS_RUNTIME_CONFIG);
    requireLiveProviderRateCardPreserved(
      liveProjectsConfig,
      liveEventsConfig,
      runtimeConfig,
      desiredEventsConfig);
    requireFirstEnablementRateCardImages(
      providerRateCard,
      liveProjectsConfig,
      liveEventsConfig,
      requestedImages);
    const liveBrokerDeployment = readExistingDeployment(exec, context, root, 'identity-broker');
    requireLiveAgentHostMtlsPreserved(
      [
        activeAgentHostMap,
        liveEnvironmentConfig,
        liveOrchestratorConfig,
        readExistingNamedRuntimeConfigMap(exec, context, root, 'gateway-runtime-config'),
      ],
      agentHostMtls);
    if (agentHostMtls !== undefined) {
      await verifyCapability({
        image: agentHostTuple.image,
        capability: 'agenthost-mtls',
        root,
        exec,
      });
      for (const [depName, capability] of [
        ['environment', 'environment-agenthost-mtls'],
        ['orchestrator', 'orchestrator-agenthost-mtls'],
        ...(agentHostMtls.gatewayCertificateSha256 ? [['gateway', 'gateway-agenthost-mtls']] : []),
      ]) {
        const dep = resources.find(r => r.kind === 'Deployment' && r.metadata?.name === depName);
        const image = dep?.spec?.template?.spec?.containers?.[0]?.image;
        if (typeof image !== 'string' || !image.length) {
          fail(`Deployment/${depName} is missing a resolved container image.`);
        }
        await verifyCapability({ image, capability, root, exec });
      }
    } else {
      const gatewayMap = resources.find(
        r => r.kind === 'ConfigMap' && r.metadata?.name === 'gateway-runtime-config');
      if (gatewayMap?.data?.Gateway__Owners__AgentHost) {
        fail('ConfigMap/gateway-runtime-config enables Gateway__Owners__AgentHost, which requires --agenthost-mtls with gatewayCertificateSha256.');
      }
      await verifyCapability({
        image: agentHostTuple.image,
        capability: 'agenthost-legacy-audience-compatible',
        root,
        exec,
      });
    }
    requireLiveProviderRemovalPreserved(
      liveProjectsConfig,
      liveBrokerDeployment,
      runtimeConfig,
      brokerDeployment);
    requireFirstEnablementRemovalImages(
      providerRemoval,
      liveProjectsConfig,
      liveBrokerDeployment,
      requestedImages);
    requireLiveAzureCostPreserved(liveEventsConfig, desiredEventsConfig);
    const missingRuntimeMaps = new Set([...existingRuntimeMaps]
      .filter(([, resource]) => resource === undefined).map(([name]) => name));
    const runtimeMapManifest = { apiVersion: 'v1', kind: 'List', items: desiredRuntimeMaps };
    const replacements = findImmutableRuntimeConfigMapReplacements(runtimeMapManifest, NAMESPACE, {
      root,
      run: (command, args, settings = {}) => must(exec, command, [...args, '--context', context],
        { cwd: root, ...settings }, `Could not ${args[0]} immutable runtime ConfigMap`).
        stdout.trim(),
      fail,
      replaceableNames: RUNTIME_CONFIG_MAPS,
    });
    let orchestratorRuntimeConfig;
    let orchestratorReplacement;
    let missingOrchestratorRuntimeConfig = false;
    if (options.coreOwnerUpgrade) {
      const desiredOrchestratorConfigs = resources.filter(resource =>
        resource.kind === 'ConfigMap' &&
        resource.metadata?.name === ORCHESTRATOR_RUNTIME_CONFIG);
      if (desiredOrchestratorConfigs.length !== 1) {
        fail(`Kustomize must render exactly one ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG}.`);
      }
      [orchestratorRuntimeConfig] = desiredOrchestratorConfigs;
      if (orchestratorRuntimeConfig.metadata?.namespace !== NAMESPACE ||
          orchestratorRuntimeConfig.immutable !== true) {
        fail(`Kustomize must render immutable ConfigMap/${ORCHESTRATOR_RUNTIME_CONFIG} in namespace ${NAMESPACE}.`);
      }
      const liveOrchestratorRuntimeConfig = readExistingNamedRuntimeConfigMap(
        exec, context, root, ORCHESTRATOR_RUNTIME_CONFIG);
      missingOrchestratorRuntimeConfig = liveOrchestratorRuntimeConfig === undefined;
      [orchestratorReplacement] = findImmutableRuntimeConfigMapReplacements({
        apiVersion: 'v1',
        kind: 'List',
        items: [orchestratorRuntimeConfig],
      }, NAMESPACE, {
        root,
        run: (command, args, settings = {}) => must(exec, command, [...args, '--context', context],
          { cwd: root, ...settings }, `Could not ${args[0]} immutable runtime ConfigMap`).stdout.trim(),
        fail,
        replaceableNames: new Set([ORCHESTRATOR_RUNTIME_CONFIG]),
      });
    }
    const mapRun = (command, args, settings = {}) => must(
      exec, command, [...args, '--context', context], { cwd: root, ...settings },
      `Could not ${args[0]} immutable runtime ConfigMap`,
    ).stdout.trim();
    verifyImmutableRuntimeConfigMapReplacementPermissions(replacements, NAMESPACE, {
      root, run: mapRun, fail,
    });
    if (orchestratorReplacement) {
      verifyImmutableRuntimeConfigMapReplacementPermissions([orchestratorReplacement], NAMESPACE, {
        root, run: mapRun, fail,
      });
    }
    const environmentDeployment = readExistingDeployment(exec, context, root, 'environment');
    const pendingEnvironmentActivation = environmentDeployment?.metadata?.annotations?.[
      PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION
    ] !== undefined;
    const replaceEnvironmentRuntimeConfig = replacements.some(resource =>
      resource.metadata.name === ENVIRONMENT_RUNTIME_CONFIG);
    const activateEnvironment = environmentDeployment !== undefined &&
      (pendingEnvironmentActivation || replaceEnvironmentRuntimeConfig ||
        missingRuntimeMaps.has(ENVIRONMENT_RUNTIME_CONFIG) ||
        (Boolean(options.resumeCoreOwnerUpgradeFrom) &&
          (replacements.length > 0 || missingRuntimeMaps.size > 0)));
    if (activateEnvironment) {
      verifyEnvironmentActivationAuthorization(exec, context, root);
      const deployment = resources.find(resource =>
        resource.kind === 'Deployment' && resource.metadata?.name === 'environment');
      if (!deployment?.spec) fail('Kustomize must render deployment/environment for runtime ConfigMap activation.');
      deployment.spec.replicas = deploymentReplicas(environmentDeployment, 'environment');
    }
    const currentRuntimeConfig = readExistingRuntimeConfigMap(exec, context, root);
    const projectsConfigDeployment = readExistingProjectsConfigDeployment(exec, context, root);
    const replaceRuntimeConfig = currentRuntimeConfig !== undefined &&
      !sameRuntimeConfig(currentRuntimeConfig, runtimeConfig);
    const pendingRuntimeConfigActivation = projectsConfigDeployment?.metadata?.annotations?.[
      PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION
    ] !== undefined;
    const activateProjectsConfig = projectsConfigDeployment !== undefined &&
      (pendingRuntimeConfigActivation || replaceRuntimeConfig || currentRuntimeConfig === undefined);
    if (options.coreOwnerUpgrade && projectsConfigDeployment === undefined &&
        (replaceRuntimeConfig || currentRuntimeConfig === undefined)) {
      fail(`Core owner runtime replacement requires deployment/projects-config when ` +
        `ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG} is changed or missing.`);
    }
    if (activateProjectsConfig) {
      const permission = kubectl(exec, context, ['auth', 'can-i', 'list', 'pods'], root,
        'Could not check Kubernetes permission list pods for ConfigMap replacement');
      if (permission.stdout.trim() !== 'yes') {
        fail(`The selected identity cannot list pods in namespace ${NAMESPACE}, required to safely replace ${PROJECTS_CONFIG_RUNTIME_CONFIG}.`);
      }
    }
    if (replaceRuntimeConfig) {
      const resource = `configmap/${PROJECTS_CONFIG_RUNTIME_CONFIG}`;
      const permission = kubectl(exec, context, ['auth', 'can-i', 'delete', resource], root,
        `Could not check Kubernetes permission delete ${resource}`);
      if (permission.stdout.trim() !== 'yes') {
        fail(`The selected identity cannot delete ${resource} in namespace ${NAMESPACE}, required to update the immutable ConfigMap.`);
      }
    }
    let renderedProjectsConfigReplicas;
    if (activateProjectsConfig) {
      const deployment = resources.find(resource =>
        resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config');
      if (!deployment?.spec) fail('Kustomize must render deployment/projects-config for safe ConfigMap replacement.');
      renderedProjectsConfigReplicas = deployment.spec.replicas;
      deployment.spec.replicas = deploymentReplicas(projectsConfigDeployment);
    }
    const workloads = {
      apiVersion: 'v1',
      kind: 'List',
      items: resources.filter(resource => resource.kind !== 'Namespace' &&
        resource !== brokerRuntimeConfig && resource !== brokerDeployment),
    };
    if (options.coreOwnerUpgrade) {
      if (options.resumeCoreOwnerUpgradeFrom) {
        if (hasPartialSuccessorBindingWithoutId(priorState)) {
          fail('Incomplete or malformed successor binding in maintenance state.');
        }
        if (failedSuccessorReceipt) {
          const failed = failedSuccessorReceipt.ownerUpgrade;
          if (!priorState?.['ownerUpgrade.successorOperationId'] ||
              isStaleSuccessorBinding(priorState) ||
              priorState?.['ownerUpgrade.phase'] !== 'migrations-settled' ||
              ['ownerUpgrade.completedAt', 'ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree']
                .some(key => Object.hasOwn(priorState ?? {}, key) && priorState[key] !== undefined)) {
            fail('Failed successor replacement requires an unsettled active bound successor at phase migrations-settled with no closure keys.');
          }
          if (priorState['ownerUpgrade.operationId'] !== failed.operationId ||
              priorState['ownerUpgrade.successorOperationId'] !== failed.successorOperationId ||
              priorState['ownerUpgrade.successorSha'] !== failed.candidateSha ||
              priorState['ownerUpgrade.successorTree'] !== failed.candidateTree ||
              priorState['ownerUpgrade.successorImages'] !== JSON.stringify(failed.images) ||
              priorState['ownerUpgrade.successorFinalImages'] !== JSON.stringify(failed.finalImages) ||
              priorState['ownerUpgrade.successorFinalSpecSha256'] !== failed.finalSpecSha256 ||
              priorState['ownerUpgrade.holder'] !== failed.leaseHolder) {
            fail(`Failed successor receipt (${failed.successorOperationId}) does not match the recorded bound successor state.`);
          }
        } else if (priorState?.['ownerUpgrade.successorOperationId'] &&
            !isStaleSuccessorBinding(priorState) &&
            priorState?.['ownerUpgrade.phase'] !== 'closed' &&
            (priorState['ownerUpgrade.successorSha'] !== options.candidateSha ||
             priorState['ownerUpgrade.successorTree'] !== options.candidateTree)) {
          fail(`An unfinished successor core owner upgrade is already bound to ${priorState['ownerUpgrade.successorOperationId']}.`);
        }
      }
      const liveOwnerReplicas = Object.fromEntries(
        ['environment', 'orchestrator', 'events-and-sessions'].map(name => [
          name, readExistingDeployment(exec, context, root, name).spec.replicas,
        ]));
      const desiredOwnerReplicas = coreOwnerDesiredReplicas(
        liveOwnerReplicas,
        priorState,
        options.originalSha ?? options.candidateSha,
        options.originalTree ?? options.candidateTree);
      const ownerDeployments = {};
      for (const name of ['environment', 'orchestrator', 'events-and-sessions']) {
        const existing = readExistingDeployment(exec, context, root, name);
        if (!existing?.metadata?.uid || !Number.isInteger(existing.spec?.replicas)) {
          fail(`Core owner upgrade requires existing deployment/${name} with a UID and explicit replicas.`);
        }
        const desired = workloads.items.find(resource =>
          resource.kind === 'Deployment' && resource.metadata?.name === name);
        if (!desired) fail(`Kustomize did not render deployment/${name}.`);
        desired.spec.replicas = desiredOwnerReplicas[name];
        ownerDeployments[name] = desired;
      }
      const candidatePlan = JSON.parse(readFileSync(
        path.join(root, 'scripts', 'azure', 'lib', 'p1-postgres-plan.json'), 'utf8'));
      const coreOwnerReplacements = [
        ...replacements,
        ...(orchestratorReplacement ? [orchestratorReplacement] : []),
        ...(replaceRuntimeConfig ? [runtimeConfig] : []),
      ];
      const desiredAgentHostMapAbsent =
        readExistingNamedRuntimeConfigMap(exec, context, root, desiredAgentHostMapName) === undefined;
      if (!desiredAgentHostMapAbsent) {
        ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
          exec, context, root, fail, readOnly: true,
        });
      }
      const coreOwnerMissingRuntimeMaps = new Set([
        ...missingRuntimeMaps,
        ...(desiredAgentHostMapAbsent ? [desiredAgentHostMapName] : []),
        ...(missingOrchestratorRuntimeConfig ? [ORCHESTRATOR_RUNTIME_CONFIG] : []),
        ...(currentRuntimeConfig === undefined ? [PROJECTS_CONFIG_RUNTIME_CONFIG] : []),
      ]);
      const expectedCanonicalTarget = mayDeferSmokeQuota
        ? ownerOperationTarget(dbMaintenanceTarget(TEST_QUOTA_OMISSION_TARGET))
        : undefined;
      let freshPreflightState;
      let freshPriorConsumeGuardFingerprints = {};
      let freshQuotaPreflightKind;
      let freshConsumeGuardInventoryCandidate = false;
      isSameOriginalRecordedResume =
        isSameOriginalResume && priorState?.['ownerUpgrade.phase'] === 'recorded';
      let recordedResumeBinding;
      if (mayDeferSmokeQuota) {
        let eligibleForTestQuotaOmission = false;
        if (isFreshCoreOwnerUpgrade) {
          const freshQuotaPreflight = readFreshQuotaMaintenanceState(exec, context, root);
          freshPreflightState = freshQuotaPreflight.data;
          freshPriorConsumeGuardFingerprints = freshQuotaPreflight.consumeGuardFingerprints;
          const leaseAbsent = isMaintenanceLeaseAbsent(exec, context, root);
          const ownersReady =
            isDeploymentReadyAndAvailableAtCurrentGeneration(liveBrokerDeployment) &&
            isDeploymentReadyAndAvailableAtCurrentGeneration(projectsConfigDeployment);
          if (isClosedOrAbsentFreshOwnerUpgradeState(freshPreflightState, expectedCanonicalTarget)) {
            freshQuotaPreflightKind = 'closed-or-absent';
          } else if (isSettledConsumeGuardClosedOwnerUpgradeState(
            freshPreflightState, expectedCanonicalTarget,
          )) {
            freshQuotaPreflightKind = 'settled-consume-guard';
          } else if (isRecoveredStartupRefusalFreshOwnerUpgradeState(
            freshPreflightState, expectedCanonicalTarget,
          )) {
            freshQuotaPreflightKind = 'recovered-startup-refusal';
          }
          freshConsumeGuardInventoryCandidate =
            freshQuotaPreflightKind === 'settled-consume-guard' ||
            freshQuotaPreflightKind === 'recovered-startup-refusal';
          eligibleForTestQuotaOmission = Boolean(
            leaseAbsent &&
            freshQuotaPreflightKind &&
            ownersReady,
          );
        } else if (isSameOriginalRecordedResume) {
          recordedResumeBinding = {
            candidateSha: options.candidateSha,
            candidateTree: options.candidateTree,
            target: expectedCanonicalTarget,
            planSha256: REVIEWED_PLAN_SHA256,
            images: Object.fromEntries(
              ['environment', 'orchestrator', 'events-and-sessions'].map(name => {
                const image = ownerDeployments[name]?.spec?.template?.spec?.containers
                  ?.find(container => container.name === name)?.image;
                return [name, image];
              }),
            ),
            finalImages: Object.fromEntries(digests),
            finalSpecSha256: computeCoreOwnerCandidateSpecSha256(
              workloads, renderedProjectsConfigReplicas,
            ),
          };
          verifySameOriginalRecordedOwnerUpgradeState(priorState, recordedResumeBinding);
          verifyExpiredRecordedResumeLease(exec, context, root, priorState, now);
          verifyRecordedOwnerDeployments(exec, context, root, priorState);
          verifyNoActiveFreshProjectsConsumeGuardWork((args, readOpts) => exec('kubectl', [
            ...args, '--namespace', NAMESPACE, '--context', context,
          ], { check: false, cwd: root, ...readOpts }));
          eligibleForTestQuotaOmission = true;
        } else {
          const candidateFinalSpecSha256 = computeCoreOwnerCandidateSpecSha256(
            workloads, renderedProjectsConfigReplicas);
          const brokerReplicas = liveBrokerDeployment?.spec?.replicas;
          const projectsReplicas = projectsConfigDeployment?.spec?.replicas;
          const brokerStopped = brokerReplicas === 0;
          const projectsStopped = projectsReplicas === 0;
          const brokerRestore = liveBrokerDeployment?.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
          const projectsRestore = projectsConfigDeployment?.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
          const bothRunning = Boolean(
            Number.isSafeInteger(brokerReplicas) && brokerReplicas > 0 &&
            Number.isSafeInteger(projectsReplicas) && projectsReplicas > 0,
          );
          const bothStoppedGuarded = Boolean(
            brokerStopped &&
            projectsStopped &&
            priorState?.['identityBroker.disableFenceRequired'] === 'true' &&
            replacements.length === 0 &&
            missingRuntimeMaps.size === 0 &&
            !orchestratorReplacement &&
            !missingOrchestratorRuntimeConfig &&
            !replaceRuntimeConfig &&
            currentRuntimeConfig !== undefined &&
            providerSetup?.projectedStoppedBroker &&
            liveBrokerDeployment?.metadata?.uid &&
            liveBrokerDeployment?.metadata?.resourceVersion &&
            typeof brokerRestore === 'string' && /^(?:0|[1-9]\d*)$/.test(brokerRestore) &&
            projectsConfigDeployment?.metadata?.uid &&
            projectsConfigDeployment?.metadata?.resourceVersion &&
            typeof projectsRestore === 'string' && /^(?:0|[1-9]\d*)$/.test(projectsRestore),
          );
          eligibleForTestQuotaOmission = Boolean(
            (bothRunning || bothStoppedGuarded) &&
            priorState?.['ownerUpgrade.phase'] === 'owners-ready' &&
            priorState?.['ownerUpgrade.target'] === expectedCanonicalTarget &&
            priorState?.['ownerUpgrade.candidateSha'] === options.candidateSha &&
            priorState?.['ownerUpgrade.candidateTree'] === options.candidateTree &&
            priorState?.['ownerUpgrade.finalSpecSha256'] === candidateFinalSpecSha256 &&
            priorState?.['ownerUpgrade.finalImages'] === JSON.stringify(Object.fromEntries(digests)) &&
            !priorState?.['ownerUpgrade.successorOperationId'] &&
            !hasPartialSuccessorBindingWithoutId(priorState) &&
            !['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree', 'ownerUpgrade.refusalReason']
              .some(key => Object.hasOwn(priorState ?? {}, key) && priorState[key] !== undefined),
          );
        }
        const quota = assertInstallSmokeQuota(exec, context, root, resources, {
          eligibleForTestQuotaOmission,
          requireTestQuotaOmissionIfHigher:
            isFreshCoreOwnerUpgrade || isSameOriginalResume,
          alwaysOmitEligibleQuota: isSameOriginalRecordedResume,
        });
        freshPreflightQuota = quota;
        if (quota.omitQuota) {
          if (freshQuotaPreflightKind === 'recovered-startup-refusal') {
            verifyRecoveredFreshQuotaOwnerDeployments(exec, context, root, freshPreflightState);
          }
          if (freshConsumeGuardInventoryCandidate) {
            verifyNoActiveFreshProjectsConsumeGuardWork((args, readOpts) => exec('kubectl', [
              ...args, '--namespace', NAMESPACE, '--context', context,
            ], { check: false, cwd: root, ...readOpts }));
          }
          preservedTestQuota = {
            ...quota,
            requireExactLimit: isSameOriginalRecordedResume,
          };
          log(`Install smoke quota preflight passed with preserved test ResourceQuota/${SMOKE_QUOTA_NAME} ` +
            `(UID ${quota.uid}, ${quota.used + 1}/${quota.liveHard} live PVC slots vs ${quota.renderedHard} rendered); ` +
            `omitting ResourceQuota/${SMOKE_QUOTA_NAME} from admission and workload apply.`);
        } else {
          log(`Install smoke quota preflight passed: ${quota.used + 1}/${quota.liveHard} live and ` +
            `${quota.used + 1}/${quota.renderedHard} rendered PVC slots after the smoke claim.`);
        }
      }
      const { admissionWorkloads, configMapCreates } = coreOwnerUpgradeAdmissionResources(
        workloads, coreOwnerReplacements, coreOwnerMissingRuntimeMaps, {
          omitSmokeQuota: Boolean(preservedTestQuota),
          excludeApplyMaps: [desiredAgentHostMapName],
        });
      kubectl(exec, context, [
        'apply', '--dry-run=server', '--filename', '-',
      ], root, 'The final candidate workload apply is not viable', {
        input: stringify(admissionWorkloads),
      });
      for (const admissionResource of configMapCreates) {
        kubectl(exec, context, [
          'create', '--dry-run=server', '--filename', '-',
        ], root, `The immutable ConfigMap/${admissionResource.metadata.name} create is not admitted`, {
          input: stringify(admissionResource),
        });
      }
      if (options.execute === false) {
        migrationJobs(
          root, exec, context, digests, registries,
          finalMigrationRepositories(requestedImages.keys(), true),
          resourceGroup, pairs, 'core-owner-dry-run', egressMode);
      }
      await assertBrokerRollbackGuard(exec, context, root, digests, registries, verifyCapability);
      if (needsProjectsConfigMigrationGuard) {
        const projectsImage = `${imageName(
          registries.get('agentweaver.projects.config'), 'agentweaver.projects.config')}` +
          `@${digests.get('agentweaver.projects.config')}`;
        await verifyCapability({
          image: projectsImage, capability: 'projects-config-consume-guard', root, exec,
        });
        const projectsSettlement = `${imageName(
          registries.get('agentweaver.projects.config'), 'agentweaver.projects.config')}` +
          `@${digests.get('agentweaver.projects.config')}`;
        await verifyCapability({
          image: projectsSettlement, capability: 'projects-config-settlement', root, exec,
        });
        // The stock cutover below handles an incompatible live Projects image by quiescing it
        // before the Projects migration. Do not require candidate-only features from the old image.
        verifyCoreOwnerUpgradeProjectsQuiesce(
          exec, context, root, projectsConfigDeployment,
          readExistingDeployment(exec, context, root, 'identity-broker'));
        const brokerImage = `${imageName(
          registries.get('agentweaver.identity.broker'), 'agentweaver.identity.broker')}` +
          `@${digests.get('agentweaver.identity.broker')}`;
        await verifyCapability({
          image: brokerImage, capability: 'identity-broker-disable-fence', root, exec,
        });
      }
      if (providerRateCard) {
        await verifyCapability({
          image: `${imageName(
            registries.get('agentweaver.projects.config'), 'agentweaver.projects.config')}` +
            `@${digests.get('agentweaver.projects.config')}`,
          capability: 'projects-config-rate-card', root, exec,
        });
        await verifyCapability({
          image: `${imageName(
            registries.get('agentweaver.eventsandsessions'), 'agentweaver.eventsandsessions')}` +
            `@${digests.get('agentweaver.eventsandsessions')}`,
          capability: 'events-and-sessions-rate-card', root, exec,
        });
      }
      if (providerRemoval || hasProjectsRemovalKeys(runtimeConfig) || hasBrokerRemovalEnv(brokerDeployment)) {
        await verifyCapability({
          image: `${imageName(
            registries.get('agentweaver.projects.config'), 'agentweaver.projects.config')}` +
            `@${digests.get('agentweaver.projects.config')}`,
          capability: 'projects-config-provider-removal', root, exec,
        });
        await verifyCapability({
          image: `${imageName(
            registries.get('agentweaver.identity.broker'), 'agentweaver.identity.broker')}` +
            `@${digests.get('agentweaver.identity.broker')}`,
          capability: 'identity-broker-provider-removal', root, exec,
        });
      }
      await reconcileAgentHostEgressCollector(
        exec, context, root, auditMode, log, overrides.deleteCollector, true);
      let agentHostRevisionPrepared = false;
      const prepareAgentHostRevision = async () => {
        if (agentHostRevisionPrepared) {
          ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
            exec, context, root, fail, readOnly: true,
          });
          return;
        }
        ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
          exec, context, root, fail,
        });
        ensureAgentHostConfigMapRbacGrant(
          exec, context, root, desiredAgentHostMapName, activeAgentHostMapName, environmentDeployment, log,
        );
        agentHostRevisionPrepared = true;
      };
      let ownerRuntimePrepared = false;
      let ownerRuntimeResult = { updatedOwnerDeployments: {} };
      const prepareOwnerRuntime = async ({ validatedOwnerDeployments } = {}) => {
        if (ownerRuntimePrepared) {
          ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
            exec, context, root, fail, readOnly: true,
          });
          for (const resource of [...desiredRuntimeMaps, orchestratorRuntimeConfig]) {
            const live = readExistingNamedRuntimeConfigMap(exec, context, root, resource.metadata.name);
            if (!live || !sameRuntimeConfig(live, resource)) {
              fail(`ConfigMap/${resource.metadata.name} changed after owner runtime activation.`);
            }
          }
          return ownerRuntimeResult;
        }
        await prepareAgentHostRevision();
        await activateOrchestratorRuntimeConfig(
          exec, context, root, orchestratorRuntimeConfig, orchestratorReplacement,
          missingOrchestratorRuntimeConfig,
          overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
          log, mapRun, now,
        );
        let envGuardedResult;
        if (activateEnvironment) {
          envGuardedResult = await activateEnvironmentRuntimeConfigs(
            exec, context, root, desiredRuntimeMaps, replacements, missingRuntimeMaps,
            environmentDeployment,
            overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
            log, mapRun, {
              restoreReplicas: false,
              guardedTarget: validatedOwnerDeployments?.environment,
            });
        } else {
          replaceImmutableRuntimeConfigMaps(replacements, NAMESPACE, { root, run: mapRun, fail });
          for (const resource of desiredRuntimeMaps) {
            const live = readExistingNamedRuntimeConfigMap(exec, context, root, resource.metadata.name);
            if (!live || !sameRuntimeConfig(live, resource))
              fail(`ConfigMap/${resource.metadata.name} differs from the approved candidate settings.`);
          }
        }
        ownerRuntimePrepared = true;
        ownerRuntimeResult = {
          updatedOwnerDeployments: {
            ...(envGuardedResult ? { environment: envGuardedResult } : {}),
          },
        };
        return ownerRuntimeResult;
      };
      let originalDigests;
      let originalFinalSpecSha256;
      const successorFinalSpecSha256 = computeSuccessorFinalSpecSha256({
        workloads,
        renderedProjectsConfigReplicas,
        brokerDeployment,
        brokerRuntimeConfig,
        providerSetup,
      });
      if (options.resumeCoreOwnerUpgradeFrom) {
        const origRoot = options.originalRoot;
        const origRequested = parseImageManifest(readFileSync(path.resolve(origRoot, options.originalImageManifest), 'utf8'));
        originalDigests = new Map();
        const originalRegistries = new Map();
        for (const [repository, reference] of origRequested) {
          originalRegistries.set(repository, selectedRegistry);
          originalDigests.set(repository, resolveImageDigest(exec, origRoot, repository, reference, selectedRegistry));
        }
        if (failedSuccessorReceipt &&
            digests.get('agentweaver.environment') === failedSuccessorReceipt.ownerUpgrade.finalImages['agentweaver.environment']) {
          fail('--replace-failed-successor requires a new Environment image digest different from the failed successor.');
        }
        const alreadyBoundSuccessor = !failedSuccessorReceipt &&
          Boolean(priorState?.['ownerUpgrade.successorOperationId']) &&
          !isStaleSuccessorBinding(priorState) &&
          priorState?.['ownerUpgrade.phase'] !== 'closed';
        if (alreadyBoundSuccessor) {
          if (priorState['ownerUpgrade.successorFinalImages'] !== JSON.stringify(Object.fromEntries(digests)) ||
              priorState['ownerUpgrade.successorFinalSpecSha256'] !== successorFinalSpecSha256) {
            fail('Successor retry settings or image digests do not match the bound successor operation.');
          }
          originalFinalSpecSha256 = priorState?.['ownerUpgrade.finalSpecSha256'];
        } else {
          const origMeasured = await measureAgentHostRegistryImage(
            `${imageName(originalRegistries.get('agentweaver-agenthost'), 'agentweaver-agenthost')}@` +
              originalDigests.get('agentweaver-agenthost'),
            fetchImpl, undefined, overrides.registryOptions);
          const originalAgentHostTuple = {
            digest: origMeasured.digest,
            platform: origMeasured.platform,
            compressedPullBytes: origMeasured.compressedPullBytes,
            image: origMeasured.image,
          };
          originalDigests.set('agentweaver-agenthost', origMeasured.digest);

          const origPairs = targetValuePairs(origRoot, resourceGroup);
          const origKustomizationPath = path.join(origRoot, 'deploy', 'k8s', 'kustomization.yaml');
          const origOriginalKustomization = readFileSync(origKustomizationPath, 'utf8');
          let origResources;
          try {
            const origKustomization = parse(origOriginalKustomization);
            const origRendered = renderKustomizeSnapshot(
              exec, origRoot, origKustomizationPath, origOriginalKustomization,
              origKustomization, originalDigests, originalRegistries, origPairs);
            origResources = parseKustomizeResources(origRendered).items;
          } finally {
            writeFileSync(origKustomizationPath, origOriginalKustomization);
          }
          if (modelBindings) applyModelBindingsOverlay(origResources, modelBindings);
          if (providerHostRequest) applyProviderHostRequestOverlay(origResources, providerHostRequest);
          if (providerRateCard) applyProviderRateCardOverlay(origResources, providerRateCard);
          if (providerRemoval) applyProviderRemovalOverlay(origResources, providerRemoval);
          stampEventsRuntimeConfigDigest(origResources);
          if (liveAgentHostSettings) {
            preserveLiveAgentHostSettings(origResources, liveAgentHostSettings, originalAgentHostTuple);
          }
          stampAgentHostRuntime(origResources, originalAgentHostTuple, { usePlatformAudience: agentHostMtls !== undefined });
          if (agentHostMtls) applyAgentHostMtlsOverlay(origResources, agentHostMtls);
          if (runtimePolicyRead) applyRuntimePolicyReadOverlay(origResources, runtimePolicyRead);
          stampAgentHostModelEgress(origResources);
          const origEnvConfig = origResources.find(resource =>
            resource.kind === 'ConfigMap' && resource.metadata?.name === ENVIRONMENT_RUNTIME_CONFIG);
          const isLegacyOriginal = Boolean(
            origEnvConfig?.data && Object.hasOwn(origEnvConfig.data, AGENTHOST_CONFIG_MAP_SETTING),
          );
          const originalAgentHostConfigMapName = isLegacyOriginal
            ? origEnvConfig.data[AGENTHOST_CONFIG_MAP_SETTING]
            : finalizeAgentHostRuntimeConfigMap(origResources, { namespace: NAMESPACE, fail }).revisionName;
          const origBrokerRuntimeConfig = findBrokerRuntimeConfig(origResources);
          const origBrokerDeployment = origResources.find(resource =>
            resource.kind === 'Deployment' && resource.metadata?.name === 'identity-broker');
          stampEnvironmentEgressAudit(
            origResources,
            auditMode,
            options.logAnalyticsWorkspaceId,
            origRequested.has('agentweaver.environment'),
            liveEnvironmentConfig);
          const originalRenderedProjectsConfigReplicas = origResources.find(resource =>
            resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config')?.spec?.replicas;
          if (activateProjectsConfig && projectsConfigDeployment) {
            const origPcDep = origResources.find(resource =>
              resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config');
            if (origPcDep?.spec && Number.isInteger(projectsConfigDeployment.spec?.replicas)) {
              origPcDep.spec.replicas = projectsConfigDeployment.spec.replicas;
            }
          }
          for (const name of ['environment', 'orchestrator', 'events-and-sessions']) {
            const origDep = origResources.find(resource =>
              resource.kind === 'Deployment' && resource.metadata?.name === name);
            if (!origDep) fail(`Original Kustomize did not render deployment/${name}.`);
            origDep.spec.replicas = desiredOwnerReplicas[name];
          }
          const originalWorkloads = {
            apiVersion: 'v1',
            kind: 'List',
            items: origResources.filter(resource => resource.kind !== 'Namespace' &&
              resource !== origBrokerRuntimeConfig && resource !== origBrokerDeployment),
          };
          originalFinalSpecSha256 = computeCoreOwnerCandidateSpecSha256(
            originalWorkloads, originalRenderedProjectsConfigReplicas);
          if (priorState?.['ownerUpgrade.finalSpecSha256'] !== originalFinalSpecSha256 ||
              priorState?.['ownerUpgrade.finalImages'] !== JSON.stringify(Object.fromEntries(originalDigests))) {
            fail('Original rendered settings or pinned images do not match the recorded core owner upgrade operation.');
          }
          compareCoreOwnerUpgradeSuccessorSettings({
            originalResources: [...originalWorkloads.items, origBrokerDeployment, origBrokerRuntimeConfig],
            successorResources: [...workloads.items, rawBrokerDeployment, rawBrokerRuntimeConfig],
            originalDigests,
            originalRegistries,
            originalAgentHostTuple,
            originalAgentHostConfigMapName,
            successorDigests: digests,
            successorRegistries: registries,
            successorAgentHostTuple: agentHostTuple,
            successorAgentHostConfigMapName: desiredAgentHostMapName,
          });
        }
      }
      const desiredEnvironmentConfig = desiredRuntimeMaps.find(
        resource => resource.metadata.name === ENVIRONMENT_RUNTIME_CONFIG);
      const desiredScheduledSeconds = effectiveSchedulingBudgetSeconds(
        ownerDeployments.environment, desiredEnvironmentConfig, 'candidate environment');
      const desiredReadySeconds = effectiveReadyBudgetSeconds(
        ownerDeployments.environment, desiredEnvironmentConfig, 'candidate environment');
      let startupCutoverCheck;
      if (environmentDeployment !== undefined || liveEnvironmentConfig !== undefined) {
        const liveScheduledSeconds = effectiveSchedulingBudgetSeconds(
          environmentDeployment, liveEnvironmentConfig, 'live environment');
        const liveReadySeconds = effectiveReadyBudgetSeconds(
          environmentDeployment, liveEnvironmentConfig, 'live environment');
        startupCutoverCheck = startupCutoverCheckForBudgets(
          liveScheduledSeconds, desiredScheduledSeconds, liveReadySeconds, desiredReadySeconds);
      } else {
        startupCutoverCheck = { required: false };
      }
      const currentStartupCutoverRequired = startupCutoverCheck.required;
      const finalHandoffCandidate = Boolean(
        options.resumeCoreOwnerUpgrade &&
        !options.resumeCoreOwnerUpgradeFrom &&
        priorState?.['ownerUpgrade.phase'] === 'owners-ready' &&
        liveBrokerDeployment?.spec?.replicas === 0 &&
        projectsConfigDeployment?.spec?.replicas === 0,
      );
      if (options.resumeCoreOwnerUpgrade && startupCutoverCandidateMutationStarted(priorState)) {
        const plannedReady = priorState?.['ownerUpgrade.startupCutoverPlannedReadyBudgets'];
        const verifiedReady = priorState?.['ownerUpgrade.startupCutoverVerifiedReadyBudgets'];
        const verifiedScheduled = priorState?.['ownerUpgrade.startupCutoverVerifiedBudgets'];
        const resumeHasStartupProof = plannedReady !== undefined ||
          verifiedReady !== undefined || verifiedScheduled !== undefined;
        if (resumeHasStartupProof) {
          const exactOperation =
            priorState?.['ownerUpgrade.operationId'] ===
              priorState?.['ownerUpgrade.startupCutoverVerifiedOperationId'] &&
            priorState?.['ownerUpgrade.target'] &&
            priorState?.['ownerUpgrade.startupCutoverVerifiedTarget'] ===
              priorState?.['ownerUpgrade.target'] &&
            priorState?.['ownerUpgrade.startupCutoverVerifiedCandidateSha'] === options.candidateSha &&
            priorState?.['ownerUpgrade.startupCutoverVerifiedCandidateTree'] === options.candidateTree &&
            priorState?.['ownerUpgrade.startupCutoverVerifiedOrchestratorDigest'] ===
              digests.get('agentweaver.orchestrator') &&
            priorState?.['ownerUpgrade.candidateSha'] === options.candidateSha &&
            priorState?.['ownerUpgrade.candidateTree'] === options.candidateTree &&
            priorState?.['ownerUpgrade.finalImages'] === JSON.stringify(Object.fromEntries(digests)) &&
            priorState?.['ownerUpgrade.finalSpecSha256'] === computeCoreOwnerCandidateSpecSha256(
              workloads, renderedProjectsConfigReplicas);
          if (!exactOperation) {
            fail('Startup cutover resume proof does not match the recorded core owner operation and candidate.');
          }
          if ((plannedReady === undefined) !== (verifiedReady === undefined) ||
              plannedReady !== verifiedReady) {
            fail('Startup cutover resume is missing the matching operation-bound Ready transition proof.');
          }
          const scheduled = parseStartupBudgetTransition(
            verifiedScheduled, 'Recorded startup cutover scheduling transition');
          const ready = plannedReady === undefined
            ? undefined
            : parseStartupBudgetTransition(plannedReady, 'Recorded startup cutover Ready transition');
          startupCutoverCheck = {
            required: scheduled.oldSeconds !== scheduled.newSeconds ||
              ready !== undefined && ready.oldSeconds !== ready.newSeconds,
            oldScheduledSeconds: scheduled.oldSeconds,
            newScheduledSeconds: scheduled.newSeconds,
            ...(ready ? {
              oldReadySeconds: ready.oldSeconds,
              newReadySeconds: ready.newSeconds,
            } : {}),
          };
          if (startupCutoverCheck.required === false ||
              startupCutoverCheck.newScheduledSeconds !== desiredScheduledSeconds ||
              ready && startupCutoverCheck.newReadySeconds !== desiredReadySeconds) {
            fail('Startup cutover resume transition does not match the approved candidate budgets.');
          }
          if (finalHandoffCandidate && !currentStartupCutoverRequired) {
            startupCutoverCheck = {
              ...startupCutoverCheck,
              required: false,
              historicalTransition: true,
            };
          } else if (finalHandoffCandidate) {
            fail('Same-original final handoff cannot introduce a new effective startup budget transition.');
          }
        } else if (startupCutoverCheck.required) {
          fail('Startup cutover candidate mutation resumed without operation-bound transition proof.');
        }
      }
      const brokerStopped = liveBrokerDeployment?.spec?.replicas === 0;
      const projectsStopped = projectsConfigDeployment?.spec?.replicas === 0;
      if (isSameOriginalResume) {
        if (brokerStopped && projectsStopped) {
          isSameOriginalFinalHandoff = true;
        } else if (brokerStopped !== projectsStopped) {
          const hasOwnedProjectsRecovery = !brokerStopped && projectsStopped &&
            priorState?.['projectsConfig.consumeGuardPending'] === 'true';
          if (!hasOwnedProjectsRecovery) {
            fail('Same-original resume found one stopped workload and one running workload (identity-broker / projects-config); ' +
              'both must be stopped with restore annotations for final handoff, or both running for normal resume.');
          }
        }
      }
      if (isSameOriginalFinalHandoff) {
        if (priorState?.['ownerUpgrade.phase'] !== 'owners-ready' ||
            priorState?.['identityBroker.disableFenceRequired'] !== 'true') {
          fail('Same-original final handoff requires ownerUpgrade.phase=owners-ready and identityBroker.disableFenceRequired=true.');
        }
        if (priorState['ownerUpgrade.successorOperationId'] ||
            hasPartialSuccessorBindingWithoutId(priorState)) {
          fail('Same-original final handoff cannot run when a successor binding is present.');
        }
        if (['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree', 'ownerUpgrade.refusalReason']
            .some(key => Object.hasOwn(priorState, key) && priorState[key] !== undefined)) {
          fail('Same-original final handoff cannot run on a closed or refused core owner upgrade.');
        }
        if (replacements.length > 0 || missingRuntimeMaps.size > 0 ||
            orchestratorReplacement || missingOrchestratorRuntimeConfig ||
            replaceRuntimeConfig || currentRuntimeConfig === undefined) {
          fail('Same-original final handoff requires matching runtime ConfigMaps without writes.');
        }
        ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
          exec, context, root,
          fail: () => fail('Same-original final handoff requires matching runtime ConfigMaps without writes.'),
          readOnly: true,
        });
        const brokerRestore = liveBrokerDeployment?.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
        if (!providerSetup?.projectedStoppedBroker ||
            !liveBrokerDeployment?.metadata?.uid ||
            !liveBrokerDeployment?.metadata?.resourceVersion ||
            liveBrokerDeployment.spec?.replicas !== 0 ||
            typeof brokerRestore !== 'string' || !/^(?:0|[1-9]\d*)$/.test(brokerRestore)) {
          fail('Same-original final handoff requires stopped deployment/identity-broker with a valid restore annotation.');
        }
        const projectsRestore = projectsConfigDeployment?.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION];
        if (!projectsConfigDeployment?.metadata?.uid ||
            !projectsConfigDeployment?.metadata?.resourceVersion ||
            projectsConfigDeployment.spec?.replicas !== 0 ||
            typeof projectsRestore !== 'string' || !/^(?:0|[1-9]\d*)$/.test(projectsRestore)) {
          fail('Same-original final handoff requires stopped deployment/projects-config with a valid restore annotation.');
        }
        stoppedWorkloadsGuard = {
          'identity-broker': {
            uid: liveBrokerDeployment.metadata.uid,
            resourceVersion: liveBrokerDeployment.metadata.resourceVersion,
            restoreReplicas: brokerRestore,
          },
          'projects-config': {
            uid: projectsConfigDeployment.metadata.uid,
            resourceVersion: projectsConfigDeployment.metadata.resourceVersion,
            restoreReplicas: projectsRestore,
          },
        };
      }
      const maintenanceOptions = {
        execute: options.execute !== false,
        handover: 'auto',
        reconcileBrokerEgress: false,
        deployApps: true,
        migrationsOnly: false,
        appsOnly: false,
        prepareOnly: false,
        receiptDir: overrides.ownerUpgradeReceiptDir,
        jobTimeoutSeconds: 900,
        readinessTimeoutSeconds: 600,
        resourceGroup,
        environmentDigest: digests.get('agentweaver.environment'),
        orchestratorDigest: digests.get('agentweaver.orchestrator'),
        eventsDigest: digests.get('agentweaver.eventsandsessions'),
        ownerUpgrade: {
          candidateSha: options.candidateSha,
          candidateTree: options.candidateTree,
          startupCutoverCheck,
          resumeOwnerUpgrade: options.resumeCoreOwnerUpgrade === true,
          ...(isSameOriginalFinalHandoff ? {
            sameOriginalFinalHandoff: true,
            stoppedWorkloadsGuard,
          } : {}),
          ...(options.resumeCoreOwnerUpgradeFrom ? {
            resumeOwnerUpgradeFrom: options.resumeCoreOwnerUpgradeFrom,
            originalSha: options.originalSha,
            originalTree: options.originalTree,
            originalImages: Object.fromEntries(originalDigests),
            originalFinalSpecSha256,
            preflightSuccessorEvidence: pickSuccessorPreflightEvidence(priorState),
            ...(failedSuccessorReceipt ? { replaceFailedSuccessor: failedSuccessorReceipt } : {}),
            ...(providerSetup?.projectedStoppedBroker ? { requireBoundSuccessor: true } : {}),
          } : {}),
          finalImages: Object.fromEntries(digests),
          finalSpecSha256: options.resumeCoreOwnerUpgradeFrom
            ? successorFinalSpecSha256
            : computeCoreOwnerCandidateSpecSha256(workloads, renderedProjectsConfigReplicas),
          deployments: ownerDeployments,
          prepareAgentHostRevision,
          prepareOwnerRuntime,
          ...(((isFreshCoreOwnerUpgrade || isSameOriginalRecordedResume) &&
              freshPreflightQuota) ? {
            ...(isSameOriginalRecordedResume ? {
              sameOriginalRecordedResume: true,
              useRawMaintenanceStateReadOptions: true,
            } : {}),
            verifyUnderLock: ({ liveStateData, consumeGuardFingerprints }) => {
              if (!preservedTestQuota) {
                assertInstallSmokeQuota(exec, context, root, resources, {
                  requireTestQuotaOmissionIfHigher:
                    isFreshCoreOwnerUpgrade || isSameOriginalRecordedResume,
                });
                return;
              }
              if (isSameOriginalRecordedResume) {
                verifySameOriginalRecordedOwnerUpgradeState(
                  liveStateData, {
                    ...recordedResumeBinding,
                    startupCutoverCheck,
                  },
                );
                for (const key of [
                  'ownerUpgrade.operationId',
                  'ownerUpgrade.holder',
                  'ownerUpgrade.runId',
                  'ownerUpgrade.startedAt',
                  'ownerUpgrade.phase',
                  'ownerUpgrade.startupCutoverPlannedReadyBudgets',
                  'identityBroker.disableFenceRequired',
                  ...['environment', 'orchestrator', 'events-and-sessions'].flatMap(name => [
                    `ownerUpgrade.deployment.${name}.uid`,
                    `ownerUpgrade.deployment.${name}.replicas`,
                    `ownerUpgrade.deployment.${name}.originalTemplateSha256`,
                  ]),
                ]) {
                  if ((liveStateData?.[key] ?? undefined) !==
                      (priorState?.[key] ?? undefined)) {
                    fail(
                      `Maintenance state ${key} changed before recorded resume; refusing owner work.`,
                    );
                  }
                }
                verifyRecordedOwnerDeployments(exec, context, root, liveStateData);
                verifyPreservedTestQuota(exec, context, root, preservedTestQuota);
                verifyNoActiveFreshProjectsConsumeGuardWork((args, readOpts) => exec('kubectl', [
                  ...args, '--namespace', NAMESPACE, '--context', context,
                ], { check: false, cwd: root, ...readOpts }));
                return;
              }
              const lockedFingerprints = consumeGuardFingerprints ?? {};
              if (lockedFingerprints.pending !== freshPriorConsumeGuardFingerprints.pending ||
                  lockedFingerprints.required !== freshPriorConsumeGuardFingerprints.required) {
                fail('Maintenance state drifted before acquiring the maintenance lock; rerun the core owner upgrade.');
              }
              const validLockedState =
                freshQuotaPreflightKind === 'closed-or-absent'
                  ? isClosedOrAbsentFreshOwnerUpgradeState(liveStateData, expectedCanonicalTarget)
                  : freshQuotaPreflightKind === 'settled-consume-guard'
                    ? isSettledConsumeGuardClosedOwnerUpgradeState(liveStateData, expectedCanonicalTarget)
                    : freshQuotaPreflightKind === 'recovered-startup-refusal' &&
                      isRecoveredStartupRefusalFreshOwnerUpgradeState(
                        liveStateData, expectedCanonicalTarget,
                      );
              const recoveredAuthorityFields = freshQuotaPreflightKind === 'recovered-startup-refusal'
                ? [
                    'ownerUpgrade.refusalReason',
                    'ownerUpgrade.target',
                    'ownerUpgrade.startedAt',
                    'ownerUpgrade.deployment.environment.uid',
                    'ownerUpgrade.deployment.environment.replicas',
                    'ownerUpgrade.deployment.orchestrator.uid',
                    'ownerUpgrade.deployment.orchestrator.replicas',
                  ]
                : [];
              if (!validLockedState ||
                  [
                    'ownerUpgrade.operationId',
                    'ownerUpgrade.phase',
                    'ownerUpgrade.completedAt',
                    ...recoveredAuthorityFields,
                  ].some(key =>
                    (liveStateData?.[key] ?? undefined) !== (freshPreflightState?.[key] ?? undefined),
                  )) {
                fail('Maintenance state drifted before acquiring the maintenance lock; rerun the core owner upgrade.');
              }
              if (freshQuotaPreflightKind === 'recovered-startup-refusal') {
                verifyRecoveredFreshQuotaOwnerDeployments(exec, context, root, liveStateData);
              }
              const lockedBroker = readExistingDeployment(exec, context, root, 'identity-broker');
              const lockedProjectsConfig = readExistingProjectsConfigDeployment(exec, context, root);
              if (lockedBroker?.metadata?.uid !== liveBrokerDeployment?.metadata?.uid ||
                  !isDeploymentReadyAndAvailableAtCurrentGeneration(lockedBroker)) {
                fail('deployment/identity-broker readiness or identity drifted before acquiring the maintenance lock; rerun the core owner upgrade.');
              }
              if (lockedProjectsConfig?.metadata?.uid !== projectsConfigDeployment?.metadata?.uid ||
                  !isDeploymentReadyAndAvailableAtCurrentGeneration(lockedProjectsConfig)) {
                fail('deployment/projects-config readiness or identity drifted before acquiring the maintenance lock; rerun the core owner upgrade.');
              }
              verifyPreservedTestQuota(exec, context, root, preservedTestQuota);
              if (freshConsumeGuardInventoryCandidate) {
                verifyNoActiveFreshProjectsConsumeGuardWork((args, readOpts) => exec('kubectl', [
                  ...args, '--namespace', NAMESPACE, '--context', context,
                ], { check: false, cwd: root, ...readOpts }));
              }
            },
          } : {}),
        },
      };
      ownerUpgradeReceipt = await (overrides.runDbMaintenance ?? runDbMaintenance)(maintenanceOptions, {
        repoRoot: overrides.operatorRoot ?? process.cwd(),
        candidateRoot: root,
        readPlan: () => candidatePlan,
        exec,
        log,
        ...(overrides.ownerUpgradeDependencies ?? {}),
      });
      for (const [name, replicas] of Object.entries(ownerUpgradeReceipt.ownerUpgrade.originalReplicas ?? {})) {
        const desired = workloads.items.find(resource =>
          resource.kind === 'Deployment' && resource.metadata?.name === name);
        if (desired) desired.spec.replicas = replicas;
      }
      if (options.execute === false) {
        return {
          context,
          namespace: NAMESPACE,
          executed: false,
          coreOwnerUpgrade: true,
          deployments: workloads.items.filter(item => item.kind === 'Deployment').map(item => item.metadata.name),
          ownerUpgradeReceipt,
          images: Object.fromEntries(digests),
        };
      }
      if (preservedTestQuota) {
        verifyPreservedTestQuota(exec, context, root, preservedTestQuota);
      } else if ((isFreshCoreOwnerUpgrade || isSameOriginalResume) &&
          freshPreflightQuota) {
        assertInstallSmokeQuota(exec, context, root, resources, {
          requireTestQuotaOmissionIfHigher: true,
        });
      }
      leaseState = acquireOrVerifyMaintenanceLease(
        exec, context, root, ownerUpgradeReceipt.ownerUpgrade.leaseHolder, now);
    }
    const assertEnvironmentOutageCutoverReady = () => {
      if (options.coreOwnerUpgrade || !requestedImages.has('agentweaver.environment')) return;
      const existingEnvironment = readExistingDeployment(exec, context, root, 'environment');
      if (existingEnvironment) {
        fail('Existing Environment installations cannot run environment-migration through deploy:kustomize during the Policy ledger grant cutover; run npm run db:maintenance -- --execute --deploy-apps instead.');
      }
      const envPods = JSON.parse(kubectl(exec, context, [
        'get', 'pods', '-l', 'agentweaver.io/workload=environment', '-o', 'json',
      ], root, 'Could not verify environment pods before environment-migration').stdout || '{}');
      const activeEnvPods = (envPods.items ?? []).filter(pod => !['Succeeded', 'Failed'].includes(pod.status?.phase));
      if (activeEnvPods.length > 0) {
        fail('Cannot run environment-migration through deploy:kustomize while non-terminal environment pods exist; run npm run db:maintenance -- --execute --deploy-apps instead.');
      }
    };
    assertEnvironmentOutageCutoverReady();

    const finalRepositories = finalMigrationRepositories(
      requestedImages.keys(), options.coreOwnerUpgrade);
    const { jobs, brokerMigrationResources } = migrationJobs(
      root, exec, context, digests, registries, finalRepositories, resourceGroup, pairs, leaseState?.runId,
      egressMode,
    );
    if (leaseState?.runId) {
      for (const job of jobs) {
        job.metadata.labels = { ...(job.metadata.labels ?? {}), [MAINTENANCE_RUN_LABEL]: leaseState.runId };
        job.spec.template.metadata = {
          ...(job.spec.template.metadata ?? {}),
          labels: { ...(job.spec.template.metadata?.labels ?? {}), [MAINTENANCE_RUN_LABEL]: leaseState.runId },
        };
      }
    }

    let targetSupportsConsumeGuard = false;
    let consumeCutoverPriorReplicas;
    let liveProjectsConfigCompatible = true;
    let inheritedConsumeGuardPending = false;
    if (needsProjectsConfigMigrationGuard) {
      const liveProjectsConfigImage = projectsConfigDeployment?.spec?.template?.spec?.containers?.[0]?.image;
      if (projectsConfigDeployment && typeof liveProjectsConfigImage === 'string' &&
          liveProjectsConfigImage.length > 0) {
        try {
          await verifyCapability({
            image: liveProjectsConfigImage,
            capability: 'projects-config-consume-guard',
            root,
            exec,
          });
        } catch {
          liveProjectsConfigCompatible = false;
        }
      } else if (projectsConfigDeployment) {
        liveProjectsConfigCompatible = false;
      }
    }
    await assertBrokerRollbackGuard(exec, context, root, digests, registries, verifyCapability);
    if (needsProjectsConfigMigrationGuard) {
      const initialMaintenanceState = readMaintenanceStateData(exec, context, root);
      inheritedConsumeGuardPending = initialMaintenanceState?.['projectsConfig.consumeGuardPending'] === 'true';
      targetSupportsConsumeGuard = await assertProjectsConfigConsumeGuard(
        exec, context, root, digests, registries, resourceGroup, pairs, leaseState.runId,
        verifyCapability, overrides.verifyExactPairA, overrides.verifierImage,
        () => {
          retainLeaseOnExit = true;
          overrides.onRetainLease?.();
        });
    }
    if (providerRateCard) {
      const projectsImage = imageName(registries.get('agentweaver.projects.config'), 'agentweaver.projects.config') +
        `@${digests.get('agentweaver.projects.config')}`;
      const eventsImage = imageName(registries.get('agentweaver.eventsandsessions'), 'agentweaver.eventsandsessions') +
        `@${digests.get('agentweaver.eventsandsessions')}`;
      await verifyCapability({ image: projectsImage, capability: 'projects-config-rate-card', root, exec });
      await verifyCapability({ image: eventsImage, capability: 'events-and-sessions-rate-card', root, exec });
    }
    if (providerRemoval || hasProjectsRemovalKeys(runtimeConfig) || hasBrokerRemovalEnv(brokerDeployment)) {
      const projectsImage = imageName(registries.get('agentweaver.projects.config'), 'agentweaver.projects.config') +
        `@${digests.get('agentweaver.projects.config')}`;
      const brokerImage = imageName(registries.get('agentweaver.identity.broker'), 'agentweaver.identity.broker') +
        `@${digests.get('agentweaver.identity.broker')}`;
      await verifyCapability({ image: projectsImage, capability: 'projects-config-provider-removal', root, exec });
      await verifyCapability({ image: brokerImage, capability: 'identity-broker-provider-removal', root, exec });
    }

    const fenceFinalHandoff = () => {
      if (options.coreOwnerUpgrade && leaseState) {
        leaseState.resourceVersion =
          renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
      }
    };
    fenceFinalHandoff();
    await reconcileAgentHostEgressCollector(exec, context, root, auditMode, log, overrides.deleteCollector);
    if (brokerMigrationResources) {
      fenceFinalHandoff();
      ensureBrokerMigrationResources(brokerMigrationResources, exec, context, root, log);
    }

    fenceFinalHandoff();
    const createdPlatformEgressSeed = ensureAgentHostPlatformEgressSeed(
      exec, context, root, { requireSystemOnly: egressMode === 'canonical' });
    log(createdPlatformEgressSeed
      ? `Created CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY} DNS-only seed.`
      : `Kept existing CiliumNetworkPolicy/${AGENTHOST_PLATFORM_EGRESS_POLICY}.`);
    if (prerequisites.createStorageClass) {
      fenceFinalHandoff();
      must(exec, 'kubectl', ['create', '--filename', '-', '--context', context], {
        cwd: root, input: stringify(prerequisites.createStorageClass),
      }, `Could not create StorageClass/${prerequisites.storageClassName}`);
      log(`Created StorageClass/${prerequisites.storageClassName}.`);
    }
    let cutoverAnnotated = [];
    if (requestedImages.has('agentweaver.identity.broker')) {
      const projectsImage = imageName(registries.get('agentweaver.projects.config'), 'agentweaver.projects.config') +
        `@${digests.get('agentweaver.projects.config')}`;
      await verifyCapability({
        image: projectsImage,
        capability: 'projects-config-settlement',
        root,
        exec,
      });
      fenceFinalHandoff();
      if (preservedTestQuota) {
        verifyPreservedTestQuota(exec, context, root, preservedTestQuota);
      } else if ((isFreshCoreOwnerUpgrade || isSameOriginalResume) &&
          freshPreflightQuota) {
        assertInstallSmokeQuota(exec, context, root, resources, {
          requireTestQuotaOmissionIfHigher: true,
        });
      }
      const cutover = await quiesceCredentialCutover(
        exec, context, root,
        overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
        log, now,
        providerSetup?.projectedStoppedBroker
          ? {
              projectedBrokerGuard: {
                uid: providerSetup.deploymentUid,
                resourceVersion: providerSetup.deploymentResourceVersion,
                restoreReplicas: providerSetup.projectedRestoreReplicas,
              },
              ...(stoppedWorkloadsGuard?.['projects-config'] ? {
                projectedProjectsConfigGuard: stoppedWorkloadsGuard['projects-config'],
              } : {}),
            }
          : undefined,
      );
      cutoverAnnotated = cutover.annotated;
      if (providerSetup && cutover.annotated.includes('identity-broker') && !providerSetup.projectedStoppedBroker) {
        const refreshedBroker = readExistingDeployment(exec, context, root, 'identity-broker');
        if (refreshedBroker?.metadata?.resourceVersion) {
          providerSetup.deploymentResourceVersion = refreshedBroker.metadata.resourceVersion;
        }
      }
      if (cutover.priorReplicas['projects-config'] !== undefined) {
        const pcDeployment = workloads.items.find(resource =>
          resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config');
        if (pcDeployment?.spec) pcDeployment.spec.replicas = cutover.priorReplicas['projects-config'];
      }
      if (cutover.priorReplicas['identity-broker'] !== undefined && brokerDeployment?.spec) {
        brokerDeployment.spec.replicas = cutover.priorReplicas['identity-broker'];
      }
      fenceFinalHandoff();
      persistBrokerDisableFenceRequired(exec, context, root);
    }
    const isBoundSuccessorPath = Boolean(
      options.coreOwnerUpgrade &&
      options.resumeCoreOwnerUpgradeFrom &&
      ownerUpgradeReceipt?.ownerUpgrade?.successorOperationId,
    );
    const allowSettlementDeferral = Boolean(
      isBoundSuccessorPath ||
      (isSameOriginalFinalHandoff && ownerUpgradeReceipt?.ownerUpgrade?.operationId),
    );
    let deferredSettlement = false;
    for (let jobIndex = 0; jobIndex < jobs.length; jobIndex += 1) {
      const job = jobs[jobIndex];
      if (job.metadata?.name?.startsWith('environment-migration-')) {
        assertEnvironmentOutageCutoverReady();
      }
      const isProjectsMigration = job.metadata?.name?.startsWith('projects-config-migration-');
      const isSettlementJob = job.metadata?.name?.startsWith('projects-config-credential-settlement-');
      let consumePendingPersisted = false;
      let jobStarted = false;
      try {
        if (isProjectsMigration && targetSupportsConsumeGuard) {
          consumeCutoverPriorReplicas = await quiesceProjectsConfigConsumeCutover(
            exec, context, root,
            overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
            log, verifyCapability,
            prior => { consumeCutoverPriorReplicas = prior; },
          );
          if (consumeCutoverPriorReplicas !== undefined) {
            const pcDeployment = workloads.items.find(resource =>
              resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config');
            if (pcDeployment?.spec) pcDeployment.spec.replicas = consumeCutoverPriorReplicas;
          }
          persistMaintenanceStateEntries(exec, context, root, { 'projectsConfig.consumeGuardPending': 'true' });
          consumePendingPersisted = true;
        }
        jobStarted = true;
        fenceFinalHandoff();
        if (isSettlementJob && !deferredSettlement && allowSettlementDeferral) {
          await runSettlementMigrationJob(
            job, exec, context, root, log,
            overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
            now,
          );
        } else {
          runMigrationJob(job, exec, context, root, log);
        }
      } catch (jobError) {
        const hasPendingProjectsMigration = jobs.slice(jobIndex + 1).some(
          candidate => candidate.metadata?.name?.startsWith('projects-config-migration-'),
        );
        const canDeferSettlement =
          isSettlementJob &&
          !deferredSettlement &&
          allowSettlementDeferral &&
          Boolean(leaseState?.runId) &&
          cutoverAnnotated.includes('identity-broker') &&
          cutoverAnnotated.includes('projects-config') &&
          hasPendingProjectsMigration &&
          isTerminalFailedSettlementJob(job, jobError);
        if (leaseState?.runId) {
          const jobName = job.metadata.name;
          let settled = true;
          if (jobStarted) {
            const deleted = exec('kubectl', [
              'delete', 'job', jobName, '--namespace', NAMESPACE, '--context', context,
              '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
            ], { check: false, cwd: root });
            settled = deleted.status === 0 &&
              isProjectsConfigMaintenanceSettled(exec, context, root, leaseState.runId);
          } else {
            settled = isProjectsConfigMaintenanceSettled(exec, context, root, leaseState.runId);
          }
          if (!settled) {
            retainLeaseOnExit = true;
            overrides.onRetainLease?.();
            if (jobError && typeof jobError === 'object') jobError.retainMaintenanceLease = true;
            throw jobError;
          }
        }
        if (canDeferSettlement) {
          try {
            fenceFinalHandoff();
          } catch (leaseError) {
            retainLeaseOnExit = true;
            overrides.onRetainLease?.();
            if (leaseError && typeof leaseError === 'object') leaseError.retainMaintenanceLease = true;
            throw leaseError;
          }
          deferredSettlement = true;
          log(`Migration Job ${job.metadata.name} failed because ` +
            'projects_config.model_provider_credential_operations does not exist yet; ' +
            'deferring credential settlement until after the Projects & Config migration.');
          continue;
        }
        if (isProjectsMigration && !deferredSettlement) {
          if (consumePendingPersisted || inheritedConsumeGuardPending || consumeCutoverPriorReplicas !== undefined) {
            const exactPairA = typeof overrides.verifyExactPairA === 'function'
              ? Boolean(await overrides.verifyExactPairA({ exec, context, root }))
              : await runProjectsConfigPairAVerifierJob(
                exec, context, root, digests, registries, resourceGroup, pairs, leaseState.runId,
                verifyCapability, overrides.verifierImage,
                () => {
                  retainLeaseOnExit = true;
                  overrides.onRetainLease?.();
                },
              );
            if (exactPairA) {
              if (consumePendingPersisted || inheritedConsumeGuardPending) {
                persistMaintenanceStateEntries(exec, context, root, { 'projectsConfig.consumeGuardPending': null });
              }
              if (consumeCutoverPriorReplicas !== undefined) {
                try {
                  kubectl(exec, context, [
                    'scale', 'deployment/projects-config', `--replicas=${consumeCutoverPriorReplicas}`,
                  ], root, 'Could not restore deployment/projects-config after Pair A verification');
                  kubectl(exec, context, ['rollout', 'status', 'deployment/projects-config', '--timeout=5m'], root,
                    'Deployment projects-config did not become ready after Pair A recovery');
                  kubectl(exec, context, [
                    'annotate', 'deployment/projects-config', `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}-`,
                  ], root, 'Could not clear the Projects & Config recovery marker after Pair A verification');
                } catch (restoreError) {
                  retainLeaseOnExit = true;
                  overrides.onRetainLease?.();
                  if (restoreError && typeof restoreError === 'object') {
                    restoreError.retainMaintenanceLease = true;
                  }
                  throw restoreError;
                }
              }
            }
          }
        }
        throw jobError;
      }
      if (isProjectsMigration) {
        const jobName = job.metadata.name;
        let requiredError;
        try {
          if (targetSupportsConsumeGuard) {
            persistMaintenanceStateEntries(exec, context, root, { 'projectsConfig.consumeGuardRequired': 'true' });
          }
        } catch (error) {
          requiredError = error;
        }
        const deleted = exec('kubectl', [
          'delete', 'job', jobName, '--namespace', NAMESPACE, '--context', context,
          '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
        ], { check: false, cwd: root });
        if (deleted.status !== 0 || !isProjectsConfigMaintenanceSettled(exec, context, root, leaseState.runId)) {
          retainLeaseOnExit = true;
          overrides.onRetainLease?.();
          const cleanupError = new Error(
            `Kustomize deployment: Could not clean up migration Job ${jobName}; ` +
            `retain ${MAINTENANCE_LEASE_NAME} and run npm run db:maintenance:projects-config -- --release-lock ${leaseState.runId}.`,
          );
          cleanupError.retainMaintenanceLease = true;
          throw requiredError
            ? new AggregateError([requiredError, cleanupError], `${requiredError.message}; ${cleanupError.message}`)
            : cleanupError;
        }
        if (requiredError) throw requiredError;
      }
    }
    if (deferredSettlement) {
      const retrySettlementJob = buildProjectsConfigSettlementJob(
        root, exec, context, digests, registries, resourceGroup, pairs, leaseState?.runId,
      );
      let retryStarted = false;
      try {
        fenceFinalHandoff();
        retryStarted = true;
        runMigrationJob(retrySettlementJob, exec, context, root, log);
      } catch (retryError) {
        if (leaseState?.runId) {
          const retryName = retrySettlementJob.metadata.name;
          let settled = true;
          if (retryStarted) {
            const deleted = exec('kubectl', [
              'delete', 'job', retryName, '--namespace', NAMESPACE, '--context', context,
              '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
            ], { check: false, cwd: root });
            settled = deleted.status === 0 &&
              isProjectsConfigMaintenanceSettled(exec, context, root, leaseState.runId);
          } else {
            settled = isProjectsConfigMaintenanceSettled(exec, context, root, leaseState.runId);
          }
          if (!settled) {
            retainLeaseOnExit = true;
            overrides.onRetainLease?.();
            if (retryError && typeof retryError === 'object') retryError.retainMaintenanceLease = true;
          }
        }
        throw retryError;
      }
    }
    log('Database migrations completed.');

      fenceFinalHandoff();
      if (options.coreOwnerUpgrade) {
        ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
          exec, context, root, fail, readOnly: true,
        });
        ensureAgentHostConfigMapRbacGrant(
          exec, context, root, desiredAgentHostMapName, activeAgentHostMapName, environmentDeployment, log,
        );
        for (const resource of [
          ...desiredRuntimeMaps,
          ...(isSameOriginalFinalHandoff ? [orchestratorRuntimeConfig, runtimeConfig] : []),
        ]) {
          const current = readExistingNamedRuntimeConfigMap(exec, context, root, resource.metadata.name);
          if (!current || !sameRuntimeConfig(current, resource))
            fail(`ConfigMap/${resource.metadata.name} changed after the core owner handoff.`);
        }
      } else {
        ensureDesiredAgentHostRuntimeConfigMap(desiredAgentHostMap, NAMESPACE, {
          exec, context, root, fail,
        });
        ensureAgentHostConfigMapRbacGrant(
          exec, context, root, desiredAgentHostMapName, activeAgentHostMapName, environmentDeployment, log,
        );
        if (activateEnvironment) {
          await activateEnvironmentRuntimeConfigs(exec, context, root, desiredRuntimeMaps, replacements,
            missingRuntimeMaps, environmentDeployment,
            overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
            log, mapRun, { restoreReplicas: activeAgentHostMapName === desiredAgentHostMapName });
        } else {
          replaceImmutableRuntimeConfigMaps(replacements, NAMESPACE, { root, run: mapRun, fail });
        }
      }
      if (activateProjectsConfig && !isSameOriginalFinalHandoff) {
        const restoreDuringConfigMapActivation =
          (!preservedTestQuota || isSameOriginalRecordedResume) &&
          consumeCutoverPriorReplicas === undefined &&
          !(projectsConfigDeployment?.spec?.replicas === 0 && !liveProjectsConfigCompatible);
        await activateRuntimeConfig(exec, context, root, runtimeConfig, projectsConfigDeployment,
          overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))),
          log, now, { restoreReplicas: restoreDuringConfigMapActivation });
      } else if (replaceRuntimeConfig) {
        kubectl(exec, context, ['delete', 'configmap', PROJECTS_CONFIG_RUNTIME_CONFIG], root,
          `Could not delete ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}`);
        kubectl(exec, context, ['create', '--filename', '-'], root,
          `Could not create ConfigMap/${PROJECTS_CONFIG_RUNTIME_CONFIG}`, { input: stringify(runtimeConfig) });
      }

      if (egressMode === 'canonical') {
        fenceFinalHandoff();
        applyAndVerifyCanonicalEnvironmentRbac(exec, context, root, log);
      }
      const sleepFn = overrides.sleep ?? (milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds)));
      const verifyFinalDeploymentReadback = resource => {
        const live = readExistingDeployment(exec, context, root, resource.metadata.name);
        if (!live || live.spec?.replicas !== resource.spec?.replicas) {
          fail(`Final readback for deployment/${resource.metadata.name} has the wrong replica count.`);
        }
        for (const desiredContainer of resource.spec?.template?.spec?.containers ?? []) {
          const liveContainer = live.spec?.template?.spec?.containers?.find(
            container => container.name === desiredContainer.name);
          if (liveContainer?.image !== desiredContainer.image) {
            fail(`Final readback for deployment/${resource.metadata.name} has the wrong image for ` +
              `${desiredContainer.name}.`);
          }
        }
      };
      let projectsApplied = false;
      let brokerPatched = false;
      let appliedProjectsSpec;
      let appliedBrokerSpec;
      const projectsConfigDesired = workloads.items.find(resource =>
        resource.kind === 'Deployment' && resource.metadata?.name === 'projects-config');
      const applyAndVerifyHandoff = async () => {
        fenceFinalHandoff();
        if (isSameOriginalFinalHandoff) {
          const liveState = readMaintenanceStateData(exec, context, root);
          if (!liveState ||
              liveState['ownerUpgrade.phase'] !== 'owners-ready' ||
              liveState['identityBroker.disableFenceRequired'] !== 'true' ||
              liveState['ownerUpgrade.operationId'] !== ownerUpgradeReceipt?.ownerUpgrade?.operationId ||
              liveState['ownerUpgrade.holder'] !== leaseState?.runId ||
              liveState['ownerUpgrade.successorOperationId'] ||
              hasPartialSuccessorBindingWithoutId(liveState) ||
              ['ownerUpgrade.finalSourceSha', 'ownerUpgrade.finalSourceTree', 'ownerUpgrade.refusalReason']
                .some(key => Object.hasOwn(liveState, key) && liveState[key] !== undefined)) {
            fail('Maintenance state drifted before final same-original handoff; refusing workload apply.');
          }
          for (const [depName, guard] of Object.entries(stoppedWorkloadsGuard)) {
            const liveDep = readExistingDeployment(exec, context, root, depName);
            if (!liveDep ||
                liveDep.metadata?.uid !== guard.uid ||
                liveDep.metadata?.resourceVersion !== guard.resourceVersion ||
                liveDep.spec?.replicas !== 0 ||
                liveDep.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !== guard.restoreReplicas) {
              fail(`deployment/${depName} drifted before final same-original handoff; refusing workload apply.`);
            }
          }
          const liveBaseBrokerMap = readExistingNamedRuntimeConfigMap(exec, context, root, BROKER_RUNTIME_CONFIG);
          if (!liveBaseBrokerMap ||
              (providerSetup?.baseConfigMapUid && liveBaseBrokerMap.metadata?.uid !== providerSetup.baseConfigMapUid) ||
              brokerRuntimeConfigDifferences(liveBaseBrokerMap, rawBrokerRuntimeConfig).length > 0) {
            fail(`ConfigMap/${BROKER_RUNTIME_CONFIG} changed after preflight; refusing workload apply.`);
          }
          if (providerSetup?.configMap) {
            const liveActiveBrokerMap = readExistingNamedRuntimeConfigMap(exec, context, root, providerSetup.configMap);
            if (!liveActiveBrokerMap ||
                liveActiveBrokerMap.metadata?.uid !== providerSetup.configMapUid ||
                !providerSetup.activeConfigMap ||
                !sameRuntimeConfig(liveActiveBrokerMap, providerSetup.activeConfigMap)) {
              fail(`Active provider ConfigMap/${providerSetup.configMap} changed after preflight; refusing workload apply.`);
            }
          }
        }
        const ownerDeploymentNames = new Set(['environment', 'orchestrator', 'events-and-sessions']);
        const runtimeMapNames = options.coreOwnerUpgrade
          ? new Set([
              ...desiredRuntimeMaps.map(resource => resource.metadata.name),
              ...(isSameOriginalFinalHandoff ? [ORCHESTRATOR_RUNTIME_CONFIG, PROJECTS_CONFIG_RUNTIME_CONFIG] : []),
            ])
          : undefined;
        const stageOrchestratorAfterDependencies =
          !(failedSuccessorReceipt || isSameOriginalFinalHandoff) &&
          deployments.includes('orchestrator') &&
          (deployments.includes('environment') ||
            (runtimePolicyRead !== undefined && deployments.includes('projects-config')));
        const orchestratorDesired = stageOrchestratorAfterDependencies
          ? workloads.items.find(resource =>
              resource.kind === 'Deployment' && resource.metadata?.name === 'orchestrator')
          : undefined;
        const applyWorkloads = {
          ...workloads,
          items: workloads.items.filter(resource =>
            !((failedSuccessorReceipt || isSameOriginalFinalHandoff) &&
              resource.kind === 'Deployment' &&
              ownerDeploymentNames.has(resource.metadata?.name)) &&
            !(orchestratorDesired &&
              resource.kind === 'Deployment' &&
              resource.metadata?.name === 'orchestrator') &&
            !(isSameOriginalFinalHandoff &&
              resource.kind === 'Deployment' &&
              resource.metadata?.name === 'projects-config') &&
            !(preservedTestQuota &&
              resource.kind === 'ResourceQuota' &&
              resource.metadata?.name === SMOKE_QUOTA_NAME) &&
            !(resource.kind === 'ConfigMap' &&
              resource.metadata?.name === desiredAgentHostMapName) &&
            !(runtimeMapNames &&
              resource.kind === 'ConfigMap' &&
              runtimeMapNames.has(resource.metadata?.name))),
        };
        if (preservedTestQuota) {
          verifyPreservedTestQuota(exec, context, root, preservedTestQuota);
        } else if ((isFreshCoreOwnerUpgrade || isSameOriginalResume) &&
            freshPreflightQuota) {
          assertInstallSmokeQuota(exec, context, root, resources, {
            requireTestQuotaOmissionIfHigher: true,
          });
        }
        kubectl(exec, context, ['apply', '--filename', '-'], root, 'Workload apply failed',
          { input: stringify(applyWorkloads) });
        if (isSameOriginalFinalHandoff) {
          const pcGuard = stoppedWorkloadsGuard['projects-config'];
          const livePcBeforeRestore = readExistingDeployment(exec, context, root, 'projects-config');
          if (!livePcBeforeRestore ||
              livePcBeforeRestore.metadata?.uid !== pcGuard.uid ||
              livePcBeforeRestore.metadata?.resourceVersion !== pcGuard.resourceVersion ||
              livePcBeforeRestore.spec?.replicas !== 0 ||
              livePcBeforeRestore.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !== pcGuard.restoreReplicas) {
            fail('deployment/projects-config drifted before guarded restore.');
          }
          if (!projectsConfigDesired?.spec) {
            fail('Kustomize did not render deployment/projects-config.');
          }
          const pcPatch = [
            { op: 'test', path: '/metadata/uid', value: pcGuard.uid },
            { op: 'test', path: '/metadata/resourceVersion', value: pcGuard.resourceVersion },
            { op: 'replace', path: '/spec', value: projectsConfigDesired.spec },
          ];
          fenceFinalHandoff();
          const pcRes = kubectl(exec, context, ['patch', 'deployment/projects-config', '--type=json',
            '--patch', JSON.stringify(pcPatch), '--output=json'], root, 'Projects & Config Deployment update failed');
          try {
            const parsedPc = pcRes.stdout?.trim() ? JSON.parse(pcRes.stdout) : undefined;
            appliedProjectsSpec = parsedPc?.spec ?? projectsConfigDesired.spec;
          } catch {
            appliedProjectsSpec = projectsConfigDesired.spec;
          }
          projectsApplied = true;
        }
        if (providerSetup) {
          const patch = [
            { op: 'test', path: '/metadata/uid', value: providerSetup.deploymentUid },
            { op: 'test', path: '/metadata/resourceVersion', value: providerSetup.deploymentResourceVersion },
            { op: 'replace', path: '/spec', value: brokerDeployment.spec },
          ];
          fenceFinalHandoff();
          const brokerRes = kubectl(exec, context, ['patch', 'deployment/identity-broker', '--type=json',
            '--patch', JSON.stringify(patch), '--output=json'], root, 'Identity Broker Deployment update failed');
          try {
            const parsedBroker = brokerRes.stdout?.trim() ? JSON.parse(brokerRes.stdout) : undefined;
            appliedBrokerSpec = parsedBroker?.spec ?? brokerDeployment.spec;
          } catch {
            appliedBrokerSpec = brokerDeployment.spec;
          }
          brokerPatched = true;
        } else {
          fenceFinalHandoff();
          kubectl(exec, context, ['create', '--filename', '-'], root,
            'Could not create deployment/identity-broker', { input: stringify(brokerDeployment) });
        }
        log(`Applied Kustomize workloads to ${context}/${NAMESPACE}.`);

        if (orchestratorDesired) {
          const stagedDeps = [
            ...(deployments.includes('environment') ? ['environment'] : []),
            ...(runtimePolicyRead !== undefined && deployments.includes('projects-config') ? ['projects-config'] : []),
          ];
          for (const depName of stagedDeps) {
            if (options.coreOwnerUpgrade && leaseState)
              leaseState.resourceVersion =
                renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
            kubectl(exec, context, ['rollout', 'status', `deployment/${depName}`, '--timeout=5m'], root,
              `Deployment ${depName} did not become ready`);
            if (options.coreOwnerUpgrade && leaseState)
              leaseState.resourceVersion =
                renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
            log(`Deployment ${depName} is ready.`);
          }
          kubectl(exec, context, ['apply', '--filename', '-'], root, 'Orchestrator workload apply failed',
            { input: stringify({ apiVersion: 'v1', kind: 'List', items: [orchestratorDesired] }) });
          log('Applied deployment/orchestrator after dependency readiness.');
        }

        for (const name of deployments) {
          if (orchestratorDesired &&
              (name === 'environment' || (runtimePolicyRead !== undefined && name === 'projects-config')))
            continue;
          if (options.coreOwnerUpgrade && leaseState)
            leaseState.resourceVersion =
              renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
          kubectl(exec, context, ['rollout', 'status', `deployment/${name}`, '--timeout=5m'], root,
            `Deployment ${name} did not become ready`);
          if (options.coreOwnerUpgrade && leaseState)
            leaseState.resourceVersion =
              renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
          log(`Deployment ${name} is ready.`);
        }
        if (activateEnvironment) {
          fenceFinalHandoff();
          kubectl(exec, context, [
            'annotate', 'deployment/environment', `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}-`,
          ], root, 'Could not clear the Environment AgentHost ConfigMap recovery marker');
        }
        pruneAgentHostConfigMapRbacGrant(
          exec, context, root, desiredAgentHostMapName, environmentDeployment, log,
        );
        await runInstallSmokeCheck(exec, context, root, prerequisites, agentHostTuple.image, probeUrls, auditMode,
          sleepFn, log, options.coreOwnerUpgrade === true);
        if (options.coreOwnerUpgrade && leaseState)
          leaseState.resourceVersion =
            renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
        if (options.coreOwnerUpgrade) {
          for (const resource of workloads.items.filter(item => item.kind === 'Deployment')) {
            verifyFinalDeploymentReadback(resource);
          }
          if ((deferredSettlement || isSameOriginalFinalHandoff) && brokerDeployment) {
            verifyFinalDeploymentReadback(brokerDeployment);
          }
        }
        if (!isSameOriginalFinalHandoff) {
          if (activateProjectsConfig || cutoverAnnotated.includes('projects-config') ||
              consumeCutoverPriorReplicas !== undefined) {
            fenceFinalHandoff();
            kubectl(exec, context, [
              'annotate', 'deployment/projects-config', `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}-`,
            ], root, 'Could not clear the Projects & Config ConfigMap recovery marker');
          }
          if (cutoverAnnotated.includes('identity-broker')) {
            fenceFinalHandoff();
            kubectl(exec, context, [
              'annotate', 'deployment/identity-broker', `${PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION}-`,
            ], root, 'Could not clear the Identity Broker cutover recovery marker');
          }
        }
      };
      const commitCoreOwnerClosure = () => {
        fenceFinalHandoff();
        persistMaintenanceStateEntries(exec, context, root, {
          'ownerUpgrade.phase': 'closed',
          'ownerUpgrade.completedAt': new Date(now()).toISOString(),
          'ownerUpgrade.finalSourceSha': options.candidateSha,
          'ownerUpgrade.finalSourceTree': options.candidateTree,
        });
        ownerFinalCommitted = true;
      };
      if (deferredSettlement || isSameOriginalFinalHandoff) {
        try {
          await applyAndVerifyHandoff();
          if (isSameOriginalFinalHandoff) {
            commitCoreOwnerClosure();
          }
        } catch (handoffError) {
          try {
            fenceFinalHandoff();
            if (isSameOriginalFinalHandoff) {
              if (projectsApplied) {
                const pcGuard = stoppedWorkloadsGuard['projects-config'];
                const livePc = readExistingDeployment(exec, context, root, 'projects-config');
                if (!livePc ||
                    livePc.metadata?.uid !== pcGuard.uid ||
                    !livePc.metadata?.resourceVersion ||
                    livePc.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !== pcGuard.restoreReplicas ||
                    !sameAppliedDeploymentSpec(livePc.spec, appliedProjectsSpec, projectsConfigDesired?.spec)) {
                  fail('deployment/projects-config identity or applied spec drifted before guarded re-stop.');
                }
                const pcPatch = [
                  { op: 'test', path: '/metadata/uid', value: pcGuard.uid },
                  { op: 'test', path: '/metadata/resourceVersion', value: livePc.metadata.resourceVersion },
                  { op: 'replace', path: '/spec/replicas', value: 0 },
                ];
                fenceFinalHandoff();
                kubectl(exec, context, ['patch', 'deployment/projects-config', '--type=json',
                  '--patch', JSON.stringify(pcPatch)], root, 'Could not stop the restored Projects & Config deployment');
                await waitForDeploymentPodsToStop(exec, context, root,
                  deploymentSelector(livePc, 'projects-config'), sleepFn, 'projects-config',
                  isRetainedProjectsConfigMigrationPod, now);
              }
              if (brokerPatched) {
                const brokerGuard = stoppedWorkloadsGuard['identity-broker'];
                const liveBroker = readExistingDeployment(exec, context, root, 'identity-broker');
                if (!liveBroker ||
                    liveBroker.metadata?.uid !== brokerGuard.uid ||
                    !liveBroker.metadata?.resourceVersion ||
                    liveBroker.metadata?.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] !== brokerGuard.restoreReplicas ||
                    !sameAppliedDeploymentSpec(liveBroker.spec, appliedBrokerSpec, brokerDeployment?.spec)) {
                  fail('deployment/identity-broker identity or applied spec drifted before guarded re-stop.');
                }
                const patch = [
                  { op: 'test', path: '/metadata/uid', value: brokerGuard.uid },
                  { op: 'test', path: '/metadata/resourceVersion', value: liveBroker.metadata.resourceVersion },
                  { op: 'replace', path: '/spec/replicas', value: 0 },
                ];
                fenceFinalHandoff();
                kubectl(exec, context, ['patch', 'deployment/identity-broker', '--type=json',
                  '--patch', JSON.stringify(patch)], root, 'Could not stop the restored Identity Broker');
                await waitForDeploymentPodsToStop(exec, context, root,
                  deploymentSelector(liveBroker, 'identity-broker'), sleepFn, 'identity-broker', () => false, now);
              }
            } else if (providerSetup?.projectedStoppedBroker) {
              await quiesceCredentialCutover(
                exec, context, root, sleepFn, log, now, { deployments: ['projects-config'] },
              );
              if (brokerPatched) {
                const liveBroker = readExistingDeployment(exec, context, root, 'identity-broker');
                if (liveBroker?.metadata?.uid === providerSetup.deploymentUid &&
                    liveBroker.metadata.resourceVersion &&
                    JSON.stringify(liveBroker.spec) === JSON.stringify(brokerDeployment.spec)) {
                  const patch = [
                    { op: 'test', path: '/metadata/uid', value: providerSetup.deploymentUid },
                    { op: 'test', path: '/metadata/resourceVersion', value: liveBroker.metadata.resourceVersion },
                    { op: 'add', path: '/metadata/annotations', value: {
                      ...liveBroker.metadata.annotations,
                      [PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION]: providerSetup.projectedRestoreReplicas,
                    } },
                    { op: 'replace', path: '/spec/replicas', value: 0 },
                  ];
                  fenceFinalHandoff();
                  kubectl(exec, context, ['patch', 'deployment/identity-broker', '--type=json',
                    '--patch', JSON.stringify(patch)], root, 'Could not stop the restored Identity Broker');
                  await waitForDeploymentPodsToStop(exec, context, root,
                    deploymentSelector(liveBroker, 'identity-broker'), sleepFn, 'identity-broker', () => false, now);
                }
              }
            } else {
              await quiesceCredentialCutover(exec, context, root, sleepFn, log, now);
            }
          } catch (reQuiesceError) {
            retainLeaseOnExit = true;
            overrides.onRetainLease?.();
            if (handoffError && typeof handoffError === 'object') {
              handoffError.retainMaintenanceLease = true;
            }
            throw new AggregateError(
              [handoffError, reQuiesceError],
              `${handoffError.message}; ${reQuiesceError.message}`,
            );
          }
          throw handoffError;
        }
      } else {
        await applyAndVerifyHandoff();
      }
      if (options.coreOwnerUpgrade) {
        if (!ownerFinalCommitted) {
          commitCoreOwnerClosure();
        }
        if (leaseState)
          leaseState.resourceVersion =
            renewHeldMaintenanceLease(exec, context, root, leaseState.runId);
        if (isSameOriginalFinalHandoff) {
          const escapedKey = PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION.replaceAll('~', '~0').replaceAll('/', '~1');
          for (const [depName, guard] of Object.entries(stoppedWorkloadsGuard)) {
            const liveDep = readExistingDeployment(exec, context, root, depName);
            if (liveDep?.metadata?.uid === guard.uid &&
                liveDep.metadata.resourceVersion &&
                liveDep.metadata.annotations?.[PROJECTS_CONFIG_RESTORE_REPLICAS_ANNOTATION] === guard.restoreReplicas) {
              const clearPatch = [
                { op: 'test', path: '/metadata/uid', value: guard.uid },
                { op: 'test', path: '/metadata/resourceVersion', value: liveDep.metadata.resourceVersion },
                { op: 'test', path: `/metadata/annotations/${escapedKey}`, value: guard.restoreReplicas },
                { op: 'remove', path: `/metadata/annotations/${escapedKey}` },
              ];
              fenceFinalHandoff();
              kubectl(exec, context, ['patch', `deployment/${depName}`, '--type=json',
                '--patch', JSON.stringify(clearPatch)], root,
                `Could not clear the ${depName} cutover recovery marker`);
            }
          }
        }
        for (const jobKey of ['environment', 'orchestrator', 'events-and-sessions']) {
          const jobName = ownerUpgradeReceipt?.ownerUpgrade?.retainedJobs?.[jobKey];
          if (jobName) {
            exec('kubectl', [
              'delete', 'job', jobName, '--namespace', NAMESPACE, '--context', context,
              '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
            ], { cwd: root, check: false });
          }
        }
      }
      if (egressMode === 'canonical') {
        log('Control plane is ready with canonical egress restrictions and policy pending. ' +
          'Workload starts remain closed until Step 4 Gateway routing is verified and the policy owner commits ' +
          `policyId="${approvedPreflight.policyPin.policyId}" revision=1 on this target.`);
      }
      return {
        context,
        namespace: NAMESPACE,
        deployments,
        images: Object.fromEntries(digests),
        ...(ownerUpgradeReceipt ? { coreOwnerUpgrade: true, ownerUpgradeReceipt } : {}),
        ...(egressMode === 'canonical' ? {
          egressMode: 'canonical',
          executed: true,
          modelHosts,
          canonicalPin,
        } : {}),
      };
    } finally {
      writeFileSync(kustomizationPath, originalKustomization);
    }
  } catch (error) {
    deploymentError = error;
    throw error;
  } finally {
    if (deploymentError && options.coreOwnerUpgrade && leaseState && !retainLeaseOnExit &&
        !ownerFinalCommitted) {
      try {
        yieldSettledOwnerLease(exec, context, root, leaseState, ownerUpgradeReceipt, now);
      } catch {
        // Preserve the original deployment error and timeout when handoff evidence is uncertain.
      }
    } else if (leaseState && !retainLeaseOnExit && (leaseState.ownsLease || ownerFinalCommitted)) {
      await releaseMaintenanceLease(exec, context, root, leaseState.runId, overrides.deleteMaintenanceLease);
    }
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url))) {
  try {
    await deployKustomize(parseDeployKustomizeArgs(process.argv.slice(2)));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
