# Specification: Verify the full native workflow delivery journey

Run one model-backed workflow from team casting to task completion on one
test project. The existing workflow generation and task completion cases
exercise separate parts of this path. `full-flow-delivery` verifies that the
completed work used the team, workflow, and plan the operator confirmed.
[Provider and egress](./model-provider-egress-acceptance.md)
and [numeric boundaries](#numeric-and-credit-boundaries) have separate cases.

## Run the journey

Use the exact native Agentweaver executable, normal CLI commands or
`agentweaver rest`, and an explicitly approved non-production target. The
operator signs in normally. Use the existing administrator context for
project administration and the current `projects.orchestrator` context
bound to the exact project and run for execution. Check each context before
its first protected action. Use one synthetic task and its accepted model
selection.

1. Generate a team-casting proposal in the case project. Confirm it and
   read back the proposal ID, saved revision and digest for the confirmed cast.
2. Start the execution run with that confirmed cast. Generate the workflow
   and confirm the exact revision and digest returned by the generation job.
3. Capture the task in the project backlog (`captureBacklogTask`) and read
   back its ID. Confirm the outcome, the generated workflow and one
   generated work plan.
   Match `outcomeConfirmation`, `generatedWorkflowConfirmation` and
   `workPlanConfirmation` to their saved candidates and current decision
   versions. Inspect every plan item before dispatch. Reject the case when
   any item contains a command, tool, or write step.
4. Mark that task ready, then claim it. Dispatch its approved plan and
   read the owner result until the task completes. Bind each child result
   and its digest to the project, run, task, claim, plan item, confirmed
   workflow revision, child session, accepted selection and execution fence.

Record identifiers and digests, not model replies. Use the
[workflow and task case contracts](../guide/api-acceptance-migration.md)
for digest, owner usage, and cleanup reads. Match distinct receipt usage IDs
with fully priced `byok.tokens` event counts, require zero unpriced events,
and compare USD totals separately from the count. When the task case uses
`maxRunUsd`, confirm before dispatch that the accepted run has exactly one
run-level `byok.tokens` budget in `USD`. Its `hardLimit` and
`reservePerDispatch` must be finite and positive, and `hardLimit` must be
at most `maxRunUsd`. The fully priced usage total must be at most that
accepted hard limit.

## Failures and acceptance

- Missing sign-in returns `blocked`. The runner does not sign in or retain
  resumable state. Clean up work the case owns as authority permits. After
  normal sign-in, start a new case.
- Resolve an uncertain write by reading back the original case-owned write.
  Reuse its idempotency key where the owner accepts replay; never create a
  replacement turn or task to conceal a missing result.
- Exercise the full path and match every saved revision and owner receipt.
  A wrong cast, plan, claim, child, usage ID or digest fails. Inject a
  prohibited plan step and observe zero dispatches.
- Drop a write response and verify one durable result after reconciliation.
  Exercise missing sign-in and verify zero protected writes under the
  missing context.
- Confirm each case-owned run is terminal and its runtime cleanup is
  complete. Resolve and read back any pending case-owned proposals. Use
  `rejectProjectCastingProposal` for a pending casting proposal. Archive
  the case-owned project with `updateProject`, then read back the
  `Archived` state. Record cleanup separately from case completion.

## Numeric and credit boundaries

The [numeric matrix](../../scripts/acceptance/api/numeric-cases.json) and
[native observation cases](../guide/numeric-runtime-observation-acceptance.md)
define the evidence for each row. Match each observation to the exact current
project, run, session, accepted limit, selection and execution fence. Use the
same accepted native CLI path and target rules as the full workflow case.

- Within a tool or model turn count limit, distinct reservations advance the
  counter. A request after the last slot is denied. Exact replay, when the
  owner exposes that fact, does not consume another slot.
- For Copilot credit, observe below-cap, equality, overshoot, and zero as
  distinct cases. Reaching the hard cap blocks the next model send; an
  admitted turn can finish above it. Observe no send with unpriced evidence
  or an unsettled earlier dispatch in the same root session. For the soft
  warning check, observe
  the warning change from false to true, followed by higher usage floor,
  ledger event count and owner revision. See
  [spend and runtime limits](./native-acs-composable-domains.md#spend-and-runtime-limits).
- For hard currency spend, observe admission at exact equality and denial
  above the limit, including the new dispatch reserve in the sum. For soft
  spend, replay within the same bucket, period and budget revision without
  a duplicate notification; a new revision can emit its own notification
  when it reaches the limit.
- Match each admitted send and completion to its own receipt. A reservation
  records a slot, not a native send or tool execution. Keep unsupported rows
  blocked. Reuse a checkpoint observation for the specific result it shows.

**Acceptance:** Wrong run, selection, fence or stale authority rejects the
evidence. Missing completion receipts keep the row incomplete. Observe denial
without a send where the case claims no send.

## Record release acceptance

Use the [release tracker contract](../../releases/README.md#release-acceptance).
Keep each existing row's identifier and link its exact case and result.
Record the candidate, target, result and any owned cleanup in the result.
Keep controlled, live, publication and deployment results separate. Record
the reason for `Not applicable`; an open or blocked row is not a pass.
