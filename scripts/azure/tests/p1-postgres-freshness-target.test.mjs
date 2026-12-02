import assert from 'node:assert/strict';
import test from 'node:test';
import { verifyFreshnessAzureTarget } from '../lib/p1-postgres-freshness-target.mjs';

const SUBSCRIPTION_ID = '90ab3701-83f0-4ba1-a90a-f2e68683adab';
const TENANT_ID = '72f988bf-86f1-41af-91ab-2d7cd011db47';
const OPERATOR_NAME = 'asabbour@microsoft.com';
const OPERATOR_OBJECT_ID = 'c4279823-a7c7-477e-982e-f4145bb0a83d';
const BROKER_RUNTIME_OID = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';
const BROKER_MIGRATION_OID = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb';
const PROBE_OID = 'cccccccc-cccc-cccc-cccc-cccccccccccc';

function okJson(value) {
  return { status: 0, stdout: JSON.stringify(value), stderr: '' };
}

function makeFakeAz({
  serverId = `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/agentweaver/providers/Microsoft.DBforPostgreSQL/flexibleServers/agentweaver-pg`,
  serverName = 'agentweaver-pg',
  fqdn = 'agentweaver-pg.postgres.database.azure.com',
  groupId = `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/agentweaver`,
  owner = 'asabbour',
  costCenter = 'engineering',
} = {}) {
  return args => {
    if (args[0] === 'account' && args[1] === 'show') {
      return okJson({ id: SUBSCRIPTION_ID, tenantId: TENANT_ID, state: 'Enabled' });
    }
    if (args[0] === 'group' && args[1] === 'show') {
      return okJson({
        id: groupId,
        name: 'agentweaver',
        tags: {
          'agentweaver:environment': 'v1-p0',
          'agentweaver:managed-by': 'bicep',
          'agentweaver:owner': owner,
          'agentweaver:cost-center': costCenter,
        },
      });
    }
    if (args[0] === 'postgres' && args[1] === 'flexible-server' && args[2] === 'show') {
      return okJson({ id: serverId, name: serverName, fullyQualifiedDomainName: fqdn });
    }
    if (args[0] === 'identity' && args[1] === 'show') {
      const name = args[args.indexOf('--name') + 1];
      const principalId = name.endsWith('-id-identity-broker')
        ? BROKER_RUNTIME_OID
        : name.endsWith('-id-identity-broker-migration')
          ? BROKER_MIGRATION_OID
          : PROBE_OID;
      return okJson({
        id: `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/agentweaver/providers/Microsoft.ManagedIdentity/userAssignedIdentities/${name}`,
        name,
        principalId,
      });
    }
    throw new Error(`Unexpected az call: ${args.join(' ')}`);
  };
}

const baseSource = () => ({
  owner: 'asabbour',
  costCenter: 'engineering',
  postgresEntraAdminObjectId: OPERATOR_OBJECT_ID,
  postgresEntraAdminPrincipalName: OPERATOR_NAME,
  appRoutingDnsZoneResourceIds: [],
  keyVaultName: 'agentweaver-kv',
});

test('verifyFreshnessAzureTarget binds exact registered server ID and foundation UAMIs', () => {
  const result = verifyFreshnessAzureTarget({
    resourceGroup: 'agentweaver',
    expectedSubscriptionId: SUBSCRIPTION_ID,
    expectedTenantId: TENANT_ID,
    expectedPostgresHost: 'agentweaver-pg.postgres.database.azure.com',
    expectedOperatorName: OPERATOR_NAME,
    expectedOperatorObjectId: OPERATOR_OBJECT_ID,
  }, {
    execAz: makeFakeAz(),
    sourceResolver: baseSource,
  });

  assert.equal(result.resourceGroup, 'agentweaver');
  assert.equal(
    result.postgresServerId,
    `/subscriptions/${SUBSCRIPTION_ID}/resourceGroups/agentweaver/providers/Microsoft.DBforPostgreSQL/flexibleServers/agentweaver-pg`,
  );
  assert.equal(result.foundationPrincipals.identityBrokerRuntimeObjectId, BROKER_RUNTIME_OID);
  assert.equal(result.foundationPrincipals.identityBrokerMigrationObjectId, BROKER_MIGRATION_OID);
  assert.equal(result.foundationPrincipals.foundationProbeObjectId, PROBE_OID);
});

test('verifyFreshnessAzureTarget rejects wrong server resource with identical host and names', () => {
  assert.throws(() => verifyFreshnessAzureTarget({
    resourceGroup: 'agentweaver',
    expectedSubscriptionId: SUBSCRIPTION_ID,
    expectedTenantId: TENANT_ID,
    expectedPostgresHost: 'agentweaver-pg.postgres.database.azure.com',
    expectedOperatorName: OPERATOR_NAME,
    expectedOperatorObjectId: OPERATOR_OBJECT_ID,
  }, {
    execAz: makeFakeAz({
      serverId: '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/agentweaver/providers/Microsoft.DBforPostgreSQL/flexibleServers/agentweaver-pg',
    }),
    sourceResolver: baseSource,
  }), /does not match the exact registered target/);
});
