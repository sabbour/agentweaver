# Specification: Verify the full native workflow delivery journey

Run one model-backed workflow from team casting to task completion on one
test project. The existing workflow generation and task completion cases
exercise separate parts of this path. `full-flow-delivery` verifies that the
completed work used the team, workflow, and plan the operator confirmed.
[Provider and egress](./model-provider-egress-acceptance.md),
[spending, Copilot-credit, model-turn, and tool-use limits](#numeric-and-credit-boundaries), and
[release tracking](#record-release-acceptance) are separate from this journey.

## Run the journey

Use the exact native Agentweaver executable, normal CLI commands or
`agentweaver rest`, and an explicitly approved non-production target. The
operator signs in normally. Use the existing administrator context for
project administration and the current `projects.orchestrator` context
bound to the exact project and run for execution. Check each context before
its first protected action. Use one synthetic task and run it with the
selected model, not a fixture response.

1. Generate a team-casting proposal in the case project. Confirm it and
   read back the proposal ID, saved revision and digest for the confirmed cast.
2. Use the accepted run with that project context. Generate the workflow and
   confirm the exact revision and digest returned by the generation job.
3. Capture one task in the project backlog (`captureBacklogTask`) and read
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

Record identifiers and digests, not model replies. Match the generated
workflow artifact ID and definition hash to the confirmed workflow. Match the
stored reply hash to the completion evidence for each child result.

The checked-in `full-flow-delivery` case uses the public casting, workflow,
backlog, and WorkPlan generation
operation. The service derives its prompt from the exact confirmed outcome,
workflow, and task revision. It persists the native request ID before sending,
returns the exact stored reply and digest, and cannot replace an unresolved
request with another key. Events admission through `sendProjectRunMessage` is
not model completion evidence.

The exact model reply determines the plan ID; fixture input cannot replace it.
The case accepts one plan item because the current task-completion owner
supports one claimed task item. The planner and generated child turns are
text-only. The runtime denies every
tool call, including read tools. The runner resolves every plan item to an open
model-only workflow step, validates the full plan with the existing decision
contract, and reads back the proposal and confirmation before any backlog
state change, claim, or dispatch.

## Failures and acceptance

- Missing sign-in returns `blocked`. The runner does not sign in or retain
  resumable state. Clean up work the case owns as authority permits. After
  normal sign-in, start a new case.
- Resolve an uncertain write by reading back the original case-owned write.
  Reuse its idempotency key where the owner accepts replay. A send with an
  ambiguous response stays indeterminate until its original durable
  completion receipt is read. AgentHost stores that receipt through the
  authenticated runtime owner before it returns success. Never send a
  replacement model turn or create a replacement task to conceal a missing
  result.
- For a workflow generation policy snapshot read failure, terminal cleanup
  accepts proof that the assigned AgentHost stopped before the model call.
  This proof does not count as a completed generation. Without a saved proof,
  keep cleanup pending. If cleanup stopped and the proof is saved, replay the
  original authorized cancellation with the same key and request body.
- Exercise the full path and match every saved revision and owner receipt.
  A wrong cast, plan, claim, child, or digest fails. Inject a
  prohibited plan step and observe zero dispatches.
- Drop a write response and verify one durable result after reconciliation.
  Exercise missing sign-in and verify zero protected writes under the
  missing context.
- Use `readRunStatus` for each case-owned run. Confirm the run is terminal
  and `runtimeCleanup` reports `state: "complete"`, no pending items, and
  a completed count equal to the total. Resolve and read back any pending
  case-owned proposals. Use
  `rejectProjectCastingProposal` for a pending casting proposal. Archive
  the exact project named by explicit disposable-project approval with
  `updateProject`. Prove the current administrator identity immediately
  before cleanup, then read back the `Archived` state. Record cleanup
  separately from case completion.

<a id="numeric-and-credit-boundaries"></a>

## Check spending, credit, model-turn, and tool-use limits

The [limit-evidence matrix](../../scripts/acceptance/api/numeric-cases.json) and
[spending, credit, model-turn, and tool-use observation cases](../guide/numeric-runtime-observation-acceptance.md)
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

  For v1.1.0, defer only these three proof producers: `prompt-capacity`,
  `full-native-proof`, and `child-native-no-send`. They are not required
  release gates for this version.   Keep their limit-evidence rows and existing
  evidence `Blocked`; do not mark them `Passed`.

**Acceptance:** Wrong run, selection, fence or stale authority rejects the
evidence. Missing completion receipts keep the row incomplete. Observe denial
without a send where the case claims no send.

## Record release acceptance

Use the [release tracker contract](../../releases/README.md#release-acceptance).
Keep each existing row's identifier and link its exact case and result.
Record the candidate, target, result and any owned cleanup in the result.
Keep controlled, live, publication and deployment results separate. Record
the reason for `Not applicable`; an open or blocked row is not a pass.
