# Specification: Verify the full native workflow delivery journey

**Status:** Proposed.

Use this design to add one native API acceptance case for the Agentweaver 1.x
full workflow delivery journey.

## Problem and goals

Prove the complete model-backed delivery journey on one project:

1. Generate and confirm a team-casting proposal.
2. Generate and confirm a workflow.
3. Create and approve a work plan.
4. Dispatch at least one task and complete a real model turn.

The existing workflow-generation and task-model-completion cases cover the
second and fourth paths separately. They are shipped baselines. Neither case
proves the links among all four steps.

Related provider/egress acceptance remains in
[#2641](https://github.com/sabbour/agentweaver/issues/2641).

<a id="numeric-and-credit-boundaries"></a>
Related numeric and credit-boundary acceptance remains in
[#2716](https://github.com/sabbour/agentweaver/issues/2716). Those issues are
not gates for the full workflow delivery case.

## Non-goals

- Do not add provider-management or egress journeys to this case.
- Do not add numeric or credit-boundary journeys to this case.
- Do not add a new spend limit. Preserve product limits and existing case
  inputs, including the task-completion case's existing USD 5 input where that
  input applies.
- Do not add pause and resume state.
- Do not treat this specification as live-run authorization.
- Do not replace the [release runbook](../../releases/README.md#release-acceptance),
  release tracker, deployment approval, or publication process.

## Intended behavior and requirements

### Source baseline

The [native API acceptance guide](../guide/api-acceptance-migration.md)
documents the shipped workflow-generation and task-model-completion cases.
Both Gateway route groups are shipped, and the critical-path inventory's
`knownGaps` list is empty.

The full-flow case must reuse the shipped checks for:

- task dispatch and completion;
- owner-derived usage;
- child completion;
- workflow-generation digest verification; and
- disposable-run cleanup.

The new case adds checks for:

- the casting-turn digest;
- links between the casting run, execution run, workflow revision, task,
  claim, and child; and
- equality between distinct receipt usage identifiers and fully priced
  `byok.tokens` event counts.

`byok.tokens` means usage tokens produced by a bring-your-own-key (BYOK)
model binding. The case uses the accepted BYOK model binding from the run
selection. Runtime provider-management setup is not a prerequisite.

### Full-flow sequence

Implement a case named `full-flow-delivery`. Run it through the exact native
Agentweaver executable and the normal `agentweaver api invoke` command. Use one
dedicated project and one synthetic task.

1. Before contacting a live target, approve the target separately.
2. Before using the live target, approve its deployment separately.
3. Before running preflight, approve the exact apphost separately.
4. Before checking the identity, approve the actor separately.
5. Before controlled validation uses a fixture, approve the exact fixture
   separately. A fixture is controlled test data used to validate the case
   runner.
6. Check the two caller contexts before any write. Require the unbound
   `projects.admin` context and the `projects.orchestrator` context bound to
   the exact project and each execution-run identifier. Check the issuer,
   actor, tenant, current grant, exact binding, and selected model.
7. Before the first model-backed request, approve the live model run
   separately.
8. Start the casting run at the original revision. Accept its root without a
   startup message. Generate a casting proposal with the canonical prompt,
   confirm the exact revision, and read back the confirmed cast.
9. Start the execution run at the confirmed revision. Require its accepted
   selection to pin the confirmed cast and approved model.
10. Generate the workflow at decision version 1. Read the exact job and
   definition. Store the workflow revision and generation digest.
11. Propose the outcome, select the exact generated workflow, and propose one
   work plan. Match the generated candidates for
   `outcomeConfirmation`, `generatedWorkflowConfirmation`, and
   `workPlanConfirmation`. Approve each gate with its request identifier,
   current decision version, and stable idempotency key before the next step.
12. After the model generates the plan, inspect every item before dispatch.
   Reject the case if any item contains a command, tool, or write step. The
   runner cannot force the model to produce a model-only plan; it enforces the
   safety boundary by rejecting a non-model-only plan.
13. Capture, ready, and claim one task before dispatch. Dispatch the exact
   approved plan and version. Poll through owner reads until the task reaches
   completion.
14. Bind the completion receipt to the task, claim, workflow revision, plan
   item, child, checkpoint, selection, and execution fence. Match those
   bindings to the Events text digests for casting, workflow generation, and
   the child.
15. Compare distinct receipt usage identifiers with the count of fully priced
    `byok.tokens` events. Require zero unpriced events. Check totals and
    existing hard run limits against the approved case input.

The case keeps identifiers and cryptographic digests. It does not retain the
model reply text.

## Contracts and boundaries

The case composes the existing owner and Gateway contracts. It does not add a
second client, a generic request runner, or direct owner calls.

Build controlled test fixtures from responses captured from the actual owner
and Gateway contracts. Reject hand-written response shapes. Focused tests must
mutate:

- project, run, actor, tenant, cast, and model bindings;
- gate order and decision version;
- workflow revision and digest;
- task claim and plan linkage;
- completion receipt and child linkage;
- casting, generation, and Events text digests;
- distinct usage identifiers and priced-event counts;
- idempotent replay and uncertain replies; and
- cleanup state and readback.

If the live runner finds that either required identity is not signed in, stop
the case with a `blocked` result. Clean up case-owned state that exists, then
exit. Do not pause or save resumable state. After an operator completes normal
sign-in outside the runner, start a new run from the beginning.

## Failure and recovery

Save case-owned identifiers, request keys, intent, and the expected state
before each write. Use bounded retries and polling.

After an uncertain response, reconcile the exact request through owner reads
and stable idempotency keys. Do not create a replacement:

- casting run;
- execution run;
- generation job;
- approval;
- work plan;
- task or claim;
- child; or
- model turn.

A stale binding, mismatched candidate, rejected model plan, receipt mismatch,
digest mismatch, missing usage, cleanup failure, or revision conflict fails
the case. A missing route, authority, approved model, or required sign-in
blocks the case.

The shipped cleanup-completion checks and guarded terminal-cancel behavior
are the baseline. For this case, also:

1. Reject pending owned casting proposals.
2. Delete owned tasks only when they remain unclaimed. Retain claimed task
   history.
3. Cancel active owned runs and verify their terminal state and unchanged
   execution fence where the run was already terminal.
4. Verify `runtimeCleanup.state` is `complete`, `complete` equals `total`, and
   `pending` is zero. Confirm that a run that never started created no
   runtime.
5. Use the Gateway `updateProject` operation to send the exact current
   `expectedRevision`, the project name, and `state: "archived"`. Read the
   project back and require `state: "archived"` and an advanced revision.

Report full-flow and cleanup results separately.

## Acceptance and validation

Keep the case **Proposed** until the `full-flow-delivery` runner exists and
passes controlled tests. Validate the proposal with the following checks:

1. The case completes the four-step journey on one dedicated project and links
   its casting, execution, workflow, task, claim, child, and usage evidence.
2. Existing dispatch, usage, child, generation-digest, cleanup-completion, and
   guarded terminal-cancel checks continue to pass.
3. The casting digest, cross-run linkage, and receipt-usage-to-priced-event
   comparison pass.
4. The runner rejects a generated plan that contains a command, tool, or write
   step before dispatch.
5. An uncertain response produces reconciliation reads and the same stable
   retry. It produces no replacement run, job, plan, task, child, or turn.
6. A missing sign-in stops as `blocked`, performs owned cleanup, and requires a
   new run from the start. The runner has no pause and resume path.
7. Cleanup rejects pending proposals, deletes unclaimed tasks, retains claimed
   history, completes runtime cleanup, and updates and reads back the archived
   project state.
8. Controlled fixtures come from actual owner and Gateway contract responses.
   Tests fail when the response shape is hand-written or mutated outside the
   contract.
9. The case has an input example, critical-path entry, focused fixture tests,
   testing-guide and case-guide updates, and an acceptance diagram.

Controlled fixtures and a successful dry run validate only local behavior.

## Rollout and compatibility

Add the case without changing existing services, product limits, or release
state. Keep the existing workflow-generation and task-model-completion cases
and inputs intact.

Use the existing native command and Gateway operation mappings. Record proposed
mappings during implementation, then use shipped public operations for live
acceptance.

Add documentation and diagram changes with the runner. Keep provider and
numeric/credit evidence in [#2641](https://github.com/sabbour/agentweaver/issues/2641)
and [#2716](https://github.com/sabbour/agentweaver/issues/2716) rather than
duplicating it here.

## Open questions and decisions

The full-flow runner does not exist. Implementation must confirm the final
native command mappings and the minimum contract-derived fixture set.

The source baseline for the journey is the
[reviewed #2604 design](https://github.com/sabbour/agentweaver/issues/2604#issuecomment-7083183035).
