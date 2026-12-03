#!/usr/bin/env node
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, open, readFile, stat } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { appendRedactedJsonLine, serializeRedactedJsonLine } from '../../harness-shared/safe-jsonl.mjs';
import { TURN_READ_OPERATION } from './turn-digest.mjs';
import { validateCompletedDispatch, validateRunUsage } from './task-model-completion.mjs';

const CASE_ID = 'full-flow-delivery';
const MAX_OUTPUT = 8 * 1024 * 1024;
const COMMAND_TIMEOUT_MS = 60_000;
const DISPATCH_TIMEOUT_MS = 10 * 60_000;
const POLL_INTERVAL_MS = 1_000;
const POLL_TIMEOUT_MS = 120_000;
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
const REQUIRED_OPERATIONS = [
  'getAuthorizationContext', 'getRunSelection', 'getProjectCastingProposal', 'exportProjectCasting',
  'getProject', 'readProjectBacklog', 'readDecisions', 'readExecutionPlan',
  'formulateCastingProposal', 'confirmProjectCastingProposal',
  'proposeOutcomeSpec', 'generateProjectWorkflow',
  'readProjectWorkflowGenerationJob', 'readProjectWorkflowGenerationResult',
  'selectWorkflow', 'captureBacklogTask',
  'generateProjectWorkPlan', 'readProjectWorkPlanGenerationJob',
  'readProjectWorkPlanGenerationResult', 'readSessionTurnContent',
  'proposeWorkPlan', 'answerGate', 'setProjectBacklogTaskState',
  'claimBacklogTask', 'dispatchCoordinatorExecution', 'readRunUsage',
  'cancelProjectRun', 'readRunStatus', 'listProjectCastingProposals',
  'rejectProjectCastingProposal', 'updateProject',
];
const USAGE = 'Use --input <case.json> --output <new-evidence-directory> [--dry-run].';

class BlockedCaseError extends Error {}

function exactKeys(value, expected) {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
    && Object.keys(value).length === expected.length
    && expected.every(key => Object.hasOwn(value, key));
}

function nonEmpty(value, maximum = 512) {
  return typeof value === 'string' && value.trim().length > 0 && value.length <= maximum;
}

function isHash(value) {
  return typeof value === 'string' && /^[a-f0-9]{64}$/i.test(value);
}

function normalizeHash(value) {
  return typeof value === 'string' ? value.toLowerCase() : value;
}

function sameHash(left, right) {
  return isHash(left) && normalizeHash(left) === normalizeHash(right);
}

function isUuid(value) {
  return typeof value === 'string'
    && /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i.test(value);
}

function validateUrl(value, name, originOnly) {
  let url;
  try {
    url = new URL(value);
  } catch {
    throw new Error(`The ${name} must be an absolute HTTPS URL.`);
  }
  const localHttp = url.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if ((!localHttp && url.protocol !== 'https:') || url.username || url.password || url.search || url.hash
    || (originOnly && url.pathname !== '/')) {
    throw new Error(`The ${name} has an unsupported URL shape.`);
  }
  return originOnly ? url.origin : value;
}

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
      || options[option] !== undefined) throw new Error(USAGE);
    options[option] = argv[++index];
  }
  if (!options['--help'] && (!options['--input'] || !options['--output'])) throw new Error(USAGE);
  return {
    help: options['--help'] === true,
    dryRun: options['--dry-run'] === true,
    inputPath: options['--input'],
    outputPath: options['--output'],
  };
}

export function validateInput(value) {
  if (!exactKeys(value, [
    'caseId', 'sourceCommit', 'targetCommit', 'apphostSha256',
    'approvedNonProduction', 'approvedDisposableProjectId', 'expectedActorId',
    'expectedSelection', 'casting', 'outcome', 'workflowPrompt',
    'expectedTask', 'target',
  ])
    || value.caseId !== CASE_ID
    || !/^[a-f0-9]{40}$/i.test(value.sourceCommit ?? '')
    || !/^[a-f0-9]{40}$/i.test(value.targetCommit ?? '')
    || !isHash(value.apphostSha256)
    || value.approvedNonProduction !== true
    || !nonEmpty(value.approvedDisposableProjectId)
    || !nonEmpty(value.expectedActorId)
    || !exactKeys(value.expectedSelection, [
      'projectConfigurationRevision', 'modelSelectionReference', 'modelId', 'runLimits',
    ])
    || !Number.isSafeInteger(value.expectedSelection.projectConfigurationRevision)
    || value.expectedSelection.projectConfigurationRevision < 1
    || !nonEmpty(value.expectedSelection.modelSelectionReference)
    || !nonEmpty(value.expectedSelection.modelId)
    || !exactKeys(value.expectedSelection.runLimits, [
      'maxModelTurns', 'maxToolCalls', 'maxChildren', 'maxConcurrentChildren',
      'maxWallTimeSeconds', 'maxPromptTokens',
    ])
    || !Object.values(value.expectedSelection.runLimits).every(Number.isSafeInteger)
    || value.expectedSelection.runLimits.maxModelTurns < 1
    || value.expectedSelection.runLimits.maxToolCalls < 0
    || value.expectedSelection.runLimits.maxChildren < 1
    || value.expectedSelection.runLimits.maxConcurrentChildren < 1
    || value.expectedSelection.runLimits.maxConcurrentChildren
      > value.expectedSelection.runLimits.maxChildren
    || value.expectedSelection.runLimits.maxWallTimeSeconds < 1
    || value.expectedSelection.runLimits.maxPromptTokens < 1024
    || !exactKeys(value.casting, [
      'prompt', 'goal', 'teamSize', 'intent', 'preferredRoleIds', 'universe',
    ])
    || !nonEmpty(value.casting.prompt, 16000)
    || !nonEmpty(value.casting.goal, 4000)
    || !Number.isSafeInteger(value.casting.teamSize)
    || value.casting.teamSize < 2
    || value.casting.teamSize > 10
    || !['augment', 'recast'].includes(value.casting.intent)
    || !Array.isArray(value.casting.preferredRoleIds)
    || !value.casting.preferredRoleIds.every(item => nonEmpty(item))
    || !(value.casting.universe === null || nonEmpty(value.casting.universe))
    || !exactKeys(value.outcome, [
      'goal', 'desiredOutcome', 'scope', 'assumptions', 'clarifyingQuestions',
    ])
    || !nonEmpty(value.outcome.goal, 4096)
    || !nonEmpty(value.outcome.desiredOutcome, 4096)
    || !nonEmpty(value.outcome.scope, 4096)
    || !nonEmpty(value.outcome.assumptions, 4096)
    || !Array.isArray(value.outcome.clarifyingQuestions)
    || !value.outcome.clarifyingQuestions.every(item => nonEmpty(item, 2048))
    || !nonEmpty(value.workflowPrompt, 16000)
    || !exactKeys(value.expectedTask, ['taskId', 'title', 'description'])
    || !nonEmpty(value.expectedTask.taskId)
    || !nonEmpty(value.expectedTask.title)
    || !nonEmpty(value.expectedTask.description, 8192)
    || !exactKeys(value.target, TARGET_KEYS)
    || TARGET_KEYS.some(key => !nonEmpty(value.target[key]))
    || value.approvedDisposableProjectId !== value.target.projectId) {
    throw new Error('The case input does not match the full-flow-delivery schema.');
  }
  return {
    ...value,
    sourceCommit: value.sourceCommit.toLowerCase(),
    targetCommit: value.targetCommit.toLowerCase(),
    apphostSha256: value.apphostSha256.toLowerCase(),
    expectedSelection: {
      ...value.expectedSelection,
      runLimits: { ...value.expectedSelection.runLimits },
    },
    casting: {
      ...value.casting,
      preferredRoleIds: [...value.casting.preferredRoleIds],
    },
    outcome: {
      ...value.outcome,
      clarifyingQuestions: [...value.outcome.clarifyingQuestions],
    },
    expectedTask: { ...value.expectedTask },
    target: {
      ...value.target,
      gatewayUrl: validateUrl(value.target.gatewayUrl, 'Gateway URL', true),
      brokerIssuer: validateUrl(value.target.brokerIssuer, 'Broker issuer', false),
    },
  };
}

export function resolveCliPath(value, platform = process.platform) {
  const expectedName = platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';
  if (typeof value !== 'string' || !path.isAbsolute(value)
    || path.basename(value).toLowerCase() !== expectedName) {
    throw new Error(`Set AGENTWEAVER_CLI_PATH to the absolute path of the approved native ${expectedName} apphost.`);
  }
  return path.resolve(value);
}

function targetArgs(input) {
  return [
    '--gateway-url', input.target.gatewayUrl,
    '--broker-issuer', input.target.brokerIssuer,
    '--client-id', input.target.clientId,
    '--api-audience', input.target.apiAudience,
    '--tenant-id', input.target.tenantId,
  ];
}

function runScope(input) {
  return [
    '--scope', 'projects.orchestrator',
    '--project-id', input.target.projectId,
    '--run-id', input.target.runId,
  ];
}

function projectScope() {
  return ['--scope', 'projects.admin'];
}

function cancellationScope() {
  return ['--scope', 'projects.orchestrator'];
}

function childEnvironment(env) {
  const result = { ...env };
  for (const key of Object.keys(result)) {
    if (TARGET_ENV.includes(key.toUpperCase()) || key.toUpperCase() === 'AGENTWEAVER_CLI_PATH') {
      delete result[key];
    }
  }
  return result;
}

function runCommand(cliPath, args, env, timeoutMs = COMMAND_TIMEOUT_MS) {
  const startedAt = new Date();
  const result = spawnSync(cliPath, args, {
    shell: false,
    windowsHide: true,
    encoding: 'utf8',
    timeout: timeoutMs,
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

function requireSuccess(record, step) {
  if (record.error || record.exitCode !== 0 || record.signal || record.timedOut) {
    throw new Error(`${step} did not complete successfully.`);
  }
}

function parseJson(text, step) {
  try {
    return JSON.parse(text);
  } catch {
    throw new Error(`${step} did not return valid JSON.`);
  }
}

function apiBody(record, step, statuses = [200]) {
  requireSuccess(record, step);
  const response = parseJson(record.stdout, step);
  if (!statuses.includes(response?.status) || response.body === undefined || response.body === null) {
    throw new Error(`${step} returned an unexpected HTTP result.`);
  }
  return response.body;
}

export function inspectModelPlan(text, workflow) {
  let reply;
  try {
    reply = JSON.parse(text);
  } catch {
    throw new Error('The exact model reply is not a JSON work plan.');
  }
  if (!reply || !nonEmpty(reply.id) || !Array.isArray(reply.items) || reply.items.length < 1) {
    throw new Error('The exact model reply does not contain a work plan and at least one item.');
  }
  const steps = Array.isArray(workflow?.steps) ? workflow.steps : [];
  const stepsById = new Map(steps.map(step => [step.id, step]));
  if (stepsById.size !== steps.length) {
    throw new Error('The confirmed workflow contains duplicate step IDs.');
  }
  if (steps.some(step =>
    step.mode !== 'open' || step.fixedWork != null || step.platformGate != null
      || step.buildTestCommand != null)) {
    throw new Error('The confirmed workflow contains a non-model step.');
  }
  for (const item of reply.items) {
    const serialized = JSON.stringify(item).toLowerCase();
    const step = stepsById.get(item.workflowStepId);
    if (!nonEmpty(item.id) || !nonEmpty(item.workflowStepId)
      || !nonEmpty(item.title) || !nonEmpty(item.task)
      || step === undefined
      || step.mode !== 'open'
      || step.fixedWork !== null && step.fixedWork !== undefined
      || step.platformGate !== null && step.platformGate !== undefined
      || step.buildTestCommand !== null && step.buildTestCommand !== undefined
      || !Array.isArray(step.allowedRoles) || !step.allowedRoles.includes(item.roleId)
      || !Array.isArray(step.allowedPhases) || !step.allowedPhases.includes(item.phase)
      || /\b(command|tool|write)\b/.test(serialized)) {
      throw new Error('The exact model reply contains an invalid or prohibited plan item.');
    }
  }
  return reply;
}

function isDeepEqualPlan(reply, durablePlan) {
  const { denyAllTools, textOnlyGenerationJobId, ...rest } = durablePlan ?? {};
  return denyAllTools === true
    && isUuid(textOnlyGenerationJobId)
    && isDeepStrictEqual(reply, rest);
}

function invoke(input, operationId, {
  projectScope: isProjectScope = false,
  cancellationScope: isCancellationScope = false,
  pathValues = {},
  query = [],
  headers = [],
  body,
  extra = [],
  timeoutMs,
} = {}) {
  const args = ['api', 'invoke', operationId, ...targetArgs(input)];
  for (const [name, value] of Object.entries(pathValues)) args.push('--path', `${name}=${value}`);
  for (const [name, value] of query) args.push('--query', `${name}=${value}`);
  for (const [name, value] of headers) args.push('--header', `${name}=${value}`);
  args.push(...(isCancellationScope
    ? cancellationScope()
    : isProjectScope ? projectScope() : runScope(input)));
  if (body !== undefined) args.push('--body', JSON.stringify(body));
  args.push(...extra);
  return { args, timeoutMs };
}

function requireProjectContext(context, input) {
  if (context?.contractVersion !== 1
    || context.actorId !== input.expectedActorId
    || context.tenantId !== input.target.tenantId
    || !Array.isArray(context.effectiveAuthority)) {
    throw new Error('The authorization context does not match the expected actor and tenant.');
  }
}

function requireCancellationContext(context, input) {
  const authority = context?.effectiveAuthority ?? [];
  const hasCancelPermission = authority.some(grant =>
    ((grant?.resourceType === 'project' && grant.resourceId === input.target.projectId)
      || (grant?.resourceType === 'tenant' && grant.resourceId === input.target.tenantId))
    && Array.isArray(grant.permissions)
    && grant.permissions.some(permission =>
      permission?.permission === 'cancelRun'
      && Number.isSafeInteger(permission.roleRevision)
      && permission.roleRevision > 0));
  if (context?.contractVersion !== 1
    || context.actorId !== input.expectedActorId
    || context.tenantId !== input.target.tenantId
    || context.boundProjectId !== null
    || context.boundRunId !== null
    || !Array.isArray(context.effectiveAuthority)
    || !hasCancelPermission) {
    throw new BlockedCaseError(
      'The unbound projects.orchestrator cancellation identity does not match the expected actor and tenant.');
  }
}

function requireAdminProjectContext(context, project, input) {
  const authority = context?.effectiveAuthority ?? [];
  const hasProjectWrite = authority.some(grant =>
    grant?.resourceType === 'project'
    && grant.resourceId === input.target.projectId
    && Array.isArray(grant.permissions)
    && grant.permissions.some(item => item?.permission === 'writeProjects'));
  const ownsProject = project?.effectiveRoles?.some(role =>
    role?.resourceType === 'project'
    && role.resourceId === input.target.projectId
    && role.role === 'owner');
  if (context?.contractVersion !== 1
    || context.actorId !== input.expectedActorId
    || context.tenantId !== input.target.tenantId
    || context.boundProjectId !== null
    || context.boundRunId !== null
    || project?.projectId !== input.target.projectId
    || project.state !== 'active'
    || !hasProjectWrite
    || !ownsProject) {
    throw new BlockedCaseError(
      'The projects.admin identity does not own the exact active disposable project.');
  }
}

function requireCasting(proposal, input) {
  if (!isUuid(proposal?.proposalId)
    || proposal.projectId !== input.target.projectId
    || !Number.isSafeInteger(proposal.confirmedConfigurationRevision)
    || proposal.confirmedConfigurationRevision < 1
    || !Number.isSafeInteger(proposal.draftRevision)
    || proposal.draftRevision < 1
    || proposal.state !== 'confirmed') {
    throw new Error('The saved casting proposal does not match the confirmed case candidate.');
  }
}

function requireSelection(selection, input) {
  const expected = input.expectedSelection;
  const binding = selection?.modelSelection?.modelBindingPin;
  if (selection.projectId !== input.target.projectId
    || selection.runId !== input.target.runId
    || selection.projectConfigurationRevision !== expected.projectConfigurationRevision
    || selection.modelSelection?.reference !== expected.modelSelectionReference
    || selection.modelSelection?.sourceMode !== 'byok'
    || binding?.sourceMode !== 'byok'
    || binding?.modelSelectionReference !== expected.modelSelectionReference
    || binding?.modelId !== expected.modelId
    || Object.entries(expected.runLimits).some(([key, value]) => selection.runLimits?.[key] !== value)) {
    throw new Error('The accepted selection does not match the full-flow case.');
  }
}

function requireExecutionPlan(plan, input, workflow, workPlan) {
  if (plan?.session?.projectId !== input.target.projectId
    || plan.session.runId !== input.target.runId
    || plan.session.sessionId !== input.target.sessionId
    || plan.workPlan?.workflow?.definition?.id !== workflow.workflowDefinition.id
    || plan.workPlan.workflow.definition.revision !== workflow.workflowDefinition.revision
    || plan.workPlan.plan.id !== workPlan.id
    || plan.workPlan.plan.workflowId !== workflow.workflowDefinition.id
    || plan.workPlan.plan.definitionRevision !== workflow.workflowDefinition.revision
    || plan.decisionStateVersion < 1
    || !Number.isSafeInteger(plan.executionFence)
    || plan.executionFence < 1) {
    throw new Error('The saved execution plan does not match the confirmed workflow and task plan.');
  }
}

function requireTask(graph, input, expectedRevision = null, expectedState = 'backlog') {
  const tasks = graph?.tasks?.filter(task => task.reference?.taskId === input.expectedTask.taskId);
  if (graph?.projectId !== input.target.projectId || tasks?.length !== 1) {
    throw new Error('The exact backlog task was not found in the case project.');
  }
  const task = tasks[0];
  if ((expectedRevision !== null && task.revision !== expectedRevision)
    || task.title !== input.expectedTask.title
    || task.description !== input.expectedTask.description
    || task.state !== expectedState
    || task.lifecycle !== 'open'
    || task.isArchived !== false) {
    throw new Error('The backlog task does not match the exact confirmed task.');
  }
  return task;
}

export async function pollExactCompletion(read, sleep, clock, {
  timeoutMs = POLL_TIMEOUT_MS,
  intervalMs = POLL_INTERVAL_MS,
} = {}) {
  const deadline = clock() + timeoutMs;
  do {
    const response = await read();
    if (response?.status === 200) return response.body;
    if (response?.status !== 404
      || response.exitCode !== undefined && ![0, 1].includes(response.exitCode)) {
      throw new Error('The exact completion readback failed.');
    }
    if (clock() > deadline) break;
    await sleep(intervalMs);
  } while (clock() <= deadline);
  throw new Error('The exact model completion did not become available.');
}

export async function runCase(options, env = process.env, dependencies = {}) {
  const cliPath = resolveCliPath(env.AGENTWEAVER_CLI_PATH);
  const input = validateInput(await readJsonInput(options.inputPath));
  const outputPath = await requireNewOutputDirectory(options.outputPath);
  const apphost = await stat(cliPath).catch(() => null);
  if (!apphost?.isFile()) throw new Error('The configured native apphost does not exist as a file.');
  const apphostHash = createHash('sha256').update(await readFile(cliPath)).digest('hex');
  if (apphostHash !== input.apphostSha256) {
    throw new Error('The configured apphost hash does not match the approved case input.');
  }
  const runner = dependencies.runCommand ?? runCommand;
  const sleep = dependencies.sleep
    ?? (delay => new Promise(resolve => setTimeout(resolve, delay)));
  const clock = dependencies.clock ?? Date.now;
  if (options.dryRun) return { exitCode: 0, status: 'validated-not-run', result: null, outputPath };

  const records = [];
  let stepIndex = 0;
  const execute = async (step, args, { expected = [200], timeoutMs, json = true } = {}) => {
    const record = runner(cliPath, args, env, timeoutMs ?? COMMAND_TIMEOUT_MS);
    records.push({ step, index: ++stepIndex, record });
    return json ? apiBody(record, step, expected) : record;
  };
  const executeUncertain = async (
    step, args, expected = [200], recover = null, timeoutMs = COMMAND_TIMEOUT_MS) => {
    let last;
    for (let attempt = 0; attempt < 2; attempt += 1) {
      last = runner(cliPath, args, env, timeoutMs);
      records.push({ step: `${step}-${attempt + 1}`, index: ++stepIndex, record: last });
      if (last.error || last.timedOut || last.signal || last.exitCode !== 0) continue;
      const response = parseJson(last.stdout, step);
      if (expected.includes(response?.status) && response.body != null) return response.body;
      continue;
    }
    if (recover) {
      const recovered = await recover();
      if (recovered !== undefined) return recovered;
    }
    throw new Error(`${step} lost its response after exact replay.`);
  };

  let status = 'failed';
  let blocked = false;
  let failure = null;
  let mutationsStarted = false;
  let result = null;
  let ownedCastingProposalId = null;
  let cleanup = { status: 'not-started', run: null, proposals: 0, projectState: null };
  await mkdir(outputPath, { recursive: false, mode: 0o700 });
  const commandsPath = path.join(outputPath, 'commands.jsonl');
  const resultFile = await open(path.join(outputPath, 'result.json'), 'wx', 0o600);
  try {
    const version = await execute('version', ['--version'], { json: false });
    requireSuccess(version, 'version');
    const help = await execute('help', ['--help'], { json: false });
    requireSuccess(help, 'help');
    const operationsBody = await execute('api-operations', ['api', 'operations', ...targetArgs(input)], {
      expected: [0],
      json: false,
    });
    const operations = parseJson(operationsBody.stdout, 'api operations');
    const operationIds = new Set(operations.map(operation => operation.operationId));
    const missing = REQUIRED_OPERATIONS.filter(operation => !operationIds.has(operation));
    if (missing.length) {
      throw new BlockedCaseError(`The apphost is missing required operations: ${missing.join(', ')}.`);
    }
    const runAuth = await execute('auth-status-run', [
      'auth', 'status', ...targetArgs(input), ...runScope(input),
    ], { expected: [0], json: false });
    const projectAuth = await execute('auth-status-project-writer', [
      'auth', 'status', ...targetArgs(input), ...projectScope(),
    ], { expected: [0], json: false });
    const cancellationAuth = await execute('auth-status-cancellation', [
      'auth', 'status', ...targetArgs(input), ...cancellationScope(),
    ], { expected: [0], json: false });
    for (const [name, raw, bound] of [
      ['run auth', runAuth.stdout, true],
      ['project auth', projectAuth.stdout, false],
      ['cancellation auth', cancellationAuth.stdout, false],
    ]) {
      const auth = parseJson(raw, name);
      if (auth?.isSignedIn !== true || auth.tenantId !== input.target.tenantId
        || (bound
          ? auth.projectId !== input.target.projectId || auth.runId !== input.target.runId
          : auth.projectId !== null || auth.runId !== null)) {
        throw new BlockedCaseError(`The ${name} is missing or does not match the selected target.`);
      }
    }

    const contextCall = invoke(input, 'getAuthorizationContext');
    const context = await execute('authorization-context', contextCall.args);
    requireProjectContext(context, input);
    const adminContextCall = invoke(input, 'getAuthorizationContext', { projectScope: true });
    const adminContext = await execute('project-authorization-context', adminContextCall.args);
    const cancellationContextCall = invoke(input, 'getAuthorizationContext', {
      cancellationScope: true,
    });
    const cancellationContext = await execute(
      'cancellation-authorization-context', cancellationContextCall.args);
    requireCancellationContext(cancellationContext, input);
    const projectCall = invoke(input, 'getProject', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId },
    });
    const ownedProject = await execute('owned-project-readback', projectCall.args);
    requireAdminProjectContext(adminContext, ownedProject, input);
    const selectionCall = invoke(input, 'getRunSelection', {
      pathValues: { projectId: input.target.projectId, runId: input.target.runId },
    });
    const selection = await execute('run-selection', selectionCall.args);
    requireSelection(selection, input);
    mutationsStarted = true;
    const castingKey = randomUUID();
    const formulateCall = invoke(input, 'formulateCastingProposal', {
      pathValues: { projectId: input.target.projectId },
      body: {
        expectedConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
        idempotencyKey: castingKey,
        prompt: input.casting.prompt,
        goal: input.casting.goal,
        teamSize: input.casting.teamSize,
        intent: input.casting.intent,
        preferredRoleIds: input.casting.preferredRoleIds,
        universe: input.casting.universe,
      },
    });
    const stagedCasting = await executeUncertain('formulate-casting', formulateCall.args);
    if (stagedCasting.projectId !== input.target.projectId
      || stagedCasting.state !== 'pending'
      || !isUuid(stagedCasting.proposalId)
      || stagedCasting.draftRevision < 1) {
      throw new Error('The casting generation did not return the exact pending proposal.');
    }
    ownedCastingProposalId = stagedCasting.proposalId.toLowerCase();
    const castingCall = invoke(input, 'getProjectCastingProposal', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId, proposalId: stagedCasting.proposalId },
    });
    const confirmCastingCall = invoke(input, 'confirmProjectCastingProposal', {
      projectScope: true,
      pathValues: {
        projectId: input.target.projectId,
        proposalId: stagedCasting.proposalId,
      },
      body: { expectedDraftRevision: stagedCasting.draftRevision },
    });
    const confirmedCasting = await executeUncertain(
      'confirm-casting', confirmCastingCall.args);
    requireCasting(confirmedCasting, input);
    const casting = await execute('casting-readback', castingCall.args);
    requireCasting(casting, input);
    const exportCall = invoke(input, 'exportProjectCasting', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId },
      query: [['revision', casting.confirmedConfigurationRevision]],
    });
    const castingExport = await execute('casting-digest-readback', exportCall.args);
    if (castingExport?.sourceProjectId !== input.target.projectId
      || !sameHash(castingExport.contentDigest, casting.contentSha256)) {
      throw new Error('The saved casting digest does not match the confirmed proposal.');
    }
    const decisionsCall = invoke(input, 'readDecisions', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
      },
    });
    const initialDecisions = await execute('decisions-before-outcome', decisionsCall.args);
    if (initialDecisions.outcomeConfirmed !== false || initialDecisions.pendingGate !== null) {
      throw new Error('The coordinator is not ready for the exact outcome proposal.');
    }
    const outcome = await executeUncertain(
      'propose-outcome',
      invoke(input, 'proposeOutcomeSpec', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
        },
        body: {
          expectedStateVersion: initialDecisions.stateVersion,
          idempotencyKey: randomUUID(),
          requestId: `full-flow-outcome-${randomUUID()}`,
          specification: {
            id: `full-flow-outcome-${randomUUID()}`,
            ...input.outcome,
          },
        },
      }).args);
    if (outcome.pendingGate?.kind !== 'outcomeConfirmation') {
      throw new Error('The exact outcome was not saved for confirmation.');
    }
    const outcomeConfirmed = await executeUncertain(
      'confirm-outcome',
      invoke(input, 'answerGate', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
          requestId: outcome.pendingGate.requestId,
        },
        body: {
          expectedStateVersion: outcome.stateVersion,
          idempotencyKey: randomUUID(),
          choiceId: 'approve',
          freeformAnswer: null,
        },
      }).args);
    if (outcomeConfirmed.outcomeConfirmed !== true
      || outcomeConfirmed.pendingGate !== null) {
      throw new Error('The exact outcome was not confirmed.');
    }

    const workflowKey = randomUUID();
    const workflowJob = await executeUncertain(
      'generate-workflow',
      invoke(input, 'generateProjectWorkflow', {
        pathValues: { projectId: input.target.projectId },
        headers: [['Idempotency-Key', workflowKey]],
        body: {
          runId: input.target.runId,
          sessionId: input.target.sessionId,
          expectedDecisionStateVersion: outcomeConfirmed.stateVersion,
          prompt: input.workflowPrompt,
        },
      }).args,
      [202]);
    if (!isUuid(workflowJob.jobId)
      || workflowJob.projectId !== input.target.projectId
      || workflowJob.runId !== input.target.runId
      || workflowJob.sessionId !== input.target.sessionId) {
      throw new Error('The workflow generation job does not match the exact run.');
    }
    const workflowStatus = await execute(
      'read-workflow-generation-job',
      invoke(input, 'readProjectWorkflowGenerationJob', {
        pathValues: { projectId: input.target.projectId, jobId: workflowJob.jobId },
      }).args);
    if (workflowStatus.jobId?.toLowerCase() !== workflowJob.jobId.toLowerCase()
      || workflowStatus.projectId !== input.target.projectId) {
      throw new Error('The workflow generation status does not match the exact job.');
    }
    const generationCall = invoke(input, 'readProjectWorkflowGenerationResult', {
      pathValues: { projectId: input.target.projectId, jobId: workflowJob.jobId },
    });
    const generation = await pollExactCompletion(async () => {
      const read = runner(cliPath, generationCall.args, env, COMMAND_TIMEOUT_MS);
      records.push({
        step: 'read-workflow-generation-result',
        index: ++stepIndex,
        record: read,
      });
      if (read.error || read.timedOut || read.signal) {
        throw new Error('The exact workflow result command failed.');
      }
      const response = parseJson(read.stdout, 'workflow generation result');
      return { ...response, exitCode: read.exitCode };
    }, sleep, clock);
    if (generation.jobId?.toLowerCase() !== workflowJob.jobId.toLowerCase()
      || !isUuid(generation.artifactId)
      || !nonEmpty(generation.workflowDefinition?.id)
      || !nonEmpty(generation.workflowDefinition?.revision)
      || generation.configurationRevision !== input.expectedSelection.projectConfigurationRevision
      || !sameHash(generation.acceptedSelectionHash, generation.nativeCompletion?.acceptedSelectionHash)) {
      throw new Error('The generated workflow result does not match its exact job and selection.');
    }
    const selectedWorkflow = await executeUncertain(
      'select-generated-workflow',
      invoke(input, 'selectWorkflow', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
        },
        body: {
          expectedStateVersion: outcomeConfirmed.stateVersion,
          idempotencyKey: randomUUID(),
          requestId: `full-flow-workflow-${randomUUID()}`,
          workflowId: null,
          proposedDefinition: generation.workflowDefinition,
        },
      }).args);
    if (selectedWorkflow.pendingGate?.kind !== 'generatedWorkflowConfirmation') {
      throw new Error('The generated workflow was not saved for confirmation.');
    }
    const workflowConfirmed = await executeUncertain(
      'confirm-generated-workflow',
      invoke(input, 'answerGate', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
          requestId: selectedWorkflow.pendingGate.requestId,
        },
        body: {
          expectedStateVersion: selectedWorkflow.stateVersion,
          idempotencyKey: randomUUID(),
          choiceId: 'approve',
          freeformAnswer: null,
        },
      }).args);
    if (workflowConfirmed.workflowConfirmed !== true
      || workflowConfirmed.pendingGate !== null) {
      throw new Error('The generated workflow was not confirmed.');
    }
    const decisions = await execute('decisions-before-task', decisionsCall.args);
    if (decisions.stateVersion !== workflowConfirmed.stateVersion
      || decisions.outcomeConfirmed !== true || decisions.workflowConfirmed !== true
      || decisions.canDecompose !== true || decisions.canDispatch === true
      || decisions.pendingGate !== null) {
      throw new Error('The confirmed outcome and workflow are not ready for exact plan generation.');
    }
    const backlogCall = invoke(input, 'readProjectBacklog', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId },
    });
    const backlogBeforeTask = await execute('backlog-before-task', backlogCall.args);
    const capturedGraph = await executeUncertain(
      'capture-exact-task',
      invoke(input, 'captureBacklogTask', {
        projectScope: true,
        pathValues: { projectId: input.target.projectId },
        body: {
          taskId: input.expectedTask.taskId,
          content: {
            title: input.expectedTask.title,
            description: input.expectedTask.description,
          },
          expectedGraphRevision: backlogBeforeTask.revision,
        },
      }).args);
    const task = requireTask(capturedGraph, input);
    requireTask(await execute('backlog-readback', backlogCall.args), input, task.revision);
    const generationKey = randomUUID();
    const planGenerationCall = invoke(input, 'generateProjectWorkPlan', {
      pathValues: { projectId: input.target.projectId },
      headers: [['Idempotency-Key', generationKey]],
      body: {
        runId: input.target.runId,
        sessionId: input.target.sessionId,
        expectedDecisionStateVersion: decisions.stateVersion,
        workflowJobId: workflowJob.jobId,
        taskId: task.reference.taskId,
        taskRevision: task.revision,
      },
    });
    const planJob = await executeUncertain(
      'generate-work-plan', planGenerationCall.args, [202]);
    if (!isUuid(planJob.jobId)
      || planJob.projectId !== input.target.projectId
      || planJob.runId !== input.target.runId
      || planJob.sessionId !== input.target.sessionId) {
      throw new Error('The work-plan generation job does not match the exact run.');
    }
    const planStatus = await execute(
      'read-work-plan-generation-job',
      invoke(input, 'readProjectWorkPlanGenerationJob', {
        pathValues: { projectId: input.target.projectId, jobId: planJob.jobId },
      }).args);
    if (planStatus.jobId?.toLowerCase() !== planJob.jobId.toLowerCase()
      || planStatus.projectId !== input.target.projectId) {
      throw new Error('The work-plan generation status does not match the exact job.');
    }
    const planResultCall = invoke(input, 'readProjectWorkPlanGenerationResult', {
      pathValues: { projectId: input.target.projectId, jobId: planJob.jobId },
    });
    const planResult = await pollExactCompletion(async () => {
      const read = runner(cliPath, planResultCall.args, env, COMMAND_TIMEOUT_MS);
      records.push({
        step: 'read-work-plan-generation-result',
        index: ++stepIndex,
        record: read,
      });
      if (read.error || read.timedOut || read.signal) {
        throw new Error('The exact work-plan result command failed.');
      }
      const response = parseJson(read.stdout, 'work-plan generation result');
      return { ...response, exitCode: read.exitCode };
    }, sleep, clock);
    const completion = planResult.nativeCompletion;
    if (planResult.jobId?.toLowerCase() !== planJob.jobId.toLowerCase()
      || planResult.workflowJobId?.toLowerCase() !== workflowJob.jobId.toLowerCase()
      || planResult.taskId !== input.expectedTask.taskId
      || planResult.taskRevision !== task.revision
      || completion?.requestId === undefined
      || completion.modelSelectionReference !== input.expectedSelection.modelSelectionReference
      || completion.modelId !== input.expectedSelection.modelId
      || !sameHash(completion.acceptedSelectionHash, generation.acceptedSelectionHash)
      || !sameHash(planResult.acceptedSelectionHash, completion.acceptedSelectionHash)
      || completion.assistantMaterial?.eventId === undefined
      || planResult.plan?.denyAllTools !== true
      || planResult.plan?.textOnlyGenerationJobId?.toLowerCase() !== planJob.jobId.toLowerCase()) {
      throw new Error('The work-plan result does not match the exact request and accepted selection.');
    }
    const planTurnCall = invoke(input, TURN_READ_OPERATION, {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
        eventId: completion.assistantMaterial.eventId,
      },
    });
    const planTurn = await execute('read-model-work-plan', planTurnCall.args);
    const planOutputHash = createHash('sha256').update(planTurn.text).digest('hex');
    if (planTurn.eventId?.toLowerCase() !== completion.assistantMaterial.eventId.toLowerCase()
      || !sameHash(completion.outputSha256, planOutputHash)
      || !sameHash(completion.assistantMaterial.contentSha256, planOutputHash)) {
      throw new Error('The stored model reply does not match the exact completion digest.');
    }
    const modelPlan = inspectModelPlan(planTurn.text, generation.workflowDefinition);
    if (modelPlan.items.length !== 1) {
      throw new Error('The full-flow case requires exactly one model plan item.');
    }
    if (!isDeepEqualPlan(modelPlan, planResult.plan)) {
      throw new Error('The generated plan result differs from the exact stored model reply.');
    }
    if (modelPlan.workflowId !== generation.workflowDefinition.id
      || modelPlan.definitionRevision !== generation.workflowDefinition.revision) {
      throw new Error('The exact model plan has the wrong workflow or plan identity.');
    }

    const proposeKey = randomUUID();
    const proposeId = `full-flow-plan-${randomUUID()}`;
    const proposeCall = invoke(input, 'proposeWorkPlan', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
      },
      body: {
        expectedStateVersion: decisions.stateVersion,
        idempotencyKey: proposeKey,
        requestId: proposeId,
        plan: planResult.plan,
      },
    });
    const proposed = await executeUncertain('propose-exact-plan', proposeCall.args);
    if (proposed.accepted !== true || proposed.pendingGate?.kind !== 'workPlanConfirmation'
      || !proposed.pendingGate.allowedChoices?.includes('approve')
      || proposed.pendingGate.authorizedActorId !== input.expectedActorId) {
      throw new Error('The exact model plan was not saved for confirmation.');
    }
    const confirmCall = invoke(input, 'answerGate', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
        requestId: proposed.pendingGate.requestId,
      },
      body: {
        expectedStateVersion: proposed.stateVersion,
        idempotencyKey: randomUUID(),
        choiceId: 'approve',
        freeformAnswer: null,
      },
    });
    const confirmed = await executeUncertain('confirm-exact-plan', confirmCall.args);
    if (confirmed.accepted !== true || confirmed.pendingGate !== null) {
      throw new Error('The exact model plan was not confirmed.');
    }
    const decisionReadback = await execute('decision-readback', decisionsCall.args);
    if (!decisionReadback.canDispatch || decisionReadback.stateVersion !== confirmed.stateVersion) {
      throw new Error('The confirmed plan is not ready for backlog dispatch.');
    }
    const planReadCall = invoke(input, 'readExecutionPlan', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
      },
    });
    const executionPlan = await execute('execution-plan-readback', planReadCall.args);
    requireExecutionPlan(executionPlan, input, generation, modelPlan);
    if (!isDeepStrictEqual(executionPlan.workPlan.plan, planResult.plan)
      || executionPlan.decisionStateVersion !== decisionReadback.stateVersion) {
      throw new Error('The confirmed plan readback does not match the exact model reply.');
    }
    const readyCall = invoke(input, 'setProjectBacklogTaskState', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId, taskId: input.expectedTask.taskId },
      body: {
        state: 'ready',
        expectedGraphRevision: capturedGraph.revision,
        expectedTaskRevision: task.revision,
      },
    });
    const ready = await executeUncertain(
      'mark-task-ready', readyCall.args, [200], async () => {
        const graph = await execute('read-ready-task-recovery', backlogCall.args);
        const recovered = graph.tasks?.find(item =>
          item.reference?.taskId === input.expectedTask.taskId);
        return recovered?.state === 'ready'
          && recovered.revision === task.revision + 1
          ? graph
          : undefined;
      });
    const readyTask = ready.tasks?.find(item =>
      item.reference?.taskId === input.expectedTask.taskId);
    if (!readyTask || readyTask.state !== 'ready') {
      throw new Error('The exact task was not marked ready.');
    }
    const claimCall = invoke(input, 'claimBacklogTask', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        taskId: input.expectedTask.taskId,
      },
      body: {
        expectedGraphRevision: ready.revision,
        expectedTaskRevision: readyTask.revision,
        idempotencyKey: randomUUID(),
      },
    });
    const claim = await executeUncertain('claim-exact-task', claimCall.args);
    if (claim.task?.taskId !== input.expectedTask.taskId
      || !isUuid(claim.claimId) || claim.taskRevision !== readyTask.revision
      || claim.runId !== input.target.runId
      || claim.rootSessionId !== input.target.sessionId) {
      throw new Error('The task claim does not match the exact task and run.');
    }
    requireTask(
      await execute('claimed-task-readback', backlogCall.args),
      input,
      readyTask.revision,
      'claimed');
    const taskInput = {
      ...input,
      expectedTask: {
        ...input.expectedTask,
        taskRevision: readyTask.revision,
        claimId: claim.claimId,
        workPlanId: modelPlan.id,
        workflowId: generation.workflowDefinition.id,
        definitionRevision: generation.workflowDefinition.revision,
        associationId: modelPlan.items[0].id,
      },
      expectedDecisionStateVersion: executionPlan.decisionStateVersion,
    };
    const dispatchDeadline = clock()
      + input.expectedSelection.runLimits.maxWallTimeSeconds * 1000
      + POLL_TIMEOUT_MS;
    let dispatch = null;
    let completed = null;
    do {
      if (clock() >= dispatchDeadline) break;
      const dispatchCall = invoke(input, 'dispatchCoordinatorExecution', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
        },
        body: {
          expectedStateVersion: executionPlan.decisionStateVersion,
          workPlanId: modelPlan.id,
        },
        timeoutMs: DISPATCH_TIMEOUT_MS,
      });
      dispatch = await executeUncertain(
        'dispatch-exact-task', dispatchCall.args, [200], null,
        Math.min(DISPATCH_TIMEOUT_MS, dispatchDeadline - clock()));
      completed = validateCompletedDispatch(
        dispatch, taskInput, executionPlan.decisionStateVersion);
      if (completed === null) await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
    } while (completed === null);
    if (completed === null) {
      throw new Error('The task dispatch did not complete before its fresh deadline.');
    }
    const childTurnCall = invoke(input, TURN_READ_OPERATION, {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: completed.childSessionId,
        eventId: completed.assistantEventId,
      },
    });
    const childTurn = await execute('read-exact-child-reply', childTurnCall.args);
    if (childTurn.eventId?.toLowerCase() !== completed.assistantEventId.toLowerCase()
      || childTurn.identity?.sessionId !== completed.childSessionId
      || !sameHash(completed.childOutputSha256,
        createHash('sha256').update(childTurn.text).digest('hex'))) {
      throw new Error('The saved child reply does not match the exact child completion digest.');
    }
    const usageCall = invoke(input, 'readRunUsage', {
      pathValues: { projectId: input.target.projectId, runId: input.target.runId },
    });
    const usage = validateRunUsage(
      await execute('read-run-usage', usageCall.args),
      taskInput,
      completed,
      selection.runLimits?.spendBudgets ?? []);
    result = {
      caseId: CASE_ID,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      status: 'pending-cleanup',
      request: {
        jobId: planJob.jobId,
        requestId: completion.requestId,
        assistantEventId: completion.assistantMaterial.eventId,
        promptSha256: completion.promptSha256,
        outputSha256: completion.outputSha256,
      },
      plan: {
        workPlanId: planResult.plan.id,
        workflowJobId: workflowJob.jobId,
        definitionSha256: generation.definitionSha256,
      },
      dispatch: {
        taskId: completed.taskId,
        claimId: completed.claimId,
        childSessionId: completed.childSessionId,
        childAssistantEventId: completed.assistantEventId,
        childOutputSha256: completed.childOutputSha256,
      },
      usage,
    };
  } catch (error) {
    blocked = error instanceof BlockedCaseError;
    failure = error instanceof Error ? error.message : String(error);
  } finally {
    if (mutationsStarted) {
      try {
        const cleanupAuth = await execute('auth-status-project-cleanup', [
          'auth', 'status', ...targetArgs(input), ...projectScope(),
        ], { expected: [0], json: false });
        const cleanupContextCall = invoke(
          input, 'getAuthorizationContext', { projectScope: true });
        const cleanupContext = parseJson(cleanupAuth.stdout, 'cleanup project auth');
        if (cleanupContext.isSignedIn !== true
          || cleanupContext.tenantId !== input.target.tenantId
          || cleanupContext.projectId !== null
          || cleanupContext.runId !== null) {
          throw new Error('The exact disposable project is missing current administrator sign-in.');
        }
        const cleanupAuthorization = await execute(
          'project-cleanup-authorization-context', cleanupContextCall.args);
        const cleanupProject = await execute(
          'project-cleanup-identity',
          invoke(input, 'getProject', {
            projectScope: true,
            pathValues: { projectId: input.target.projectId },
          }).args);
        requireAdminProjectContext(cleanupAuthorization, cleanupProject, input);
        const cleanupCancellationAuth = await execute('auth-status-cancellation-cleanup', [
          'auth', 'status', ...targetArgs(input), ...cancellationScope(),
        ], { expected: [0], json: false });
        const cleanupCancellationStatus = parseJson(
          cleanupCancellationAuth.stdout, 'cleanup cancellation auth');
        if (cleanupCancellationStatus.isSignedIn !== true
          || cleanupCancellationStatus.tenantId !== input.target.tenantId
          || cleanupCancellationStatus.projectId !== null
          || cleanupCancellationStatus.runId !== null) {
          throw new Error(
            'The exact disposable run is missing current unbound orchestrator sign-in.');
        }
        const cancellationAuthorization = await execute(
          'cancellation-cleanup-authorization-context',
          invoke(input, 'getAuthorizationContext', { cancellationScope: true }).args);
        requireCancellationContext(cancellationAuthorization, input);
        const cancelCall = invoke(input, 'cancelProjectRun', {
          cancellationScope: true,
          pathValues: { projectId: input.target.projectId, runId: input.target.runId },
          headers: [['Idempotency-Key', randomUUID()]],
          body: { reason: 'full-flow-delivery acceptance cleanup' },
        });
        const statusCall = invoke(input, 'readRunStatus', {
          pathValues: { projectId: input.target.projectId, runId: input.target.runId },
        });
        cleanup.run = await executeUncertain(
          'cancel-owned-run', cancelCall.args, [200],
          async () => {
            const recovered = await execute('read-cancel-recovery', statusCall.args);
            return ['cancelled', 'completed', 'failed'].includes(recovered.executionState)
              ? { runId: recovered.runId, state: recovered.executionState }
              : undefined;
          });
        const cleanupDeadline = clock() + POLL_TIMEOUT_MS;
        let statusRead = null;
        do {
          statusRead = await execute('read-owned-run-status', statusCall.args);
          if (statusRead.runtimeCleanup?.state !== 'complete') {
            await new Promise(resolve => setTimeout(resolve, POLL_INTERVAL_MS));
          }
        } while (statusRead.runtimeCleanup?.state !== 'complete'
          && clock() <= cleanupDeadline);
        if (!['cancelled', 'completed', 'failed'].includes(statusRead.executionState)
          || statusRead.runtimeCleanup?.state !== 'complete'
          || statusRead.runtimeCleanup.pending !== 0
          || statusRead.runtimeCleanup.complete !== statusRead.runtimeCleanup.total) {
          throw new Error('The case-owned runtime cleanup did not complete.');
        }
        cleanup.runtime = {
          state: statusRead.runtimeCleanup.state,
          total: statusRead.runtimeCleanup.total,
          pending: statusRead.runtimeCleanup.pending,
          complete: statusRead.runtimeCleanup.complete,
        };
        const proposalsCall = invoke(input, 'listProjectCastingProposals', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
        });
        const proposals = await execute('list-owned-proposals', proposalsCall.args);
        for (const proposal of Array.isArray(proposals) ? proposals : []) {
          if (proposal.state !== 'pending'
            || proposal.proposalId?.toLowerCase() !== ownedCastingProposalId) continue;
          const rejectCall = invoke(input, 'rejectProjectCastingProposal', {
            projectScope: true,
            pathValues: {
              projectId: input.target.projectId,
              proposalId: proposal.proposalId,
            },
            body: { expectedDraftRevision: proposal.draftRevision },
          });
          const rejected = await executeUncertain(
            'reject-owned-proposal', rejectCall.args, [200],
            async () => {
              const recovered = await execute(
                'read-rejected-proposal-recovery', proposalsCall.args);
              const found = recovered.find(item =>
                item.proposalId?.toLowerCase() === proposal.proposalId.toLowerCase());
              return found?.state === 'rejected' ? found : undefined;
            });
          if (rejected.state !== 'rejected') {
            throw new Error('The case-owned casting proposal was not rejected.');
          }
          cleanup.proposals += 1;
        }
        const proposalReadback = await execute('read-owned-proposals', proposalsCall.args);
        if (proposalReadback.some(proposal =>
          proposal.state === 'pending'
            && proposal.proposalId?.toLowerCase() === ownedCastingProposalId)) {
          throw new Error('The case-owned casting proposal remains pending.');
        }
        const projectCall = invoke(input, 'getProject', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
        });
        const project = await execute('read-owned-project', projectCall.args);
        const archiveCall = invoke(input, 'updateProject', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
          body: {
            expectedRevision: project.revision,
            name: project.name,
            state: 'archived',
          },
        });
        await executeUncertain(
          'archive-owned-project', archiveCall.args, [200],
          async () => {
            const recovered = await execute('read-archive-recovery', projectCall.args);
            return recovered.state === 'archived' ? recovered : undefined;
          });
        const archived = await execute('read-archived-project', projectCall.args);
        if (archived.projectId !== input.target.projectId || archived.state !== 'archived') {
          throw new Error('The case-owned project was not archived.');
        }
        cleanup.projectState = 'archived';
        cleanup.status = 'complete';
      } catch (cleanupError) {
        cleanup.status = 'failed';
        cleanup.failure = cleanupError instanceof Error
          ? cleanupError.message
          : String(cleanupError);
        failure ??= cleanup.failure;
      }
    } else {
      cleanup.status = 'not-required';
    }
    if (result) {
      result.cleanup = cleanup;
      result.status = failure ? (blocked ? 'blocked' : 'failed') : 'passed';
    }
    const finalResult = result ?? {
      caseId: CASE_ID,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      status: failure ? (blocked ? 'blocked' : 'failed') : 'blocked',
      failure,
      cleanup,
    };
    for (const { step, index, record } of records) {
      await appendRedactedJsonLine(commandsPath, {
        index,
        step,
        startedAt: record.startedAt,
        completedAt: record.completedAt,
        durationMs: record.durationMs,
        exitCode: record.exitCode,
        signal: record.signal,
        timedOut: record.timedOut,
        error: record.error,
      });
    }
    await resultFile.truncate(0);
    await resultFile.write(`${serializeRedactedJsonLine(finalResult)}\n`, 0, 'utf8');
    await resultFile.sync();
    status = finalResult.status;
    await resultFile.close();
  }
  return {
    exitCode: status === 'passed' ? 0 : status === 'blocked' ? 2 : 1,
    status,
    result,
    outputPath,
    failure,
  };
}

async function readJsonInput(inputPath) {
  try {
    return JSON.parse(await readFile(inputPath, 'utf8'));
  } catch {
    throw new Error('The case input file is missing or is not valid JSON.');
  }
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

async function main() {
  let options;
  try {
    options = parseArgs(process.argv.slice(2));
    if (options.help) {
      process.stdout.write(`${USAGE}\n`);
      return;
    }
    const outcome = await runCase(options);
    process.stdout.write(`${serializeRedactedJsonLine({
      caseId: CASE_ID,
      status: outcome.status,
      evidencePath: outcome.outputPath,
    })}\n`);
    process.exitCode = outcome.exitCode;
  } catch (error) {
    process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n`);
    process.exitCode = 2;
  }
}

if (process.argv[1] && pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url) {
  await main();
}
