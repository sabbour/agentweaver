import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  buildDeployArgs, cliConfig, cliOptions, deploy, ensureAzureMonitorAddon, ensureContainerNetworkLogs,
  preflightContainerNetworkLogs,
  setupIdentityBrokerProviders,
} from '../deploy.mjs';
import {
  fixture, source, fakeAzure, ids, tags, deploymentOutputs,
} from './fixtures/target.mjs';

test('deployment uses supported source parameters, explicit subscription and incremental mode, never tags', () => {
  const args = buildDeployArgs({ ...source, resourceGroup: fixture.resourceGroup, sourceSha: source.sha,
    deploymentName: 'candidate', subscription: ids.subscriptionId });
  assert.ok(!args.includes('--tags'));
  assert.ok(args.includes(`sourceSha=${source.sha}`));
  assert.ok(args.includes(`sourceHash=${source.sourceHash}`));
  assert.ok(args.includes(`sourceTree=${source.sourceTree}`));
  assert.ok(!args.some(arg => arg.startsWith('operatorObjectId=') ||
    arg.startsWith('operatorRoleAssignmentName=')));
  assert.ok(args.includes('nodePoolCount=2'));
  assert.ok(args.includes('enableContainerNetworkLogs=true'));
  const auditArgs = buildDeployArgs({ ...source, resourceGroup: fixture.resourceGroup, sourceSha: source.sha,
    deploymentName: 'candidate', subscription: ids.subscriptionId, agentHostEgressAudit: 'allowed' });
  assert.ok(auditArgs.includes('enableContainerNetworkLogs=true'));
  assert.ok(args.includes('Incremental'));
  assert.equal(args[args.indexOf('--subscription') + 1], ids.subscriptionId);
  const aksOnlyArgs = buildDeployArgs({ ...source, scope: 'aks-only', resourceGroup: fixture.resourceGroup,
    sourceSha: source.sha, deploymentName: 'candidate', subscription: ids.subscriptionId,
    agentHostEgressAudit: 'allowed' });
  assert.ok(!aksOnlyArgs.some(arg => arg.startsWith('nodePoolCount=')));
  assert.ok(!aksOnlyArgs.some(arg => arg.startsWith('enableContainerNetworkLogs=')));
});

test('offline dry-run never reads account or mutates', async () => {
  const result = await deploy(fixture, { sourceResolver: () => source, execAz: () => { throw new Error('cloud call'); } });
  assert.equal(result.executed, false);
  assert.equal(result.scope, 'infrastructure-only');
});

test('Azure deployment enables ACNS forwarding by default', async () => {
  const calls = [];
  const result = await deploy({ ...fixture, execute: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
  });
  assert.equal(result.agentHostEgressAudit, 'allowed');
  assert.deepEqual(result.receipt.containerNetworkLogs, {
    workspaceResourceId: deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId,
    action: 'enabled',
  });
  const create = calls.find(args => args[0] === 'deployment' && args[1] === 'group' && args[2] === 'create');
  const whatIf = calls.find(args => args[0] === 'deployment' && args[1] === 'group' && args[2] === 'what-if');
  assert.ok(create.includes('enableContainerNetworkLogs=true'));
  assert.ok(whatIf.includes('enableContainerNetworkLogs=true'));
  assert.ok(calls.some(args => args[0] === 'aks' && args[1] === 'update' &&
    args.includes('--enable-container-network-logs')));
});

test('AgentHost egress audit rejects unsupported regions and workspaces before infrastructure writes', async () => {
  const cases = [
    [{ clusterLocation: { status: 0, stdout: 'eastus2euap\n', stderr: '' } },
      /unsupported for cluster region eastus2euap and workspace region eastus2/],
    [{ monitoringAddon: { status: 0, stdout: JSON.stringify({ enabled: true, config: {
      logAnalyticsWorkspaceResourceID: `${deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId}-other`,
      useAADAuth: 'true',
    } }), stderr: '' } }, /another workspace/],
  ];
  for (const [overrides, message] of cases) {
    const calls = [];
    await assert.rejects(deploy({ ...fixture, execute: true, agentHostEgressAudit: 'allowed' }, {
      sourceResolver: () => source,
      execAz: fakeAzure(overrides, calls),
    }), message);
    assert.ok(!calls.some(args => args[0] === 'deployment' && args[2] === 'what-if'));
    assert.ok(!calls.some(args => args[0] === 'deployment' && args[2] === 'create'));
    assert.ok(!calls.some(args => args[0] === 'aks' && args[1] === 'update'));
  }
  assert.throws(() => preflightContainerNetworkLogs({
    resourceGroup: 'agentweaver', subscriptionId: ids.subscriptionId, newFoundation: true,
    location: 'eastus2euap', monitorLocation: 'eastus2',
  }, () => assert.fail('new-foundation region preflight must not call Azure')), /unsupported for cluster region/);
});

test('P0-only options reject a registered separate target before any Azure call', async () => {
  for (const option of ['bootstrapFoundationProbeInputs', 'bootstrapFoundationProbePostgres',
    'alignExistingIdentityBrokerHostname']) {
    await assert.rejects(
      deploy({ ...fixture, resourceGroup: 'awwus2np01', execute: true, [option]: true }, {
        sourceResolver: () => { throw new Error('source read'); },
        execAz: () => { throw new Error('cloud call'); },
      }),
      /accept only the agentweaver target/);
  }
});

test('AKS-only deployment reads the cluster without submitting pool or AKS configuration', async () => {
  const az = fakeAzure();
  const calls = [];
  const result = await deploy({ ...fixture, execute: true }, {
    sourceResolver: () => ({ ...source, scope: 'aks-only' }),
    execAz(args, options) {
      calls.push(args);
      return az(args, options);
    },
  });
  assert.equal(result.receipt.autoscaling.countBefore, null);
  assert.equal(result.receipt.autoscaling.countSubmitted, null);
  assert.equal(result.receipt.autoscaling.minCount, 2);
  assert.equal(result.receipt.autoscaling.maxCount, 3);
  assert.equal(result.receipt.autoscaling.scaleUpProven, false);
  const whatIf = calls.findIndex(args => args.slice(0, 3).join(' ') === 'deployment group what-if');
  const create = calls.findIndex(args => args.slice(0, 3).join(' ') === 'deployment group create');
  assert.ok(whatIf < create);
  for (const args of calls.filter(args => ['what-if', 'create'].includes(args[2]))) {
    assert.ok(!args.some(arg => arg.startsWith('nodePoolCount=')));
  }
  assert.ok(!calls.some(args => args.slice(0, 3).join(' ') === 'aks nodepool show'));
});

test('identity PostgreSQL bootstrap is a separate default-off deployment option', () => {
  assert.equal(cliOptions['bootstrap-identity-postgres'].type, 'boolean');
  assert.equal(cliOptions['bootstrap-identity-postgres'].default, false);
  assert.equal(cliConfig({}).bootstrapIdentityPostgres, false);
  assert.equal(cliConfig({ 'bootstrap-identity-postgres': true }).bootstrapIdentityPostgres, true);
});

test('AgentHost egress audit defaults on without changing narrow identity stages', () => {
  assert.equal(cliOptions['agenthost-egress-audit'].default, undefined);
  assert.equal(cliConfig({}).agentHostEgressAudit, 'allowed');
  assert.equal(cliConfig({ 'identity-routing-only': true }).agentHostEgressAudit, 'off');
  assert.equal(cliConfig({ 'bootstrap-identity-broker-config-only': true }).agentHostEgressAudit, 'off');
  assert.equal(cliConfig({ 'agenthost-egress-audit': 'off' }).agentHostEgressAudit, 'off');
  assert.equal(cliConfig({ 'agenthost-egress-audit': 'denied' }).agentHostEgressAudit, 'denied');
  assert.throws(() => buildDeployArgs({ ...source, resourceGroup: fixture.resourceGroup, sourceSha: source.sha,
    deploymentName: 'candidate', subscription: ids.subscriptionId, agentHostEgressAudit: 'all' }),
  /must be off, allowed, or denied/);
});

test('provider setup uses explicit input, mode, output, and revision options', async () => {
  const values = {
    'identity-broker-provider-config': 'provider-input.json',
    'identity-broker-provider-mode': 'activate',
    'identity-broker-provider-output': 'provider-plan.json',
    'expected-identity-broker-config-resource-version': 'config-rv',
    'expected-identity-broker-deployment-resource-version': 'deployment-rv',
  };
  assert.deepEqual(Object.keys(values).map(name => cliOptions[name].type), [
    'string', 'string', 'string', 'string', 'string',
  ]);
  const config = cliConfig(values);
  assert.equal(config.identityBrokerProviderConfig, 'provider-input.json');
  assert.equal(config.identityBrokerProviderMode, 'activate');
  assert.equal(config.identityBrokerProviderOutput, 'provider-plan.json');
  assert.equal(config.expectedConfigResourceVersion, 'config-rv');
  assert.equal(config.expectedDeploymentResourceVersion, 'deployment-rv');
  await assert.rejects(setupIdentityBrokerProviders({
    ...config,
    execute: true,
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--execute');
  await assert.rejects(setupIdentityBrokerProviders({
    ...config,
    identityBrokerProviderMode: 'migrate',
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-provider-config');
  await assert.rejects(setupIdentityBrokerProviders({
    identityBrokerProviderMode: 'migrate',
    identityBrokerProviderOutput: 'provider-plan.json',
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-provider-output');
  await assert.rejects(setupIdentityBrokerProviders({
    identityBrokerProviderMode: 'migrate',
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-expected-source-config-map');
  await assert.rejects(setupIdentityBrokerProviders({
    ...config,
    expectedSourceConfigMap: 'identity-broker-runtime-config-v3-0123456789abcdef',
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-expected-source-config-map');
  await assert.rejects(setupIdentityBrokerProviders({
    identityBrokerProviderMode: 'migrate',
    expectedSourceConfigMap: 'identity-broker-runtime-config-v3-0123456789abcdef',
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-expected-source-fingerprint');
  await assert.rejects(setupIdentityBrokerProviders({
    ...config,
    expectedSourceFingerprint: 'a'.repeat(64),
  }), error => error.error === 'identity_broker_provider_input_invalid' &&
    error.details.field === '--identity-broker-expected-source-fingerprint');
});

test('Probe PostgreSQL bootstrap is independently default-off and never runs in a plan', async () => {
  assert.equal(cliOptions['bootstrap-foundation-probe-postgres'].default, false);
  assert.equal(cliConfig({}).bootstrapFoundationProbePostgres, false);
  assert.equal(cliConfig({ 'bootstrap-foundation-probe-postgres': true }).bootstrapFoundationProbePostgres, true);
  const result = await deploy({ ...fixture, bootstrapFoundationProbePostgres: true }, {
    sourceResolver: () => source, execAz() { throw new Error('plan cloud call'); },
    initializeIdentityPostgres() { throw new Error('plan PostgreSQL mutation'); },
  });
  assert.equal(result.bootstrapFoundationProbePostgres, true);
});

test('Probe PostgreSQL bootstrap reads the principal it needs without comparing the resource ID', async () => {
  const steps = [];
  const identity = deploymentOutputs.foundationProbeIdentity.value;
  const result = await deploy({ ...fixture, execute: true, bootstrapFoundationProbePostgres: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({
      identities: {
        'agentweaver-id-foundation-probe': {
          status: 0, stderr: '',
          stdout: JSON.stringify({ id: '/different/resource/id', principalId: identity.principalObjectId }),
        },
      },
    }),
    initializeIdentityPostgres(config) {
      steps.push('probe-postgres');
      assert.equal(config.foundationProbePrincipalObjectId, identity.principalObjectId);
      assert.equal(config.runtimePrincipalObjectId, deploymentOutputs.identityBrokerRuntimeIdentity.value.principalObjectId);
      assert.equal(config.migrationPrincipalObjectId, deploymentOutputs.identityBrokerMigrationIdentity.value.principalObjectId);
      assert.equal(config.postgresHost, deploymentOutputs.foundationResources.value.postgresHost);
      assert.equal(config.adminUsername, source.postgresEntraAdminPrincipalName);
      return { database: 'agentweaver', schema: 'foundation_probe' };
    },
  });
  assert.deepEqual(steps, ['probe-postgres']);
  assert.deepEqual(result.receipt.foundationProbePostgresBootstrap,
    { database: 'agentweaver', schema: 'foundation_probe' });
  assert.equal(result.receipt.identityPostgresBootstrap, undefined);
});

test('Probe PostgreSQL bootstrap rejects a malformed principal input before opening transport', async () => {
  await assert.rejects(deploy({ ...fixture, execute: true, bootstrapFoundationProbePostgres: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({
      identities: {
        'agentweaver-id-foundation-probe': {
          status: 0, stderr: '',
          stdout: JSON.stringify({ principalId: 'not-a-guid' }),
        },
      },
    }),
    initializeIdentityPostgres() { throw new Error('unexpected transport'); },
  }), /valid existing Probe principal ID/);
});

test('initial Broker state is default-off, non-mutating in plan, and separately wired', async () => {
  assert.equal(cliOptions['bootstrap-identity-broker-state'].default, false);
  assert.equal(cliConfig({}).bootstrapIdentityBrokerState, false);
  assert.equal(cliConfig({ 'bootstrap-identity-broker-state': true }).bootstrapIdentityBrokerState, true);
  const plan = await deploy({ ...fixture, bootstrapIdentityBrokerState: true }, {
    sourceResolver: () => source, execAz() { throw new Error('cloud call'); },
    initializeIdentityBrokerState() { throw new Error('dry-run state mutation'); },
  });
  assert.equal(plan.bootstrapIdentityBrokerState, true);
  const steps = [];
  const result = await deploy({ ...fixture, execute: true, bootstrapIdentityBrokerState: true }, {
    sourceResolver: () => source, execAz: fakeAzure(),
    initializeIdentityBrokerState(config) {
      steps.push('state');
      assert.equal(config.subscriptionId, ids.subscriptionId);
      return { runtimeVerified: false };
    },
  });
  assert.deepEqual(steps, ['state']);
  assert.equal(result.receipt.identityBrokerState.runtimeVerified, false);
});

test('runtime and Probe inputs are separately default-off and plans never invoke their installers', async () => {
    assert.equal(cliOptions['bootstrap-identity-broker-runtime'].default, false);
    assert.equal(cliOptions['bootstrap-foundation-probe-inputs'].default, false);
    assert.equal(cliOptions['align-existing-identity-broker-hostname'].default, false);
    const runtime = {
      bootstrapIdentityBrokerRuntime: true, bootstrapFoundationProbeInputs: true,
      alignExistingIdentityBrokerHostname: true,
      upstreamClientId: ids.subscriptionId, acceptanceRunId: ids.subscriptionId,
      acceptanceRedirectUri: 'http://127.0.0.1:18641/callback',
      brokerImage: 'ghcr.io/sabbour/agentweaver.identity.broker@sha256:' + 'a'.repeat(64),
    };
    // The CLI config has no vault name; the runtime check must use the approved source value.
    const { keyVaultName: _cliHasNoVault, ...cliFixture } = fixture;
    const result = await deploy({ ...cliFixture, ...runtime }, {
      sourceResolver: () => source, execAz() { throw new Error('cloud call'); },
      initializeIdentityBrokerRuntime() { throw new Error('dry-run runtime write'); },
      initializeFoundationProbeInputs() { throw new Error('dry-run Probe write'); },
      alignIdentityBrokerHostname() { throw new Error('dry-run alignment write'); },
    });
    assert.equal(result.bootstrapIdentityBrokerRuntime, true);
    assert.equal(result.bootstrapFoundationProbeInputs, true);
    const customName = 'custom-vault-01';
    const customSource = { ...source, keyVaultName: customName };
    const az = fakeAzure();
    const steps = [];
    await deploy({ ...fixture, ...runtime, bootstrapIdentityBrokerState: true, execute: true }, {
      sourceResolver: () => customSource,
      execAz(args, options) {
        const result = az(args, options);
        if (args[0] === 'deployment' && args[2] === 'create') {
          const deployment = JSON.parse(result.stdout);
          deployment.properties.outputs.foundationResources.value.keyVaultId =
            deployment.properties.outputs.foundationResources.value.keyVaultId.replace('agentweaver-kv', customName);
          deployment.properties.outputs.foundationResources.value.vaultUri = `https://${customName}.vault.azure.net/`;
          return { ...result, stdout: JSON.stringify(deployment) };
        }
        return result;
      },
      preflightIdentityBrokerRegistration() { return {
        callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
        registrationReady: true, mutationExecuted: false,
      }; },
      initializeIdentityBrokerState() { steps.push('state'); },
      alignIdentityBrokerHostname() { steps.push('alignment'); },
      initializeIdentityPostgres(config) {
        steps.push('runtime-grants');
        assert.equal(config.runtimePrincipalObjectId, deploymentOutputs.identityBrokerRuntimeIdentity.value.principalObjectId);
        assert.equal(config.migrationPrincipalObjectId, deploymentOutputs.identityBrokerMigrationIdentity.value.principalObjectId);
        return { database: 'agentweaver', schema: 'identity_broker' };
      },
      initializeIdentityBrokerRuntime(config) {
        assert.equal(config.keyVaultName, customName);
        steps.push('runtime');
      },
      initializeFoundationProbeInputs(config) {
        assert.equal(config.keyVaultName, customName);
        steps.push('probe');
      },
    });
    assert.deepEqual(steps, ['alignment', 'state', 'runtime-grants', 'runtime', 'probe']);
    await assert.rejects(deploy({ ...fixture, brokerImage: runtime.brokerImage }), /require --bootstrap/);
});

test('Broker ConfigMap-only mode is default-off, isolated from ARM deployment, and never invokes runtime setup', async () => {
    const option = 'bootstrap-identity-broker-config-only';
    assert.equal(cliOptions[option].type, 'boolean');
    assert.equal(cliOptions[option].default, false);
    assert.equal(cliConfig({}).bootstrapIdentityBrokerConfigOnly, false);
    assert.equal(cliConfig({ [option]: true }).bootstrapIdentityBrokerConfigOnly, true);

    const brokerSource = { ...source, scope: 'aks-only' };
    const planned = await deploy({ ...fixture, bootstrapIdentityBrokerConfigOnly: true,
      upstreamClientId: ids.subscriptionId }, {
      sourceResolver: () => brokerSource, execAz() { throw new Error('plan cloud call'); },
      initializeIdentityBrokerConfigOnly() { throw new Error('plan ConfigMap write'); },
    });
    assert.equal(planned.executed, false);
    assert.equal(planned.bootstrapIdentityBrokerConfigOnly, true);
    assert.equal(planned.args, undefined);

    const calls = [];
    const steps = [];
    const az = fakeAzure();
    const result = await deploy({ ...fixture, execute: true, bootstrapIdentityBrokerConfigOnly: true,
      upstreamClientId: ids.subscriptionId }, {
      sourceResolver: () => brokerSource,
      execAz(args, options) {
        calls.push(args);
        return az(args, options);
      },
      preflightIdentityBrokerRegistration() { throw new Error('unexpected duplicate registration preflight'); },
      initializeIdentityBrokerConfigOnly(config) {
        steps.push('config-only');
        assert.equal(config.clusterName, 'agentweaver-aks');
        assert.equal(config.keyVaultName, brokerSource.keyVaultName);
        assert.equal(config.upstreamClientId, ids.subscriptionId);
        return { configMap: 'identity-broker-runtime-config-v4', configMapCreated: true };
      },
      initializeIdentityBrokerRuntime() { throw new Error('full runtime bootstrap must not run'); },
      initializeIdentityPostgres() { throw new Error('PostgreSQL bootstrap must not run'); },
    });
    assert.deepEqual(steps, ['config-only']);
    assert.deepEqual(result.receipt.identityBrokerConfig, {
      configMap: 'identity-broker-runtime-config-v4', configMapCreated: true,
    });
    assert.equal(calls.some(args => args[0] === 'deployment'), false);

    await assert.rejects(deploy({ ...fixture, bootstrapIdentityBrokerConfigOnly: true,
      bootstrapIdentityRouting: true, upstreamClientId: ids.subscriptionId }, {
      sourceResolver() { throw new Error('source must not be read'); },
      execAz() { throw new Error('cloud call'); },
    }), /cannot be combined/);
});

test('dry-run never invokes PostgreSQL bootstrap, even when requested', async () => {
  let postgresCalled = false;
  const result = await deploy({ ...fixture, bootstrapIdentityPostgres: true }, {
    sourceResolver: () => source,
    execAz: () => { throw new Error('cloud call'); },
    initializeIdentityPostgres: () => { postgresCalled = true; },
  });
  assert.equal(result.executed, false);
  assert.equal(result.bootstrapIdentityPostgres, true);
  assert.equal(postgresCalled, false);
});

test('runtime phase cannot reuse the earlier initial PostgreSQL bootstrap receipt', async () => {
    const steps = [];
    const initialReceipt = { phase: 'initial', runtimeGrants: 'pending' };
    const runtimeReceipt = { phase: 'runtime', runtimeGrants: 'applied' };
    const result = await deploy({
      ...fixture, execute: true, bootstrapIdentityPostgres: true,
      bootstrapIdentityBrokerState: true, bootstrapIdentityBrokerRuntime: true,
      upstreamClientId: ids.subscriptionId, acceptanceRunId: ids.subscriptionId,
      acceptanceRedirectUri: 'http://127.0.0.1:18641/callback',
      brokerImage: 'ghcr.io/sabbour/agentweaver.identity.broker@sha256:' + 'a'.repeat(64),
    }, {
      sourceResolver: () => source, execAz: fakeAzure(),
      preflightIdentityBrokerRegistration() { return {
        callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
        registrationReady: true, mutationExecuted: false,
      }; },
      initializeIdentityPostgres(config) {
        assert.equal(config.runtimePrincipalObjectId,
          deploymentOutputs.identityBrokerRuntimeIdentity.value.principalObjectId);
        assert.equal(config.migrationPrincipalObjectId,
          deploymentOutputs.identityBrokerMigrationIdentity.value.principalObjectId);
        const initial = !steps.includes('initial-postgres');
        steps.push(initial ? 'initial-postgres' : 'runtime-grants');
        return initial ? initialReceipt : runtimeReceipt;
      },
      initializeIdentityBrokerState() { steps.push('state'); },
      initializeIdentityBrokerRuntime() { steps.push('runtime'); return { configurationOnly: true }; },
    });
    assert.deepEqual(steps, ['initial-postgres', 'state', 'runtime-grants', 'runtime']);
    assert.equal(result.receipt.identityPostgresBootstrap, initialReceipt);
    assert.equal(result.receipt.identityPostgresRuntimeBootstrap, runtimeReceipt);
});

test('Identity routing is default-off with explicit placement, policy, and public client inputs', async () => {
  assert.equal(cliOptions['bootstrap-identity-routing'].default, false);
  assert.equal(cliConfig({}).bootstrapIdentityRouting, false);
  assert.equal(cliOptions['identity-routing-only'].default, false);
  assert.equal(cliConfig({}).identityRoutingOnly, false);
  assert.equal(cliConfig({ 'identity-routing-only': true }).bootstrapIdentityRouting, true);
  assert.equal(cliOptions['identity-routing-certificates-only'].default, false);
  assert.equal(cliConfig({}).identityRoutingCertificatesOnly, false);
  assert.equal(cliOptions['identity-gateway-namespace'].default, undefined);
  assert.equal(cliOptions['identity-gateway-security-policy'].default, undefined);
  assert.equal(cliOptions['verify-identity-broker-readiness'].default, false);
  assert.equal(cliOptions['register-identity-broker-callback'].default, false);
  assert.equal(cliOptions['confirm-identity-broker-callback'].default, undefined);
  const routing = { bootstrapIdentityRouting: true, gatewayNamespace: 'agentweaver-gateway',
    gatewaySecurityPolicy: 'baseline', upstreamClientId: ids.subscriptionId };
  const result = await deploy({ ...fixture, ...routing }, {
    sourceResolver: () => source,
    execAz: () => { throw new Error('dry-run cloud call'); },
    initializeIdentityRouting: () => { throw new Error('dry-run routing mutation'); },
  });
  assert.equal(result.executed, false);
  assert.equal(result.identityRoutingPlan.gatewaySecurityPolicy, 'baseline');
  assert.equal(result.identityRoutingPlan.certificatesOnly, false);
  assert.equal(result.identityRoutingPlan.appRegistrationMutation, false);
  await assert.rejects(deploy({ ...fixture, bootstrapIdentityRouting: true }), /requires explicit/);
  await assert.rejects(deploy({ ...fixture, gatewaySecurityPolicy: 'baseline' }), /require the separate/);
  await assert.rejects(deploy({ ...fixture, ...routing, registerBrokerCallback: true }), /requires --confirm/);
  await assert.rejects(deploy({ ...fixture, ...routing, confirmBrokerCallback: 'https://agentweaver.test.aksapp.io/signin-oidc' }),
    /confirmation requires/);
  const confirmedPlan = await deploy({ ...fixture, ...routing, registerBrokerCallback: true,
    confirmBrokerCallback: 'https://agentweaver.test.aksapp.io/signin-oidc' }, {
    sourceResolver: () => source, execAz: () => { throw new Error('dry-run cloud call'); },
    initializeIdentityRouting: () => { throw new Error('dry-run callback write'); },
  });
  assert.equal(confirmedPlan.identityRoutingPlan.appRegistrationMutationRequested, true);
  assert.equal(confirmedPlan.identityRoutingPlan.appRegistrationMutation, false);
  const certificatePlan = await deploy({
    ...fixture, ...routing, identityRoutingCertificatesOnly: true,
  }, {
    sourceResolver: () => source,
    execAz: () => { throw new Error('dry-run certificate write'); },
    initializeIdentityRouting: () => { throw new Error('dry-run certificate mutation'); },
  });
  assert.equal(certificatePlan.identityRoutingPlan.certificatesOnly, true);
  const confirmedCertificatePlan = await deploy({
    ...fixture, ...routing, identityRoutingCertificatesOnly: true, registerBrokerCallback: true,
    confirmBrokerCallback: 'https://agentweaver.test.aksapp.io/signin-oidc',
  }, {
    sourceResolver: () => source, execAz: () => { throw new Error('dry-run registration write'); },
    initializeIdentityRouting: () => { throw new Error('dry-run certificate mutation'); },
  });
  assert.equal(confirmedCertificatePlan.identityRoutingPlan.appRegistrationMutationRequested, true);
  assert.equal(confirmedCertificatePlan.identityRoutingPlan.appRegistrationMutation, false);
  await assert.rejects(deploy({
    ...fixture, identityRoutingCertificatesOnly: true,
  }), /require the separate --bootstrap-identity-routing option/);
  await assert.rejects(deploy({
    ...fixture, ...routing, identityRoutingCertificatesOnly: true, verifyBrokerReadiness: true,
  }), /cannot verify Broker readiness/);
});

test('identity-routing-only dry-run prints no ARM operation and preserves the explicit routing plan', async () => {
  const config = {
    ...fixture, identityRoutingOnly: true, gatewayNamespace: 'agentweaver-gateway',
    gatewaySecurityPolicy: 'baseline', upstreamClientId: ids.subscriptionId,
  };
  const aksSource = { ...source, scope: 'aks-only', template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json' };
  const result = await deploy(config, {
    sourceResolver: () => aksSource,
    execAz() { throw new Error('dry-run Azure call'); },
    initializeIdentityRouting() { throw new Error('dry-run route write'); },
  });
  assert.equal(result.executed, false);
  assert.equal(result.identityRoutingOnly, true);
  assert.equal(result.bootstrapIdentityRouting, true);
  assert.equal(result.identityRoutingPlan.gatewayNamespace, 'agentweaver-gateway');
  assert.equal(result.identityRoutingPlan.gatewaySecurityPolicy, 'baseline');
  assert.equal(result.args, undefined);
  assert.equal(result.deploymentName, undefined);
  await assert.rejects(deploy(config, { sourceResolver: () => source }), /requires the reviewed AKS-only/);
  await assert.rejects(deploy({ ...config, registerBrokerCallback: true,
    confirmBrokerCallback: 'https://agentweaver.test.aksapp.io/signin-oidc' },
  { sourceResolver: () => aksSource }), /cannot be combined with callback registration/);
  await assert.rejects(deploy({ ...config, gatewaySecurityPolicy: 'unknown' },
    { sourceResolver: () => aksSource }), /explicit restricted or baseline policy/);
});

test('guarded routing runs without namespace bootstrap, PostgreSQL, or application mutation', async () => {
  const steps = [];
  const routing = { bootstrapIdentityRouting: true, gatewayNamespace: 'agentweaver-gateway',
    gatewaySecurityPolicy: 'baseline', upstreamClientId: ids.subscriptionId };
  const result = await deploy({ ...fixture, ...routing, execute: true }, {
    sourceResolver: () => source, execAz: fakeAzure(),
    preflightIdentityBrokerRegistration(config) {
      steps.push('preflight');
      assert.equal(config.upstreamClientId, routing.upstreamClientId);
      return { callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
        registrationReady: true, mutationExecuted: false };
    },
    initializeIdentityPostgres: () => { throw new Error('unexpected migration/bootstrap'); },
    initializeIdentityRouting: config => {
      steps.push('routing');
      assert.equal(config.gatewayNamespace, routing.gatewayNamespace);
      assert.equal(config.gatewaySecurityPolicy, routing.gatewaySecurityPolicy);
      assert.equal(config.upstreamClientId, routing.upstreamClientId);
      assert.equal(config.subscriptionId, ids.subscriptionId);
      assert.equal(config.verifyBrokerReadiness, false);
      return { routingConfigured: true, runtimeVerified: false };
    },
  });
  assert.deepEqual(steps, ['preflight', 'routing']);
  assert.equal(result.receipt.identityRouting.runtimeVerified, false);
  await assert.rejects(deploy({ ...fixture, ...routing, execute: true }, {
    sourceResolver: () => source, execAz: fakeAzure(),
    preflightIdentityBrokerRegistration() { return {
      callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
      registrationReady: true, mutationExecuted: false,
    }; },
    initializeIdentityRouting: () => { throw new Error('Gateway not Programmed'); },
  }), /Identity routing bootstrap failed: Gateway not Programmed/);
});

test('identity-routing-only reuses target and registration preflights without ARM or FIC deployment', async () => {
  const calls = [];
  const steps = [];
  const config = {
    ...fixture, identityRoutingOnly: true, execute: true,
    gatewayNamespace: 'agentweaver-gateway', gatewaySecurityPolicy: 'baseline',
    upstreamClientId: ids.subscriptionId,
  };
  const aksSource = { ...source, scope: 'aks-only', template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json' };
  const result = await deploy(config, {
    sourceResolver: () => aksSource,
    execAz: fakeAzure({}, calls),
    preflightIdentityBrokerRegistration(value) {
      steps.push('registration-preflight');
      assert.equal(value.clusterName, 'agentweaver-aks');
      return {
        callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
        registrationReady: true, mutationExecuted: false,
      };
    },
    initializeIdentityRouting(value) {
      steps.push('routing');
      assert.equal(value.gatewayNamespace, config.gatewayNamespace);
      assert.equal(value.gatewaySecurityPolicy, config.gatewaySecurityPolicy);
      assert.equal(value.registerBrokerCallback, false);
      assert.equal(value.verifyBrokerReadiness, false);
      return { routingConfigured: true, runtimeVerified: false };
    },
  });
  assert.deepEqual(steps, ['registration-preflight', 'routing']);
  assert.ok(calls.some(args => args[0] === 'account' && args[1] === 'show'));
  assert.ok(calls.some(args => args[0] === 'group' && args[1] === 'show'));
  assert.ok(!calls.some(args => args[0] === 'deployment'));
  assert.ok(!calls.some(args => args[0] === 'identity' && args[1] === 'federated-credential' &&
    ['create', 'update'].includes(args[2])));
  assert.equal(result.receipt.identityRouting.routingConfigured, true);
  assert.equal(result.receipt.deploymentId, undefined);
  assert.equal(result.args, undefined);
  const ownerCalls = [];
  let routingStarted = false;
  await assert.rejects(deploy(config, {
    sourceResolver: () => aksSource,
    execAz: fakeAzure({ group: { tags: { ...tags, 'agentweaver:owner': 'other' } } }, ownerCalls),
    initializeIdentityRouting() { routingStarted = true; },
  }), /Source parameter ownership differs from the actual target/);
  assert.equal(routingStarted, false);
  assert.ok(!ownerCalls.some(args => args[0] === 'deployment'));
});

test('Agent Sandbox extension install is default-off, offline-safe in summary, and runs after checked infra receipt', async () => {
  assert.equal(cliOptions['install-agent-sandbox'].type, 'boolean');
  assert.equal(cliOptions['install-agent-sandbox'].default, false);
  assert.equal(cliConfig({}).installAgentSandbox, false);
  assert.equal(cliConfig({ 'install-agent-sandbox': true }).installAgentSandbox, true);

  const offline = await deploy({ ...fixture, installAgentSandbox: true }, {
    sourceResolver: () => source,
    execAz() { throw new Error('cloud call'); },
    installAgentSandbox() { throw new Error('dry-run extension write'); },
  });
  assert.equal(offline.executed, false);
  assert.equal(offline.installAgentSandbox, true);

  await assert.rejects(deploy({
    ...fixture, installAgentSandbox: true, identityRoutingOnly: true,
    gatewayNamespace: 'agentweaver-gateway', gatewaySecurityPolicy: 'baseline',
    upstreamClientId: ids.subscriptionId,
  }), /cannot be combined/);

  await assert.rejects(deploy({
    ...fixture, installAgentSandbox: true, bootstrapIdentityBrokerConfigOnly: true,
    upstreamClientId: ids.subscriptionId,
  }), /cannot be combined/);

  const steps = [];
  const az = fakeAzure();
  const receipt = await deploy({ ...fixture, execute: true, installAgentSandbox: true }, {
    sourceResolver: () => source,
    execAz(args, options) {
      if (args[0] === 'deployment' && args[2] === 'create') steps.push('infra-create');
      if (args[0] === 'aks' && args[1] === 'update') steps.push('acns');
      return az(args, options);
    },
    installAgentSandbox(config) {
      steps.push('agent-sandbox');
      assert.equal(config.resourceGroup, 'agentweaver');
      assert.equal(config.subscriptionId, ids.subscriptionId);
      assert.equal(config.clusterName, 'agentweaver-aks');
      assert.equal(typeof config.execAz, 'function');
      return { action: 'installed', extensionName: 'agent-sandbox', extensionType: 'Microsoft.AgentSandbox' };
    },
  });
  assert.deepEqual(steps, ['infra-create', 'acns', 'agent-sandbox']);
  assert.deepEqual(receipt.receipt.agentSandboxExtension, {
    action: 'installed', extensionName: 'agent-sandbox', extensionType: 'Microsoft.AgentSandbox',
  });
});

test('Entra application preflight does not add a subscription flag to az ad app show', async () => {
  const calls = [];
  const routing = { bootstrapIdentityRouting: true, gatewayNamespace: 'agentweaver-gateway',
    gatewaySecurityPolicy: 'baseline', upstreamClientId: ids.subscriptionId };
  const azure = fakeAzure({}, calls);
  await deploy({ ...fixture, ...routing, execute: true }, {
    sourceResolver: () => source,
    execAz(args, options) {
      if (args.slice(0, 3).join(' ') === 'ad app show') {
        calls.push(args);
        return { status: 0, stdout: '{}', stderr: '' };
      }
      return azure(args, options);
    },
    preflightIdentityBrokerRegistration(config, { execAz }) {
      execAz(['ad', 'app', 'show', '--id', config.upstreamClientId, '-o', 'json']);
      return { callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
        registrationReady: true, mutationExecuted: false };
    },
    initializeIdentityRouting: () => ({ routingConfigured: true, runtimeVerified: false }),
  });
  const applicationRead = calls.find(args => args.slice(0, 3).join(' ') === 'ad app show');
  assert.ok(applicationRead);
  assert.ok(!applicationRead.includes('--subscription'));
});

test('certificate-only routing stage is passed only through the guarded identity-routing operation', async () => {
  const routing = { bootstrapIdentityRouting: true, identityRoutingCertificatesOnly: true,
    gatewayNamespace: 'agentweaver-gateway', gatewaySecurityPolicy: 'baseline',
    upstreamClientId: ids.subscriptionId, registerBrokerCallback: true,
    confirmBrokerCallback: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc' };
  const result = await deploy({ ...fixture, ...routing, execute: true }, {
    sourceResolver: () => source, execAz: fakeAzure(),
    preflightIdentityBrokerRegistration(config) {
      assert.equal(config.registerBrokerCallback, true);
      assert.equal(config.confirmBrokerCallback, routing.confirmBrokerCallback);
      return {
      callbackUri: 'https://agentweaver.test.eastus2.aksapp.io/signin-oidc',
      registrationReady: true, mutationExecuted: true,
      };
    },
    initializeIdentityRouting(config) {
      assert.equal(config.identityRoutingCertificatesOnly, true);
      assert.equal(config.registerBrokerCallback, true);
      return { certificatesConfigured: true, routingConfigured: false, runtimeVerified: false };
    },
  });
  assert.equal(result.receipt.identityRouting.certificatesConfigured, true);
  assert.equal(result.receipt.identityRouting.routingConfigured, false);
});

test('Broker preflight failure stops before what-if and infrastructure mutation', async () => {
  const calls = [];
  const routing = { bootstrapIdentityRouting: true, gatewayNamespace: 'agentweaver-gateway',
    gatewaySecurityPolicy: 'baseline', upstreamClientId: ids.subscriptionId };
  await assert.rejects(deploy({ ...fixture, ...routing, execute: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
    preflightIdentityBrokerRegistration() {
      throw new Error('The exact Entra application is not ready');
    },
  }), /The exact Entra application is not ready/);
  assert.ok(!calls.some(args => args.slice(0, 3).join(' ') === 'deployment group what-if'));
  assert.ok(!calls.some(args => args.slice(0, 3).join(' ') === 'deployment group create'));
});

test('deployment checks the approved account and resource group before what-if and create', async () => {
  const calls = [];
  const result = await deploy({ ...fixture, execute: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
    bootstrapNamespace: () => { throw new Error('namespace bootstrap must be a separate authorized action'); },
    initializeIdentityPostgres: () => { throw new Error('unexpected PostgreSQL bootstrap'); },
  });
  assert.equal(result.executed, true);
  assert.equal(result.receipt.sourceHash, source.sourceHash);
  assert.equal(result.receipt.sourceTree, source.sourceTree);
  assert.equal(result.receipt.foundationProbeIdentity.principalObjectId,
    deploymentOutputs.foundationProbeIdentity.value.principalObjectId);
  assert.equal(result.receipt.operatorRoleAssignmentId, undefined);
  assert.deepEqual(calls.map(args => args.slice(0, 3)), [
    ['account', 'show', '-o'], ['group', 'show', '--name'],
    ['aks', 'show', '--resource-group'], ['aks', 'show', '--resource-group'],
    ['resource', 'show', '--ids'],
    ['deployment', 'group', 'what-if'], ['deployment', 'group', 'create'], ['aks', 'show', '--resource-group'],
    ['aks', 'show', '--resource-group'], ['resource', 'show', '--ids'],
    ['aks', 'update', '--resource-group'], ['aks', 'show', '--resource-group'],
  ]);
  assert.deepEqual(result.receipt.azureMonitorAddon, { action: 'adopted',
    workspaceResourceId: deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId });
  assert.ok(!calls.some(args => args[0] === 'role' && args[1] === 'assignment' && args[2] === 'list'));
  const deploymentArgs = calls.find(args => args[0] === 'deployment' && args[2] === 'create');
  assert.ok(!deploymentArgs.some(arg => arg.startsWith('operatorObjectId=') ||
    arg.startsWith('operatorRoleAssignmentName=')));
  for (const args of calls) assert.equal(args[args.indexOf('--subscription') + 1], ids.subscriptionId);
});

test('explicit PostgreSQL bootstrap uses exact deployment identities without namespace bootstrap', async () => {
  const calls = [];
  const steps = [];
  const result = await deploy({ ...fixture, execute: true, bootstrapIdentityPostgres: true }, {
    sourceResolver: () => source,
    execAz: fakeAzure({}, calls),
    bootstrapNamespace: () => { throw new Error('namespace bootstrap must be a separate authorized action'); },
    initializeIdentityPostgres: options => {
      steps.push('postgres');
      assert.deepEqual(options, {
        repoRoot: fixture.repoRoot,
        resourceGroup: fixture.resourceGroup,
        subscriptionId: ids.subscriptionId,
        tenantId: ids.tenantId,
        clusterName: 'agentweaver-aks',
        postgresHost: deploymentOutputs.foundationResources.value.postgresHost,
        adminUsername: source.postgresEntraAdminPrincipalName,
        runtimePrincipalObjectId: deploymentOutputs.identityBrokerRuntimeIdentity.value.principalObjectId,
        migrationPrincipalObjectId: deploymentOutputs.identityBrokerMigrationIdentity.value.principalObjectId,
      });
      return { database: 'agentweaver', schema: 'identity_broker' };
    },
  });
  assert.deepEqual(steps, ['postgres']);
  assert.deepEqual(result.receipt.identityPostgresBootstrap,
    { database: 'agentweaver', schema: 'identity_broker' });
});

test('identity PostgreSQL bootstrap supports guarded AKS-only redeployment without replacing P0 resources', async () => {
  const aksSource = {
    ...source,
    scope: 'aks-only',
    template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json',
  };
  const calls = [];
  const steps = [];
  const result = await deploy({ ...fixture, template: aksSource.template ?? 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json',
    execute: true, bootstrapIdentityPostgres: true }, {
    sourceResolver: () => aksSource,
    execAz: fakeAzure({}, calls),
    bootstrapNamespace: () => { throw new Error('namespace bootstrap must be a separate authorized action'); },
    initializeIdentityPostgres: options => {
      steps.push('postgres');
      assert.deepEqual(options, {
        repoRoot: fixture.repoRoot,
        resourceGroup: fixture.resourceGroup,
        subscriptionId: ids.subscriptionId,
        tenantId: ids.tenantId,
        clusterName: 'agentweaver-aks',
        postgresHost: 'agentweaver-pg.postgres.database.azure.com',
        adminUsername: source.postgresEntraAdminPrincipalName,
        runtimePrincipalObjectId: deploymentOutputs.identityBrokerRuntimeIdentity.value.principalObjectId,
        migrationPrincipalObjectId: deploymentOutputs.identityBrokerMigrationIdentity.value.principalObjectId,
      });
      return { database: 'agentweaver', schema: 'identity_broker', cleanup: { podRemoved: true } };
    },
  });
  assert.deepEqual(steps, ['postgres']);
  assert.equal(result.receipt.scope, 'aks-only');
  assert.equal(result.receipt.identityPostgresBootstrap.cleanup.podRemoved, true);
  assert.ok(!calls.some(args => args[0] === 'postgres' && args[1] === 'flexible-server' && args[2] === 'show'));
  assert.ok(calls.some(args => args[0] === 'identity' && args[1] === 'show'));
  assert.ok(!calls.some(args => args[0] === 'deployment' && args[2] === 'create' &&
    args.includes('infra/bicep/main.bicep')));
  assert.ok(calls.some(args => args[0] === 'deployment' && args[2] === 'create' &&
    args.includes('infra/bicep/aks-redeploy.bicep')));
});

test('source/account/ownership/plan/deployment failures never report a deployment receipt', async () => {
  for (const overrides of [
    { account: { id: 'wrong', tenantId: ids.tenantId, state: 'Enabled' } },
    { account: { id: ids.subscriptionId, tenantId: 'wrong', state: 'Enabled' } },
    { group: { tags: null } },
    { group: { tags: { ...tags, 'agentweaver:owner': 'other' } } },
    { groupResult: { status: 1, stderr: '(AuthorizationFailed)', stdout: '' } },
    { groupResult: { status: 1, stderr: '(ResourceGroupNotFound)', stdout: '' } },
    { groupResult: { status: 0, stderr: '', stdout: 'malformed' } },
    { whatIf: { status: 1, stderr: 'AccessDenied', stdout: '' } },
  ]) {
    const calls = [];
    await assert.rejects(deploy({ ...fixture, execute: true },
      { sourceResolver: () => source, execAz: fakeAzure(overrides, calls) }));
    assert.ok(!calls.some(args => args[2] === 'create'));
  }
  await assert.rejects(deploy({ ...fixture, execute: true }, {
    sourceResolver: () => { throw new Error('changed input'); }, execAz: () => { throw new Error('unexpected'); },
  }), /changed input/);
  await assert.rejects(deploy({ ...fixture, execute: true }, { sourceResolver: () => source,
    execAz: fakeAzure({ create: { status: 0, stdout: '{"properties":{"provisioningState":"Failed"}}' } }) }),
  /source-bound/);
});

test('guarded infrastructure deployment grants no human AKS access or namespace bootstrap', async () => {
  const scopedSource = {
    ...source, scope: 'aks-only', template: 'infra/bicep/aks-redeploy.bicep',
    parametersFile: 'infra/bicep/parameters/p0-aks-redeploy.approved.json',
  };
  const scenarios = [
    { config: fixture, source, scope: 'infrastructure-only' },
    {
      config: { ...fixture, template: scopedSource.template, parametersFile: scopedSource.parametersFile },
      source: scopedSource,
      scope: 'aks-only',
    },
  ];
  for (const scenario of scenarios) {
    const calls = [];
    const result = await deploy({ ...scenario.config, execute: true }, {
      sourceResolver: () => scenario.source,
      execAz: fakeAzure({}, calls),
      bootstrapNamespace: () => { throw new Error('namespace bootstrap must be a separate authorized action'); },
    });
    assert.equal(result.receipt.scope, scenario.scope);
    assert.equal(result.receipt.operatorRoleAssignmentId, undefined);
    const create = calls.find(args => args[0] === 'deployment' && args[2] === 'create');
    assert.ok(create);
    assert.ok(!create.some(arg => arg.startsWith('operatorObjectId=') ||
      arg.startsWith('operatorRoleAssignmentName=')));
    assert.ok(!calls.some(args => args[0] === 'role' && args[1] === 'assignment' && args[2] === 'list'));
  }
});

test('changed inputs after what-if never reach create', async () => {
  for (const change of [{ sourceHash: 'c'.repeat(64) }, { sourceTree: 'd'.repeat(40) }]) {
    let resolves = 0;
    const calls = [];
    await assert.rejects(deploy({ ...fixture, execute: true }, {
      sourceResolver: () => (++resolves === 1 ? source : { ...source, ...change }),
      execAz: fakeAzure({}, calls),
    }), /changed after what-if/);
    assert.ok(!calls.some(args => args[2] === 'create'));
  }
});

test('deployment cannot publish a source-bound receipt with missing or substituted Git tree', async () => {
  for (const value of [undefined, source.sourceHash, 'd'.repeat(40)]) {
    await assert.rejects(deploy({ ...fixture, execute: true }, { sourceResolver: () => source,
      execAz: fakeAzure({ create: { status: 0, stdout: JSON.stringify({
        id: `${fixture.groupId}/providers/Microsoft.Resources/deployments/${fixture.deploymentName}`,
        properties: { provisioningState: 'Succeeded', outputs: {
          ...deploymentOutputs, sourceTree: { value },
        } },
      }) } }),
    }), /source-bound/);
  }
});

test('deployment receipt rejects substituted resources, identity, workspace and deployment scope', async () => {
  const valid = { id: `${fixture.groupId}/providers/Microsoft.Resources/deployments/${fixture.deploymentName}`,
    properties: { provisioningState: 'Succeeded', outputs: deploymentOutputs } };
  const variants = [
    { ...valid, id: valid.id.replace(fixture.groupId, `${fixture.groupId}-other`) },
    { ...valid, properties: { ...valid.properties, outputs: { ...deploymentOutputs, foundationProbeIdentity: undefined } } },
    { ...valid, properties: { ...valid.properties, outputs: { ...deploymentOutputs, monitorWorkspaceId: { value: fixture.groupId } } } },
  ];
  for (const response of variants) {
    const execAz = fakeAzure({ create: { status: 0, stdout: JSON.stringify(response) } });
    await assert.rejects(deploy({ ...fixture, execute: true }, { sourceResolver: () => source, execAz }));
  }
});

test('AKS-only deployment enables the missing Azure Monitor add-on with the install workspace and no AMPLS argument', async () => {
  const workspace = deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId;
  const calls = [];
  let enabled = false;
  const az = fakeAzure({}, calls);
  const result = await deploy({ ...fixture, execute: true }, {
    sourceResolver: () => ({ ...source, scope: 'aks-only' }),
    execAz(args, options) {
      if (args[1] === 'enable-addons') enabled = true;
      if (args.includes('addonProfiles.omsagent') && !enabled) return { status: 0, stdout: '', stderr: '' };
      return az(args, options);
    },
  });
  const enable = calls.find(args => args[1] === 'enable-addons');
  assert.deepEqual(enable, ['aks', 'enable-addons', '--resource-group', 'agentweaver', '--name', 'agentweaver-aks',
    '--addons', 'monitoring', '--workspace-resource-id', workspace, '--enable-msi-auth-for-monitoring',
    '-o', 'none', '--subscription', ids.subscriptionId]);
  assert.ok(calls.indexOf(enable) > calls.findIndex(args => args[2] === 'create'));
  assert.deepEqual(result.receipt.azureMonitorAddon, { workspaceResourceId: workspace, action: 'enabled' });
});

test('Azure Monitor add-on step skips a canary-region cluster whose workspace is outside a canary region', () => {
  const workspace = deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId;
  const target = { resourceGroup: 'agentweaver', subscriptionId: ids.subscriptionId };
  const disabled = { status: 0, stdout: '', stderr: '' };
  const at = location => ({ status: 0, stdout: `${location}\n`, stderr: '' });
  for (const cluster of ['eastus2euap', 'centraluseuap']) {
    const calls = [];
    const warnings = [];
    const result = ensureAzureMonitorAddon(target, fakeAzure({ monitoringAddon: disabled,
      clusterLocation: at(cluster), workspaceLocation: at('eastus2') }, calls), line => warnings.push(line));
    assert.deepEqual(result, { workspaceResourceId: workspace, action: 'unsupported-region',
      clusterLocation: cluster, workspaceLocation: 'eastus2' });
    assert.ok(!calls.some(args => args[1] === 'enable-addons'));
    assert.match(warnings.join('\n'), /skipped: .*canary region.*not collected/);
  }
  for (const [cluster, workspaceRegion] of [['eastus2euap', 'eastus2euap'], ['eastus2', 'eastus2']]) {
    const calls = [];
    let enabled = false;
    const az = fakeAzure({ clusterLocation: at(cluster), workspaceLocation: at(workspaceRegion) }, calls);
    const result = ensureAzureMonitorAddon(target, (args, options) => {
      if (args[1] === 'enable-addons') enabled = true;
      if (args.includes('addonProfiles.omsagent') && !enabled) return disabled;
      return az(args, options);
    }, () => assert.fail('unexpected warning'));
    assert.equal(result.action, 'enabled');
    assert.ok(calls.some(args => args[1] === 'enable-addons'));
  }
  for (const overrides of [{ clusterLocation: at('') }, { workspaceLocation: { status: 1, stdout: '', stderr: 'denied' } }]) {
    const calls = [];
    assert.throws(() => ensureAzureMonitorAddon(target, fakeAzure({ monitoringAddon: disabled, ...overrides }, calls)),
      /Could not read the (AKS cluster|Log Analytics workspace) location/);
    assert.ok(!calls.some(args => args[1] === 'enable-addons'));
  }
});

test('Azure Monitor add-on step stops on another workspace, shared-key auth, or a failed enable', () => {
  const workspace = deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId;
  const target = { resourceGroup: 'agentweaver', subscriptionId: ids.subscriptionId };
  const profile = config => ({ status: 0, stdout: JSON.stringify({ enabled: true, config }), stderr: '' });
  const cases = [
    [profile({ logAnalyticsWorkspaceResourceID: `${workspace}-other`, useAADAuth: 'true' }), /another workspace/],
    [profile({ logAnalyticsWorkspaceResourceID: workspace.toUpperCase() }), /shared-key/],
  ];
  for (const [read, message] of cases) {
    const calls = [];
    assert.throws(() => ensureAzureMonitorAddon(target, fakeAzure({ monitoringAddon: read }, calls)), message);
    assert.ok(!calls.some(args => args[1] === 'enable-addons'));
  }
  const disabled = { status: 0, stdout: '{"enabled":false}', stderr: '' };
  assert.throws(() => ensureAzureMonitorAddon(target, fakeAzure({ monitoringAddon: disabled })),
    /does not show the add-on as enabled/);
  assert.throws(() => ensureAzureMonitorAddon(target, fakeAzure({ monitoringAddon: disabled,
    enableAddons: { status: 1, stdout: '', stderr: 'AuthorizationFailed' } })), /enable-addons failed: AuthorizationFailed/);
  const token = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.c2lnbmF0dXJlc2lnbmF0dXJl';
  return assert.rejects(deploy({ ...fixture, execute: true }, { sourceResolver: () => source,
    execAz: fakeAzure({ monitoringAddon: disabled, enableAddons: { status: 1, stdout: '', stderr: `denied ${token}` } }) }),
  error => /succeeded, but Azure Monitor add-on setup failed: .*\[redacted\]/.test(error.message) && !error.message.includes(token));
});

test('container network logs require the exact supported workspace and verify ACNS observability', () => {
  const workspace = deploymentOutputs.foundationResources.value.monitorWorkspaceResourceId;
  const target = { resourceGroup: 'agentweaver', subscriptionId: ids.subscriptionId };
  const calls = [];
  const result = ensureContainerNetworkLogs(target, 'allowed', {
    workspaceResourceId: workspace, action: 'adopted',
  }, fakeAzure({}, calls));
  assert.deepEqual(result, { workspaceResourceId: workspace, action: 'enabled' });
  const update = calls.find(args => args[0] === 'aks' && args[1] === 'update');
  assert.deepEqual(update, ['aks', 'update', '--resource-group', 'agentweaver', '--name', 'agentweaver-aks',
    '--enable-acns', '--enable-container-network-logs', '-o', 'none']);
  assert.ok(calls.some(args => args.includes('[networkProfile.advancedNetworking.enabled,' +
    'networkProfile.advancedNetworking.observability.enabled]')));
  assert.throws(() => ensureContainerNetworkLogs(target, 'allowed', {
    workspaceResourceId: `${workspace}-other`, action: 'adopted',
  }, fakeAzure({}, [])), /requires the install Log Analytics workspace/);
  const unsupportedCalls = [];
  assert.throws(() => ensureContainerNetworkLogs(target, 'denied', {
    workspaceResourceId: workspace, action: 'unsupported-region',
  }, fakeAzure({}, unsupportedCalls)), /unavailable for this cluster and workspace region pair/);
  assert.ok(!unsupportedCalls.some(args => args[1] === 'update'));
});

test('container network logs disable by default without changing the Azure Monitor add-on', () => {
  const calls = [];
  assert.deepEqual(ensureContainerNetworkLogs({ resourceGroup: 'agentweaver' }, 'off', undefined,
    fakeAzure({}, calls)), { workspaceResourceId: undefined, action: 'disabled' });
  assert.deepEqual(calls, [[
    'aks', 'update', '--resource-group', 'agentweaver', '--name', 'agentweaver-aks',
    '--disable-container-network-logs', '-o', 'none',
  ]]);
});

test('runtime identity setup deploys the template for the selected target and records the five identities', async () => {
  const issuer = deploymentOutputs.oidcIssuerUrl.value;
  const services = ['projects-config', 'environment', 'knowledge', 'events-and-sessions', 'orchestrator'];
  const identities = services.map((name, i) => ({ name, namespace: 'agentweaver', serviceAccount: name,
    clientId: `${i}0000000-0000-4000-8000-000000000000`, principalObjectId: `${i}1111111-1111-4111-8111-111111111111`,
    resourceId: `${fixture.groupId}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/agentweaver-id-${name}` }));
  const run = async ({ outputs = { runtimeIdentities: { value: identities }, oidcIssuerUrl: { value: issuer } },
    groupLocation = 'eastus2' } = {}) => {
    const calls = [];
    const az = fakeAzure({ group: { location: groupLocation } }, calls);
    const promise = deploy({ ...fixture, execute: true, bootstrapRuntimeIdentities: true }, {
      sourceResolver: () => ({ ...source, scope: 'aks-only' }),
      execAz(args, options) {
        if (args.includes('infra/bicep/p1-runtime-identities.bicep')) {
          calls.push(args);
          return { status: 0, stdout: JSON.stringify({ properties: { provisioningState: 'Succeeded', outputs } }), stderr: '' };
        }
        return az(args, options);
      },
    });
    return { promise, calls };
  };

  const { promise, calls } = await run();
  const result = await promise;
  const create = calls.find(args => args.includes('infra/bicep/p1-runtime-identities.bicep'));
  assert.deepEqual(create, ['deployment', 'group', 'create', '--resource-group', 'agentweaver',
    '--name', 'agentweaver-p1-runtime-identities', '--template-file', 'infra/bicep/p1-runtime-identities.bicep',
    '--parameters', 'namePrefix=agentweaver', `tags=${JSON.stringify(tags)}`, `sourceSha=${source.sha}`,
    '--mode', 'Incremental', '-o', 'json', '--subscription', ids.subscriptionId]);
  assert.deepEqual(result.receipt.runtimeIdentities.map(identity => identity.name), services);
  assert.equal(result.receipt.runtimeIdentities[0].clientId, identities[0].clientId);

  const swapped = [identities[1], identities[0], ...identities.slice(2)];
  for (const outputs of [
    { runtimeIdentities: { value: swapped }, oidcIssuerUrl: { value: issuer } },
    { runtimeIdentities: { value: identities }, oidcIssuerUrl: { value: `${issuer}other/` } },
  ]) {
    await assert.rejects((await run({ outputs })).promise, /runtime identity setup failed: .*five service identities/);
  }
  const moved = await run({ groupLocation: 'westus2' });
  await assert.rejects(moved.promise, /runtime identity setup failed: .*differs from the resource group location/);
  assert.ok(!moved.calls.some(args => args.includes('infra/bicep/p1-runtime-identities.bicep')));
  await assert.rejects(deploy({ ...fixture, bootstrapRuntimeIdentities: true }, { sourceResolver: () => source }),
    /requires the reviewed AKS-only template/);
});
