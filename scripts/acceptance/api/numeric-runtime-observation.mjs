#!/usr/bin/env node
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, open, readFile, stat, writeFile } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { fileURLToPath } from 'node:url';
import { appendRedactedJsonLine, serializeRedactedJsonLine } from '../../harness-shared/safe-jsonl.mjs';
import { buildNumericMatrix, compareBoundary, warningFloorTransition } from './numeric-case-matrix.mjs';

const CASE_ID = 'numeric-runtime-observation';
const MODEL_TURN_CASE_ID = 'numeric-model-turn-no-send';
const HARD_CREDIT_CASE_ID = 'numeric-hard-credit-no-send';
const CHILD_HARD_CREDIT_CASE_ID = 'numeric-child-hard-credit-denial';
const COMMON_INPUT_KEYS = [
  'caseId', 'sourceCommit', 'targetCommit', 'apphostSha256',
  'approvedNonProduction', 'expectedActorId', 'target',
];
const CASE_INPUT_KEYS = {
  [CASE_ID]: [...COMMON_INPUT_KEYS, 'expectedMaxToolCalls'],
  [MODEL_TURN_CASE_ID]: [...COMMON_INPUT_KEYS, 'expectedMaxModelTurns'],
  [HARD_CREDIT_CASE_ID]: [...COMMON_INPUT_KEYS, 'expectedSoftWarning'],
  [CHILD_HARD_CREDIT_CASE_ID]: [...COMMON_INPUT_KEYS, 'attemptId', 'expectedRelation'],
};
const CASE_SCRIPT_PATH = fileURLToPath(import.meta.url);
const MAX_OUTPUT = 4 * 1024 * 1024;
const COMMAND_TIMEOUT_MS = 60_000;
const PAGE_SIZE = 100;
const TARGET_KEYS = [
  'gatewayUrl', 'brokerIssuer', 'clientId', 'apiAudience', 'tenantId',
  'projectId', 'runId', 'sessionId',
];
const TARGET_ENV = [
  'AGENTWEAVER_GATEWAY_URL',
  'AGENTWEAVER_BROKER_ISSUER',
  'AGENTWEAVER_CLIENT_ID',
  'AGENTWEAVER_API_AUDIENCE',
  'AGENTWEAVER_TENANT_ID',
  'AGENTWEAVER_PROJECT_ID',
  'AGENTWEAVER_RUN_ID',
  'AGENTWEAVER_P1_SETUP_TOKEN',
];
const TOOL_LIMIT_DENIAL = 'runtime_tool_call_limit_exhausted';

export function parseArgs(argv) {
  const options = {};
  for (let index = 0; index < argv.length; index += 1) {
    const option = argv[index];
    if (option === '--dry-run' || option === '--help') {
      if (options[option] !== undefined) throw new Error(`${option} can only be used once.`);
      options[option] = true;
      continue;
    }
    if (!['--input', '--output'].includes(option)
      || typeof argv[index + 1] !== 'string'
      || argv[index + 1].startsWith('--')
      || options[option] !== undefined) {
      throw new Error('Use --input <case.json> --output <new-evidence-directory> [--dry-run].');
    }
    options[option] = argv[++index];
  }
  if (!options['--help'] && (!options['--input'] || !options['--output'])) {
    throw new Error('Use --input <case.json> --output <new-evidence-directory> [--dry-run].');
  }
  return {
    help: options['--help'] === true,
    dryRun: options['--dry-run'] === true,
    inputPath: options['--input'],
    outputPath: options['--output'],
  };
}

function exactKeys(value, expected) {
  return value !== null
    && typeof value === 'object'
    && !Array.isArray(value)
    && Object.keys(value).length === expected.length
    && expected.every(key => Object.hasOwn(value, key));
}

function nonEmpty(value) {
  return typeof value === 'string' && value.trim().length > 0 && value.length <= 512;
}

function validateUrl(value, name, originOnly) {
  let url;
  try {
    url = new URL(value);
  } catch {
    throw new Error(`The ${name} must be an absolute HTTPS URL.`);
  }
  const localHttp = url.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if ((!localHttp && url.protocol !== 'https:')
    || url.username
    || url.password
    || url.search
    || url.hash) {
    throw new Error(`The ${name} must be an HTTPS URL without user information, query, or fragment.`);
  }
  if (originOnly && url.pathname !== '/') throw new Error('The Gateway URL must be an origin without a path.');
  return originOnly ? url.origin : value;
}

function isIdentifier(value) {
  return typeof value === 'string'
    && value !== '.'
    && value !== '..'
    && /^[A-Za-z0-9._:-]{1,256}$/.test(value);
}

function validCaseLimit(value) {
  switch (value.caseId) {
    case CASE_ID:
      return Number.isInteger(value.expectedMaxToolCalls)
        && value.expectedMaxToolCalls >= 1
        && value.expectedMaxToolCalls <= 10_000;
    case MODEL_TURN_CASE_ID:
      return Number.isInteger(value.expectedMaxModelTurns)
        && value.expectedMaxModelTurns >= 1
        && value.expectedMaxModelTurns <= 10_000;
    case HARD_CREDIT_CASE_ID:
      return typeof value.expectedSoftWarning === 'boolean';
    case CHILD_HARD_CREDIT_CASE_ID:
      return isUuid(value.attemptId)
        && ['equal', 'overshoot'].includes(value.expectedRelation);
    default:
      return false;
  }
}

export function validateInput(value) {
  const caseKeys = Object.hasOwn(CASE_INPUT_KEYS, value?.caseId) ? CASE_INPUT_KEYS[value.caseId] : null;
  if (!caseKeys
    || !exactKeys(value, caseKeys)
    || !validCaseLimit(value)
    || !/^[a-f0-9]{40}$/i.test(value.sourceCommit ?? '')
    || !/^[a-f0-9]{40}$/i.test(value.targetCommit ?? '')
    || !/^[a-f0-9]{64}$/i.test(value.apphostSha256 ?? '')
    || value.approvedNonProduction !== true
    || !nonEmpty(value.expectedActorId)
    || !exactKeys(value.target, TARGET_KEYS)
    || TARGET_KEYS.some(key => !nonEmpty(value.target[key]))
    || !isIdentifier(value.target.projectId)
    || !isIdentifier(value.target.runId)
    || !isIdentifier(value.target.sessionId)) {
    throw new Error('The case input does not match the spending, credit, model-turn, and tool-use limit-evidence schema.');
  }
  const target = {
    ...value.target,
    gatewayUrl: validateUrl(value.target.gatewayUrl, 'Gateway URL', true),
    brokerIssuer: validateUrl(value.target.brokerIssuer, 'Broker issuer', false),
  };
  const parsed = {
    caseId: value.caseId,
    sourceCommit: value.sourceCommit.toLowerCase(),
    targetCommit: value.targetCommit.toLowerCase(),
    apphostSha256: value.apphostSha256.toLowerCase(),
    approvedNonProduction: true,
    expectedActorId: value.expectedActorId,
  };
  if (value.caseId === CASE_ID) parsed.expectedMaxToolCalls = value.expectedMaxToolCalls;
  if (value.caseId === MODEL_TURN_CASE_ID) parsed.expectedMaxModelTurns = value.expectedMaxModelTurns;
  if (value.caseId === HARD_CREDIT_CASE_ID) parsed.expectedSoftWarning = value.expectedSoftWarning;
  if (value.caseId === CHILD_HARD_CREDIT_CASE_ID) {
    parsed.attemptId = value.attemptId.toLowerCase();
    parsed.expectedRelation = value.expectedRelation;
  }
  parsed.target = target;
  return parsed;
}

export function resolveCliPath(value, platform = process.platform) {
  if (typeof value !== 'string' || !path.isAbsolute(value)) {
    throw new Error('Set AGENTWEAVER_CLI_PATH to the absolute path of the approved native apphost.');
  }
  const expectedName = platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';
  if (path.basename(value).toLowerCase() !== expectedName) {
    throw new Error(`AGENTWEAVER_CLI_PATH must name the native ${expectedName} apphost.`);
  }
  return path.resolve(value);
}

function targetArgs(target, includeBinding = true) {
  const args = [
    '--gateway-url', target.gatewayUrl,
    '--broker-issuer', target.brokerIssuer,
    '--client-id', target.clientId,
    '--api-audience', target.apiAudience,
    '--tenant-id', target.tenantId,
  ];
  if (includeBinding) args.push('--project-id', target.projectId, '--run-id', target.runId);
  return args;
}

function observationArgs(input, query) {
  return [
    'api', 'invoke', 'readRuntimeObservationV2',
    '--path', `projectId=${input.target.projectId}`,
    '--path', `runId=${input.target.runId}`,
    '--path', `sessionId=${input.target.sessionId}`,
    '--scope', 'api.read',
    '--scope', 'projects.orchestrator',
    ...targetArgs(input.target),
    ...Object.entries(query).flatMap(([key, value]) => ['--query', `${key}=${value}`]),
  ];
}

export function buildCommands(input) {
  const { target } = input;
  const unbound = targetArgs(target, false);
  const bound = targetArgs(target);
  return [
    { id: 'version', args: ['--version'] },
    {
      id: 'auth-status',
      args: [
        'auth', 'status', '--scope', 'api.read', '--scope', 'projects.orchestrator', ...bound,
      ],
    },
    { id: 'api-operations', args: ['api', 'operations', ...unbound] },
    {
      id: 'api-describe-runtime-observation',
      args: ['api', 'describe', 'readRuntimeObservationV2', ...unbound],
    },
    {
      id: 'rest-authorization-context',
      args: [
        'rest', '--method', 'GET', '--url', '/api/v1/authorization/context',
        '--scope', 'api.read', '--scope', 'projects.orchestrator', ...bound,
      ],
    },
    {
      id: 'run-status',
      args: [
        'api', 'invoke', 'readRunStatus',
        '--path', `projectId=${target.projectId}`, '--path', `runId=${target.runId}`,
        '--scope', 'api.read', '--scope', 'projects.orchestrator', ...bound,
      ],
    },
    {
      id: 'project-usage',
      args: [
        'api', 'invoke', 'readProjectUsage', '--path', `projectId=${target.projectId}`,
        '--scope', 'api.read', '--scope', 'projects.orchestrator', ...bound,
      ],
    },
    { id: 'observation-page-1', args: observationArgs(input, { pageSize: PAGE_SIZE }) },
  ];
}

export function validateAuthorizationContext(context, input) {
  if (context?.actorId !== input.expectedActorId
    || context?.tenantId !== input.target.tenantId
    || context?.boundProjectId !== input.target.projectId
    || context?.boundRunId !== input.target.runId) {
    throw new Error('The Gateway authorization context does not match the case actor, tenant, and bound run.');
  }
  return context;
}

export function childEnvironment(env) {
  // The case supplies target selectors explicitly; ambient values must not redirect a command.
  const childEnv = { ...env };
  const excluded = new Set([...TARGET_ENV, 'AGENTWEAVER_CLI_PATH']);
  for (const key of Object.keys(childEnv)) {
    if (excluded.has(key.toUpperCase())) delete childEnv[key];
  }
  return childEnv;
}

function matchesToolLimitRejection(fact) {
  return fact?.kind === 'toolPermissionRejected'
    && fact.limitKind === 'toolCalls'
    && fact.stage === 'toolPermission'
    && fact.reasonCode === TOOL_LIMIT_DENIAL
    && isUuid(fact.attemptId)
    && isUuid(fact.dispatchId)
    && fact.ownerDecision?.state === 'available'
    && fact.toolPermission?.state === 'available'
    && fact.nativeNoSend?.state === 'unavailable'
    && fact.toolExecution?.state === 'unavailable';
}

function historyFacts(pages, firstHistory) {
  // Every page must share one snapshot and high-watermark, or concurrent writes can mix history views.
  if (pages.some(page => page.history?.complete !== true
    || !Array.isArray(page.history?.items)
    || !Object.hasOwn(page.history, 'nextCursor')
    || (page.history.nextCursor !== null && typeof page.history.nextCursor !== 'string')
    || page.history?.snapshotId !== firstHistory?.snapshotId
    || page.history?.highWatermark !== firstHistory?.highWatermark)) {
    throw new Error('The history is incomplete, malformed, or its pages do not share one snapshot.');
  }

  const factsById = new Map();
  for (const page of pages) {
    for (const fact of page.history.items ?? []) {
      if (factsById.has(fact.factId)) throw new Error('The paged history contains a duplicate fact.');
      factsById.set(fact.factId, fact);
    }
  }
  return [...factsById.values()];
}

function hasValidToolReservationPair(reservations, configuredValue, highWatermark, target) {
  if (configuredValue < 2
    || !Number.isSafeInteger(highWatermark)
    || highWatermark < 1) {
    return false;
  }
  const valid = reservations
    .map((fact, traversalIndex) => ({ fact, traversalIndex }))
    .filter(({ fact }) => isUuid(fact.attemptId)
      && fact.projectId === target.projectId
      && fact.runId === target.runId
      && Number.isSafeInteger(fact.sequence)
      && fact.sequence > 0
      && fact.sequence <= highWatermark
      && Number.isSafeInteger(fact.observedValue)
      && fact.observedValue > 0
      && fact.observedValue === fact.reservedCount
      && fact.configuredValue === configuredValue
      && fact.unit === 'count'
      && fact.scope === 'copilotRun');
  return valid.some(below => below.fact.observedValue === configuredValue - 1
    && valid.some(atCap => atCap.fact.observedValue === configuredValue
      && below.fact.attemptId.toLowerCase() !== atCap.fact.attemptId.toLowerCase()
      && below.traversalIndex < atCap.traversalIndex
      && below.fact.sequence < atCap.fact.sequence));
}

export function validateObservation(input, pages, exact, restExact) {
  switch (input.caseId) {
    case MODEL_TURN_CASE_ID:
      return validateModelTurnObservation(input, pages, exact, restExact);
    case HARD_CREDIT_CASE_ID:
      return validateHardCreditObservation(input, pages, exact, restExact);
    case CHILD_HARD_CREDIT_CASE_ID:
      throw new Error('The child hard-credit case requires source-preserving observation responses.');
    default:
      return validateToolObservation(input, pages, exact, restExact);
  }
}

function responseBindingMismatch(response, binding, expected, isRoot) {
  const actual = response?.binding;
  if (!actual || typeof actual !== 'object') return 'binding is missing';
  if (actual.projectId !== expected.projectId) return 'another project';
  if (actual.runId !== expected.runId) return 'another run';
  if (actual.sessionId !== expected.sessionId) return 'another session';
  if (actual.isRoot !== isRoot) return 'another session type';
  if (actual.rootSessionId !== binding.rootSessionId
    || actual.runtimeInstanceId !== binding.runtimeInstanceId
    || actual.registrationRevision !== binding.registrationRevision) return 'another runtime registration';
  if (actual.currentExecutionFence !== binding.currentExecutionFence
    || actual.sessionExecutionFence !== binding.sessionExecutionFence) return 'a stale or different execution fence';
  if (actual.acceptedSelectionHash !== binding.acceptedSelectionHash) return 'another accepted selection';
  return null;
}

function requireResponseBindings(responses, binding, expected, isRoot, label) {
  for (const [index, response] of responses.entries()) {
    const mismatch = responseBindingMismatch(response, binding, expected, isRoot);
    if (mismatch) {
      const name = responses.length > 1 ? `${label} ${index + 1}` : label;
      throw new Error(`${name} response binding does not match the current authority. Mismatch: ${mismatch}.`);
    }
  }
}

function validHash(value) {
  return typeof value === 'string' && /^[a-f0-9]{64}$/i.test(value);
}

function toolHistoryEvidence(input, pages) {
  if (!Array.isArray(pages) || pages.length === 0 || !pages[0]) {
    throw new Error('The observation history is empty or unavailable.');
  }
  const first = pages[0];
  const expected = input.target;
  const firstHistory = first.history;
  if (first.contractVersion !== 2
    || first.binding?.projectId !== expected.projectId
    || first.binding?.runId !== expected.runId
    || first.binding?.sessionId !== expected.sessionId
    || first.binding?.isRoot !== false
    || !nonEmpty(first.binding?.rootSessionId)
    || !isUuid(first.binding?.runtimeInstanceId)
    || !Number.isSafeInteger(first.binding?.registrationRevision)
    || first.binding.registrationRevision < 1
    || !Number.isInteger(first.binding?.currentExecutionFence)
    || first.binding?.currentExecutionFence !== first.binding?.sessionExecutionFence
    || !nonEmpty(first.binding?.acceptedSelectionHash)) {
    throw new Error('The observation binding does not match the selected child session and current fence.');
  }
  requireResponseBindings(pages, first.binding, expected, false, 'Observation page');
  if (first.acceptedLimits?.maxToolCalls !== input.expectedMaxToolCalls) {
    throw new Error('The accepted maxToolCalls value does not match the case input.');
  }
  const facts = historyFacts(pages, firstHistory);
  const rejections = currentAuthorityFacts(
    facts.filter(matchesToolLimitRejection),
    first.binding,
    expected.sessionId,
    'numeric tool-permission rejection',
  );
  const rejection = rejections[0];
  const reservations = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'toolInvocationReserved' && fact.limitKind === 'toolCalls'),
    first.binding,
    expected.sessionId,
    'admitted tool reservation',
  );
  if (!reservations.some(fact => fact.attemptId !== rejection.attemptId)) {
    throw new Error('The history does not show a separate admitted tool reservation under the current authority.');
  }
  const total = first.totals?.toolSlotsReserved;
  if (total?.state !== 'available' || total.value !== input.expectedMaxToolCalls) {
    throw new Error('Run-wide tool reservations do not match the configured test limit.');
  }
  const validReservations = reservations.filter(fact => Number.isSafeInteger(fact.configuredValue)
    && fact.configuredValue === input.expectedMaxToolCalls
    && Number.isSafeInteger(fact.observedValue)
    && fact.observedValue === fact.reservedCount
    && fact.unit === 'count'
    && fact.scope === 'copilotRun');
  const atCap = validReservations.some(fact => fact.observedValue === input.expectedMaxToolCalls);
  const belowCap = hasValidToolReservationPair(
    reservations,
    input.expectedMaxToolCalls,
    firstHistory?.highWatermark,
    expected,
  );
  return { binding: first.binding, facts, rejection, reservations, validReservations, atCap, belowCap, total };
}

function validateToolObservation(input, pages, exact, restExact) {
  const { binding, facts, rejection, reservations, atCap, belowCap, total } =
    toolHistoryEvidence(input, pages);
  const expected = input.target;
  requireResponseBindings([exact], binding, expected, false, 'Exact attempt lookup');
  const exactItems = exact?.history?.items;
  if (exact?.history?.exactAttempt !== true
    || exact.history.complete !== true
    || exact.history.nextCursor !== null
    || exact.history.exactUnavailableReason !== null
    || !Array.isArray(exactItems)
    || !exactItems.some(fact => isDeepStrictEqual(fact, rejection)
      && matchesToolLimitRejection(fact)
      && authorityMismatch(fact, binding, expected.sessionId) === null)) {
    throw new Error('Exact attempt lookup did not return the retained rejection fact under the current authority.');
  }
  requireResponseBindings([restExact], binding, expected, false, 'REST exact lookup');
  const restItems = restExact?.history?.items;
  if (restExact?.history?.exactAttempt !== true
    || restExact.history.complete !== true
    || restExact.history.nextCursor !== null
    || restExact.history.exactUnavailableReason !== null
    || !Array.isArray(restItems)
    || !restItems.some(fact => isDeepStrictEqual(fact, rejection)
      && matchesToolLimitRejection(fact)
      && authorityMismatch(fact, binding, expected.sessionId) === null)) {
    throw new Error('The REST exact lookup did not return the same rejection fact under the current authority.');
  }
  return {
    attemptId: rejection.attemptId,
    dispatchId: rejection.dispatchId,
    factId: rejection.factId,
    pagesRead: pages.length,
    totalFacts: facts.length,
    runWideToolSlotsReserved: total.value,
    numericMatrix: buildNumericMatrix({
      'tool-below-cap': belowCap ? 'passed' : 'blocked',
      'tool-at-cap': atCap ? 'passed' : 'blocked',
      'tool-next-denial': rejection.configuredValue === input.expectedMaxToolCalls
        && Number.isSafeInteger(rejection.observedValue)
        && rejection.observedValue === input.expectedMaxToolCalls
        ? 'passed' : 'blocked',
    }),
    conclusion: 'The owner recorded a tool-permission rejection. This does not prove that the SDK received it or that the tool did not run.',
  };
}

function isUuid(value) {
  return typeof value === 'string'
    && value !== '00000000-0000-0000-0000-000000000000'
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
}

// The history of a root binding contains facts from all sessions, fences, and selections of the run.
function authorityMismatch(fact, binding, sessionId) {
  if (fact?.sessionId !== sessionId) return 'another session';
  if (fact.executionFence !== binding.currentExecutionFence) return 'a stale or different execution fence';
  if (fact.acceptedSelectionHash !== binding.acceptedSelectionHash) return 'another accepted selection';
  if (fact.runtimeInstanceId !== binding.runtimeInstanceId
    || fact.registrationRevision !== binding.registrationRevision) return 'another runtime registration';
  return null;
}

function currentAuthorityFacts(candidates, binding, sessionId, label) {
  if (candidates.length === 0) throw new Error(`The history has no retained ${label}.`);
  const current = candidates.filter(fact => authorityMismatch(fact, binding, sessionId) === null);
  if (current.length === 0) {
    const mismatches = [...new Set(candidates.map(fact => authorityMismatch(fact, binding, sessionId)))];
    throw new Error(`No retained ${label} matches the current authority. Mismatch: ${mismatches.join('; ')}.`);
  }
  return current;
}

function nativeNoSendProven(fact) {
  return fact.nativeNoSend?.state === 'available'
    && fact.nativeNoSend.rangeComplete === true
    && fact.nativeNoSend.eventCount === 0;
}

function rootHistory(input, pages) {
  if (!Array.isArray(pages) || pages.length === 0 || !pages[0]) {
    throw new Error('The observation history is empty or unavailable.');
  }
  const first = pages[0];
  const binding = first.binding;
  const expected = input.target;
  if (first.contractVersion !== 2
    || binding?.projectId !== expected.projectId
    || binding?.runId !== expected.runId
    || binding?.sessionId !== expected.sessionId
    || binding?.isRoot !== true
    || binding?.rootSessionId !== expected.sessionId
    || !isUuid(binding?.runtimeInstanceId)
    || !Number.isSafeInteger(binding?.registrationRevision)
    || binding.registrationRevision < 1
    || !Number.isInteger(binding?.currentExecutionFence)
    || binding.currentExecutionFence !== binding.sessionExecutionFence
    || !nonEmpty(binding.acceptedSelectionHash)) {
    throw new Error('The observation binding does not match the selected root session and current fence.');
  }
  requireResponseBindings(pages, binding, expected, true, 'Observation page');
  return { first, binding, facts: historyFacts(pages, first.history) };
}

function modelTurnEvidence(input, pages) {
  const { first, binding, facts } = rootHistory(input, pages);
  const sessionId = input.target.sessionId;
  const limit = input.expectedMaxModelTurns;
  if (first.acceptedLimits?.maxModelTurns !== limit) {
    throw new Error('The accepted maxModelTurns value does not match the case input.');
  }
  const total = first.totals?.modelSlotsReserved;
  if (total?.state !== 'available' || !Number.isInteger(total.value)) {
    throw new Error('Run-wide model-turn reservations are not available.');
  }
  if (total.value > limit) {
    throw new Error('Run-wide model-turn reservations exceed the configured test limit (over-admission).');
  }
  if (total.value < limit) {
    throw new Error('Run-wide model-turn reservations do not reach the configured test limit.');
  }
  const reservations = facts.filter(fact => fact?.kind === 'modelTurnReserved' && fact.limitKind === 'modelTurns');
  const currentReservations = reservations.filter(fact => authorityMismatch(fact, binding, sessionId) === null);
  if (currentReservations.length < limit) {
    throw new Error(`The history has ${currentReservations.length} model-turn reservations that match the current authority; the case needs ${limit}. ${reservations.length - currentReservations.length} other reservations fail the current-authority rule.`);
  }
  const denials = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'denied'
      && fact.limitKind === 'modelTurns'
      && fact.stage === 'rootAuthorization'
      && fact.reasonCode === 'limit_reached'
      && fact.ownerDecision?.state === 'available'
      && isUuid(fact.attemptId)),
    binding, sessionId, 'root model-turn denial',
  );
  const noSends = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'nativeNoSend'
      && fact.limitKind === 'modelTurns'
      && denials.some(denial => denial.attemptId === fact.attemptId)),
    binding, sessionId, 'model-turn native no-send fact for a denied attempt',
  );
  const noSend = noSends.find(nativeNoSendProven);
  if (!noSend) {
    throw new Error('The model-turn native no-send section is not available with a complete range and zero events.');
  }
  const denial = denials.find(fact => fact.attemptId === noSend.attemptId);
  return { binding, facts, denial, noSend, reservations: currentReservations, total };
}

function hardCreditEvidence(input, pages) {
  const { first, binding, facts } = rootHistory(input, pages);
  const sessionId = input.target.sessionId;
  const limit = first.acceptedLimits?.copilotHardCreditLimit;
  if (!Number.isFinite(limit)
    || Math.abs(limit) > Number.MAX_SAFE_INTEGER
    || first.acceptedLimits?.creditUnit !== 'nanoAiu'
    || first.acceptedLimits?.creditScope !== 'copilotRun') {
    throw new Error('The accepted copilotHardCreditLimit value is not set.');
  }
  const denials = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'denied'
      && fact.limitKind === 'copilotHardCredits'
      && fact.stage === 'nativeTurnBegin'
      && fact.reasonCode === 'hard_credit_limit_reached'
      && fact.unit === 'nanoAiu'
      && fact.scope === 'copilotRun'
      && fact.ownerDecision?.state === 'available'
      && isUuid(fact.attemptId)
      && isUuid(fact.dispatchId)),
    binding, sessionId, 'hard-credit denial',
  );
  // A denial under an earlier accepted limit does not prove that the current limit was enforced.
  const configured = denials.filter(fact => fact.configuredValue === limit);
  if (configured.length === 0) {
    throw new Error('The current hard-credit denial has a configured value that is different from the accepted copilotHardCreditLimit. The denial is from an old configuration.');
  }
  const exceeded = configured.filter(fact => Number.isFinite(fact.observedValue)
    && fact.observedValue >= fact.configuredValue);
  if (exceeded.length === 0) {
    throw new Error('The hard-credit denial observed value is less than its configured value.');
  }
  const noSends = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'nativeNoSend'
      && fact.limitKind === 'copilotHardCredits'
      && exceeded.some(denial => denial.dispatchId === fact.dispatchId)),
    binding, sessionId, 'hard-credit native no-send fact for a denied dispatch',
  );
  const sameConfiguration = noSends.filter(fact => exceeded.some(denial => denial.dispatchId === fact.dispatchId
    && denial.configuredValue === fact.configuredValue));
  if (sameConfiguration.length === 0) {
    throw new Error('The hard-credit native no-send fact has a configured value that is different from the denial.');
  }
  const noSend = sameConfiguration.find(nativeNoSendProven);
  if (!noSend) {
    throw new Error('The hard-credit native no-send section is not available with a complete range and zero events.');
  }
  const denial = exceeded.find(fact => fact.dispatchId === noSend.dispatchId
    && fact.configuredValue === noSend.configuredValue);
  const guards = currentAuthorityFacts(
    facts.filter(fact => fact?.kind === 'creditGuardChanged'),
    binding, sessionId, 'credit-guard fact',
  );
  if (guards.some(fact => !Number.isSafeInteger(fact.sequence)
    || !Number.isFinite(fact.observedValue)
    || Math.abs(fact.observedValue) > Number.MAX_SAFE_INTEGER)) {
    throw new Error('A credit-guard fact has no sequence or observed value.');
  }
  guards.sort((left, right) => left.sequence - right.sequence);
  for (let index = 1; index < guards.length; index += 1) {
    if (guards[index].observedValue < guards[index - 1].observedValue) {
      throw new Error('The credit-guard floor decreased in sequence order.');
    }
  }
  if (!guards.some(fact => fact.hardCapExhausted === true)) {
    throw new Error('No current credit-guard fact shows that the hard cap is exhausted.');
  }
  if (input.expectedSoftWarning && !guards.some(fact => fact.softWarningEmitted === true)) {
    throw new Error('No current credit-guard fact shows the expected soft warning.');
  }
  return {
    binding,
    facts,
    denial,
    noSend,
    guards,
    limit,
    softLimit: first.acceptedLimits?.copilotSoftCreditLimit,
    configuredDenials: configured,
  };
}

function requireExactNoSend(response, noSend, binding, expected, label) {
  requireResponseBindings([response], binding, expected, true, label);
  const items = response?.history?.items;
  if (response?.history?.exactAttempt !== true
    || response.history.complete !== true
    || response.history.nextCursor !== null
    || response.history.exactUnavailableReason !== null
    || !Array.isArray(items)) {
    throw new Error(`${label} did not return an exact attempt history.`);
  }
  const match = items.find(fact => fact?.factId === noSend.factId);
  if (!match) throw new Error(`${label} did not return the native no-send fact.`);
  const mismatch = authorityMismatch(match, binding, expected.sessionId);
  if (mismatch) {
    throw new Error(`${label} returned a native no-send fact that does not match the current authority. Mismatch: ${mismatch}.`);
  }
  if (!isDeepStrictEqual(match, noSend)) {
    throw new Error(`${label} returned a different native no-send fact.`);
  }
}

function validateModelTurnObservation(input, pages, exact, restExact) {
  const evidence = modelTurnEvidence(input, pages);
  requireExactNoSend(exact, evidence.noSend, evidence.binding, input.target, 'Exact attempt lookup');
  requireExactNoSend(restExact, evidence.noSend, evidence.binding, input.target, 'The REST exact lookup');
  return {
    attemptId: evidence.denial.attemptId,
    dispatchId: evidence.denial.dispatchId,
    factId: evidence.noSend.factId,
    denialFactId: evidence.denial.factId,
    executionFence: evidence.binding.currentExecutionFence,
    pagesRead: pages.length,
    totalFacts: evidence.facts.length,
    currentModelTurnReservations: evidence.reservations.length,
    runWideModelSlotsReserved: evidence.total.value,
    numericMatrix: buildNumericMatrix({
      'model-turn-below-cap': evidence.reservations.some(fact =>
        Number.isSafeInteger(fact.sequence)
        && fact.configuredValue === input.expectedMaxModelTurns
        && Number.isSafeInteger(fact.observedValue)
        && fact.observedValue === input.expectedMaxModelTurns - 1
        && fact.reservedCount === fact.observedValue
        && fact.unit === 'count'
        && fact.scope === 'copilotRun'
        && evidence.reservations.some(last => last.sequence > fact.sequence
          && last.configuredValue === input.expectedMaxModelTurns
          && last.observedValue === input.expectedMaxModelTurns
          && last.reservedCount === input.expectedMaxModelTurns
          && last.unit === 'count'
          && last.scope === 'copilotRun')) ? 'passed' : 'blocked',
      'model-turn-at-cap': evidence.reservations.some(fact =>
        fact.configuredValue === input.expectedMaxModelTurns
        && Number.isSafeInteger(fact.observedValue)
        && fact.observedValue === input.expectedMaxModelTurns
        && fact.reservedCount === input.expectedMaxModelTurns
        && fact.unit === 'count'
        && fact.scope === 'copilotRun') ? 'passed' : 'blocked',
      'model-turn-next-denial': evidence.denial.configuredValue === input.expectedMaxModelTurns
        && Number.isSafeInteger(evidence.denial.observedValue)
        && evidence.denial.observedValue === input.expectedMaxModelTurns
        ? 'passed' : 'blocked',
      'model-turn-exact-replay': 'blocked',
    }),
    conclusion: 'The owner recorded a root model-turn denial and a native no-send witness for the same attempt in the current execution fence and selection. This does not cover child sessions or prompt-token limits.',
  };
}

function validateHardCreditObservation(input, pages, exact, restExact) {
  const evidence = hardCreditEvidence(input, pages);
  requireExactNoSend(exact, evidence.noSend, evidence.binding, input.target, 'Exact attempt lookup');
  requireExactNoSend(restExact, evidence.noSend, evidence.binding, input.target, 'The REST exact lookup');
  return {
    attemptId: evidence.denial.attemptId,
    dispatchId: evidence.denial.dispatchId,
    factId: evidence.noSend.factId,
    denialFactId: evidence.denial.factId,
    executionFence: evidence.binding.currentExecutionFence,
    pagesRead: pages.length,
    totalFacts: evidence.facts.length,
    hardCreditLimitNanoAiu: evidence.limit,
    observedCreditsNanoAiu: evidence.denial.observedValue,
    creditGuardFacts: evidence.guards.length,
    softWarningObserved: evidence.guards.some(fact => fact.softWarningEmitted === true),
    approvedTurnEvidence: {
      status: 'blocked',
      reason: 'The numeric observation contract does not expose a Policy approval receipt linked to this denied turn and dispatch.',
    },
    numericMatrix: buildNumericMatrix({
      'credit-below': evidence.guards.some(fact => fact.unit === 'nanoAiu'
        && fact.scope === 'copilotRun'
        && compareBoundary(fact.observedValue, evidence.limit) === 'below') ? 'passed' : 'blocked',
      'credit-equality': compareBoundary(evidence.denial.observedValue, evidence.limit) === 'equal'
        ? 'passed' : 'blocked',
      'credit-overshoot': compareBoundary(evidence.denial.observedValue, evidence.limit) === 'overshoot'
        ? 'passed' : 'blocked',
      'credit-warning-floor': warningFloorTransition(evidence.guards, evidence.softLimit) ? 'passed' : 'blocked',
    }),
    conclusion: 'The owner recorded a root hard-credit denial at native turn begin and a native no-send witness for the same dispatch in the current execution fence and selection. This does not prove the exact spend of other model turns.',
  };
}

export function exactLookupFact(input, pages) {
  if (input.caseId === MODEL_TURN_CASE_ID) return modelTurnEvidence(input, pages).noSend;
  if (input.caseId === HARD_CREDIT_CASE_ID) return hardCreditEvidence(input, pages).noSend;
  if (input.caseId === CHILD_HARD_CREDIT_CASE_ID) {
    throw new Error('The child hard-credit attempt is pinned by the case input.');
  }
  return toolHistoryEvidence(input, pages).rejection;
}

const CREDIT_NUMBER_KEYS = new Set([
  'copilotHardCreditLimit',
  'configuredValue',
  'observedValue',
]);
const MAX_DECIMAL = 79_228_162_514_264_337_593_543_950_335n;

export async function parseChildObservationJson(text, step) {
  let parseDocument;
  try {
    ({ parseDocument } = await import('yaml'));
  } catch {
    throw new Error(`${step} JSON validation dependency is unavailable.`);
  }
  let document;
  try {
    document = parseDocument(text, { schema: 'json', strict: true, uniqueKeys: true });
  } catch {
    throw new Error(`${step} did not return strict JSON with unique keys.`);
  }
  if (document.errors.length > 0 || document.warnings.length > 0) {
    throw new Error(`${step} did not return strict JSON with unique keys.`);
  }

  const tokens = new WeakMap();
  try {
    const value = JSON.parse(text, function preserveNumberSource(key, item, context) {
      if (CREDIT_NUMBER_KEYS.has(key) && typeof item === 'string') {
        throw new Error(`${step} credit value did not use a JSON number token.`);
      }
      if (CREDIT_NUMBER_KEYS.has(key) && typeof item === 'number') {
        if (!context || typeof context.source !== 'string' || !/^[-0-9]/.test(context.source)) {
          throw new Error(`${step} credit value did not use a JSON number token.`);
        }
        let fields = tokens.get(this);
        if (!fields) {
          fields = new Map();
          tokens.set(this, fields);
        }
        fields.set(key, context.source);
      }
      return item;
    });
    return { value, tokens };
  } catch {
    throw new Error(`${step} did not return strict JSON with numeric credit tokens.`);
  }
}

function numberToken(parsed, value, key) {
  return parsed.tokens.get(value)?.get(key);
}

export function parseDotNetDecimal(token) {
  if (typeof token !== 'string' || token.length === 0 || token.length > 128
    || !/^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$/.test(token)) {
    throw new Error('A credit value is not a bounded JSON number.');
  }
  const match = /^(-?)(\d+)(?:\.(\d+))?(?:[eE]([+-]?\d+))?$/.exec(token);
  const negative = match[1] === '-';
  const fraction = match[3] ?? '';
  const exponentText = match[4] ?? '0';
  const explicitExponent = BigInt(exponentText);
  if (explicitExponent > 64n || explicitExponent < -64n) {
    throw new Error('A credit value has an excessive decimal exponent.');
  }
  let coefficientText = `${match[2]}${fraction}`.replace(/^0+/, '');
  let scale = fraction.length - Number(explicitExponent);
  if (coefficientText === '') {
    if (negative) return { coefficient: 0n, scale: 0 };
    return { coefficient: 0n, scale: 0 };
  }
  if (negative) throw new Error('A credit value is negative.');
  while (coefficientText.endsWith('0')) {
    coefficientText = coefficientText.slice(0, -1);
    scale -= 1;
  }
  if (scale > 28) throw new Error('A credit value exceeds the .NET decimal scale.');
  const expandedLength = coefficientText.length + Math.max(0, -scale);
  if (expandedLength > 29) throw new Error('A credit value is outside the .NET decimal range.');
  const coefficient = BigInt(coefficientText);
  const expanded = scale < 0 ? coefficient * (10n ** BigInt(-scale)) : coefficient;
  if (expanded > MAX_DECIMAL) throw new Error('A credit value is outside the .NET decimal range.');
  return { coefficient, scale };
}

export function compareDecimals(left, right) {
  const scale = Math.max(left.scale, right.scale);
  const leftInteger = left.coefficient * (10n ** BigInt(scale - left.scale));
  const rightInteger = right.coefficient * (10n ** BigInt(scale - right.scale));
  return leftInteger === rightInteger ? 0 : leftInteger < rightInteger ? -1 : 1;
}

function requireChildBinding(response, binding, input) {
  const mismatch = responseBindingMismatch(response, binding, input.target, false);
  if (mismatch) throw new Error(`A child observation response does not match the current authority: ${mismatch}.`);
}

function childHistoryEvidence(input, parsedPages) {
  const pages = parsedPages.map(parsed => parsed.value);
  if (pages.length === 0) throw new Error('The child observation history is empty or unavailable.');
  const first = pages[0];
  const binding = first.binding;
  if (first.contractVersion !== 2
    || binding?.isRoot !== false
    || !validHash(binding.acceptedSelectionHash)
    || !nonEmpty(binding.rootSessionId)
    || binding.rootSessionId === input.target.sessionId
    || !isUuid(binding.runtimeInstanceId)
    || !Number.isSafeInteger(binding.registrationRevision)
    || binding.registrationRevision < 1
    || !Number.isSafeInteger(binding.currentExecutionFence)
    || binding.currentExecutionFence < 1
    || !Number.isSafeInteger(binding.sessionExecutionFence)
    || binding.sessionExecutionFence < 1
    || binding.currentExecutionFence !== binding.sessionExecutionFence) {
    throw new Error('The observation binding does not match the selected child session and current fence.');
  }
  requireResponseBindings(pages, binding, input.target, false, 'Observation page');
  for (const page of pages) {
    if (!isUuid(page.history?.snapshotId)
      || !Number.isSafeInteger(page.history?.highWatermark)
      || page.history.highWatermark < 0
      || page.history.exactAttempt !== false) {
      throw new Error('The child history page is malformed or is not a paged response.');
    }
  }
  const pageCursors = pages.map(page => page.history?.nextCursor).filter(cursor => typeof cursor === 'string');
  if (new Set(pageCursors).size !== pageCursors.length || pages.at(-1)?.history?.nextCursor !== null) {
    throw new Error('The child history has a repeated or nonterminal continuation cursor.');
  }
  const limitToken = numberToken(parsedPages[0], first.acceptedLimits, 'copilotHardCreditLimit');
  if (!limitToken) throw new Error('The accepted copilotHardCreditLimit is not a JSON number token.');
  const limit = parseDotNetDecimal(limitToken);
  if (limit.coefficient === 0n) throw new Error('The accepted copilotHardCreditLimit must be positive.');
  if (first.acceptedLimits?.creditUnit !== 'nanoAiu'
    || first.acceptedLimits?.creditScope !== 'copilotRun') {
    throw new Error('The accepted credit unit or scope is not nanoAiu and copilotRun.');
  }
  for (const [index, parsed] of parsedPages.entries()) {
    if (index > 0 && (
      numberToken(parsed, pages[index].acceptedLimits, 'copilotHardCreditLimit') !== limitToken
      || pages[index].acceptedLimits?.creditUnit !== 'nanoAiu'
      || pages[index].acceptedLimits?.creditScope !== 'copilotRun')) {
      throw new Error('The child history pages do not agree on the accepted credit limit.');
    }
  }
  const facts = historyFacts(pages, first.history);
  const candidates = facts.filter(fact => fact?.attemptId?.toLowerCase() === input.attemptId);
  const denials = candidates.filter(fact => fact?.kind === 'denied');
  if (denials.length !== 1 || candidates.length !== 1) {
    throw new Error('The pinned attempt does not have exactly one denial fact.');
  }
  const denial = denials[0];
  if (candidates.some(fact => fact !== denial
    && fact.limitKind === 'copilotHardCredits'
    && (fact.ownerDecision?.receiptId !== denial.ownerDecision?.receiptId
      || fact.ownerDecision?.payloadHash !== denial.ownerDecision?.payloadHash))) {
    throw new Error('The pinned attempt has conflicting receipt evidence.');
  }
  const mismatch = authorityMismatch(denial, binding, input.target.sessionId);
  if (mismatch) throw new Error(`The pinned attempt does not match the current authority: ${mismatch}.`);
  if (denial.projectId !== input.target.projectId
    || denial.runId !== input.target.runId
    || denial.dispatchId?.toLowerCase() !== input.attemptId
    || denial.limitKind !== 'copilotHardCredits'
    || denial.stage !== 'childPreparation'
    || denial.reasonCode !== 'hard_credit_limit_reached'
    || denial.unit !== 'nanoAiu'
    || denial.scope !== 'copilotRun'
    || denial.ownerDecision?.state !== 'available'
    || !isUuid(denial.factId)
    || !isUuid(denial.ownerDecision?.receiptId)
    || denial.ownerDecision.receiptId !== denial.factId
    || !/^[a-f0-9]{64}$/i.test(denial.ownerDecision?.payloadHash ?? '')
    || denial.nativeNoSend?.state !== 'unavailable'
    || denial.nativeNoSend?.reason !== 'no_native_boundary_witness') {
    throw new Error('The pinned attempt is not an owner-backed child-preparation hard-credit denial.');
  }
  const page = parsedPages.find(parsed => parsed.value.history.items.includes(denial));
  const configuredToken = numberToken(page, denial, 'configuredValue');
  const observedToken = numberToken(page, denial, 'observedValue');
  if (!configuredToken || !observedToken) {
    throw new Error('The pinned denial credit values are not JSON number tokens.');
  }
  const configured = parseDotNetDecimal(configuredToken);
  const observed = parseDotNetDecimal(observedToken);
  if (compareDecimals(configured, limit) !== 0) {
    throw new Error('The denial configured value does not match the accepted hard-credit limit.');
  }
  const relation = compareDecimals(observed, configured);
  if (relation < 0) throw new Error('The denial observed value is below its configured value.');
  const actualRelation = relation === 0 ? 'equal' : 'overshoot';
  if (actualRelation !== input.expectedRelation) {
    throw new Error('The denial does not have the requested credit relation.');
  }
  return {
    binding,
    facts,
    denial,
    limit,
    limitToken,
    configuredToken,
    observedToken,
    relation: actualRelation,
  };
}

function exactChildDenial(parsed, evidence, input, label) {
  const response = parsed.value;
  requireChildBinding(response, evidence.binding, input);
  const items = response?.history?.items;
  if (response?.contractVersion !== 2
    || !isUuid(response.history?.snapshotId)
    || !Number.isSafeInteger(response.history?.highWatermark)
    || response.history.highWatermark < 0
    || response.acceptedLimits?.creditUnit !== 'nanoAiu'
    || response.acceptedLimits?.creditScope !== 'copilotRun'
    || response?.history?.exactAttempt !== true
    || response.history.complete !== true
    || response.history.nextCursor !== null
    || response.history.exactUnavailableReason !== null
    || !Array.isArray(items)) {
    throw new Error(`${label} is incomplete or truncated.`);
  }
  if (items.length !== 1
    || items[0].kind !== 'denied'
    || items[0].attemptId?.toLowerCase() !== input.attemptId
    || !Number.isSafeInteger(items[0].sequence)
    || items[0].sequence < 1
    || items[0].sequence > response.history.highWatermark) {
    throw new Error(`${label} does not contain exactly one pinned denial.`);
  }
  const fact = items[0];
  if (!isDeepStrictEqual(fact, evidence.denial)
    || numberToken(parsed, fact, 'configuredValue') !== evidence.configuredToken
    || numberToken(parsed, fact, 'observedValue') !== evidence.observedToken) {
    throw new Error(`${label} does not return the same denial and exact credit tokens.`);
  }
  const limitToken = numberToken(parsed, response.acceptedLimits, 'copilotHardCreditLimit');
  if (limitToken !== evidence.limitToken) {
    throw new Error(`${label} does not return the same accepted hard-credit limit.`);
  }
  return fact;
}

export function validateChildHardCreditObservation(input, parsedPages, parsedExact, parsedRestExact) {
  const evidence = childHistoryEvidence(input, parsedPages);
  exactChildDenial(parsedExact, evidence, input, 'The API exact lookup');
  exactChildDenial(parsedRestExact, evidence, input, 'The REST exact lookup');
  return {
    attemptId: evidence.denial.attemptId,
    dispatchId: evidence.denial.dispatchId,
    factId: evidence.denial.factId,
    receiptId: evidence.denial.ownerDecision.receiptId,
    payloadHash: evidence.denial.ownerDecision.payloadHash,
    executionFence: evidence.binding.currentExecutionFence,
    pagesRead: parsedPages.length,
    totalFacts: evidence.facts.length,
    expectedRelation: input.expectedRelation,
    relation: evidence.relation,
    creditNumberSources: {
      copilotHardCreditLimit: evidence.limitToken,
      configuredValue: evidence.configuredToken,
      observedValue: evidence.observedToken,
    },
    conclusion: 'The owner recorded one child-preparation hard-credit denial for the pinned attempt. The native no-send witness is unavailable, so this result does not prove that the native SDK sent nothing.',
  };
}

async function sha256(filePath) {
  const bytes = await readFile(filePath);
  return createHash('sha256').update(bytes).digest('hex');
}

function runCommand(cliPath, args, env) {
  const startedAt = new Date();
  const result = spawnSync(cliPath, args, {
    shell: false,
    windowsHide: true,
    encoding: 'utf8',
    timeout: COMMAND_TIMEOUT_MS,
    maxBuffer: MAX_OUTPUT,
    env: childEnvironment(env),
  });
  const completedAt = new Date();
  return {
    startedAt: startedAt.toISOString(),
    completedAt: completedAt.toISOString(),
    durationMs: completedAt.getTime() - startedAt.getTime(),
    exitCode: result.status,
    signal: result.signal,
    stdout: result.stdout ?? '',
    stderr: result.stderr ?? '',
    timedOut: result.error?.code === 'ETIMEDOUT',
    error: result.error?.message ?? null,
  };
}

function parseJson(text, step) {
  try {
    return JSON.parse(text);
  } catch {
    throw new Error(`${step} did not return valid JSON.`);
  }
}

function requireSuccess(record, step) {
  if (record.error || record.exitCode !== 0 || record.signal || record.timedOut) {
    throw new Error(`${step} did not complete successfully.`);
  }
}

function restBody(record, step) {
  const response = parseJson(record.stdout, step);
  return restEnvelopeBody(response, step);
}

function restEnvelopeBody(response, step) {
  if (response.status !== 200 || response.body === null || typeof response.body !== 'object') {
    throw new Error(`${step} did not return HTTP 200 with a JSON body.`);
  }
  return response.body;
}

export function apiResponseBody(response, step) {
  if (response?.status !== 200
    || response.body === null
    || typeof response.body !== 'object'
    || Array.isArray(response.body)) {
    throw new Error(`${step} did not return HTTP 200 with a JSON body.`);
  }
  return response.body;
}

async function readJsonInput(inputPath) {
  let value;
  try {
    value = JSON.parse(await readFile(inputPath, 'utf8'));
  } catch {
    throw new Error('The case input file is missing or is not valid JSON.');
  }
  return validateInput(value);
}

async function requireNewOutputDirectory(outputPath) {
  const resolved = path.resolve(outputPath);
  try {
    await stat(resolved);
    throw new Error('The evidence directory already exists; choose a new path.');
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  return resolved;
}

async function persistResult(handle, result) {
  await handle.truncate(0);
  await handle.write(serializeRedactedJsonLine(result) + '\n', 0, 'utf8');
  await handle.sync();
}

function recordArgs(args) {
  // Keep opaque continuation values out of the saved command evidence.
  return args.map((value, index) => {
    if (args[index - 1] === '--query' && value.startsWith('cursor=')) return 'cursor=[REDACTED]';
    return value;
  });
}

function safeResponse(value) {
  if (Array.isArray(value)) return value.map(safeResponse);
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [
      key,
      /cursor/i.test(key) && item !== null ? '[REDACTED]' : safeResponse(item),
    ]));
  }
  return value;
}

function scrubCommandRecord(record) {
  const result = safeResponse(record);
  for (const key of ['stdout', 'stderr']) {
    if (typeof result[key] !== 'string') continue;
    try {
      result[key] = JSON.stringify(safeResponse(JSON.parse(result[key])));
    } catch {
      // Non-JSON output has no structured cursor field to scrub.
    }
  }
  return result;
}

function tokenEvidence(parsed) {
  const result = [];
  const visit = (value, pathValue = '$', excluded = false) => {
    if (Array.isArray(value)) {
      value.forEach((item, index) => visit(item, `${pathValue}[${index}]`, excluded));
      return;
    }
    if (!value || typeof value !== 'object') return;
    if (!excluded) {
      const fields = parsed.tokens.get(value);
      for (const [key, source] of fields ?? []) {
        result.push({ path: `${pathValue}.${key}`, source });
      }
    }
    for (const [key, item] of Object.entries(value)) {
      visit(item, `${pathValue}.${key}`, excluded || /cursor/i.test(key));
    }
  };
  visit(parsed.value);
  return result;
}

function commandMetadata(record) {
  return {
    startedAt: record.startedAt,
    completedAt: record.completedAt,
    durationMs: record.durationMs,
    exitCode: record.exitCode,
    signal: record.signal,
    timedOut: record.timedOut,
    error: record.error,
  };
}

export async function runCase(options, env = process.env, commandRunner = runCommand) {
  const input = await readJsonInput(options.inputPath);
  const cliPath = resolveCliPath(env.AGENTWEAVER_CLI_PATH);
  const cliInfo = await stat(cliPath).catch(() => null);
  if (!cliInfo?.isFile()) throw new Error('AGENTWEAVER_CLI_PATH does not exist as a file.');
  const actualHash = await sha256(cliPath);
  if (actualHash !== input.apphostSha256) throw new Error('The apphost SHA-256 hash does not match the case input.');

  const evidencePath = await requireNewOutputDirectory(options.outputPath);
  const scriptSha256 = await sha256(CASE_SCRIPT_PATH);
  if (options.dryRun) {
    return {
      status: 'validated-not-run',
      caseId: input.caseId,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      apphostSha256: actualHash,
      scriptSha256,
      network: 'not-used',
      evidence: 'not-created',
    };
  }

  await mkdir(evidencePath);
  const commandsPath = path.join(evidencePath, 'commands.jsonl');
  const resultPath = path.join(evidencePath, 'result.json');
  const handle = await open(resultPath, 'wx', 0o600);
  const common = {
    caseId: input.caseId,
    sourceCommit: input.sourceCommit,
    targetCommit: input.targetCommit,
    apphostSha256: actualHash,
    scriptSha256,
    startedAt: new Date().toISOString(),
    status: 'failed',
  };

  async function execute(id, args, outputKind = 'json') {
    const record = commandRunner(cliPath, args, env);
    await appendRedactedJsonLine(commandsPath, scrubCommandRecord({
      id,
      args: recordArgs(args),
      ...record,
    }));
    requireSuccess(record, id);
    return outputKind === 'json' ? parseJson(record.stdout, id) : record;
  }

  async function executeObservation(id, args, unwrapApiResponse) {
    const record = commandRunner(cliPath, args, env);
    const metadata = {
      id,
      args: recordArgs(args),
      ...commandMetadata(record),
    };
    try {
      requireSuccess(record, id);
      const parsed = await parseChildObservationJson(record.stdout, id);
      await appendRedactedJsonLine(commandsPath, {
        ...metadata,
        response: safeResponse(parsed.value),
        creditNumberSources: tokenEvidence(parsed),
      });
      if (unwrapApiResponse) {
        return {
          value: apiResponseBody(parsed.value, id),
          tokens: parsed.tokens,
        };
      }
      return {
        value: restEnvelopeBody(parsed.value, id),
        tokens: parsed.tokens,
      };
    } catch (error) {
      await appendRedactedJsonLine(commandsPath, metadata);
      throw error;
    }
  }

  try {
    const commands = buildCommands(input);
    await execute('version', commands[0].args, 'text');
    const auth = await execute('auth-status', commands[1].args);
    if (auth.isSignedIn !== true || auth.tenantId !== input.target.tenantId) {
      throw new Error('The selected CLI identity is not signed in for the case tenant.');
    }
    await execute('api-operations', commands[2].args);
    await execute('api-describe-runtime-observation', commands[3].args);
    const contextRecord = await execute('rest-authorization-context', commands[4].args, 'text');
    const context = validateAuthorizationContext(
      restBody(contextRecord, 'rest-authorization-context'),
      input,
    );
    const runStatus = apiResponseBody(await execute('run-status', commands[5].args), 'run-status');
    const usage = apiResponseBody(await execute('project-usage', commands[6].args), 'project-usage');

    const pages = [];
    const parsedPages = [];
    let query = { pageSize: PAGE_SIZE };
    let pageNumber = 0;
    const seenCursors = new Set();
    // Repeated cursors or an unending history must not trap a live acceptance run.
    while (true) {
      pageNumber += 1;
      if (pageNumber > 1000) throw new Error('The history exceeded the 1000-page safety limit.');
      const id = `observation-page-${pageNumber}`;
      const parsedPage = input.caseId === CHILD_HARD_CREDIT_CASE_ID
        ? await executeObservation(id, observationArgs(input, query), true)
        : null;
      const response = parsedPage ?? await execute(id, observationArgs(input, query));
      const page = parsedPage?.value ?? apiResponseBody(response, id);
      pages.push(page);
      if (parsedPage) parsedPages.push(parsedPage);
      const cursor = page.history?.nextCursor;
      if (cursor === null) break;
      if (typeof cursor !== 'string' || cursor.length === 0) throw new Error('The owner returned an invalid history cursor.');
      if (seenCursors.has(cursor)) throw new Error('The owner repeated a history cursor.');
      seenCursors.add(cursor);
      query = { cursor, pageSize: PAGE_SIZE };
    }

    const target = input.caseId === CHILD_HARD_CREDIT_CASE_ID
      ? { attemptId: input.attemptId }
      : exactLookupFact(input, pages);

    const exactArgs = observationArgs(input, { attemptId: target.attemptId });
    const exactParsed = input.caseId === CHILD_HARD_CREDIT_CASE_ID
      ? await executeObservation('observation-exact-attempt', exactArgs, true)
      : null;
    const exactResponse = exactParsed ?? await execute('observation-exact-attempt', exactArgs);
    const exact = exactParsed?.value ?? apiResponseBody(
      exactResponse,
      'observation-exact-attempt',
    );
    const restUrl = new URL(
      `/api/v1/projects/${input.target.projectId}/runs/${input.target.runId}/coordination/sessions/${input.target.sessionId}/runtime-observation/v2`,
      input.target.gatewayUrl,
    );
    restUrl.searchParams.set('attemptId', target.attemptId);
    const restArgs = [
      'rest', '--method', 'GET', '--url', `${restUrl.pathname}${restUrl.search}`,
      '--scope', 'api.read', '--scope', 'projects.orchestrator', ...targetArgs(input.target),
    ];
    const restParsed = input.caseId === CHILD_HARD_CREDIT_CASE_ID
      ? await executeObservation('rest-exact-attempt', restArgs, false)
      : null;
    const restRecord = restParsed ?? await execute('rest-exact-attempt', restArgs, 'text');
    const restExact = restParsed?.value ?? restBody(restRecord, 'rest-exact-attempt');
    const summary = input.caseId === CHILD_HARD_CREDIT_CASE_ID
      ? validateChildHardCreditObservation(input, parsedPages, exactParsed, restParsed)
      : validateObservation(input, pages, exact, restExact);
    const result = {
      ...common,
      status: 'passed',
      actorId: context.actorId,
      tenantId: context.tenantId,
      runStatus,
      usage,
      ...summary,
      finishedAt: new Date().toISOString(),
    };
    await persistResult(handle, result);
    return result;
  } catch (error) {
    const result = {
      ...common,
      status: 'blocked',
      reason: error instanceof Error ? error.message : 'The case did not complete.',
      numericMatrix: buildNumericMatrix(),
      finishedAt: new Date().toISOString(),
    };
    await persistResult(handle, result);
    return result;
  } finally {
    await handle.close();
  }
}

async function main() {
  let options;
  try {
    options = parseArgs(process.argv.slice(2));
    if (options.help) {
      process.stdout.write('Use --input <case.json> --output <new-evidence-directory> [--dry-run].\n');
      return 0;
    }
    const result = await runCase(options);
    process.stdout.write(`${JSON.stringify(result)}\n`);
    return result.status === 'passed' || result.status === 'validated-not-run' ? 0 : 2;
  } catch (error) {
    process.stderr.write(`${error.message}\n`);
    return 2;
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === CASE_SCRIPT_PATH) {
  process.exitCode = await main();
}
