import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  inspectModelPlan,
  runCase,
  validateInput,
} from '../full-flow-delivery.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const example = JSON.parse(await readFile(
  path.resolve(directory, '..', 'examples', 'full-flow-delivery.json'), 'utf8'));
const apphostName = process.platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';
const hash = 'a'.repeat(64);

function ok(body, status = 200) {
  return record(JSON.stringify({ status, body }));
}

function record(stdout = '', exitCode = 0, extra = {}) {
  const now = new Date().toISOString();
  return {
    startedAt: now,
    completedAt: now,
    durationMs: 0,
    exitCode,
    signal: null,
    stdout,
    stderr: '',
    timedOut: false,
    error: null,
    ...extra,
  };
}

function plan(prohibited = false) {
  const title = prohibited ? 'Write the final report' : 'Describe the synthetic task';
  return {
    id: example.expectedTask.workPlanId,
    workflowId: example.expectedWorkflow.workflowId,
    definitionRevision: example.expectedWorkflow.definitionRevision,
    catalogVersion: '1',
    items: [{
      id: 'plan-item-1',
      workflowStepId: 'workflow-step-1',
      title,
      task: title,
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

function completedDispatch(input, claimId) {
  const task = input.expectedTask;
  const output = 'synthetic child output';
  const outputSha256 = createHash('sha256').update(output).digest('hex');
  const receipt = {
    contractVersion: 1,
    requestSha256: hash,
    promptSha256: hash,
    workPlanId: task.workPlanId,
    associationId: task.associationId,
    childSessionId: 'child-session-1',
    outputSha256,
    assistantMaterial: {
      eventId: 'b3f1d6b7-a40a-4ed0-953d-3c7f0e8dd421',
      kind: 'turnContent',
      contentSha256: outputSha256,
    },
    registrationSha256: hash,
    sourceSha256: hash,
    executionFence: 1,
    modelSelectionReference: input.expectedSelection.modelSelectionReference,
    modelSourceMode: 'byok',
    modelId: input.expectedSelection.modelId,
    acceptedSelectionHash: hash,
    workItemBindingSha256: hash,
    usageEventIds: ['c4a0c3bb-4d1e-4c7d-a1bb-bc758b35de2b'],
  };
  return {
    workPlanId: task.workPlanId,
    decisionStateVersion: 1,
    checkpointRevision: 1,
    dispatchedAssociationIds: [task.associationId],
    unavailableExecutorStepIds: [],
    failedDependencyIds: [],
    isComplete: true,
    completedResults: { [task.associationId]: 'synthetic output' },
    wallTimeLimitReached: false,
    childRuntimeStartup: {},
    completionEvidence: [receipt],
    taskCompletion: {
      state: 'completed',
      taskId: task.taskId,
      taskRevision: task.revision,
      claimTaskRevision: task.revision,
      claimId,
      taskContentSha256: hash,
      runId: input.target.runId,
      rootSessionId: input.target.sessionId,
      acceptedSelectionHash: hash,
      executionFence: 1,
      workPlanId: task.workPlanId,
      workflowId: task.workflowId,
      definitionRevision: task.definitionRevision,
      associationId: task.associationId,
      childSessionId: receipt.childSessionId,
      childOutputSha256: outputSha256,
      childReceiptSha256: hash,
      checkpointId: 'checkpoint-1',
      checkpointRevision: 1,
      decisionStateVersion: 1,
      outputSetSha256: hash,
      outputWitnessProofSha256: hash,
    },
  };
}

function turnDescription() {
  return {
    operationId: 'readSessionTurnContent',
    method: 'GET',
    path: '/api/v1/projects/{projectId}/runs/{runId}/sessions/{sessionId}/turns/{eventId}',
    requestBody: { required: false },
    parameters: ['projectId', 'runId', 'sessionId', 'eventId'].map(name => ({
      name,
      in: 'path',
      required: true,
      schema: name === 'eventId' ? { type: 'string', format: 'uuid' } : { type: 'string' },
    })),
    responses: { 200: { content: { 'application/json': {
      schema: { $ref: '#/components/schemas/SessionTurnContent' },
    } } } },
  };
}

function operationIds() {
  return [
    'getAuthorizationContext', 'getRunSelection', 'getProjectCastingProposal', 'exportProjectCasting',
    'getProject', 'readProjectBacklog', 'readDecisions', 'readExecutionPlan',
    'sendProjectRunMessage', 'readProjectRunMessageCompletion',
    'readProjectWorkflowGenerationResult',
    'readSessionTurnContent', 'setProjectBacklogTaskState', 'claimBacklogTask',
    'dispatchCoordinatorExecution', 'readRunUsage', 'cancelProjectRun',
    'readRunStatus', 'listProjectCastingProposals', 'rejectProjectCastingProposal',
    'updateProject',
  ].map(operationId => ({ operationId }));
}

function fakeRunner(input, options = {}) {
  const calls = [];
  const sendBodies = [];
  let sendAttempts = 0;
  let archived = false;
  const modelPlan = plan(options.prohibited);
  const reply = JSON.stringify(options.wrongPlan
    ? { ...modelPlan, id: 'different-plan-id' }
    : modelPlan);
  const outputSha256 = createHash('sha256').update(reply).digest('hex');
  const claimId = 'd18fcb55-cd20-4ac7-a1de-a01b37a1aa82';
  const runner = (_cliPath, args, env, timeoutMs) => {
    calls.push({ args: [...args], env, timeoutMs });
    if (args[0] === '--version') return record('1.1.0\n');
    if (args[0] === '--help') {
      return record('agentweaver api invoke readSessionTurnContent --turn-content-sha256\n');
    }
    if (args[0] === 'api' && args[1] === 'operations') {
      return record(JSON.stringify(operationIds()));
    }
    if (args[0] === 'api' && args[1] === 'describe') return record(JSON.stringify(turnDescription()));
    if (args[0] === 'auth' && args[1] === 'status') {
      const bound = args.includes('projects.orchestrator');
      if (bound && options.missingSignIn) return record(JSON.stringify({ isSignedIn: false }));
      return record(JSON.stringify({
        isSignedIn: true,
        tenantId: input.target.tenantId,
        projectId: bound ? input.target.projectId : null,
        runId: bound ? input.target.runId : null,
      }));
    }
    const operation = args[0] === 'api' && args[1] === 'invoke' ? args[2] : null;
    if (operation === 'sendProjectRunMessage') {
      sendBodies.push(args.at(args.indexOf('--body') + 1));
      sendAttempts += 1;
      if (options.loseFirstSend && sendAttempts === 1) {
        return record('', 1, { timedOut: true, error: 'lost response' });
      }
      return ok({
        ownerMessageId: '11faff4e-d4c8-4e67-8d7b-8c2afbf4ec4c',
        messageId: 'a9ca8b1f-4ee2-4af5-a4c7-14aee43d1a11',
        threadId: '3f3cb4d1-50dc-4eb1-926d-c568f450b01b',
        threadSequence: 1,
        projectId: input.target.projectId,
        runId: input.target.runId,
        rootSessionId: input.target.sessionId,
        recipientSessionId: input.target.sessionId,
        status: 'accepted',
        sender: { issuer: 'issuer', subject: input.expectedActorId },
      });
    }
    switch (operation) {
      case 'getAuthorizationContext':
        return ok({ contractVersion: 1, actorId: input.expectedActorId,
          tenantId: input.target.tenantId, effectiveAuthority: [] });
      case 'getRunSelection':
        return ok({
          projectId: input.target.projectId,
          runId: input.target.runId,
          projectConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
          modelSelection: {
            reference: input.expectedSelection.modelSelectionReference,
            modelBindingPin: { modelId: input.expectedSelection.modelId },
          },
          runLimits: {
            ...input.expectedSelection.runLimits,
            spendBudgets: [{
              budgetId: 'accepted-run-budget',
              revision: 1,
              scope: 'run',
              meterSource: 'byok.tokens',
              unit: 'USD',
              hardLimit: 5,
              reservePerDispatch: 0.5,
            }],
          },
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
          contentDigest: input.expectedCasting.contentSha256,
        });
      case 'readProjectWorkflowGenerationResult':
        return ok({
          jobId: input.expectedWorkflow.jobId,
          artifactId: input.expectedWorkflow.artifactId,
          workflowDefinition: {
            id: input.expectedWorkflow.workflowId,
            revision: input.expectedWorkflow.definitionRevision,
          },
          definitionSha256: input.expectedWorkflow.definitionSha256,
          configurationRevision: input.expectedSelection.projectConfigurationRevision,
          acceptedSelectionHash: hash,
          nativeCompletion: { acceptedSelectionHash: hash },
        });
      case 'readDecisions':
        return ok({
          stateVersion: 1,
          executionFence: 1,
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
          acceptedSelectionHash: hash,
          executionFence: 1,
          decisionStateVersion: 1,
          workPlan: {
            workflow: { definition: {
              id: input.expectedWorkflow.workflowId,
              revision: input.expectedWorkflow.definitionRevision,
            } },
            plan: modelPlan,
          },
          savedPlanFingerprint: { version: 1, sha256: hash },
        });
      case 'readProjectBacklog':
        return ok({
          projectId: input.target.projectId,
          revision: input.expectedTask.graphRevision,
          tasks: [{
            reference: { projectId: input.target.projectId, taskId: input.expectedTask.taskId },
            revision: input.expectedTask.revision,
            state: 'backlog',
            isArchived: false,
            title: input.expectedTask.title,
            description: input.expectedTask.description,
            lifecycle: 'open',
          }],
        });
      case 'readProjectRunMessageCompletion':
        return ok({
          messageId: 'a9ca8b1f-4ee2-4af5-a4c7-14aee43d1a11',
          completion: {
            requestId: 'a9ca8b1f-4ee2-4af5-a4c7-14aee43d1a11',
            promptSha256: createHash('sha256').update(JSON.parse(sendBodies.at(-1)).text).digest('hex'),
            outputSha256,
            acceptedSelectionHash: hash,
            modelSelectionReference: input.expectedSelection.modelSelectionReference,
            modelId: input.expectedSelection.modelId,
            assistantMaterial: {
              eventId: '7df6d745-303e-4ef7-bb20-4c92b7eb4dc5',
            },
            usageEventIds: ['ef31f9d7-9e4a-4e2e-a887-4ed72ed4e19f'],
          },
        });
      case 'readSessionTurnContent':
        if (args.some(value => value === 'sessionId=child-session-1')) {
          return ok({
            eventId: 'b3f1d6b7-a40a-4ed0-953d-3c7f0e8dd421',
            identity: {
              projectId: input.target.projectId,
              runId: input.target.runId,
              sessionId: 'child-session-1',
            },
            text: 'synthetic child output',
          });
        }
        return ok({
          eventId: '7df6d745-303e-4ef7-bb20-4c92b7eb4dc5',
          identity: {
            projectId: input.target.projectId,
            runId: input.target.runId,
            sessionId: input.target.sessionId,
          },
          text: reply,
        });
      case 'setProjectBacklogTaskState':
        return ok({
          revision: input.expectedTask.graphRevision + 1,
          tasks: [{
            reference: { projectId: input.target.projectId, taskId: input.expectedTask.taskId },
            revision: input.expectedTask.revision + 1,
            state: 'ready',
          }],
        });
      case 'claimBacklogTask':
        return ok({
          task: { projectId: input.target.projectId, taskId: input.expectedTask.taskId },
          taskRevision: input.expectedTask.revision + 1,
          claimId,
          phase: 'confirmed',
          runId: input.target.runId,
          rootSessionId: input.target.sessionId,
          selectionHash: hash,
          executionFence: 1,
          decisionStateVersion: 1,
        });
      case 'dispatchCoordinatorExecution': {
        const dispatch = completedDispatch(input, claimId);
        dispatch.taskCompletion.taskRevision += 1;
        dispatch.taskCompletion.claimTaskRevision += 1;
        return ok(dispatch);
      }
      case 'readRunUsage':
        return ok({
          projectId: input.target.projectId,
          runId: input.target.runId,
          events: 1,
          isFullyPriced: true,
          agents: [],
          amounts: [{
            meterSource: 'byok.tokens',
            unit: 'USD',
            amount: 1.25,
            pricedEvents: 1,
            unpricedEvents: 0,
          }],
        });
      case 'cancelProjectRun':
        return ok({ runId: input.target.runId, state: 'cancelled', cancelledAt: null, alreadyTerminal: false });
      case 'readRunStatus':
        return ok({
          projectId: input.target.projectId,
          runId: input.target.runId,
          executionState: 'cancelled',
          runtimeCleanup: { state: 'complete', total: 1, pending: 0, complete: 1 },
        });
      case 'listProjectCastingProposals':
        return ok([]);
      case 'getProject':
        return ok({
          projectId: input.target.projectId,
          name: 'full-flow-case',
          state: archived ? 'archived' : 'active',
          revision: archived ? 2 : 1,
        });
      case 'updateProject':
        archived = true;
        return ok({
          projectId: input.target.projectId,
          name: 'full-flow-case',
          state: 'archived',
          revision: 2,
        });
      default:
        return record(`Unhandled operation ${operation}`, 1);
    }
  };
  return { runner, calls, sendBodies };
}

async function withCase(callback) {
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
    await callback({
      input,
      inputPath,
      cliPath,
      outputPath: path.join(scratch, 'evidence'),
      env: { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
    });
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
}

test('rejects a prohibited last model-plan item before dispatch', async () => {
  await withCase(async context => {
    const fake = fakeRunner(context.input, { prohibited: true });
    const outcome = await runCase(
      { inputPath: context.inputPath, outputPath: context.outputPath },
      context.env,
      { runCommand: fake.runner, clock: (() => {
        let value = 1;
        return () => value++;
      })(), sleep: async () => {} },
    );
    assert.equal(outcome.status, 'failed');
    assert.equal(fake.calls.filter(call => call.args[2] === 'dispatchCoordinatorExecution').length, 0);
  });
});

test('replays a lost root-message response with the same key and creates one dispatch', async () => {
  await withCase(async context => {
    const fake = fakeRunner(context.input, { loseFirstSend: true });
    let now = 1;
    const outcome = await runCase(
      { inputPath: context.inputPath, outputPath: context.outputPath },
      context.env,
      { runCommand: fake.runner, clock: () => now++, sleep: async () => {} },
    );
    assert.equal(outcome.status, 'passed');
    const sends = fake.calls.filter(call => call.args[2] === 'sendProjectRunMessage');
    assert.equal(sends.length, 2);
    assert.deepEqual(sends[0].args, sends[1].args);
    assert.equal(fake.calls.filter(call => call.args[2] === 'dispatchCoordinatorExecution').length, 1);
    assert.match(JSON.stringify(outcome.result), /accepted-run-budget/);
    assert.equal(outcome.result.cleanup.status, 'complete');
    assert.equal(outcome.result.cleanup.run.runtimeCleanup.pending, 0);
    assert.equal(outcome.result.cleanup.projectState, 'archived');
  });
});

test('rejects a reply with the wrong saved plan identity before dispatch', async () => {
  await withCase(async context => {
    const fake = fakeRunner(context.input, { wrongPlan: true });
    const outcome = await runCase(
      { inputPath: context.inputPath, outputPath: context.outputPath },
      context.env,
      { runCommand: fake.runner, sleep: async () => {} },
    );
    assert.equal(outcome.status, 'failed');
    assert.equal(fake.calls.filter(call => call.args[2] === 'dispatchCoordinatorExecution').length, 0);
  });
});

test('missing sign-in blocks with zero protected writes', async () => {
  await withCase(async context => {
    const fake = fakeRunner(context.input, { missingSignIn: true });
    const outcome = await runCase(
      { inputPath: context.inputPath, outputPath: context.outputPath },
      context.env,
      { runCommand: fake.runner },
    );
    assert.equal(outcome.status, 'blocked');
    assert.equal(outcome.exitCode, 2);
    const protectedOperations = new Set([
      'sendProjectRunMessage', 'setProjectBacklogTaskState', 'claimBacklogTask',
      'dispatchCoordinatorExecution', 'cancelProjectRun', 'rejectProjectCastingProposal',
      'updateProject',
    ]);
    assert.equal(fake.calls.filter(call => protectedOperations.has(call.args[2])).length, 0);
  });
});

test('inspects every plan item and rejects a prohibited final item', () => {
  const candidate = plan(true);
  assert.throws(() => inspectModelPlan(JSON.stringify(candidate)), /prohibited plan item/);
});
