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
  const denial = {
    factId: randomUUID(),
    kind: 'denied',
    attemptId,
    stage: project.denial.stage,
    reasonCode: project.denial.reasonCode,
    ownerDecision: { state: 'available', receiptId: randomUUID() },
  };
  const noSend = {
    factId: randomUUID(),
    kind: 'nativeNoSend',
    attemptId,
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
  assert.throws(() => requireNoSendEvidence({
    history: {
      complete: true,
      items: [denial, { ...noSend, nativeNoSend: { ...noSend.nativeNoSend, eventCount: 1 } }],
    },
  }, project), /complete empty/);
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
