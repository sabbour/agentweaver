#!/usr/bin/env node
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, open, readFile, stat, writeFile } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { appendRedactedJsonLine, serializeRedactedJsonLine } from '../../harness-shared/safe-jsonl.mjs';
import {
  buildCleanupCommands as buildTurnCleanupCommands,
  buildCommands as buildTurnPreflightCommands,
  buildDispatchCommand,
  runCase as runTaskModelCompletion,
  validateAcceptedSelection,
  validateAuthStatus,
  validateCallerContext,
  validateDecisions,
  validateInput as validateTurnInput,
} from './task-model-completion.mjs';

const CASE_SCRIPT_PATH = fileURLToPath(import.meta.url);
const MAX_OUTPUT = 8 * 1024 * 1024;
const COMMAND_TIMEOUT_MS = 60_000;
const POLL_TIMEOUT_MS = 10 * 60_000;
const POLL_INTERVAL_MS = 2_000;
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
const REQUIRED_OPERATIONS = [
  'createPlatformByokProviderDraft',
  'readPlatformByokProviderDraft',
  'setPlatformByokProviderCredential',
  'listPlatformByokProviderDrafts',
  'listPlatformEgressDestinations',
  'readPlatformNativeAcsPolicy',
  'writePlatformNativeAcsPolicy',
  'listPlatformGovernanceDecisions',
  'activatePlatformByokProviderDraft',
  'deactivatePlatformByokProviderDraft',
  'disablePlatformByokProviderCredential',
  'removePlatformByokProvider',
  'readProjectByokProviderDraft',
  'getAuthorizationContext',
  'getRunSelection',
  'readDecisions',
  'dispatchCoordinatorExecution',
  'readRuntimeObservationV2',
  'readRunStatus',
  'readRunUsage',
];
const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function exactKeys(value, expected) {
  return isPlainObject(value)
    && Object.keys(value).length === expected.length
    && expected.every(key => Object.hasOwn(value, key));
}

function nonEmpty(value, maximum = 512) {
  return typeof value === 'string' && value.trim().length > 0 && value.length <= maximum;
}

function positiveInteger(value) {
  return Number.isSafeInteger(value) && value > 0;
}

function sha(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/i.test(value);
}

function uuid(value) {
  return typeof value === 'string' && UUID_RE.test(value)
    && value !== '00000000-0000-0000-0000-000000000000';
}

function validateTarget(value) {
  if (!exactKeys(value, ['gatewayUrl', 'brokerIssuer', 'clientId', 'apiAudience', 'tenantId'])
    || Object.values(value).some(item => !nonEmpty(item))
    || !validUrl(value.gatewayUrl, true)
    || !validUrl(value.brokerIssuer, false)) {
    throw new Error('The target must contain the exact Gateway, Broker, audience, client, and tenant fields.');
  }
  return value;
}

function validUrl(value, originOnly) {
  try {
    const parsed = new URL(value);
    const localHttp = parsed.protocol === 'http:'
      && ['localhost', '127.0.0.1', '[::1]'].includes(parsed.hostname);
    if ((!localHttp && parsed.protocol !== 'https:')
      || parsed.username || parsed.password || parsed.search || parsed.hash) return false;
    return !originOnly || parsed.pathname === '/';
  } catch {
    return false;
  }
}

function validateProvider(value, projectCase) {
  const common = ['type', 'baseUrl', 'model', 'host', 'port'];
  const expected = projectCase
    ? [...common, 'requestId', 'providerId', 'providerRevision', 'projectId', 'modelSelectionReference']
    : [...common, 'name', 'rateCardId', 'rateCardVersion'];
  if (!exactKeys(value, expected)
    || !nonEmpty(value.type)
    || !['openai', 'azure', 'anthropic'].includes(value.type)
    || !validUrl(value.baseUrl, false)
    || new URL(value.baseUrl).hostname !== value.host
    || !nonEmpty(value.model, 256)
    || !nonEmpty(value.host, 253)
    || !positiveInteger(value.port)
    || value.port > 65535
    || projectCase && !uuid(value.requestId)) {
    throw new Error('The provider binding is not valid for the selected journey.');
  }
  if (!projectCase) {
    if (!nonEmpty(value.name, 256)
      || !nonEmpty(value.rateCardId, 256)
      || !nonEmpty(value.rateCardVersion, 256)) {
      throw new Error('The platform provider metadata or rate card is missing.');
    }
    return value;
  }
  if (!nonEmpty(value.providerId, 128)
    || !positiveInteger(value.providerRevision)
    || !nonEmpty(value.projectId, 256)
    || !nonEmpty(value.modelSelectionReference, 256)) {
    throw new Error('The project provider identity or model selection is missing.');
  }
  return value;
}

function validateOperationIds(value, projectCase) {
  const names = projectCase
    ? ['approval']
    : ['add', 'key', 'approval', 'disable', 'remove'];
  if (!exactKeys(value, names) || names.some(name => !uuid(value[name]))) {
    throw new Error('The journey operation IDs must be distinct nonempty UUIDs.');
  }
  if (new Set(Object.values(value).map(item => item.toLowerCase())).size !== names.length) {
    throw new Error('The journey operation IDs must be distinct nonempty UUIDs.');
  }
  return value;
}

export function validateInput(value) {
  const caseIds = {
    'runtime-platform-provider-egress': false,
    'runtime-project-provider-denied-retry': true,
  };
  const projectCase = caseIds[value?.caseId];
  if (!Object.hasOwn(caseIds, value?.caseId)
    || !exactKeys(value, projectCase
      ? [
        'caseId', 'sourceCommit', 'targetCommit', 'apphostSha256', 'approvedNonProduction',
        'expectedActorId', 'target', 'provider', 'policy', 'operationIds',
        'deniedTurn', 'retryTurn', 'denial',
      ]
      : [
        'caseId', 'sourceCommit', 'targetCommit', 'apphostSha256', 'approvedNonProduction',
        'expectedActorId', 'target', 'provider', 'policy', 'operationIds', 'turn',
      ])
    || !/^[a-f0-9]{40}$/i.test(value.sourceCommit ?? '')
    || !/^[a-f0-9]{40}$/i.test(value.targetCommit ?? '')
    || !sha(value.apphostSha256)
    || value.approvedNonProduction !== true
    || !nonEmpty(value.expectedActorId, 256)
    || !exactKeys(value.policy, ['expectedRevision'])
    || !positiveInteger(value.policy.expectedRevision)) {
    throw new Error('The case input does not match a provider egress journey schema.');
  }
  validateTarget(value.target);
  validateProvider(value.provider, projectCase);
  validateOperationIds(value.operationIds, projectCase);
  const turns = projectCase ? [value.deniedTurn, value.retryTurn] : [value.turn];
  turns.forEach(validateTurnInput);
  for (const turn of turns) {
    if (turn.sourceCommit !== value.sourceCommit.toLowerCase()
      || turn.targetCommit !== value.targetCommit.toLowerCase()
      || turn.apphostSha256 !== value.apphostSha256.toLowerCase()
      || ['gatewayUrl', 'brokerIssuer', 'clientId', 'apiAudience', 'tenantId']
        .some(key => turn.target[key] !== value.target[key])) {
      throw new Error('Every turn must use the same exact apphost and target as its journey.');
    }
  }
  if (projectCase) {
    if (!exactKeys(value.denial, ['stage', 'reasonCode'])
      || !nonEmpty(value.denial.stage, 128)
      || !nonEmpty(value.denial.reasonCode, 128)
      || value.deniedTurn.target.projectId !== value.provider.projectId
      || value.retryTurn.target.projectId !== value.provider.projectId
      || value.deniedTurn.expectedSelection.modelSelectionReference
        !== value.provider.modelSelectionReference
      || value.retryTurn.expectedSelection.modelSelectionReference
        !== value.provider.modelSelectionReference) {
      throw new Error('The denied and retry runs must select the same project provider.');
    }
  }
  return value;
}

export function parseArgs(argv) {
  const options = {};
  for (let index = 0; index < argv.length; index += 1) {
    const option = argv[index];
    if (option === '--dry-run' || option === '--help') {
      if (options[option]) throw new Error('Each flag can appear once.');
      options[option] = true;
      continue;
    }
    if (!['--input', '--output'].includes(option)
      || !nonEmpty(argv[index + 1])
      || argv[index + 1].startsWith('--')
      || options[option]) {
      throw new Error('Use --input <case.json> --output <new-directory> [--dry-run].');
    }
    options[option] = argv[++index];
  }
  if (!options['--help'] && (!options['--input'] || !options['--output'])) {
    throw new Error('Use --input <case.json> --output <new-directory> [--dry-run].');
  }
  return {
    help: options['--help'] === true,
    dryRun: options['--dry-run'] === true,
    inputPath: options['--input'],
    outputPath: options['--output'],
  };
}

function targetArgs(input, binding) {
  const target = input.target;
  const args = [
    '--gateway-url', target.gatewayUrl,
    '--broker-issuer', target.brokerIssuer,
    '--client-id', target.clientId,
    '--api-audience', target.apiAudience,
    '--tenant-id', target.tenantId,
  ];
  if (binding?.projectId) args.push('--project-id', binding.projectId);
  if (binding?.runId) args.push('--run-id', binding.runId);
  return args;
}

function restCommand(input, id, method, url, scope, extra = []) {
  return {
    id,
    args: [
      'rest', '--method', method, '--url', url,
      '--scope', scope,
      ...targetArgs(input),
      ...extra,
    ],
  };
}

export function buildPlatformCommands(input, providerId = '<new-provider-id>') {
  const target = targetArgs(input);
  const provider = input.provider;
  const ids = input.operationIds;
  return [
    { id: 'platform-add-provider', args: [
      'platform', 'byok', 'add', '--name', provider.name, '--type', provider.type,
      '--base-url', provider.baseUrl, '--model', provider.model,
      '--rate-card-id', provider.rateCardId, '--rate-card-version', provider.rateCardVersion,
      '--operation-id', ids.add, ...target,
    ] },
    { id: 'platform-set-key', sensitiveStdin: true, args: [
      'platform', 'byok', 'set-key', providerId, '--from-stdin',
      '--expected-revision', '<provider-revision>', '--operation-id', ids.key, ...target,
    ] },
    { id: 'platform-read-credential', args: [
      'platform', 'byok', 'show', providerId, '--credential-status', ...target,
    ] },
    { id: 'platform-list-settings', args: ['platform', 'byok', 'list', ...target] },
    { id: 'platform-read-provider', args: [
      'rest', '--method', 'GET', '--url', `/api/v1/platform/byok-providers/${providerId}`,
      '--scope', 'projects.admin', ...target,
    ] },
  ];
}

export function buildApprovalCommands(
  input, providerId, providerRevision, requestId, cursor = null,
) {
  const target = targetArgs(input);
  const pagination = cursor === null ? [] : ['--cursor', cursor];
  return [
    { id: 'list-provider-requests', args: [
      'platform', 'egress', 'provider-requests', 'list',
      '--limit', '100', ...pagination, ...target,
    ] },
    { id: 'approve-provider-request', args: [
      'platform', 'egress', 'provider-requests', 'approve', requestId,
      '--provider-id', providerId,
      '--provider-revision', String(providerRevision),
      '--host', input.provider.host,
      '--port', String(input.provider.port),
      '--expected-policy-revision', String(input.policy.expectedRevision),
      '--operation-id', input.operationIds.approval,
      ...target,
    ] },
  ];
}

export function buildObservationCommand(input, turn, pageSize = 100, cursor = null) {
  const args = [
    'api', 'invoke', 'readRuntimeObservationV2',
    '--path', `projectId=${turn.target.projectId}`,
    '--path', `runId=${turn.target.runId}`,
    '--path', `sessionId=${turn.target.sessionId}`,
    '--scope', 'api.read',
    '--scope', 'projects.orchestrator',
    ...targetArgs(input, { projectId: turn.target.projectId, runId: turn.target.runId }),
    '--query', `pageSize=${pageSize}`,
  ];
  if (cursor !== null) args.push('--query', `cursor=${cursor}`);
  return { id: 'runtime-no-send-observation', args };
}

export function buildPreflightCommands(input) {
  const target = targetArgs(input);
  return [
    { id: 'version', args: ['--version'] },
    { id: 'api-operations', args: ['api', 'operations', ...target] },
    {
      id: 'auth-status-admin',
      args: ['auth', 'status', '--scope', 'projects.admin', ...target],
    },
    restCommand(input, 'rest-authorization-context', 'GET',
      '/api/v1/authorization/context', 'projects.admin'),
    restCommand(input, 'rest-current-policy', 'GET',
      '/api/v1/policies/platform', 'projects.admin'),
  ];
}

export function requireAvailableProvider(provider, expected) {
  if (provider?.id !== expected.providerId
    || provider?.scope !== 'project'
    || provider?.projectId !== expected.projectId
    || provider?.revision !== expected.providerRevision
    || provider?.state !== 'Available'
    || provider?.base_url !== expected.baseUrl
    || provider?.model !== expected.model) {
    throw new Error('The project provider is not the expected Available provider revision.');
  }
}

export function findProviderRequest(page, expected) {
  if (!Array.isArray(page?.requests)) throw new Error('The provider request page is malformed.');
  const matches = page.requests.filter(request =>
    (!expected.requestId
      || request.requestId?.toLowerCase() === expected.requestId.toLowerCase())
    && request.providerId === expected.providerId
    && request.providerRevision === expected.providerRevision
    && request.host === expected.host
    && request.port === expected.port);
  if (matches.length !== 1) throw new Error('The exact provider host request is missing or duplicated.');
  return matches[0];
}

export function requirePolicyDestination(policy, host, port, present) {
  if (policy?.scopeType !== 'platform'
    || policy?.scopeId !== 'default'
    || !Array.isArray(policy?.artifact?.files)) {
    throw new Error('The Platform Policy readback is malformed.');
  }
  const network = policy.artifact.files.filter(file => file?.relativePath === 'policy/data.json');
  if (network.length !== 1 || !Array.isArray(network[0].bytes)) {
    throw new Error('The Platform Policy has no exact network data file.');
  }
  const parsed = JSON.parse(Buffer.from(network[0].bytes).toString('utf8'));
  const approved = parsed?.agentweaver?.platform_egress?.approved;
  if (!Array.isArray(approved)) throw new Error('The Platform Policy approved-host list is malformed.');
  const count = approved.filter(item => item?.host === host && item?.port === port).length;
  if (present ? count !== 1 : count !== 0) {
    throw new Error(`The effective Policy ${present ? 'does not contain' : 'still contains'} the expected host.`);
  }
  return policy;
}

export function requireNoSendEvidence(page, input) {
  const items = page?.history?.items;
  if (!Array.isArray(items) || page?.history?.complete !== true) {
    throw new Error('The runtime observation did not return complete history.');
  }
  const denials = items.filter(fact =>
    fact?.kind === 'denied'
      && fact.stage === input.denial.stage
      && fact.reasonCode === input.denial.reasonCode);
  if (denials.length !== 1) {
    throw new Error('The runtime history does not contain one exact owner-backed network denial.');
  }
  const denial = denials[0];
  if (denial.ownerDecision?.state !== 'available'
    || !uuid(denial.attemptId)
    || !uuid(denial.dispatchId)
    || !uuid(denial.ownerDecision?.receiptId)) {
    throw new Error('The runtime history does not contain one exact owner-backed network denial.');
  }
  const noSends = items.filter(fact =>
    fact?.kind === 'nativeNoSend'
      && (fact.attemptId?.toLowerCase() === denial.attemptId.toLowerCase()
        || fact.dispatchId?.toLowerCase() === denial.dispatchId.toLowerCase()));
  if (noSends.length !== 1) {
    throw new Error(
      'The runtime history does not prove one exact complete empty native-send range for the denied dispatch.',
    );
  }
  const noSend = noSends[0];
  if (!uuid(noSend.attemptId)
    || noSend.attemptId.toLowerCase() !== denial.attemptId.toLowerCase()
    || !uuid(noSend.dispatchId)
    || noSend.dispatchId.toLowerCase() !== denial.dispatchId.toLowerCase()
    || noSend.nativeNoSend?.state !== 'available'
    || !uuid(noSend.nativeNoSend?.receiptId)
    || noSend.nativeNoSend?.rangeComplete !== true
    || noSend.nativeNoSend?.eventCount !== 0) {
    throw new Error(
      'The runtime history does not prove one exact complete empty native-send range for the denied dispatch.',
    );
  }
  return { dispatchId: denial.dispatchId, denial, noSend };
}

export function requireApprovalAudit(page, expected) {
  const matches = (page?.items ?? []).filter(item =>
    item?.decision?.requestId === expected.requestId
    && item?.decision?.policyRevision === expected.policyRevision
    && item?.decision?.policyArtifactSha256 === expected.policyHash);
  if (matches.length !== 1
    || matches[0].decision.outcome !== 'approve'
    || matches[0].decision.approvalState !== 'approved') {
    throw new Error('The provider approval audit result is missing or does not match the Policy head.');
  }
  return matches[0];
}

export function resolveCliPath(value, platform = process.platform) {
  if (typeof value !== 'string' || !path.isAbsolute(value)) {
    throw new Error('Set AGENTWEAVER_CLI_PATH to the absolute native apphost path.');
  }
  const expected = platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';
  if (path.basename(value).toLowerCase() !== expected) {
    throw new Error(`AGENTWEAVER_CLI_PATH must name ${expected}.`);
  }
  return path.resolve(value);
}

export function childEnvironment(env) {
  const child = { ...env };
  for (const key of Object.keys(child)) {
    if ([...TARGET_ENV, 'AGENTWEAVER_CLI_PATH'].includes(key.toUpperCase())) delete child[key];
  }
  return child;
}

async function fileSha256(filePath) {
  return createHash('sha256').update(await readFile(filePath)).digest('hex');
}

function runCommand(cliPath, args, env, options = {}) {
  const startedAt = new Date();
  const result = spawnSync(cliPath, args, {
    shell: false,
    windowsHide: true,
    encoding: 'utf8',
    timeout: options.timeoutMs ?? COMMAND_TIMEOUT_MS,
    maxBuffer: MAX_OUTPUT,
    env: childEnvironment(env),
    input: options.stdin ?? undefined,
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
  };
}

function parseJson(record, step) {
  if (record.error || record.exitCode !== 0 || record.signal || record.timedOut) {
    throw new Error(`${step} did not complete successfully.`);
  }
  try {
    return JSON.parse(record.stdout);
  } catch {
    throw new Error(`${step} did not return valid JSON.`);
  }
}

function restBody(record, step, expectedStatus = 200) {
  const envelope = parseJson(record, step);
  if (envelope?.status !== expectedStatus
    || expectedStatus !== 204 && envelope.body == null) {
    throw new Error(`${step} did not return HTTP ${expectedStatus}.`);
  }
  return envelope.body;
}

async function requireNewDirectory(outputPath) {
  const resolved = path.resolve(outputPath);
  try {
    await stat(resolved);
    throw new Error('The evidence directory already exists; choose a new path.');
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  return resolved;
}

async function persist(handle, value) {
  await handle.truncate(0);
  await handle.write(serializeRedactedJsonLine(value) + '\n', 0, 'utf8');
  await handle.sync();
}

function turnInputPath(outputPath, label) {
  return path.join(outputPath, `${label}-input.json`);
}

async function runCompletionTurn(input, outputPath, env, label) {
  const inputPath = turnInputPath(outputPath, label);
  await writeFile(inputPath, JSON.stringify(input, null, 2) + '\n', { mode: 0o600, flag: 'wx' });
  const code = await runTaskModelCompletion({
    inputPath,
    outputPath: path.join(outputPath, `${label}-evidence`),
    dryRun: false,
  }, env);
  if (code !== 0) throw new Error(`${label} did not pass its completion and cleanup contract.`);
}

async function pollRequest(execute, input, expected) {
  const started = Date.now();
  while (Date.now() - started < POLL_TIMEOUT_MS) {
    const cursors = new Set();
    let cursor = null;
    let request = null;
    while (true) {
      const command = buildApprovalCommands(
        input, expected.providerId, expected.providerRevision,
        expected.requestId, cursor,
      )[0];
      const page = parseJson(await execute(command), command.id);
      request = (page.requests ?? []).find(item =>
        item.requestId === expected.requestId
        && item.providerId === expected.providerId
        && item.providerRevision === expected.providerRevision
        && item.host === expected.host
        && item.port === expected.port) ?? request;
      cursor = page.nextCursor;
      if (request || cursor === null) break;
      if (typeof cursor !== 'string' || cursors.has(cursor)) {
        throw new Error('The provider request cursor is malformed or repeated.');
      }
      cursors.add(cursor);
    }
    if (request) {
      if (request.approvalStatus === 'enforced') return request;
      if (['failed', 'unavailable'].includes(request.approvalStatus)) {
        throw new Error(`The provider host approval reached ${request.approvalStatus}.`);
      }
    }
    await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
  }
  throw new Error('The provider host was not enforced before the case timeout.');
}

async function observeNoSend(execute, input) {
  const deadline = Date.now() + POLL_TIMEOUT_MS;
  let lastFailure = null;
  while (Date.now() < deadline) {
    const pages = [];
    let historyComplete = null;
    let cursor = null;
    const seen = new Set();
    for (let index = 0; index < 100; index += 1) {
      const command = buildObservationCommand(
        input, input.deniedTurn, 100, cursor);
      const page = restBody(await execute(command), command.id);
      pages.push(...(page.history?.items ?? []));
      historyComplete = historyComplete === null
        ? page.history?.complete
        : historyComplete === true && page.history?.complete === true;
      if (historyComplete !== true) {
        throw new Error('The runtime observation did not return complete history.');
      }
      if (page.history?.nextCursor == null) {
        cursor = null;
        break;
      }
      if (typeof page.history.nextCursor !== 'string'
        || seen.has(page.history.nextCursor)) {
        throw new Error('The runtime observation cursor is malformed or repeated.');
      }
      seen.add(page.history.nextCursor);
      cursor = page.history.nextCursor;
    }
    if (cursor !== null) {
      throw new Error('The runtime observation still has history after the page limit.');
    }
    try {
      return requireNoSendEvidence({
        history: { complete: historyComplete, items: pages },
      }, input);
    } catch (error) {
      lastFailure = error;
      await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
    }
  }
  throw lastFailure
    ?? new Error('The runtime denial and native no-send evidence did not become available.');
}

async function dispatchDeniedTurn(execute, input) {
  let decisionStateVersion = null;
  for (const command of buildTurnPreflightCommands(input.deniedTurn)) {
    const record = await execute(command);
    if (command.id === 'auth-status-run') {
      if (!validateAuthStatus(parseJson(record, command.id), input.deniedTurn, true)) {
        throw new Error('The denied run is not bound to the expected project and run.');
      }
    } else if (command.id === 'api-invoke-authorization-context') {
      validateCallerContext(restBody(record, command.id), input.deniedTurn);
    } else if (command.id === 'api-invoke-run-selection') {
      validateAcceptedSelection(restBody(record, command.id), input.deniedTurn);
    } else if (command.id === 'api-invoke-decisions') {
      decisionStateVersion = validateDecisions(
        restBody(record, command.id), input.deniedTurn);
    }
  }
  if (decisionStateVersion === null) throw new Error('The denied run decision version was not read.');
  const dispatch = buildDispatchCommand(input.deniedTurn, decisionStateVersion);
  const response = restBody(await execute(dispatch), dispatch.id);
  if (response.isComplete === true) {
    throw new Error('The unapproved provider dispatch completed instead of denying the model turn.');
  }
  const cleanupInput = input.deniedTurn;
  return {
    response,
    cleanup: buildTurnCleanupCommands(cleanupInput, randomUUID()),
  };
}

async function cleanupDeniedRun(execute, denied) {
  let failure = null;
  try {
    for (const command of denied.cleanup) {
      await execute(command);
    }
  } catch (error) {
    failure = error.message;
  }
  return { status: failure ? 'failed' : 'passed', failure };
}

async function readPolicy(execute, input) {
  const command = restCommand(
    input, 'rest-current-policy', 'GET', '/api/v1/policies/platform', 'projects.admin');
  return restBody(await execute(command), command.id);
}

async function readApprovalAudit(execute, input, policy, requestId) {
  const command = {
    id: 'read-provider-approval-audit',
    args: [
      'api', 'invoke', 'listPlatformGovernanceDecisions',
      '--scope', 'projects.admin',
      ...targetArgs(input),
      '--query', 'resourceType=platform_policy',
      '--query', `resourceId=${policy.policyId}`,
      '--query', `requestId=${requestId}`,
      '--query', 'pageSize=100',
    ],
  };
  return requireApprovalAudit(
    restBody(await execute(command), command.id),
    {
      requestId,
      policyRevision: policy.revision,
      policyHash: policy.contentSha256,
    },
  );
}

async function applyOriginalPolicy(execute, input, outputPath, originalPolicy, expectedRevision) {
  const inputPath = path.join(outputPath, 'policy-cleanup-input.json');
  await writeFile(inputPath, JSON.stringify(originalPolicy, null, 2) + '\n', {
    mode: 0o600,
    flag: 'wx',
  });
  const command = {
    id: 'restore-owned-policy',
    args: [
      'policy', 'apply', '--scope', 'platform', '--input', inputPath,
      '--expected-revision', String(expectedRevision),
      '--reason', 'Restore the pre-case Platform Policy after provider egress acceptance',
      ...targetArgs(input),
    ],
  };
  return parseJson(await execute(command), command.id);
}

async function removeOwnedPlatformProvider(execute, input, providerId, providerRevision) {
  const command = {
    id: 'remove-platform-provider',
    args: [
      'rest', '--method', 'DELETE',
      '--url', `/api/v1/platform/byok-providers/${providerId}`,
      '--scope', 'projects.admin',
      '--body', JSON.stringify({
        operationId: input.operationIds.remove,
        expectedRevision: providerRevision,
      }),
      ...targetArgs(input),
    ],
  };
  const deadline = Date.now() + POLL_TIMEOUT_MS;
  while (Date.now() < deadline) {
    const record = await execute(command);
    const envelope = parseJson(record, command.id);
    if (envelope?.status === 204) return;
    if (envelope?.status !== 202 || envelope.body?.status !== 'pending') {
      throw new Error('Provider removal did not return the accepted pending or terminal state.');
    }
    await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
  }
  throw new Error('Provider removal did not reach its terminal replay state before the timeout.');
}

async function cleanupPlatformJourney(execute, input, outputPath, state) {
  const failures = [];
  if (state.providerId) {
    try {
      const settingsCommand = buildPlatformCommands(input, state.providerId)[3];
      const settings = parseJson(await execute(settingsCommand), settingsCommand.id);
      if (settings.activeProviderId === state.providerId) {
        const deactivate = {
          id: 'deactivate-platform-provider',
          args: [
            'platform', 'byok', 'deactivate',
            '--expected-settings-revision', String(settings.settingsRevision),
            ...targetArgs(input),
          ],
        };
        await execute(deactivate);
      }
    } catch (error) {
      failures.push(error.message);
    }
    if (state.credentialRevision) {
      try {
        const disable = parseJson(await execute({
          id: 'disable-platform-key',
          args: [
            'platform', 'byok', 'disable-key', state.providerId,
            '--expected-revision', String(state.providerRevision),
            '--expected-credential-revision', String(state.credentialRevision),
            '--operation-id', input.operationIds.disable,
            ...targetArgs(input),
          ],
        }), 'disable-platform-key');
        if (!positiveInteger(disable.providerRevision)) {
          throw new Error('The disabled credential did not return its terminal provider revision.');
        }
        state.providerRevision = disable.providerRevision;
      } catch (error) {
        failures.push(error.message);
      }
    }
    try {
      await removeOwnedPlatformProvider(
        execute, input, state.providerId, state.providerRevision);
    } catch (error) {
      failures.push(error.message);
    }
  }
  if (state.effectivePolicy && state.originalPolicy) {
    try {
      const current = await readPolicy(execute, input);
      if (current.revision !== state.effectivePolicy.revision
        || current.contentSha256 !== state.effectivePolicy.contentSha256) {
        throw new Error('The approved Policy changed before owned cleanup.');
      }
      await applyOriginalPolicy(
        execute, input, outputPath, state.originalPolicy, current.revision);
      const restored = await readPolicy(execute, input);
      requirePolicyDestination(
        restored, input.provider.host, input.provider.port, false);
    } catch (error) {
      failures.push(error.message);
    }
  }
  return {
    providerId: state.providerId,
    providerRevision: state.providerRevision,
    status: failures.length === 0 ? 'passed' : 'failed',
    failure: failures.length === 0 ? null : failures.join(' '),
  };
}

async function runPlatformJourney(execute, input, outputPath, env) {
  const state = {
    originalPolicy: null,
    effectivePolicy: null,
    providerId: null,
    providerRevision: null,
    credentialRevision: null,
  };
  let enforced = null;
  let audit = null;
  let journeyFailure = null;
  try {
    state.originalPolicy = await readPolicy(execute, input);
    requirePolicyDestination(
      state.originalPolicy, input.provider.host, input.provider.port, false);
    const key = await readFile(0, 'utf8');
    if (!key.length) throw new Error('Pipe exactly one provider key on standard input.');

    const add = parseJson(
      await execute(buildPlatformCommands(input)[0]), 'platform-add-provider');
    state.providerId = add.providerId;
    state.providerRevision = add.revision;
    if (!nonEmpty(state.providerId, 128) || !positiveInteger(state.providerRevision)) {
      throw new Error('The platform provider creation result is malformed.');
    }
    const commands = buildPlatformCommands(input, state.providerId);
    const keyCommand = {
      ...commands[1],
      args: commands[1].args.map(arg =>
        arg === '<provider-revision>' ? String(state.providerRevision) : arg),
    };
    await execute(keyCommand, key);
    const credential = parseJson(await execute(commands[2]), commands[2].id);
    state.credentialRevision = credential.credentialRevision;
    if (credential.state !== 'enabled'
      || credential.providerRevision !== state.providerRevision
      || !positiveInteger(state.credentialRevision)) {
      throw new Error('The platform credential did not become enabled at the expected revision.');
    }
    const provider = restBody(await execute(commands[4]), commands[4].id);
    if (provider.state !== 'Available' || provider.id !== state.providerId) {
      throw new Error('The platform provider did not become Available.');
    }

    const expectedRequest = {
      providerId: state.providerId,
      providerRevision: state.providerRevision,
      host: input.provider.host,
      port: input.provider.port,
    };
    const deadline = Date.now() + POLL_TIMEOUT_MS;
    let pendingRequest = null;
    while (Date.now() < deadline && pendingRequest === null) {
      const listCommand = buildApprovalCommands(
        input, state.providerId, state.providerRevision, '<provider-request-id>')[0];
      const list = parseJson(await execute(listCommand), listCommand.id);
      try {
        pendingRequest = findProviderRequest(list, expectedRequest);
      } catch {
        if (list.nextCursor !== null) {
          throw new Error('The new provider request was not on the first full request page.');
        }
        await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
      }
    }
    if (pendingRequest === null) {
      throw new Error('The provider host request was not delivered before the case timeout.');
    }
    expectedRequest.requestId = pendingRequest.requestId;
    const approval = parseJson(await execute(
      buildApprovalCommands(
        input, state.providerId, state.providerRevision, expectedRequest.requestId)[1],
    ), 'approve-provider-request');
    if (!['accepted', 'enforced'].includes(approval.approvalStatus)) {
      throw new Error(`The host approval is ${approval.approvalStatus ?? 'unknown'}, not accepted.`);
    }
    state.effectivePolicy = await readPolicy(execute, input);
    if (state.effectivePolicy.revision !== approval.policyRevision) {
      throw new Error('The accepted approval and current Policy revisions differ.');
    }
    requirePolicyDestination(
      state.effectivePolicy, input.provider.host, input.provider.port, true);
    enforced = await pollRequest(execute, input, expectedRequest);
    if (state.effectivePolicy.revision !== enforced.policyRevision) {
      throw new Error('The enforced request and effective Policy revisions differ.');
    }
    audit = await readApprovalAudit(
      execute, input, state.effectivePolicy, expectedRequest.requestId);

    const settings = parseJson(await execute(commands[3]), commands[3].id);
    parseJson(await execute({
      id: 'activate-platform-provider',
      args: [
        'platform', 'byok', 'activate', state.providerId,
        '--expected-revision', String(state.providerRevision),
        '--expected-settings-revision', String(settings.settingsRevision),
        ...targetArgs(input),
      ],
    }), 'activate-platform-provider');
    await runCompletionTurn(input.turn, outputPath, env, 'platform-turn');
  } catch (error) {
    journeyFailure = error.message;
  }
  const cleanup = await cleanupPlatformJourney(execute, input, outputPath, state);
  return {
    provider: state.providerId
      ? { providerId: state.providerId, providerRevision: state.providerRevision }
      : null,
    enforced,
    audit: audit ? {
      decisionId: audit.decisionId,
      sequence: audit.sequence,
      policyRevision: audit.decision.policyRevision,
      outcome: audit.decision.outcome,
      approvalState: audit.decision.approvalState,
    } : null,
    turn: journeyFailure ? 'failed' : 'passed',
    cleanup,
    failure: journeyFailure,
  };
}

async function runProjectJourney(execute, input, outputPath, env) {
  const state = {
    originalPolicy: await readPolicy(execute, input),
    effectivePolicy: null,
    denied: null,
  };
  let noSend = null;
  let enforced = null;
  let audit = null;
  let journeyFailure = null;
  let retry = 'not-started';
  try {
    requirePolicyDestination(
      state.originalPolicy, input.provider.host, input.provider.port, false);
    const providerUrl = `/api/v1/projects/${input.provider.projectId}/byok-providers/${input.provider.providerId}`;
    const provider = restBody(await execute(restCommand(
      input, 'read-project-provider', 'GET', providerUrl, 'projects.admin',
      ['--project-id', input.provider.projectId],
    )), 'read-project-provider');
    requireAvailableProvider(provider, input.provider);

    const expectedRequest = {
      requestId: input.provider.requestId,
      providerId: input.provider.providerId,
      providerRevision: input.provider.providerRevision,
      host: input.provider.host,
      port: input.provider.port,
    };
    const requestPage = parseJson(await execute(
      buildApprovalCommands(input, input.provider.providerId, input.provider.providerRevision,
        input.provider.requestId)[0],
    ), 'list-provider-requests');
    const request = findProviderRequest(requestPage, expectedRequest);
    if (request.approvalStatus !== 'pending') {
      throw new Error('The project provider host is already approved; this case requires a pending host.');
    }

    state.denied = await dispatchDeniedTurn(execute, input);
    noSend = await observeNoSend(execute, input);
    const approval = parseJson(await execute(
      buildApprovalCommands(input, input.provider.providerId, input.provider.providerRevision,
        input.provider.requestId)[1],
    ), 'approve-provider-request');
    if (!['accepted', 'enforced'].includes(approval.approvalStatus)) {
      throw new Error(`The host approval is ${approval.approvalStatus ?? 'unknown'}, not accepted.`);
    }
    state.effectivePolicy = await readPolicy(execute, input);
    if (state.effectivePolicy.revision !== approval.policyRevision) {
      throw new Error('The accepted approval and current Policy revisions differ.');
    }
    requirePolicyDestination(
      state.effectivePolicy, input.provider.host, input.provider.port, true);
    enforced = await pollRequest(execute, input, expectedRequest);
    if (state.effectivePolicy.revision !== enforced.policyRevision) {
      throw new Error('The enforced request and effective Policy revisions differ.');
    }
    audit = await readApprovalAudit(
      execute, input, state.effectivePolicy, input.provider.requestId);
    await runCompletionTurn(input.retryTurn, outputPath, env, 'retry-turn');
    retry = 'passed';
  } catch (error) {
    journeyFailure = error.message;
    retry = 'failed';
  }

  const cleanupFailures = [];
  if (state.denied) {
    const denialCleanup = await cleanupDeniedRun(execute, state.denied);
    if (denialCleanup.failure) cleanupFailures.push(denialCleanup.failure);
  }
  if (state.effectivePolicy) {
    try {
      const current = await readPolicy(execute, input);
      if (current.revision !== state.effectivePolicy.revision
        || current.contentSha256 !== state.effectivePolicy.contentSha256) {
        throw new Error('The approved Policy changed before owned cleanup.');
      }
      await applyOriginalPolicy(
        execute, input, outputPath, state.originalPolicy, current.revision);
      const restored = await readPolicy(execute, input);
      requirePolicyDestination(
        restored, input.provider.host, input.provider.port, false);
    } catch (error) {
      cleanupFailures.push(error.message);
    }
  }
  const cleanup = {
    status: cleanupFailures.length === 0 ? 'passed' : 'failed',
    failure: cleanupFailures.length === 0 ? null : cleanupFailures.join(' '),
  };
  return {
    provider: {
      providerId: input.provider.providerId,
      providerRevision: input.provider.providerRevision,
    },
    denial: noSend ? {
      stage: input.denial.stage,
      reasonCode: input.denial.reasonCode,
      dispatchId: noSend.dispatchId,
      ownerDecisionReceiptId: noSend.denial.ownerDecision?.receiptId,
      nativeNoSendReceiptId: noSend.noSend.nativeNoSend?.receiptId,
    } : null,
    enforced,
    audit: audit ? {
      decisionId: audit.decisionId,
      sequence: audit.sequence,
      policyRevision: audit.decision.policyRevision,
      outcome: audit.decision.outcome,
      approvalState: audit.decision.approvalState,
    } : null,
    retry,
    cleanup,
    failure: journeyFailure,
  };
}

export async function runCase(options, env = process.env, dependencies = {}) {
  const input = validateInput(JSON.parse(await readFile(path.resolve(options.inputPath), 'utf8')));
  const cliPath = resolveCliPath(env.AGENTWEAVER_CLI_PATH);
  const apphost = await stat(cliPath).catch(() => null);
  if (!apphost?.isFile()) throw new Error('The configured native apphost is not a file.');
  if (await fileSha256(cliPath) !== input.apphostSha256.toLowerCase()) {
    throw new Error('The configured apphost does not match the approved case hash.');
  }
  const scriptHash = await fileSha256(CASE_SCRIPT_PATH);
  const outputPath = await requireNewDirectory(options.outputPath);
  if (options.dryRun) {
    console.log(JSON.stringify({
      status: 'validated-not-run',
      caseId: input.caseId,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      apphost: path.basename(cliPath),
      apphostSha256: input.apphostSha256.toLowerCase(),
      scriptSha256: scriptHash,
      network: 'not-used',
      evidence: 'not-created',
      preflightCommands: buildPreflightCommands(input).map(command => command.id),
    }));
    return 0;
  }

  await mkdir(outputPath, { recursive: false, mode: 0o700 });
  const commandsPath = path.join(outputPath, 'commands.jsonl');
  const resultPath = path.join(outputPath, 'result.json');
  const commandHandle = await open(commandsPath, 'wx', 0o600);
  await commandHandle.close();
  const resultHandle = await open(resultPath, 'wx', 0o600);
  await resultHandle.writeFile('{"status":"incomplete"}\n', 'utf8');
  const runId = randomUUID();
  const startedAt = new Date().toISOString();
  let commandCount = 0;
  let journey = null;
  let status = 'failed';
  let failure = null;
  const runner = dependencies.runCommand ?? runCommand;

  async function execute(command, stdin) {
    const record = runner(cliPath, command.args, env, { stdin, timeoutMs: command.timeoutMs });
    await appendRedactedJsonLine(commandsPath, {
      caseId: input.caseId,
      runId,
      stepId: command.id,
      executable: path.basename(cliPath),
      startedAt: record.startedAt,
      completedAt: record.completedAt,
      durationMs: record.durationMs,
      exitCode: record.exitCode,
      timedOut: record.timedOut,
    });
    commandCount += 1;
    return record;
  }

  try {
    for (const command of buildPreflightCommands(input)) {
      const record = await execute(command);
      if (command.id === 'version') {
        if (!record.stdout.trim()) throw new Error('The apphost did not report its version.');
      } else if (command.id === 'api-operations') {
        const operations = parseJson(record, command.id);
        if (REQUIRED_OPERATIONS.some(operation =>
          !operations.some(item => item?.operationId === operation))) {
          throw new Error('The Gateway does not expose every operation required by this journey.');
        }
      } else if (command.id === 'auth-status-admin') {
        const auth = parseJson(record, command.id);
        if (auth.isSignedIn !== true
          || auth.actorId !== input.expectedActorId
          || auth.tenantId !== input.target.tenantId
          || auth.projectId != null
          || auth.runId != null) {
          throw new Error('Sign in with the expected unbound Platform administrator identity.');
        }
      } else if (command.id === 'rest-authorization-context') {
        const context = restBody(record, command.id);
        if (context.actorId !== input.expectedActorId
          || context.tenantId !== input.target.tenantId
          || context.boundProjectId != null
          || context.boundRunId != null) {
          throw new Error('The authorization context is not the expected unbound administrator.');
        }
      }
    }
    journey = input.caseId === 'runtime-platform-provider-egress'
      ? await runPlatformJourney(execute, input, outputPath, env)
      : await runProjectJourney(execute, input, outputPath, env);
    status = journey.cleanup.status === 'passed' && journey.failure == null
      ? 'passed'
      : 'failed';
    failure = journey.failure ?? journey.cleanup.failure;
  } catch (error) {
    failure = error.message;
  }

  const result = {
    schemaVersion: 1,
    caseId: input.caseId,
    runId,
    status,
    startedAt,
    completedAt: new Date().toISOString(),
    sourceCommit: input.sourceCommit,
    targetCommit: input.targetCommit,
    target: {
      approvedNonProduction: true,
      gatewayOrigin: input.target.gatewayUrl,
      tenantId: input.target.tenantId,
      actorId: input.expectedActorId,
    },
    apphost: {
      name: path.basename(cliPath),
      sha256: input.apphostSha256.toLowerCase(),
    },
    script: {
      name: path.basename(CASE_SCRIPT_PATH),
      sha256: scriptHash,
    },
    operationsRequired: REQUIRED_OPERATIONS,
    commands: commandCount,
    journey,
    failure,
  };
  await persist(resultHandle, result);
  await resultHandle.close();
  console.log(JSON.stringify({ status, caseId: input.caseId, runId, evidence: outputPath, failure }));
  return status === 'passed' ? 0 : 1;
}

async function main() {
  try {
    const options = parseArgs(process.argv.slice(2));
    if (options.help) {
      console.log('Use --input <case.json> --output <new-directory> [--dry-run].');
      return 0;
    }
    return await runCase(options);
  } catch (error) {
    console.error(error.message);
    return 2;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  process.exitCode = await main();
}
