import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  EXTENSION_NAME,
  EXTENSION_TYPE,
  KATA_V1_HANDLER,
  KATA_V1_NODE_LABEL,
  KATA_V1_RUNTIME_CLASS,
  KATA_V2_HANDLER,
  KATA_V2_NODE_LABEL,
  KATA_V2_RUNTIME_CLASS,
  SANDBOX_CRDS,
  installAgentSandboxExtension,
  projectDeploymentList,
  projectPodList,
} from '../lib/agent-sandbox-extension.mjs';
import { run } from '../lib/exec.mjs';
import { ids } from './fixtures/target.mjs';

const ok = value => ({ status: 0, stdout: JSON.stringify(value), stderr: '' });

function makeCluster({
  resourceGroup = 'agentweaver',
  fqdn = `${resourceGroup}-aks-test.hcp.eastus2euap.azmk8s.io`,
  kubernetesVersion = '1.35.0',
  identity = { type: 'SystemAssigned', principalId: '66666666-6666-6666-6666-666666666666' },
} = {}) {
  return {
    id: `/subscriptions/${ids.subscriptionId}/resourceGroups/${resourceGroup}` +
      `/providers/Microsoft.ContainerService/managedClusters/${resourceGroup}-aks`,
    fqdn,
    currentKubernetesVersion: kubernetesVersion,
    identity,
  };
}

function makeExtension({
  name = EXTENSION_NAME,
  extensionType = 'microsoft.agentsandbox',
  provisioningState = 'Succeeded',
  version = '1.0.7',
  currentVersion = version,
  autoUpgradeMinorVersion = true,
  autoUpgradeMode = autoUpgradeMinorVersion ? 'compatible' : 'none',
} = {}) {
  return {
    name,
    extensionType,
    provisioningState,
    version,
    currentVersion,
    autoUpgradeMinorVersion,
    autoUpgradeMode,
  };
}

function makeKube({
  server = 'https://agentweaver-aks-test.hcp.eastus2euap.azmk8s.io:443',
  runtimeClassName = KATA_V2_RUNTIME_CLASS,
  runtimeHandler = KATA_V2_HANDLER,
  nodeLabel = KATA_V2_NODE_LABEL,
  runtimeClassMissing = false,
  nodeSelector = { [nodeLabel]: 'true' },
  nodes = [{
    metadata: { name: 'aks-kata-1', labels: { [nodeLabel]: 'true' } },
    spec: { unschedulable: false },
    status: { conditions: [{ type: 'Ready', status: 'True' }] },
  }],
  deploymentsByNamespace = {
    'agent-sandbox-system': [{
      metadata: {
        name: 'agent-sandbox-controller',
        labels: { 'app.kubernetes.io/name': 'agent-sandbox', 'app.kubernetes.io/managed-by': 'Helm' },
      },
      spec: { replicas: 1, selector: { matchLabels: { 'app.kubernetes.io/name': 'agent-sandbox' } } },
      status: { readyReplicas: 1, availableReplicas: 1 },
    }],
    'kube-system': [],
  },
  podsByNamespace = {
    'agent-sandbox-system': [{
      metadata: { name: 'agent-sandbox-controller-0', labels: { 'app.kubernetes.io/name': 'agent-sandbox' } },
      status: { phase: 'Running', conditions: [{ type: 'Ready', status: 'True' }] },
    }],
    'kube-system': [],
  },
  existingCrdsBeforeInstall = [],
  crdsAfterInstall = SANDBOX_CRDS,
  unestablishedCrds = [],
  crdRawOverride,
} = {}) {
  let installed = false;
  return {
    markInstalled() { installed = true; },
    execKubelogin: () => ok({}),
    execKubectl(args) {
      if (args.includes('can-i')) return { status: 0, stdout: 'yes\n', stderr: '' };
      if (args.includes('config') && args.includes('view')) return { status: 0, stdout: `${server}\n`, stderr: '' };
      if (args.includes('runtimeclass')) {
        if (runtimeClassMissing) return { status: 0, stdout: '', stderr: '' };
        return ok({
          metadata: { name: runtimeClassName },
          handler: runtimeHandler,
          scheduling: { nodeSelector },
        });
      }
      if (args.includes('nodes')) return ok({ items: nodes });
      if (args.includes('deployments')) {
        const ns = args[args.indexOf('--namespace') + 1];
        const items = installed
          ? (deploymentsByNamespace[ns] ?? [])
          : (deploymentsByNamespace[ns] ?? []).filter(d => !d.metadata?.labels?.['app.kubernetes.io/managed-by']);
        return ok({ items });
      }
      if (args.includes('pods')) {
        const ns = args[args.indexOf('--namespace') + 1];
        return ok({ items: podsByNamespace[ns] ?? [] });
      }
      if (args.includes('crd')) {
        if (crdRawOverride) return crdRawOverride;
        const crdName = args[args.indexOf('crd') + 1];
        const active = installed ? crdsAfterInstall : existingCrdsBeforeInstall;
        if (!active.includes(crdName)) return { status: 0, stdout: '', stderr: '' };
        const status = unestablishedCrds.includes(crdName) ? 'False' : 'True';
        return ok({ metadata: { name: crdName }, status: { conditions: [{ type: 'Established', status }] } });
      }
      throw new Error(`Unexpected kubectl call: ${args.join(' ')}`);
    },
  };
}

test('generic path requires Kata v2, Kubernetes >= 1.35, managed identity, and installs service default', () => {
  const azCalls = [];
  const kube = makeKube();
  const receipt = installAgentSandboxExtension({
    resourceGroup: 'agentweaver',
    subscriptionId: ids.subscriptionId,
    execAz(args) {
      azCalls.push(args);
      if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
      if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
      if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([]);
      if (args[0] === 'k8s-extension' && args[1] === 'create') {
        kube.markInstalled();
        return ok(makeExtension({ version: '1.0.8' }));
      }
      if (args[0] === 'k8s-extension' && args[1] === 'show') return ok(makeExtension({ version: '1.0.8' }));
      throw new Error(`Unexpected az call: ${args.join(' ')}`);
    },
    execKubelogin: kube.execKubelogin,
    execKubectl: kube.execKubectl,
  });

  const createArgs = azCalls.find(args => args[0] === 'k8s-extension' && args[1] === 'create');
  assert.ok(createArgs);
  assert.ok(createArgs.includes(EXTENSION_NAME));
  assert.ok(createArgs.includes(EXTENSION_TYPE));
  assert.ok(!createArgs.includes('--version'));
  assert.ok(!createArgs.includes('--auto-upgrade-mode'));
  assert.equal(receipt.action, 'installed');
  assert.equal(receipt.kataProfile, 'kata-v2');
  assert.equal(receipt.runtimeClassName, KATA_V2_RUNTIME_CLASS);
  assert.equal(receipt.version, '1.0.8');
  assert.deepEqual(receipt.sandboxApis, SANDBOX_CRDS);
});

test('awwus2np01 opts in on existing Kata v1 with version 1.0.7 and auto upgrades disabled', () => {
  const azCalls = [];
  const kube = makeKube({
    server: 'https://awwus2np01-aks-88n4s6n7.hcp.westus2.azmk8s.io:443',
    runtimeClassName: KATA_V1_RUNTIME_CLASS,
    runtimeHandler: KATA_V1_HANDLER,
    nodeLabel: KATA_V1_NODE_LABEL,
  });
  const liveCliExtension = makeExtension({
    extensionType: 'microsoft.agentsandbox',
    version: '1.0.7',
    currentVersion: '1.0.7',
    autoUpgradeMinorVersion: false,
    autoUpgradeMode: 'none',
  });
  const receipt = installAgentSandboxExtension({
    resourceGroup: 'awwus2np01',
    subscriptionId: ids.subscriptionId,
    execAz(args) {
      azCalls.push(args);
      if (args[0] === 'aks' && args[1] === 'show') {
        return ok(makeCluster({
          resourceGroup: 'awwus2np01',
          fqdn: 'awwus2np01-aks-88n4s6n7.hcp.westus2.azmk8s.io',
        }));
      }
      if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
      if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([]);
      if (args[0] === 'k8s-extension' && args[1] === 'create') {
        kube.markInstalled();
        return ok(liveCliExtension);
      }
      if (args[0] === 'k8s-extension' && args[1] === 'show') {
        return ok(liveCliExtension);
      }
      throw new Error(`Unexpected az call: ${args.join(' ')}`);
    },
    execKubelogin: kube.execKubelogin,
    execKubectl: kube.execKubectl,
  });

  const createArgs = azCalls.find(args => args[0] === 'k8s-extension' && args[1] === 'create');
  assert.equal(createArgs[createArgs.indexOf('--version') + 1], '1.0.7');
  assert.equal(createArgs[createArgs.indexOf('--auto-upgrade-mode') + 1], 'none');
  assert.equal(receipt.action, 'installed');
  assert.equal(receipt.extensionType, EXTENSION_TYPE);
  assert.equal(receipt.kataProfile, 'kata-v1-test-exception');
  assert.equal(receipt.runtimeClassName, KATA_V1_RUNTIME_CLASS);
  assert.equal(receipt.version, '1.0.7');
  assert.equal(receipt.autoUpgradeMinorVersion, false);
  assert.equal(receipt.autoUpgradeMode, 'none');
});

test('reuses existing healthy Microsoft.AgentSandbox extension without calling create', () => {
  const azCalls = [];
  const kube = makeKube();
  kube.markInstalled();
  const receipt = installAgentSandboxExtension({
    resourceGroup: 'agentweaver',
    subscriptionId: ids.subscriptionId,
    execAz(args) {
      azCalls.push(args);
      if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
      if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
      if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([makeExtension({ version: '1.0.7' })]);
      if (args[0] === 'k8s-extension' && args[1] === 'show') return ok(makeExtension({ version: '1.0.7' }));
      throw new Error(`Unexpected az call: ${args.join(' ')}`);
    },
    execKubelogin: kube.execKubelogin,
    execKubectl: kube.execKubectl,
  });

  assert.equal(receipt.action, 'reused');
  assert.ok(!azCalls.some(args => args[0] === 'k8s-extension' && args[1] === 'create'));
});

test('fails closed on missing managed identity, Kubernetes < 1.35, missing/wrong RuntimeClass, or no ready capable nodes', () => {
  const cases = [
    ['managed identity', { cluster: makeCluster({ identity: { type: 'None' } }) }, /managed identity/],
    ['Kubernetes 1.34', { cluster: makeCluster({ kubernetesVersion: '1.34.9' }) }, /1\.35 or later/],
    ['missing RuntimeClass', { kube: makeKube({ runtimeClassMissing: true }) }, /RuntimeClass\/kata-vm-isolation-v2 is missing/],
    ['wrong RuntimeClass handler', { kube: makeKube({ runtimeHandler: 'kata' }) }, /handler is "kata", expected "kata-v2"/],
    ['missing Kata v2 nodeSelector capability', { kube: makeKube({ nodeSelector: { 'kubernetes.azure.com/kata-vm-isolation': 'true' } }) }, /must select nodes with kubernetes\.azure\.com\/kata-vm-isolation-v2=true/],
    ['node missing real Kata v2 capability label', { kube: makeKube({ nodes: [{ metadata: { name: 'aks-kata-1', labels: {} }, spec: { unschedulable: false }, status: { conditions: [{ type: 'Ready', status: 'True' }] } }] }) }, /No Ready, schedulable node/],
    ['no ready Kata nodes', { kube: makeKube({ nodes: [] }) }, /No Ready, schedulable node/],
  ];

  for (const [label, { cluster = makeCluster(), kube = makeKube() }, pattern] of cases) {
    const azCalls = [];
    assert.throws(() => installAgentSandboxExtension({
      resourceGroup: 'agentweaver',
      subscriptionId: ids.subscriptionId,
      execAz(args) {
        azCalls.push(args);
        if (args[0] === 'aks' && args[1] === 'show') return ok(cluster);
        if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
        if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([]);
        throw new Error(`Unexpected az call (${label}): ${args.join(' ')}`);
      },
      execKubelogin: kube.execKubelogin,
      execKubectl: kube.execKubectl,
    }), pattern, label);
    assert.ok(!azCalls.some(args => args[0] === 'k8s-extension' && args[1] === 'create'), label);
  }
});

test('permits create with compatible retained CRDs and performs no Kubernetes writes', () => {
  const azCalls = [];
  const kubeCalls = [];
  const kube = makeKube({ existingCrdsBeforeInstall: SANDBOX_CRDS });
  const receipt = installAgentSandboxExtension({
    resourceGroup: 'agentweaver',
    subscriptionId: ids.subscriptionId,
    execAz(args) {
      azCalls.push(args);
      if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
      if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
      if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([]);
      if (args[0] === 'k8s-extension' && args[1] === 'create') {
        kube.markInstalled();
        return ok(makeExtension({ version: '1.0.8' }));
      }
      if (args[0] === 'k8s-extension' && args[1] === 'show') return ok(makeExtension({ version: '1.0.8' }));
      throw new Error(`Unexpected az call: ${args.join(' ')}`);
    },
    execKubelogin: kube.execKubelogin,
    execKubectl(args, options) {
      kubeCalls.push(args);
      return kube.execKubectl(args, options);
    },
  });

  assert.equal(receipt.action, 'installed');
  assert.ok(azCalls.some(args => args[0] === 'k8s-extension' && args[1] === 'create'));
  assert.ok(!kubeCalls.some(args => args.some(a => ['apply', 'create', 'patch', 'delete', 'replace'].includes(a))));
});

test('fails closed on legacy upstream controller, mixed ownership, unestablished retained CRDs, and ambiguous reads', () => {
  const cases = [
    ['upstream controller', {
      kube: makeKube({
        deploymentsByNamespace: {
          'agent-sandbox-system': [{
            metadata: { name: 'agent-sandbox-controller', labels: { 'app.kubernetes.io/name': 'agent-sandbox' } },
          }],
          'kube-system': [],
        },
      }),
    }, /upstream or legacy Agent Sandbox controller.*Pause Sandbox writers/],
    ['unestablished retained CRD', {
      kube: makeKube({
        existingCrdsBeforeInstall: SANDBOX_CRDS,
        unestablishedCrds: ['sandboxes.agents.x-k8s.io'],
      }),
    }, /Retained Agent Sandbox CRDs are not Established/],
    ['wrong extension type on agent-sandbox name', {
      extensions: [makeExtension({ extensionType: 'Contoso.Other' })],
    }, /Unexpected Agent Sandbox extension identity/],
    ['ambiguous k8s-extension list', {
      listRaw: { status: 0, stdout: 'not-json', stderr: '' },
    }, /malformed JSON/],
    ['ambiguous CRD read', {
      kube: makeKube({ crdRawOverride: { status: 1, stdout: '', stderr: 'connection refused' } }),
    }, /Could not read CRD/],
  ];

  for (const [label, { extensions = [], listRaw, kube = makeKube() }, pattern] of cases) {
    const azCalls = [];
    assert.throws(() => installAgentSandboxExtension({
      resourceGroup: 'agentweaver',
      subscriptionId: ids.subscriptionId,
      execAz(args) {
        azCalls.push(args);
        if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
        if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
        if (args[0] === 'k8s-extension' && args[1] === 'list') return listRaw ?? ok(extensions);
        throw new Error(`Unexpected az call (${label}): ${args.join(' ')}`);
      },
      execKubelogin: kube.execKubelogin,
      execKubectl: kube.execKubectl,
    }), pattern, label);
    assert.ok(!azCalls.some(args => args[0] === 'k8s-extension' && args[1] === 'create'), label);
  }
});

test('fails closed on unhealthy extension, unready controller, or missing Sandbox API after install', () => {
  const cases = [
    ['unhealthy provisioningState', {
      showExtension: makeExtension({ provisioningState: 'Failed' }),
      kube: makeKube(),
    }, /provisioningState is "Failed"/],
    ['unready controller deployment', {
      showExtension: makeExtension(),
      kube: makeKube({
        deploymentsByNamespace: {
          'agent-sandbox-system': [{
            metadata: {
              name: 'agent-sandbox-controller',
              labels: { 'app.kubernetes.io/name': 'agent-sandbox', 'app.kubernetes.io/managed-by': 'Helm' },
            },
            spec: { replicas: 1, selector: { matchLabels: { 'app.kubernetes.io/name': 'agent-sandbox' } } },
            status: { readyReplicas: 0, availableReplicas: 0 },
          }],
          'kube-system': [],
        },
      }),
    }, /controller deployment.*not ready/],
    ['missing Sandbox CRD', {
      showExtension: makeExtension(),
      kube: makeKube({ crdsAfterInstall: SANDBOX_CRDS.slice(0, 3) }),
    }, /sandboxwarmpools\.extensions\.agents\.x-k8s\.io \(missing\)/],
    ['unestablished Sandbox CRD', {
      showExtension: makeExtension(),
      kube: makeKube({ unestablishedCrds: ['sandboxclaims.extensions.agents.x-k8s.io'] }),
    }, /sandboxclaims\.extensions\.agents\.x-k8s\.io \(not Established\)/],
  ];

  for (const [label, { showExtension, kube }, pattern] of cases) {
    assert.throws(() => installAgentSandboxExtension({
      resourceGroup: 'agentweaver',
      subscriptionId: ids.subscriptionId,
      execAz(args) {
        if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
        if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
        if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([]);
        if (args[0] === 'k8s-extension' && args[1] === 'create') {
          kube.markInstalled();
          return ok(showExtension);
        }
        if (args[0] === 'k8s-extension' && args[1] === 'show') return ok(showExtension);
        throw new Error(`Unexpected az call (${label}): ${args.join(' ')}`);
      },
      execKubelogin: kube.execKubelogin,
      execKubectl: kube.execKubectl,
    }), pattern, label);
  }
});

test('projects Deployment and Pod inventories through exec.mjs without JSON corruption from key= substrings', () => {
    const rawDeployments = {
      items: [
        {
          metadata: {
            name: 'ama-logs',
            labels: { 'app.kubernetes.io/name': 'ama-logs', 'unrelated': 'x' },
            annotations: {
              'kubectl.kubernetes.io/last-applied-configuration': '{"data":"key=abc"}',
            },
          },
          spec: {
            replicas: 1,
            template: {
              spec: {
                containers: [{ name: 'ama-logs', args: ['--config=key=secretvalue'], env: [{ name: 'TOKEN', value: 'secret=1' }] }],
                imagePullSecrets: [{ name: 'regcred' }],
              },
            },
          },
          status: { readyReplicas: 1, availableReplicas: 1 },
        },
        {
          metadata: {
            name: 'agent-sandbox-controller',
            labels: { 'app.kubernetes.io/name': 'agent-sandbox', 'app.kubernetes.io/managed-by': 'Helm' },
            annotations: { 'meta.helm.sh/release-name': 'agent-sandbox', 'unrelated': 'key=foo' },
          },
          spec: {
            replicas: 1,
            selector: { matchLabels: { 'app.kubernetes.io/name': 'agent-sandbox' } },
            template: { spec: { containers: [{ env: [{ name: 'SECRET', value: 'key=bar' }] }] } },
          },
          status: { readyReplicas: 1, availableReplicas: 1 },
        },
      ],
    };
    const projectedDeps = projectDeploymentList(rawDeployments);
    assert.deepEqual(projectedDeps.items[0], {
      metadata: { name: 'ama-logs', labels: { 'app.kubernetes.io/name': 'ama-logs' }, annotations: {} },
    });
    assert.equal(projectedDeps.items[1].spec.template, undefined);
    assert.equal(projectedDeps.items[1].metadata.annotations.unrelated, undefined);

    const rawPods = {
      items: [{
        metadata: {
          name: 'agent-sandbox-controller-0',
          labels: { 'app.kubernetes.io/name': 'agent-sandbox' },
          annotations: { 'secret-note': 'key=baz' },
        },
        spec: {
          containers: [{ env: [{ name: 'API_KEY', value: 'secret=xyz' }] }],
          imagePullSecrets: [{ name: 'regcred' }],
        },
        status: {
          phase: 'Running',
          conditions: [{ type: 'Ready', status: 'True', message: 'key=ignored' }],
        },
      }],
    };
    const projectedPods = projectPodList(rawPods);
    assert.deepEqual(projectedPods, {
      items: [{
        metadata: { name: 'agent-sandbox-controller-0', labels: { 'app.kubernetes.io/name': 'agent-sandbox' } },
        status: { phase: 'Running', conditions: [{ type: 'Ready', status: 'True' }] },
      }],
    });

    const kube = makeKube();
    kube.markInstalled();
    const receipt = installAgentSandboxExtension({
      resourceGroup: 'agentweaver',
      subscriptionId: ids.subscriptionId,
      execAz(args) {
        if (args[0] === 'aks' && args[1] === 'show') return ok(makeCluster());
        if (args[0] === 'aks' && args[1] === 'get-credentials') return ok({});
        if (args[0] === 'k8s-extension' && args[1] === 'list') return ok([makeExtension({ version: '1.0.7' })]);
        if (args[0] === 'k8s-extension' && args[1] === 'show') return ok(makeExtension({ version: '1.0.7' }));
        throw new Error(`Unexpected az call: ${args.join(' ')}`);
      },
      execKubelogin: kube.execKubelogin,
      execKubectl(args, options) {
        if (args.includes('get') && args.includes('deployments')) {
          const ns = args[args.indexOf('--namespace') + 1];
          const payload = ns === 'kube-system' ? rawDeployments : { items: [] };
          return run(process.execPath, ['-e', 'process.stdout.write(process.argv[1])', JSON.stringify(payload)], options);
        }
        if (args.includes('get') && args.includes('pods')) {
          const ns = args[args.indexOf('--namespace') + 1];
          const payload = ns === 'kube-system' ? rawPods : { items: [] };
          return run(process.execPath, ['-e', 'process.stdout.write(process.argv[1])', JSON.stringify(payload)], options);
        }
        return kube.execKubectl(args, options);
      },
    });

    assert.equal(receipt.action, 'reused');
    assert.equal(receipt.controllerDeployment, 'kube-system/agent-sandbox-controller');
});
