#!/usr/bin/env node
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, open, readFile, stat } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { appendRedactedJsonLine, serializeRedactedJsonLine } from '../../harness-shared/safe-jsonl.mjs';
import { TURN_READ_OPERATION } from './turn-digest.mjs';
import {
  validateCompletedDispatch,
  validateRunUsage,
} from './task-model-completion.mjs';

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
  'sendProjectRunMessage', 'readProjectRunMessageCompletion',
  'readProjectWorkflowGenerationResult',
  'readSessionTurnContent', 'setProjectBacklogTaskState', 'claimBacklogTask',
  'dispatchCoordinatorExecution', 'readRunUsage', 'cancelProjectRun',
  'readRunStatus', 'listProjectCastingProposals', 'rejectProjectCastingProposal',
  'updateProject',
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
    'approvedNonProduction', 'approvedDisposableRun', 'expectedActorId',
    'expectedSelection', 'expectedCasting', 'expectedWorkflow',
    'expectedTask', 'target',
  ])
    || value.caseId !== CASE_ID
    || !/^[a-f0-9]{40}$/i.test(value.sourceCommit ?? '')
    || !/^[a-f0-9]{40}$/i.test(value.targetCommit ?? '')
    || !isHash(value.apphostSha256)
    || value.approvedNonProduction !== true
    || value.approvedDisposableRun !== true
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
    || !exactKeys(value.expectedCasting, ['proposalId', 'revision', 'contentSha256'])
    || !isUuid(value.expectedCasting.proposalId)
    || !Number.isSafeInteger(value.expectedCasting.revision)
    || value.expectedCasting.revision < 1
    || !isHash(value.expectedCasting.contentSha256)
    || !exactKeys(value.expectedWorkflow, [
      'jobId', 'artifactId', 'workflowId', 'definitionRevision', 'definitionSha256',
    ])
    || !isUuid(value.expectedWorkflow.jobId)
    || !isUuid(value.expectedWorkflow.artifactId)
    || !nonEmpty(value.expectedWorkflow.workflowId)
    || !nonEmpty(value.expectedWorkflow.definitionRevision)
    || !isHash(value.expectedWorkflow.definitionSha256)
    || !exactKeys(value.expectedTask, [
      'taskId', 'revision', 'graphRevision', 'title', 'description',
      'workPlanId', 'workflowId', 'definitionRevision', 'associationId',
    ])
    || !nonEmpty(value.expectedTask.taskId)
    || !Number.isSafeInteger(value.expectedTask.revision)
    || value.expectedTask.revision < 1
    || !Number.isSafeInteger(value.expectedTask.graphRevision)
    || value.expectedTask.graphRevision < 1
    || !nonEmpty(value.expectedTask.title)
    || !nonEmpty(value.expectedTask.description, 8192)
    || !nonEmpty(value.expectedTask.workPlanId)
    || !nonEmpty(value.expectedTask.workflowId)
    || !nonEmpty(value.expectedTask.definitionRevision)
    || !nonEmpty(value.expectedTask.associationId)
    || !exactKeys(value.target, TARGET_KEYS)
    || TARGET_KEYS.some(key => !nonEmpty(value.target[key]))
    || value.expectedTask.workflowId !== value.expectedWorkflow.workflowId
    || value.expectedTask.definitionRevision !== value.expectedWorkflow.definitionRevision) {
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
    expectedCasting: {
      ...value.expectedCasting,
      proposalId: value.expectedCasting.proposalId.toLowerCase(),
      contentSha256: value.expectedCasting.contentSha256.toLowerCase(),
    },
    expectedWorkflow: {
      ...value.expectedWorkflow,
      jobId: value.expectedWorkflow.jobId.toLowerCase(),
      artifactId: value.expectedWorkflow.artifactId.toLowerCase(),
      definitionSha256: value.expectedWorkflow.definitionSha256.toLowerCase(),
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

function sessionPath(input) {
  return [
    '--path', `projectId=${input.target.projectId}`,
    '--path', `runId=${input.target.runId}`,
    '--path', `sessionId=${input.target.sessionId}`,
  ];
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

export function inspectModelPlan(text) {
  let reply;
  try {
    reply = JSON.parse(text);
  } catch {
    throw new Error('The exact model reply is not a JSON work plan.');
  }
  if (!reply || !nonEmpty(reply.id) || !Array.isArray(reply.items) || reply.items.length < 1) {
    throw new Error('The exact model reply does not contain a work plan and at least one item.');
  }
  for (const item of reply.items) {
    const serialized = JSON.stringify(item).toLowerCase();
    if (!nonEmpty(item.id) || !nonEmpty(item.workflowStepId)
      || !nonEmpty(item.title) || !nonEmpty(item.task)
      || /\b(command|tool|write)\b/.test(serialized)) {
      throw new Error('The exact model reply contains an invalid or prohibited plan item.');
    }
  }
  return reply;
}

function samePlan(reply, savedPlan) {
  return reply.id === savedPlan.id
    && reply.workflowId === savedPlan.workflowId
    && reply.definitionRevision === savedPlan.definitionRevision
    && reply.catalogVersion === savedPlan.catalogVersion
    && isDeepStrictEqual(reply.items, savedPlan.items);
}

function buildPrompt(input, executionPlan, task) {
  return [
    'Return only one JSON work plan.',
    'Use the exact saved artifacts and one synthetic task below.',
    'Do not include command, tool, or write steps.',
    `confirmed workflow: ${JSON.stringify(executionPlan.workPlan.workflow.definition)}`,
    `confirmed work plan identity: ${JSON.stringify({
      id: executionPlan.workPlan.plan.id,
      workflowId: executionPlan.workPlan.plan.workflowId,
      definitionRevision: executionPlan.workPlan.plan.definitionRevision,
      catalogVersion: executionPlan.workPlan.plan.catalogVersion,
    })}`,
    `backlog task: ${JSON.stringify(task)}`,
  ].join('\n');
}

function invoke(input, operationId, {
  projectScope: isProjectScope = false,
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
  args.push(...(isProjectScope ? projectScope() : runScope(input)));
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

function requireCasting(proposal, input) {
  if (proposal?.proposalId?.toLowerCase() !== input.expectedCasting.proposalId
    || proposal.projectId !== input.target.projectId
    || proposal.confirmedConfigurationRevision !== input.expectedCasting.revision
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
    || binding?.modelId !== expected.modelId
    || Object.entries(expected.runLimits).some(([key, value]) => selection.runLimits?.[key] !== value)) {
    throw new Error('The accepted selection does not match the full-flow case.');
  }
}

function requireExecutionPlan(plan, input) {
  if (plan?.session?.projectId !== input.target.projectId
    || plan.session.runId !== input.target.runId
    || plan.session.sessionId !== input.target.sessionId
    || plan.workPlan?.workflow?.definition?.id !== input.expectedWorkflow.workflowId
    || plan.workPlan.workflow.definition.revision !== input.expectedWorkflow.definitionRevision
    || plan.workPlan.plan.id !== input.expectedTask.workPlanId
    || plan.workPlan.plan.workflowId !== input.expectedWorkflow.workflowId
    || plan.workPlan.plan.definitionRevision !== input.expectedWorkflow.definitionRevision
    || plan.decisionStateVersion < 1
    || !Number.isSafeInteger(plan.executionFence)
    || plan.executionFence < 1) {
    throw new Error('The saved execution plan does not match the confirmed workflow and task plan.');
  }
}

function requireTask(graph, input) {
  const tasks = graph?.tasks?.filter(task => task.reference?.taskId === input.expectedTask.taskId);
  if (graph?.projectId !== input.target.projectId || tasks?.length !== 1) {
    throw new Error('The exact backlog task was not found in the case project.');
  }
  const task = tasks[0];
  if (task.revision !== input.expectedTask.revision
    || task.title !== input.expectedTask.title
    || task.description !== input.expectedTask.description
    || task.lifecycle !== 'open'
    || task.isArchived !== false) {
    throw new Error('The backlog task does not match the exact confirmed task.');
  }
  return task;
}

function requireRootCompletion(body, message, input, prompt) {
  const completion = body?.completion;
  if (body?.messageId?.toLowerCase() !== message.messageId.toLowerCase()
    || completion?.requestId?.toLowerCase() !== message.messageId.toLowerCase()
    || completion.promptSha256 !== createHash('sha256').update(prompt).digest('hex')
    || completion.modelSelectionReference !== input.expectedSelection.modelSelectionReference
    || completion.modelId !== input.expectedSelection.modelId
    || !isHash(completion.outputSha256)
    || !isHash(completion.acceptedSelectionHash)
    || completion.assistantMaterial?.eventId === undefined) {
    throw new Error('The root completion does not match the exact admitted model request.');
  }
  return completion;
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
  const sleep = dependencies.sleep ?? (delay => new Promise(resolve => setTimeout(resolve, delay)));
  const createId = dependencies.createIdempotencyKey ?? randomUUID;
  const clock = dependencies.clock ?? Date.now;
  if (options.dryRun) return { exitCode: 0, status: 'validated-not-run', result: null, outputPath };

  const records = [];
  let stepIndex = 0;
  const execute = async (step, args, { expected = [200], timeoutMs, json = true } = {}) => {
    const record = runner(cliPath, args, env, timeoutMs ?? COMMAND_TIMEOUT_MS);
    records.push({ step, index: ++stepIndex, record });
    return json ? apiBody(record, step, expected) : record;
  };

  let status = 'failed';
  let blocked = false;
  let cleanup = { status: 'not-started', run: null, proposals: 0, projectState: null };
  let result = null;
  let failure = null;
  let mutationsStarted = false;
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
    for (const [name, raw, bound] of [
      ['run auth', runAuth.stdout, true],
      ['project auth', projectAuth.stdout, false],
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
    const selectionCall = invoke(input, 'getRunSelection', {
      pathValues: { projectId: input.target.projectId, runId: input.target.runId },
    });
    const selection = await execute('run-selection', selectionCall.args);
    requireSelection(selection, input);
    const generationCall = invoke(input, 'readProjectWorkflowGenerationResult', {
      pathValues: { projectId: input.target.projectId, jobId: input.expectedWorkflow.jobId },
    });
    const generation = await execute('workflow-generation-result', generationCall.args);
    if (generation.jobId?.toLowerCase() !== input.expectedWorkflow.jobId
      || generation.artifactId?.toLowerCase() !== input.expectedWorkflow.artifactId
      || generation.workflowDefinition?.id !== input.expectedWorkflow.workflowId
      || generation.workflowDefinition?.revision !== input.expectedWorkflow.definitionRevision
      || generation.definitionSha256?.toLowerCase() !== input.expectedWorkflow.definitionSha256
      || generation.configurationRevision !== input.expectedSelection.projectConfigurationRevision
      || generation.acceptedSelectionHash !== generation.nativeCompletion?.acceptedSelectionHash) {
      throw new Error('The generated workflow readback does not match the confirmed workflow artifact.');
    }
    const castingCall = invoke(input, 'getProjectCastingProposal', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId, proposalId: input.expectedCasting.proposalId },
    });
    const casting = await execute('casting-readback', castingCall.args);
    requireCasting(casting, input);
    const exportCall = invoke(input, 'exportProjectCasting', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId },
      query: [['revision', input.expectedCasting.revision]],
    });
    const castingExport = await execute('casting-digest-readback', exportCall.args);
    if (castingExport?.sourceProjectId !== input.target.projectId
      || castingExport.contentDigest?.toLowerCase() !== input.expectedCasting.contentSha256) {
      throw new Error('The saved casting digest does not match the confirmed cast.');
    }
    const decisionsCall = invoke(input, 'readDecisions', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
      },
    });
    const decisions = await execute('decisions', decisionsCall.args);
    if (decisions.outcomeConfirmed !== true || decisions.workflowConfirmed !== true
      || decisions.canDispatch !== true || decisions.pendingGate !== null) {
      throw new Error('The outcome, workflow, and plan are not confirmed for dispatch.');
    }
    const planCall = invoke(input, 'readExecutionPlan', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
      },
    });
    const executionPlan = await execute('execution-plan', planCall.args);
    requireExecutionPlan(executionPlan, input);
    if (executionPlan.decisionStateVersion !== decisions.stateVersion) {
      throw new Error('The saved execution plan and decision state versions differ.');
    }
    const backlogCall = invoke(input, 'readProjectBacklog', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId },
    });
    const task = requireTask(await execute('backlog-readback', backlogCall.args), input);

    const prompt = buildPrompt(input, executionPlan, task);
    const messageKey = createId();
    mutationsStarted = true;
    const messageCall = invoke(input, 'sendProjectRunMessage', {
      pathValues: { projectId: input.target.projectId, runId: input.target.runId },
      headers: [['Idempotency-Key', messageKey]],
      body: { text: prompt, targetSessionId: input.target.sessionId },
    });
    let message;
    for (let attempt = 0; attempt < 2 && !message; attempt += 1) {
      const response = runner(cliPath, messageCall.args, env, COMMAND_TIMEOUT_MS);
      records.push({ step: `send-root-message-${attempt + 1}`, index: ++stepIndex, record: response });
      if (!response.error && !response.timedOut && response.exitCode === 0
        && response.signal === null) {
        const envelope = parseJson(response.stdout, 'send root message');
        if (envelope.status === 200) message = envelope.body;
        else throw new Error('The root-message request was rejected.');
      } else if (attempt === 1) {
        throw new Error('The root-message response was lost after replaying its exact idempotency key.');
      }
    }
    if (!isUuid(message.ownerMessageId) || !isUuid(message.messageId)
      || message.projectId !== input.target.projectId
      || message.runId !== input.target.runId
      || message.rootSessionId !== input.target.sessionId
      || message.recipientSessionId !== input.target.sessionId
      || message.status !== 'accepted') {
      throw new Error('The root-message receipt does not match the exact request.');
    }

    let completion;
    const deadline = clock() + POLL_TIMEOUT_MS;
    do {
      const completionCall = invoke(input, 'readProjectRunMessageCompletion', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          messageId: message.messageId,
        },
      });
      const read = runner(cliPath, completionCall.args, env, COMMAND_TIMEOUT_MS);
      records.push({ step: 'read-root-completion', index: ++stepIndex, record: read });
      if (read.exitCode === 0) {
        const response = parseJson(read.stdout, 'root completion');
        if (response.status === 200) completion = response.body;
        else if (response.status !== 404) throw new Error('The root completion readback failed.');
      } else {
        throw new Error('The root completion readback command failed.');
      }
      if (!completion) await sleep(POLL_INTERVAL_MS);
    } while (!completion && clock() <= deadline);
    if (!completion) throw new Error('The exact root model completion did not become available.');
    const evidence = requireRootCompletion(completion, message, input, prompt);

    const turnCall = invoke(input, TURN_READ_OPERATION, {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: input.target.sessionId,
        eventId: evidence.assistantMaterial.eventId,
      },
    });
    const turn = await execute('read-model-reply', turnCall.args);
    if (turn.eventId?.toLowerCase() !== evidence.assistantMaterial.eventId.toLowerCase()
      || turn.identity?.sessionId !== input.target.sessionId
      || createHash('sha256').update(turn.text).digest('hex') !== evidence.outputSha256) {
      throw new Error('The saved model reply does not match the exact completion digest.');
    }
    const modelPlan = inspectModelPlan(turn.text);
    if (!samePlan(modelPlan, executionPlan.workPlan.plan)) {
      throw new Error('The exact model reply does not match the saved confirmed plan.');
    }

    const readyBody = {
      state: 'ready',
      expectedGraphRevision: input.expectedTask.graphRevision,
      expectedTaskRevision: input.expectedTask.revision,
    };
    const readyCall = invoke(input, 'setProjectBacklogTaskState', {
      projectScope: true,
      pathValues: { projectId: input.target.projectId, taskId: input.expectedTask.taskId },
      body: readyBody,
    });
    const ready = await execute('mark-task-ready', readyCall.args);
    const readyTask = ready.tasks?.find(item => item.reference?.taskId === input.expectedTask.taskId);
    if (!readyTask || readyTask.state !== 'ready') throw new Error('The exact task was not marked ready.');
    const claimKey = createId();
    const claimCall = invoke(input, 'claimBacklogTask', {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        taskId: input.expectedTask.taskId,
      },
      body: {
        expectedGraphRevision: ready.revision,
        expectedTaskRevision: readyTask.revision,
        idempotencyKey: claimKey,
      },
    });
    const claim = await execute('claim-task', claimCall.args);
    if (claim.task?.taskId !== input.expectedTask.taskId
      || claim.claimId === undefined
      || claim.runId !== input.target.runId
      || claim.rootSessionId !== input.target.sessionId) {
      throw new Error('The task claim does not match the exact task and run.');
    }

    const taskInput = {
      ...input,
      expectedTask: {
        ...input.expectedTask,
        taskRevision: readyTask.revision,
        claimId: claim.claimId,
      },
      expectedDecisionStateVersion: executionPlan.decisionStateVersion,
    };
    let dispatch;
    do {
      const dispatchCall = invoke(input, 'dispatchCoordinatorExecution', {
        pathValues: {
          projectId: input.target.projectId,
          runId: input.target.runId,
          sessionId: input.target.sessionId,
        },
        body: {
          expectedStateVersion: executionPlan.decisionStateVersion,
          workPlanId: input.expectedTask.workPlanId,
        },
        timeoutMs: DISPATCH_TIMEOUT_MS,
      });
      dispatch = await execute('dispatch-task', dispatchCall.args, { timeoutMs: DISPATCH_TIMEOUT_MS });
      if (dispatch.childRuntimeStartup && !dispatch.isComplete) await sleep(POLL_INTERVAL_MS);
    } while (dispatch.childRuntimeStartup && !dispatch.isComplete && clock() <= deadline);
    const completed = validateCompletedDispatch(dispatch, taskInput, executionPlan.decisionStateVersion);
    if (completed === null) throw new Error('The task dispatch did not complete before its deadline.');
    const childTurnCall = invoke(input, TURN_READ_OPERATION, {
      pathValues: {
        projectId: input.target.projectId,
        runId: input.target.runId,
        sessionId: completed.childSessionId,
        eventId: completed.assistantEventId,
      },
    });
    const childTurn = await execute('read-child-reply', childTurnCall.args);
    if (childTurn.eventId?.toLowerCase() !== completed.assistantEventId.toLowerCase()
      || childTurn.identity?.sessionId !== completed.childSessionId
      || createHash('sha256').update(childTurn.text).digest('hex') !== completed.childOutputSha256) {
      throw new Error('The saved child reply does not match the exact child completion digest.');
    }
    const usageCall = invoke(input, 'readRunUsage', {
      pathValues: { projectId: input.target.projectId, runId: input.target.runId },
    });
    const usage = await execute('run-usage', usageCall.args);
    const acceptedBudgets = selection.runLimits?.spendBudgets ?? [];
    const usageSummary = validateRunUsage(usage, taskInput, completed, acceptedBudgets);

    result = {
      caseId: CASE_ID,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      status: 'pending-cleanup',
      identities: {
        actorId: input.expectedActorId,
        projectId: input.target.projectId,
        runId: input.target.runId,
        rootSessionId: input.target.sessionId,
        taskId: input.expectedTask.taskId,
        claimId: claim.claimId,
        childSessionId: completed.childSessionId,
      },
      model: {
        messageId: message.messageId,
        requestId: evidence.requestId,
        promptSha256: evidence.promptSha256,
        outputSha256: evidence.outputSha256,
        assistantEventId: evidence.assistantMaterial.eventId,
        usageEventIds: evidence.usageEventIds,
        acceptedSelectionHash: evidence.acceptedSelectionHash,
      },
      workflow: {
        artifactId: input.expectedWorkflow.artifactId,
        definitionSha256: input.expectedWorkflow.definitionSha256,
        workPlanId: modelPlan.id,
        planFingerprintSha256: executionPlan.savedPlanFingerprint?.sha256,
      },
      usage: usageSummary,
      dispatch: {
        decisionStateVersion: executionPlan.decisionStateVersion,
        associationId: input.expectedTask.associationId,
        childOutputSha256: completed.childOutputSha256,
        childAssistantEventId: completed.assistantEventId,
      },
      cleanup,
    };
  } catch (error) {
    blocked = error instanceof BlockedCaseError;
    failure = error instanceof Error ? error.message : String(error);
  } finally {
    try {
      if (mutationsStarted) {
        const cancelKey = createId();
        const cancelCall = invoke(input, 'cancelProjectRun', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId, runId: input.target.runId },
          headers: [['Idempotency-Key', cancelKey]],
          body: { reason: 'full-flow-delivery acceptance cleanup' },
        });
        const cancellation = await execute('cancel-run', cancelCall.args);
        cleanup.run = {
          runId: cancellation.runId,
          state: cancellation.state,
          alreadyTerminal: cancellation.alreadyTerminal,
        };
        let runStatus;
        const cleanupDeadline = clock() + POLL_TIMEOUT_MS;
        do {
          const statusCall = invoke(input, 'readRunStatus', {
            pathValues: { projectId: input.target.projectId, runId: input.target.runId },
          });
          runStatus = await execute('verify-run-cleanup', statusCall.args);
          if (runStatus.runtimeCleanup?.state !== 'complete') await sleep(POLL_INTERVAL_MS);
        } while (runStatus.runtimeCleanup?.state !== 'complete' && clock() <= cleanupDeadline);
        if (runStatus.executionState !== 'cancelled'
          && runStatus.executionState !== 'completed'
          && runStatus.executionState !== 'failed') {
          throw new Error('The case-owned run did not reach a terminal state.');
        }
        if (runStatus.runtimeCleanup?.state !== 'complete'
          || runStatus.runtimeCleanup.pending !== 0
          || runStatus.runtimeCleanup.complete !== runStatus.runtimeCleanup.total) {
          throw new Error('The case-owned runtime cleanup is not complete.');
        }
        cleanup.run.runtimeCleanup = {
          state: runStatus.runtimeCleanup.state,
          total: runStatus.runtimeCleanup.total,
          pending: runStatus.runtimeCleanup.pending,
          complete: runStatus.runtimeCleanup.complete,
        };

        const proposalCall = invoke(input, 'listProjectCastingProposals', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
        });
        const proposals = await execute('list-pending-proposals', proposalCall.args);
        for (const proposal of Array.isArray(proposals) ? proposals : []) {
          if (proposal.state !== 'pending') continue;
          const rejectCall = invoke(input, 'rejectProjectCastingProposal', {
            projectScope: true,
            pathValues: {
              projectId: input.target.projectId,
              proposalId: proposal.proposalId,
            },
            body: { expectedDraftRevision: proposal.draftRevision },
          });
          const rejected = await execute('reject-pending-proposal', rejectCall.args);
          if (rejected.state !== 'rejected') throw new Error('A case-owned pending proposal was not rejected.');
          cleanup.proposals += 1;
        }

        const getProjectCall = invoke(input, 'getProject', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
        });
        const project = await execute('project-before-archive', getProjectCall.args);
        const archiveCall = invoke(input, 'updateProject', {
          projectScope: true,
          pathValues: { projectId: input.target.projectId },
          body: {
            expectedRevision: project.revision,
            name: project.name,
            state: 'archived',
          },
        });
        const archived = await execute('archive-project', archiveCall.args);
        const archivedRead = await execute('project-after-archive', getProjectCall.args);
        if (archived.state !== 'archived' || archivedRead.state !== 'archived') {
          throw new Error('The case-owned project was not archived.');
        }
        cleanup.projectState = 'archived';
        cleanup.status = 'complete';
      }
    } catch (cleanupFailure) {
      cleanup.status = 'failed';
      cleanup.failure = cleanupFailure instanceof Error ? cleanupFailure.message : String(cleanupFailure);
      failure ??= cleanup.failure;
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
  return { exitCode: status === 'passed' ? 0 : status === 'blocked' ? 2 : 1, status, result, outputPath, failure };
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
