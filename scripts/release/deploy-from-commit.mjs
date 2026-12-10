#!/usr/bin/env node
import { randomUUID } from 'node:crypto';
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { IMAGE_REPOSITORIES } from './image-repositories.mjs';
import { DEFAULT_REGISTRY, parseRegistryTarget, verifyServiceRegistryImage } from './registry.mjs';
import {
  assertTargetContext,
  buildProjectsConfigMigrationJob,
  deleteKubernetesResourceWithPreconditions,
  isMaintenanceRunSettled,
  sourceSupportsConsumeGuard,
  sourceSupportsPairAVerifier,
  verifyRuntimePolicyReadClusterInputs,
} from './deploy-kustomize.mjs';
import { resolveActiveAgentHostConfigMap } from './immutable-runtime-config-maps.mjs';
import { targetValuePairs } from './target-values.mjs';
import { hasHostRequestKeys } from './provider-host-request-overlay.mjs';
import { hasBrokerRemovalEnv, hasProjectsRemovalKeys } from './provider-removal-overlay.mjs';
import { hasAgentHostMtlsConfig } from './agenthost-mtls-overlay.mjs';
import {
  hasRuntimePolicyReadKeys,
  parseRuntimePolicyReadOverlay,
  requireFirstEnablementRuntimePolicyReadImages,
} from './runtime-policy-read-overlay.mjs';
import {
  EVENTS_RATE_CARD_KEYS,
  hasRateCardKeys,
  PROJECTS_RATE_CARD_KEYS,
} from './provider-rate-card-overlay.mjs';
import { parseFailedSuccessorReceipt } from '../azure/lib/db-maintenance.mjs';
import { run } from '../azure/lib/exec.mjs';
import { installTarget } from '../azure/lib/targets.mjs';

const SHA = /^[a-f0-9]{40}$/;
const DIGEST = /^sha256:[a-f0-9]{64}$/;
const GUID_PATTERN = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

export const DEPLOY_FROM_COMMIT_USAGE =
  'Usage: npm run azure:deploy-from-commit -- <full-lowercase-40-character-commit-sha> ' +
  '[--registry <registry>] [--resource-group <name>] [--projects-config-only] [--model-bindings <file.json>] ' +
  '[--remove-model-binding <reference>]... [--provider-host-request <file.json>] ' +
  '[--provider-rate-card <file.json>] [--provider-removal <file.json>] [--agenthost-mtls <file.json>] [--runtime-policy-read <file.json>] [--egress-mode <legacy|canonical>] ' +
  '[--canonical-preflight <file.json>] [--agenthost-egress-audit <mode>] ' +
  '[--log-analytics-workspace-id <customer-id>] [--core-owner-upgrade] ' +
  '[--resume-core-owner-upgrade | --resume-core-owner-upgrade-from <original-full-sha>] ' +
  '[--replace-failed-successor <maintenance-receipt-path>] (--execute|--dry-run)\n' +
  'Audit mode: off, allowed, or denied. Default: allowed (off for --projects-config-only).';

function fail(message) {
  throw new Error(`Commit deployment: ${message}`);
}

export function parseDeployFromCommitArgs(argv) {
  if (!SHA.test(argv[0] ?? '')) {
    fail(DEPLOY_FROM_COMMIT_USAGE);
  }
  let registry = DEFAULT_REGISTRY;
  let hasRegistry = false;
  let execute = false;
  let dryRun = false;
  let coreOwnerUpgrade = false;
  let resumeCoreOwnerUpgrade = false;
  let resumeCoreOwnerUpgradeFrom;
  let replaceFailedSuccessor;
  let modelBindings;
  let providerHostRequest;
  let providerRateCard;
  let providerRemoval;
  let agentHostMtls;
  let runtimePolicyRead;
  let resourceGroup;
  let agentHostEgressAudit;
  let logAnalyticsWorkspaceId;
  let hasAgentHostEgressAudit = false;
  let projectsConfigOnly = false;
  let egressMode = 'legacy';
  let hasEgressMode = false;
  let canonicalPreflight;
  const removeModelBindings = [];
  for (let index = 1; index < argv.length; index += 1) {
    if (argv[index] === '--execute') {
      if (execute) fail(DEPLOY_FROM_COMMIT_USAGE);
      execute = true;
    } else if (argv[index] === '--dry-run') {
      if (dryRun) fail(DEPLOY_FROM_COMMIT_USAGE);
      dryRun = true;
    } else if (argv[index] === '--core-owner-upgrade') {
      if (coreOwnerUpgrade) fail(DEPLOY_FROM_COMMIT_USAGE);
      coreOwnerUpgrade = true;
    } else if (argv[index] === '--resume-core-owner-upgrade') {
      if (resumeCoreOwnerUpgrade) fail(DEPLOY_FROM_COMMIT_USAGE);
      resumeCoreOwnerUpgrade = true;
    } else if (argv[index] === '--resume-core-owner-upgrade-from') {
      const value = argv[index + 1];
      if (resumeCoreOwnerUpgradeFrom !== undefined || !SHA.test(value ?? '')) {
        fail(DEPLOY_FROM_COMMIT_USAGE);
      }
      resumeCoreOwnerUpgradeFrom = value;
      index += 1;
    } else if (argv[index] === '--replace-failed-successor') {
      const value = argv[index + 1];
      if (replaceFailedSuccessor !== undefined || value === undefined || value.startsWith('--')) {
        fail(DEPLOY_FROM_COMMIT_USAGE);
      }
      replaceFailedSuccessor = path.resolve(value);
      index += 1;
    } else if (argv[index] === '--projects-config-only') {
      if (projectsConfigOnly) fail(DEPLOY_FROM_COMMIT_USAGE);
      projectsConfigOnly = true;
    } else if (argv[index] === '--registry') {
      if (hasRegistry || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      hasRegistry = true;
      registry = argv[++index];
      try {
        parseRegistryTarget(registry);
      } catch {
        fail('registry must be ghcr.io/sabbour or an Azure Container Registry login server.');
      }
    } else if (argv[index] === '--resource-group') {
      if (resourceGroup !== undefined || !installTarget(argv[index + 1])) fail(DEPLOY_FROM_COMMIT_USAGE);
      resourceGroup = argv[++index];
    } else if (argv[index] === '--model-bindings') {
      if (modelBindings !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      modelBindings = path.resolve(argv[++index]);
    } else if (argv[index] === '--provider-host-request') {
      if (providerHostRequest !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      providerHostRequest = path.resolve(argv[++index]);
    } else if (argv[index] === '--provider-rate-card') {
      if (providerRateCard !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      providerRateCard = path.resolve(argv[++index]);
    } else if (argv[index] === '--provider-removal') {
      if (providerRemoval !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      providerRemoval = path.resolve(argv[++index]);
    } else if (argv[index] === '--agenthost-mtls') {
      if (agentHostMtls !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      agentHostMtls = path.resolve(argv[++index]);
    } else if (argv[index] === '--runtime-policy-read') {
      if (runtimePolicyRead !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      runtimePolicyRead = path.resolve(argv[++index]);
    } else if (argv[index] === '--remove-model-binding') {
      const reference = argv[index + 1];
      if (reference === undefined || reference.startsWith('--') ||
          removeModelBindings.includes(reference)) fail(DEPLOY_FROM_COMMIT_USAGE);
      removeModelBindings.push(reference);
      index += 1;
    } else if (argv[index] === '--egress-mode') {
      if (hasEgressMode) fail('--egress-mode may be specified only once.');
      hasEgressMode = true;
      egressMode = argv[++index];
      if (!['legacy', 'canonical'].includes(egressMode)) {
        fail('--egress-mode must be legacy or canonical.');
      }
    } else if (argv[index] === '--canonical-preflight') {
      if (canonicalPreflight !== undefined || argv[index + 1] === undefined ||
          argv[index + 1].startsWith('--')) fail(DEPLOY_FROM_COMMIT_USAGE);
      canonicalPreflight = path.resolve(argv[++index]);
    } else if (argv[index] === '--agenthost-egress-audit') {
      if (hasAgentHostEgressAudit) fail('AgentHost egress audit can be specified only once.');
      const mode = argv[index + 1];
      if (!['off', 'allowed', 'denied'].includes(mode)) {
        fail('AgentHost egress audit must be off, allowed, or denied.');
      }
      agentHostEgressAudit = mode;
      hasAgentHostEgressAudit = true;
      index += 1;
    } else if (argv[index] === '--log-analytics-workspace-id') {
      const value = argv[index + 1];
      if (logAnalyticsWorkspaceId !== undefined || !GUID_PATTERN.test(value ?? '')) {
        fail('Log Analytics workspace customer ID must be one GUID.');
      }
      logAnalyticsWorkspaceId = value;
      index += 1;
    } else fail(DEPLOY_FROM_COMMIT_USAGE);
  }
  if (execute === dryRun) fail(DEPLOY_FROM_COMMIT_USAGE);
  if (dryRun && !coreOwnerUpgrade) {
    fail('--dry-run is available only with --core-owner-upgrade.');
  }
  if (coreOwnerUpgrade && projectsConfigOnly) {
    fail('--core-owner-upgrade cannot be used with --projects-config-only.');
  }
  if (resumeCoreOwnerUpgrade && !coreOwnerUpgrade) {
    fail('--resume-core-owner-upgrade requires --core-owner-upgrade.');
  }
  if (resumeCoreOwnerUpgradeFrom !== undefined && !coreOwnerUpgrade) {
    fail('--resume-core-owner-upgrade-from requires --core-owner-upgrade.');
  }
  if (resumeCoreOwnerUpgradeFrom !== undefined && resumeCoreOwnerUpgrade) {
    fail('--resume-core-owner-upgrade-from cannot be used with --resume-core-owner-upgrade.');
  }
  if (replaceFailedSuccessor !== undefined && resumeCoreOwnerUpgradeFrom === undefined) {
    fail('--replace-failed-successor requires --resume-core-owner-upgrade-from.');
  }
  if (egressMode === 'canonical' && projectsConfigOnly) {
    fail('--projects-config-only cannot be used with --egress-mode canonical.');
  }
  if (egressMode === 'canonical' && removeModelBindings.length) {
    fail('--remove-model-binding cannot be used with --egress-mode canonical.');
  }
  if (canonicalPreflight !== undefined && egressMode !== 'canonical') {
    fail('--canonical-preflight requires --egress-mode canonical.');
  }
  if (egressMode === 'canonical' && canonicalPreflight === undefined) {
    fail('--canonical-preflight is required when --egress-mode canonical is used.');
  }
  return {
    sourceSha: argv[0],
    ...(dryRun ? { dryRun: true } : {}),
    ...(coreOwnerUpgrade ? { coreOwnerUpgrade: true } : {}),
    ...(resumeCoreOwnerUpgrade ? { resumeCoreOwnerUpgrade: true } : {}),
    ...(resumeCoreOwnerUpgradeFrom === undefined ? {} : { resumeCoreOwnerUpgradeFrom }),
    ...(replaceFailedSuccessor === undefined ? {} : { replaceFailedSuccessor }),
    ...(registry === DEFAULT_REGISTRY ? {} : { registry }),
    ...(modelBindings === undefined ? {} : { modelBindings }),
    ...(providerHostRequest === undefined ? {} : { providerHostRequest }),
    ...(providerRateCard === undefined ? {} : { providerRateCard }),
    ...(providerRemoval === undefined ? {} : { providerRemoval }),
    ...(agentHostMtls === undefined ? {} : { agentHostMtls }),
    ...(runtimePolicyRead === undefined ? {} : { runtimePolicyRead }),
    ...(removeModelBindings.length ? { removeModelBindings } : {}),
    ...(agentHostEgressAudit === undefined ? {} : { agentHostEgressAudit }),
    ...(logAnalyticsWorkspaceId === undefined ? {} : { logAnalyticsWorkspaceId }),
    ...(projectsConfigOnly ? { projectsConfigOnly: true } : {}),
    ...(egressMode === 'canonical' ? { egressMode: 'canonical', canonicalPreflight } : {}),
    ...(resourceGroup === undefined || resourceGroup === 'agentweaver' ? {} : { resourceGroup }),
  };
}

function command(exec, name, args, cwd, action, settings = {}) {
  const result = exec(name, args, { cwd, check: false, ...settings });
  if (result.status !== 0) {
    fail(`${action}: ${(result.stderr || result.stdout || `exit ${result.status}`).trim()}`);
  }
  return result;
}

function requireLiveProviderHostRequestDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha) {
  assertTargetContext(exec, context, worktreePath, resourceGroup ?? 'agentweaver');
  for (const [name, prefix] of [
    ['projects-config-runtime-config', 'ProjectsConfig__ProviderHostRequest__'],
    ['environment-runtime-config', 'Environment__ProviderHostRequest__'],
  ]) {
    const read = command(
      exec,
      'kubectl',
      [
        'get', 'configmap', name, '--ignore-not-found=true', '--output=json',
        '--context', context, '--namespace', 'agentweaver',
      ],
      worktreePath,
      `Could not read ConfigMap/${name}`);
    if (!read.stdout.trim()) continue;
    let configMap;
    try {
      configMap = JSON.parse(read.stdout);
    } catch {
      fail(`Kubernetes returned invalid JSON for ConfigMap/${name}.`);
    }
    if (hasHostRequestKeys(configMap, prefix)) {
      fail(
        `The live cluster has the private provider host-request channel enabled, and source ${sourceSha} ` +
        'predates provider host-request support; select a newer source commit.');
    }
  }
}

function requireLiveProviderRateCardDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha) {
  assertTargetContext(exec, context, worktreePath, resourceGroup ?? 'agentweaver');
  for (const [name, keys] of [
    ['projects-config-runtime-config', PROJECTS_RATE_CARD_KEYS],
    ['events-and-sessions-runtime-config', EVENTS_RATE_CARD_KEYS],
  ]) {
    const read = command(
      exec,
      'kubectl',
      [
        'get', 'configmap', name, '--ignore-not-found=true', '--output=json',
        '--context', context, '--namespace', 'agentweaver',
      ],
      worktreePath,
      `Could not read ConfigMap/${name}`);
    if (!read.stdout.trim()) continue;
    let configMap;
    try {
      configMap = JSON.parse(read.stdout);
    } catch {
      fail(`Kubernetes returned invalid JSON for ConfigMap/${name}.`);
    }
    if (hasRateCardKeys(configMap, keys)) {
      fail(
        `The live cluster has private Projects-to-Events rate-card wiring enabled, and source ${sourceSha} ` +
        'predates provider rate-card support; select a newer source commit.');
    }
  }
}

const NAMESPACE = 'agentweaver';
const MAINTENANCE_LEASE_NAME = 'p1-db-maintenance-lock';
const MAINTENANCE_STATE_NAME = 'p1-db-maintenance-state';
const MAINTENANCE_RUN_LABEL = 'agentweaver.io/db-maintenance-run';

function acquireMaintenanceLease(exec, context, root, runId, now = () => new Date()) {
  const existing = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { cwd: root, check: false });
  if (existing.status === 0) {
    const lease = JSON.parse(existing.stdout || '{}');
    fail(`database maintenance lock is held by ${lease.spec?.holderIdentity ?? 'an unknown run'}.`);
  }
  if (!/NotFound/i.test(existing.stderr ?? '')) {
    fail(`could not inspect ${MAINTENANCE_LEASE_NAME}: ${existing.stderr || existing.stdout || 'kubectl error'}`);
  }
  command(exec, 'kubectl', ['create', '--namespace', NAMESPACE, '--context', context, '--filename', '-'], root,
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
          acquireTime: now().toISOString().replace(/\.\d+Z$/, '.000000Z'),
        },
      }),
    });
}

async function releaseMaintenanceLease(
  exec, context, root, runId, deleteLease = deleteKubernetesResourceWithPreconditions,
  settlementOptions = {},
) {
  if (!isMaintenanceRunSettled(exec, { context, root, runId, ...settlementOptions })) {
    fail(`cannot release ${MAINTENANCE_LEASE_NAME} for ${runId} while its Job or Pods remain active or unknown; ` +
      `settle them and run npm run db:maintenance:projects-config -- --release-lock ${runId}.`);
  }
  const leaseRes = exec('kubectl', [
    'get', 'lease', MAINTENANCE_LEASE_NAME, '--namespace', NAMESPACE, '--context', context, '--output=json',
  ], { cwd: root, check: false });
  if (leaseRes.status !== 0) {
    fail(`could not read ${MAINTENANCE_LEASE_NAME} before release.`);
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
    fail(`Could not release ${MAINTENANCE_LEASE_NAME}: ${error.message}`);
  }
}

async function verifyLiveExactPairA(
  exec, context, root, registry, resourceGroup, verifyImage, fetchImpl, registryOptions, runId,
  onRetainLease = () => {},
) {
  let verifierImage;
  const depRes = exec('kubectl', [
    'get', 'deployment', 'projects-config', '--namespace', NAMESPACE, '--context', context,
    '--ignore-not-found=true', '--output=json',
  ], { cwd: root, check: false });
  if (depRes.status === 0 && depRes.stdout?.trim()) {
    try {
      const dep = JSON.parse(depRes.stdout);
      const liveImage = dep.spec?.template?.spec?.containers?.[0]?.image;
      if (typeof liveImage === 'string' && liveImage.includes('@sha256:')) {
        const verified = await verifyImage(liveImage, fetchImpl, undefined, registryOptions);
        if (verified && sourceSupportsPairAVerifier(exec, root, verified.sourceSha, verified.sourceTree)) {
          verifierImage = liveImage;
        }
      }
    } catch {
      verifierImage = undefined;
    }
  }
  if (!verifierImage) {
    const v1HeadRes = exec('git', ['rev-parse', '--verify', 'refs/remotes/origin/v1'], { cwd: root, check: false });
    const v1TreeRes = exec('git', ['rev-parse', '--verify', 'refs/remotes/origin/v1^{tree}'], { cwd: root, check: false });
    if (v1HeadRes.status === 0 && v1TreeRes.status === 0) {
      const v1Sha = v1HeadRes.stdout.trim();
      const v1Tree = v1TreeRes.stdout.trim();
      if (sourceSupportsPairAVerifier(exec, root, v1Sha, v1Tree)) {
        const tag = `${registry}/agentweaver.projects.config:sha-${v1Sha}`;
        const inspected = exec('docker', [
          'buildx', 'imagetools', 'inspect', tag, '--format', '{{.Manifest.Digest}}',
        ], { cwd: root, check: false });
        const digest = inspected.status === 0 ? inspected.stdout.trim() : '';
        if (DIGEST.test(digest)) {
          const candidate = `${registry}/agentweaver.projects.config@${digest}`;
          try {
            const verified = await verifyImage(candidate, fetchImpl, undefined, registryOptions);
            if (verified?.sourceSha === v1Sha && verified?.sourceTree === v1Tree) {
              verifierImage = candidate;
            }
          } catch {
            verifierImage = undefined;
          }
        }
      }
    }
  }
  if (!verifierImage) return false;
  const jobName = `projects-config-paira-${runId}`;
  const pairs = targetValuePairs(root, resourceGroup);
  const jobSpec = buildProjectsConfigMigrationJob(
    root, exec, context, undefined, undefined, resourceGroup, pairs,
    jobName,
    ['dotnet', 'Agentweaver.Projects.Config.dll', '--verify-projects-config-pair-a'],
    runId,
    verifierImage,
  );
  delete jobSpec.spec.template.spec.containers[0].args;
  let passed = false;
  let verifierError;
  try {
    command(exec, 'kubectl', ['create', '--namespace', NAMESPACE, '--context', context, '--filename', '-'], root,
      'Could not create Pair A verification Job', { input: JSON.stringify(jobSpec) });
    const waitRes = exec('kubectl', [
      'wait', '--for=condition=complete', `job/${jobName}`, '--namespace', NAMESPACE,
      '--context', context, '--timeout=120s',
    ], { cwd: root, check: false });
    if (waitRes.status === 0) {
      const logsRes = exec('kubectl', [
        'logs', `job/${jobName}`, '--namespace', NAMESPACE, '--context', context, '--tail=10',
      ], { cwd: root, check: false });
      passed = logsRes.status === 0 && logsRes.stdout.includes('PROJECTS_CONFIG_EXACT_PAIR_A');
    }
  } catch (error) {
    verifierError = error;
  } finally {
    const deleted = exec('kubectl', [
      'delete', 'job', jobName, '--namespace', NAMESPACE, '--context', context,
      '--cascade=foreground', '--ignore-not-found', '--wait=true', '--timeout=120s',
    ], { cwd: root, check: false });
    if (deleted.status !== 0 || !isMaintenanceRunSettled(exec, { context, root, runId })) {
      onRetainLease();
      const cleanupError = new Error(
        `Commit deployment: could not clean up Pair A verification Job ${jobName}; ` +
        `retaining ${MAINTENANCE_LEASE_NAME} for ${runId}.`,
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

function requireLiveProviderRemovalDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha) {
  assertTargetContext(exec, context, worktreePath, resourceGroup ?? 'agentweaver');
  const projectsRead = command(
    exec,
    'kubectl',
    [
      'get', 'configmap', 'projects-config-runtime-config', '--ignore-not-found=true', '--output=json',
      '--context', context, '--namespace', 'agentweaver',
    ],
    worktreePath,
    'Could not read ConfigMap/projects-config-runtime-config');
  if (projectsRead.stdout.trim()) {
    let configMap;
    try {
      configMap = JSON.parse(projectsRead.stdout);
    } catch {
      fail('Kubernetes returned invalid JSON for ConfigMap/projects-config-runtime-config.');
    }
    if (hasProjectsRemovalKeys(configMap)) {
      fail(
        `The live cluster has provider removal enabled, and source ${sourceSha} ` +
        'predates provider removal overlay support; select a newer source commit.');
    }
  }
  const brokerRead = command(
    exec,
    'kubectl',
    [
      'get', 'deployment', 'identity-broker', '--ignore-not-found=true', '--output=json',
      '--context', context, '--namespace', 'agentweaver',
    ],
    worktreePath,
    'Could not read Deployment/identity-broker');
  if (brokerRead.stdout.trim()) {
    let deployment;
    try {
      deployment = JSON.parse(brokerRead.stdout);
    } catch {
      fail('Kubernetes returned invalid JSON for Deployment/identity-broker.');
    }
    if (hasBrokerRemovalEnv(deployment)) {
      fail(
        `The live cluster has provider removal enabled, and source ${sourceSha} ` +
        'predates provider removal overlay support; select a newer source commit.');
    }
  }
}

function readOptionalClusterResource(exec, context, worktreePath, kind, name) {
  const read = command(
    exec,
    'kubectl',
    [
      'get', kind, name, '--ignore-not-found=true', '--output=json',
      '--context', context, '--namespace', 'agentweaver',
    ],
    worktreePath,
    `Could not read ${kind}/${name}`);
  if (!read.stdout.trim()) return undefined;
  try {
    return JSON.parse(read.stdout);
  } catch {
    fail(`Kubernetes returned invalid JSON for ${kind}/${name}.`);
  }
}

function requireLiveAgentHostMtlsDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha) {
  assertTargetContext(exec, context, worktreePath, resourceGroup ?? 'agentweaver');
  const liveEnvironmentDeployment = readOptionalClusterResource(exec, context, worktreePath, 'deployment', 'environment');
  const liveEnvironmentConfig = readOptionalClusterResource(exec, context, worktreePath, 'configmap', 'environment-runtime-config');
  const activeAgentHostMap = resolveActiveAgentHostConfigMap({
    exec,
    context,
    root: worktreePath,
    namespace: 'agentweaver',
    liveEnvironmentDeployment,
    liveEnvironmentConfig,
    fail,
  });
  const mapsToCheck = [
    ...(activeAgentHostMap ? [[activeAgentHostMap.metadata.name, activeAgentHostMap]] : []),
    ...['environment-runtime-config', 'orchestrator-runtime-config', 'gateway-runtime-config']
      .map(name => [name, name === 'environment-runtime-config'
        ? liveEnvironmentConfig
        : readOptionalClusterResource(exec, context, worktreePath, 'configmap', name)]),
  ];
  for (const [name, configMap] of mapsToCheck) {
    if (!configMap) continue;
    if (hasAgentHostMtlsConfig(configMap)) {
      fail(
        `The live cluster has AgentHost mTLS enabled, and source ${sourceSha} ` +
        'predates AgentHost mTLS overlay support; select a newer source commit.');
    }
  }
}

function requireLiveRuntimePolicyReadDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha) {
  assertTargetContext(exec, context, worktreePath, resourceGroup ?? 'agentweaver');
  for (const [name, prefix] of [
    ['projects-config-runtime-config', 'ProjectsConfig__RuntimePolicyRead__'],
    ['orchestrator-runtime-config', 'Orchestrator__RuntimePolicyRead__'],
  ]) {
    const read = command(
      exec,
      'kubectl',
      [
        'get', 'configmap', name, '--ignore-not-found=true', '--output=json',
        '--context', context, '--namespace', 'agentweaver',
      ],
      worktreePath,
      `Could not read ConfigMap/${name}`);
    if (!read.stdout.trim()) continue;
    let configMap;
    try {
      configMap = JSON.parse(read.stdout);
    } catch {
      fail(`Kubernetes returned invalid JSON for ConfigMap/${name}.`);
    }
    if (hasRuntimePolicyReadKeys(configMap, prefix)) {
      fail(`source ${sourceSha} predates the Kustomize RuntimePolicyRead option while live ConfigMap/${name} enables RuntimePolicyRead; select a newer source commit.`);
    }
  }
}

export async function deployFromCommit({
  sourceSha, registry = DEFAULT_REGISTRY, modelBindings, removeModelBindings, providerHostRequest,
  providerRateCard, providerRemoval, agentHostMtls, runtimePolicyRead, resourceGroup, agentHostEgressAudit, projectsConfigOnly = false,
  logAnalyticsWorkspaceId, egressMode = 'legacy', canonicalPreflight,
  coreOwnerUpgrade = false, resumeCoreOwnerUpgrade = false, resumeCoreOwnerUpgradeFrom, replaceFailedSuccessor,
  dryRun = false,
}, overrides = {}) {
  if (!SHA.test(sourceSha ?? '')) fail('source SHA must be a lowercase full 40-character commit SHA.');
  if (resumeCoreOwnerUpgradeFrom !== undefined) {
    if (!SHA.test(resumeCoreOwnerUpgradeFrom)) {
      fail('original commit SHA must be a lowercase full 40-character commit SHA.');
    }
    if (!coreOwnerUpgrade) fail('--resume-core-owner-upgrade-from requires --core-owner-upgrade.');
    if (resumeCoreOwnerUpgrade) {
      fail('--resume-core-owner-upgrade-from cannot be used with --resume-core-owner-upgrade.');
    }
    if (resumeCoreOwnerUpgradeFrom === sourceSha) {
      fail('--resume-core-owner-upgrade-from requires a successor commit different from the original commit; ' +
        'use --resume-core-owner-upgrade for the same commit.');
    }
  } else if (replaceFailedSuccessor !== undefined) {
    fail('--replace-failed-successor requires --resume-core-owner-upgrade-from.');
  }
  const replaceFailedSuccessorPath = replaceFailedSuccessor === undefined
    ? undefined
    : path.resolve(replaceFailedSuccessor);
  if (replaceFailedSuccessorPath !== undefined && !existsSync(replaceFailedSuccessorPath)) {
    fail(`failed successor maintenance receipt file does not exist: ${replaceFailedSuccessorPath}`);
  }
  const failedSuccessorReceipt = replaceFailedSuccessorPath === undefined
    ? undefined
    : parseFailedSuccessorReceipt(readFileSync(replaceFailedSuccessorPath, 'utf8'));
  if (!['legacy', 'canonical'].includes(egressMode)) fail('--egress-mode must be legacy or canonical.');
  if (egressMode === 'canonical' && projectsConfigOnly) {
    fail('--projects-config-only cannot be used with --egress-mode canonical.');
  }
  if (egressMode === 'canonical' && removeModelBindings?.length) {
    fail('--remove-model-binding cannot be used with --egress-mode canonical.');
  }
  if (canonicalPreflight !== undefined && egressMode !== 'canonical') {
    fail('--canonical-preflight requires --egress-mode canonical.');
  }
  if (egressMode === 'canonical' && !canonicalPreflight) {
    fail('--canonical-preflight is required when --egress-mode canonical is used.');
  }
  const auditMode = agentHostEgressAudit ?? (projectsConfigOnly ? 'off' : 'allowed');
  try {
    parseRegistryTarget(registry);
  } catch {
    fail('registry must be ghcr.io/sabbour or an Azure Container Registry login server.');
  }
  if (!['off', 'allowed', 'denied'].includes(auditMode)) {
    fail('AgentHost egress audit must be off, allowed, or denied.');
  }
  if (auditMode !== 'off' && !GUID_PATTERN.test(logAnalyticsWorkspaceId ?? '')) {
    fail('--log-analytics-workspace-id is required when AgentHost egress audit is enabled.');
  }
  if (coreOwnerUpgrade && registry !== DEFAULT_REGISTRY) {
    fail('core owner upgrade currently supports only the default GHCR registry.');
  }

  const root = path.resolve(overrides.root ?? process.cwd());
  const modelOptions = {
    ...(modelBindings === undefined ? {} : { modelBindings: path.resolve(modelBindings) }),
    ...(removeModelBindings?.length ? { removeModelBindings } : {}),
  };
  const hostRequestOptions = {
    ...(providerHostRequest === undefined ? {} : { providerHostRequest: path.resolve(providerHostRequest) }),
  };
  const rateCardOptions = {
    ...(providerRateCard === undefined ? {} : { providerRateCard: path.resolve(providerRateCard) }),
  };
  const removalOptions = {
    ...(providerRemoval === undefined ? {} : { providerRemoval: path.resolve(providerRemoval) }),
  };
  const agentHostMtlsOptions = {
    ...(agentHostMtls === undefined ? {} : { agentHostMtls: path.resolve(agentHostMtls) }),
  };
  const runtimePolicyReadOptions = {
    ...(runtimePolicyRead === undefined ? {} : { runtimePolicyRead: path.resolve(runtimePolicyRead) }),
  };
  if (modelOptions.modelBindings !== undefined && !existsSync(modelOptions.modelBindings)) {
    fail(`model bindings file does not exist: ${modelOptions.modelBindings}`);
  }
  if (runtimePolicyReadOptions.runtimePolicyRead !== undefined && !existsSync(runtimePolicyReadOptions.runtimePolicyRead)) {
    fail(`RuntimePolicyRead file does not exist: ${runtimePolicyReadOptions.runtimePolicyRead}`);
  }
  if (hostRequestOptions.providerHostRequest !== undefined && !existsSync(hostRequestOptions.providerHostRequest)) {
    fail(`provider host-request file does not exist: ${hostRequestOptions.providerHostRequest}`);
  }
  if (rateCardOptions.providerRateCard !== undefined && !existsSync(rateCardOptions.providerRateCard)) {
    fail(`provider rate-card file does not exist: ${rateCardOptions.providerRateCard}`);
  }
  if (removalOptions.providerRemoval !== undefined && !existsSync(removalOptions.providerRemoval)) {
    fail(`provider removal file does not exist: ${removalOptions.providerRemoval}`);
  }
  if (agentHostMtlsOptions.agentHostMtls !== undefined && !existsSync(agentHostMtlsOptions.agentHostMtls)) {
    fail(`AgentHost mTLS file does not exist: ${agentHostMtlsOptions.agentHostMtls}`);
  }
  const exec = overrides.exec ?? run;
  const verifyImage = overrides.verifyImage ?? verifyServiceRegistryImage;
  const fetchImpl = overrides.fetchImpl ?? globalThis.fetch;
  const worktreePath = overrides.worktreePath ??
    path.join(path.dirname(root), `.agentweaver-deploy-from-commit-${randomUUID()}`);
  if (existsSync(worktreePath)) fail(`temporary worktree path already exists: ${worktreePath}`);
  const originalWorktreePath = resumeCoreOwnerUpgradeFrom
    ? (overrides.originalWorktreePath ??
      path.join(path.dirname(root), `.agentweaver-deploy-from-commit-orig-${randomUUID()}`))
    : undefined;
  if (originalWorktreePath && existsSync(originalWorktreePath)) {
    fail(`temporary original worktree path already exists: ${originalWorktreePath}`);
  }

  command(exec, 'git', [
    'fetch', '--no-tags', 'origin', '+refs/heads/v1:refs/remotes/origin/v1',
  ], root, 'Could not fetch origin/v1');

  const ancestry = exec('git', [
    'merge-base', '--is-ancestor', sourceSha, 'refs/remotes/origin/v1',
  ], { cwd: root, check: false });
  if (ancestry.status !== 0) fail('selected commit must be an ancestor of the current origin/v1.');

  const treeResult = command(exec, 'git', [
    'rev-parse', '--verify', `${sourceSha}^{tree}`,
  ], root, 'Could not read the selected source tree');
  const sourceTree = treeResult.stdout.trim();
  if (!SHA.test(sourceTree)) fail('Git returned an invalid source tree SHA.');

  let originalTree;
  if (resumeCoreOwnerUpgradeFrom) {
    const originalOnV1 = exec('git', [
      'merge-base', '--is-ancestor', resumeCoreOwnerUpgradeFrom, 'refs/remotes/origin/v1',
    ], { cwd: root, check: false });
    if (originalOnV1.status !== 0) fail('original commit must be an ancestor of the current origin/v1.');
    const successorDescends = exec('git', [
      'merge-base', '--is-ancestor', resumeCoreOwnerUpgradeFrom, sourceSha,
    ], { cwd: root, check: false });
    if (successorDescends.status !== 0) {
      fail('selected successor commit must descend from the original commit.');
    }
    const origTreeRes = command(exec, 'git', [
      'rev-parse', '--verify', `${resumeCoreOwnerUpgradeFrom}^{tree}`,
    ], root, 'Could not read the original source tree');
    originalTree = origTreeRes.stdout.trim();
    if (!SHA.test(originalTree)) fail('Git returned an invalid original source tree SHA.');
    if (failedSuccessorReceipt) {
      const failedSha = failedSuccessorReceipt.ownerUpgrade.candidateSha;
      const failedTree = failedSuccessorReceipt.ownerUpgrade.candidateTree;
      if (failedSha === sourceSha) {
        fail('--replace-failed-successor requires a new candidate commit different from the failed successor.');
      }
      if (failedSha === resumeCoreOwnerUpgradeFrom) {
        fail('Failed successor receipt candidateSha cannot equal the original commit.');
      }
      const failedOnV1 = exec('git', [
        'merge-base', '--is-ancestor', failedSha, 'refs/remotes/origin/v1',
      ], { cwd: root, check: false });
      if (failedOnV1.status !== 0) {
        fail('failed successor commit must be an ancestor of the current origin/v1.');
      }
      const newDescendsFromFailed = exec('git', [
        'merge-base', '--is-ancestor', failedSha, sourceSha,
      ], { cwd: root, check: false });
      if (newDescendsFromFailed.status !== 0) {
        fail('selected new candidate commit must descend from the failed successor commit.');
      }
      const failedTreeRes = command(exec, 'git', [
        'rev-parse', '--verify', `${failedSha}^{tree}`,
      ], root, 'Could not read the failed successor source tree');
      if (failedTreeRes.stdout.trim() !== failedTree) {
        fail('Failed successor maintenance receipt candidateTree does not match Git tree.');
      }
    }
  }

  const targetResourceGroup = resourceGroup ?? 'agentweaver';
  const context = command(
    exec,
    'kubectl',
    ['config', 'current-context'],
    root,
    'Could not read the selected kubectl context',
  ).stdout.trim();
  if (!context) fail('No kubectl context is selected.');
  assertTargetContext(exec, context, root, targetResourceGroup);

  const runtimePolicyReadOverlay = runtimePolicyReadOptions.runtimePolicyRead !== undefined
    ? parseRuntimePolicyReadOverlay(readFileSync(runtimePolicyReadOptions.runtimePolicyRead, 'utf8'))
    : undefined;
  if (!overrides.deployModule && !overrides.deployKustomize) {
    const deployerSource = exec('git', ['show', `${sourceSha}:scripts/release/deploy-kustomize.mjs`],
      { cwd: root, check: false });
    const supportsRuntimePolicyRead = deployerSource.status === 0 &&
      deployerSource.stdout.includes('DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION');
    if (runtimePolicyReadOverlay !== undefined) {
      if (!supportsRuntimePolicyRead) {
        fail(`source ${sourceSha} predates the Kustomize RuntimePolicyRead option; select a newer source commit.`);
      }
      const orchProgram = exec('git', [
        'show', `${sourceSha}:services/orchestrator/Agentweaver.Orchestrator/Program.cs`,
      ], { cwd: root, check: false });
      if (orchProgram.status !== 0 ||
          !orchProgram.stdout.includes('RuntimePolicyReadChannelKey') ||
          !orchProgram.stdout.includes('AddLoopbackCrl') ||
          !orchProgram.stdout.includes('AddHostingUrlFallback')) {
        fail(`source ${sourceSha} Orchestrator does not support RuntimePolicyRead with loopback CRL; select a newer source commit.`);
      }
      const projectsEndpoints = exec('git', [
        'cat-file', '-e', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/RuntimePolicyReadEndpoints.cs`,
      ], { cwd: root, check: false });
      const projectsProgram = exec('git', [
        'show', `${sourceSha}:services/projects-config/Agentweaver.Projects.Config/Program.cs`,
      ], { cwd: root, check: false });
      if (projectsEndpoints.status !== 0 ||
          projectsProgram.status !== 0 ||
          !projectsProgram.stdout.includes('AddLoopbackCrl') ||
          !projectsProgram.stdout.includes('AddHostingUrlFallback')) {
        fail(`source ${sourceSha} Projects & Config does not support RuntimePolicyRead with loopback CRL; select a newer source commit.`);
      }
      const readLiveConfigMap = (name) => {
        const res = command(exec, 'kubectl', [
          'get', 'configmap', name, '--namespace', NAMESPACE, '--context', context,
          '--ignore-not-found=true', '--output=json',
        ], root, `Could not read ConfigMap/${name}`);
        return res.stdout?.trim() ? JSON.parse(res.stdout) : undefined;
      };
      requireFirstEnablementRuntimePolicyReadImages(
        runtimePolicyReadOverlay,
        readLiveConfigMap('projects-config-runtime-config'),
        readLiveConfigMap('orchestrator-runtime-config'),
        new Set(projectsConfigOnly ? ['agentweaver.projects.config'] : IMAGE_REPOSITORIES),
      );
      verifyRuntimePolicyReadClusterInputs({
        exec,
        context,
        root,
        runtimePolicyRead: runtimePolicyReadOverlay,
        now: overrides.now,
      });
    } else if (supportsRuntimePolicyRead) {
      const orchProgram = exec('git', [
        'show', `${sourceSha}:services/orchestrator/Agentweaver.Orchestrator/Program.cs`,
      ], { cwd: root, check: false });
      if (orchProgram.status === 0 && orchProgram.stdout.includes('RuntimePolicyReadChannelKey')) {
        fail(`source ${sourceSha} Orchestrator requires --runtime-policy-read <file> with ` +
          'projectsCertificateSha256 and orchestratorCertificateSha256.');
      }
    }
  }

  const repositories = projectsConfigOnly ? ['agentweaver.projects.config'] : IMAGE_REPOSITORIES;
  let preResolvedImages;
  if (runtimePolicyReadOverlay !== undefined && !overrides.deployModule && !overrides.deployKustomize) {
    preResolvedImages = {};
    for (const repository of repositories) {
      const tag = `${registry}/${repository}:sha-${sourceSha}`;
      const inspected = command(exec, 'docker', [
        'buildx', 'imagetools', 'inspect', tag, '--format', '{{.Manifest.Digest}}',
      ], root, `Could not resolve ${tag}`);
      const digest = inspected.stdout.trim();
      if (!DIGEST.test(digest)) fail(`Registry returned an invalid digest for ${tag}.`);

      const verified = await verifyImage(
        `${registry}/${repository}@${digest}`, fetchImpl, undefined, overrides.registryOptions);
      if (verified.sourceSha !== sourceSha || verified.sourceTree !== sourceTree) {
        fail(`Image ${repository} does not match source ${sourceSha} and tree ${sourceTree}.`);
      }
      preResolvedImages[repository] = digest;
    }
  }

  const maintenanceRunId = randomUUID().replaceAll('-', '').slice(0, 12);
  let maintenanceLeaseHeld = false;
  let retainOuterLease = false;
  let usedHistoricalDeployer = false;
  let worktreeAdded = false;
  let worktreeAttempted = false;
  let originalWorktreeAdded = false;
  let originalWorktreeAttempted = false;
  let result;
  let failure;
  try {
    let consumeGuardNeeded = false;
    const commitSupportsConsumeGuard = sourceSupportsConsumeGuard(exec, root, sourceSha, sourceTree);
    if (egressMode !== 'canonical' && !coreOwnerUpgrade) {
      acquireMaintenanceLease(exec, context, root, maintenanceRunId, overrides.now);
      maintenanceLeaseHeld = true;

      const stateRes = exec('kubectl', [
        'get', 'configmap', MAINTENANCE_STATE_NAME, '--namespace', NAMESPACE, '--context', context,
        '--ignore-not-found=true', '--output=json',
      ], { cwd: root, check: false });
      if (stateRes.status !== 0) {
        fail(`could not read ${MAINTENANCE_STATE_NAME}: ${stateRes.stderr || stateRes.stdout || 'kubectl error'}`);
      }
      const stateData = stateRes.stdout?.trim()
        ? (JSON.parse(stateRes.stdout).data ?? {})
        : {};
      const consumeGuardPending = stateData['projectsConfig.consumeGuardPending'] === 'true';
      const consumeGuardRequired = stateData['projectsConfig.consumeGuardRequired'] === 'true';
      consumeGuardNeeded = consumeGuardPending || consumeGuardRequired;
      if (!consumeGuardNeeded && !commitSupportsConsumeGuard) {
        const exactPairA = typeof overrides.verifyExactPairA === 'function'
          ? Boolean(await overrides.verifyExactPairA({ exec, context, root, sourceSha }))
          : await verifyLiveExactPairA(
            exec, context, root, registry, targetResourceGroup,
            verifyImage, fetchImpl, overrides.registryOptions, maintenanceRunId,
            () => { retainOuterLease = true; },
          );
        if (!exactPairA) {
          fail(`source ${sourceSha} lacks AddNativeAcsProjectPolicyBaselineConsumeGuard and exact Pair A could not be verified.`);
        }
      } else if (consumeGuardNeeded && !commitSupportsConsumeGuard) {
        fail(`source ${sourceSha} lacks AddNativeAcsProjectPolicyBaselineConsumeGuard required by ${MAINTENANCE_STATE_NAME}.`);
      }
    }
    if (!overrides.deployModule && (consumeGuardNeeded || commitSupportsConsumeGuard)) {
      const deployerSource = exec('git', ['show', `${sourceSha}:scripts/release/deploy-kustomize.mjs`],
        { cwd: root, check: false });
      if (deployerSource.status !== 0 ||
          !deployerSource.stdout.includes('DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD')) {
        fail(`source ${sourceSha} predates Projects & Config consume-guard deployment support; select a newer source commit.`);
      }
    }

    worktreeAttempted = true;
    command(exec, 'git', [
      'worktree', 'add', '--detach', worktreePath, sourceSha,
    ], root, `Could not create the detached worktree at ${sourceSha}`);
    worktreeAdded = true;

    command(exec, 'npm', ['ci'], worktreePath, 'Locked dependency installation failed');

    const images = preResolvedImages ?? {};
    if (!preResolvedImages) {
      for (const repository of repositories) {
        const tag = `${registry}/${repository}:sha-${sourceSha}`;
        const inspected = command(exec, 'docker', [
          'buildx', 'imagetools', 'inspect', tag, '--format', '{{.Manifest.Digest}}',
        ], worktreePath, `Could not resolve ${tag}`);
        const digest = inspected.stdout.trim();
        if (!DIGEST.test(digest)) fail(`Registry returned an invalid digest for ${tag}.`);

        const verified = await verifyImage(
          `${registry}/${repository}@${digest}`, fetchImpl, undefined, overrides.registryOptions);
        if (verified.sourceSha !== sourceSha || verified.sourceTree !== sourceTree) {
          fail(`Image ${repository} does not match source ${sourceSha} and tree ${sourceTree}.`);
        }
        images[repository] = digest;
      }
    }

    const imageManifest = path.join(worktreePath, `.deploy-from-commit-${randomUUID()}.json`);
    writeFileSync(imageManifest, JSON.stringify({ images }, null, 2), { flag: 'wx' });

    let originalImageManifest;
    if (resumeCoreOwnerUpgradeFrom) {
      originalWorktreeAttempted = true;
      command(exec, 'git', [
        'worktree', 'add', '--detach', originalWorktreePath, resumeCoreOwnerUpgradeFrom,
      ], root, `Could not create the detached original worktree at ${resumeCoreOwnerUpgradeFrom}`);
      originalWorktreeAdded = true;

      const originalImages = {};
      for (const repository of repositories) {
        const tag = `${registry}/${repository}:sha-${resumeCoreOwnerUpgradeFrom}`;
        const inspected = command(exec, 'docker', [
          'buildx', 'imagetools', 'inspect', tag, '--format', '{{.Manifest.Digest}}',
        ], worktreePath, `Could not resolve ${tag}`);
        const digest = inspected.stdout.trim();
        if (!DIGEST.test(digest)) fail(`Registry returned an invalid digest for ${tag}.`);

        const verified = await verifyImage(
          `${registry}/${repository}@${digest}`, fetchImpl, undefined, overrides.registryOptions);
        if (verified.sourceSha !== resumeCoreOwnerUpgradeFrom || verified.sourceTree !== originalTree) {
          fail(`Original image ${repository} does not match original source ${resumeCoreOwnerUpgradeFrom} ` +
            `and tree ${originalTree}.`);
        }
        originalImages[repository] = digest;
      }
      originalImageManifest = path.join(worktreePath, `.deploy-from-commit-orig-${randomUUID()}.json`);
      writeFileSync(originalImageManifest, JSON.stringify({ images: originalImages }, null, 2), { flag: 'wx' });
    }
    const deployModule = overrides.deployModule ?? (overrides.deployKustomize ? undefined : await import(pathToFileURL(
      path.join(coreOwnerUpgrade ? root : worktreePath, 'scripts', 'release', 'deploy-kustomize.mjs'),
    ).href));
    if (registry !== DEFAULT_REGISTRY && deployModule?.DEPLOY_KUSTOMIZE_REGISTRY_OPTION !== true) {
      fail(`source ${sourceSha} predates registry-aware Kustomize deployment; select a newer source commit.`);
    }
    if (logAnalyticsWorkspaceId !== undefined &&
        deployModule?.DEPLOY_KUSTOMIZE_LOG_ANALYTICS_WORKSPACE_OPTION !== true) {
      fail(`source ${sourceSha} predates Log Analytics workspace customer ID deployment support; ` +
        'select a newer source commit.');
    }
    if (Object.keys(modelOptions).length && deployModule?.DEPLOY_KUSTOMIZE_MODEL_BINDINGS_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize model binding options; select a newer source commit.`);
    }
    if (Object.keys(hostRequestOptions).length &&
        deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize provider host-request option; select a newer source commit.`);
    }
    if (Object.keys(rateCardOptions).length &&
        deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize provider rate-card option; select a newer source commit.`);
    }
    if (resourceGroup !== undefined && deployModule?.DEPLOY_KUSTOMIZE_TARGET_OPTION !== true) {
      fail(`source ${sourceSha} predates install target selection; select a newer source commit.`);
    }
    if (auditMode !== 'off' && deployModule?.DEPLOY_KUSTOMIZE_AUDIT_OPTION !== true) {
      fail(`source ${sourceSha} predates AgentHost egress audit support; select a newer source commit.`);
    }
    if (deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_HOST_REQUEST_OPTION !== true) {
      requireLiveProviderHostRequestDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha);
    }
    if (deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_RATE_CARD_OPTION !== true) {
      requireLiveProviderRateCardDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha);
    }
    if (removalOptions.providerRemoval !== undefined &&
        deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize provider removal option; select a newer source commit.`);
    }
    if (deployModule?.DEPLOY_KUSTOMIZE_PROVIDER_REMOVAL_OPTION !== true) {
      requireLiveProviderRemovalDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha);
    }
    if ((consumeGuardNeeded || commitSupportsConsumeGuard) &&
        deployModule?.DEPLOY_KUSTOMIZE_PROJECTS_CONFIG_CONSUME_GUARD !== true) {
      fail(`source ${sourceSha} predates Projects & Config consume-guard deployment support; select a newer source commit.`);
    }
    if (egressMode === 'canonical' &&
        deployModule?.DEPLOY_KUSTOMIZE_CANONICAL_EGRESS_EXECUTE_OPTION !== true) {
      fail(`source ${sourceSha} predates canonical egress fresh-install execution support; select a newer source commit.`);
    }
    if (agentHostMtlsOptions.agentHostMtls !== undefined &&
        deployModule?.DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize AgentHost mTLS option; select a newer source commit.`);
    }
    if (deployModule?.DEPLOY_KUSTOMIZE_AGENTHOST_MTLS_OPTION !== true) {
      requireLiveAgentHostMtlsDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha);
    }
    if (runtimePolicyReadOptions.runtimePolicyRead !== undefined &&
        deployModule?.DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION !== true) {
      fail(`source ${sourceSha} predates the Kustomize RuntimePolicyRead option; select a newer source commit.`);
    }
    if (deployModule?.DEPLOY_KUSTOMIZE_RUNTIME_POLICY_READ_OPTION !== true) {
      requireLiveRuntimePolicyReadDisabledForOlderDeployer(exec, context, worktreePath, resourceGroup, sourceSha);
    }
    const deployKustomize = overrides.deployKustomize ?? deployModule.deployKustomize;
    const supportsContextOverride = deployModule?.DEPLOY_KUSTOMIZE_CONTEXT_OPTION === true;
    usedHistoricalDeployer = !supportsContextOverride;
    let scopedKubeconfigPath;
    let previousKubeconfig;
    let hasPreviousKubeconfig = false;
    if (!supportsContextOverride) {
      const kubeconfigYaml = command(
        exec,
        'kubectl',
        ['config', 'view', '--minify', '--raw', '--context', context],
        root,
        `Could not export scoped kubeconfig for context ${context}`,
      ).stdout;
      if (!kubeconfigYaml.trim()) {
        fail(`Could not export scoped kubeconfig for context ${context}.`);
      }
      scopedKubeconfigPath = path.join(path.dirname(root), `.agentweaver-deploy-kubeconfig-${randomUUID()}`);
      writeFileSync(scopedKubeconfigPath, kubeconfigYaml, { mode: 0o600, flag: 'wx' });
      hasPreviousKubeconfig = Object.hasOwn(process.env, 'KUBECONFIG');
      previousKubeconfig = process.env.KUBECONFIG;
      process.env.KUBECONFIG = scopedKubeconfigPath;
    }
    const ownerUpgradeDependencies = coreOwnerUpgrade && dryRun
      ? { ...(overrides.ownerUpgradeDependencies ?? {}), allowUnmergedOperatorCommit: true }
      : overrides.ownerUpgradeDependencies;
    try {
      result = await deployKustomize(
        { imageManifest, registry, ...modelOptions, ...hostRequestOptions, ...rateCardOptions, ...removalOptions,
          ...agentHostMtlsOptions,
          ...runtimePolicyReadOptions,
          agentHostEgressAudit: auditMode,
          ...(auditMode === 'off' ? {} : { logAnalyticsWorkspaceId }),
          ...(egressMode === 'canonical' ? { egressMode: 'canonical', canonicalPreflight: path.resolve(canonicalPreflight), execute: true } : {}),
          ...(resourceGroup === undefined ? {} : { resourceGroup }),
          ...(coreOwnerUpgrade ? {
            coreOwnerUpgrade: true, resumeCoreOwnerUpgrade,
            ...(resumeCoreOwnerUpgradeFrom ? {
              resumeCoreOwnerUpgradeFrom,
              originalSha: resumeCoreOwnerUpgradeFrom,
              originalTree,
              originalRoot: originalWorktreePath,
              originalImageManifest,
              ...(failedSuccessorReceipt === undefined ? {} : { replaceFailedSuccessor: failedSuccessorReceipt }),
            } : {}),
            candidateSha: sourceSha, candidateTree: sourceTree, execute: !dryRun,
          } : {}) },
        {
          root: worktreePath,
          operatorRoot: root,
          context,
          registryOptions: overrides.registryOptions,
          ...(maintenanceLeaseHeld ? { heldMaintenanceRunId: maintenanceRunId } : {}),
          onRetainLease: () => { retainOuterLease = true; },
          ...(overrides.deleteMaintenanceLease ? { deleteMaintenanceLease: overrides.deleteMaintenanceLease } : {}),
          ...(ownerUpgradeDependencies ? { ownerUpgradeDependencies } : {}),
        });
    } finally {
      if (scopedKubeconfigPath) {
        if (hasPreviousKubeconfig) {
          process.env.KUBECONFIG = previousKubeconfig;
        } else {
          delete process.env.KUBECONFIG;
        }
        rmSync(scopedKubeconfigPath, { force: true });
      }
    }
  } catch (error) {
    failure = error;
  } finally {
    if (maintenanceLeaseHeld) {
      if (retainOuterLease || failure?.retainMaintenanceLease) {
        const retainError = new Error(
          `Commit deployment: retaining ${MAINTENANCE_LEASE_NAME} for ${maintenanceRunId} because its Job or Pods remain active or unknown; ` +
          `settle them and run npm run db:maintenance:projects-config -- --release-lock ${maintenanceRunId}.`,
        );
        failure = failure ? new AggregateError([failure, retainError], `${failure.message}; ${retainError.message}`) : retainError;
      } else {
        try {
          await releaseMaintenanceLease(exec, context, root, maintenanceRunId, overrides.deleteMaintenanceLease, {
            checkUnlabeledMigrationJobs: usedHistoricalDeployer,
          });
        } catch (releaseError) {
          failure = failure ? new AggregateError([failure, releaseError], `${failure.message}; ${releaseError.message}`) : releaseError;
        }
      }
    }
  }

  if (originalWorktreeAdded || (originalWorktreeAttempted && existsSync(originalWorktreePath))) {
    try {
      command(exec, 'git', ['worktree', 'remove', '--force', originalWorktreePath],
        root, `Could not remove temporary original worktree ${originalWorktreePath}`);
    } catch (error) {
      const cleanupError = `Could not remove temporary original worktree "${originalWorktreePath}": ${error.message}`;
      failure = failure ? new Error(`${failure.message}; ${cleanupError}`) : new Error(cleanupError);
    }
  }
  if (worktreeAdded || (worktreeAttempted && existsSync(worktreePath))) {
    try {
      command(exec, 'git', ['worktree', 'remove', '--force', worktreePath],
        root, `Could not remove temporary worktree ${worktreePath}`);
    } catch (error) {
      const cleanupError = `Could not remove temporary worktree "${worktreePath}": ${error.message}`;
      throw new Error(failure ? `${failure.message}; ${cleanupError}` : cleanupError);
    }
  }
  if (failure) throw failure;
  return result;
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url))) {
  try {
    await deployFromCommit(parseDeployFromCommitArgs(process.argv.slice(2)));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
