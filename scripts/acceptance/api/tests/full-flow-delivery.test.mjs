import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  buildPrompt,
  inspectModelPlan,
  pollExactCompletion,
  requireModelPlanCorrelation,
  runCase,
  validateInput,
} from '../full-flow-delivery.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const example = JSON.parse(await readFile(
  path.resolve(directory, '..', 'examples', 'full-flow-delivery.json'), 'utf8'));
const apphostName = process.platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';

const requiredOperations = [
  'getAuthorizationContext', 'getRunSelection', 'getProjectCastingProposal', 'exportProjectCasting',
  'getProject', 'readProjectBacklog', 'readDecisions', 'readExecutionPlan',
  'readProjectWorkflowGenerationResult', 'readSessionTurnContent',
  'setProjectBacklogTaskState', 'claimBacklogTask', 'dispatchCoordinatorExecution',
  'readRunUsage', 'cancelProjectRun', 'readRunStatus', 'listProjectCastingProposals',
  'rejectProjectCastingProposal', 'updateProject', 'proposeWorkPlan', 'answerGate',
  'sendProjectRunMessage', 'readProjectRunMessageCompletion',
];

function workflow() {
  return {
    id: example.expectedWorkflow.workflowId,
    revision: example.expectedWorkflow.definitionRevision,
    catalogVersion: '1',
    steps: [{
      id: 'workflow-step-1',
      mode: 'open',
      allowedRoles: ['coordinator'],
      allowedPhases: ['complete'],
      fixedWork: null,
      platformGate: null,
      buildTestCommand: null,
    }, {
      id: 'workflow-step-2',
      mode: 'open',
      allowedRoles: ['coordinator'],
      allowedPhases: ['complete'],
      fixedWork: null,
      platformGate: null,
      buildTestCommand: null,
    }],
  };
}

function modelPlan(finalTitle = 'Describe the synthetic task') {
  return {
    id: example.expectedTask.workPlanId,
    workflowId: example.expectedWorkflow.workflowId,
    definitionRevision: example.expectedWorkflow.definitionRevision,
    catalogVersion: '1',
    items: [{
      id: 'plan-item-1',
      workflowStepId: 'workflow-step-1',
      title: 'Describe the synthetic task',
      task: 'Describe the synthetic task',
      roleId: 'coordinator',
      agentId: 'coordinator',
      phase: 'complete',
      modelSelectionReference: example.expectedSelection.modelSelectionReference,
      isolationProviderId: null,
      isolationChoice: 'none',
      dependsOn: [],
      declaredOutputs: ['summary'],
    }, {
      id: 'plan-item-2',
      workflowStepId: 'workflow-step-2',
      title: finalTitle,
      task: finalTitle,
      roleId: 'coordinator',
      agentId: 'coordinator',
      phase: 'complete',
      modelSelectionReference: example.expectedSelection.modelSelectionReference,
      isolationProviderId: null,
      isolationChoice: 'none',
      dependsOn: [],
      declaredOutputs: ['summary'],
    }],
  };
}

function record(stdout = '', exitCode = 0) {
  const timestamp = new Date().toISOString();
  return {
    startedAt: timestamp,
    completedAt: timestamp,
    durationMs: 0,
    exitCode,
    signal: null,
    stdout,
    stderr: '',
    timedOut: false,
    error: null,
  };
}

function ok(body) {
  return record(JSON.stringify({ status: 200, body }));
}

test('normalizes verified digest casing at input validation', () => {
  const input = validateInput({
    ...example,
    apphostSha256: 'A'.repeat(64),
    expectedCasting: { ...example.expectedCasting, contentSha256: 'A'.repeat(64) },
    expectedWorkflow: { ...example.expectedWorkflow, definitionSha256: 'B'.repeat(64) },
  });
  assert.equal(input.apphostSha256, 'a'.repeat(64));
  assert.equal(input.expectedCasting.contentSha256, 'a'.repeat(64));
  assert.equal(input.expectedWorkflow.definitionSha256, 'b'.repeat(64));
});

test('resolves and inspects every plan item, including the final item', () => {
  assert.deepEqual(inspectModelPlan(JSON.stringify(modelPlan()), workflow()), modelPlan());
  assert.throws(
    () => inspectModelPlan(JSON.stringify(modelPlan('Write the final report')), workflow()),
    /prohibited plan item/);
  assert.throws(
    () => inspectModelPlan(JSON.stringify({
      ...modelPlan(),
      items: modelPlan().items.map(item => item.id === 'plan-item-2'
        ? { ...item, workflowStepId: 'unknown-step' }
        : item),
    }), workflow()),
    /prohibited plan item/);
});

test('rejects fixed, platform, and build-test workflow steps', () => {
  for (const field of ['fixedWork', 'platformGate', 'buildTestCommand']) {
    const candidate = workflow();
    candidate.steps[1][field] = field === 'fixedWork' ? {} : 'buildTest';
    assert.throws(
      () => inspectModelPlan(JSON.stringify(modelPlan()), candidate),
      /prohibited plan item/);
  }
});

test('builds the prompt from the exact saved outcome, workflow, and task', () => {
  const outcomeSpec = {
    id: 'outcome-1',
    goal: 'Describe the saved task.',
    desiredOutcome: 'One exact model plan.',
    scope: 'One synthetic task.',
    assumptions: [],
    clarifyingQuestions: [],
  };
  const task = {
    reference: { taskId: example.expectedTask.taskId },
    title: example.expectedTask.title,
    description: example.expectedTask.description,
  };
  const prompt = buildPrompt(example, { outcomeSpec }, workflow(), task);
  assert.match(prompt, /"id":"outcome-1"/);
  assert.match(prompt, /"workflowId":"WORKFLOW_ID"/);
  assert.match(prompt, /"taskId":"TASK_ID"/);
});

test('blocks Events admission without a real model-plan correlation operation', () => {
  assert.throws(
    () => requireModelPlanCorrelation(),
    /Events root-message admission is not a substitute/);
});

test('polls a pending completion when the CLI reports HTTP 404 with exit code one', async () => {
  const responses = [
    { status: 404, exitCode: 1 },
    { status: 200, exitCode: 0, body: { requestId: randomUUID() } },
  ];
  let now = 1;
  const result = await pollExactCompletion(
    async () => responses.shift(),
    async () => {},
    () => now++,
  );
  assert.equal(result.requestId.length, 36);
});

test('blocks the controlled case before any protected write when correlation is absent', async () => {
  const scratch = path.join(directory, `.full-flow-${randomUUID()}`);
  await mkdir(scratch);
  try {
    const cliPath = path.join(scratch, apphostName);
    await writeFile(cliPath, 'controlled native apphost');
    const input = validateInput({
      ...example,
      apphostSha256: createHash('sha256').update(await readFile(cliPath)).digest('hex'),
    });
    const inputPath = path.join(scratch, 'case.json');
    await writeFile(inputPath, JSON.stringify(input));
    const calls = [];
    const runner = (_cliPath, args) => {
      calls.push([...args]);
      if (args[0] === '--version') return record('1.1.0\n');
      if (args[0] === '--help') return record('agentweaver\n');
      if (args[0] === 'api' && args[1] === 'operations') {
        return record(JSON.stringify(requiredOperations.map(operationId => ({ operationId }))));
      }
      if (args[0] === 'auth' && args[1] === 'status') {
        const bound = args.includes('projects.orchestrator');
        return record(JSON.stringify({
          isSignedIn: true,
          tenantId: input.target.tenantId,
          projectId: bound ? input.target.projectId : null,
          runId: bound ? input.target.runId : null,
        }));
      }
      if (args[0] === 'api' && args[1] === 'invoke') {
        const operation = args[2];
        switch (operation) {
          case 'getAuthorizationContext':
            return ok({
              contractVersion: 1,
              actorId: input.expectedActorId,
              tenantId: input.target.tenantId,
              boundProjectId: args.includes('projects.admin') ? null : input.target.projectId,
              boundRunId: args.includes('projects.admin') ? null : input.target.runId,
              effectiveAuthority: args.includes('projects.admin') ? [{
                resourceType: 'project',
                resourceId: input.target.projectId,
                permissions: [{ permission: 'writeProjects', roleRevision: 1 }],
              }] : [],
            });
          case 'getProject':
            return ok({
              projectId: input.target.projectId,
              name: 'full-flow-case',
              state: 'active',
              revision: 1,
              effectiveRoles: [{
                resourceType: 'project',
                resourceId: input.target.projectId,
                role: 'owner',
              }],
            });
          case 'getRunSelection':
            return ok({
              projectId: input.target.projectId,
              runId: input.target.runId,
              projectConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
              modelSelection: {
                reference: input.expectedSelection.modelSelectionReference,
                modelBindingPin: { modelId: input.expectedSelection.modelId },
              },
              runLimits: input.expectedSelection.runLimits,
            });
          case 'readProjectWorkflowGenerationResult':
            return ok({
              jobId: input.expectedWorkflow.jobId,
              artifactId: input.expectedWorkflow.artifactId,
              workflowDefinition: workflow(),
              definitionSha256: input.expectedWorkflow.definitionSha256.toUpperCase(),
              configurationRevision: input.expectedSelection.projectConfigurationRevision,
              acceptedSelectionHash: 'a'.repeat(64),
              nativeCompletion: { acceptedSelectionHash: 'A'.repeat(64) },
            });
          case 'getProjectCastingProposal':
            return ok({
              proposalId: input.expectedCasting.proposalId,
              projectId: input.target.projectId,
              draftRevision: 2,
              confirmedConfigurationRevision: input.expectedCasting.revision,
              state: 'confirmed',
            });
          case 'exportProjectCasting':
            return ok({
              sourceProjectId: input.target.projectId,
              contentDigest: input.expectedCasting.contentSha256.toUpperCase(),
            });
          case 'readDecisions':
            return ok({
              stateVersion: 1,
              outcomeConfirmed: true,
              workflowConfirmed: true,
              canDecompose: true,
              canDispatch: true,
              pendingGate: null,
            });
          case 'readExecutionPlan':
            return ok({
              session: {
                projectId: input.target.projectId,
                runId: input.target.runId,
                sessionId: input.target.sessionId,
              },
              executionFence: 1,
              decisionStateVersion: 1,
              workPlan: {
                workflow: { definition: workflow() },
                plan: modelPlan(),
              },
            });
          case 'readProjectBacklog':
            return ok({
              projectId: input.target.projectId,
              revision: input.expectedTask.graphRevision,
              tasks: [{
                reference: { taskId: input.expectedTask.taskId },
                revision: input.expectedTask.revision,
                title: input.expectedTask.title,
                description: input.expectedTask.description,
                lifecycle: 'open',
                isArchived: false,
              }],
            });
          default:
            return record(`Unexpected operation ${operation}`, 1);
        }
      }
      return record('unexpected command', 1);
    };
    const outcome = await runCase(
      { inputPath, outputPath: path.join(scratch, 'evidence') },
      { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
      { runCommand: runner },
    );
    assert.equal(outcome.status, 'blocked');
    assert.equal(outcome.exitCode, 2);
    assert.equal(calls.some(args => [
      'sendProjectRunMessage', 'setProjectBacklogTaskState', 'claimBacklogTask',
      'dispatchCoordinatorExecution', 'cancelProjectRun', 'updateProject',
    ].includes(args[2])), false);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});
