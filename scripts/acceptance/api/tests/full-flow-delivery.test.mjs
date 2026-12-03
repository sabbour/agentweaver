import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  inspectModelPlan,
  pollExactCompletion,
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
  'formulateCastingProposal', 'confirmProjectCastingProposal',
  'proposeOutcomeSpec', 'generateProjectWorkflow',
  'readProjectWorkflowGenerationJob', 'readProjectWorkflowGenerationResult',
  'selectWorkflow', 'captureBacklogTask', 'generateProjectWorkPlan',
  'readProjectWorkPlanGenerationJob',
  'readProjectWorkPlanGenerationResult', 'readSessionTurnContent',
  'setProjectBacklogTaskState', 'claimBacklogTask', 'dispatchCoordinatorExecution',
  'readRunUsage', 'cancelProjectRun', 'readRunStatus', 'listProjectCastingProposals',
  'rejectProjectCastingProposal', 'updateProject', 'proposeWorkPlan', 'answerGate',
  'sendProjectRunMessage', 'readProjectRunMessageCompletion',
];

function workflow() {
  return {
    id: 'WORKFLOW_ID',
    revision: '1',
    catalogVersion: '1',
    steps: [{
      id: 'workflow-step-1',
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
    id: 'WORK_PLAN_ID',
    workflowId: workflow().id,
    definitionRevision: workflow().revision,
    catalogVersion: '1',
    items: [{
      id: 'plan-item-1',
      workflowStepId: 'workflow-step-1',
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
  });
  assert.equal(input.apphostSha256, 'a'.repeat(64));
});

test('resolves and inspects every plan item, including the final item', () => {
  assert.deepEqual(inspectModelPlan(JSON.stringify(modelPlan()), workflow()), modelPlan());
  assert.throws(
    () => inspectModelPlan(JSON.stringify(modelPlan('Write the final report')), workflow()),
    /prohibited plan item/);
  assert.throws(
    () => inspectModelPlan(JSON.stringify({
      ...modelPlan(),
      items: modelPlan().items.map(item => ({ ...item, workflowStepId: 'unknown-step' })),
    }), workflow()),
    /prohibited plan item/);
});

test('rejects fixed, platform, and build-test workflow steps', () => {
  for (const field of ['fixedWork', 'platformGate', 'buildTestCommand']) {
    const candidate = workflow();
    candidate.steps[0][field] = field === 'fixedWork' ? {} : 'buildTest';
    assert.throws(
      () => inspectModelPlan(JSON.stringify(modelPlan()), candidate),
      /non-model step/);
  }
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

test('invalid cancellation actor or grant blocks before protected work', async t => {
  for (const failure of ['actor', 'grant']) {
    await t.test(failure, async () => {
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
        const bound = args.includes('--project-id');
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
            {
            const cancellation = args.includes('projects.orchestrator') && !args.includes('--project-id');
            return ok({
              contractVersion: 1,
              actorId: cancellation && failure === 'actor'
                ? 'different-actor'
                : input.expectedActorId,
              tenantId: input.target.tenantId,
              boundProjectId: args.includes('--project-id') ? input.target.projectId : null,
              boundRunId: args.includes('--run-id') ? input.target.runId : null,
              effectiveAuthority: args.includes('projects.admin') ? [{
                resourceType: 'project',
                resourceId: input.target.projectId,
                permissions: [{ permission: 'writeProjects', roleRevision: 1 }],
              }] : cancellation ? [{
                resourceType: 'project',
                resourceId: input.target.projectId,
                permissions: [{
                  permission: failure === 'grant' ? 'readRunSelection' : 'cancelRun',
                  roleRevision: 1,
                }],
              }] : [],
            });
            }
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
              jobId: randomUUID(),
              artifactId: randomUUID(),
              workflowDefinition: workflow(),
              definitionSha256: 'b'.repeat(64),
              configurationRevision: input.expectedSelection.projectConfigurationRevision,
              acceptedSelectionHash: 'a'.repeat(64),
              nativeCompletion: { acceptedSelectionHash: 'A'.repeat(64) },
            });
          case 'getProjectCastingProposal':
            return ok({
              proposalId: randomUUID(),
              projectId: input.target.projectId,
              draftRevision: 2,
              confirmedConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
              state: 'confirmed',
            });
          case 'exportProjectCasting':
            return ok({
              sourceProjectId: input.target.projectId,
              contentDigest: 'c'.repeat(64),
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
        case 'readProjectWorkflowGenerationJob':
            return ok({
              jobId: workflowJobId,
              projectId: input.target.projectId,
              runId: input.target.runId,
              sessionId: input.target.sessionId,
              status: 'running',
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
      'formulateCastingProposal', 'sendProjectRunMessage', 'setProjectBacklogTaskState', 'claimBacklogTask',
      'dispatchCoordinatorExecution', 'cancelProjectRun', 'updateProject',
    ].includes(args[2])), false);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
    });
  }
});

test('runs the controlled casting-to-completion journey and exact cleanup', async () => {
  const scratch = path.join(directory, `.full-flow-journey-${randomUUID()}`);
  await mkdir(scratch);
  try {
    const cliPath = path.join(scratch, apphostName);
    await writeFile(cliPath, 'controlled full journey apphost');
    const input = validateInput({
      ...example,
      apphostSha256: createHash('sha256').update(await readFile(cliPath)).digest('hex'),
    });
    const inputPath = path.join(scratch, 'case.json');
    await writeFile(inputPath, JSON.stringify(input));
    const calls = [];
    const proposalId = randomUUID();
    const workflowJobId = randomUUID();
    const artifactId = randomUUID();
    const planJobId = randomUUID();
    const planEventId = randomUUID();
    const childEventId = randomUUID();
    const claimId = randomUUID();
    const planRequestId = randomUUID();
    const definitionSha256 = 'b'.repeat(64);
    const acceptedSelectionHash = 'a'.repeat(64);
    const planText = JSON.stringify(modelPlan());
    const childText = JSON.stringify({ summary: 'The synthetic task was described.' });
    const planOutputSha256 = createHash('sha256').update(planText).digest('hex');
    const childOutputSha256 = createHash('sha256').update(childText).digest('hex');
    const workflowDefinition = workflow();
    const durablePlan = {
      ...modelPlan(),
      denyAllTools: true,
      textOnlyGenerationJobId: planJobId,
    };
    let decisionVersion = 1;
    let phase = 'initial';
    let graphRevision = 1;
    let taskRevision = 1;
    let taskState = null;
    let archived = false;
    let planSubmissions = 0;
    const planIdempotencyKeys = [];

    const graph = () => ({
      projectId: input.target.projectId,
      revision: graphRevision,
      tasks: taskState === null ? [] : [{
        reference: { taskId: input.expectedTask.taskId },
        revision: taskRevision,
        title: input.expectedTask.title,
        description: input.expectedTask.description,
        state: taskState,
        lifecycle: 'open',
        isArchived: false,
      }],
      dependencies: [],
    });
    const decision = () => ({
      stateVersion: decisionVersion,
      outcomeConfirmed: ['outcome-confirmed', 'workflow-confirmed', 'plan-confirmed'].includes(phase),
      workflowConfirmed: ['workflow-confirmed', 'plan-confirmed'].includes(phase),
      canDecompose: phase === 'workflow-confirmed' || phase === 'plan-confirmed',
      canDispatch: phase === 'plan-confirmed',
      pendingGate: null,
    });
    const runner = (_cliPath, args) => {
      calls.push([...args]);
      if (args[0] === '--version') return record('1.1.0\n');
      if (args[0] === '--help') return record('agentweaver\n');
      if (args[0] === 'api' && args[1] === 'operations') {
        return record(JSON.stringify(requiredOperations.map(operationId => ({ operationId }))));
      }
      if (args[0] === 'auth' && args[1] === 'status') {
        const bound = args.includes('--project-id');
        return record(JSON.stringify({
          isSignedIn: true,
          tenantId: input.target.tenantId,
          projectId: bound ? input.target.projectId : null,
          runId: bound ? input.target.runId : null,
        }));
      }
      const operation = args[2];
      switch (operation) {
        case 'getAuthorizationContext': {
          const admin = args.includes('projects.admin');
          const cancellation = !admin && !args.includes('--project-id');
          return ok({
            contractVersion: 1,
            actorId: input.expectedActorId,
            tenantId: input.target.tenantId,
            boundProjectId: args.includes('--project-id') ? input.target.projectId : null,
            boundRunId: args.includes('--run-id') ? input.target.runId : null,
            effectiveAuthority: admin ? [{
              resourceType: 'project',
              resourceId: input.target.projectId,
              permissions: [{ permission: 'writeProjects', roleRevision: 1 }],
            }] : cancellation ? [{
              resourceType: 'project',
              resourceId: input.target.projectId,
              permissions: [{ permission: 'cancelRun', roleRevision: 1 }],
            }] : [],
          });
        }
        case 'getProject':
          return ok({
            projectId: input.target.projectId,
            name: 'full-flow-case',
            state: archived ? 'archived' : 'active',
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
              sourceMode: 'byok',
              modelBindingPin: {
                sourceMode: 'byok',
                modelSelectionReference: input.expectedSelection.modelSelectionReference,
                modelId: input.expectedSelection.modelId,
              },
            },
            runLimits: {
              ...input.expectedSelection.runLimits,
              spendBudgets: [],
            },
          });
        case 'formulateCastingProposal':
          return ok({
            proposalId,
            projectId: input.target.projectId,
            draftRevision: 1,
            state: 'pending',
            confirmedConfigurationRevision: 0,
          });
        case 'confirmProjectCastingProposal':
          return ok({
            proposalId,
            projectId: input.target.projectId,
            draftRevision: 1,
            confirmedConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
            state: 'confirmed',
            contentSha256: 'c'.repeat(64),
          });
        case 'getProjectCastingProposal':
          return ok({
            proposalId,
            projectId: input.target.projectId,
            draftRevision: 1,
            confirmedConfigurationRevision: input.expectedSelection.projectConfigurationRevision,
            state: 'confirmed',
            contentSha256: 'c'.repeat(64),
          });
        case 'exportProjectCasting':
          return ok({ sourceProjectId: input.target.projectId, contentDigest: 'c'.repeat(64) });
        case 'readDecisions':
          return ok(decision());
        case 'proposeOutcomeSpec':
          decisionVersion += 1;
          return ok({
            ...decision(),
            accepted: true,
            pendingGate: {
              kind: 'outcomeConfirmation',
              requestId: randomUUID(),
              authorizedActorId: input.expectedActorId,
              allowedChoices: ['approve'],
            },
          });
        case 'generateProjectWorkflow':
          return record(JSON.stringify({
            status: 202,
            body: {
              jobId: workflowJobId,
              status: 'queued',
              projectId: input.target.projectId,
              runId: input.target.runId,
              sessionId: input.target.sessionId,
            },
          }));
        case 'readProjectWorkflowGenerationJob':
          return ok({
            jobId: workflowJobId,
            projectId: input.target.projectId,
            runId: input.target.runId,
            sessionId: input.target.sessionId,
            status: 'running',
          });
        case 'readProjectWorkflowGenerationResult':
          return ok({
            jobId: workflowJobId,
            artifactId,
            workflowDefinition,
            definitionSha256,
            configurationRevision: input.expectedSelection.projectConfigurationRevision,
            acceptedSelectionHash,
            nativeCompletion: {
              acceptedSelectionHash,
            },
          });
        case 'selectWorkflow':
          decisionVersion += 1;
          phase = 'outcome-confirmed';
          return ok({
            ...decision(),
            accepted: true,
            pendingGate: {
              kind: 'generatedWorkflowConfirmation',
              requestId: randomUUID(),
              authorizedActorId: input.expectedActorId,
            },
          });
        case 'answerGate': {
          const wasWorkflow = phase === 'outcome-confirmed';
          const wasPlan = phase === 'workflow-confirmed';
          decisionVersion += 1;
          if (phase === 'initial') phase = 'outcome-confirmed';
          else if (wasWorkflow) phase = 'workflow-confirmed';
          else if (wasPlan) phase = 'plan-confirmed';
          return ok({ ...decision(), accepted: true });
        }
        case 'readProjectBacklog':
          return ok(graph());
        case 'captureBacklogTask':
          graphRevision += 1;
          taskState = 'backlog';
          return ok(graph());
        case 'generateProjectWorkPlan':
          planSubmissions += 1;
          planIdempotencyKeys.push(
            args.find(value => value.startsWith('Idempotency-Key='))?.slice('Idempotency-Key='.length));
          if (planSubmissions === 1) return record('lost response', 1);
          return record(JSON.stringify({
            status: 202,
            body: {
              jobId: planJobId,
              status: 'queued',
              projectId: input.target.projectId,
              runId: input.target.runId,
              sessionId: input.target.sessionId,
            },
          }));
        case 'readProjectWorkPlanGenerationResult':
          return ok({
            jobId: planJobId,
            workflowJobId,
            taskId: input.expectedTask.taskId,
            taskRevision,
            plan: durablePlan,
            nativeCompletion: {
              requestId: planRequestId,
              modelSelectionReference: input.expectedSelection.modelSelectionReference,
              modelId: input.expectedSelection.modelId,
              acceptedSelectionHash,
              assistantMaterial: {
                eventId: planEventId,
                contentSha256: planOutputSha256,
              },
              promptSha256: 'd'.repeat(64),
              outputSha256: planOutputSha256,
            },
            acceptedSelectionHash,
            configurationRevision: input.expectedSelection.projectConfigurationRevision,
          });
        case 'readProjectWorkPlanGenerationJob':
          return ok({
            jobId: planJobId,
            projectId: input.target.projectId,
            runId: input.target.runId,
            sessionId: input.target.sessionId,
            status: 'running',
          });
        case 'readSessionTurnContent': {
          const eventId = args.find(value => value.startsWith('eventId='))?.slice(8);
          const isPlan = eventId?.toLowerCase() === planEventId.toLowerCase();
          return ok({
            eventId,
            text: isPlan ? planText : childText,
            identity: { sessionId: isPlan ? input.target.sessionId : 'child-session-1' },
          });
        }
        case 'proposeWorkPlan':
          decisionVersion += 1;
          phase = 'workflow-confirmed';
          return ok({
            ...decision(),
            accepted: true,
            pendingGate: {
              kind: 'workPlanConfirmation',
              requestId: randomUUID(),
              authorizedActorId: input.expectedActorId,
              allowedChoices: ['approve'],
            },
          });
        case 'readExecutionPlan':
          return ok({
            session: {
              projectId: input.target.projectId,
              runId: input.target.runId,
              sessionId: input.target.sessionId,
            },
            workPlan: { workflow: { definition: workflowDefinition }, plan: durablePlan },
            decisionStateVersion: decisionVersion,
            executionFence: 1,
          });
        case 'setProjectBacklogTaskState':
          graphRevision += 1;
          taskRevision += 1;
          taskState = 'ready';
          return ok(graph());
        case 'claimBacklogTask':
          taskState = 'claimed';
          return ok({
            task: { taskId: input.expectedTask.taskId },
            claimId,
            taskRevision,
            runId: input.target.runId,
            rootSessionId: input.target.sessionId,
          });
        case 'dispatchCoordinatorExecution':
          return ok({
            workPlanId: durablePlan.id,
            decisionStateVersion: decisionVersion,
            checkpointRevision: 1,
            isComplete: true,
            completionEvidence: [{
              contractVersion: 1,
              workPlanId: durablePlan.id,
              associationId: durablePlan.items[0].id,
              childSessionId: 'child-session-1',
              assistantMaterial: {
                kind: 'turnContent',
                eventId: childEventId,
                contentSha256: childOutputSha256,
              },
              outputSha256: childOutputSha256,
              requestSha256: '1'.repeat(64),
              promptSha256: '2'.repeat(64),
              registrationSha256: '3'.repeat(64),
              sourceSha256: '4'.repeat(64),
              executionFence: 1,
              modelSelectionReference: input.expectedSelection.modelSelectionReference,
              modelSourceMode: 'byok',
              modelId: input.expectedSelection.modelId,
              acceptedSelectionHash,
              workItemBindingSha256: '5'.repeat(64),
              usageEventIds: [randomUUID()],
            }],
            taskCompletion: {
              state: 'completed',
              taskId: input.expectedTask.taskId,
              taskRevision,
              claimTaskRevision: taskRevision,
              claimId,
              runId: input.target.runId,
              rootSessionId: input.target.sessionId,
              workPlanId: durablePlan.id,
              workflowId: workflowDefinition.id,
              definitionRevision: workflowDefinition.revision,
              associationId: durablePlan.items[0].id,
              decisionStateVersion: decisionVersion,
              checkpointRevision: 1,
              executionFence: 1,
              childSessionId: 'child-session-1',
              checkpointId: 'checkpoint-1',
              taskContentSha256: '6'.repeat(64),
              acceptedSelectionHash,
              childOutputSha256,
              outputSetSha256: '7'.repeat(64),
              outputWitnessProofSha256: '8'.repeat(64),
            },
          });
        case 'readRunUsage':
          return ok({
            projectId: input.target.projectId,
            runId: input.target.runId,
            isFullyPriced: true,
            events: 1,
            amounts: [{
              meterSource: 'byok.tokens',
              unit: 'USD',
              amount: 0.01,
              pricedEvents: 1,
              unpricedEvents: 0,
            }],
          });
        case 'cancelProjectRun':
          return ok({ runId: input.target.runId, state: 'completed' });
        case 'readRunStatus':
          return ok({
            projectId: input.target.projectId,
            runId: input.target.runId,
            executionState: 'completed',
            runtimeCleanup: { state: 'complete', total: 1, pending: 0, complete: 1 },
          });
        case 'listProjectCastingProposals':
          return ok([]);
        case 'updateProject':
          archived = true;
          return ok({
            projectId: input.target.projectId,
            state: 'archived',
            revision: 2,
          });
        default:
          return record(`Unexpected operation ${operation}`, 1);
      }
    };

    const outcome = await runCase(
      { inputPath, outputPath: path.join(scratch, 'evidence') },
      { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
      { runCommand: runner, sleep: async () => {} },
    );
    assert.equal(outcome.status, 'passed');
    for (const operation of [
      'formulateCastingProposal', 'confirmProjectCastingProposal', 'proposeOutcomeSpec',
      'generateProjectWorkflow', 'selectWorkflow', 'captureBacklogTask',
      'generateProjectWorkPlan', 'proposeWorkPlan', 'claimBacklogTask',
      'dispatchCoordinatorExecution',
    ]) {
      assert.equal(calls.some(args => args[2] === operation), true, operation);
    }
    const planCalls = calls.filter(args => args[2] === 'generateProjectWorkPlan');
    assert.equal(planCalls.length, 2);
    assert.deepEqual(planIdempotencyKeys, [planIdempotencyKeys[0], planIdempotencyKeys[0]]);
    assert.equal(calls.some(args => args[2] === 'sendProjectRunMessage'), false);
    const cancel = calls.find(args => args[2] === 'cancelProjectRun');
    assert.ok(cancel.includes('projects.orchestrator'));
    assert.ok(!cancel.includes('--project-id'));
    assert.ok(!cancel.includes('--run-id'));
    const status = calls.find(args => args[2] === 'readRunStatus');
    assert.ok(status.includes('projects.orchestrator'));
    assert.equal(status[status.indexOf('--project-id') + 1], input.target.projectId);
    assert.equal(status[status.indexOf('--run-id') + 1], input.target.runId);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});
