import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { access, mkdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  joinPolicyApproval,
  parseArgs,
  runJoin,
} from '../numeric-policy-approval-join.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const numericInput = JSON.parse(await readFile(
  path.resolve(directory, '..', 'examples', 'numeric-hard-credit-no-send.json'),
  'utf8',
));
const policyExample = JSON.parse(await readFile(
  path.resolve(directory, '..', 'examples', 'policy-approved-model-turn.json'),
  'utf8',
));
const acceptedSelectionHash = 'e'.repeat(64);
const attemptId = '00000000-0000-4000-8000-000000000302';
const dispatchId = '00000000-0000-4000-8000-000000000302';
const approvalOperationId = '00000000-0000-4000-8000-000000000301';
const turnId = 'owner-turn-1';
const inputHash = 'd'.repeat(64);

function subjectId() {
  const material = `${turnId}\n${approvalOperationId.replaceAll('-', '')}\n${inputHash}`;
  return `turn-${createHash('sha256').update(material).digest('hex')}`;
}

function fixture() {
  const policy = {
    contractVersion: 1,
    caseId: 'policy-approved-model-turn',
    sourceCommit: numericInput.sourceCommit,
    targetCommit: numericInput.targetCommit,
    apphostSha256: numericInput.apphostSha256,
    target: {
      tenantId: numericInput.target.tenantId,
      actorId: numericInput.expectedActorId,
      projectId: numericInput.target.projectId,
      runId: numericInput.target.runId,
      rootSessionId: numericInput.target.sessionId,
      sessionId: numericInput.target.sessionId,
      acceptedSelectionHash,
      executionFence: 3,
    },
    approval: {
      requestId: `approval-${subjectId()}`,
      kind: 'approval',
      subjectId: subjectId(),
      actorId: numericInput.expectedActorId,
      fence: 3,
      choiceId: 'approve',
      freeformAnswer: null,
      stateVersion: 7,
      turnId,
      operationId: approvalOperationId,
      dispatchId,
      inputHash,
    },
  };
  const result = {
    caseId: 'numeric-hard-credit-no-send',
    status: 'passed',
    sourceCommit: numericInput.sourceCommit,
    targetCommit: numericInput.targetCommit,
    apphostSha256: numericInput.apphostSha256,
    actorId: numericInput.expectedActorId,
    tenantId: numericInput.target.tenantId,
    attemptId,
    dispatchId,
    executionFence: 3,
    factId: '00000000-0000-4000-8000-000000000303',
    denialFactId: '00000000-0000-4000-8000-000000000304',
  };
  const denial = {
    kind: 'denied',
    factId: result.denialFactId,
    projectId: numericInput.target.projectId,
    runId: numericInput.target.runId,
    sessionId: numericInput.target.sessionId,
    executionFence: 3,
    acceptedSelectionHash,
    runtimeInstanceId: '00000000-0000-4000-8000-000000000305',
    registrationRevision: 9,
    limitKind: 'copilotHardCredits',
    attemptId,
    dispatchId,
    approvalOperationId,
    approvalRequestId: policy.approval.requestId,
    approvalSubjectId: policy.approval.subjectId,
    approvalStateVersion: policy.approval.stateVersion,
  };
  const noSend = {
    kind: 'nativeNoSend',
    factId: result.factId,
    projectId: numericInput.target.projectId,
    runId: numericInput.target.runId,
    sessionId: numericInput.target.sessionId,
    executionFence: 3,
    acceptedSelectionHash,
    runtimeInstanceId: '00000000-0000-4000-8000-000000000305',
    registrationRevision: 9,
    limitKind: 'copilotHardCredits',
    attemptId,
    dispatchId,
    approvalOperationId,
    approvalRequestId: policy.approval.requestId,
    approvalSubjectId: policy.approval.subjectId,
    approvalStateVersion: policy.approval.stateVersion,
    nativeNoSend: {
      state: 'available',
      rangeComplete: true,
      eventCount: 0,
    },
  };
  const commands = [{
    id: 'observation-exact-attempt',
    args: ['api', 'invoke', `attemptId=${attemptId}`],
    response: {
      body: {
        history: {
          exactAttempt: true,
          complete: true,
          items: [denial, noSend],
          nextCursor: null,
          exactUnavailableReason: null,
        },
        binding: {
          projectId: numericInput.target.projectId,
          runId: numericInput.target.runId,
          rootSessionId: numericInput.target.sessionId,
          sessionId: numericInput.target.sessionId,
          isRoot: true,
          currentExecutionFence: 3,
          sessionExecutionFence: 3,
          runtimeInstanceId: '00000000-0000-4000-8000-000000000305',
          registrationRevision: 9,
          acceptedSelectionHash,
        },
      },
    },
  }];
  return { policy, result, commands };
}

test('joins one exact Policy receipt to a passed hard-credit no-send observation', () => {
  const { policy, result, commands } = fixture();
  const joined = joinPolicyApproval(numericInput, result, policy, commands);
  assert.equal(joined.status, 'passed');
  assert.equal(joined.attemptId, attemptId);
  assert.equal(joined.dispatchId, dispatchId);
  assert.equal(joined.approvalSubjectId, subjectId());
  assert.equal(joined.approvalOperationId, approvalOperationId);
  assert.equal(joined.noSendFactId, result.factId);
});

test('the checked-in Policy example uses the join contract', () => {
  const { policy, result, commands } = fixture();
  const fromExample = {
    ...policyExample,
    sourceCommit: policy.sourceCommit,
    targetCommit: policy.targetCommit,
    apphostSha256: policy.apphostSha256,
    target: { ...policyExample.target, ...policy.target },
    approval: { ...policyExample.approval, ...policy.approval },
  };
  assert.equal(joinPolicyApproval(numericInput, result, fromExample, commands).status, 'passed');
});

test('reads the exact API envelope saved in numeric command stdout', () => {
  const { policy, result, commands } = fixture();
  const body = commands[0].response.body;
  commands[0].stdout = JSON.stringify({ status: 200, body });
  delete commands[0].response;
  assert.equal(joinPolicyApproval(numericInput, result, policy, commands).status, 'passed');
});

test('blocks a Policy receipt for another attempt, dispatch, selection, or fence', () => {
  for (const mutate of [
    value => { value.policy.approval.operationId = '00000000-0000-4000-8000-000000000399'; },
    value => { value.policy.approval.dispatchId = '00000000-0000-4000-8000-000000000399'; },
    value => { value.policy.target.acceptedSelectionHash = 'f'.repeat(64); },
    value => { value.policy.target.executionFence = 2; value.policy.approval.fence = 2; },
  ]) {
    const value = fixture();
    mutate(value);
    const joined = joinPolicyApproval(numericInput, value.result, value.policy, value.commands);
    assert.equal(joined.status, 'blocked');
  }
});

test('blocks a receipt whose subject does not reproduce the exact owner turn', () => {
  for (const field of ['requestId', 'subjectId']) {
    const value = fixture();
    value.policy.approval[field] = 'turn-wrong';
    const joined = joinPolicyApproval(numericInput, value.result, value.policy, value.commands);
    assert.equal(joined.status, 'blocked');
  }
});

test('requires both exact facts to expose the same Policy approval identity', () => {
  for (const [index, field] of [
    [0, 'approvalOperationId'],
    [0, 'approvalRequestId'],
    [1, 'approvalSubjectId'],
    [1, 'approvalStateVersion'],
  ]) {
    const value = fixture();
    value.commands[0].response.body.history.items[index][field] = null;
    assert.equal(
      joinPolicyApproval(numericInput, value.result, value.policy, value.commands).status,
      'blocked',
    );
  }
});

test('requires passed numeric evidence and the exact-attempt command binding', () => {
  const blocked = fixture();
  blocked.result.status = 'blocked';
  assert.equal(
    joinPolicyApproval(numericInput, blocked.result, blocked.policy, blocked.commands).status,
    'blocked',
  );
  assert.throws(
    () => joinPolicyApproval(numericInput, fixture().result, fixture().policy, []),
    /command evidence is empty/,
  );
});

test('blocks an exact lookup with a different or incomplete no-send witness', () => {
  for (const mutate of [
    value => { value.commands[0].response.body.history.items[1].nativeNoSend.eventCount = 1; },
    value => { value.commands[0].response.body.history.items[1].dispatchId =
      '00000000-0000-4000-8000-000000000399'; },
  ]) {
    const value = fixture();
    mutate(value);
    assert.equal(
      joinPolicyApproval(numericInput, value.result, value.policy, value.commands).status,
      'blocked',
    );
  }
});

test('blocks incomplete exact histories and facts outside the exact binding', () => {
  for (const mutate of [
    value => { value.commands[0].response.body.history.complete = false; },
    value => { value.commands[0].response.body.history.nextCursor = 'cursor'; },
  ]) {
    const value = fixture();
    mutate(value);
    assert.throws(
      () => joinPolicyApproval(numericInput, value.result, value.policy, value.commands),
      /exact-attempt/,
    );
  }
  for (const mutate of [
    value => { value.commands[0].response.body.history.items[1].executionFence = 2; },
    value => { value.commands[0].response.body.history.items[0].acceptedSelectionHash = 'f'.repeat(64); },
    value => { value.commands[0].response.body.history.items[0].runtimeInstanceId =
      '00000000-0000-4000-8000-000000000399'; },
    value => { value.commands[0].response.body.history.items[1].registrationRevision = 8; },
    value => { value.commands[0].response.body.binding.runtimeInstanceId = null; },
    value => { value.commands[0].response.body.binding.registrationRevision = null; },
    value => { value.commands[0].response.body.binding.isRoot = false; },
  ]) {
    const value = fixture();
    mutate(value);
    assert.equal(
      joinPolicyApproval(numericInput, value.result, value.policy, value.commands).status,
      'blocked',
    );
  }
});

test('rejects permissive Policy evidence shapes', () => {
  const value = fixture();
  value.policy.approval.extra = true;
  assert.throws(
    () => joinPolicyApproval(numericInput, value.result, value.policy, value.commands),
    /schema/,
  );
});

test('writes repeatable join evidence in a new directory without running a model', async () => {
  const scratch = path.resolve(directory, `policy-join-${randomUUID()}`);
  const numericEvidence = path.join(scratch, 'numeric');
  const output = path.join(scratch, 'joined');
  const inputPath = path.join(scratch, 'numeric.json');
  const policyPath = path.join(scratch, 'policy.json');
  const { policy, result, commands } = fixture();
  await mkdir(numericEvidence, { recursive: true });
  try {
    await writeFile(inputPath, JSON.stringify(numericInput));
    await writeFile(policyPath, JSON.stringify(policy));
    await writeFile(path.join(numericEvidence, 'result.json'), JSON.stringify(result));
    await writeFile(
      path.join(numericEvidence, 'commands.jsonl'),
      `${commands.map(record => JSON.stringify(record)).join('\n')}\n`,
    );
    const options = {
      numericInputPath: inputPath,
      numericEvidencePath: numericEvidence,
      policyEvidencePath: policyPath,
      outputPath: output,
      dryRun: false,
    };
    const joined = await runJoin(options);
    assert.equal(joined.status, 'passed');
    const persisted = JSON.parse(await readFile(path.join(output, 'result.json'), 'utf8'));
    assert.equal(persisted.inputHashes.scriptSha256.length, 64);
    await assert.rejects(() => runJoin(options), /must not exist/);
  } finally {
    const { rm } = await import('node:fs/promises');
    await rm(scratch, { recursive: true, force: true });
  }
});

test('dry run validates exact evidence without creating output', async () => {
  const scratch = path.resolve(directory, `policy-join-dry-${randomUUID()}`);
  const numericEvidence = path.join(scratch, 'numeric');
  const output = path.join(scratch, 'joined');
  const inputPath = path.join(scratch, 'numeric.json');
  const policyPath = path.join(scratch, 'policy.json');
  const { policy, result, commands } = fixture();
  await mkdir(numericEvidence, { recursive: true });
  try {
    await writeFile(inputPath, JSON.stringify(numericInput));
    await writeFile(policyPath, JSON.stringify(policy));
    await writeFile(path.join(numericEvidence, 'result.json'), JSON.stringify(result));
    await writeFile(path.join(numericEvidence, 'commands.jsonl'), `${JSON.stringify(commands[0])}\n`);
    const joined = await runJoin({
      numericInputPath: inputPath,
      numericEvidencePath: numericEvidence,
      policyEvidencePath: policyPath,
      outputPath: output,
      dryRun: true,
    });
    assert.equal(joined.status, 'validated-not-run');
    await assert.rejects(() => access(output), { code: 'ENOENT' });
  } finally {
    const { rm } = await import('node:fs/promises');
    await rm(scratch, { recursive: true, force: true });
  }
});

test('argument parser rejects missing, repeated, and unknown options', () => {
  assert.throws(() => parseArgs([]), /Use --numeric-input/);
  assert.throws(() => parseArgs([
    '--numeric-input', 'a',
    '--numeric-evidence', 'b',
    '--policy-evidence', 'c',
    '--output', 'd',
    '--output', 'e',
  ]), /Use --numeric-input/);
  assert.throws(() => parseArgs([
    '--numeric-input', 'a',
    '--numeric-evidence', 'b',
    '--policy-evidence', 'c',
    '--output', 'd',
    '--token', 'secret',
  ]), /Use --numeric-input/);
});
