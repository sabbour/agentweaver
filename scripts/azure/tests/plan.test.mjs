import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildWhatIfArgs, plan } from '../plan.mjs';
import { cliConfig } from '../deploy.mjs';
import { fixture, source, fakeAzure, ids } from './fixtures/target.mjs';

test('what-if uses identical source and account/ownership guards without mutation', () => {
  const calls = [];
  const result = plan(fixture, { sourceResolver: () => source, execAz: fakeAzure({}, calls) });
  assert.equal(result.status, 0);
  assert.equal(JSON.parse(result.stdout).nestedDeploymentChanges, undefined);
  assert.ok(calls.at(-1).includes('what-if'));
  assert.ok(calls.at(-1).includes('enableContainerNetworkLogs=true'));
  assert.ok(!calls.some(args => args.includes('create')));
  for (const args of calls) assert.equal(args[args.indexOf('--subscription') + 1], ids.subscriptionId);
});

test('standalone what-if carries the requested AgentHost audit mode into the Bicep parameters', () => {
  const calls = [];
  plan({ ...fixture, agentHostEgressAudit: 'denied' }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
  });
  assert.ok(calls.at(-1).includes('enableContainerNetworkLogs=true'));
});

test('plan rejects identity-routing-only before source resolution or Azure calls', () => {
  const calls = [];
  let sourceResolved = false;

  assert.throws(() => plan(cliConfig({ 'identity-routing-only': true }), {
    sourceResolver() {
      sourceResolved = true;
      return source;
    },
    execAz: fakeAzure({}, calls),
  }), /--identity-routing-only is only supported by deploy\.mjs/);
  assert.equal(sourceResolved, false);
  assert.deepEqual(calls, []);
});

// The parent deployment's changes array does not include resources in its nested federation module.
test('AKS-only what-if lists the nested federated credential create-or-update operations', () => {
  const calls = [];
  const aksOnlySource = {
    ...source,
    scope: 'aks-only',
    template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json',
  };
  const result = plan(fixture, {
    sourceResolver: () => aksOnlySource,
    execAz: fakeAzure({ whatIf: { status: 0, stdout: '{"changes":[]}', stderr: '' } }, calls),
  });
  const output = JSON.parse(result.stdout);
  const nestedChanges = output.nestedDeploymentChanges;

  assert.deepEqual(output.changes, []);
  assert.deepEqual(output.postDeploymentChanges, [{
    operation: 'ACNS ContainerNetworkLogs forwarding update',
    agentHostEgressAudit: 'allowed',
    command: ['az', 'aks', 'update', '--resource-group', 'agentweaver', '--name', 'agentweaver-aks',
      '--enable-acns', '--enable-container-network-logs', '-o', 'none'],
  }]);
  assert.match(nestedChanges.note, /top-level what-if omits resources/);
  assert.match(nestedChanges.note, /existing FIC and node pool state was not queried/);
  assert.deepEqual(nestedChanges.agentPools.map(pool => [pool.name, pool.workloadRuntime, pool.sshAccess]),
    [['kata', 'KataVmIsolation', 'Disabled']]);
  assert.deepEqual(nestedChanges.federatedIdentityCredentials, [
    {
      operation: 'createOrUpdate',
      managedIdentityName: 'agentweaver-id-foundation-probe',
      federatedCredentialName: 'foundation-probe-workload-identity',
      subject: 'system:serviceaccount:agentweaver:foundation-probe',
      audiences: ['api://AzureADTokenExchange'],
    },
    {
      operation: 'createOrUpdate',
      managedIdentityName: 'agentweaver-id-identity-broker',
      federatedCredentialName: 'identity-broker-workload-identity',
      subject: 'system:serviceaccount:agentweaver:identity-broker',
      audiences: ['api://AzureADTokenExchange'],
    },
    {
      operation: 'createOrUpdate',
      managedIdentityName: 'agentweaver-id-identity-broker-migration',
      federatedCredentialName: 'identity-broker-migration-workload-identity',
      subject: 'system:serviceaccount:agentweaver:identity-broker-migration',
      audiences: ['api://AzureADTokenExchange'],
    },
  ]);
  assert.ok(!calls.some(args => args.includes('create')));
});

test('AKS-only what-if reports the audit mode and later ACNS forwarding update', () => {
  const calls = [];
  const aksOnlySource = {
    ...source,
    scope: 'aks-only',
    template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json',
  };
  const result = plan({ ...fixture, agentHostEgressAudit: 'denied' }, {
    sourceResolver: () => aksOnlySource,
    execAz: fakeAzure({ whatIf: { status: 0, stdout: '{"changes":[]}', stderr: '' } }, calls),
  });
  const output = JSON.parse(result.stdout);

  assert.deepEqual(output.postDeploymentChanges, [{
    operation: 'ACNS ContainerNetworkLogs forwarding update',
    agentHostEgressAudit: 'denied',
    command: ['az', 'aks', 'update', '--resource-group', 'agentweaver', '--name', 'agentweaver-aks',
      '--enable-acns', '--enable-container-network-logs', '-o', 'none'],
  }]);
  assert.ok(!calls.at(-1).some(arg => arg.startsWith('enableContainerNetworkLogs=')));
});

test('AKS-only what-if names the federated identities and kata size of the selected target', () => {
  const result = plan({ ...fixture, resourceGroup: 'awwus2np01' }, {
    sourceResolver: () => ({ ...source, scope: 'aks-only', template: 'infra/bicep/aks-redeploy.bicep',
      parametersFile: 'infra/bicep/parameters/awwus2np01-aks-redeploy.approved.json', kataVmSize: 'Standard_D4ds_v5' }),
    execAz: fakeAzure({ whatIf: { status: 0, stdout: '{"changes":[]}', stderr: '' },
      group: { id: `/subscriptions/${ids.subscriptionId}/resourceGroups/awwus2np01`, name: 'awwus2np01' } }, []),
  });
  const nested = JSON.parse(result.stdout).nestedDeploymentChanges;
  assert.deepEqual(nested.agentPools.map(pool => pool.vmSize), ['Standard_D4ds_v5']);
  assert.deepEqual(
    nested.federatedIdentityCredentials.map(fic => fic.managedIdentityName),
    ['awwus2np01-id-foundation-probe', 'awwus2np01-id-identity-broker',
      'awwus2np01-id-identity-broker-migration']);
});

test('plan fails closed for unauthorized, missing or untagged target', () => {
  for (const overrides of [
    { groupResult: { status: 1, stderr: '(AuthorizationFailed)', stdout: '' } },
    { groupResult: { status: 1, stderr: '(ResourceGroupNotFound)', stdout: '' } },
    { group: { tags: null } },
    { accountResult: { status: 0, stdout: 'malformed', stderr: '' } },
  ]) {
    const calls = [];
    assert.throws(() => plan(fixture, { sourceResolver: () => source, execAz: fakeAzure(overrides, calls) }));
    assert.ok(!calls.some(args => args.includes('what-if')));
  }
});

test('what-if rejects caller template without source receipt', () => {
  assert.throws(() => buildWhatIfArgs({ resourceGroup: 'shared', template: 'anything' }));
  assert.throws(() => buildWhatIfArgs({ resourceGroup: 'agentweaver', template: 'anything' }));
});

test('AKS-only what-if does not submit a cluster node-pool setting', () => {
  const args = buildWhatIfArgs({ ...source, scope: 'aks-only', resourceGroup: fixture.resourceGroup,
    sourceSha: source.sha, subscription: ids.subscriptionId });
  assert.ok(!args.some(arg => arg.startsWith('nodePoolCount=')));
});

test('plan shows Agent Sandbox extension install as a separate step without cloud side effects', () => {
  const calls = [];
  const result = plan({ ...fixture, installAgentSandbox: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
  });
  assert.equal(result.status, 0);
  const output = JSON.parse(result.stdout);
  assert.equal(output.nestedDeploymentChanges, undefined);
  assert.deepEqual(output.postDeploymentChanges, [{
    operation: 'Azure-managed Agent Sandbox extension install',
    extensionName: 'agent-sandbox',
    extensionType: 'Microsoft.AgentSandbox',
    kataProfile: 'kata-v2',
    runtimeClassName: 'kata-vm-isolation-v2',
    version: '>=1.0.7 (service default)',
    autoUpgradeMode: 'compatible',
    command: [
      'az', 'k8s-extension', 'create',
      '--cluster-type', 'managedClusters',
      '--cluster-name', 'agentweaver-aks',
      '--resource-group', 'agentweaver',
      '--name', 'agent-sandbox',
      '--extension-type', 'Microsoft.AgentSandbox',
      '--scope', 'cluster',
      '-o', 'json',
    ],
  }]);
  assert.ok(!calls.some(args => args[0] === 'k8s-extension' || args.includes('create')));

  const awwusResult = plan({ ...fixture, resourceGroup: 'awwus2np01', installAgentSandbox: true }, {
    sourceResolver: () => ({
      ...source,
      scope: 'aks-only',
      template: 'infra/bicep/aks-redeploy.bicep',
      parametersFile: 'infra/bicep/parameters/awwus2np01-aks-redeploy.approved.json',
      kataVmSize: 'Standard_D4ds_v5',
    }),
    execAz: fakeAzure({
      whatIf: { status: 0, stdout: '{"changes":[]}', stderr: '' },
      group: { id: `/subscriptions/${ids.subscriptionId}/resourceGroups/awwus2np01`, name: 'awwus2np01' },
    }, calls),
  });
  const awwusOutput = JSON.parse(awwusResult.stdout);
  assert.equal(awwusOutput.postDeploymentChanges.length, 2);
  assert.equal(awwusOutput.postDeploymentChanges[1].kataProfile, 'kata-v1-test-exception');
  assert.equal(awwusOutput.postDeploymentChanges[1].runtimeClassName, 'kata-vm-isolation');
  assert.equal(awwusOutput.postDeploymentChanges[1].version, '1.0.7');
  assert.equal(awwusOutput.postDeploymentChanges[1].autoUpgradeMode, 'none');
});
