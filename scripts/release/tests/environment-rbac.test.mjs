import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { parse, parseAllDocuments } from 'yaml';
import { ENVIRONMENT_RBAC_REQUIREMENTS } from '../deploy-kustomize.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
const manifestPath = path.join(root, 'deploy', 'k8s', 'proposed', 'environment-agent-sandbox-rbac.yaml');
const manifestText = readFileSync(manifestPath, 'utf8');
const resources = parseAllDocuments(manifestText).map(document => document.toJSON());
const platformEgressDir = path.join(root, 'deploy', 'k8s', 'rbac', 'platform-egress');
const platformEgressManifest = path.join(platformEgressDir, 'environment-platform-egress.yaml');
const proofDir = path.join(root, 'deploy', 'k8s', 'rbac', 'platform-egress-proof');

const expectedPlatformEgressObjects = [
  {
    apiVersion: 'rbac.authorization.k8s.io/v1',
    kind: 'Role',
    metadata: { name: 'environment-platform-egress', namespace: 'agentweaver' },
    rules: [{
      apiGroups: ['cilium.io'],
      resources: ['ciliumnetworkpolicies'],
      resourceNames: ['agenthost-platform-egress'],
      verbs: ['get', 'update', 'patch'],
    }],
  },
  {
    apiVersion: 'rbac.authorization.k8s.io/v1',
    kind: 'RoleBinding',
    metadata: { name: 'environment-platform-egress', namespace: 'agentweaver' },
    subjects: [{ kind: 'ServiceAccount', name: 'environment', namespace: 'agentweaver' }],
    roleRef: {
      apiGroup: 'rbac.authorization.k8s.io',
      kind: 'Role',
      name: 'environment-platform-egress',
    },
  },
];

function sortedObjects(items) {
  return [...items].sort((left, right) =>
    `${left.kind}/${left.metadata.name}`.localeCompare(`${right.kind}/${right.metadata.name}`));
}

function renderKustomization(directory) {
  return parseAllDocuments(execFileSync('kubectl', ['kustomize', directory], {
    cwd: root,
    encoding: 'utf8',
  })).map(document => document.toJSON());
}

function ruleEntries(resource, scope) {
  return resource.rules.flatMap(rule => rule.resources.flatMap(name => rule.verbs.map(verb =>
    `${scope}|${rule.apiGroups[0]}|${name}|${verb}|${rule.resourceNames?.[0] ?? ''}`)));
}

function expectedEntries(scope, rules) {
  return rules.flatMap(([group, resources, verbs, resourceName]) =>
    resources.flatMap(resource => verbs.map(verb =>
      `${scope}|${group}|${resource}|${verb}|${resourceName ?? ''}`)));
}

test('proposed Environment RBAC matches the reviewed namespaced and cluster permissions', () => {
  const role = resources.find(resource => resource.kind === 'Role');
  const clusterRole = resources.find(resource => resource.kind === 'ClusterRole');
  assert.equal(role.metadata.namespace, 'agentweaver');
  assert.equal(clusterRole.metadata.name, role.metadata.name);
  assert.deepEqual(resources.filter(resource => resource.kind === 'RoleBinding').map(binding => [
    binding.metadata.namespace,
    binding.subjects,
    binding.roleRef,
  ]), [[
    'agentweaver',
    [{ kind: 'ServiceAccount', name: 'environment', namespace: 'agentweaver' }],
    { apiGroup: 'rbac.authorization.k8s.io', kind: 'Role', name: role.metadata.name },
  ]]);
  assert.deepEqual(resources.filter(resource => resource.kind === 'ClusterRoleBinding').map(binding => [
    binding.subjects,
    binding.roleRef,
  ]), [[
    [{ kind: 'ServiceAccount', name: 'environment', namespace: 'agentweaver' }],
    { apiGroup: 'rbac.authorization.k8s.io', kind: 'ClusterRole', name: clusterRole.metadata.name },
  ]]);

  const expected = [
    ...expectedEntries('namespaced', [
      ['extensions.agents.x-k8s.io', ['sandboxclaims'], ['get', 'list', 'create', 'patch', 'delete']],
      ['extensions.agents.x-k8s.io', ['sandboxtemplates', 'sandboxwarmpools'], ['get', 'create', 'delete']],
      ['agents.x-k8s.io', ['sandboxes'], ['get', 'list']],
      ['', ['pods'], ['get', 'list']],
      ['', ['services'], ['get']],
      ['', ['configmaps'], ['get'], 'agenthost-runtime-v1'],
      ['', ['events'], ['list']],
      ['', ['persistentvolumeclaims'], ['get', 'create', 'delete']],
      ['cilium.io', ['ciliumnetworkpolicies'], ['get', 'create', 'update', 'delete']],
      ['cilium.io', ['ciliumnetworkpolicies'], ['patch'], 'agenthost-platform-egress'],
      ['', ['pods'], ['create', 'patch', 'delete']],
      ['', ['pods/log'], ['get']],
      ['', ['pods/exec', 'pods/attach'], ['create']],
    ]),
    ...expectedEntries('cluster', [
      ['node.k8s.io', ['runtimeclasses'], ['get'], 'kata-vm-isolation'],
      ['storage.k8s.io', ['storageclasses'], ['get']],
      ['', ['persistentvolumes'], ['get', 'patch']],
    ]),
  ].sort();
  assert.deepEqual([
    ...ruleEntries(role, 'namespaced'),
    ...ruleEntries(clusterRole, 'cluster'),
  ].sort(), expected);
  const expectedChecks = expected
    .filter(entry => entry !== 'namespaced||configmaps|get|agenthost-runtime-v1')
    .map(entry => {
      const [scope, group, resource, verb, resourceName] = entry.split('|');
      return `${scope}|${group ? `${resource}.${group}` : resource}|${verb}|${resourceName}`;
    }).sort();
  assert.deepEqual(ENVIRONMENT_RBAC_REQUIREMENTS.map(({ verb, resource, resourceName, subresource, cluster }) =>
    `${cluster ? 'cluster' : 'namespaced'}|${subresource ? `${resource}/${subresource}` : resource}|` +
    `${verb}|${resourceName ?? ''}`).sort(),
  expectedChecks);
  assert.doesNotMatch(manifestText, /(^|[\s\[])watch([\s,\]]|$)|resources:\s*\[\s*\*\s*\]/);
  assert.doesNotMatch(manifestText, /resources:\s*\[[^\]]*\b(secrets|nodes|namespaces)\b/);
  assert.doesNotMatch(manifestText, /verbs:\s*\[[^\]]*\b(escalate|bind)\b/);
});

test('proposed RBAC stays outside the active Kustomize apply set', () => {
  const overlay = parse(readFileSync(path.join(root, 'deploy', 'k8s', 'kustomization.yaml'), 'utf8'));
  assert.equal(overlay.resources.some(resource => resource.includes('proposed/environment-agent-sandbox-rbac')), false);
  assert.equal(overlay.resources.some(resource => resource.includes('rbac/platform-egress')), false);
  assert.equal(overlay.resources.some(resource => resource.includes('rbac/platform-egress-proof')), false);
  assert.equal(resources.some(resource =>
    ['Role', 'RoleBinding', 'ClusterRole', 'ClusterRoleBinding'].includes(resource.kind)), true);
});

test('policy proof RBAC and fence contain only the reviewed reads and named writer exception', () => {
  const rendered = renderKustomization(proofDir);
  const readerRole = rendered.find(resource =>
    resource.kind === 'Role' && resource.metadata.name === 'environment-platform-policy-reader');
  const readerClusterRole = rendered.find(resource =>
    resource.kind === 'ClusterRole' && resource.metadata.name === 'environment-platform-policy-reader');
  const writerRole = rendered.find(resource =>
    resource.kind === 'Role' && resource.metadata.name === 'environment-platform-egress-writer');
  const fence = rendered.find(resource => resource.kind === 'ValidatingAdmissionPolicy');
  const bindingInBootstrap = rendered.find(resource => resource.kind === 'ValidatingAdmissionPolicyBinding');
  assert.equal(bindingInBootstrap, undefined);

  const sealRendered = renderKustomization(path.join(proofDir, 'seal'));
  assert.equal(sealRendered.length, 1);
  const binding = sealRendered[0];
  assert.equal(binding.kind, 'ValidatingAdmissionPolicyBinding');

  assert.deepEqual(ruleEntries(readerRole, 'namespaced').sort(), expectedEntries('namespaced', [
    ['networking.k8s.io', ['networkpolicies'], ['list']],
    ['cilium.io', ['ciliumnetworkpolicies'], ['list']],
    ['cilium.io', ['ciliumnetworkpolicies'], ['get'], 'agenthost-platform-egress'],
  ]).sort());
  assert.deepEqual(ruleEntries(readerClusterRole, 'cluster').sort(), expectedEntries('cluster', [
    ['cilium.io', ['ciliumclusterwidenetworkpolicies'], ['list']],
    ['', ['namespaces'], ['get'], 'agentweaver'],
  ]).sort());
  assert.deepEqual(ruleEntries(writerRole, 'namespaced'), expectedEntries('namespaced', [
    ['cilium.io', ['ciliumnetworkpolicies'], ['get', 'update'], 'agenthost-platform-egress'],
  ]));
  assert.deepEqual(
    rendered.filter(resource => resource.kind === 'ServiceAccount').map(sa => sa.metadata.name).sort(),
    [
      'environment-platform-egress-writer',
      'environment-platform-policy-reader',
      'environment-platform-policy-worker',
    ]);
  const peerDeployments = rendered.filter(resource =>
    resource.kind === 'Deployment' && resource.metadata.name.startsWith('environment-platform-policy-'));
  assert.deepEqual(peerDeployments.map(item => item.metadata.name).sort(), [
    'environment-platform-policy-reader',
    'environment-platform-policy-worker',
    'environment-platform-policy-writer',
  ]);
  assert.deepEqual(peerDeployments.map(item => item.spec.template.spec.serviceAccountName).sort(), [
    'environment-platform-egress-writer',
    'environment-platform-policy-reader',
    'environment-platform-policy-worker',
  ]);
  for (const [deploymentName, peerKey, peerPort] of [
    ['environment-platform-policy-worker', 'Kestrel__Endpoints__PlatformPolicyProof__Url', 'https://+:8444'],
    ['environment-platform-policy-reader', 'Kestrel__Endpoints__PlatformPolicyReaderPeer__Url', 'https://+:8444'],
    ['environment-platform-policy-writer', 'Kestrel__Endpoints__PlatformPolicyWriterPeer__Url', 'https://+:8445'],
  ]) {
    const dep = peerDeployments.find(item => item.metadata.name === deploymentName);
    const env = Object.fromEntries(dep.spec.template.spec.containers[0].env.map(item => [item.name, item.value]));
    assert.equal(env.Kestrel__Endpoints__Https__Url, 'https://+:8443');
    assert.equal(env[peerKey], peerPort);
  }
  assert.equal(rendered.find(resource =>
    resource.kind === 'RoleBinding' &&
    resource.metadata.name === readerRole.metadata.name).subjects[0].name,
  'environment-platform-policy-reader');
  assert.equal(rendered.find(resource =>
    resource.kind === 'ClusterRoleBinding' &&
    resource.metadata.name === readerClusterRole.metadata.name).subjects[0].name,
  'environment-platform-policy-reader');
  assert.equal(rendered.find(resource =>
    resource.kind === 'RoleBinding' &&
    resource.metadata.name === writerRole.metadata.name).subjects[0].name,
  'environment-platform-egress-writer');
  assert.equal(fence.spec.failurePolicy, 'Fail');
  assert.equal(binding.spec.policyName, fence.metadata.name);
  assert.deepEqual(binding.spec.validationActions, ['Deny']);
  assert.match(fence.spec.validations[0].expression, /resourceVersion == oldObject\.metadata\.resourceVersion/);
  assert.match(fence.spec.validations[0].expression, /environment-platform-egress-writer/);
  assert.match(fence.spec.validations[0].expression, /object\.metadata\.\?annotations != oldObject\.metadata\.\?annotations/);
  const podRule = fence.spec.matchConstraints.resourceRules.find(rule =>
    rule.apiGroups[0] === '' && rule.resources.includes('pods'));
  assert.deepEqual(podRule?.operations, ['UPDATE']);
  assert.match(JSON.stringify(fence), /ciliumclusterwidenetworkpolicies/);
  assert.match(JSON.stringify(fence), /customresourcedefinitions/);
  assert.match(JSON.stringify(fence), /ciliumendpoints/);
  assert.doesNotMatch(
    JSON.stringify(fence.spec),
    /admissionregistration\.k8s\.io|validatingadmissionpolicies|validatingadmissionpolicybindings/);
  assert.doesNotMatch(fence.spec.validations[0].message, /admission guard mutation/i);
  assert.doesNotMatch(JSON.stringify(fence), /"namespaceSelector"/);

  const text = readFileSync(path.join(proofDir, 'environment-platform-policy-reader.yaml'), 'utf8') +
    readFileSync(path.join(proofDir, 'environment-platform-egress-writer.yaml'), 'utf8');
  assert.doesNotMatch(text, /(^|[\s\[])watch([\s,\]]|$)|\bpatch\b|\bcreate\b|\bdelete\b/);
  assert.doesNotMatch(text, /resources:\s*\[[^\]]*\bsecrets\b/);

  const workload = renderKustomization(path.join(root, 'deploy', 'k8s'));
  assert.equal(workload.some(resource =>
    resource.kind === 'ValidatingAdmissionPolicy' &&
    resource.metadata.name === 'environment-platform-policy-sealed-epoch'), false);

  const workerSa = rendered.find(resource =>
    resource.kind === 'ServiceAccount' && resource.metadata.name === 'environment-platform-policy-worker');
  const writerSa = rendered.find(resource =>
    resource.kind === 'ServiceAccount' && resource.metadata.name === 'environment-platform-egress-writer');
  const readerSa = rendered.find(resource =>
    resource.kind === 'ServiceAccount' && resource.metadata.name === 'environment-platform-policy-reader');
  for (const sa of [workerSa, writerSa]) {
    assert.equal(sa.metadata.labels?.['azure.workload.identity/use'], 'true');
    assert.ok(sa.metadata.annotations?.['azure.workload.identity/client-id']);
    assert.ok(sa.metadata.annotations?.['azure.workload.identity/tenant-id']);
  }
  assert.equal(readerSa.metadata.labels?.['azure.workload.identity/use'], undefined);
  for (const name of ['environment-platform-policy-worker', 'environment-platform-policy-writer']) {
    const dep = peerDeployments.find(item => item.metadata.name === name);
    assert.equal(dep.spec.template.metadata.labels?.['azure.workload.identity/use'], 'true');
  }
  const readerDep = peerDeployments.find(item => item.metadata.name === 'environment-platform-policy-reader');
  assert.equal(readerDep.spec.template.metadata.labels?.['azure.workload.identity/use'], undefined);

  // Verify private Services for Worker, Reader, and Writer.
  const peerServices = rendered.filter(resource =>
    resource.kind === 'Service' && resource.metadata.name.startsWith('environment-platform-policy-'));
  assert.deepEqual(
    peerServices.map(s => [s.metadata.name, s.spec.ports[0].port, s.spec.ports[0].targetPort])
      .sort((a, b) => a[0].localeCompare(b[0])),
    [
      ['environment-platform-policy-reader', 8444, 'peer'],
      ['environment-platform-policy-worker', 8444, 'proof'],
      ['environment-platform-policy-writer', 8445, 'peer'],
    ]);

  // Verify exact image digest pin, read-only cert/config mounts, and no ExactHostVerifiedForKata flag.
  const rootKustomization = parse(readFileSync(path.join(root, 'deploy', 'k8s', 'kustomization.yaml'), 'utf8'));
  const expectedEnvDigest = rootKustomization.images.find(i => i.name === 'ghcr.io/sabbour/agentweaver.environment').digest;
  const expectedEnvImage = `ghcr.io/sabbour/agentweaver.environment@${expectedEnvDigest}`;
  for (const dep of peerDeployments) {
    const container = dep.spec.template.spec.containers[0];
    assert.equal(container.image, expectedEnvImage);
    assert.equal(container.securityContext.readOnlyRootFilesystem, true);
    assert.equal(container.securityContext.runAsNonRoot, true);
    assert.deepEqual(container.securityContext.capabilities.drop, ['ALL']);
    assert.equal(container.env.some(e => e.name.includes('ExactHostVerifiedForKata')), false);
    for (const mount of container.volumeMounts) {
      if (mount.name !== 'tmp') assert.equal(mount.readOnly, true);
    }
    for (const vol of dep.spec.template.spec.volumes) {
      if (vol.secret) {
        assert.equal(vol.secret.defaultMode, 288);
        assert.equal(vol.secret.optional, false);
      }
    }
  }

  // Verify CiliumNetworkPolicy repository labels and Projects<->Worker/Reader/Writer, DNS, and DB routes.
  const cnp = name => rendered.find(r => r.kind === 'CiliumNetworkPolicy' && r.metadata.name === name);
  const workerNet = cnp('environment-platform-policy-worker-network');
  const projectsWorkerNet = cnp('projects-config-platform-policy-worker-network');
  const readerNet = cnp('environment-platform-policy-reader-network');
  const writerNet = cnp('environment-platform-policy-writer-network');
  assert.ok(workerNet && projectsWorkerNet && readerNet && writerNet);
  assert.match(JSON.stringify(workerNet), /"k8s:k8s-app":"kube-dns"/);
  assert.match(JSON.stringify(workerNet), /"agentweaver-pg\.privatelink\.postgres\.database\.azure\.com"/);
  assert.match(JSON.stringify(workerNet), /"agentweaver\.io\/workload":"projects-config"/);
  assert.match(JSON.stringify(projectsWorkerNet), /"agentweaver\.io\/workload":"environment-platform-policy-worker"/);
  assert.match(JSON.stringify(projectsWorkerNet), /"k8s:k8s-app":"kube-dns"/);
  assert.match(JSON.stringify(readerNet), /"k8s:io\.kubernetes\.pod\.namespace":"agentweaver"/);
  assert.match(JSON.stringify(writerNet), /"agentweaver-pg\.privatelink\.postgres\.database\.azure\.com"/);
  assert.equal(workload.some(r =>
    r.kind === 'Service' && r.metadata.name === 'environment-platform-policy-worker'), false);
});

function evaluateFenceCel(expression, env) {
  let pos = 0;
  const skipWs = () => { while (pos < expression.length && /\s/.test(expression[pos])) pos++; };
  const peek = str => { skipWs(); return expression.startsWith(str, pos); };
  const consume = str => {
    skipWs();
    if (!expression.startsWith(str, pos))
      throw new Error(`Expected '${str}' at ${pos}: ${expression.slice(pos, pos + 40)}`);
    pos += str.length;
  };
  const parseIdent = () => {
    skipWs();
    const m = expression.slice(pos).match(/^[A-Za-z_][A-Za-z0-9_]*/);
    if (!m) throw new Error(`Expected identifier at ${pos}: ${expression.slice(pos, pos + 40)}`);
    pos += m[0].length;
    return m[0];
  };
  const parseString = () => {
    consume("'");
    let out = '';
    while (pos < expression.length && expression[pos] !== "'") {
      if (expression[pos] === '\\') pos++;
      out += expression[pos++];
    }
    consume("'");
    return out;
  };
  const deepEq = (a, b) => {
    if (a === b) return true;
    if (a == null || b == null || typeof a !== typeof b) return false;
    if (Array.isArray(a) || Array.isArray(b))
      return Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((v, i) => deepEq(v, b[i]));
    if (typeof a === 'object') {
      const ka = Object.keys(a), kb = Object.keys(b);
      return ka.length === kb.length && ka.every(k => Object.hasOwn(b, k) && deepEq(a[k], b[k]));
    }
    return false;
  };
  const parseOr = scope => {
    let left = parseAnd(scope);
    while (peek('||')) { consume('||'); const right = parseAnd(scope); left = Boolean(left || right); }
    return left;
  };
  const parseAnd = scope => {
    let left = parseCmp(scope);
    while (peek('&&')) { consume('&&'); const right = parseCmp(scope); left = Boolean(left && right); }
    return left;
  };
  const parseCmp = scope => {
    let left = parseUnary(scope);
    if (peek('==')) { consume('=='); return deepEq(left, parseUnary(scope)); }
    if (peek('!=')) { consume('!='); return !deepEq(left, parseUnary(scope)); }
    if (peek('in') && /\s/.test(expression[expression.indexOf('in', pos) + 2] ?? '')) {
      consume('in');
      const right = parseUnary(scope);
      return Array.isArray(right) ? right.includes(left) : Object.hasOwn(right ?? {}, left);
    }
    return left;
  };
  const parseUnary = scope => {
    if (peek('!')) { consume('!'); return !parseUnary(scope); }
    return parsePostfix(scope);
  };
  const parsePrimary = scope => {
    if (peek('(')) { consume('('); const v = parseOr(scope); consume(')'); return v; }
    if (peek('[')) {
      consume('[');
      const arr = [];
      if (!peek(']')) {
        arr.push(parseOr(scope));
        while (peek(',')) { consume(','); arr.push(parseOr(scope)); }
      }
      consume(']');
      return arr;
    }
    if (peek('{')) { consume('{'); consume('}'); return {}; }
    if (peek("'")) return parseString();
    const id = parseIdent();
    if (id === 'null') return null;
    if (id === 'true') return true;
    if (id === 'false') return false;
    return scope[id];
  };
  const parsePostfix = scope => {
    let val = parsePrimary(scope);
    while (true) {
      if (peek('.?')) {
        consume('.?');
        const field = parseIdent();
        val = val != null && Object.hasOwn(val, field) ? val[field] : undefined;
      } else if (peek('.')) {
        consume('.');
        const field = parseIdent();
        if (peek('(')) {
          consume('(');
          if (field === 'orValue') {
            const def = parseOr(scope);
            consume(')');
            val = val === undefined || val === null ? def : val;
          } else if (field === 'exists' || field === 'all') {
            const varName = parseIdent();
            consume(',');
            const bodyStart = pos;
            const keys = val && typeof val === 'object' ? Object.keys(val) : [];
            let result = field === 'all';
            for (const k of keys) {
              pos = bodyStart;
              const iter = parseOr({ ...scope, [varName]: k });
              if (field === 'exists' && iter) { result = true; break; }
              if (field === 'all' && !iter) { result = false; break; }
            }
            if (keys.length === 0 || (field === 'exists' && result) || (field === 'all' && !result)) {
              // Advance pos past the closing ')' of the lambda if short-circuited or empty.
              pos = bodyStart;
              let depth = 1;
              while (pos < expression.length && depth > 0) {
                if (expression[pos] === "'") { parseString(); continue; }
                if (expression[pos] === '(') depth++;
                else if (expression[pos] === ')') depth--;
                pos++;
              }
            } else {
              consume(')');
            }
            val = result;
          } else {
            throw new Error(`Unsupported CEL method ${field}`);
          }
        } else {
          val = val?.[field];
        }
      } else if (peek('[')) {
        consume('[');
        const key = parseOr(scope);
        consume(']');
        val = val != null ? val[key] : undefined;
      } else {
        break;
      }
    }
    return val;
  };
  return Boolean(parseOr(env));
}

test('sealed-epoch admission fence enforces CiliumEndpoint and exact annotation invariants', () => {
  const rendered = renderKustomization(proofDir);
  const fence = rendered.find(resource => resource.kind === 'ValidatingAdmissionPolicy');
  const matchExpr = fence.spec.matchConditions[0].expression;
  const valExpr = fence.spec.validations[0].expression;
  const admit = (request, object = null, oldObject = null) =>
    !evaluateFenceCel(matchExpr, { request, object, oldObject }) ||
    evaluateFenceCel(valExpr, { request, object, oldObject });

  const basePolicy = (annotations = { 'existing.io/tag': 'v1' }, specRules = []) => ({
    metadata: {
      name: 'agenthost-platform-egress',
      namespace: 'agentweaver',
      uid: 'uid-1',
      resourceVersion: '10',
      generation: 1,
      labels: { 'agentweaver.io/workload': 'agenthost' },
      annotations,
    },
    spec: { egress: specRules },
  });
  const writerReq = {
    operation: 'UPDATE',
    namespace: 'agentweaver',
    name: 'agenthost-platform-egress',
    subResource: '',
    resource: { group: 'cilium.io', resource: 'ciliumnetworkpolicies' },
    userInfo: { username: 'system:serviceaccount:agentweaver:environment-platform-egress-writer' },
  };
  const reservedAnnotations = {
    'existing.io/tag': 'v1',
    'agentweaver.io/egress-generation': '2',
    'agentweaver.io/egress-source-epoch': '1',
    'agentweaver.io/egress-intent-hash': 'ih',
    'agentweaver.io/egress-source-hash': 'sh',
  };

  // Reserved-render: allowed when only the 4 egress-* keys change (and optional abort marker cleared).
  assert.equal(admit(
    writerReq,
    basePolicy(reservedAnnotations, [{ toFQDNs: [] }]),
    basePolicy({ 'existing.io/tag': 'v1', 'agentweaver.io/egress-abort-handoff': 'prior' }, [])), true);
  // Reserved-render: denied when an unrelated annotation is added, modified, or removed.
  assert.equal(admit(
    writerReq,
    basePolicy({ ...reservedAnnotations, 'extra.io/injected': 'x' }, [{ toFQDNs: [] }]),
    basePolicy({ 'existing.io/tag': 'v1' }, [])), false);
  assert.equal(admit(
    writerReq,
    basePolicy({ ...reservedAnnotations, 'existing.io/tag': 'tampered' }, [{ toFQDNs: [] }]),
    basePolicy({ 'existing.io/tag': 'v1' }, [])), false);
  assert.equal(admit(
    writerReq,
    basePolicy({
      'agentweaver.io/egress-generation': '2',
      'agentweaver.io/egress-source-epoch': '1',
      'agentweaver.io/egress-intent-hash': 'ih',
      'agentweaver.io/egress-source-hash': 'sh',
    }, [{ toFQDNs: [] }]),
    basePolicy({ 'existing.io/tag': 'v1' }, [])), false);

  // Abort marker: allowed when only egress-abort-handoff changes and spec is unchanged.
  assert.equal(admit(
    writerReq,
    basePolicy({ 'existing.io/tag': 'v1', 'agentweaver.io/egress-abort-handoff': 'm1' }),
    basePolicy({ 'existing.io/tag': 'v1' })), true);
  // Abort marker: denied when any other annotation is added, modified, or removed.
  assert.equal(admit(
    writerReq,
    basePolicy({ 'existing.io/tag': 'v1', 'extra.io/injected': 'x', 'agentweaver.io/egress-abort-handoff': 'm1' }),
    basePolicy({ 'existing.io/tag': 'v1' })), false);
  assert.equal(admit(
    writerReq,
    basePolicy({ 'existing.io/tag': 'tampered', 'agentweaver.io/egress-abort-handoff': 'm1' }),
    basePolicy({ 'existing.io/tag': 'v1' })), false);
  assert.equal(admit(
    writerReq,
    basePolicy({ 'agentweaver.io/egress-abort-handoff': 'm1' }),
    basePolicy({ 'existing.io/tag': 'v1' })), false);

  // CiliumEndpoint CREATE and DELETE are allowed; UPDATE preserves protected labels.
  const cepCreateReq = {
    operation: 'CREATE',
    namespace: 'agentweaver',
    name: 'pod-cep',
    resource: { group: 'cilium.io', resource: 'ciliumendpoints' },
  };
  const cepDeleteReq = { ...cepCreateReq, operation: 'DELETE' };
  const cepUpdateReq = { ...cepCreateReq, operation: 'UPDATE' };
  const cepObj = { metadata: { labels: { 'agentweaver.io/workload': 'agenthost' } } };
  assert.equal(admit(cepCreateReq, cepObj, null), true);
  assert.equal(admit(cepDeleteReq, null, cepObj), true);
  assert.equal(admit(cepUpdateReq, cepObj, cepObj), true);
  assert.equal(admit(
    cepUpdateReq,
    { metadata: { labels: { 'agentweaver.io/workload': 'other' } } },
    cepObj), false);
});

test('named platform-egress bundle contains exactly the reviewed Role and RoleBinding', () => {
  const bundleText = readFileSync(platformEgressManifest, 'utf8');
  const bundleObjects = parseAllDocuments(bundleText).map(document => document.toJSON());
  const kustomization = parse(readFileSync(path.join(platformEgressDir, 'kustomization.yaml'), 'utf8'));

  assert.deepEqual(sortedObjects(bundleObjects), sortedObjects(expectedPlatformEgressObjects));
  assert.deepEqual(kustomization, {
    apiVersion: 'kustomize.config.k8s.io/v1beta1',
    kind: 'Kustomization',
    namespace: 'agentweaver',
    resources: ['environment-platform-egress.yaml'],
  });
});

test('standalone render is exact and workload-root render excludes provider RBAC and policy', () => {
  const standalone = renderKustomization(platformEgressDir);
  assert.deepEqual(sortedObjects(standalone), sortedObjects(expectedPlatformEgressObjects));

  const workload = renderKustomization(path.join(root, 'deploy', 'k8s'));
  assert.equal(workload.some(resource =>
    ['Role', 'RoleBinding', 'ClusterRole', 'ClusterRoleBinding'].includes(resource.kind) &&
    resource.metadata.name === 'environment-platform-egress'), false);
  assert.equal(workload.some(resource =>
    resource.kind === 'CiliumNetworkPolicy' &&
    resource.metadata.name === 'agenthost-platform-egress'), false);

  const modelEgress = workload.find(resource =>
    resource.kind === 'CiliumNetworkPolicy' && resource.metadata.name === 'agenthost-model-egress');
  assert.deepEqual(modelEgress?.spec, {
    endpointSelector: { matchLabels: { 'agentweaver.io/workload': 'agenthost' } },
    egress: [{
      toEndpoints: [{
        matchLabels: {
          'k8s:io.kubernetes.pod.namespace': 'kube-system',
          'k8s:k8s-app': 'kube-dns',
        },
      }],
      toPorts: [{ ports: [{ port: '53', protocol: 'UDP' }, { port: '53', protocol: 'TCP' }] }],
    }],
  });
});

test('administrative guides gate installation and preserve existing RBAC during recovery', () => {
  const deploymentGuide = readFileSync(path.join(root, 'deploy', 'k8s', 'README.md'), 'utf8');
  const azureGuide = readFileSync(path.join(root, 'docs', 'guide', 'deploy-to-azure.md'), 'utf8');
  const procedure = deploymentGuide.slice(deploymentGuide.indexOf('### Install the named platform-egress Role'));

  assert.match(procedure, /reviewed target[\s\S]*confirms that Cilium is the selected platform egress provider/i);
  assert.match(procedure, /missing Cilium permission alone does not confirm/i);
  assert.match(procedure, /Stop if\s+either get fails/i);
  assert.ok(procedure.indexOf('kubectl get role environment-platform-egress') <
    procedure.indexOf('kubectl create -f -'));
  assert.ok(procedure.indexOf('kubectl get rolebinding environment-platform-egress') <
    procedure.indexOf('kubectl create -f -'));
  assert.match(procedure, /Compare the Role[\s\S]*Compare the RoleBinding/i);
  assert.match(procedure, /Stop if either object differs/i);
  assert.match(procedure, /Record each object's initial presence, UID/i);
  assert.match(procedure, /Skip matching pre-existing\s+objects/i);
  assert.match(procedure, /\$missingKinds = .*only object kinds recorded absent/i);
  assert.match(procedure, /\[regex\]::Split[\s\S]*\$missingKinds -contains \$kind[\s\S]*kubectl create -f -/i);
  assert.match(procedure, /only when `create` reports `created` and\s+readback confirms/i);
  assert.match(procedure, /If creation or\s+ownership is uncertain/i);
  assert.doesNotMatch(procedure, /kubectl\s+apply\b/i);
  assert.match(procedure, /Do not assume the grant\s+is absent/i);
  assert.match(procedure, /only when this installation created it/i);
  assert.match(procedure, /its UID matches the record/i);
  assert.match(procedure, /Preserve every pre-existing object and grant/i);
  assert.match(procedure, /If both objects existed before installation, delete neither/i);

  const narrowLink = 'deploy/k8s/README.md#install-the-named-platform-egress-role';
  assert.ok(azureGuide.includes(narrowLink));
  assert.match(azureGuide, /inspect, compare, create missing objects, and record both objects/i);
  assert.match(azureGuide, /reviewed target configuration confirms Cilium as the selected\s+platform egress provider/i);
  assert.match(azureGuide, /If the check cannot run or cannot[\s\S]*resolve the caller's authorization/i);
  assert.match(azureGuide, /missing Cilium permission alone does not confirm/i);
  assert.match(azureGuide, /Sandbox, BuildTest, or cluster-scoped permissions/i);

  const architecture = readFileSync(path.join(root, 'docs', 'architecture', 'environment-egress.md'), 'utf8');
  assert.match(architecture, /administrator-applied Role[\s\S]*get`, `update`, and `patch`/i);
  assert.match(architecture, /provider uses the named grant to read and replace/i);
  assert.match(architecture, /Note over C,K: Environment Role grants get, update, and patch/i);
});

test('checked-in RBAC manifests grant protected identities no effective admission-guard writes', () => {
  const workload = renderKustomization(path.join(root, 'deploy', 'k8s'));
  const proof = renderKustomization(proofDir);
  const platformEgress = renderKustomization(platformEgressDir);

  const protectedServiceAccounts = [
    'environment',
    'environment-platform-policy-worker',
    'environment-platform-policy-reader',
    'environment-platform-egress-writer',
    'events-and-sessions',
    'knowledge',
    'orchestrator',
    'projects-config',
    'gateway',
    'mcp',
    'web',
    'identity-broker',
    'p1-postgres-migration',
    'identity-broker-migration',
    'projects-config-migration',
    'foundation-probe',
  ];

  const allManifests = [...resources, ...workload, ...platformEgress, ...proof];
  const clusterRoles = new Map(
    allManifests
      .filter(r => r.kind === 'ClusterRole')
      .map(r => [r.metadata.name, r]));
  const clusterRoleBindings = allManifests.filter(r => r.kind === 'ClusterRoleBinding');

  const guardName = 'environment-platform-policy-sealed-epoch';
  const guardResources = ['validatingadmissionpolicies', 'validatingadmissionpolicybindings'];
  const writeVerbs = new Set(['create', 'update', 'patch', 'delete', 'deletecollection', '*']);

  const saGroups = new Set([
    'system:serviceaccounts',
    'system:serviceaccounts:agentweaver',
    'system:authenticated',
  ]);
  const saUsers = new Set(
    protectedServiceAccounts.map(sa => `system:serviceaccount:agentweaver:${sa}`));
  const saNames = new Set(protectedServiceAccounts);

  const matchesProtectedSubject = subject => {
    if (subject.kind === 'ServiceAccount') {
      return subject.namespace === 'agentweaver' && saNames.has(subject.name);
    }
    if (subject.kind === 'User') return saUsers.has(subject.name);
    if (subject.kind === 'Group') return saGroups.has(subject.name);
    return false;
  };

  const ruleGrantsGuardWrite = rule => {
    const groups = rule.apiGroups ?? [];
    const res = rule.resources ?? [];
    const verbs = rule.verbs ?? [];
    const names = rule.resourceNames ?? [];

    const matchesGroup = groups.includes('admissionregistration.k8s.io') || groups.includes('*');
    const matchesResource = res.includes('*') || guardResources.some(gr => res.includes(gr));
    const matchesVerb = verbs.some(v => writeVerbs.has(v));
    const matchesName = names.length === 0 || names.includes(guardName) || names.includes('*');

    return matchesGroup && matchesResource && matchesVerb && matchesName;
  };

  for (const binding of clusterRoleBindings) {
    if (!(binding.subjects ?? []).some(matchesProtectedSubject)) continue;

    assert.equal(binding.roleRef?.kind, 'ClusterRole',
      `ClusterRoleBinding/${binding.metadata.name} must reference a ClusterRole`);
    const role = clusterRoles.get(binding.roleRef.name);
    assert.ok(role,
      `ClusterRoleBinding/${binding.metadata.name} references unknown ClusterRole/${binding.roleRef.name}`);

    for (const rule of role.rules ?? []) {
      assert.equal(ruleGrantsGuardWrite(rule), false,
        `ClusterRoleBinding/${binding.metadata.name} -> ClusterRole/${role.metadata.name} grants admission-guard write`);
    }
  }
});
