#!/usr/bin/env node
import { createHash } from 'node:crypto';
import { mkdir, open, readFile, stat } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { appendRedactedJsonLine, serializeRedactedJsonLine } from '../../harness-shared/safe-jsonl.mjs';

const CASE_ID = 'full-flow-delivery';
const MAX_OUTPUT = 8 * 1024 * 1024;
const COMMAND_TIMEOUT_MS = 60_000;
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
  'readProjectWorkflowGenerationResult',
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

export function buildPrompt(input, decisions, workflow, task) {
  if (!decisions?.outcomeSpec) {
    throw new BlockedCaseError(
      'The public decision readback does not expose the exact confirmed outcome required for the model prompt.');
  }
  return [
    'Return only one JSON work plan.',
    'Use the exact saved artifacts and one synthetic task below.',
    'Do not include command, tool, or write steps.',
    `confirmed outcome: ${JSON.stringify(decisions.outcomeSpec)}`,
    `confirmed workflow: ${JSON.stringify(workflow)}`,
    `confirmed work plan identity: ${JSON.stringify({
      id: input.expectedTask.workPlanId,
      workflowId: workflow.id,
      definitionRevision: workflow.revision,
      catalogVersion: workflow.catalogVersion,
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

export function requireModelPlanCorrelation() {
  throw new BlockedCaseError(
    'The public Gateway contract has no model-backed work-plan generation operation that returns exact native completion evidence; Events root-message admission is not a substitute.');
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
  let failure = null;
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
    const adminContextCall = invoke(input, 'getAuthorizationContext', { projectScope: true });
    const adminContext = await execute('project-authorization-context', adminContextCall.args);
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
    const generationCall = invoke(input, 'readProjectWorkflowGenerationResult', {
      pathValues: { projectId: input.target.projectId, jobId: input.expectedWorkflow.jobId },
    });
    const generation = await execute('workflow-generation-result', generationCall.args);
    if (generation.jobId?.toLowerCase() !== input.expectedWorkflow.jobId
      || generation.artifactId?.toLowerCase() !== input.expectedWorkflow.artifactId
      || generation.workflowDefinition?.id !== input.expectedWorkflow.workflowId
      || generation.workflowDefinition?.revision !== input.expectedWorkflow.definitionRevision
      || !sameHash(generation.definitionSha256, input.expectedWorkflow.definitionSha256)
      || generation.configurationRevision !== input.expectedSelection.projectConfigurationRevision
      || !sameHash(generation.acceptedSelectionHash, generation.nativeCompletion?.acceptedSelectionHash)) {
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
      || !sameHash(castingExport.contentDigest, input.expectedCasting.contentSha256)) {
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

    requireModelPlanCorrelation();
  } catch (error) {
    blocked = error instanceof BlockedCaseError;
    failure = error instanceof Error ? error.message : String(error);
  } finally {
    const finalResult = {
      caseId: CASE_ID,
      sourceCommit: input.sourceCommit,
      targetCommit: input.targetCommit,
      status: failure ? (blocked ? 'blocked' : 'failed') : 'blocked',
      failure,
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
  return { exitCode: status === 'blocked' ? 2 : 1, status, result: null, outputPath, failure };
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
