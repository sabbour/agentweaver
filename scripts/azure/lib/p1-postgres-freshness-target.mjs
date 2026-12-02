/**
 * Read-only Azure target verification for P1PostgresInitializer --check-fresh.
 * Reuses the tracked target registry, source parameters, and guardrails without
 * creating proxy resources or mutating Azure/Kubernetes state.
 */
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { runAz } from './exec.mjs';
import { resolveSource } from './git.mjs';
import { guardAzureTarget } from './guardrails.mjs';
import { installTarget } from './targets.mjs';

const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function parseJson(result, action) {
  if (result.status !== 0) {
    const detail = [result.stderr, result.stdout].filter(Boolean).join('\n').trim();
    throw new Error(`${action} failed: ${detail || `exit ${result.status}`}`);
  }
  try {
    return JSON.parse(result.stdout);
  } catch {
    throw new Error(`${action} returned malformed JSON.`);
  }
}

function readOptionalIdentityPrincipalId(boundAz, subscriptionId, resourceGroup, suffix) {
  const identityName = `${resourceGroup}-id-${suffix}`;
  const result = boundAz(
    ['identity', 'show', '--resource-group', resourceGroup, '--name', identityName, '-o', 'json'],
    { check: false },
  );
  if (result.status !== 0) {
    const stderr = result.stderr ?? '';
    if (/\(ResourceNotFound\)|could not be found|was not found/i.test(stderr)) {
      return null;
    }
    throw new Error(`Existing ${suffix} workload identity lookup failed: ${stderr.trim() || `exit ${result.status}`}`);
  }
  const identity = parseJson(result, `Existing ${suffix} workload identity lookup`);
  const expectedId =
    `/subscriptions/${subscriptionId}/resourceGroups/${resourceGroup}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/${identityName}`;
  if (identity.name !== identityName ||
      identity.id?.toLowerCase() !== expectedId.toLowerCase() ||
      !GUID_PATTERN.test(identity.principalId ?? '')) {
    throw new Error(`Existing ${suffix} workload identity returned an invalid or mismatched resource.`);
  }
  return identity.principalId;
}

/**
 * Verifies the exact Azure subscription, tenant, resource group, ownership tags,
 * PostgreSQL Flexible Server resource ID, and optional foundation prerequisite UAMIs.
 */
export function verifyFreshnessAzureTarget({
  repoRoot = process.cwd(),
  resourceGroup,
  expectedSubscriptionId,
  expectedTenantId,
  expectedPostgresHost,
  expectedOperatorName,
  expectedOperatorObjectId,
}, {
  execAz = runAz,
  sourceResolver = resolveSource,
  targetGuard = guardAzureTarget,
} = {}) {
  const registered = installTarget(resourceGroup);
  if (!registered) {
    throw new Error(`Resource group '${resourceGroup}' is not a registered install target.`);
  }
  if (!GUID_PATTERN.test(expectedSubscriptionId ?? '') ||
      !GUID_PATTERN.test(expectedTenantId ?? '') ||
      !GUID_PATTERN.test(expectedOperatorObjectId ?? '') ||
      typeof expectedPostgresHost !== 'string' || !expectedPostgresHost.trim() ||
      typeof expectedOperatorName !== 'string' || !expectedOperatorName.trim()) {
    throw new Error('Freshness target verification requires valid subscription, tenant, host, and operator pins.');
  }

  const source = sourceResolver({
    repoRoot,
    resourceGroup,
    subscriptionId: expectedSubscriptionId,
    tenantId: expectedTenantId,
    template: join(repoRoot, 'infra', 'bicep', 'aks-redeploy.bicep'),
    parametersFile: join(repoRoot, ...registered.aksParameters.split('/')),
  });

  if (source.postgresEntraAdminObjectId?.toLowerCase() !== expectedOperatorObjectId.toLowerCase() ||
      source.postgresEntraAdminPrincipalName !== expectedOperatorName) {
    throw new Error('Source parameter PostgreSQL administrator differs from the freshness check operator.');
  }

  const { execAz: boundAz, group, targetEvidence } = targetGuard({
    ...source,
    resourceGroup,
    subscriptionId: expectedSubscriptionId,
    tenantId: expectedTenantId,
    allowedSubscriptionId: expectedSubscriptionId,
    allowedTenantId: expectedTenantId,
  }, execAz);

  if (group.tags?.['agentweaver:owner'] !== source.owner ||
      group.tags?.['agentweaver:cost-center'] !== source.costCenter) {
    throw new Error('Source parameter ownership differs from the actual target resource group.');
  }

  const serverName = `${resourceGroup}-pg`;
  const server = parseJson(
    boundAz(
      ['postgres', 'flexible-server', 'show', '--resource-group', resourceGroup, '--name', serverName, '-o', 'json'],
      { check: false },
    ),
    'PostgreSQL Flexible Server lookup',
  );
  const expectedServerId =
    `/subscriptions/${expectedSubscriptionId}/resourceGroups/${resourceGroup}/providers/Microsoft.DBforPostgreSQL/flexibleServers/${serverName}`;
  if (server.id?.toLowerCase() !== expectedServerId.toLowerCase() ||
      server.name !== serverName ||
      server.fullyQualifiedDomainName !== expectedPostgresHost) {
    throw new Error('Observed Azure PostgreSQL server resource ID or FQDN does not match the exact registered target.');
  }

  const identityBrokerRuntimeObjectId = readOptionalIdentityPrincipalId(boundAz, expectedSubscriptionId, resourceGroup, 'identity-broker');
  const identityBrokerMigrationObjectId = readOptionalIdentityPrincipalId(boundAz, expectedSubscriptionId, resourceGroup, 'identity-broker-migration');
  const foundationProbeObjectId = resourceGroup === 'agentweaver'
    ? readOptionalIdentityPrincipalId(boundAz, expectedSubscriptionId, resourceGroup, 'foundation-probe')
    : null;

  if (identityBrokerRuntimeObjectId && identityBrokerMigrationObjectId &&
      identityBrokerRuntimeObjectId.toLowerCase() === identityBrokerMigrationObjectId.toLowerCase()) {
    throw new Error('Identity Broker runtime and migration workload identities must be distinct.');
  }

  return {
    subscriptionId: targetEvidence.subscriptionId,
    tenantId: targetEvidence.tenantId,
    resourceGroup,
    resourceGroupId: targetEvidence.resourceGroupId,
    postgresServerId: server.id,
    postgresHost: server.fullyQualifiedDomainName,
    operatorName: expectedOperatorName,
    operatorObjectId: expectedOperatorObjectId,
    foundationPrincipals: {
      identityBrokerRuntimeObjectId,
      identityBrokerMigrationObjectId,
      foundationProbeObjectId,
    },
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { values } = parseArgs({
    options: {
      'resource-group': { type: 'string' },
      'subscription-id': { type: 'string' },
      'tenant-id': { type: 'string' },
      'postgres-host': { type: 'string' },
      'operator-name': { type: 'string' },
      'operator-object-id': { type: 'string' },
    },
    strict: true,
  });
  const result = verifyFreshnessAzureTarget({
    resourceGroup: values['resource-group'],
    expectedSubscriptionId: values['subscription-id'],
    expectedTenantId: values['tenant-id'],
    expectedPostgresHost: values['postgres-host'],
    expectedOperatorName: values['operator-name'],
    expectedOperatorObjectId: values['operator-object-id'],
  });
  console.log(JSON.stringify(result));
}
