import assert from 'node:assert/strict';
import {
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import {
  KataVerificationError,
  transformKataEgressSources,
  verifyKataEgressCapture,
} from '../verify-kata-egress.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
const fixture = path.join(root, 'scripts', 'release', 'tests', 'fixtures', 'kata-egress');
const expectationPath = path.join(fixture, 'expectation.json');
const capturePath = path.join(fixture, 'capture.json');
const expectation = JSON.parse(readFileSync(expectationPath, 'utf8'));
const capture = JSON.parse(readFileSync(capturePath, 'utf8'));

function copy() {
  return [structuredClone(expectation), structuredClone(capture)];
}

function canonicalize(value) {
  if (Array.isArray(value)) return value.map(canonicalize);
  if (value && typeof value === 'object')
    return Object.fromEntries(Object.keys(value).sort().map(key => [key, canonicalize(value[key])]));
  return value;
}

function pinInventory(expected, captured) {
  const inventory = captured.policyInventoryBefore;
  const records = inventory.policies.map(policy => ({
    apiVersion: policy.apiVersion,
    kind: policy.kind,
    namespace: policy.namespace,
    name: policy.name,
    uid: policy.uid,
    resourceVersion: policy.resourceVersion,
    content: canonicalize(JSON.parse(policy.canonicalContent)),
  })).sort((left, right) =>
    `${left.kind}\0${left.namespace}\0${left.name}` <
      `${right.kind}\0${right.namespace}\0${right.name}` ? -1 : 1);
  expected.policy.policyRecordsSha256 = createHash('sha256')
    .update(JSON.stringify(records))
    .digest('hex');
}

function rejects(code, mutate) {
  const [expected, captured] = copy();
  mutate(expected, captured);
  assert.throws(
    () => verifyKataEgressCapture(expected, captured),
    error => error instanceof KataVerificationError && error.code === code,
  );
}

test('the real Kata verifier command replays the exact bounded fixture', () => {
  const run = spawnSync(process.execPath, [
    path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
    '--expectation', expectationPath,
    '--capture', capturePath,
  ], { cwd: root, encoding: 'utf8' });

  assert.equal(run.status, 0, run.stderr);
  const output = JSON.parse(run.stdout);
  assert.equal(output.result, 'passed');
  assert.equal(output.verificationScope, 'offline-capture-replay');
  assert.equal(output.liveVerification, 'not-claimed');
  assert.equal(output.captureClass, 'fixture-test-data');
  assert.equal(output.authorityBoundary, 'operator-capture-only');
  assert.equal(output.bindings.policy.uid, expectation.policy.uid);
  assert.equal(output.bindings.probes.length, 5);
  assert.match(output.evidenceDigests.captureSha256, /^[0-9a-f]{64}$/);
});

test('offline source shapes transform and replay without collection commands', () => {
  const [expected, captured] = copy();
  const pod = {
    apiVersion: 'v1',
    kind: 'Pod',
    metadata: {
      namespace: captured.workload.namespace ?? captured.target.namespace,
      name: captured.workload.podName,
      uid: captured.workload.uid,
      labels: captured.workload.labels,
    },
    spec: { runtimeClassName: captured.workload.runtimeClass },
    status: { podIP: captured.sourceEndpointBefore.address },
  };
  const transformed = transformKataEgressSources({
    captureClass: captured.captureClass,
    target: captured.target,
    podReadbacks: [
      { observedAt: captured.sourceEndpointBefore.observedAt, pod },
      { observedAt: captured.sourceEndpointAfter.observedAt, pod: structuredClone(pod) },
    ],
    ownerServiceReadback: {
      observedAt: captured.ownerServiceReadback.observedAt,
      service: {
        apiVersion: 'v1',
        kind: 'Service',
        metadata: {
          namespace: 'agentweaver',
          name: 'environment',
          uid: captured.ownerServiceReadback.uid,
        },
      },
    },
    policyInventoryBefore: captured.policyInventoryBefore,
    policyInventoryAfter: captured.policyInventoryAfter,
    applicationObservations: captured.probes,
    ciliumFlows: captured.ciliumFlows,
  });
  assert.deepEqual(transformed, captured);
  assert.equal(verifyKataEgressCapture(expected, transformed).result, 'passed');
});

test('the real command replays native source JSON through --sources', () => {
  const artifactRoot = path.join(root, 'scripts', 'release', 'tests', '.kata-review-artifacts');
  mkdirSync(artifactRoot, { recursive: true });
  const [expected, captured] = copy();
  const pod = {
    apiVersion: 'v1',
    kind: 'Pod',
    metadata: {
      namespace: captured.target.namespace,
      name: captured.workload.podName,
      uid: captured.workload.uid,
      labels: captured.workload.labels,
    },
    spec: { runtimeClassName: captured.workload.runtimeClass },
    status: { podIP: captured.sourceEndpointBefore.address },
  };
  const sources = {
    captureClass: captured.captureClass,
    target: captured.target,
    podReadbacks: [
      { observedAt: captured.sourceEndpointBefore.observedAt, pod },
      { observedAt: captured.sourceEndpointAfter.observedAt, pod: structuredClone(pod) },
    ],
    ownerServiceReadback: {
      observedAt: captured.ownerServiceReadback.observedAt,
      service: {
        metadata: {
          namespace: 'agentweaver',
          name: 'environment',
          uid: captured.ownerServiceReadback.uid,
        },
      },
    },
    policyInventoryBefore: captured.policyInventoryBefore,
    policyInventoryAfter: captured.policyInventoryAfter,
    applicationObservations: captured.probes,
    ciliumFlows: captured.ciliumFlows,
  };
  const expectedFile = path.join(artifactRoot, 'sources-expectation.json');
  const sourcesFile = path.join(artifactRoot, 'sources.json');
  try {
    writeFileSync(expectedFile, JSON.stringify(expected));
    writeFileSync(sourcesFile, JSON.stringify(sources));
    const run = spawnSync(process.execPath, [
      path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
      '--expectation', expectedFile,
      '--sources', sourcesFile,
    ], { cwd: root, encoding: 'utf8' });
    assert.equal(run.status, 0, run.stderr);
    const output = JSON.parse(run.stdout);
    assert.equal(output.result, 'passed');
    assert.match(output.evidenceDigests.sourcesSha256, /^[0-9a-f]{64}$/);
    assert.equal(output.evidenceDigests.captureSha256, undefined);

    sources.podReadbacks[1].pod.spec.runtimeClassName = 'kata-vm-other';
    writeFileSync(sourcesFile, JSON.stringify(sources));
    const drift = spawnSync(process.execPath, [
      path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
      '--expectation', expectedFile,
      '--sources', sourcesFile,
    ], { cwd: root, encoding: 'utf8' });
    assert.equal(drift.status, 1);
    assert.match(drift.stderr, /^endpoint_drift:/);
  } finally {
    rmSync(artifactRoot, { recursive: true, force: true });
  }
});

test('the real Kata verifier command refuses execution-shaped input', () => {
  const run = spawnSync(process.execPath, [
    path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
    '--expectation', expectationPath,
    '--capture', capturePath,
    '--execute',
  ], { cwd: root, encoding: 'utf8' });

  assert.equal(run.status, 1);
  assert.match(run.stderr, /^invalid_arguments:/);
  assert.equal(run.stdout, '');
});

test('the real command path rejects selector, endpoint, unknown-port, and missing-version drift', () => {
  const artifactRoot = path.join(root, 'scripts', 'release', 'tests', '.kata-review-artifacts');
  mkdirSync(artifactRoot, { recursive: true });
  const cases = [
    ['source-connection', 'missing_cilium_flow', (_, captured) => {
      captured.ciliumFlows[0].flow.l4.TCP.sourcePort++;
    }],
    ['candidate-selector', 'candidate_policy_selector_mismatch', (expected, captured) => {
      for (const inventory of [
        captured.policyInventoryBefore,
        captured.policyInventoryAfter,
      ]) {
        const policy = inventory.policies.find(item =>
          item.name === 'kata-verification-egress');
        const content = JSON.parse(policy.canonicalContent);
        content.spec.endpointSelector.matchLabels = {
          'agentweaver.io/workload': 'other-agenthost',
        };
        policy.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expected, captured);
    }],
    ['broad-candidate-selector', 'candidate_policy_selector_mismatch', (expected, captured) => {
      for (const inventory of [
        captured.policyInventoryBefore,
        captured.policyInventoryAfter,
      ]) {
        const policy = inventory.policies.find(item =>
          item.name === 'kata-verification-egress');
        const content = JSON.parse(policy.canonicalContent);
        delete content.spec.endpointSelector.matchLabels[
          'agentweaver.dev/kata-verification'];
        policy.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expected, captured);
    }],
    ['unknown-matching-peer', 'inventory_semantics_unsupported', (expected, captured) => {
      for (const inventory of [
        captured.policyInventoryBefore,
        captured.policyInventoryAfter,
      ]) {
        const policy = inventory.policies.find(item =>
          item.name === 'agenthost-dns-egress');
        const content = JSON.parse(policy.canonicalContent);
        content.spec.egress[0].toPorts[0].ports.push({
          port: '443',
          protocol: 'TCP',
        });
        policy.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expected, captured);
    }],
    ['missing-collection-version', 'invalid_evidence', (_, captured) => {
      delete captured.policyInventoryAfter.listResourceVersions
        .ciliumClusterwideNetworkPolicies;
    }],
  ];
  try {
    for (const [name, expectedCode, mutate] of cases) {
      const [expected, captured] = copy();
      mutate(expected, captured);
      const expectedFile = path.join(artifactRoot, `${name}-expectation.json`);
      const captureFile = path.join(artifactRoot, `${name}-capture.json`);
      writeFileSync(expectedFile, JSON.stringify(expected));
      writeFileSync(captureFile, JSON.stringify(captured));
      const run = spawnSync(process.execPath, [
        path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
        '--expectation', expectedFile,
        '--capture', captureFile,
      ], { cwd: root, encoding: 'utf8' });
      assert.equal(run.status, 1, `${name}: ${run.stderr}`);
      assert.match(run.stderr, new RegExp(`^${expectedCode}:`), name);
      assert.equal(run.stdout, '');
    }
  } finally {
    rmSync(artifactRoot, { recursive: true, force: true });
  }
});

test('the real command path accepts harmless collection-version drift', () => {
  const artifactRoot = path.join(root, 'scripts', 'release', 'tests', '.kata-review-artifacts');
  mkdirSync(artifactRoot, { recursive: true });
  const [expected, captured] = copy();
  captured.policyInventoryAfter.listResourceVersions = {
    networkPolicies: '5001',
    ciliumNetworkPolicies: '5102',
    ciliumClusterwideNetworkPolicies: '5203',
  };
  const expectedFile = path.join(artifactRoot, 'stable-expectation.json');
  const captureFile = path.join(artifactRoot, 'stable-capture.json');
  try {
    writeFileSync(expectedFile, JSON.stringify(expected));
    writeFileSync(captureFile, JSON.stringify(captured));
    const run = spawnSync(process.execPath, [
      path.join(root, 'scripts', 'release', 'verify-kata-egress.mjs'),
      '--expectation', expectedFile,
      '--capture', captureFile,
    ], { cwd: root, encoding: 'utf8' });
    assert.equal(run.status, 0, run.stderr);
    assert.equal(JSON.parse(run.stdout).result, 'passed');
  } finally {
    rmSync(artifactRoot, { recursive: true, force: true });
  }
});

test('source transformation rejects final Pod runtime or label drift', () => {
  for (const field of ['runtimeClassName', 'labels']) {
    const [, captured] = copy();
    const pod = {
      metadata: {
        namespace: captured.target.namespace,
        name: captured.workload.podName,
        uid: captured.workload.uid,
        labels: captured.workload.labels,
      },
      spec: { runtimeClassName: captured.workload.runtimeClass },
      status: { podIP: captured.sourceEndpointBefore.address },
    };
    const finalPod = structuredClone(pod);
    if (field === 'runtimeClassName') finalPod.spec.runtimeClassName = 'kata-vm-other';
    else finalPod.metadata.labels = { ...finalPod.metadata.labels, drift: 'true' };
    assert.throws(() => transformKataEgressSources({
      captureClass: captured.captureClass,
      target: captured.target,
      podReadbacks: [
        { observedAt: captured.sourceEndpointBefore.observedAt, pod },
        { observedAt: captured.sourceEndpointAfter.observedAt, pod: finalPod },
      ],
      ownerServiceReadback: {
        observedAt: captured.ownerServiceReadback.observedAt,
        service: { metadata: { namespace: 'agentweaver', name: 'environment', uid: captured.ownerServiceReadback.uid } },
      },
      policyInventoryBefore: captured.policyInventoryBefore,
      policyInventoryAfter: captured.policyInventoryAfter,
      applicationObservations: captured.probes,
      ciliumFlows: captured.ciliumFlows,
    }), error => error instanceof KataVerificationError && error.code === 'endpoint_drift');
  }
});

test('Kata verification rejects target, workload, policy, revision, and inventory drift', () => {
  rejects('binding_mismatch', (_, captured) => {
    captured.target.physicalTarget = 'azure://another/target/cluster';
  });
  rejects('binding_mismatch', (_, captured) => {
    captured.workload.uid = '88888888-8888-4888-8888-888888888888';
  });
  rejects('inventory_binding_mismatch', (_, captured) => {
    for (const inventory of [captured.policyInventoryBefore, captured.policyInventoryAfter]) {
      inventory.policies[1].resourceVersion = '4103';
      const content = JSON.parse(inventory.policies[1].canonicalContent);
      content.metadata.resourceVersion = '4103';
      inventory.policies[1].canonicalContent = JSON.stringify(content);
    }
  });
  const [expected, captured] = copy();
  captured.policyInventoryAfter.listResourceVersions.ciliumClusterwideNetworkPolicies = '4204';
  captured.policyInventoryAfter.snapshotId =
    'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee';
  assert.equal(verifyKataEgressCapture(expected, captured).result, 'passed');
});

test('Kata verification rejects an object changed while an optional snapshot ID stays copied', () => {
  rejects('inventory_binding_mismatch', (_, captured) => {
    for (const inventory of [
      captured.policyInventoryBefore,
      captured.policyInventoryAfter,
    ]) {
      inventory.snapshotId = 'operator-diagnostic-only';
      const policy = inventory.policies.find(item => item.name === 'kata-verification-egress');
      const content = JSON.parse(policy.canonicalContent);
      content.metadata.annotations['agentweaver.dev/egress-intent-sha256'] =
        'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
      policy.canonicalContent = JSON.stringify(content);
    }
  });
});

test('Kata verification rejects legacy and overlapping grants', () => {
  rejects('overlapping_grant', (expected, captured) => {
    const legacy = {
      apiVersion: 'cilium.io/v2',
      kind: 'CiliumNetworkPolicy',
      namespace: 'agentweaver',
      name: 'agenthost-model-egress',
      uid: '99999999-9999-4999-8999-999999999999',
      resourceVersion: '4190',
      canonicalContent: JSON.stringify({
        apiVersion: 'cilium.io/v2',
        kind: 'CiliumNetworkPolicy',
        metadata: {
          name: 'agenthost-model-egress',
          namespace: 'agentweaver',
          uid: '99999999-9999-4999-8999-999999999999',
          resourceVersion: '4190',
        },
        spec: {
          endpointSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
          egress: [],
        },
      }),
    };
    captured.policyInventoryBefore.policies.push(legacy);
    captured.policyInventoryAfter.policies.push(structuredClone(legacy));
    pinInventory(expected, captured);
  });

  test('Kata verification normalizes Cilium k8s selectors and fails closed for unknown selectors', () => {
    const [expected, captured] = copy();
    assert.equal(verifyKataEgressCapture(expected, captured).result, 'passed');
    rejects('inventory_semantics_unsupported', (expectedValue, candidateCapture) => {
      for (const inventory of [
        candidateCapture.policyInventoryBefore,
        candidateCapture.policyInventoryAfter,
      ]) {
        const overlap = inventory.policies.find(policy => policy.name === 'agenthost-dns-egress');
        const content = JSON.parse(overlap.canonicalContent);
        content.spec.endpointSelector.matchExpressions = [{
          key: 'k8s:agentweaver.io/workload',
          operator: 'Unsupported',
          values: ['agenthost'],
        }];
        overlap.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expectedValue, candidateCapture);
    });
    rejects('candidate_policy_selector_mismatch', (expectedValue, candidateCapture) => {
      for (const inventory of [
        candidateCapture.policyInventoryBefore,
        candidateCapture.policyInventoryAfter,
      ]) {
        const candidatePolicy = inventory.policies.find(policy =>
          policy.name === 'kata-verification-egress');
        const content = JSON.parse(candidatePolicy.canonicalContent);
        content.spec.endpointSelector.matchLabels = {
          'agentweaver.io/workload': 'another-workload',
        };
        candidatePolicy.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expectedValue, candidateCapture);
    });
  });

  test('Kata verification binds flow source endpoint and connection and supports scoped port disjointness', () => {
    rejects('missing_cilium_flow', (_, captured) => {
      const flow = captured.ciliumFlows.find(item =>
        item.flow.destination.ip === expectation.probes['approved-https'].address);
      flow.flow.l4.TCP.sourcePort++;
    });
    rejects('binding_mismatch', (_, captured) => {
      captured.sourceEndpointAfter.podUid = '99999999-9999-4999-8999-999999999999';
    });
    rejects('binding_mismatch', (_, captured) => {
      captured.probes[0].result.connection.sourceAddress = '10.1.0.99';
    });
    rejects('inventory_semantics_unsupported', (expected, captured) => {
      for (const inventory of [
        captured.policyInventoryBefore,
        captured.policyInventoryAfter,
      ]) {
        const dns = inventory.policies.find(policy => policy.name === 'agenthost-dns-egress');
        const content = JSON.parse(dns.canonicalContent);
        content.spec.egress[0].toPorts[0].ports.push({
          port: '400', endPort: '500', protocol: 'TCP',
        });
        dns.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expected, captured);
    });
    rejects('overlapping_grant', (expected, captured) => {
      for (const inventory of [
        captured.policyInventoryBefore,
        captured.policyInventoryAfter,
      ]) {
        const dns = inventory.policies.find(policy => policy.name === 'agenthost-dns-egress');
        const content = JSON.parse(dns.canonicalContent);
        content.spec.egress[0].toEndpoints = undefined;
        content.spec.egress[0].toFQDNs = [{ matchName: 'model.example.test' }];
        content.spec.egress[0].toPorts[0].ports.push({
          port: '400', endPort: '500', protocol: 'TCP',
        });
        dns.canonicalContent = JSON.stringify(content);
      }
      pinInventory(expected, captured);
    });
  });
  rejects('overlapping_grant', (expected, captured) => {
    const before = captured.policyInventoryBefore;
    const overlap = {
      apiVersion: 'cilium.io/v2',
      kind: 'CiliumNetworkPolicy',
      namespace: 'agentweaver',
      name: 'overlapping-egress',
      uid: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      resourceVersion: '4191',
      canonicalContent: JSON.stringify({
        apiVersion: 'cilium.io/v2',
        kind: 'CiliumNetworkPolicy',
        metadata: {
          name: 'overlapping-egress',
          namespace: 'agentweaver',
          uid: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
          resourceVersion: '4191',
        },
        spec: {
          endpointSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
          egress: [{
            toFQDNs: [{ matchName: 'unapproved.example.test' }],
            toPorts: [{ ports: [{ port: '443', protocol: 'TCP' }] }],
          }],
        },
      }),
    };
    before.policies.push(overlap);
    captured.policyInventoryAfter.policies.push(structuredClone(overlap));
    pinInventory(expected, captured);
  });
  rejects('candidate_policy_invalid', (expected, captured) => {
    for (const inventory of [
      captured.policyInventoryBefore,
      captured.policyInventoryAfter,
    ]) {
      const policy = inventory.policies.find(item => item.name === 'kata-verification-egress');
      const content = JSON.parse(policy.canonicalContent);
      content.spec.egressDeny = [{
        toFQDNs: [{ matchName: 'model.example.test' }],
        toPorts: [{ ports: [{ port: '443', protocol: 'TCP' }] }],
      }];
      policy.canonicalContent = JSON.stringify(content);
    }
    pinInventory(expected, captured);
  });
});

test('Kata verification rejects timeout-only and contradictory deny evidence', () => {
  rejects('missing_cilium_flow', (_, captured) => {
    captured.ciliumFlows = captured.ciliumFlows.filter(item =>
      item.flow.destination.ip !== expectation.probes.unapproved.address);
  });
  rejects('contradictory_evidence', (_, captured) => {
    const flow = captured.ciliumFlows.find(item =>
      item.flow.destination.ip === expectation.probes.excluded.address);
    flow.flow.verdict = 'FORWARDED';
  });
  rejects('flow_invalid', (_, captured) => {
    const flow = captured.ciliumFlows.find(item =>
      item.flow.destination.ip === expectation.probes.excluded.address);
    flow.flow.drop_reason_desc = 'UNKNOWN_CONNECTION_TRACKING_STATE';
  });
  rejects('probe_result_invalid', (_, captured) => {
    captured.probes.find(probe => probe.kind === 'excluded').outcome = 'success';
  });
});

test('Kata verification rejects missing approved HTTPS, DNS, and owner evidence', () => {
  rejects('probe_result_invalid', (_, captured) => {
    captured.probes.find(probe => probe.kind === 'approved-https').result.httpStatus = 503;
  });
  rejects('missing_cilium_flow', (_, captured) => {
    captured.ciliumFlows = captured.ciliumFlows.filter(item =>
      item.flow.destination.ip !== expectation.probes.dns.address);
  });
  rejects('binding_mismatch', (_, captured) => {
    captured.ownerServiceReadback.uid =
      'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
  });
});

test('Kata verification reports captures as test data or exact sanitized evidence, never live authority', () => {
  const [expected, captured] = copy();
  captured.captureClass = 'sanitized-exact-capture';
  const result = verifyKataEgressCapture(expected, captured);
  assert.equal(result.captureClass, 'sanitized-exact-capture');
  assert.equal(result.liveVerification, 'not-claimed');
  assert.equal(result.authorityBoundary, 'operator-capture-only');
});
