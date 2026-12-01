#!/usr/bin/env node
import { createHash } from 'node:crypto';
import { access, mkdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { validateInput } from './numeric-runtime-observation.mjs';

const CASE_ID = 'numeric-hard-credit-no-send';
const JOIN_CASE_ID = 'policy-approved-turn-hard-cap-join';
const SCRIPT_PATH = fileURLToPath(import.meta.url);
const POLICY_KEYS = [
  'contractVersion', 'caseId', 'sourceCommit', 'targetCommit', 'apphostSha256',
  'target', 'approval',
];
const TARGET_KEYS = [
  'tenantId', 'actorId', 'projectId', 'runId', 'rootSessionId', 'sessionId',
  'acceptedSelectionHash', 'executionFence',
];
const APPROVAL_KEYS = [
  'requestId', 'kind', 'subjectId', 'actorId', 'fence', 'choiceId',
  'freeformAnswer', 'stateVersion', 'turnId', 'operationId', 'dispatchId',
  'inputHash',
];

export function parseArgs(argv) {
  const options = {};
  for (let index = 0; index < argv.length; index += 1) {
    const option = argv[index];
    if (option === '--dry-run' || option === '--help') {
      if (options[option] !== undefined) throw new Error(`${option} can only be used once.`);
      options[option] = true;
      continue;
    }
    if (!['--numeric-input', '--numeric-evidence', '--policy-evidence', '--output'].includes(option)
      || typeof argv[index + 1] !== 'string'
      || argv[index + 1].startsWith('--')
      || options[option] !== undefined) {
      throw new Error(
        'Use --numeric-input <case.json> --numeric-evidence <evidence-directory> '
        + '--policy-evidence <approval.json> --output <new-join-directory> [--dry-run].',
      );
    }
    options[option] = argv[++index];
  }
  if (!options['--help'] && ['--numeric-input', '--numeric-evidence', '--policy-evidence', '--output']
    .some(option => !options[option])) {
    throw new Error(
      'Use --numeric-input <case.json> --numeric-evidence <evidence-directory> '
      + '--policy-evidence <approval.json> --output <new-join-directory> [--dry-run].',
    );
  }
  return {
    help: options['--help'] === true,
    dryRun: options['--dry-run'] === true,
    numericInputPath: options['--numeric-input'],
    numericEvidencePath: options['--numeric-evidence'],
    policyEvidencePath: options['--policy-evidence'],
    outputPath: options['--output'],
  };
}

function exactKeys(value, keys) {
  return value !== null
    && typeof value === 'object'
    && !Array.isArray(value)
    && Object.keys(value).length === keys.length
    && keys.every(key => Object.hasOwn(value, key));
}

function uuid(value) {
  return typeof value === 'string'
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(value);
}

function sha256(value) {
  return typeof value === 'string' && /^[a-f0-9]{64}$/i.test(value);
}

function commit(value) {
  return typeof value === 'string' && /^[a-f0-9]{40}$/i.test(value);
}

function positiveInteger(value) {
  return Number.isSafeInteger(value) && value > 0;
}

function validatePolicyEvidence(value) {
  if (!exactKeys(value, POLICY_KEYS)
    || value.contractVersion !== 1
    || value.caseId !== 'policy-approved-model-turn'
    || !commit(value.sourceCommit)
    || !commit(value.targetCommit)
    || !sha256(value.apphostSha256)
    || !exactKeys(value.target, TARGET_KEYS)
    || typeof value.target.tenantId !== 'string'
    || value.target.tenantId.length === 0
    || typeof value.target.actorId !== 'string'
    || value.target.actorId.length === 0
    || typeof value.target.projectId !== 'string'
    || value.target.projectId.length === 0
    || typeof value.target.runId !== 'string'
    || value.target.runId.length === 0
    || typeof value.target.rootSessionId !== 'string'
    || value.target.rootSessionId.length === 0
    || typeof value.target.sessionId !== 'string'
    || value.target.sessionId.length === 0
    || !sha256(value.target.acceptedSelectionHash)
    || !positiveInteger(value.target.executionFence)
    || !exactKeys(value.approval, APPROVAL_KEYS)
    || typeof value.approval.requestId !== 'string'
    || value.approval.kind !== 'approval'
    || typeof value.approval.subjectId !== 'string'
    || value.approval.actorId !== value.target.actorId
    || !positiveInteger(value.approval.fence)
    || value.approval.choiceId !== 'approve'
    || value.approval.freeformAnswer !== null
    || !positiveInteger(value.approval.stateVersion)
    || typeof value.approval.turnId !== 'string'
    || value.approval.turnId.length === 0
    || !uuid(value.approval.operationId)
    || !uuid(value.approval.dispatchId)
    || !sha256(value.approval.inputHash)) {
    throw new Error('The Policy approval evidence does not match the approved-turn evidence schema.');
  }
  return value;
}

function subjectId(turnId, operationId, inputHash) {
  const material = `${turnId}\n${operationId.toLowerCase().replaceAll('-', '')}\n${inputHash.toLowerCase()}`;
  return `turn-${createHash('sha256').update(material).digest('hex')}`;
}

function commandBody(record) {
  if (record?.response?.body !== undefined) return record.response.body;
  if (typeof record?.stdout !== 'string') return null;
  try {
    const value = JSON.parse(record.stdout);
    return value?.body ?? null;
  } catch {
    return null;
  }
}

function exactAttemptEvidence(commands, numericResult) {
  const record = commands.find(item => item?.id === 'observation-exact-attempt');
  const body = commandBody(record);
  const binding = body?.binding;
  const items = body?.history?.items;
  const history = body?.history;
  if (!record || binding === null || typeof binding !== 'object' || Array.isArray(binding)) {
    throw new Error('The numeric evidence has no exact-attempt binding record.');
  }
  if (!Array.isArray(record.args)
    || !record.args.includes(`attemptId=${numericResult?.attemptId}`)
    || !Array.isArray(items)
    || history?.exactAttempt !== true
    || history?.complete !== true
    || history?.nextCursor !== null
    || history?.exactUnavailableReason !== null) {
    throw new Error('The numeric evidence has no complete exact-attempt query and response.');
  }
  const denial = items.find(item => item?.factId === numericResult.denialFactId);
  const noSend = items.find(item => item?.factId === numericResult.factId);
  return { binding, denial, noSend };
}

export function joinPolicyApproval(numericInputValue, numericResult, policyValue, commands) {
  const input = validateInput(numericInputValue);
  if (input.caseId !== CASE_ID) throw new Error('The numeric input is not the hard-credit no-send case.');
  const policy = validatePolicyEvidence(policyValue);
  if (!Array.isArray(commands) || commands.length === 0) {
    throw new Error('The numeric command evidence is empty.');
  }
  const exact = exactAttemptEvidence(commands, numericResult);
  const { binding, denial, noSend } = exact;
  const expectedSubject = subjectId(
    policy.approval.turnId,
    policy.approval.operationId,
    policy.approval.inputHash,
  );
  const checks = [
    [numericResult?.caseId === CASE_ID, 'The numeric result has a different case.'],
    [numericResult?.status === 'passed', 'The numeric hard-credit no-send result did not pass.'],
    [numericResult?.sourceCommit === input.sourceCommit, 'The numeric result source commit does not match its input.'],
    [numericResult?.targetCommit === input.targetCommit, 'The numeric result target commit does not match its input.'],
    [numericResult?.apphostSha256 === input.apphostSha256, 'The numeric result apphost hash does not match its input.'],
    [numericResult?.actorId === input.expectedActorId, 'The numeric result actor does not match its input.'],
    [numericResult?.tenantId === input.target.tenantId, 'The numeric result tenant does not match its input.'],
    [policy.sourceCommit === input.sourceCommit, 'The Policy evidence source commit does not match.'],
    [policy.targetCommit === input.targetCommit, 'The Policy evidence target commit does not match.'],
    [policy.apphostSha256 === input.apphostSha256, 'The Policy evidence apphost hash does not match.'],
    [policy.target.actorId === input.expectedActorId, 'The Policy evidence actor does not match.'],
    [policy.target.tenantId === input.target.tenantId, 'The Policy evidence tenant does not match.'],
    [policy.target.projectId === input.target.projectId, 'The Policy evidence project does not match.'],
    [policy.target.runId === input.target.runId, 'The Policy evidence run does not match.'],
    [policy.target.rootSessionId === input.target.sessionId, 'The Policy evidence root session does not match.'],
    [policy.target.sessionId === input.target.sessionId, 'The Policy evidence session does not match.'],
    [policy.target.executionFence === numericResult?.executionFence, 'The Policy evidence fence does not match the numeric result.'],
    [policy.approval.fence === policy.target.executionFence, 'The Policy receipt fence does not match its target.'],
    [policy.approval.operationId === denial?.approvalOperationId,
      'The exact denial does not expose the Policy approval operation.'],
    [policy.approval.operationId === noSend?.approvalOperationId,
      'The exact no-send fact does not expose the Policy approval operation.'],
    [policy.approval.requestId === denial?.approvalRequestId
      && policy.approval.requestId === noSend?.approvalRequestId,
      'The exact denial or no-send fact has another Policy approval request.'],
    [policy.approval.subjectId === denial?.approvalSubjectId
      && policy.approval.subjectId === noSend?.approvalSubjectId,
      'The exact denial or no-send fact has another Policy approval subject.'],
    [policy.approval.stateVersion === denial?.approvalStateVersion
      && policy.approval.stateVersion === noSend?.approvalStateVersion,
      'The exact denial or no-send fact has another Policy approval state version.'],
    [policy.approval.dispatchId === numericResult?.dispatchId, 'The Policy approval is for another dispatch.'],
    [denial?.kind === 'denied'
      && denial.attemptId === numericResult?.attemptId
      && denial.dispatchId === numericResult?.dispatchId
      && denial.limitKind === 'copilotHardCredits', 'The exact numeric attempt does not contain the matching hard-credit denial.'],
    [noSend?.kind === 'nativeNoSend'
      && noSend.attemptId === numericResult?.attemptId
      && noSend.dispatchId === numericResult?.dispatchId
      && noSend.limitKind === 'copilotHardCredits'
      && noSend.nativeNoSend?.state === 'available'
      && noSend.nativeNoSend.rangeComplete === true
      && noSend.nativeNoSend.eventCount === 0, 'The exact numeric attempt does not contain a complete zero-event no-send witness.'],
    [policy.target.projectId === binding.projectId, 'The exact numeric binding has another project.'],
    [policy.target.runId === binding.runId, 'The exact numeric binding has another run.'],
    [policy.target.sessionId === binding.sessionId, 'The exact numeric binding has another session.'],
    [policy.target.rootSessionId === binding.rootSessionId, 'The exact numeric binding has another root session.'],
    [policy.target.executionFence === binding.currentExecutionFence, 'The exact numeric binding has another execution fence.'],
    [policy.target.acceptedSelectionHash === binding.acceptedSelectionHash, 'The exact numeric binding has another accepted selection.'],
    [binding.isRoot === true
      && binding.sessionExecutionFence === binding.currentExecutionFence,
      'The exact numeric binding is not the current root-session binding.'],
    [uuid(binding.runtimeInstanceId)
      && positiveInteger(binding.registrationRevision),
      'The exact numeric binding has no current runtime registration.'],
    [policy.approval.subjectId === expectedSubject, 'The Policy receipt subject does not match the exact turn, operation, and input hash.'],
    [policy.approval.requestId === `approval-${expectedSubject}`, 'The Policy receipt request does not match the exact turn subject.'],
    [[denial, noSend].every(fact =>
      fact?.projectId === binding.projectId
      && fact?.runId === binding.runId
      && fact?.sessionId === binding.sessionId
      && fact?.executionFence === binding.currentExecutionFence
      && fact?.acceptedSelectionHash === binding.acceptedSelectionHash
      && uuid(fact?.runtimeInstanceId)
      && positiveInteger(fact?.registrationRevision)
      && fact?.runtimeInstanceId === binding.runtimeInstanceId
      && fact?.registrationRevision === binding.registrationRevision),
      'The exact denial or no-send fact does not match the exact response binding.'],
  ];
  const failure = checks.find(([matched]) => !matched);
  if (failure) {
    return {
      contractVersion: 1,
      caseId: JOIN_CASE_ID,
      status: 'blocked',
      reason: failure[1],
      attemptId: numericResult?.attemptId ?? null,
      dispatchId: numericResult?.dispatchId ?? null,
    };
  }
  return {
    contractVersion: 1,
    caseId: JOIN_CASE_ID,
    status: 'passed',
    sourceCommit: input.sourceCommit,
    targetCommit: input.targetCommit,
    apphostSha256: input.apphostSha256,
    actorId: input.expectedActorId,
    tenantId: input.target.tenantId,
    projectId: input.target.projectId,
    runId: input.target.runId,
    sessionId: input.target.sessionId,
    acceptedSelectionHash: binding.acceptedSelectionHash,
    executionFence: binding.currentExecutionFence,
    attemptId: numericResult.attemptId,
    dispatchId: numericResult.dispatchId,
    approvalRequestId: policy.approval.requestId,
    approvalSubjectId: policy.approval.subjectId,
    approvalOperationId: policy.approval.operationId,
    approvalStateVersion: policy.approval.stateVersion,
    noSendFactId: numericResult.factId,
    conclusion: 'The Policy approval receipt, denied turn, dispatch, and complete no-send witness match the same current root-session authority.',
  };
}

async function parseJson(pathname, label) {
  let text;
  try {
    text = await readFile(pathname, 'utf8');
  } catch (error) {
    throw new Error(`${label} could not be read.`, { cause: error });
  }
  try {
    return JSON.parse(text);
  } catch (error) {
    throw new Error(`${label} is not valid JSON.`, { cause: error });
  }
}

async function requireNewOutput(outputPath) {
  try {
    await access(outputPath);
    throw new Error('The join output directory must not exist.');
  } catch (error) {
    if (error?.code !== 'ENOENT') throw error;
  }
  return outputPath;
}

export async function runJoin(options) {
  const outputPath = path.resolve(options.outputPath);
  const numericInputText = await readFile(path.resolve(options.numericInputPath), 'utf8');
  const numericInput = JSON.parse(numericInputText);
  const numericResultPath = path.resolve(options.numericEvidencePath, 'result.json');
  const commandsPath = path.resolve(options.numericEvidencePath, 'commands.jsonl');
  const numericResult = await parseJson(numericResultPath, 'The numeric result');
  const commandsText = await readFile(commandsPath, 'utf8');
  const commands = commandsText.trim().length === 0
    ? []
    : commandsText.trim().split(/\r?\n/u).map((line, index) => {
      try {
        return JSON.parse(line);
      } catch (error) {
        throw new Error(`The numeric command record ${index + 1} is not valid JSON.`, { cause: error });
      }
    });
  const policyText = await readFile(path.resolve(options.policyEvidencePath), 'utf8');
  const policy = JSON.parse(policyText);

  const joined = joinPolicyApproval(numericInput, numericResult, policy, commands);
  const script = await readFile(SCRIPT_PATH);
  joined.inputHashes = {
    numericInputSha256: createHash('sha256').update(numericInputText).digest('hex'),
    numericResultSha256: createHash('sha256').update(await readFile(numericResultPath)).digest('hex'),
    numericCommandsSha256: createHash('sha256').update(commandsText).digest('hex'),
    policyEvidenceSha256: createHash('sha256').update(policyText).digest('hex'),
    scriptSha256: createHash('sha256').update(script).digest('hex'),
  };
  if (options.dryRun) {
    return { ...joined, status: joined.status === 'passed' ? 'validated-not-run' : 'blocked' };
  }

  await requireNewOutput(outputPath);
  await mkdir(outputPath);
  await writeFile(path.join(outputPath, 'result.json'), `${JSON.stringify(joined, null, 2)}\n`, {
    encoding: 'utf8',
    flag: 'wx',
    mode: 0o600,
  });
  return joined;
}

async function main() {
  const options = parseArgs(process.argv.slice(2));
  if (options.help) {
    process.stdout.write(
      'Use --numeric-input <case.json> --numeric-evidence <evidence-directory> '
      + '--policy-evidence <approval.json> --output <new-join-directory> [--dry-run].\n',
    );
    return 0;
  }
  const result = await runJoin(options);
  process.stdout.write(`${JSON.stringify(result)}\n`);
  return result.status === 'passed' || result.status === 'validated-not-run' ? 0 : 2;
}

if (process.argv[1] && path.resolve(process.argv[1]) === SCRIPT_PATH) {
  try {
    process.exitCode = await main();
  } catch (error) {
    process.stderr.write(`${error.message}\n`);
    process.exitCode = 2;
  }
}
