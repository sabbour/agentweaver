# Specification: Verify native workflow, provider, and numeric release cases

**Status:** Proposed.

Use this design when maintaining native API acceptance cases for v1.1.0.

## Problem and goals

Prove three distinct outcomes: complete model-backed workflow delivery, full provider and egress behavior, and the numeric and credit boundaries of actual runtime work.

## Non-goals

Use the [release runbook](../../releases/README.md#release-acceptance) for candidate selection, publication, deployment, and acceptance records. These cases do not grant live authority or replace the release tracker. A targeted result stays with its own case.

## Full workflow delivery

### Intended behavior and requirements

On one test project, the journey does these steps:

1. Generates a team-casting proposal (formulate or analyze) and confirms it.
2. Generates a blueprint (workflow).
3. Creates tasks.
4. Runs at least one task to completion with a real model turn.

For each step, it records evidence, such as receipts, usage, and the stored turn text hash. Then it cleans up and verifies the cleanup.

### Inputs, authority, and source baseline

- The [native CLI acceptance guide](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/api-acceptance-migration.md) documents the separate workflow-generation and task-model completion cases. Neither establishes completion of the full journey.
- The journey takes the model binding and spend limit (for example, USD 5 per run) from the normal case input. Obtain separate approval for the live model run. The journey must not replace the Host.
- Identify any Gateway routes that are missing for these steps; the [web UI parity reference](../reference/web-ui-parity.md) lists some workflow-definition gaps.
- Review the design before implementation. When the case uses bring-your-own-key (BYOK) credentials, the design depends on [provider setup](./runtime-byok-provider-management.md#provider-resources-in-projects-and-config).

### Reviewed sequence and evidence

Implement `full-flow-delivery` with the exact native apphost and `agentweaver api invoke` on one dedicated project and one synthetic task. Before a live run, obtain separate approval for the target, deployment, apphost, actor, fixture, and model run. Keep the existing safety checks and budget inputs. The [owner withdrew the proposed new USD 10 ceiling](https://github.com/sabbour/agentweaver/issues/2604#issuecomment-7148591388) as a release criterion. The existing reservation and the maximum provider charge are different quantities.

1. The preauthorized actor signs in outside the runner with unbound `projects.admin`, then `projects.orchestrator` bound to the exact project and each new run ID. Before each send, check issuer, actor, tenant, current grant, exact binding, and selection. Save progress and pause when sign-in is required. The runner opens no browser and accepts no credentials.
2. Start the casting run at the original revision. Accept the root without a startup message. Formulate with the canonical prompt, confirm the exact revision, and read back the cast.
3. Start the execution run at the confirmed revision. Verify its selection pins the new cast and approved model. Generate at decision version 1. Read the exact job and definition. Use one model-only work item with no command, tool, or write step. Capture, ready, and claim one task before writing any decision.
4. Propose the outcome, select the exact generated workflow, and propose one plan. Approve each step before the next. Match the exact candidates for `outcomeConfirmation`, `generatedWorkflowConfirmation`, and `workPlanConfirmation`. Call `approveGate` with the matching request ID, current decision version, and stable idempotency key.
5. Dispatch the same approved plan and version until the owner reports completion. Bind the receipt to the task, claim, workflow revision, plan item, child, checkpoint, selection, and fence. Match receipt bindings to the Events text SHA-256 for casting, generation, and the child. Keep IDs and hashes, not text. Compare the count of distinct receipt usage IDs with the count of fully priced `byok.tokens` events. Require zero unpriced events. Check the USD totals and existing hard run limits separately against the existing approved case input.

Save case-owned IDs, request keys, and intent before writes. Bound retries and polls. Reconcile uncertain replies with owner reads. Do not start a replacement run, job, plan, or turn to resolve an uncertain reply.

### Cleanup and validation

Cancel active owned runs and verify the terminal state and fence. For an already terminal run, require guarded `alreadyTerminal` with unchanged state and fence. Require `runtimeCleanup.state` to be `complete`, `complete` to equal `total` and cover observed starts, and `pending` to be zero. Verify that a never-started run created no runtime. Reject pending owned proposals and delete unclaimed owned tasks. Retain claimed history. Archive the dedicated project with a revision check and read back its state. Report journey and cleanup results separately.

Add the case, input example, critical-path entry, CLI fixture tests, testing and case guide updates, and acceptance diagram. Mutate binding, gate order, workflow, claim, receipt, Events hash, usage, replay, and cleanup evidence in focused tests. The source change leaves services and release state unchanged. See the [reviewed journey design](https://github.com/sabbour/agentweaver/issues/2604#issuecomment-7083183035) for its source baseline and the owner decision above for the superseded spending condition.

## Provider and egress journey

### Source baseline and scope
The [checked-in pending host-request case](../guide/api-acceptance-migration.md#read-back-a-pending-byok-provider-host-request) provides the source baseline.

The [reviewed journeys in section 7 of the provider and egress design](https://github.com/sabbour/agentweaver/issues/2631#:~:text=Oracle%20E2E) define these sequences. Run both against an approved non-production target as scriptable sequences of normal `agentweaver` CLI commands or `agentweaver rest` through the native executable.

1. Platform-provider journey (`runtime-byok-provider`): An administrator adds a platform provider, sets its key from a test vault reference, approves the host inline, and waits for `Converged`. Select the provider in a project with a budget. Run one turn and check priced usage. Disable the provider, revoke the host, and check the audit.
2. After-the-fact project-provider journey: A project owner adds and selects a project provider. Confirm the run stops with `egress_blocked` and its blocked attempt appears in the list. An administrator approves the attempt. Wait for `Converged` and verify the retried run succeeds.

### Acceptance

The critical-path check for `cp-runtime-byok-egress` passes. Watch `/platform/byok-providers`, `/projects/{projectId}/byok-providers`, and `/platform/egress`. Cover each watched Gateway operation or list it in `outOfPath` with a reason. Attach evidence from a live run on an approved target.

The [reviewed pending-readback design](https://github.com/sabbour/agentweaver/issues/2641#issuecomment-7170583098) covers the shipped subset. The sequences and outcomes above are reviewed. Keep exact native command and Gateway operation mappings open where the review did not select them.

## Numeric and credit boundaries

Retain the missing proof producers from #1860, #2130, and #1855 for release rows A-1860, A-2130, and A-1855. Use the existing runtime and test owners.

### Current coverage
The [numeric observation guide](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/numeric-runtime-observation-acceptance.md) documents scoped no-send and admitted-turn completion cases. The [checkpoint recovery observation guide](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/checkpoint-recovery-observation-acceptance.md) identifies evidence the public reads cannot supply. Keep uncovered limits and restart or no-duplicate evidence open. The [Host checkpoint recovery specification](./host-recovery-committed-effects.md#recovery-at-pending-gates-child-joins-and-committed-effects) owns product recovery. The full delivery journey is a separate case.

### Required source outcome

- Design and implement scriptable acceptance cases using normal product operations to collect the supported owner/native evidence needed for the retained numeric/credit boundary and checkpoint restart/no-duplicate criteria. Use the actual admitted SDK send and completion boundaries.
- Bind before/after evidence to exact current authority, project/run/session, native cursor, fences, source and supported owner receipts. At or above the configured hard-credit limit, deny the next dispatch. Let a turn already in flight finish, even if its usage takes the run above the limit. Use durable accounting for soft warnings: verify the warning transition and subsequent increases in the usage floor, ledger event count, and owner revision. For pending child joins or gates, interrupted or repeated effects, and stale-fence rejection, reuse the matching restart evidence from the Host recovery case. Keep the numeric and credit-boundary result separate.
- Keep missing supported fault/restart or authority boundaries explicitly Blocked. Do not fabricate receipts, add a capture-only permanent run latch, weaken hard-credit guards, add a generic arbitrary-REST runner, or substitute P2 suspend/resume.
- Add focused controlled regressions that fail for incomplete joins, stale or foreign bindings, duplicate effects, and missing receipts. Reuse matching Host recovery regressions instead of adding a second test for the same condition. Update affected source-backed docs/diagrams and release intent under the normal reviewed-source process.

### Acceptance and safety

Source/controlled tests are not live evidence. Later API acceptance must use scriptable sequences of normal `agentweaver` CLI commands and/or `agentweaver rest` through the exact native .NET apphost, with approved case inputs and fresh evidence output. It needs separate non-production target, identity, model/spend, Host-replacement/fault, fixture and cleanup authority. Retain redacted raw results and verified owned cleanup; do not reuse historical uncertain fixtures. This issue authorizes no live test, target access, publication, deployment, IAM or SQL mutation.

Reuse the reviewed observations for [saved-plan and checkpoint identity](https://github.com/sabbour/agentweaver/issues/2716#issuecomment-7094616136), [completed child receipts](https://github.com/sabbour/agentweaver/issues/2716#issuecomment-7148145163), [child hard-credit denial](https://github.com/sabbour/agentweaver/issues/2716#issuecomment-7158063345), [distinct tool reservations below and at the cap](https://github.com/sabbour/agentweaver/issues/2716#issuecomment-7158348408), and [zero-credit workflow generation and cleanup](https://github.com/sabbour/agentweaver/issues/2716#issuecomment-7169094280).
