import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { access, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  ALLOWLISTED_ERROR_CODES,
  buildCommands,
  buildListEgressCommand,
  childEnvironment,
  resolveCliPath,
  runCase,
  runCommand,
  validateInput,
} from '../runtime-byok-provider-readback.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const scriptPath = path.resolve(directory, '..', 'runtime-byok-provider-readback.mjs');
const examplePath = path.resolve(directory, '..', 'examples', 'runtime-byok-provider-readback.json');
const example = JSON.parse(await readFile(examplePath, 'utf8'));
const apphostName = process.platform === 'win32' ? 'agentweaver.exe' : 'agentweaver';

const UNRELATED_TENANT_MARKER = 'SECRET_UNRELATED_TENANT_MARKER';
const UNRELATED_HOST_MARKER = 'secret-unrelated-host.example.invalid';
const UNRELATED_PROVIDER_MARKER = 'SECRET_UNRELATED_PROVIDER_MARKER';
const CURSOR_MARKER = 'CURSOR_MARKER_DO_NOT_LOG_12345';
const STDERR_MARKER = 'STDERR_SENSITIVE_MARKER_98765';
const HEADER_MARKER = 'X-Sensitive-Header-Marker';

function ok(body) {
  return {
    startedAt: '2026-11-25T10:00:00.000Z',
    completedAt: '2026-11-25T10:00:00.050Z',
    durationMs: 50,
    exitCode: 0,
    signal: null,
    stdout: typeof body === 'string' ? body : JSON.stringify(body),
    stderr: '',
    timedOut: false,
    spawnError: false,
  };
}

function commandFailure(stderr, stdout = '') {
  return {
    ...ok(stdout),
    exitCode: 1,
    stderr,
  };
}

function envelope(status, body, headers = { 'Cache-Control': 'no-store', [HEADER_MARKER]: 'secret-header-value' }) {
  return {
    ...ok({ status, headers, body }),
    exitCode: status >= 200 && status < 300 ? 0 : 1,
  };
}

function requestFromExpected(input, overrides = {}) {
  return {
    requestId: input.expectedRequest.requestId,
    host: input.expectedRequest.host,
    port: input.expectedRequest.port,
    scope: input.expectedRequest.scope,
    projectId: input.expectedRequest.projectId,
    tenantId: input.expectedRequest.tenantId,
    providerId: input.expectedRequest.providerId,
    providerRevision: input.expectedRequest.providerRevision,
    requestedAt: '2026-11-25T09:55:00.000Z',
    approvalStatus: 'pending',
    ...overrides,
  };
}

function unrelatedRequest() {
  return {
    requestId: '33333333-3333-4333-8333-333333333333',
    host: UNRELATED_HOST_MARKER,
    port: 443,
    scope: 'platform',
    projectId: null,
    tenantId: UNRELATED_TENANT_MARKER,
    providerId: UNRELATED_PROVIDER_MARKER,
    providerRevision: 7,
    requestedAt: '2026-11-25T09:50:00.000Z',
    approvalStatus: 'pending',
  };
}

function fakeApphost(caseInput, overrides = {}) {
  const calls = [];
  const runner = (cliPath, args, env, timeoutMs) => {
    const key = args[0] === '--version'
      ? 'version'
      : args[0] === 'api' && args[1] === 'invoke'
        ? `api invoke ${args[2]}`
        : args[0] === 'platform' && args[1] === 'egress'
          ? 'platform egress provider-requests list'
        : `${args[0]} ${args[1] ?? ''}`.trim();
    calls.push({ key, args, env, timeoutMs });
    if (overrides[key]) {
      const custom = overrides[key](args, calls);
      if (custom) return custom;
    }
    switch (key) {
      case 'version':
        return ok('1.0.0\n');
      case 'api operations':
        return ok([
          { operationId: 'getAuthorizationContext' },
          { operationId: 'listPlatformEgressDestinations' },
        ]);
      case 'auth status':
        return ok({
          isSignedIn: true,
          actorId: caseInput.expectedActorId,
          tenantId: caseInput.target.tenantId,
        });
      case 'api invoke getAuthorizationContext':
        return envelope(200, {
          contractVersion: 1,
          issuer: caseInput.target.brokerIssuer,
          actorId: caseInput.expectedActorId,
          tenantId: caseInput.target.tenantId,
          membershipRevision: 1,
          boundProjectId: null,
          boundRunId: null,
          effectiveAuthority: [{
            resourceType: 'platform',
            resourceId: 'default',
            permissions: [{ permission: 'readPlatformRuntimeDefaults', roleRevision: 1 }],
          }],
        });
      case 'platform egress provider-requests list':
        return ok({
          requests: [unrelatedRequest(), requestFromExpected(caseInput)],
          nextCursor: null,
        });
      default:
        throw new Error(`Unexpected command: ${key}`);
    }
  };
  return { runner, calls };
}

async function withFixture(runFn) {
  const scratch = path.join(directory, `readback-${randomUUID()}`);
  const cliPath = path.join(scratch, apphostName);
  const casePath = path.join(scratch, 'case.json');
  const outputPath = path.join(scratch, 'evidence');
  await mkdir(scratch, { recursive: true });
  try {
    await writeFile(cliPath, 'fake native apphost');
    const apphostSha256 = createHash('sha256').update(await readFile(cliPath)).digest('hex');
    const caseInput = { ...structuredClone(example), apphostSha256 };
    await writeFile(casePath, JSON.stringify(caseInput));
    return await runFn({ scratch, cliPath, casePath, outputPath, caseInput });
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
}

test('case input validates exact keys, approved target, and expectedRequest scope rules', () => {
  const parsed = validateInput(example);
  assert.equal(parsed.caseId, 'runtime-byok-provider-readback');
  assert.throws(() => validateInput({ ...example, extraField: true }), /invalid_input/);
  assert.throws(() => validateInput({ ...example, approvedNonProduction: false }), /invalid_input/);
  assert.throws(() => validateInput({
    ...example,
    expectedRequest: { ...example.expectedRequest, projectId: 'proj-1' },
  }), /invalid_input/);
  const projectScoped = validateInput({
    ...example,
    expectedRequest: { ...example.expectedRequest, scope: 'project', projectId: 'proj-1' },
  });
  assert.equal(projectScoped.expectedRequest.projectId, 'proj-1');
  assert.throws(() => validateInput({
    ...example,
    expectedRequest: { ...example.expectedRequest, scope: 'project', projectId: null },
  }), /invalid_input/);
});

test('commands use explicit target options, unbound projects.admin scope, and literal operation', () => {
  const parsed = validateInput(example);
  const commands = buildCommands(parsed);
  assert.deepEqual(commands.map(c => c.id), [
    'version', 'api-operations', 'auth-status', 'api-invoke-authorization-context',
  ]);
  for (const cmd of commands.slice(1)) {
    assert.ok(!cmd.args.includes('--project-id'));
    assert.ok(!cmd.args.includes('--run-id'));
  }
  assert.ok(commands[2].args.includes('--scope'));
  assert.equal(commands[2].args[commands[2].args.indexOf('--scope') + 1], 'projects.admin');

  const listCmd = buildListEgressCommand(parsed, 1, { cursor: CURSOR_MARKER });
  assert.deepEqual(listCmd.args.slice(0, 4), [
    'platform', 'egress', 'provider-requests', 'list',
  ]);
  assert.equal(listCmd.args[listCmd.args.indexOf('--limit') + 1], '50');
  assert.equal(listCmd.args[listCmd.args.indexOf('--cursor') + 1], CURSOR_MARKER);

  assert.throws(() => resolveCliPath('agentweaver.exe'), /invalid_cli_path/);
  assert.throws(() => resolveCliPath(path.resolve(directory, 'node.exe')), /invalid_cli_path/);
  const env = childEnvironment({
    PATH: 'keep',
    AGENTWEAVER_PROJECT_ID: 'drop',
    agentweaver_run_id: 'drop',
    AGENTWEAVER_CLI_PATH: 'drop',
  });
  assert.deepEqual(env, { PATH: 'keep' });
});

test('dry-run validates local input without starting apphost or creating evidence', async () => {
  await withFixture(async ({ cliPath, casePath, outputPath }) => {
    const run = spawnSync(process.execPath, [
      scriptPath, '--input', casePath, '--output', outputPath, '--dry-run',
    ], {
      cwd: path.resolve(directory, '..', '..', '..', '..'),
      encoding: 'utf8',
      env: { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
    });
    assert.equal(run.status, 0, run.stderr);
    const parsed = JSON.parse(run.stdout);
    assert.equal(parsed.status, 'validated-not-run');
    assert.equal(parsed.network, 'not-used');
    assert.equal(parsed.evidence, 'not-created');
    await assert.rejects(access(outputPath), { code: 'ENOENT' });

    await writeFile(cliPath, 'tampered apphost');
    const badHash = spawnSync(process.execPath, [
      scriptPath, '--input', casePath, '--output', outputPath, '--dry-run',
    ], {
      cwd: path.resolve(directory, '..', '..', '..', '..'),
      encoding: 'utf8',
      env: { ...process.env, AGENTWEAVER_CLI_PATH: cliPath },
    });
    assert.equal(badHash.status, 1);
    assert.equal(JSON.parse(badHash.stderr).errorCode, ALLOWLISTED_ERROR_CODES.apphostHashMismatch);
    await assert.rejects(access(outputPath), { code: 'ENOENT' });
  });
});

test('passes across empty-page pagination and excludes unrelated rows, cursors, headers, and args from evidence', async () => {
  await withFixture(async ({ cliPath, casePath, outputPath, caseInput }) => {
    let pageCalls = 0;
    const { runner } = fakeApphost(caseInput, {
      'platform egress provider-requests list': (args) => {
        pageCalls += 1;
        if (pageCalls === 1) {
          assert.ok(!args.includes('--cursor'));
          return ok({ requests: [], nextCursor: CURSOR_MARKER });
        }
        assert.equal(args[args.indexOf('--cursor') + 1], CURSOR_MARKER);
        return ok({
          requests: [unrelatedRequest(), requestFromExpected(caseInput)],
          nextCursor: null,
        });
      },
    });
    const code = await runCase(
      { inputPath: casePath, outputPath, dryRun: false },
      { PATH: process.env.PATH, AGENTWEAVER_CLI_PATH: cliPath },
      { runCommand: runner },
    );
    assert.equal(code, 0);
    const resultText = await readFile(path.join(outputPath, 'result.json'), 'utf8');
    const commandsText = await readFile(path.join(outputPath, 'commands.jsonl'), 'utf8');
    const result = JSON.parse(resultText);
    assert.equal(result.status, 'passed');
    assert.equal(result.pagesRead, 2);
    assert.equal(result.matchedDestination.requestId, caseInput.expectedRequest.requestId);
    assert.equal(result.matchedDestination.host, caseInput.expectedRequest.host);
    for (const marker of [UNRELATED_TENANT_MARKER, UNRELATED_HOST_MARKER, UNRELATED_PROVIDER_MARKER, CURSOR_MARKER, HEADER_MARKER, 'secret-header-value']) {
      assert.ok(!resultText.includes(marker), `result.json leaked ${marker}`);
      assert.ok(!commandsText.includes(marker), `commands.jsonl leaked ${marker}`);
    }
  });
});

test('rejects identity, binding, and platform admin authorization failures', async () => {
  for (const [name, overrides, expectedStatus, expectedCode] of [
    ['not signed in', { 'auth status': () => ok({ isSignedIn: false }) }, 2, ALLOWLISTED_ERROR_CODES.authRequired],
    ['tenant mismatch', { 'auth status': () => ok({ isSignedIn: true, tenantId: 'other-tenant' }) }, 1, ALLOWLISTED_ERROR_CODES.tenantMismatch],
    ['actor mismatch', {
      'api invoke getAuthorizationContext': () => envelope(200, {
        actorId: 'wrong-actor',
        tenantId: example.target.tenantId,
        boundProjectId: null,
        boundRunId: null,
        effectiveAuthority: [{ resourceType: 'platform', resourceId: 'default', permissions: [{ permission: 'readPlatformRuntimeDefaults', roleRevision: 1 }] }],
      }),
    }, 1, ALLOWLISTED_ERROR_CODES.actorMismatch],
    ['bound project', {
      'api invoke getAuthorizationContext': () => envelope(200, {
        actorId: example.expectedActorId,
        tenantId: example.target.tenantId,
        boundProjectId: 'proj-1',
        boundRunId: null,
        effectiveAuthority: [{ resourceType: 'platform', resourceId: 'default', permissions: [{ permission: 'readPlatformRuntimeDefaults', roleRevision: 1 }] }],
      }),
    }, 1, ALLOWLISTED_ERROR_CODES.authContextBound],
    ['missing platform read permission', {
      'api invoke getAuthorizationContext': () => envelope(200, {
        actorId: example.expectedActorId,
        tenantId: example.target.tenantId,
        boundProjectId: null,
        boundRunId: null,
        effectiveAuthority: [{ resourceType: 'tenant', resourceId: example.target.tenantId, permissions: [{ permission: 'readProjects', roleRevision: 1 }] }],
      }),
    }, 1, ALLOWLISTED_ERROR_CODES.platformAdminRequired],
  ]) {
    await withFixture(async ({ cliPath, casePath, outputPath, caseInput }) => {
      const { runner } = fakeApphost(caseInput, overrides);
      const code = await runCase(
        { inputPath: casePath, outputPath, dryRun: false },
        { PATH: process.env.PATH, AGENTWEAVER_CLI_PATH: cliPath },
        { runCommand: runner },
      );
      assert.equal(code, expectedStatus, name);
      const result = JSON.parse(await readFile(path.join(outputPath, 'result.json'), 'utf8'));
      assert.equal(result.errorCode, expectedCode, name);
    });
  }
});

test('rejects wrong request, missing request, repeated cursor, malformed cursor, and page limit exhaustion', async () => {
  for (const [name, overrides, expectedCode, extraRunOptions] of [
    ['wrong request host', {
      'platform egress provider-requests list': () => ok({
        requests: [requestFromExpected(validateInput(example), { host: 'wrong.example.invalid' })],
        nextCursor: null,
      }),
    }, ALLOWLISTED_ERROR_CODES.requestMismatch],
    ['missing request', {
      'platform egress provider-requests list': () => ok({
        requests: [unrelatedRequest()],
        nextCursor: null,
      }),
    }, ALLOWLISTED_ERROR_CODES.requestNotFound],
    ['repeated cursor', {
      'platform egress provider-requests list': () => ok({
        requests: [],
        nextCursor: 'page_cursor_1',
      }),
    }, ALLOWLISTED_ERROR_CODES.repeatedCursor],
    ['malformed cursor', {
      'platform egress provider-requests list': () => ok({
        requests: [],
        nextCursor: 'bad cursor with spaces!',
      }),
    }, ALLOWLISTED_ERROR_CODES.malformedCursor],
    ['missing next cursor', {
      'platform egress provider-requests list': () => ok({
        requests: [],
      }),
    }, ALLOWLISTED_ERROR_CODES.malformedResponse],
    ['malformed request row', {
      'platform egress provider-requests list': () => ok({
        requests: [{ requestId: example.expectedRequest.requestId }],
        nextCursor: null,
      }),
    }, ALLOWLISTED_ERROR_CODES.malformedResponse],
    ['page limit exceeded', {
      'platform egress provider-requests list': (_args, calls) => ok({
        requests: [],
        nextCursor: `cursor_${calls.length}`,
      }),
    }, ALLOWLISTED_ERROR_CODES.pageLimitExceeded, { maxPages: 2 }],
  ]) {
    await withFixture(async ({ cliPath, casePath, outputPath, caseInput }) => {
      const { runner } = fakeApphost(caseInput, overrides);
      const code = await runCase(
        { inputPath: casePath, outputPath, dryRun: false },
        { PATH: process.env.PATH, AGENTWEAVER_CLI_PATH: cliPath },
        { runCommand: runner, ...extraRunOptions },
      );
      assert.equal(code, 1, name);
      const resultText = await readFile(path.join(outputPath, 'result.json'), 'utf8');
      const commandsText = await readFile(path.join(outputPath, 'commands.jsonl'), 'utf8');
      const result = JSON.parse(resultText);
      assert.equal(result.errorCode, expectedCode, name);
      assert.ok(!resultText.includes(UNRELATED_TENANT_MARKER));
      assert.ok(!commandsText.includes(UNRELATED_TENANT_MARKER));
    });
  }
});

test('continues after an exact match and rejects a duplicate on a later cursor page', async () => {
  await withFixture(async ({ cliPath, casePath, outputPath, caseInput }) => {
    let page = 0;
    const { runner } = fakeApphost(caseInput, {
      'platform egress provider-requests list': () => {
        page += 1;
        return ok({
          requests: [requestFromExpected(caseInput)],
          nextCursor: page === 1 ? 'next_page' : null,
        });
      },
    });
    const code = await runCase(
      { inputPath: casePath, outputPath, dryRun: false },
      { PATH: process.env.PATH, AGENTWEAVER_CLI_PATH: cliPath },
      { runCommand: runner },
    );
    assert.equal(code, 1);
    const result = JSON.parse(await readFile(path.join(outputPath, 'result.json'), 'utf8'));
    assert.equal(result.errorCode, ALLOWLISTED_ERROR_CODES.duplicateRequest);
    assert.equal(result.pagesRead, 2);
  });
});

test('maps 403, 503, malformed output, abnormal exits, and timeouts to static allowlisted codes without leaking stderr or raw output', async () => {
  for (const [name, overrides, expectedCode, expectedHttpStatus = null, expectedExitCode = 1] of [
    ['auth context 403', {
      'api invoke getAuthorizationContext': () => envelope(403, { code: 'forbidden', detail: STDERR_MARKER }),
    }, ALLOWLISTED_ERROR_CODES.authContextHttpError, 403],
    ['401 requires sign-in', {
      'platform egress provider-requests list': () => commandFailure(
        'Sign-in is required to list platform provider host requests (401).\n',
      ),
    }, ALLOWLISTED_ERROR_CODES.authRequired, 401, 2],
    ['403 forbidden', {
      'platform egress provider-requests list': () => commandFailure(
        'The caller is not authorized to list platform provider host requests (403).\n',
      ),
    }, ALLOWLISTED_ERROR_CODES.egressListForbidden, 403],
    ['503 unavailable', {
      'platform egress provider-requests list': () => commandFailure(
        'Platform provider host request verification is unavailable (503).\n',
      ),
    }, ALLOWLISTED_ERROR_CODES.egressListUnavailable, 503],
    ['400 bad request', {
      'platform egress provider-requests list': () => commandFailure(
        'The Gateway rejected the platform provider host request query (400).\n',
      ),
    }, ALLOWLISTED_ERROR_CODES.egressListBadRequest, 400],
    ['malformed json on exit 0', {
      'platform egress provider-requests list': () => ok(`not-json-${STDERR_MARKER}`),
    }, ALLOWLISTED_ERROR_CODES.malformedJson],
    ['invalid stdout on exit 1', {
      'platform egress provider-requests list': () => commandFailure(
        STDERR_MARKER,
        `not-json-${UNRELATED_TENANT_MARKER}`,
      ),
    }, ALLOWLISTED_ERROR_CODES.commandFailed],
    ['abnormal exit 2', {
      'platform egress provider-requests list': () => ({
        ...ok(UNRELATED_TENANT_MARKER),
        exitCode: 2,
        stderr: STDERR_MARKER,
      }),
    }, ALLOWLISTED_ERROR_CODES.commandFailed],
    ['command failure with sensitive stderr', {
      'platform egress provider-requests list': () => ({
        ...ok(''),
        exitCode: 1,
        stdout: UNRELATED_TENANT_MARKER,
        stderr: STDERR_MARKER,
      }),
    }, ALLOWLISTED_ERROR_CODES.commandFailed],
    ['command timeout', {
      'platform egress provider-requests list': () => ({
        ...ok(''),
        exitCode: null,
        signal: 'SIGTERM',
        timedOut: true,
        stderr: STDERR_MARKER,
      }),
    }, ALLOWLISTED_ERROR_CODES.commandTimeout],
  ]) {
    await withFixture(async ({ cliPath, casePath, outputPath, caseInput }) => {
      const { runner } = fakeApphost(caseInput, overrides);
      const code = await runCase(
        { inputPath: casePath, outputPath, dryRun: false },
        { PATH: process.env.PATH, AGENTWEAVER_CLI_PATH: cliPath },
        { runCommand: runner },
      );
      assert.equal(code, expectedExitCode, name);
      const resultText = await readFile(path.join(outputPath, 'result.json'), 'utf8');
      const commandsText = await readFile(path.join(outputPath, 'commands.jsonl'), 'utf8');
      assert.equal(JSON.parse(resultText).errorCode, expectedCode, name);
      if (expectedHttpStatus !== null) {
        const lastCommand = JSON.parse(commandsText.trim().split('\n').at(-1));
        assert.equal(lastCommand.httpStatus, expectedHttpStatus, name);
      }
      assert.ok(!resultText.includes(STDERR_MARKER), `${name} leaked stderr to result.json`);
      assert.ok(!commandsText.includes(STDERR_MARKER), `${name} leaked stderr to commands.jsonl`);
      assert.ok(!resultText.includes(UNRELATED_TENANT_MARKER));
      assert.ok(!commandsText.includes(UNRELATED_TENANT_MARKER));
    });
  }
});

test('runCommand enforces strict child timeout on a real subprocess', () => {
  const record = runCommand(
    process.execPath,
    ['-e', 'setTimeout(() => {}, 5000)'],
    process.env,
    100,
  );
  assert.equal(record.timedOut, true);
});
