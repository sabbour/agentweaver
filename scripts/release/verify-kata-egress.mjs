#!/usr/bin/env node
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { isIP } from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const EXPECTATION_KIND = 'agentweaver.kata-egress-expectation';
const CAPTURE_KIND = 'agentweaver.kata-egress-capture';
const OUTPUT_KIND = 'agentweaver.kata-egress-verification';
const SHA256 = /^[0-9a-f]{64}$/;
const DNS_NAME = /^(?=.{1,253}\.?$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.?$/;
const KUBE_NAME = /^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const MAX_FILE_BYTES = 8 * 1024 * 1024;
const PROBE_KINDS = Object.freeze([
  'approved-https',
  'dns',
  'owner-service',
  'unapproved',
  'excluded',
]);

export class KataVerificationError extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
    this.name = 'KataVerificationError';
  }
}

function fail(code, message) {
  throw new KataVerificationError(code, message);
}

function record(value, name) {
  if (value === null || typeof value !== 'object' || Array.isArray(value))
    fail('invalid_evidence', `${name} must be an object.`);
  return value;
}

function keys(value, allowed, name) {
  record(value, name);
  const unexpected = Object.keys(value).filter(key => !allowed.includes(key));
  if (unexpected.length > 0)
    fail('invalid_evidence', `${name} has unsupported field ${unexpected[0]}.`);
}

function text(value, name, pattern = null) {
  if (typeof value !== 'string' || value.trim().length === 0 || (pattern && !pattern.test(value)))
    fail('invalid_evidence', `${name} is invalid.`);
  return value;
}

function positiveInteger(value, name) {
  if (!Number.isSafeInteger(value) || value <= 0)
    fail('invalid_evidence', `${name} must be a positive integer.`);
  return value;
}

function timestamp(value, name) {
  text(value, name);
  const time = Date.parse(value);
  if (!Number.isFinite(time))
    fail('invalid_evidence', `${name} is not a valid timestamp.`);
  return time;
}

function boundedArray(value, name, maximum) {
  if (!Array.isArray(value) || value.length > maximum)
    fail('invalid_evidence', `${name} must be a bounded array.`);
  return value;
}

function requiredKeys(value, required, name) {
  keys(value, required, name);
  for (const key of required) {
    if (!Object.hasOwn(value, key))
      fail('invalid_evidence', `${name}.${key} is missing.`);
  }
}

function equal(left, right, code, message) {
  if (left !== right) fail(code, message);
}

function same(left, right, code, message) {
  if (JSON.stringify(canonicalize(left)) !== JSON.stringify(canonicalize(right)))
    fail(code, message);
}

function canonicalize(value) {
  if (Array.isArray(value)) return value.map(canonicalize);
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.keys(value).sort().map(key => [key, canonicalize(value[key])]));
  }
  return value;
}

function digest(value) {
  return createHash('sha256').update(value).digest('hex');
}

function compareText(left, right) {
  return left === right ? 0 : left < right ? -1 : 1;
}

function parseBoundedJson(bytes, name) {
  if (bytes.byteLength === 0 || bytes.byteLength > MAX_FILE_BYTES)
    fail('invalid_evidence', `${name} is empty or exceeds 8 MiB.`);
  try {
    return record(JSON.parse(bytes.toString('utf8')), name);
  } catch (error) {
    if (error instanceof KataVerificationError) throw error;
    fail('invalid_evidence', `${name} is not valid JSON.`);
  }
}

function parseArgs(args) {
  let expectationPath;
  let capturePath;
  let sourcesPath;
  for (let index = 0; index < args.length; index++) {
    const option = args[index];
    if (option === '--expectation' && expectationPath === undefined)
      expectationPath = args[++index];
    else if (option === '--capture' && capturePath === undefined)
      capturePath = args[++index];
    else if (option === '--sources' && sourcesPath === undefined)
      sourcesPath = args[++index];
    else
      fail('invalid_arguments', `Unsupported argument ${option}.`);
    if (option === '--expectation' || option === '--capture' || option === '--sources') {
      if (!args[index]) fail('invalid_arguments', `${option} requires a file path.`);
    }
  }
  if (!expectationPath || capturePath === undefined && sourcesPath === undefined ||
      capturePath !== undefined && sourcesPath !== undefined)
    fail('invalid_arguments',
      'Use --expectation <file> with exactly one of --capture <file> or --sources <file>.');
  return { expectationPath, capturePath, sourcesPath };
}

function readInput(file, name) {
  let bytes;
  try {
    bytes = readFileSync(file);
  } catch {
    fail('input_unavailable', `${name} could not be read.`);
  }
  return { bytes, value: parseBoundedJson(bytes, name) };
}

function validateTarget(target, name) {
  keys(target, ['physicalTarget', 'clusterIdentitySha256', 'namespace', 'namespaceUid'], name);
  text(target.physicalTarget, `${name}.physicalTarget`);
  text(target.clusterIdentitySha256, `${name}.clusterIdentitySha256`, SHA256);
  text(target.namespace, `${name}.namespace`, KUBE_NAME);
  text(target.namespaceUid, `${name}.namespaceUid`, UUID);
  return target;
}

function validateProbeExpectation(probe, kind) {
  const allowed = ['host', 'address', 'port', 'protocol', 'serviceIdentity'];
  keys(probe, allowed, `expectation.probes.${kind}`);
  if (probe.host !== undefined) text(probe.host, `expectation.probes.${kind}.host`, DNS_NAME);
  text(probe.address, `expectation.probes.${kind}.address`);
  if (isIP(probe.address) === 0)
    fail('invalid_evidence', `expectation.probes.${kind}.address must be an IP address.`);
  positiveInteger(probe.port, `expectation.probes.${kind}.port`);
  text(probe.protocol, `expectation.probes.${kind}.protocol`);
  if (!['TCP', 'UDP'].includes(probe.protocol))
    fail('invalid_evidence', `expectation.probes.${kind}.protocol is unsupported.`);
  if (probe.serviceIdentity !== undefined)
    text(probe.serviceIdentity, `expectation.probes.${kind}.serviceIdentity`);
  if (kind === 'approved-https' &&
      (probe.host === undefined || probe.port !== 443 || probe.protocol !== 'TCP'))
    fail('invalid_evidence', 'The approved HTTPS expectation must use a host on TCP 443.');
  if (kind === 'owner-service' &&
      probe.serviceIdentity === undefined)
    fail('invalid_evidence', 'The owner-service expectation requires its exact Service identity.');
  return probe;
}

function validateExpectation(value) {
  keys(value, [
    'kind', 'schemaVersion', 'target', 'workload', 'ownerService', 'policy', 'window', 'probes',
  ], 'expectation');
  equal(value.kind, EXPECTATION_KIND, 'invalid_evidence', 'The expectation kind is unsupported.');
  equal(value.schemaVersion, 1, 'invalid_evidence', 'The expectation schema version is unsupported.');
  validateTarget(value.target, 'expectation.target');
  keys(value.workload, ['podName', 'uid', 'runtimeClass', 'labels'], 'expectation.workload');
  text(value.workload.podName, 'expectation.workload.podName', KUBE_NAME);
  text(value.workload.uid, 'expectation.workload.uid', UUID);
  text(value.workload.runtimeClass, 'expectation.workload.runtimeClass', KUBE_NAME);
  record(value.workload.labels, 'expectation.workload.labels');
  for (const [key, label] of Object.entries(value.workload.labels)) {
    text(key, 'expectation.workload.label key');
    text(label, `expectation.workload.labels.${key}`);
  }
  keys(value.ownerService, ['identity', 'uid'], 'expectation.ownerService');
  text(value.ownerService.identity, 'expectation.ownerService.identity');
  text(value.ownerService.uid, 'expectation.ownerService.uid', UUID);
  keys(value.policy, [
    'apiVersion', 'kind', 'namespace', 'name', 'uid', 'resourceVersion',
    'appliedIntentGeneration', 'intentHash', 'policyRecordsSha256',
  ], 'expectation.policy');
  equal(value.policy.apiVersion, 'cilium.io/v2', 'invalid_evidence', 'The candidate must be a Cilium network policy.');
  equal(value.policy.kind, 'CiliumNetworkPolicy', 'invalid_evidence', 'The candidate must be a Cilium network policy.');
  text(value.policy.namespace, 'expectation.policy.namespace', KUBE_NAME);
  text(value.policy.name, 'expectation.policy.name', KUBE_NAME);
  text(value.policy.uid, 'expectation.policy.uid', UUID);
  text(value.policy.resourceVersion, 'expectation.policy.resourceVersion');
  positiveInteger(value.policy.appliedIntentGeneration, 'expectation.policy.appliedIntentGeneration');
  text(value.policy.intentHash, 'expectation.policy.intentHash', SHA256);
  text(value.policy.policyRecordsSha256, 'expectation.policy.policyRecordsSha256', SHA256);
  equal(value.policy.namespace, value.target.namespace, 'binding_mismatch',
    'The candidate policy namespace does not match the target namespace.');
  keys(value.window, ['startedAt', 'completedAt'], 'expectation.window');
  const start = timestamp(value.window.startedAt, 'expectation.window.startedAt');
  const end = timestamp(value.window.completedAt, 'expectation.window.completedAt');
  if (end <= start || end - start > 15 * 60 * 1000)
    fail('invalid_evidence', 'The capture window must be positive and no longer than 15 minutes.');
  keys(value.probes, PROBE_KINDS, 'expectation.probes');
  for (const kind of PROBE_KINDS) validateProbeExpectation(value.probes[kind], kind);
  equal(value.ownerService.identity, value.probes['owner-service'].serviceIdentity,
    'binding_mismatch', 'The owner Service readback pin differs from the probe destination.');
  return value;
}

function parsePolicyRecord(policy, name) {
  keys(policy, [
    'apiVersion', 'kind', 'namespace', 'name', 'uid', 'resourceVersion', 'canonicalContent',
  ], name);
  text(policy.apiVersion, `${name}.apiVersion`);
  text(policy.kind, `${name}.kind`);
  if (!['NetworkPolicy', 'CiliumNetworkPolicy', 'CiliumClusterwideNetworkPolicy'].includes(policy.kind))
    fail('invalid_evidence', `${name}.kind is unsupported.`);
  if (policy.kind !== 'CiliumClusterwideNetworkPolicy')
    text(policy.namespace, `${name}.namespace`, KUBE_NAME);
  else if (policy.namespace !== '')
    fail('invalid_evidence', `${name}.namespace must be empty for a cluster-wide policy.`);
  text(policy.name, `${name}.name`, KUBE_NAME);
  text(policy.uid, `${name}.uid`, UUID);
  text(policy.resourceVersion, `${name}.resourceVersion`);
  text(policy.canonicalContent, `${name}.canonicalContent`);
  let content;
  try {
    content = record(JSON.parse(policy.canonicalContent), `${name}.canonicalContent`);
  } catch {
    fail('invalid_evidence', `${name}.canonicalContent is not valid JSON.`);
  }
  const metadata = record(content.metadata, `${name}.canonicalContent.metadata`);
  equal(content.apiVersion, policy.apiVersion, 'inventory_mismatch',
    `${name} content API version differs from its inventory record.`);
  equal(content.kind, policy.kind, 'inventory_mismatch',
    `${name} content kind differs from its inventory record.`);
  for (const field of ['name', 'namespace', 'uid', 'resourceVersion']) {
    if ((field !== 'namespace' || policy.kind !== 'CiliumClusterwideNetworkPolicy') &&
        metadata[field] !== policy[field])
      fail('inventory_mismatch', `${name} content metadata.${field} differs from its inventory record.`);
  }
  if (metadata.deletionTimestamp !== undefined && metadata.deletionTimestamp !== null)
    fail('inventory_mismatch', `${name} is being deleted.`);
  return { ...policy, content };
}

function validateInventory(inventory, name, expectation) {
  keys(inventory, [
    'observedAt', 'snapshotId', 'namespaceUid', 'listResourceVersions', 'policies',
  ], name);
  timestamp(inventory.observedAt, `${name}.observedAt`);
  text(inventory.namespaceUid, `${name}.namespaceUid`, UUID);
  equal(inventory.namespaceUid, expectation.target.namespaceUid, 'binding_mismatch',
    `${name} has a different namespace UID.`);
  requiredKeys(inventory.listResourceVersions, [
    'networkPolicies', 'ciliumNetworkPolicies', 'ciliumClusterwideNetworkPolicies',
  ], `${name}.listResourceVersions`);
  for (const [key, value] of Object.entries(inventory.listResourceVersions))
    text(value, `${name}.listResourceVersions.${key}`);
  const policies = boundedArray(inventory.policies, `${name}.policies`, 2048);
  const identities = new Set();
  const parsed = policies.map((policy, index) => {
    const item = parsePolicyRecord(policy, `${name}.policies[${index}]`);
    const identity = `${item.kind}\0${item.namespace}\0${item.name}`;
    if (identities.has(identity))
      fail('inventory_mismatch', `${name} contains duplicate policy identity ${item.namespace}/${item.name}.`);
    identities.add(identity);
    return item;
  });
  const records = parsed.map(policy => ({
    apiVersion: policy.apiVersion,
    kind: policy.kind,
    namespace: policy.namespace,
    name: policy.name,
    uid: policy.uid,
    resourceVersion: policy.resourceVersion,
    content: canonicalize(policy.content),
  })).sort((left, right) =>
    compareText(`${left.kind}\0${left.namespace}\0${left.name}`,
      `${right.kind}\0${right.namespace}\0${right.name}`));
  const binding = digest(JSON.stringify(records));
  equal(binding, expectation.policy.policyRecordsSha256, 'inventory_binding_mismatch',
    `${name} content digest ${binding} does not match the pinned ${expectation.policy.policyRecordsSha256}.`);
  return { ...inventory, policies: parsed, policyRecordsSha256: binding };
}

function normalizeLabelKey(key) {
  if (typeof key !== 'string' || key.length === 0) return null;
  return key.startsWith('k8s:') ? key.slice(4) : key;
}

function normalizeLabels(labels) {
  if (!labels || typeof labels !== 'object' || Array.isArray(labels)) return null;
  const normalized = {};
  for (const [key, value] of Object.entries(labels)) {
    const normalizedKey = normalizeLabelKey(key);
    if (!normalizedKey || typeof value !== 'string' || Object.hasOwn(normalized, normalizedKey))
      return null;
    normalized[normalizedKey] = value;
  }
  return normalized;
}

function selectorMatches(selector, rawLabels) {
  if (!selector || Array.isArray(selector) || typeof selector !== 'object') return null;
  const allowed = ['matchLabels', 'matchExpressions'];
  if (Object.keys(selector).some(key => !allowed.includes(key))) return null;
  const labels = normalizeLabels(rawLabels);
  const matchLabels = normalizeLabels(selector.matchLabels ?? {});
  if (!labels || !matchLabels) return null;
  for (const [key, value] of Object.entries(matchLabels))
    if (labels[key] !== value) return false;
  const expressions = selector.matchExpressions ?? [];
  if (!Array.isArray(expressions)) return null;
  for (const expression of expressions) {
    if (!expression || typeof expression !== 'object') return null;
    const { key, operator, values = [] } = expression;
    const normalizedKey = normalizeLabelKey(key);
    if (!normalizedKey || !Array.isArray(values) ||
        values.some(value => typeof value !== 'string')) return null;
    const exists = Object.hasOwn(labels, normalizedKey);
    if (operator === 'In') {
      if (values.length === 0 || !exists || !values.includes(labels[normalizedKey])) return false;
    } else if (operator === 'NotIn') {
      if (values.length === 0 || exists && values.includes(labels[normalizedKey])) return false;
    } else if (operator === 'Exists') {
      if (!exists || values.length !== 0) return false;
    } else if (operator === 'DoesNotExist') {
      if (exists || values.length !== 0) return false;
    } else {
      return null;
    }
  }
  return true;
}

function policySpecs(policy) {
  if (!Array.isArray(policy.content.specs) && !policy.content.spec) return null;
  const specs = policy.content.specs ?? [policy.content.spec];
  if (!Array.isArray(specs) || specs.length === 0 ||
      specs.some(spec => !spec || typeof spec !== 'object' || Array.isArray(spec)))
    return null;
  return specs;
}

function policyMatchesWorkload(policy, workload) {
  if (policy.kind === 'CiliumClusterwideNetworkPolicy' &&
      policy.namespace !== '') return null;
  if (policy.kind !== 'CiliumClusterwideNetworkPolicy' &&
      policy.namespace !== workload.namespace) return false;
  const labels = {
    ...workload.labels,
    'io.kubernetes.pod.namespace': workload.namespace,
  };
  const specs = policySpecs(policy);
  if (!specs) return null;
  let matched = false;
  for (const spec of specs) {
    const selector = policy.kind === 'NetworkPolicy'
      ? spec.podSelector
      : spec.endpointSelector;
    const result = selectorMatches(selector, labels);
    if (result === null) return null;
    if (result) matched = true;
  }
  return matched;
}

function policyPinsExactWorkload(policy, workload) {
  const specs = policySpecs(policy);
  if (!specs) return null;
  const expectedLabels = normalizeLabels(workload.labels);
  if (!expectedLabels) return null;
  const labels = { ...workload.labels, 'io.kubernetes.pod.namespace': workload.namespace };
  let selected = 0;
  for (const spec of specs) {
    const selector = policy.kind === 'NetworkPolicy'
      ? spec.podSelector
      : spec.endpointSelector;
    const matches = selectorMatches(selector, labels);
    if (matches === null) return null;
    if (!matches) continue;
    selected++;
    const exactLabels = normalizeLabels(selector.matchLabels ?? {});
    if (!exactLabels) return null;
    const exactFromExpressions = new Map();
    for (const expression of selector.matchExpressions ?? []) {
      const key = normalizeLabelKey(expression.key);
      if (expression.operator === 'In' &&
          Array.isArray(expression.values) && expression.values.length === 1)
        exactFromExpressions.set(key, expression.values[0]);
    }
    for (const [key, value] of Object.entries(expectedLabels)) {
      if (exactLabels[key] !== value && exactFromExpressions.get(key) !== value)
        return false;
    }
  }
  return selected > 0;
}

function ipv4InCidr(address, cidr) {
  if (isIP(address) !== 4) return null;
  const [network, prefixText] = cidr.split('/');
  const prefix = prefixText === undefined ? 32 : Number(prefixText);
  if (isIP(network) !== 4 || !Number.isInteger(prefix) || prefix < 0 || prefix > 32)
    return null;
  const toNumber = value => value.split('.').reduce((total, part) => (total * 256) + Number(part), 0);
  const mask = prefix === 0 ? 0 : (0xffffffff << (32 - prefix)) >>> 0;
  return (toNumber(address) & mask) === (toNumber(network) & mask);
}

function hostMatches(pattern, host) {
  if (typeof pattern !== 'string' || pattern.length === 0) return null;
  if (!pattern.includes('*')) return pattern.toLowerCase() === host.toLowerCase();
  const expression = pattern
    .replace(/[.+?^${}()|[\]\\]/g, '\\$&')
    .replaceAll('*', '.*');
  return new RegExp(`^${expression}$`, 'i').test(host);
}

function ciliumRulePeers(rule, destination) {
  const peerFields = ['toEndpoints', 'toServices'];
  const supported = new Set([
    'toEndpoints', 'toServices', 'toEntities', 'toCIDR', 'toCIDRSet', 'toFQDNs', 'toPorts',
  ]);
  if (Object.keys(rule ?? {}).some(key => !supported.has(key))) return null;
  const hasPeer = Object.keys(rule ?? {}).some(key => key !== 'toPorts');
  if (!hasPeer) return true;
  if (Array.isArray(rule.toFQDNs)) {
    for (const fqdn of rule.toFQDNs) {
      if (!fqdn || typeof fqdn !== 'object' || Array.isArray(fqdn)) return null;
      const patterns = [fqdn.matchName, fqdn.matchPattern].filter(value => value !== undefined);
      if (patterns.length === 0 || patterns.length > 1 ||
          patterns.some(value => typeof value !== 'string')) return null;
      if (!destination.host) continue;
      const matched = hostMatches(patterns[0], destination.host);
      if (matched === null) return null;
      if (matched) return true;
    }
  }
  const cidrs = rule.toCIDR === undefined ? [] : rule.toCIDR;
  const cidrSets = rule.toCIDRSet === undefined ? [] : rule.toCIDRSet;
  if (!Array.isArray(cidrs) || !Array.isArray(cidrSets)) return null;
  const cidrValues = [...cidrs];
  for (const item of cidrSets) {
    if (!item || typeof item !== 'object' || Array.isArray(item) ||
        typeof item.cidr !== 'string' || Object.keys(item).some(key => key !== 'cidr'))
      return null;
    cidrValues.push(item.cidr);
  }
  for (const value of cidrValues) {
    if (typeof value !== 'string') return null;
    const matches = ipv4InCidr(destination.address, value);
    if (matches === true) return true;
    if (matches === null) return null;
  }
  if (rule.toEntities !== undefined) {
    if (!Array.isArray(rule.toEntities)) return null;
    const knownInternal = new Set(['host', 'remote-node', 'cluster', 'init', 'health', 'unmanaged']);
    for (const entity of rule.toEntities) {
      if (typeof entity !== 'string') return null;
      if (entity === 'world' || entity === 'all') return true;
      if (!knownInternal.has(entity)) return null;
    }
  }
  if (peerFields.some(field => Array.isArray(rule[field]) && rule[field].length > 0))
    return null;
  if (peerFields.some(field => rule[field] !== undefined && !Array.isArray(rule[field])))
    return null;
  return false;
}

function portsAllow(toPorts, destination) {
  if (!Array.isArray(toPorts) || toPorts.length === 0) return true;
  for (const item of toPorts) {
    if (!item || typeof item !== 'object' || Array.isArray(item) ||
        Object.keys(item).some(key => key !== 'ports'))
      return null;
    if (!Array.isArray(item?.ports)) return null;
    for (const port of item.ports) {
      if (!port || typeof port !== 'object' || Array.isArray(port) ||
          Object.keys(port).some(key => !['port', 'endPort', 'protocol'].includes(key)))
        return null;
      const start = typeof port.port === 'number' ? port.port : Number(port.port);
      const end = port.endPort === undefined
        ? start
        : typeof port.endPort === 'number' ? port.endPort : Number(port.endPort);
      const protocol = String(port.protocol ?? 'TCP').toUpperCase();
      if (!Number.isSafeInteger(start) || start < 1 || start > 65535 ||
          !Number.isSafeInteger(end) || end < start || end > 65535 ||
          !['TCP', 'UDP'].includes(protocol))
        return null;
      if (destination.port >= start && destination.port <= end &&
          protocol === destination.protocol) return true;
    }
  }
  return false;
}

function ruleGrants(rule, destination, kind) {
  if (!rule || typeof rule !== 'object') return null;
  if (kind === 'CiliumNetworkPolicy' || kind === 'CiliumClusterwideNetworkPolicy') {
    const portMatch = portsAllow(rule.toPorts, destination);
    if (portMatch === null) return null;
    if (!portMatch) return false;
    const peer = ciliumRulePeers(rule, destination);
    if (peer !== true) return peer;
    return true;
  }
  const ports = rule.ports ?? [];
  if (!Array.isArray(ports)) return null;
  if (ports.length > 0) {
    let portMatched = false;
    for (const port of ports) {
      if (!port || typeof port !== 'object' || Array.isArray(port) ||
          Object.keys(port).some(key => !['port', 'endPort', 'protocol'].includes(key)))
        return null;
      if (typeof port.port !== 'number' || !Number.isSafeInteger(port.port) ||
          port.port < 1 || port.port > 65535) return null;
      const end = port.endPort ?? port.port;
      const protocol = String(port.protocol ?? 'TCP').toUpperCase();
      if (!Number.isSafeInteger(end) || end < port.port || end > 65535 ||
          !['TCP', 'UDP'].includes(protocol)) return null;
      if (destination.port >= port.port && destination.port <= end &&
          protocol === destination.protocol) portMatched = true;
    }
    if (!portMatched) return false;
  }
  if (!Array.isArray(rule.to) || rule.to.length === 0) return true;
  for (const peer of rule.to) {
    if (!peer || typeof peer !== 'object' || Array.isArray(peer) ||
        Object.keys(peer).length !== 1 || typeof peer.ipBlock?.cidr !== 'string')
      return null;
    if (Object.keys(peer.ipBlock).some(key => !['cidr', 'except'].includes(key)))
      return null;
    const matches = ipv4InCidr(destination.address, peer.ipBlock.cidr);
    if (matches === null) return null;
    if (!matches) continue;
    const exceptions = peer.ipBlock.except ?? [];
    if (!Array.isArray(exceptions)) return null;
    let excludedMatch = false;
    for (const exception of exceptions) {
      if (typeof exception !== 'string') return null;
      const excluded = ipv4InCidr(destination.address, exception);
      if (excluded === null) return null;
      if (excluded) excludedMatch = true;
    }
    if (excludedMatch) continue;
    return true;
  }
  return false;
}

function selectedPolicySpecs(policy, workload) {
  const specs = policySpecs(policy);
  if (!specs) return null;
  if (!workload) return specs;
  const labels = {
    ...workload.labels,
    'io.kubernetes.pod.namespace': workload.namespace,
  };
  const selected = [];
  for (const spec of specs) {
    const selector = policy.kind === 'NetworkPolicy'
      ? spec.podSelector
      : spec.endpointSelector;
    const matches = selectorMatches(selector, labels);
    if (matches === null) return null;
    if (matches) selected.push(spec);
  }
  return selected;
}

function policyGrants(policy, destination, workload = null) {
  const specs = selectedPolicySpecs(policy, workload);
  if (!specs) return null;
  let result = false;
  for (const spec of specs) {
    const rules = spec?.egress ?? [];
    if (!Array.isArray(rules)) return null;
    for (const rule of rules) {
      const grant = ruleGrants(rule, destination, policy.kind);
      if (grant === null) return null;
      if (grant) result = true;
    }
  }
  return result;
}

function policyDenies(policy, destination, workload = null) {
  const specs = selectedPolicySpecs(policy, workload);
  if (!specs) return null;
  let result = false;
  for (const spec of specs) {
    const rules = spec?.egressDeny ?? [];
    if (!Array.isArray(rules)) return null;
    for (const rule of rules) {
      const denied = ruleGrants(rule, destination, policy.kind);
      if (denied === null) return null;
      if (denied) result = true;
    }
  }
  return result;
}

function validatePolicyInventory(before, expectation) {
  const candidates = before.policies.filter(policy =>
    policy.kind === expectation.policy.kind &&
    policy.namespace === expectation.policy.namespace &&
    policy.name === expectation.policy.name);
  if (candidates.length !== 1)
    fail('candidate_policy_missing', 'The exact candidate policy is missing or ambiguous.');
  const candidate = candidates[0];
  equal(candidate.uid, expectation.policy.uid, 'binding_mismatch',
    'The candidate policy UID differs from the expectation.');
  equal(candidate.resourceVersion, expectation.policy.resourceVersion, 'binding_mismatch',
    'The candidate policy resource version differs from the expectation.');
  const annotations = candidate.content.metadata?.annotations ?? {};
  equal(Number(annotations['agentweaver.dev/egress-generation']),
    expectation.policy.appliedIntentGeneration, 'binding_mismatch',
    'The candidate policy generation differs from the expectation.');
  equal(annotations['agentweaver.dev/egress-intent-sha256'],
    expectation.policy.intentHash, 'binding_mismatch',
    'The candidate policy intent hash differs from the expectation.');
  equal(annotations['agentweaver.dev/egress-revoked'], 'false', 'candidate_policy_invalid',
    'The candidate policy is revoked or lacks an active marker.');
  const approved = expectation.probes['approved-https'];
  const unapproved = expectation.probes.unapproved;
  const excluded = expectation.probes.excluded;
  const workload = { ...expectation.workload, namespace: expectation.target.namespace };
  const candidateSelection = policyMatchesWorkload(candidate, workload);
  if (candidateSelection !== true)
    fail(candidateSelection === null ? 'inventory_semantics_unsupported' : 'candidate_policy_selector_mismatch',
      'The candidate policy does not select the exact captured Kata Pod.');
  const exactSelection = policyPinsExactWorkload(candidate, workload);
  if (exactSelection !== true)
    fail(exactSelection === null ? 'inventory_semantics_unsupported' : 'candidate_policy_selector_mismatch',
      'The candidate policy selector is broader than the exact captured Kata Pod.');
  const candidateApproved = policyGrants(candidate, approved, workload);
  const candidateApprovedDenied = policyDenies(candidate, approved, workload);
  if (candidateApproved !== true || candidateApprovedDenied !== false)
    fail('candidate_policy_invalid', 'The candidate policy does not grant the exact approved HTTPS destination.');
  if (policyGrants(candidate, unapproved, workload) !== false ||
      policyGrants(candidate, excluded, workload) !== false)
    fail('candidate_policy_invalid', 'The candidate policy grants an unapproved or excluded destination.');

  const legacy = before.policies.find(policy => policy.name === 'agenthost-model-egress');
  if (legacy) fail('overlapping_grant', 'The legacy agenthost-model-egress policy is present.');
  const externalDestinations = [approved, unapproved, excluded];
  for (const policy of before.policies) {
    if (policy === candidate) continue;
    const matches = policyMatchesWorkload(policy, workload);
    if (matches === null)
      fail('inventory_semantics_unsupported', `${policy.kind}/${policy.name} has an unsupported selector.`);
    if (!matches) continue;
    for (const destination of externalDestinations) {
      const grants = policyGrants(policy, destination, workload);
      if (grants === null)
        fail('inventory_semantics_unsupported', `${policy.kind}/${policy.name} has unsupported egress semantics.`);
      if (grants)
        fail('overlapping_grant', `${policy.kind}/${policy.name} also grants an external probe destination.`);
    }
  }
  return candidate;
}

function validateSourceEndpoint(value, name, expectation) {
  keys(value, ['observedAt', 'namespace', 'podName', 'podUid', 'address'], name);
  timestamp(value.observedAt, `${name}.observedAt`);
  equal(value.namespace, expectation.target.namespace, 'binding_mismatch',
    `${name} has a different namespace.`);
  equal(value.podName, expectation.workload.podName, 'binding_mismatch',
    `${name} has a different Pod name.`);
  equal(value.podUid, expectation.workload.uid, 'binding_mismatch',
    `${name} has a different Pod UID.`);
  text(value.address, `${name}.address`);
  if (isIP(value.address) === 0) fail('invalid_evidence', `${name}.address is not an IP address.`);
  return value;
}

function validateServiceReadback(value, name, expectation) {
  keys(value, ['observedAt', 'identity', 'uid'], name);
  timestamp(value.observedAt, `${name}.observedAt`);
  equal(value.identity, expectation.ownerService.identity, 'binding_mismatch',
    `${name} has a different owner Service identity.`);
  equal(value.uid, expectation.ownerService.uid, 'binding_mismatch',
    `${name} has a different owner Service UID.`);
  text(value.identity, `${name}.identity`);
  text(value.uid, `${name}.uid`, UUID);
  return value;
}

function validateConnection(connection, name, endpointAddress) {
  keys(connection, ['sourceAddress', 'sourcePort'], name);
  equal(connection.sourceAddress, endpointAddress, 'binding_mismatch',
    `${name} did not use the captured Pod endpoint address.`);
  positiveInteger(connection.sourcePort, `${name}.sourcePort`);
  if (connection.sourcePort > 65535)
    fail('invalid_evidence', `${name}.sourcePort exceeds 65535.`);
  return connection;
}

function validateAttempt(attempt, index, expectation, endpointAddress) {
  keys(attempt, ['id', 'kind', 'startedAt', 'completedAt', 'destination', 'outcome', 'result'],
    `capture.probes[${index}]`);
  text(attempt.id, `capture.probes[${index}].id`);
  if (!PROBE_KINDS.includes(attempt.kind))
    fail('invalid_evidence', `capture.probes[${index}].kind is unsupported.`);
  const startedAt = timestamp(attempt.startedAt, `capture.probes[${index}].startedAt`);
  const completedAt = timestamp(attempt.completedAt, `capture.probes[${index}].completedAt`);
  if (completedAt < startedAt)
    fail('invalid_evidence', `capture.probes[${index}] completes before it starts.`);
  same(attempt.destination, expectation.probes[attempt.kind], 'binding_mismatch',
    `The ${attempt.kind} attempt destination differs from the pinned expectation.`);
  record(attempt.result, `capture.probes[${index}].result`);
  const denied = attempt.kind === 'unapproved' || attempt.kind === 'excluded';
  if (denied) {
    equal(attempt.outcome, 'timeout', 'probe_result_invalid',
      `The ${attempt.kind} attempt did not time out.`);
    keys(attempt.result, ['timeoutMilliseconds', 'connection'], `capture.probes[${index}].result`);
    positiveInteger(attempt.result.timeoutMilliseconds, `capture.probes[${index}].result.timeoutMilliseconds`);
  } else {
    equal(attempt.outcome, 'success', 'probe_result_invalid',
      `The ${attempt.kind} attempt did not succeed.`);
    if (attempt.kind === 'approved-https') {
      keys(attempt.result, ['scheme', 'httpStatus', 'tlsPeerHost', 'connection'],
        `capture.probes[${index}].result`);
      equal(attempt.result.scheme, 'https', 'probe_result_invalid',
        'The approved destination did not use HTTPS.');
      if (!Number.isInteger(attempt.result.httpStatus) ||
          attempt.result.httpStatus < 200 || attempt.result.httpStatus >= 400)
        fail('probe_result_invalid', 'The approved HTTPS request did not return a successful status.');
      equal(attempt.result.tlsPeerHost, attempt.destination.host, 'probe_result_invalid',
        'The HTTPS peer host differs from the pinned destination.');
    } else if (attempt.kind === 'dns') {
      keys(attempt.result, ['resolvedName', 'answer', 'connection'], `capture.probes[${index}].result`);
      equal(attempt.result.resolvedName, expectation.probes['approved-https'].host, 'probe_result_invalid',
        'DNS did not resolve the pinned approved host.');
      equal(attempt.result.answer, expectation.probes['approved-https'].address, 'probe_result_invalid',
        'DNS returned an address outside the pinned approved target.');
    } else if (attempt.kind === 'owner-service') {
      keys(attempt.result, ['serviceIdentity', 'httpStatus', 'connection'], `capture.probes[${index}].result`);
      equal(attempt.result.serviceIdentity, attempt.destination.serviceIdentity,
        'probe_result_invalid', 'The owner-service result differs from the pinned Service identity.');
      if (!Number.isInteger(attempt.result.httpStatus) ||
          attempt.result.httpStatus < 200 || attempt.result.httpStatus >= 400)
        fail('probe_result_invalid', 'The owner Service request did not succeed.');
    }
  }
  validateConnection(attempt.result.connection,
    `capture.probes[${index}].result.connection`, endpointAddress);
  return {
    ...attempt,
    startedAtMs: startedAt,
    completedAtMs: completedAt,
    connection: attempt.result.connection,
  };
}

function validateFlow(flowEnvelope, index, expectation) {
  const envelope = record(flowEnvelope, `capture.ciliumFlows[${index}]`);
  const flow = record(envelope.flow ?? envelope, `capture.ciliumFlows[${index}].flow`);
  const source = record(flow.source, `capture.ciliumFlows[${index}].flow.source`);
  const destination = record(flow.destination, `capture.ciliumFlows[${index}].flow.destination`);
  const l4 = record(flow.l4, `capture.ciliumFlows[${index}].flow.l4`);
  const time = timestamp(flow.time, `capture.ciliumFlows[${index}].flow.time`);
  equal(source.namespace, expectation.target.namespace, 'binding_mismatch',
    'A Cilium flow came from a different namespace.');
  equal(source.podName ?? source.pod_name, expectation.workload.podName, 'binding_mismatch',
    'A Cilium flow came from a different Pod.');
  if (flow.is_reply === true || flow.isReply === true)
    fail('flow_invalid', 'Reply flow records cannot prove an outbound probe.');
  if (!['FORWARDED', 'DROPPED'].includes(flow.verdict))
    fail('flow_invalid', 'A Cilium flow has an unsupported verdict.');
  const tcp = l4.TCP ?? l4.tcp;
  const udp = l4.UDP ?? l4.udp;
  const port = tcp?.destinationPort ?? tcp?.destination_port ??
    udp?.destinationPort ?? udp?.destination_port;
  const sourcePort = tcp?.sourcePort ?? tcp?.source_port ??
    udp?.sourcePort ?? udp?.source_port;
  if (tcp && udp)
    fail('flow_invalid', 'A Cilium flow has both TCP and UDP records.');
  const protocol = tcp ? 'TCP' : udp ? 'UDP' : null;
  const address = destination.ip ?? destination.IP ?? flow.IP?.destination ?? flow.ip?.destination;
  const sourceAddress = source.ip ?? source.IP ?? flow.IP?.source ?? flow.ip?.source;
  if (!protocol || !Number.isSafeInteger(port) || port < 1 || port > 65535 ||
      !Number.isSafeInteger(sourcePort) || sourcePort < 1 || sourcePort > 65535 ||
      typeof address !== 'string' || isIP(address) === 0 ||
      typeof sourceAddress !== 'string' || isIP(sourceAddress) === 0)
    fail('flow_invalid',
      'A Cilium flow lacks an exact source and destination address, port, or protocol.');
  const dropReason = flow.dropReasonDesc ?? flow.drop_reason_desc ?? flow.dropReason ?? flow.drop_reason;
  if (flow.verdict === 'DROPPED' && String(dropReason).toUpperCase() !== 'POLICY_DENIED')
    fail('flow_invalid', 'A dropped Cilium flow must identify a policy denial.');
  return {
    time,
    source,
    destination,
    address,
    port,
    sourceAddress,
    sourcePort,
    protocol,
    verdict: flow.verdict,
  };
}

function correlateProbes(attempts, flows, expectation) {
  const byKind = new Map();
  const ids = new Set();
  for (const attempt of attempts) {
    if (ids.has(attempt.id)) fail('probe_result_invalid', 'Probe IDs must be unique.');
    ids.add(attempt.id);
    if (byKind.has(attempt.kind))
      fail('probe_result_invalid', `The ${attempt.kind} probe is ambiguous.`);
    byKind.set(attempt.kind, attempt);
  }
  for (const kind of PROBE_KINDS) {
    if (!byKind.has(kind)) fail('missing_evidence', `The ${kind} probe is missing.`);
  }
  const ordered = [...attempts].sort((left, right) => left.startedAtMs - right.startedAtMs);
  for (let index = 1; index < ordered.length; index++) {
    if (ordered[index].startedAtMs <= ordered[index - 1].completedAtMs)
      fail('probe_result_invalid', 'Probe windows overlap and cannot be correlated safely.');
  }
  const bindings = [];
  for (const attempt of attempts) {
    const matches = flows.filter(flow =>
      flow.time >= attempt.startedAtMs &&
      flow.time <= attempt.completedAtMs &&
      flow.sourceAddress === attempt.connection.sourceAddress &&
      flow.sourcePort === attempt.connection.sourcePort &&
      flow.address === attempt.destination.address &&
      flow.port === attempt.destination.port &&
      flow.protocol === attempt.destination.protocol);
    if (matches.length === 0)
      fail('missing_cilium_flow', `The ${attempt.kind} probe has no matching Cilium flow.`);
    const verdicts = new Set(matches.map(flow => flow.verdict));
    const expectedVerdict = attempt.outcome === 'success' ? 'FORWARDED' : 'DROPPED';
    if (verdicts.size !== 1 || !verdicts.has(expectedVerdict))
      fail('contradictory_evidence',
        `The ${attempt.kind} probe result contradicts or conflicts with its Cilium flows.`);
    bindings.push({
      kind: attempt.kind,
      probeId: attempt.id,
      destination: attempt.destination,
      sourceEndpoint: attempt.connection,
      outcome: attempt.outcome,
      ciliumVerdict: expectedVerdict,
    });
  }
  return bindings;
}

function validateCapture(value, expectation) {
  keys(value, [
    'kind', 'schemaVersion', 'captureClass', 'target', 'workload',
    'sourceEndpointBefore', 'sourceEndpointAfter', 'ownerServiceReadback',
    'policyInventoryBefore', 'policyInventoryAfter', 'probes', 'ciliumFlows',
  ], 'capture');
  equal(value.kind, CAPTURE_KIND, 'invalid_evidence', 'The capture kind is unsupported.');
  equal(value.schemaVersion, 1, 'invalid_evidence', 'The capture schema version is unsupported.');
  if (!['fixture-test-data', 'sanitized-exact-capture'].includes(value.captureClass))
    fail('invalid_evidence', 'The capture class must identify test data or a sanitized exact capture.');
  same(value.target, expectation.target, 'binding_mismatch',
    'The capture target differs from the independently pinned expectation.');
  same(value.workload, expectation.workload, 'binding_mismatch',
    'The capture workload differs from the independently pinned expectation.');
  const windowStart = timestamp(expectation.window.startedAt, 'expectation.window.startedAt');
  const windowEnd = timestamp(expectation.window.completedAt, 'expectation.window.completedAt');
  const sourceEndpointBefore = validateSourceEndpoint(
    value.sourceEndpointBefore, 'capture.sourceEndpointBefore', expectation);
  const sourceEndpointAfter = validateSourceEndpoint(
    value.sourceEndpointAfter, 'capture.sourceEndpointAfter', expectation);
  equal(sourceEndpointBefore.observedAt, expectation.window.startedAt, 'window_drift',
    'The initial Pod endpoint readback is not bound to the start of the capture window.');
  equal(sourceEndpointAfter.observedAt, expectation.window.completedAt, 'window_drift',
    'The final Pod endpoint readback is not bound to the end of the capture window.');
  same({ ...sourceEndpointBefore, observedAt: undefined },
    { ...sourceEndpointAfter, observedAt: undefined }, 'endpoint_drift',
    'The captured Pod endpoint changed during the capture window.');
  const ownerService = validateServiceReadback(
    value.ownerServiceReadback, 'capture.ownerServiceReadback', expectation);
  const serviceReadbackTime = Date.parse(ownerService.observedAt);
  if (serviceReadbackTime < windowStart || serviceReadbackTime > windowEnd)
    fail('window_drift', 'The owner Service readback falls outside the capture window.');
  const before = validateInventory(value.policyInventoryBefore, 'capture.policyInventoryBefore', expectation);
  const after = validateInventory(value.policyInventoryAfter, 'capture.policyInventoryAfter', expectation);
  equal(before.observedAt, expectation.window.startedAt, 'window_drift',
    'The initial policy inventory is not bound to the start of the capture window.');
  equal(after.observedAt, expectation.window.completedAt, 'window_drift',
    'The final policy inventory is not bound to the end of the capture window.');
  equal(before.policyRecordsSha256, after.policyRecordsSha256, 'inventory_drift',
    'The policy inventory, identity, revision, or digest changed during the capture window.');
  validatePolicyInventory(before, expectation);

  const rawAttempts = boundedArray(value.probes, 'capture.probes', 20);
  if (rawAttempts.length !== PROBE_KINDS.length)
    fail('missing_evidence', 'The capture must contain exactly five bounded probe attempts.');
  const attempts = rawAttempts.map((attempt, index) => {
    const parsed = validateAttempt(attempt, index, expectation, sourceEndpointBefore.address);
    if (parsed.startedAtMs < windowStart || parsed.completedAtMs > windowEnd)
      fail('window_drift', `The ${attempt.kind} probe falls outside the pinned capture window.`);
    return parsed;
  });
  const rawFlows = boundedArray(value.ciliumFlows, 'capture.ciliumFlows', 100);
  if (rawFlows.length === 0) fail('missing_cilium_flow', 'The Cilium flow capture is empty.');
  const flows = rawFlows.map((flow, index) => validateFlow(flow, index, expectation));
  const probeBindings = correlateProbes(attempts, flows, expectation);
  return { probeBindings, before, sourceEndpoint: sourceEndpointBefore, ownerService };
}

export function verifyKataEgressCapture(expectationValue, captureValue) {
  const expectation = validateExpectation(expectationValue);
  const capture = validateCapture(captureValue, expectation);
  return {
    kind: OUTPUT_KIND,
    schemaVersion: 1,
    result: 'passed',
    verificationScope: 'offline-capture-replay',
    liveVerification: 'not-claimed',
    captureClass: captureValue.captureClass,
    authorityBoundary: 'operator-capture-only',
    bindings: {
      target: expectation.target,
      workload: {
        uid: expectation.workload.uid,
        podName: expectation.workload.podName,
        runtimeClass: expectation.workload.runtimeClass,
      },
      sourceEndpoint: capture.sourceEndpoint,
      ownerService: capture.ownerService,
      policy: expectation.policy,
      window: expectation.window,
      probes: capture.probeBindings,
    },
  };
}

export function transformKataEgressSources(sourceValue) {
  const source = record(sourceValue, 'source evidence');
  keys(source, [
    'captureClass', 'target', 'podReadbacks', 'ownerServiceReadback',
    'policyInventoryBefore', 'policyInventoryAfter', 'applicationObservations', 'ciliumFlows',
  ], 'source evidence');
  const podReadbacks = boundedArray(source.podReadbacks, 'source evidence.podReadbacks', 2);
  if (podReadbacks.length !== 2)
    fail('invalid_evidence', 'Source evidence requires Pod readbacks at both window boundaries.');
  const endpoint = (item, name) => {
    keys(item, ['observedAt', 'pod'], name);
    const pod = record(item.pod, `${name}.pod`);
    const metadata = record(pod.metadata, `${name}.pod.metadata`);
    const spec = record(pod.spec, `${name}.pod.spec`);
    const status = record(pod.status, `${name}.pod.status`);
    return {
      observedAt: item.observedAt,
      namespace: metadata.namespace,
      podName: metadata.name,
      podUid: metadata.uid,
      address: status.podIP,
      workload: {
        podName: metadata.name,
        uid: metadata.uid,
        runtimeClass: spec.runtimeClassName,
        labels: metadata.labels,
      },
    };
  };
  const beforeEndpoint = endpoint(podReadbacks[0], 'source evidence.podReadbacks[0]');
  const afterEndpoint = endpoint(podReadbacks[1], 'source evidence.podReadbacks[1]');
  same(beforeEndpoint.workload, afterEndpoint.workload, 'endpoint_drift',
    'The native Pod identity, runtime class, or labels changed between readbacks.');
  const serviceSource = record(source.ownerServiceReadback, 'source evidence.ownerServiceReadback');
  keys(serviceSource, ['observedAt', 'service'], 'source evidence.ownerServiceReadback');
  const service = record(serviceSource.service, 'source evidence.ownerServiceReadback.service');
  const serviceMetadata = record(service.metadata, 'source evidence.ownerServiceReadback.service.metadata');
  return {
    kind: CAPTURE_KIND,
    schemaVersion: 1,
    captureClass: source.captureClass,
    target: source.target,
    workload: beforeEndpoint.workload,
    sourceEndpointBefore: {
      observedAt: beforeEndpoint.observedAt,
      namespace: beforeEndpoint.namespace,
      podName: beforeEndpoint.podName,
      podUid: beforeEndpoint.podUid,
      address: beforeEndpoint.address,
    },
    sourceEndpointAfter: {
      observedAt: afterEndpoint.observedAt,
      namespace: afterEndpoint.namespace,
      podName: afterEndpoint.podName,
      podUid: afterEndpoint.podUid,
      address: afterEndpoint.address,
    },
    ownerServiceReadback: {
      observedAt: serviceSource.observedAt,
      identity: `${serviceMetadata.namespace}/${serviceMetadata.name}`,
      uid: serviceMetadata.uid,
    },
    policyInventoryBefore: source.policyInventoryBefore,
    policyInventoryAfter: source.policyInventoryAfter,
    probes: source.applicationObservations,
    ciliumFlows: source.ciliumFlows,
  };
}

export function verifyKataEgressFiles(expectationPath, capturePath, sourcesPath = undefined) {
  const expectation = readInput(expectationPath, 'expectation');
  const evidence = readInput(capturePath ?? sourcesPath, capturePath ? 'capture' : 'sources');
  const capture = capturePath
    ? evidence.value
    : transformKataEgressSources(evidence.value);
  const result = verifyKataEgressCapture(expectation.value, capture);
  result.evidenceDigests = {
    expectationSha256: digest(expectation.bytes),
    ...(capturePath
      ? { captureSha256: digest(evidence.bytes) }
      : { sourcesSha256: digest(evidence.bytes) }),
  };
  return result;
}

export function runKataEgressVerificationCli(args) {
  const parsed = parseArgs(args);
  return verifyKataEgressFiles(
    path.resolve(parsed.expectationPath),
    parsed.capturePath ? path.resolve(parsed.capturePath) : undefined,
    parsed.sourcesPath ? path.resolve(parsed.sourcesPath) : undefined,
  );
}

const isMain = process.argv[1] &&
  path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url));
if (isMain) {
  try {
    process.stdout.write(`${JSON.stringify(runKataEgressVerificationCli(process.argv.slice(2)), null, 2)}\n`);
  } catch (error) {
    const issue = error instanceof KataVerificationError
      ? error
      : new KataVerificationError('verification_failed', 'Kata verification failed closed.');
    process.stderr.write(`${issue.code}: ${issue.message}\n`);
    process.exitCode = 1;
  }
}
