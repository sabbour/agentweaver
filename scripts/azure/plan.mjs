#!/usr/bin/env node
/**
 * Read-only Azure planning entry point for the deployment configuration.
 * It resolves the clean source and target before requesting Azure's what-if result.
 */
import { parseArgs } from 'node:util';
import { fileURLToPath } from 'node:url';
import { runAz } from './lib/exec.mjs';
import { resolveSource } from './lib/git.mjs';
import { guardAzureTarget } from './lib/guardrails.mjs';
import {
  buildAgentSandboxExtensionCreateArgs,
  resolveAgentSandboxExtensionPolicy,
} from './lib/agent-sandbox-extension.mjs';
import { buildContainerNetworkLogsUpdateArgs, buildDeployArgs, cliConfig, cliOptions } from './deploy.mjs';

// Keep these declarations aligned with the AKS redeploy federation module's default services.
const aksOnlyFederatedCredentials = resourceGroup =>
  ['foundation-probe', 'identity-broker', 'identity-broker-migration'].map(service => ({
    operation: 'createOrUpdate',
    managedIdentityName: `${resourceGroup}-id-${service}`,
    federatedCredentialName: `${service}-workload-identity`,
    subject: `system:serviceaccount:agentweaver:${service}`,
    audiences: ['api://AzureADTokenExchange'],
  }));
// Keep this declaration aligned with infra/bicep/modules/aks-kata-pool.bicep and the kataVmSize default.
const aksOnlyAgentPools = vmSize => [
  {
    operation: 'createOrUpdate',
    name: 'kata',
    mode: 'User',
    osSKU: 'AzureLinux',
    workloadRuntime: 'KataVmIsolation',
    vmSize: vmSize ?? 'Standard_D4s_v5',
    autoscale: { minCount: 1, maxCount: 2 },
    sshAccess: 'Disabled',
  },
];

/** Converts deployment arguments into the non-mutating Azure what-if command form. */
export function buildWhatIfArgs(options) {
  const args = buildDeployArgs(options);
  args[2] = 'what-if';
  args.splice(args.indexOf('--mode'), 2);
  args.splice(args.indexOf('--name'), 2);
  args.push('--no-pretty-print');
  return args;
}

/**
 * Adds nested AKS federation declarations to a successful what-if result.
 * This reports Bicep create-or-update operations without querying existing FIC state.
 */
function addNestedDeploymentChanges(result, source, resourceGroup, auditMode, installAgentSandbox = false) {
  if (result.status !== 0 || (source.scope !== 'aks-only' && !installAgentSandbox)) return result;

  let whatIf;
  try {
    whatIf = JSON.parse(result.stdout);
  } catch {
    throw new Error('Azure what-if returned malformed JSON.');
  }
  if (!whatIf || typeof whatIf !== 'object' || Array.isArray(whatIf)) {
    throw new Error('Azure what-if returned malformed JSON.');
  }
  const postDeploymentChanges = [];
  if (source.scope === 'aks-only') {
    postDeploymentChanges.push({
      operation: 'ACNS ContainerNetworkLogs forwarding update',
      agentHostEgressAudit: auditMode,
      command: ['az', ...buildContainerNetworkLogsUpdateArgs(resourceGroup, auditMode)],
    });
  }
  if (installAgentSandbox) {
    const policy = resolveAgentSandboxExtensionPolicy(resourceGroup);
    postDeploymentChanges.push({
      operation: 'Azure-managed Agent Sandbox extension install',
      extensionName: policy.extensionName,
      extensionType: policy.extensionType,
      kataProfile: policy.kataProfile,
      runtimeClassName: policy.runtimeClassName,
      version: policy.version ?? '>=1.0.7 (service default)',
      autoUpgradeMode: policy.autoUpgradeMode,
      command: ['az', ...buildAgentSandboxExtensionCreateArgs({
        resourceGroup,
        clusterName: `${resourceGroup}-aks`,
        policy,
      })],
    });
  }
  return {
    ...result,
    stdout: JSON.stringify({
      ...whatIf,
      ...(source.scope === 'aks-only' ? {
        nestedDeploymentChanges: {
          note: 'The top-level what-if omits resources in the nested workload-identity federation ' +
            'and Kata node pool deployments. These declarations are create-or-update operations; ' +
            'existing FIC and node pool state was not queried.',
          federatedIdentityCredentials: aksOnlyFederatedCredentials(resourceGroup),
          agentPools: aksOnlyAgentPools(source.kataVmSize),
        },
      } : {}),
      postDeploymentChanges,
    }, null, 2),
  };
}

/**
 * Runs an Azure what-if plan after checking source ancestry, ownership, and the dedicated target.
 * Returns the CLI result, with nested AKS federation declarations added for AKS-only plans.
 * Target or source validation failures throw before the what-if call.
 */
export function plan(config, { execAz = runAz, sourceResolver = resolveSource } = {}) {
  if (config.identityRoutingOnly) {
    throw new Error('--identity-routing-only is only supported by deploy.mjs.');
  }
  const source = sourceResolver(config);
  const { group } = guardAzureTarget({ ...config, ...source }, execAz);
  if (group.tags['agentweaver:owner'] !== source.owner || group.tags['agentweaver:cost-center'] !== source.costCenter) {
    throw new Error('Source parameter ownership differs from the actual target.');
  }
  const auditMode = config.agentHostEgressAudit ?? 'allowed';
  const result = execAz(buildWhatIfArgs({ resourceGroup: config.resourceGroup, ...source,
    sourceSha: source.sha, subscription: config.subscriptionId,
    agentHostEgressAudit: auditMode }), { check: false });
  return addNestedDeploymentChanges(
    result, source, config.resourceGroup, auditMode, Boolean(config.installAgentSandbox),
  );
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  try {
    const { values } = parseArgs({ options: cliOptions });
    const result = plan(cliConfig(values));
    if (result.stdout) console.log(result.stdout);
    if (result.stderr) console.error(result.stderr);
    process.exitCode = result.status ?? 1;
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
