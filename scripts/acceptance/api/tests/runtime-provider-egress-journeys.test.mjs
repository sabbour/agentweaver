import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { access, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  buildApprovalCommands,
  buildObservationCommand,
  buildPlatformCommands,
  buildPreflightCommands,
  findProviderRequest,
  requireApprovalAudit,
  requireNoSendEvidence,
  requirePolicyDestination,
  runCase,
  validateInput,
} from '../runtime-provider-egress-journeys.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const scriptPath = path.resolve(directory, '..', 'runtime-provider-egress-journeys.mjs');
const platformPath = path.resolve(directory, '..', 'examples', 'runtime-platform-provider-egress.json');
const projectPath = path.resolve(directory, '..', 'examples', 'runtime-project-provider-denied-retry.json');
const platform = JSON.parse(await readFile(platformPath, 'utf8'));
const project = JSON.parse(await readFile(projectPath, 'utf8'));
const apphostName = process.platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';

function policyWith(host, port) {
  const data = Buffer.from(JSON.stringify({
    agentweaver: {
      platform_egress: { approved: host ? [{ host, port }] : [] },
    },
  }));
  return {
    scopeType: 'platform',
    scopeId: 'default',
    revision: 2,
    contentSha256: 'a'.repeat(64),
    artifact: {
      manifestBytes: [1],
      contentSha256: 'a'.repeat(64),
      files: [{ relativePath: 'policy/data.json', bytes: [...data] }],
    },
  };
}

test('examples validate exact provider journey schemas and reject secret-bearing extra fields', () => {
  assert.equal(validateInput(platform).caseId, 'runtime-platform-provider-egress');
  assert.equal(validateInput(project).caseId, 'runtime-project-provider-denied-retry');
  assert.throws(() => validateInput({ ...platform, apiKey: 'do-not-store' }), /schema/);
  assert.throws(() => validateInput({ ...platform, approvedNonProduction: false }), /schema/);
  assert.throws(() => validateInput({
    ...project,
    provider: { ...project.provider, projectId: 'other-project' },
  }), /same project provider/);
});

test('platform command plan uses normal CLI commands and puts the key only on stdin', () => {
  const commands = buildPlatformCommands(platform, 'provider-1');
  assert.deepEqual(commands.map(command => command.id), [
    'platform-add-provider',
    'platform-set-key',
    'platform-read-credential',
    'platform-list-settings',
    'platform-read-provider',
  ]);
  const key = commands.find(command => command.id === 'platform-set-key');
  assert.equal(key.sensitiveStdin, true);
  assert.deepEqual(key.args.slice(0, 5), [
    'platform', 'byok', 'set-key', 'provider-1', '--from-stdin',
  ]);
  assert.ok(!key.args.some(arg => /secret|api.?key/i.test(arg)));
  assert.ok(commands[0].args.includes('--rate-card-id'));
  assert.ok(commands[0].args.includes(platform.provider.rateCardId));
  assert.ok(commands[4].args.includes('rest'));
});

test('approval plan binds request, provider revision, host, port, policy revision, and operation ID', () => {
  const command = buildApprovalCommands(
    project,
    project.provider.providerId,
    project.provider.providerRevision,
    project.provider.requestId,
  )[1];
  const joined = command.args.join('\u0000');
  assert.ok(joined.includes(project.provider.requestId));
  assert.ok(joined.includes(`--provider-id\u0000${project.provider.providerId}`));
  assert.ok(joined.includes(`--provider-revision\u0000${project.provider.providerRevision}`));
  assert.ok(joined.includes(`--host\u0000${project.provider.host}`));
  assert.ok(joined.includes(`--port\u0000${project.provider.port}`));
  assert.ok(joined.includes(`--expected-policy-revision\u0000${project.policy.expectedRevision}`));
  assert.ok(joined.includes(`--operation-id\u0000${project.operationIds.approval}`));
  const paged = buildApprovalCommands(
    project,
    project.provider.providerId,
    project.provider.providerRevision,
    project.provider.requestId,
    'next-page',
  )[0];
  assert.ok(paged.args.includes('--cursor'));
  assert.ok(paged.args.includes('next-page'));
});

test('preflight and observation plans use emitted Gateway operations through api and rest', () => {
  const preflight = buildPreflightCommands(project);
  assert.deepEqual(preflight.map(command => command.id), [
    'version',
    'api-operations',
    'auth-status-admin',
    'rest-authorization-context',
    'rest-current-policy',
  ]);
  assert.ok(preflight.some(command => command.args[0] === 'rest'));
  const observation = buildObservationCommand(project, project.deniedTurn);
  assert.deepEqual(observation.args.slice(0, 3), [
    'api', 'invoke', 'readRuntimeObservationV2',
  ]);
  assert.ok(observation.args.includes(`projectId=${project.provider.projectId}`));
  assert.ok(observation.args.includes(`runId=${project.deniedTurn.target.runId}`));
});

test('provider request matching and Policy readback reject ambiguity and stale rules', () => {
  const expected = {
    requestId: project.provider.requestId,
    providerId: project.provider.providerId,
    providerRevision: project.provider.providerRevision,
    host: project.provider.host,
    port: project.provider.port,
  };
  const row = { ...expected, approvalStatus: 'enforced' };
  assert.equal(findProviderRequest({ requests: [row, { ...row, requestId: randomUUID() }] }, expected), row);
  assert.throws(() => findProviderRequest({ requests: [row, row] }, expected), /duplicated/);
  assert.equal(requirePolicyDestination(
    policyWith(project.provider.host, project.provider.port),
    project.provider.host,
    project.provider.port,
    true,
  ).revision, 2);
  assert.throws(() => requirePolicyDestination(
    policyWith(),
    project.provider.host,
    project.provider.port,
    true,
  ), /does not contain/);
});

test('no-send validation requires one exact denial and complete empty native range', () => {
  const attemptId = randomUUID();
  const dispatchId = randomUUID();
  const denial = {
    factId: randomUUID(),
    kind: 'denied',
    attemptId,
    dispatchId,
    stage: project.denial.stage,
    reasonCode: project.denial.reasonCode,
    ownerDecision: { state: 'available', receiptId: randomUUID() },
  };
  const noSend = {
    factId: randomUUID(),
    kind: 'nativeNoSend',
    attemptId,
    dispatchId,
    nativeNoSend: {
      state: 'available',
      receiptId: randomUUID(),
      rangeComplete: true,
      eventCount: 0,
    },
  };
  const evidence = requireNoSendEvidence({
    history: { complete: true, items: [denial, noSend] },
  }, project);
  assert.equal(evidence.denial, denial);
  assert.equal(evidence.noSend, noSend);
  assert.equal(evidence.dispatchId, dispatchId);

  const invalid = [
    value => { delete value.denial.dispatchId; },
    value => { value.denial.dispatchId = '00000000-0000-0000-0000-000000000000'; },
    value => { value.denial.dispatchId = 'not-a-uuid'; },
    value => { delete value.noSend.dispatchId; },
    value => { value.noSend.dispatchId = '00000000-0000-0000-0000-000000000000'; },
    value => { value.noSend.dispatchId = 'not-a-uuid'; },
    value => { value.noSend.dispatchId = randomUUID(); },
    value => { value.noSend.attemptId = randomUUID(); },
    value => { value.items.push({ ...value.noSend, factId: randomUUID() }); },
    value => { value.items.push({ ...value.denial, factId: randomUUID() }); },
    value => { delete value.denial.ownerDecision.receiptId; },
    value => { delete value.noSend.nativeNoSend.receiptId; },
    value => {
      value.noSend.nativeNoSend = {
        ...value.noSend.nativeNoSend,
        eventCount: 1,
      };
    },
  ];
  for (const mutate of invalid) {
    const value = {
      denial: structuredClone(denial),
      noSend: structuredClone(noSend),
      items: [],
    };
    value.items = [value.denial, value.noSend];
    mutate(value);
    assert.throws(() => requireNoSendEvidence({
      history: { complete: true, items: value.items },
    }, project), /exact owner-backed|exact complete empty/);
  }

  assert.throws(() => requireNoSendEvidence({
    history: { complete: false, items: [denial, noSend] },
  }, project), /complete history/);
});

test('approval audit must bind the request to the enforced Policy artifact', () => {
  const expected = {
    requestId: project.provider.requestId,
    policyRevision: 2,
    policyHash: 'a'.repeat(64),
  };
  const item = {
    decisionId: randomUUID(),
    sequence: 1,
    decision: {
      requestId: expected.requestId,
      policyRevision: 2,
      policyArtifactSha256: expected.policyHash,
      outcome: 'approve',
      approvalState: 'approved',
    },
  };
  assert.equal(requireApprovalAudit({ items: [item] }, expected), item);
  assert.throws(() => requireApprovalAudit({
    items: [{
      ...item,
      decision: { ...item.decision, policyArtifactSha256: 'b'.repeat(64) },
    }],
  }, expected), /approval audit/);
});

test('dry-run validates the exact apphost hash without network or evidence', async () => {
  const scratch = path.join(directory, `provider-journey-${randomUUID()}`);
  await mkdir(scratch, { recursive: true });
  try {
    const cliPath = path.join(scratch, apphostName);
    const inputPath = path.join(scratch, 'case.json');
    const outputPath = path.join(scratch, 'evidence');
    await writeFile(cliPath, 'native apphost fixture');
    const apphostSha256 = createHash('sha256').update(await readFile(cliPath)).digest('hex');
    const input = structuredClone(platform);
    input.apphostSha256 = apphostSha256;
    input.turn.apphostSha256 = apphostSha256;
    await writeFile(inputPath, JSON.stringify(input));
    const processResult = spawnSync(process.execPath, [
      scriptPath, '--input', inputPath, '--output', outputPath, '--dry-run',
    ], {
      cwd: path.resolve(directory, '..', '..', '..', '..'),
      encoding: 'utf8',
      env: { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
    });
    assert.equal(processResult.status, 0, processResult.stderr);
    assert.equal(JSON.parse(processResult.stdout).network, 'not-used');
    await assert.rejects(access(outputPath), { code: 'ENOENT' });
    const runnerResult = await runCase({
      inputPath,
      outputPath,
      dryRun: true,
    }, { ...process.env, AGENTWEAVER_CLI_PATH: cliPath });
    assert.equal(runnerResult, 0);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});

test('terminal observation page limit prevents approval and retry while denied-run cleanup still runs', async () => {
  const scratch = path.join(directory, `provider-journey-limit-${randomUUID()}`);
  await mkdir(scratch, { recursive: true });
  try {
    const cliPath = path.join(scratch, apphostName);
    const inputPath = path.join(scratch, 'case.json');
    const outputPath = path.join(scratch, 'evidence');
    await writeFile(cliPath, 'native apphost fixture');
    const apphostSha256 = createHash('sha256').update(await readFile(cliPath)).digest('hex');
    const input = structuredClone(project);
    input.apphostSha256 = apphostSha256;
    for (const turn of [input.deniedTurn, input.retryTurn]) {
      turn.apphostSha256 = apphostSha256;
    }
    await writeFile(inputPath, JSON.stringify(input));

    const calls = [];
    let observationPages = 0;
    const ok = body => ({
      startedAt: new Date().toISOString(),
      completedAt: new Date().toISOString(),
      durationMs: 0,
      exitCode: 0,
      signal: null,
      stdout: JSON.stringify(body),
      stderr: '',
      timedOut: false,
    });
    const operations = [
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
    ].map(operationId => ({ operationId }));
    const runCommand = (_cli, args) => {
      calls.push(args);
      if (args[0] === '--version') return ok({ version: 'fixture' });
      if (args[1] === 'operations') return ok(operations);
      if (args[0] === 'auth') {
        const bound = args.includes('projects.orchestrator');
        return ok({
          isSignedIn: true,
          actorId: input.expectedActorId,
          tenantId: input.target.tenantId,
          projectId: bound ? input.deniedTurn.target.projectId : null,
          runId: bound ? input.deniedTurn.target.runId : null,
        });
      }
      if (args.includes('/api/v1/authorization/context')) {
        const bound = args.includes('projects.orchestrator');
        return ok({
          status: 200,
          body: {
            actorId: input.expectedActorId,
            tenantId: input.target.tenantId,
            boundProjectId: bound ? input.deniedTurn.target.projectId : null,
            boundRunId: bound ? input.deniedTurn.target.runId : null,
          },
        });
      }
      if (args[2] === 'getAuthorizationContext') {
        return ok({
          status: 200,
          body: {
            actorId: input.expectedActorId,
            tenantId: input.target.tenantId,
            boundProjectId: input.deniedTurn.target.projectId,
            boundRunId: input.deniedTurn.target.runId,
          },
        });
      }
      if (args.includes('/api/v1/policies/platform')) {
        return ok({ status: 200, body: policyWith() });
      }
      if (args.includes(`/api/v1/projects/${input.provider.projectId}/byok-providers/${input.provider.providerId}`)) {
        return ok({
          status: 200,
          body: {
            id: input.provider.providerId,
            scope: 'project',
            projectId: input.provider.projectId,
            revision: input.provider.providerRevision,
            state: 'Available',
            base_url: input.provider.baseUrl,
            model: input.provider.model,
          },
        });
      }
      if (args[0] === 'platform' && args[1] === 'egress') {
        if (args.includes('approve')) return ok({ approvalStatus: 'enforced' });
        return ok({
          requests: [{
            requestId: input.provider.requestId,
            providerId: input.provider.providerId,
            providerRevision: input.provider.providerRevision,
            host: input.provider.host,
            port: input.provider.port,
            approvalStatus: 'pending',
          }],
        });
      }
      if (args[2] === 'getRunSelection') {
        const selection = input.deniedTurn.expectedSelection;
        return ok({
          status: 200,
          body: {
            projectId: input.deniedTurn.target.projectId,
            runId: input.deniedTurn.target.runId,
            projectConfigurationRevision: selection.projectConfigurationRevision,
            modelSelection: {
              reference: selection.modelSelectionReference,
              sourceMode: 'byok',
              modelBindingPin: {
                sourceMode: 'byok',
                modelSelectionReference: selection.modelSelectionReference,
                modelId: selection.modelId,
              },
            },
            runLimits: selection.runLimits,
          },
        });
      }
      if (args[2] === 'readDecisions') {
        return ok({
          status: 200,
          body: {
            stateVersion: input.deniedTurn.expectedDecisionStateVersion,
            canDispatch: true,
          },
        });
      }
      if (args[2] === 'dispatchCoordinatorExecution') {
        return ok({ status: 200, body: { isComplete: false } });
      }
      if (args[2] === 'readRuntimeObservationV2') {
        observationPages += 1;
        return ok({
          status: 200,
          body: {
            history: {
              complete: true,
              nextCursor: `cursor-${observationPages}`,
              items: [],
            },
          },
        });
      }
      return ok({});
    };

    const code = await runCase(
      { inputPath, outputPath, dryRun: false },
      { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
      { runCommand },
    );
    assert.equal(code, 1);
    const result = JSON.parse(await readFile(path.join(outputPath, 'result.json'), 'utf8'));
    assert.equal(result.status, 'failed');
    assert.match(result.journey.failure, /still has history after the page limit/);
    assert.equal(result.journey.retry, 'failed');
    assert.equal(result.journey.cleanup.status, 'passed');
    assert.equal(observationPages, 100);
    assert.equal(calls.filter(args => args.includes('approve')).length, 0);
    assert.equal(calls.filter(args => args[2] === 'dispatchCoordinatorExecution').length, 1);
    assert.equal(calls.filter(args => args[2] === 'cancelProjectRun').length, 1);
    assert.equal(calls.filter(args => args[2] === 'readRunStatus').length, 1);
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});
